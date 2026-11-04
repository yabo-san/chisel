using Engine.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rockwall;
using System;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

/// <summary>
/// The light gem: how lit the player is, 0..1, read back from the renderer itself.
///
/// The Dark Mod's way (thedarkmod/game/LightGem.cpp:130-184 Calculate, :186-244
/// AnalyzeRenderImage; tdm/game/LightGem.h:23-42): a small plain model is rendered at the
/// player's position in a tiny off-screen view, lit by the real lights, from above one frame and
/// from below the next; the image is split into four triangles (east, north, south, west) and the
/// brightest triangle's mean grey value is the gem. Rendering it with the real interaction shader
/// means every live light counts, shadow maps included, for free. Here both views render every
/// frame side by side into one 32x16 target (each half the view from above or below), and the
/// readback is of the target written two frames ago so the GPU is never stalled, like TDM's
/// pixel-buffer ring (renderer/backend/RenderBackend.cpp:162-186).
///
/// Thief's own gem (the Dark Engine) is a CPU sum instead: every static light's contribution at
/// the object, masked by precomputed light-visibility bits, plus every dynamic light with a clear
/// ray to it (darkengine/src/render/objlight.c:431-475 compute_object_lighting). With no
/// bake and per-pixel shadows there is no such table here, so the render approach is the one
/// that respects the shadow maps.
///
/// The main (world) ambient isn't a light pass (AmbientLighting), so it's added as a flat term
/// after the readback; the model is white, so that's just its grey value.
/// </summary>
public static class LightGem
{
    /// <summary>0 off, 1 on, 2 on and print the value when it changes, 3 also show the gem's render on the HUD.</summary>
    public readonly static CVarInt Mode = new CVarInt("r_lightgem", 1);

    private const int Half = 16;              // each view is Half x Half
    private const int Buffers = 3;            // written, in flight, read
    private const float DiscRadius = Half * 0.5f - 0.8f;

    private static RenderTarget2D[] targets;
    private static AsyncReadback[] readbacks;
    private static int writeIndex;
    private static int framesRendered;
    private static byte[] readback;
    private static int[] triangleOf;          // per pixel of a half: 0..3 (TDM's east/north/south/west), -1 outside the disc
    private static int[] triangleCount = new int[4];
    private static readonly float[] triangleSum = new float[8];

    private static VertexBuffer sphereVb;
    private static IndexBuffer sphereIb;
    private static int sphereTriangles;

    private static readonly List<RenderLight> gemLights = new();
    private static readonly RasterizerState noCull = new RasterizerState { CullMode = CullMode.None };
    private static readonly BlendState depthOnly = new BlendState { ColorWriteChannels = ColorWriteChannels.None };
    private static readonly BlendState additive = new BlendState
    {
        ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
        AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.One,
    };
    private static readonly DepthStencilState lightDepth = new DepthStencilState
    {
        DepthBufferEnable = true, DepthBufferWriteEnable = false, DepthBufferFunction = CompareFunction.LessEqual,
    };
    private static readonly System.Diagnostics.Stopwatch watch = new();

    /// <summary>The latest value, 0 (dark) .. 1 (fully lit).</summary>
    public static float Value { get; private set; }
    /// <summary>CPU time of the last Render call (submission and readback), in ms.</summary>
    public static double LastCpuMs { get; private set; }
    /// <summary>Of which the readback (GetData) took, in ms.</summary>
    public static double LastReadMs { get; private set; }
    /// <summary>The frame last read back (the two views side by side), for r_lightgem 3.</summary>
    public static Texture2D DebugTexture { get; private set; }
    /// <summary>Lights that touched the gem in the last Render call.</summary>
    public static int LastLightCount { get; private set; }

    /// <summary>
    /// Renders the gem for a white sphere of the given radius at <paramref name="center"/>, lit by
    /// every light in range (shadow maps included), and updates <see cref="Value"/> from the
    /// frame read back. Call once per frame after the scene's first light flush (the shadow maps
    /// of visible lights are then up to date); it leaves the scene target bound.
    /// </summary>
    public static void Render(Vector3 center, float radius)
    {
        if (Mode <= 0 || !InteractionRenderer.Enabled) { Value = 0f; LastCpuMs = LastReadMs = 0; return; }
        watch.Restart();
        HybridLighting.GemAt(center);   // the baked light at the gem (GemBase)

        var gd = MainEngine.Instance.GraphicsDevice;
        Ensure(gd);

        // Lights in range of the gem. Lights off screen still count (the player can stand under a
        // lamp while looking away), so their shadow maps are rendered on demand; parallel lights
        // only count when the view renders them, their map is fitted to the view.
        gemLights.Clear();
        var sphereBox = new BoundingBox(center - new Vector3(radius), center + new Vector3(radius));
        foreach (var light in LightManager.Lights)
        {
            if (!light.Enabled) continue;
            if (HybridLighting.SkipLive(light)) continue;   // baked lamps come in through GemBase
            if (light.FrameColor.X + light.FrameColor.Y + light.FrameColor.Z <= 1e-5f) continue;
            if (light.IsParallel) { if (light.VisibleThisFrame) gemLights.Add(light); continue; }
            if (!light.VisibleThisFrame)
            {
                light.Bounds = LightManager.ComputeBounds(light);
                if (!light.Bounds.Intersects(sphereBox)) continue;
                LightManager.EnsureFlood(light);
            }
            else if (!light.Bounds.Intersects(sphereBox)) continue;
            gemLights.Add(light);
        }
        LastLightCount = gemLights.Count;
        LightGemOwnShadow.RenderShadows(gemLights);   // our file: the player's body never shadows the gem (TDM)

        var oldBlend = gd.BlendState;
        var oldDepth = gd.DepthStencilState;
        var oldRaster = gd.RasterizerState;

        var target = targets[writeIndex];
        gd.SetRenderTarget(target);
        gd.Clear(ClearOptions.Target | ClearOptions.DepthBuffer, Color.Transparent, 1f, 0);

        var fx = (ShaderHandle)AssetManager.GetAsset("modelDefaultShader");
        fx.SetTechnique("Interaction");
        var world = Matrix.CreateScale(radius) * Matrix.CreateTranslation(center);
        fx.Param("World").SetValue(world);
        fx.Param("WorldInverseTranspose").SetValue(Matrix.Identity);
        fx.Param("MainTex").SetValue(RenderEngine.WhiteTexture);
        fx.Param("SpecTex").SetValue(RenderEngine.BlankSpecTexture);
        fx.Param("NormalTex").SetValue(RenderEngine.FlatNormalTexture);
        fx.Param("AlphaClip").SetValue(false);

        float extent = radius * 1.05f;
        var proj = Matrix.CreateOrthographic(2f * extent, 2f * extent, 0.01f, 4f * radius);
        gd.SetVertexBuffer(sphereVb);
        gd.Indices = sphereIb;
        gd.RasterizerState = noCull;

        for (int v = 0; v < 2; v++)
        {
            // Above looking down, then below looking up (TDM alternates these per frame).
            var eye = v == 0 ? center + Vector3.Up * (2f * radius) : center - Vector3.Up * (2f * radius);
            var view = Matrix.CreateLookAt(eye, center, Vector3.Forward);
            gd.Viewport = new Viewport(v * Half, 0, Half, Half);
            fx.Param("View").SetValue(view);
            fx.Param("Projection").SetValue(proj);
            fx.Param("cameraPos").SetValue(eye);

            // Depth first, so the sphere's back doesn't add to its front.
            gd.BlendState = depthOnly;
            gd.DepthStencilState = DepthStencilState.Default;
            if (gemLights.Count > 0) InteractionRenderer.ApplyLightUniforms(gemLights[0]);
            fx.ApplyPass(0);
            gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, sphereTriangles);

            gd.BlendState = additive;
            gd.DepthStencilState = lightDepth;
            foreach (var light in gemLights)
            {
                InteractionRenderer.ApplyLightUniforms(light);
                fx.ApplyPass(0);
                gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, sphereTriangles);
            }
        }

        gd.SetRenderTarget(RenderEngine.ScreenRenderTexture);
        gd.BlendState = oldBlend;
        gd.DepthStencilState = oldDepth;
        gd.RasterizerState = oldRaster;

        // Queue this frame's readback (it doesn't wait), then collect the one queued two frames ago.
        readbacks[writeIndex].Begin();
        framesRendered++;
        writeIndex = (writeIndex + 1) % Buffers;

        if (framesRendered >= Buffers)
        {
            int r = (writeIndex + 1) % Buffers;
            double before = watch.Elapsed.TotalMilliseconds;
            if (readbacks[r].End(readback))
            {
                DebugTexture = targets[r];
                Value = Analyze(readback);
            }
            LastReadMs = watch.Elapsed.TotalMilliseconds - before;
        }

        LastCpuMs = watch.Elapsed.TotalMilliseconds;
    }

    private static float Analyze(byte[] pixels)
    {
        Array.Clear(triangleSum, 0, triangleSum.Length);
        for (int y = 0; y < Half; y++)
        {
            for (int x = 0; x < 2 * Half; x++)
            {
                int half = x / Half;
                int tri = triangleOf[y * Half + (x % Half)];
                if (tri < 0) continue;
                int p = (y * 2 * Half + x) * 4;   // RGBA bytes
                // TDM's grey weights (LightGem.h:38-40).
                triangleSum[half * 4 + tri] += (0.299f * pixels[p] + 0.587f * pixels[p + 1] + 0.114f * pixels[p + 2]) / 255f;
            }
        }
        float best = 0f;
        for (int i = 0; i < 8; i++)
        {
            float mean = triangleSum[i] / Math.Max(1, triangleCount[i % 4]);
            if (mean > best) best = mean;
        }
        // The main ambient is flat and isn't a light pass: add it as the white sphere's grey.
        var a = LightManager.AmbientColor;
        best += HybridLighting.GemBase(a);   // the flat ambient, or on a baked map the baked lamps reaching the gem
        return MathHelper.Clamp(best, 0f, 1f);
    }

    private static void Ensure(GraphicsDevice gd)
    {
        if (targets != null) return;

        targets = new RenderTarget2D[Buffers];
        for (int i = 0; i < Buffers; i++)
            targets[i] = new RenderTarget2D(gd, 2 * Half, Half, false, SurfaceFormat.Color, DepthFormat.Depth16, 0, RenderTargetUsage.PreserveContents);
        readbacks = new AsyncReadback[Buffers];
        for (int i = 0; i < Buffers; i++) readbacks[i] = new AsyncReadback(targets[i]);
        readback = new byte[2 * Half * Half * 4];

        // TDM's four triangles of the image (LightGem.cpp:205-227), restricted to the sphere's disc.
        triangleOf = new int[Half * Half];
        float c = (Half - 1) * 0.5f;
        for (int y = 0; y < Half; y++)
            for (int x = 0; x < Half; x++)
            {
                int tri;
                if (y <= x && x + y >= Half - 1) tri = 0;
                else if (y < x) tri = 1;
                else if (y > Half - 1 - x) tri = 2;
                else tri = 3;
                bool inside = (x - c) * (x - c) + (y - c) * (y - c) <= DiscRadius * DiscRadius;
                triangleOf[y * Half + x] = inside ? tri : -1;
                if (inside) triangleCount[tri]++;
            }

        BuildSphere(gd, 16, 12);
    }

    /// <summary>A unit sphere in the model vertex layout, normals outward.</summary>
    private static void BuildSphere(GraphicsDevice gd, int slices, int stacks)
    {
        var verts = new List<VertexModelLightmapped>();
        var indices = new List<ushort>();
        for (int i = 0; i <= stacks; i++)
        {
            float phi = MathHelper.Pi * i / stacks;
            float y = MathF.Cos(phi), r = MathF.Sin(phi);
            for (int j = 0; j <= slices; j++)
            {
                float theta = MathHelper.TwoPi * j / slices;
                var n = new Vector3(r * MathF.Cos(theta), y, r * MathF.Sin(theta));
                var t = new Vector3(-MathF.Sin(theta), 0f, MathF.Cos(theta));
                var b = Vector3.Cross(n, t);
                verts.Add(new VertexModelLightmapped(n, n, t, b, new Vector2((float)j / slices, (float)i / stacks), Vector2.Zero));
            }
        }
        int ring = slices + 1;
        for (int i = 0; i < stacks; i++)
            for (int j = 0; j < slices; j++)
            {
                ushort a = (ushort)(i * ring + j), bq = (ushort)(a + 1);
                ushort cq = (ushort)((i + 1) * ring + j), d = (ushort)(cq + 1);
                indices.Add(a); indices.Add(cq); indices.Add(bq);
                indices.Add(bq); indices.Add(cq); indices.Add(d);
            }
        sphereVb = new VertexBuffer(gd, typeof(VertexModelLightmapped), verts.Count, BufferUsage.WriteOnly);
        sphereVb.SetData(verts.ToArray());
        sphereIb = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
        sphereIb.SetData(indices.ToArray());
        sphereTriangles = indices.Count / 3;
    }
}
