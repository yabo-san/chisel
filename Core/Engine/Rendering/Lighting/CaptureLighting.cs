using Engine.Entities;
using Engine.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Engine.Rendering.Lighting;

/// <summary>
/// Lit cubemap captures, spread over frames. Stock Chisel captures every env_cubemap at once with the base pass only
/// (the per-light passes record for the main view alone, RenderEngine.RenderWorld mainView), so on a live-lit map every
/// capture held the sky and black walls, and it shrank each capture to its six sizes by reading the 128-pixel faces back
/// six times and resizing on the CPU (CubemapMipmapGenerator.ScaleCube).
/// Here:
/// <list type="bullet">
/// <item>each face gets the main view's light setup for its own camera (lights it can see, then the per-light passes);
/// shadow maps are drawn once per capture, not once per face;</item>
/// <item>r_cubemap_faces_per_frame faces are drawn a frame (default 2), so a recapture costs a few small frames, however
/// many probes a map has, instead of one long one; the game hears <see cref="RuntimeProbes.Captured"/> when the sweep is
/// done;</item>
/// <item>the faces are read back once and halved down to 4 pixels (<see cref="BuildMips"/>).</item>
/// </list>
/// r_cubemap_lit 0 draws them unlit, as stock. The game turns the captures into light probes.
/// </summary>
public static class CaptureLighting
{
    public static readonly CVarBool Enabled = new CVarBool("r_cubemap_lit", true);
    public static readonly CVarInt FacesPerFrame = new CVarInt("r_cubemap_faces_per_frame", 2);

    /// <summary>True while a capture draws with light passes (RenderWorld's mainView for the capture).</summary>
    public static bool Lit => Enabled && InteractionRenderer.Enabled;

    /// <summary>A sweep over the map's cubemaps is under way (some captured, some not yet).</summary>
    public static bool Sweeping => next > 0 || face > 0 || pending != null;

    /// <summary>The faces of this frame's cubemap to draw (RenderEngine.CaptureCubemaps loops from FaceStart to FaceEnd).</summary>
    public static int FaceStart { get; private set; }
    public static int FaceEnd { get; private set; } = 6;

    /// <summary>
    /// What the next sweep captures, when the game chooses (only the probes of sectors a player
    /// is near, so a recapture costs the same on a big map as on a small one). null = every env_cubemap, as stock. An entry
    /// that is not one of the map's env_cubemaps is a probe only: its faces go to <see cref="RuntimeProbes.CubeCaptured"/>
    /// and no reflection textures are kept for it.
    /// </summary>
    public static List<EnvCubemap> Only;
    static List<EnvCubemap> sweep;

    static int next, face, frames;
    static bool firstFace;
    static EnvCubemap pending;   // all six faces drawn last frame, not read back yet
    static readonly List<EnvCubemap> batch = new();
    static readonly System.Diagnostics.Stopwatch watch = new();
    static double sweepMs, worstMs, shadowMs;
    static int faces;

    /// <summary>
    /// This frame's cubemap (one), whose faces FaceStart..FaceEnd get drawn. First, the cubemap finished last frame is read
    /// back: a readback waits for the GPU to finish what is queued, and at the start of a frame that is little, while in
    /// the frame that drew the faces it was those faces and everything before them (18 ms after a clock step, measured).
    /// </summary>
    internal static List<EnvCubemap> Batch(List<EnvCubemap> all, RenderTargetCube target)
    {
        watch.Restart();
        batch.Clear();
        frames++;
        if (pending != null)
        {
            bool keep = all.Contains(pending);   // an env_cubemap keeps its six sizes for reflections; a probe only its numbers
            var maps = BuildMips(target, 6, keep);
            if (keep)
            {
                if (pending.diffusionMaps != null) foreach (var map in pending.diffusionMaps) map?.Dispose();
                pending.diffusionMaps = maps;
            }
            RuntimeProbes.CubeCaptured?.Invoke(pending, probeFaces);
            pending = null;
            FaceStart = FaceEnd = 0;   // the readback is this frame's whole share: no faces on top of it
            return batch;
        }
        if (next == 0 && face == 0)
        {
            sweepMs = 0; worstMs = 0; shadowMs = 0; faces = 0; frames = 1;
            sweep = Only != null ? new List<EnvCubemap>(Only) : all;
            foreach (var gone in captureSunCache.Keys.Where(l => !LightManager.Contains(l)).ToList()) captureSunCache.Remove(gone);   // a new map
        }
        if (sweep.Count == 0) { FaceStart = FaceEnd = 0; return batch; }   // nothing chosen: no faces this frame
        batch.Add(sweep[next]);
        FaceStart = face;
        FaceEnd = Math.Min(6, face + Math.Max(1, FacesPerFrame.GetValue()));
        firstFace = true;
        // The sun's shadow map follows the view it is drawn for (ShadowMaps.ComputeParallelMatrices). For a capture it is
        // fitted once round the probe, every direction out to the sun shadow distance, and kept in a cache of the capture's
        // own: the probe's faces share it, and the main view's sun shadow is left as it was (no redraw on either side).
        SunFit = new BoundingSphere(sweep[next].Position, ShadowMaps.SunDistance.GetValue());
        foreach (var light in LightManager.Lights)
        {
            if (!light.IsParallel) continue;
            mainSunCache[light] = (light.ShadowCache, light.ShadowMapSize);
            light.ShadowCache = captureSunCache.TryGetValue(light, out var c) ? c : null;
            light.ShadowMapSize = SunSize.GetValue();
        }
        return batch;
    }

    /// <summary>The sun's shadow map in a capture: a 128-pixel face needs far less than the main view's 2048 (r_sunshadowsize).</summary>
    public static readonly CVarInt SunSize = new CVarInt("r_cubemap_sunshadowsize", 512);

    /// <summary>While a capture draws: the sun's shadow is fitted to this sphere instead of the view.</summary>
    internal static BoundingSphere? SunFit { get; private set; }
    static readonly Dictionary<RenderLight, (object cache, int size)> mainSunCache = new();
    static readonly Dictionary<RenderLight, object> captureSunCache = new();

    static void RestoreSun()
    {
        SunFit = null;
        foreach (var (light, main) in mainSunCache)
        {
            captureSunCache[light] = light.ShadowCache;
            light.ShadowCache = main.cache;
            light.ShadowMapSize = main.size;
        }
        mainSunCache.Clear();
    }

    /// <summary>After a cubemap's faces this frame: once all six are drawn, it waits for next frame's readback (Batch).</summary>
    internal static void FinishCube(EnvCubemap cube)
    {
        if (FaceEnd >= 6) pending = cube;
    }

    static readonly Color[][] probeFaces = new Color[6][];

    /// <summary>Called after this frame's faces: true while faces, cubemaps or a readback are left (the engine goes on next frame).</summary>
    internal static bool AfterBatch(List<EnvCubemap> all)
    {
        watch.Stop();
        sweepMs += watch.Elapsed.TotalMilliseconds;
        worstMs = Math.Max(worstMs, watch.Elapsed.TotalMilliseconds);
        if (batch.Count > 0)
        {
            face = FaceEnd;
            if (face >= 6) { face = 0; next++; }
        }
        int count = (sweep ?? all).Count;
        if (next < count || pending != null) return true;
        next = 0;
        if (faces > 0) System.Console.WriteLine($"[cubemaps] {count} captured{(Lit ? ", lit" : "")}, {faces} faces, {sweepMs:0.0} ms (worst frame {worstMs:0.0} ms, shadow maps {shadowMs:0.0} ms) over {frames} frames");
        RuntimeProbes.Captured?.Invoke();
        return false;
    }

    /// <summary>A face's view matrix is set, its render target not yet bound: lights (and, once a capture, shadow maps).</summary>
    internal static void BeginFace(int size)
    {
        faces++;
        if (!Lit) return;
        LightManager.PrepareFrame();
        var whole = new Rectangle(0, 0, size, size);   // the main view's scissors are in its own pixels: light the whole face
        foreach (var light in LightManager.VisibleLights) light.ScissorRect = whole;
        if (firstFace) InteractionRenderer.BeginFrame(); else InteractionRenderer.BeginView();
        firstFace = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ShadowMaps.RenderVisible(LightManager.VisibleLights);   // maps drawn already this frame are skipped
        shadowMs += sw.Elapsed.TotalMilliseconds;
        RenderEngine.ApplyFrameLighting();
    }

    /// <summary>This frame's batch done and the main view's matrices restored: the main view's lights and shadows again.</summary>
    internal static void End()
    {
        RestoreSun();
        if (!Lit) return;
        InteractionRenderer.BeginFrame();
        LightManager.PrepareFrame();
        RenderEngine.ApplyFrameLighting();
    }

    /// <summary>
    /// The six sizes a cubemap keeps (128 down to 4 pixels): the faces read back once, each size the average of 2x2 of the
    /// one above (a box mip; ScaleCube resized each size from 128 bilinearly, sampling a handful of pixels for the small ones).
    /// </summary>
    internal static TextureCube[] BuildMips(RenderTargetCube target, int count, bool keep = true)
    {
        var gd = MainEngine.Instance.GraphicsDevice;
        int size = target.Size;
        var maps = new TextureCube[count];
        for (int m = 0; keep && m < count; m++) maps[m] = new TextureCube(gd, Math.Max(1, size >> m), false, target.Format);
        var level = new Color[size * size];
        var half = new Color[(size / 2) * (size / 2)];
        for (int f = 0; f < 6; f++)
        {
            var face = (CubeMapFace)f;
            target.GetData(face, level);
            int s = size;
            maps[0]?.SetData(face, level);
            for (int m = 1; m < count; m++)
            {
                int h = Math.Max(1, s / 2);
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < h; x++)
                    {
                        Color a = level[(2 * y) * s + 2 * x], b = level[(2 * y) * s + 2 * x + 1];
                        Color c = level[(2 * y + 1) * s + 2 * x], d = level[(2 * y + 1) * s + 2 * x + 1];
                        half[y * h + x] = new Color((a.R + b.R + c.R + d.R + 2) >> 2, (a.G + b.G + c.G + d.G + 2) >> 2,
                                                    (a.B + b.B + c.B + d.B + 2) >> 2, (a.A + b.A + c.A + d.A + 2) >> 2);
                    }
                maps[m]?.SetData(face, 0, null, half, 0, h * h);
                if (h == RuntimeProbes.ProbeFaceSize) Array.Copy(half, probeFaces[f] ??= new Color[h * h], h * h);   // for the probes
                (level, half) = (half, level);   // the new size becomes the source of the next
                s = h;
            }
            if (level.Length != size * size) (level, half) = (half, level);
        }
        return keep ? maps : null;
    }
}
