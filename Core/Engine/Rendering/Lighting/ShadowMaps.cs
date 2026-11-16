using Engine.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rockwall;
using System;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

internal struct ShadowInfo
{
    public int Mode;              // 0 none, 1 2D, 2 cube
    public Matrix Matrix;
    public Vector4 Params;        // near, far, depth bias, normal offset
    public Texture2D Map2D;
    public TextureCube MapCube;
    // Dynamic-caster layer of a prelit light (same projection); the shader takes the min.
    public bool HasDynamic;
    public Texture2D DynMap2D;
    public TextureCube DynMapCube;
}

/// <summary>
/// Hard shadow maps, one per shadowed light (design-rulings.md: shadow maps, kept hard).
/// Spot lights get one perspective map, point lights a depth cube map (six faces), parallel
/// lights one orthographic map fitted to the view. This is TDM's r_shadows 2 path
/// (tdm/renderer/RenderSystem_init.cpp:159) and RBDOOM-3-BFG's shadow mapping
/// (rbdoom3bfg/neo/renderer/RenderBackend.cpp:1448), minus their soft filtering.
///
/// A light's map is kept between frames and only re-rendered when the light or something
/// inside it moved (static world never changes; animated models always count as moving).
///
/// Static/dynamic split, after Doom 3's prelight shadows: dmap precomputes each light's
/// shadows of the static world (dhewm3/neo/tools/compilers/dmap/usurface.cpp:995
/// Prelight, output.cpp:672 "_prelight_&lt;light&gt;"), and at runtime only moving entities get
/// per-frame shadows on top (renderer/tr_light.cpp:1022). Here a static light keeps a map of
/// the static casters (world, detail brushes, map props), re-rendered only when the light or
/// that geometry changes, plus a second layer with just the dynamic casters (characters,
/// physics props, brush entities), rendered when they're in range; the shader takes the
/// darker of the two. Lights that move (muzzle flash, flashlight, explosions) are fully
/// dynamic, like Doom 3's noPrelight lights (dmap/map.cpp:444-448).
/// </summary>
internal static partial class ShadowMaps
{
    public readonly static CVarBool Enabled = new CVarBool("r_shadows", true);
    public readonly static CVarBool Cache = new CVarBool("r_shadowcache", true);
    /// <summary>Static/dynamic split for static lights (Doom 3 prelight); 0 = one map with everything.</summary>
    public readonly static CVarBool SplitStatic = new CVarBool("r_shadowsplit", true);
    public readonly static CVarBool LinearCompare = new CVarBool("r_shadowfilter", true);
    /// <summary>Soft shadows (issue #78): taps per lookup, 1 = one hard compare; RBDOOM-3-BFG uses 16.</summary>
    public readonly static CVarInt Samples = new CVarInt("r_shadowsamples", 16);
    /// <summary>Soft shadow blur radius in shadow-map texels (TDM: at least a few, or the texels show).</summary>
    public readonly static CVarFloat Softness = new CVarFloat("r_shadowsoftness", 2.5f);
    public readonly static CVarInt SpotSize = new CVarInt("r_shadowmapsize", 1024);
    public readonly static CVarInt CubeSize = new CVarInt("r_shadowcubesize", 512);
    public readonly static CVarInt SunSize = new CVarInt("r_sunshadowsize", 2048);
    public readonly static CVarFloat SunDistance = new CVarFloat("r_sunshadowdistance", 48f);
    public readonly static CVarFloat SlopeBias = new CVarFloat("r_shadowslopebias", 1.5f);
    public readonly static CVarFloat NormalOffset = new CVarFloat("r_shadownormaloffset", 1.5f);
    public readonly static CVarFloat DepthBias = new CVarFloat("r_shadowdepthbias", 0.00002f);
    public readonly static CVarInt CacheBudgetMB = new CVarInt("r_shadowcachemb", 320);

    public readonly static CVarInt DebugCubeFace = new CVarInt("r_shadowdebugface", -1);
    private static RenderTarget2D debugFaceMap;
    public readonly static CVarBool ShowMap = new CVarBool("r_showshadowmap", false);

    /// <summary>Last rendered 2D shadow map (for r_showshadowmap).</summary>
    public static Texture2D DebugMap;

    private const float NearPlane = 0.05f;

    private sealed class LightShadow
    {
        public RenderTarget2D Map;
        public RenderTargetCube Cube;
        public RenderTarget2D DynMap;
        public RenderTargetCube DynCube;
        public int Size;
        public long ContentHash;
        public bool Valid;
        public bool Split;            // Map holds static casters only
        public long DynHash;
        public bool DynValid;
        /// <summary>Cube faces of the dynamic layer that held a caster when last drawn (the rest are clear).</summary>
        public readonly bool[] DynFaceUsed = new bool[6];
        public int LastUsedFrame;
        public ShadowInfo Info;
        public long Bytes;
    }

    private static readonly List<LightShadow> allocated = new();
    private static long allocatedBytes;
    private static int frame;

    private static RenderTarget2D dummy2D;
    private static RenderTargetCube dummyCube;

    public static Texture2D DummyMap2D => dummy2D ??= new RenderTarget2D(MainEngine.Instance.GraphicsDevice, 1, 1, false, SurfaceFormat.Depth24, DepthFormat.None);
    public static TextureCube DummyCube => dummyCube ??= new RenderTargetCube(MainEngine.Instance.GraphicsDevice, 1, false, SurfaceFormat.Depth24, DepthFormat.None);

    private static readonly RasterizerState shadowRaster = new RasterizerState { CullMode = CullMode.None };
    private static float appliedSlopeBias = float.NaN;
    private static RasterizerState biasedRaster = shadowRaster;

    static ShadowMaps()
    {
        LightManager.ReleaseLightResourcesHook += Release;
    }

    public static void BeginFrame()
    {
        frame++;
    }

    private static void Release(RenderLight light)
    {
        if (light.ShadowCache is LightShadow s) Free(s);
        light.ShadowCache = null;
    }

    private static void Free(LightShadow s)
    {
        s.Map?.Dispose();
        s.Cube?.Dispose();
        s.DynMap?.Dispose();
        s.DynCube?.Dispose();
        s.Map = null;
        s.Cube = null;
        s.DynMap = null;
        s.DynCube = null;
        s.Valid = false;
        s.DynValid = false;
        allocatedBytes -= s.Bytes;
        s.Bytes = 0;
        allocated.Remove(s);
    }

    public static ShadowInfo GetShadowInfo(RenderLight light)
    {
        if (!Enabled || !light.CastsShadows || light.Ambient || light.ShadowCache is not LightShadow s || !s.Valid || s.LastUsedFrame != frame)
            return new ShadowInfo { Matrix = Matrix.Identity };
        return s.Info;
    }

    private static bool WantsShadow(RenderLight light, bool requireVisible) =>
        Enabled && light.CastsShadows && !light.Ambient && (light.VisibleThisFrame || !requireVisible);

    /// <summary>
    /// Renders (or reuses) the shadow map of every visible shadowed light in the list. With
    /// <paramref name="requireVisible"/> off, lights culled from the view get maps too (the light
    /// gem needs the lamps around the player whether or not they're on screen).
    /// </summary>
    public static void RenderVisible(IReadOnlyList<RenderLight> lights, bool requireVisible = true)
    {
        if (!Enabled) return;
        ShaderBuilder.SetShadowFiltering(LinearCompare);

        var gd = MainEngine.Instance.GraphicsDevice;
        bool switched = false;

        if (appliedSlopeBias != SlopeBias)
        {
            appliedSlopeBias = SlopeBias;
            biasedRaster = new RasterizerState { CullMode = CullMode.None, SlopeScaleDepthBias = SlopeBias };
        }

        var oldBlend = gd.BlendState;
        var oldDepth = gd.DepthStencilState;
        var oldRaster = gd.RasterizerState;

        var cpuWatch = System.Diagnostics.Stopwatch.StartNew();
        using (RenderTimings.Section(TimingSection.ShadowMaps))
        {
            foreach (var light in lights)
            {
                if (!WantsShadow(light, requireVisible)) continue;
                if (light.ShadowCache is LightShadow existing && existing.LastUsedFrame == frame) continue; // second flush

                if (!switched)
                {
                    gd.BlendState = BlendState.Opaque;
                    gd.DepthStencilState = DepthStencilState.Default;
                }
                if (RenderLight(light)) switched = true;
            }

            if (switched)
            {
                gd.SetRenderTarget(RenderEngine.ScreenRenderTexture);
                RestoreMainViewParams();
            }

            EnforceBudget();
        }
        LightingStats.ShadowCpuMs += cpuWatch.Elapsed.TotalMilliseconds;

        gd.BlendState = oldBlend;
        gd.DepthStencilState = oldDepth;
        gd.RasterizerState = oldRaster;
    }

    /// <summary>Returns true if it switched render targets.</summary>
    private static bool RenderLight(RenderLight light)
    {
        var s = light.ShadowCache as LightShadow;
        if (s == null) { s = new LightShadow(); light.ShadowCache = s; }
        s.LastUsedFrame = frame;

        // KZ2 "Frankenstein" point light: one 2D map for its shadow cone (KZ2_Valient_GDC09.pdf p.4).
        bool cone = light.Type == RenderLightType.Point && (light.ShadowConeAngle > 0f || light.ShadowFovY > 0f);
        bool cube = light.Type == RenderLightType.Point && !cone;
        int size = light.ShadowMapSize > 0 ? light.ShadowMapSize : light.IsParallel ? SunSize : cube ? CubeSize : SpotSize;
        size = Math.Clamp(size, 64, 8192);

        if (s.Size != size || (cube ? s.Cube == null : s.Map == null))
        {
            Free(s);
            s.Size = size;
            var gd = MainEngine.Instance.GraphicsDevice;
            if (cube)
            {
                s.Cube = new RenderTargetCube(gd, size, false, SurfaceFormat.Depth24, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
                s.Bytes = (long)size * size * 4 * 6;
            }
            else
            {
                s.Map = new RenderTarget2D(gd, size, size, false, SurfaceFormat.Depth24, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
                s.Bytes = (long)size * size * 4;
            }
            allocated.Add(s);
            allocatedBytes += s.Bytes;
            s.Valid = false;
        }

        // Matrices
        Matrix view = Matrix.Identity, proj = Matrix.Identity;
        float near = NearPlane, far = Math.Max(light.Range, NearPlane * 2f);
        float texelWorld;

        if (light.IsParallel) ComputeParallelMatrices(light, size, out view, out proj, out texelWorld, out near, out far);
        else if (!cube)
        {
            var dir = Vector3.Normalize(light.Direction);
            var up = MathF.Abs(dir.Y) > 0.99f ? Vector3.Forward : Vector3.Up;
            if (light.ShadowFovY > 0f && light.ShadowUp.LengthSquared() > 0.5f) up = light.ShadowUp;
            view = Matrix.CreateLookAt(light.Position, light.Position + dir, up);
            if (light.Type == RenderLightType.Point && light.ShadowFovY > 0f)
            {
                // Rectangular frustum (the player's flash, matched to the camera).
                float fovY = MathHelper.Clamp(MathHelper.ToRadians(light.ShadowFovY), 0.05f, MathHelper.Pi - 0.05f);
                float aspect = MathF.Max(light.ShadowAspect, 0.05f);
                proj = Matrix.CreatePerspectiveFieldOfView(fovY, aspect, near, far);
                texelWorld = 2f * MathF.Tan(fovY * 0.5f) * MathF.Max(aspect, 1f) / size;
            }
            else
            {
                float halfAngle = cone ? light.ShadowConeAngle : light.SpotAngle;
                float fov = MathHelper.Clamp(MathHelper.ToRadians(halfAngle * 2f + 2f), 0.05f, MathHelper.Pi - 0.05f);
                proj = Matrix.CreatePerspectiveFieldOfView(fov, 1f, near, far);
                texelWorld = 2f * MathF.Tan(fov * 0.5f) / size;   // per unit of distance from the light
            }
        }
        else
        {
            // Six 90-degree faces; the same projection the shader inverts in LightShadow().
            proj = Matrix.CreatePerspectiveFieldOfView(MathHelper.PiOver2, 1f, near, far);
            texelWorld = 2f / size;                             // per unit of distance from the light
        }

        var info = new ShadowInfo
        {
            Mode = cube ? 2 : cone ? 3 : 1,
            Matrix = view * proj,
            Params = new Vector4(near, far, DepthBias, texelWorld * NormalOffset),
            Map2D = s.Map,
            MapCube = s.Cube,
        };
        s.Info = info;

        // Gather casters and decide whether the cached maps are still good.
        GatherCasters(light, out long staticHash, out long dynHash, out bool animated);
        staticHash = staticHash * 31 + info.Matrix.GetHashCode();
        staticHash = staticHash * 31 + size;

        // Prelight split for lights that don't move (Doom 3 noPrelight lights stay fully dynamic).
        bool split = SplitStatic && light.IsStatic;
        if (split)
        {
            bool switchedTargets = false;
            if (!(Cache && s.Valid && s.Split && staticHash == s.ContentHash))
            {
                RenderLayer(light, s, cube, view, proj, size, dynamicLayer: false);
                s.ContentHash = staticHash;
                s.Valid = true;
                s.Split = true;
                LightingStats.ShadowStaticRendered++;
                switchedTargets = true;
            }

            bool hasDynamic = casterModels.Count > 0 || casterBrushes.Count > 0;
            if (hasDynamic)
            {
                EnsureDynamicTarget(s, cube, size);
                long dh = dynHash * 31 + staticHash;
                if (!(Cache && s.DynValid && !animated && dh == s.DynHash))
                {
                    RenderLayer(light, s, cube, view, proj, size, dynamicLayer: true);
                    s.DynHash = dh;
                    s.DynValid = true;
                    LightingStats.ShadowDynamicRendered++;
                    switchedTargets = true;
                }
            }
            s.Info.HasDynamic = hasDynamic;
            s.Info.DynMap2D = hasDynamic ? s.DynMap : null;
            s.Info.DynMapCube = hasDynamic ? s.DynCube : null;

            if (switchedTargets) LightingStats.ShadowMapsRendered++; else LightingStats.ShadowMapsCached++;
            return switchedTargets;
        }

        long hash = staticHash * 31 + dynHash;
        if (Cache && s.Valid && !s.Split && !animated && hash == s.ContentHash)
        {
            LightingStats.ShadowMapsCached++;
            return false;
        }
        s.Split = false;

        var gdev = MainEngine.Instance.GraphicsDevice;
        if (cube && DebugCubeFace >= 0)
        {
            // Debug: render one face's view into a 2D map so r_showshadowmap can show it.
            debugFaceMap ??= new RenderTarget2D(gdev, size, size, false, SurfaceFormat.Depth24, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            var fv = CubeFaceView(light.Position, DebugCubeFace);
            gdev.SetRenderTarget(debugFaceMap);
            gdev.Clear(ClearOptions.DepthBuffer, Color.White, 1f, 0);
            DrawCasters(light, fv, proj, new BoundingFrustum(fv * proj), true, true);
            DebugMap = debugFaceMap;
        }
        if (cube)
        {
            for (int face = 0; face < 6; face++)
            {
                var faceView = CubeFaceView(light.Position, face);
                gdev.SetRenderTarget(s.Cube, (CubeMapFace)face);
                gdev.Clear(ClearOptions.DepthBuffer, Color.White, 1f, 0);
                DrawCasters(light, faceView, proj, new BoundingFrustum(faceView * proj), true, true);
            }
        }
        else
        {
            gdev.SetRenderTarget(s.Map);
            gdev.Clear(ClearOptions.DepthBuffer, Color.White, 1f, 0);
            DrawCasters(light, view, proj, new BoundingFrustum(view * proj), true, true);
            DebugMap = s.Map;
        }

        s.ContentHash = hash;
        s.Valid = true;
        s.Info.HasDynamic = false;
        s.Info.DynMap2D = null;
        s.Info.DynMapCube = null;
        LightingStats.ShadowMapsRendered++;
        return true;
    }

    private static void EnsureDynamicTarget(LightShadow s, bool cube, int size)
    {
        if (cube ? s.DynCube != null : s.DynMap != null) return;
        var gd = MainEngine.Instance.GraphicsDevice;
        long bytes;
        if (cube)
        {
            s.DynCube = new RenderTargetCube(gd, size, false, SurfaceFormat.Depth24, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            bytes = (long)size * size * 4 * 6;
        }
        else
        {
            s.DynMap = new RenderTarget2D(gd, size, size, false, SurfaceFormat.Depth24, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            bytes = (long)size * size * 4;
        }
        s.Bytes += bytes;
        allocatedBytes += bytes;
        s.DynValid = false;
        Array.Fill(s.DynFaceUsed, true);   // a new target: clear every face once
    }

    /// <summary>Renders one layer of a split light: its static casters, or its dynamic ones.</summary>
    private static void RenderLayer(RenderLight light, LightShadow s, bool cube, Matrix view, Matrix proj, int size, bool dynamicLayer)
    {
        var gdev = MainEngine.Instance.GraphicsDevice;
        if (cube)
        {
            var target = dynamicLayer ? s.DynCube : s.Cube;
            for (int face = 0; face < 6; face++)
            {
                var faceView = CubeFaceView(light.Position, face);
                var faceFrustum = new BoundingFrustum(faceView * proj);
                if (dynamicLayer)
                {
                    // Only the faces a moving caster is in (or was in, to clear it) are redrawn:
                    // a guard under a street lamp is in one or two of its six.
                    bool used = AnyDynamicCaster(faceFrustum);
                    bool wasUsed = s.DynFaceUsed[face];
                    s.DynFaceUsed[face] = used;
                    if (!used && !wasUsed && UseFaceSkip) { LightingStats.ShadowFacesSkipped++; continue; }
                }
                gdev.SetRenderTarget(target, (CubeMapFace)face);
                gdev.Clear(ClearOptions.DepthBuffer, Color.White, 1f, 0);
                DrawCasters(light, faceView, proj, faceFrustum, !dynamicLayer, dynamicLayer);
            }
        }
        else
        {
            var target = dynamicLayer ? s.DynMap : s.Map;
            gdev.SetRenderTarget(target);
            gdev.Clear(ClearOptions.DepthBuffer, Color.White, 1f, 0);
            DrawCasters(light, view, proj, new BoundingFrustum(view * proj), !dynamicLayer, dynamicLayer);
            if (!dynamicLayer) DebugMap = s.Map;
        }
    }

    /// <summary>
    /// View matrix for one cube face, laid out so that the face's image matches what GL's cube
    /// lookup expects for this direction (GL spec, table 8.19), given that MonoGame renders render
    /// targets upside down. Culling is off for shadows, so the mirrored handedness doesn't matter.
    /// </summary>
    private static Matrix CubeFaceView(Vector3 p, int face)
    {
        Vector3 d, r, u;
        switch (face)
        {
            case 0: d = Vector3.UnitX; r = -Vector3.UnitZ; u = Vector3.UnitY; break;   // +X
            case 1: d = -Vector3.UnitX; r = Vector3.UnitZ; u = Vector3.UnitY; break;   // -X
            case 2: d = Vector3.UnitY; r = Vector3.UnitX; u = -Vector3.UnitZ; break;   // +Y
            case 3: d = -Vector3.UnitY; r = Vector3.UnitX; u = Vector3.UnitZ; break;   // -Y
            case 4: d = Vector3.UnitZ; r = Vector3.UnitX; u = Vector3.UnitY; break;    // +Z
            default: d = -Vector3.UnitZ; r = -Vector3.UnitX; u = Vector3.UnitY; break; // -Z
        }
        var z = -d;
        return new Matrix(
            r.X, u.X, z.X, 0,
            r.Y, u.Y, z.Y, 0,
            r.Z, u.Z, z.Z, 0,
            -Vector3.Dot(r, p), -Vector3.Dot(u, p), -Vector3.Dot(z, p), 1);
    }

    /// <summary>
    /// Orthographic map around the part of the view frustum within r_sunshadowdistance, snapped to
    /// whole texels so it doesn't swim as the camera moves.
    /// </summary>
    private static void ComputeParallelMatrices(RenderLight light, int size, out Matrix view, out Matrix proj, out float texelWorld, out float near, out float far)
    {
        float dist = Math.Max(SunDistance, 4f);
        var camView = RenderEngine.ViewMatrix;
        var camProj = RenderEngine.ProjectionMatrix;

        // Rebuild the camera projection with a far plane at the shadow distance.
        float fovY = 2f * MathF.Atan(1f / camProj.M22);
        float aspect = camProj.M22 / camProj.M11;
        var slice = new BoundingFrustum(camView * Matrix.CreatePerspectiveFieldOfView(fovY, aspect, 0.1f, dist));
        var corners = slice.GetCorners();
        var sphere = BoundingSphere.CreateFromPoints(corners);
        if (CaptureLighting.SunFit is BoundingSphere fit) sphere = fit;   // a cubemap capture: every direction round the probe
        float radius = MathF.Ceiling(sphere.Radius);

        var dir = Vector3.Normalize(light.Direction);
        var up = MathF.Abs(dir.Y) > 0.99f ? Vector3.Forward : Vector3.Up;
        var lightRot = Matrix.CreateLookAt(Vector3.Zero, dir, up);

        // Snap the centre to the texel grid in light space.
        texelWorld = 2f * radius / size;
        var centerLS = Vector3.Transform(sphere.Center, lightRot);
        centerLS.X = MathF.Floor(centerLS.X / texelWorld) * texelWorld;
        centerLS.Y = MathF.Floor(centerLS.Y / texelWorld) * texelWorld;
        var center = Vector3.Transform(centerLS, Matrix.Invert(lightRot));

        const float backDistance = 400f; // casters far up-sun of the view still shadow it
        view = Matrix.CreateLookAt(center - dir * backDistance, center, up);
        near = 1f;
        far = backDistance + radius;
        proj = Matrix.CreateOrthographic(2f * radius, 2f * radius, near, far);
    }

    // ---- casters ----

    private static readonly List<int> casterBrushes = new();     // dynamic: brush entities (indices into InteractionRenderer.Brushes)
    private static readonly List<int> staticBrushes = new();     // static: world brushes drawn per brush (the same)
    private static readonly List<int> casterModels = new();
    private static readonly List<int> staticModels = new();    // models flagged StaticCaster: in the cached layer
    private static readonly List<RenderableMapModel> casterProps = new();

    private static bool IsMainCameraDraw(in InteractionRenderer.ModelRecord r) =>
        r.View == RenderEngine.ViewMatrix && r.Projection == RenderEngine.ProjectionMatrix;

    private static bool Suppressed(RenderLight light, object model, object owner) =>
        light.NoShadowCasters.Count > 0 && (light.NoShadowCasters.Contains(model) || (owner != null && light.NoShadowCasters.Contains(owner)));

    /// <summary>
    /// Collects the light's casters: static ones (world, detail brushes, map props, and on maps
    /// without vis the world brushes) into staticHash, dynamic ones (models, brush entities)
    /// into casterModels / casterBrushes and dynHash.
    /// </summary>
    private static void GatherCasters(RenderLight light, out long staticHash, out long dynHash, out bool animated)
    {
        casterBrushes.Clear();
        staticBrushes.Clear();
        casterModels.Clear();
        staticModels.Clear();
        casterProps.Clear();
        animated = false;
        long hash = 17;
        long sHash = 17;

        var bounds = light.Bounds;
        var models = InteractionRenderer.Models;
        for (int i = 0; i < models.Count; i++)
        {
            var r = models[i];
            // The view weapon is drawn with its own projection and never casts (Doom 3 noShadow).
            if (!r.ShadowOnly && !IsMainCameraDraw(r)) continue;
            if (!light.IsParallel && !r.Bounds.Intersects(bounds)) continue;
            if (Suppressed(light, r.Model, r.Owner)) continue;
            if (SplitStatic && light.IsStatic && r.Model.StaticCaster && !r.Model.IsAnimated)
            {
                staticModels.Add(i);
                sHash = sHash * 31 + r.World.GetHashCode();
                continue;
            }
            if (!r.ShadowOnly && !ShadowReachesView(light, r.Bounds)) { LightingStats.CastersCulled++; continue; }
            casterModels.Add(i);
            hash = hash * 31 + r.World.GetHashCode();
            hash = hash * 31 + r.Model.Transform.GetHashCode();
            if (r.Model.IsAnimated) animated = true;
        }

        var brushes = InteractionRenderer.Brushes;
        for (int i = 0; i < brushes.Count; i++)
        {
            int brush = brushes[i].Brush;
            if (MainEngine.LoadedMapHasVis && GlobalMapData.ActiveMap.Brushes[brush].IsDetail) continue;   // already in the static casters
            if (!light.IsParallel && !brushes[i].Bounds.Intersects(bounds)) continue;
            var mapBrush = GlobalMapData.ActiveMap.Brushes[brush];
            var entity = mapBrush.Entity;
            if (entity != null && Suppressed(light, entity, entity)) continue;
            if (!mapBrush.IsEntity || mapBrush.IsDetail)
            {
                // World brushes drawn per brush (maps without vis): static casters.
                staticBrushes.Add(i);
                sHash = sHash * 31 + brush;
                continue;
            }
            if (!ShadowReachesView(light, brushes[i].Bounds)) { LightingStats.CastersCulled++; continue; }
            casterBrushes.Add(i);
            hash = hash * 31 + RenderEngine.GetBrushTransform(brush).GetHashCode();
        }

        foreach (var leaf in InteractionRenderer.GetLitLeaves(light, forShadows: true))
        {
            var props = MapModelManager.GetModelsAtLeaf(leaf);
            if (props == null) continue;
            foreach (var p in props)
                if (!GlobalMapData.LoadedMaterials[p.MaterialID].Transparent) casterProps.Add(p);
        }
        sHash = sHash * 31 + casterProps.Count;
        staticHash = sHash;
        dynHash = hash;
    }

    private static void DrawCasters(RenderLight light, Matrix view, Matrix proj, BoundingFrustum frustum, bool drawStatic, bool drawDynamic)
    {
        var gd = MainEngine.Instance.GraphicsDevice;
        var world = MainEngine.Instance.WorldShader;

        world.SetTechnique("DepthOnly");
        world.Param("View").SetValue(view);
        world.Param("Projection").SetValue(proj);

        if (drawStatic) DrawStaticCasters(light, view, proj, frustum);
        if (!drawDynamic) return;

        // Brush entities (doors, movers).
        var brushes = InteractionRenderer.Brushes;
        foreach (var i in casterBrushes)
        {
            if (frustum.Contains(brushes[i].Bounds) == ContainmentType.Disjoint) continue;
            RenderEngine.DrawBrushLightPass(brushes[i].Brush, true, biasedRaster, biasedRaster);
        }

        // Models (NPCs, props, physics objects), including ones off screen: rigid copies instanced.
        DrawModelCasters(casterModels, view, proj, frustum);
    }

    private static void DrawStaticCasters(RenderLight light, Matrix view, Matrix proj, BoundingFrustum frustum)
    {
        var gd = MainEngine.Instance.GraphicsDevice;
        var world = MainEngine.Instance.WorldShader;

        // Static world.
        IndexBuffer ib;
        int count;
        if (light.IsParallel) ib = LightWorldGeometry.GetAllWorld(out count);
        else
        {
            var geometry = LightWorldGeometry.Get(light);
            ib = geometry?.Casters;
            count = geometry?.CasterIndexCount ?? 0;
        }

        world.SetTechnique("DepthOnly");
        world.Param("View").SetValue(view);
        world.Param("Projection").SetValue(proj);

        if (ib != null && count > 0 && BrushHulls.VertexBuffer != null)
        {
            world.Param("World").SetValue(Matrix.Identity);
            gd.RasterizerState = biasedRaster;
            gd.SetVertexBuffer(BrushHulls.VertexBuffer);
            gd.Indices = ib;
            world.ApplyPass(0);
            gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, count / 3);
            LightingStats.CountDraw(true);
        }

        // World brushes of maps without vis.
        var brushes = InteractionRenderer.Brushes;
        foreach (var i in staticBrushes)
        {
            if (frustum.Contains(brushes[i].Bounds) == ContainmentType.Disjoint) continue;
            RenderEngine.DrawBrushLightPass(brushes[i].Brush, true, biasedRaster, biasedRaster);
        }

        // Models that stay put (trees and the like): drawn with the static layer.
        DrawModelCasters(staticModels, view, proj, frustum);
        world.SetTechnique("DepthOnly");
        world.Param("View").SetValue(view);
        world.Param("Projection").SetValue(proj);

        // Static map props.
        if (casterProps.Count > 0)
        {
            var prop = MainEngine.Instance.PropModelShader;
            prop.SetTechnique("ShadowDepth");
            prop.Param("World").SetValue(Matrix.Identity);
            prop.Param("View").SetValue(view);
            prop.Param("Projection").SetValue(proj);
            gd.RasterizerState = biasedRaster;
            foreach (var p in casterProps)
            {
                prop.Param("MainTex").SetValue(GlobalMapData.LoadedMaterials[p.MaterialID].Texture ?? RenderEngine.WhiteTexture);
                gd.SetVertexBuffer(p.VertexBuffer);
                gd.Indices = p.IndexBuffer;
                prop.ApplyPass(0);
                gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, p.PrimitiveCount);
                LightingStats.CountDraw(true);
            }
        }
    }

    /// <summary>r_shadowcastercull: drop moving casters whose shadow can't reach the view (Doom 3's interaction culling).</summary>
    public readonly static CVarBool CasterViewCull = new CVarBool("r_shadowcastercull", true);
    private static readonly Vector3[] cornerScratch = new Vector3[8];

    /// <summary>
    /// Doom 3's idInteraction::CullInteractionByViewFrustum (dhewm3/neo/renderer/Interaction.cpp:768):
    /// the caster's bounds projected away from the light to the edge of its volume make the space its
    /// shadow can fall in; if that misses the view frustum, the caster is left out of this light's
    /// dynamic layer, so a car or guard moving where its shadow can't be seen doesn't make the map
    /// redraw. Here the shadow space is an axis-aligned box (conservative). It's kept anyway when it
    /// reaches the camera, so the player's own surroundings (the light gem) are never affected.
    /// </summary>
    private static bool ShadowReachesView(RenderLight light, BoundingBox caster)
    {
        if (!CasterViewCull) return true;
        var frustum = RenderEngine.CameraBoundingFrustum;
        if (frustum == null) return true;

        caster.GetCorners(cornerScratch);
        var min = caster.Min;
        var max = caster.Max;
        if (light.IsParallel)
        {
            var d = Vector3.Normalize(light.Direction) * 200f;
            for (int c = 0; c < 8; c++)
            {
                min = Vector3.Min(min, cornerScratch[c] + d);
                max = Vector3.Max(max, cornerScratch[c] + d);
            }
        }
        else
        {
            if (caster.Contains(light.Position) != ContainmentType.Disjoint) return true;
            float reach = MathF.Max(light.Range, 0.1f) * 1.75f;   // past the light volume's corners
            for (int c = 0; c < 8; c++)
            {
                var d = cornerScratch[c] - light.Position;
                var p = light.Position + Vector3.Normalize(d) * reach;
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            // ConstrainToBox: no farther than the light reaches
            var lands = LightManager.ReceiverBounds(light);   // where its light lands (not under the ground)
            min = Vector3.Max(min, lands.Min);
            max = Vector3.Min(max, lands.Max);
            if (min.X > max.X || min.Y > max.Y || min.Z > max.Z) return false;
        }
        var shadow = new BoundingBox(min, max);
        if (shadow.Contains(new BoundingSphere(RenderEngine.CameraPosition, 2f)) != ContainmentType.Disjoint) return true;
        if (frustum.Contains(shadow) == ContainmentType.Disjoint) return false;
        // all of the space its shadow can fall in is behind a building
        return !BoxOcclusion.IsOccluded(shadow, 1);
    }

    /// <summary>r_shadowfaceskip: a dynamic cube layer skips faces no moving caster is in (0 = draw all six).</summary>
    public readonly static CVarBool UseFaceSkip = new CVarBool("r_shadowfaceskip", true);

    private static bool AnyDynamicCaster(BoundingFrustum frustum)
    {
        var models = InteractionRenderer.Models;
        foreach (var i in casterModels)
            if (frustum.Contains(models[i].Bounds) != ContainmentType.Disjoint) return true;
        var brushes = InteractionRenderer.Brushes;
        foreach (var i in casterBrushes)
            if (frustum.Contains(brushes[i].Bounds) != ContainmentType.Disjoint) return true;
        return false;
    }

    private static readonly List<int> faceCasters = new();

    private static void DrawModelCasters(List<int> which, Matrix view, Matrix proj, BoundingFrustum frustum)
    {
        var models = InteractionRenderer.Models;
        faceCasters.Clear();
        foreach (var i in which)
            if (frustum.Contains(models[i].Bounds) != ContainmentType.Disjoint) faceCasters.Add(i);
        ModelInstancing.Draw(true, view, proj, models, faceCasters, biasedRaster, biasedRaster);
    }

    private static void RestoreMainViewParams()
    {
        var world = MainEngine.Instance.WorldShader;
        world.Param("View").SetValue(RenderEngine.ViewMatrix);
        world.Param("Projection").SetValue(RenderEngine.ProjectionMatrix);
        var prop = MainEngine.Instance.PropModelShader;
        prop.Param("View").SetValue(RenderEngine.ViewMatrix);
        prop.Param("Projection").SetValue(RenderEngine.ProjectionMatrix);
        prop.SetTechnique("BasicColorDrawing");
    }

    /// <summary>Frees the least recently used maps once the cache passes its memory budget.</summary>
    private static void EnforceBudget()
    {
        long budget = (long)Math.Max(CacheBudgetMB, 16) * 1024 * 1024;
        if (allocatedBytes <= budget) return;

        allocated.Sort((a, b) => a.LastUsedFrame.CompareTo(b.LastUsedFrame));
        for (int i = 0; i < allocated.Count && allocatedBytes > budget;)
        {
            var s = allocated[i];
            if (s.LastUsedFrame == frame) { i++; continue; }
            Free(s); // removes from the list
        }
    }
}
