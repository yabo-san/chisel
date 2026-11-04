using Chisel.Utils;
using Engine.Utils;
using Microsoft.Xna.Framework;
using Rockwall;
using System;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

/// <summary>
/// The light list. Replaces the old fixed array of eight realtime lights: any number of lights
/// can exist, and each frame only the ones the camera can see are drawn, each one clipped to the
/// leaves it reaches through portals and to its screen rectangle
/// (Doom 3 frontend light culling: dhewm3/neo/renderer/tr_light.cpp R_AddLightSurfaces).
/// </summary>
public static class LightManager
{
    public readonly static CVarBool DrawLights = new CVarBool("r_lights", true);
    public readonly static CVarBool UseScissor = new CVarBool("r_lightscissor", true);
    /// <summary>
    /// Legacy: use the compiler's baked lightmaps / SH probes instead of per-light passes. Off:
    /// every light is dynamic (design-rulings.md, nothing baked). Only maps compiled with
    /// bakeLighting=true have lightmaps to show.
    /// </summary>
    public readonly static CVarBool BakedLighting = new CVarBool("r_bakedlighting", false);
    public readonly static CVarBool TestLightOnly = new CVarBool("r_testlightonly", false);
    public readonly static CVarInt Solo = new CVarInt("r_lightsolo", -1);
    /// <summary>Debug: draw only one type of light (0 point, 1 spot, 2 parallel); -1 = all.</summary>
    public readonly static CVarInt SoloType = new CVarInt("r_lightsolotype", -1);

    /// <summary>Lights per transparent/decal/particle draw that use the forward fallback.</summary>
    public const int MaxForwardLights = 8;

    private static readonly List<RenderLight> lights = new();
    private static readonly List<RenderLight> visibleLights = new();
    /// <summary>Lights in view but wholly behind an occluder: no passes, but transparent surfaces'
    /// forward lights are still chosen from them as before (so their look doesn't change).</summary>
    private static readonly List<RenderLight> occludedLights = new();
    private static readonly List<RenderLight> forwardCandidates = new();
    private static readonly List<RenderLight> forwardLights = new();

    public static IReadOnlyList<RenderLight> Lights => lights;
    public static IReadOnlyList<RenderLight> VisibleLights => visibleLights;
    public static IReadOnlyList<RenderLight> ForwardLights => forwardLights;

    /// <summary>The main ambient colour applied to every surface this frame (TDM ambient_world).</summary>
    public static Vector3 AmbientColor = new Vector3(0.02f);

    private static BoundingBox[] leafBounds = Array.Empty<BoundingBox>();
    private static int mapGeneration;

    public static int MapGeneration => mapGeneration;

    public static readonly Vector4[] ForwardPositions = new Vector4[MaxForwardLights];
    public static readonly Vector4[] ForwardColors = new Vector4[MaxForwardLights];
    public static readonly Vector4[] ForwardSpotData = new Vector4[MaxForwardLights];
    public static int ForwardCount;

    static LightManager()
    {
        // Make sure the lighting cvars exist even if the first map loads before anything draws.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(InteractionRenderer).TypeHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(ShadowMaps).TypeHandle);
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(LightGem).TypeHandle);
    }

    private static RenderLight testLight;

    /// <summary>
    /// Dev: "r_testlight x y z [range] [r g b] [spot yaw pitch angle]" places (or moves) one
    /// dynamic test light; "r_testlight off" removes it.
    /// </summary>
    public static Engine.Console.CommandBinding cTestLight = new Engine.Console.CommandBinding("r_testlight", (string[] args) =>
    {
        if (args == null || args.Length == 0) return;
        if (args[0] == "off") { Remove(testLight); testLight = null; return; }
        if (args[0] == "trace")
        {
            var a = new Vector3(F(1, 0), F(2, 0), F(3, 0));
            var b = new Vector3(F(4, 0), F(5, 0), F(6, 0));
            foreach (var (brush, t) in BrushHulls.Trace(a, b))
                System.Console.WriteLine($"hit brush {brush} at t={t} bounds={GlobalMapData.ActiveMap.BrushBounds[brush]} faces={GlobalMapData.ActiveMap.Brushes[brush].Faces.Length}");
            return;
        }
        if (args[0] == "inside")
        {
            var pt = new Vector3(F(1, 0), F(2, 0), F(3, 0));
            var bb = GlobalMapData.ActiveMap.BrushBounds;
            for (int b = 0; b < bb.Length; b++)
            {
                var grown = new BoundingBox(bb[b].Min - new Vector3(1f), bb[b].Max + new Vector3(1f));
                if (grown.Contains(pt) == ContainmentType.Disjoint) continue;
                var br = GlobalMapData.ActiveMap.Brushes[b];
                System.Console.WriteLine($"brush {b} bounds={bb[b]} faces={br.Faces.Length} entity={br.IsEntity} detail={br.IsDetail} sky={br.IsSkybox} clip={br.IsClip} mat={br.Faces[0].MaterialName}");
            }
            return;
        }
        if (args[0] == "brush")
        {
            int b = int.Parse(args[1]);
            var br = GlobalMapData.ActiveMap.Brushes[b];
            System.Console.WriteLine($"brush {b} pos={br.Position} bounds={GlobalMapData.ActiveMap.BrushBounds[b]} verts={br.Vertices.Length} entity={br.IsEntity}");
            foreach (var f in br.Faces)
            {
                var sb = new System.Text.StringBuilder();
                foreach (var i in f.Indices ?? Array.Empty<int>()) sb.Append(br.Vertices[i]).Append(' ');
                System.Console.WriteLine($"  face n={f.Normal} drawn={f.Drawn} idx={f.Indices?.Length ?? -1} plane={f.Plane} mat={f.MaterialName} {sb}");
            }
            return;
        }
        if (args[0] == "info")
        {
            foreach (var l in lights)
            {
                if (args.Length > 1 && l != testLight) continue;
                var g = l.GeometryCache as LightWorldGeometry;
                System.Console.WriteLine($"light {l.Name ?? "-"} {l.Type} pos={l.Position} range={l.Range} visible={l.VisibleThisFrame} color={l.FrameColor} " +
                    $"leaves={l.Leaves.Count} startLeaf={(MainEngine.LoadedMapHasVis ? BSPRoot.Traverse(l.Position) : 0)} " +
                    $"litIdx={g?.Lit?.IndexCount ?? 0} ranges={g?.LitRanges.Count ?? 0} casters={g?.CasterIndexCount ?? 0} scissor={l.ScissorRect}");
            }
            return;
        }

        float F(int i, float fallback) => args.Length > i ? float.Parse(args[i], System.Globalization.CultureInfo.InvariantCulture) : fallback;
        testLight ??= new RenderLight { Name = "r_testlight" };
        testLight.Position = new Vector3(F(0, 0), F(1, 0), F(2, 0));
        testLight.Range = F(3, 10f);
        testLight.Color = new Vector3(F(4, 1f), F(5, 1f), F(6, 1f));
        testLight.Intensity = 1f;
        if (args.Length > 9)
        {
            testLight.Type = RenderLightType.Spot;
            testLight.Direction = Matrix.CreateFromYawPitchRoll(MathHelper.ToRadians(F(7, 0)), MathHelper.ToRadians(F(8, 0)), 0).Forward;
            testLight.SpotAngle = F(9, 45f);
            testLight.InnerAngle = testLight.SpotAngle * 0.75f;
        }
        else testLight.Type = RenderLightType.Point;
        Add(testLight);
    });

    public static RenderLight Add(RenderLight light)
    {
        if (light != null && !lights.Contains(light)) lights.Add(light);
        return light;
    }

    public static void Remove(RenderLight light)
    {
        if (light == null) return;
        lights.Remove(light);
        visibleLights.Remove(light);
        occludedLights.Remove(light);
        forwardCandidates.Remove(light);
        forwardLights.Remove(light);
        ReleaseLightResources(light);
    }

    public static bool Contains(RenderLight light) => light != null && lights.Contains(light);

    /// <summary>Drops every light. Called when a map starts loading.</summary>
    public static void Clear()
    {
        foreach (var l in lights) ReleaseLightResources(l);
        lights.Clear();
        AmbientLighting.Clear();
        visibleLights.Clear();
        occludedLights.Clear();
        forwardCandidates.Clear();
        forwardLights.Clear();
    }

    internal static Action<RenderLight> ReleaseLightResourcesHook;

    private static void ReleaseLightResources(RenderLight light)
    {
        ReleaseLightResourcesHook?.Invoke(light);
        light.GeometryCache = null;
        light.ShadowCache = null;
        light.FloodGeneration = -1;
    }

    /// <summary>Called once the map's BSP/vis data is in place.</summary>
    public static void OnMapLoaded()
    {
        mapGeneration++;
        BuildLeafBounds();
        foreach (var l in lights)
        {
            l.FloodGeneration = -1;
            l.GeometryCache = null;
            l.ShadowCache = null;
        }
    }

    public static BoundingBox GetLeafBounds(uint leaf) => leaf < leafBounds.Length ? leafBounds[leaf] : default;

    /// <summary>
    /// Where a light's light can land: its volume cut to the leaves its flood reaches (the air it
    /// lights; every surface it lights bounds one of them). Its volume alone reaches under the ground.
    /// </summary>
    public static BoundingBox ReceiverBounds(RenderLight light)
    {
        if (light.IsParallel || light.Leaves.Count == 0 || leafBounds.Length == 0) return light.Bounds;
        if (light.ReceiverFrame == MainEngine.FrameCount) return light.ReceiverBox;
        light.ReceiverFrame = MainEngine.FrameCount;
        light.ReceiverBox = light.Bounds;
        var u = GetLeafBounds(light.Leaves[0]);
        foreach (var leaf in light.Leaves) u = BoundingBox.CreateMerged(u, GetLeafBounds(leaf));
        var min = Vector3.Max(u.Min, light.Bounds.Min);
        var max = Vector3.Min(u.Max, light.Bounds.Max);
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z) return light.Bounds;
        return light.ReceiverBox = new BoundingBox(min, max);
    }

    private static void BuildLeafBounds()
    {
        if (!MainEngine.LoadedMapHasVis || VisRoot.VisLeaves == null)
        {
            leafBounds = Array.Empty<BoundingBox>();
            return;
        }

        var map = GlobalMapData.ActiveMap;
        int count = VisRoot.VisLeaves.Length;
        leafBounds = new BoundingBox[count];
        var empty = new BoundingBox(new Vector3(float.MaxValue), new Vector3(float.MinValue));

        for (int i = 0; i < count; i++)
        {
            var box = empty;
            if (map.LeafPolyStart != null && i < map.LeafPolyStart.Length && map.LeafPolygons != null)
            {
                int start = map.LeafPolyStart[i], polyCount = map.LeafPolyCount[i];
                for (int p = start; p < start + polyCount; p++)
                {
                    var poly = map.LeafPolygons[p];
                    for (int v = poly.VertexStart; v < poly.VertexStart + poly.VertexCount; v++)
                    {
                        var pos = map.StaticGeomVertices[v].Position;
                        box.Min = Vector3.Min(box.Min, pos);
                        box.Max = Vector3.Max(box.Max, pos);
                    }
                }
            }

            var leaf = VisRoot.VisLeaves[i];
            if (leaf?.Portals != null)
            {
                foreach (var pID in leaf.Portals)
                {
                    if (pID < 0) continue;
                    var verts = VisRoot.VisPortals[pID].Vertices;
                    if (verts == null) continue;
                    foreach (var pos in verts)
                    {
                        box.Min = Vector3.Min(box.Min, pos);
                        box.Max = Vector3.Max(box.Max, pos);
                    }
                }
            }

            leafBounds[i] = box.Min.X <= box.Max.X ? box : default;
        }
    }

    /// <summary>
    /// Per-frame light setup for the main view: evaluate colours, flood each light through the
    /// portals, drop the ones the camera can't see and compute their scissor rectangles.
    /// </summary>
    public static void PrepareFrame()
    {
        visibleLights.Clear();
        occludedLights.Clear();
        forwardCandidates.Clear();
        forwardLights.Clear();
        ForwardCount = 0;

        if (!MainEngine.Instance.IsMapLoaded || GlobalMapData.ActiveMap.Brushes == null) return;

        AmbientLighting.Update();

        var camPos = RenderEngine.CameraPosition;
        if (MainEngine.LoadedMapHasVis) RenderEngine.BuildPVSLookups(camPos, false);

        var view = RenderEngine.ViewMatrix;
        var proj = RenderEngine.ProjectionMatrix;
        var viewProj = view * proj;
        var frustum = new BoundingFrustum(viewProj);
        BoxOcclusion.BeginFrame(camPos, frustum, viewProj);

        int targetW = RenderEngine.ScreenRenderTexture?.Width ?? MainEngine.Instance.GraphicsDevice.Viewport.Width;
        int targetH = RenderEngine.ScreenRenderTexture?.Height ?? MainEngine.Instance.GraphicsDevice.Viewport.Height;
        var fullRect = new Rectangle(0, 0, targetW, targetH);

        bool skyInView = !MainEngine.LoadedMapHasVis || RenderEngine.IsAnyLeafWithSkyInMainPVS();

        for (int i = 0; i < lights.Count; i++)
        {
            var light = lights[i];
            light.VisibleThisFrame = false;

            light.OnPrepare?.Invoke(light);
            light.FrameColor = light.Color * light.Intensity * LightStyles.GetTint(light);

            if (!DrawLights || !light.Enabled) continue;
            if (HybridLighting.SkipLive(light)) continue;   // baked lamps are in the lightmap
            if (TestLightOnly && light != testLight) continue;
            if (Solo >= 0 && i != Solo) continue;
            if (SoloType >= 0 && (int)light.Type != SoloType && !light.Ambient) continue;
            if (light.FrameColor.X + light.FrameColor.Y + light.FrameColor.Z <= 1e-5f) continue;

            if (light.IsParallel)
            {
                if (light.ParallelSky && !skyInView) continue;
                light.Bounds = new BoundingBox(new Vector3(-1e9f), new Vector3(1e9f));
                light.ScissorRect = fullRect;
                light.VisibleThisFrame = true;
                visibleLights.Add(light);
                continue;
            }

            light.Bounds = ComputeBounds(light);
            if (frustum.Contains(light.Bounds) == ContainmentType.Disjoint) continue;

            if (MainEngine.LoadedMapHasVis)
            {
                UpdateFlood(light);
                if (!RenderEngine.IsAnyLeafInMainPVS(light.LeafBits)) continue;
            }
            light.ScissorRect = UseScissor ? ComputeScissor(light.Bounds, viewProj, camPos, fullRect) : fullRect;
            if (light.ScissorRect.Width <= 0 || light.ScissorRect.Height <= 0) continue;

            // all of its volume behind a building: nothing it lights can be seen
            forwardCandidates.Add(light);
            if (BoxOcclusion.IsOccluded(ReceiverBounds(light), 1)) { LightingStats.LightsOccluded++; occludedLights.Add(light); continue; }

            light.VisibleThisFrame = true;
            visibleLights.Add(light);
        }

        SelectForwardLights(camPos);
    }

    /// <summary>Refreshes the leaves a light floods into (for lights the view culled).</summary>
    internal static void EnsureFlood(RenderLight light)
    {
        if (MainEngine.LoadedMapHasVis) UpdateFlood(light);
    }

    public static BoundingBox ComputeBounds(RenderLight light)
    {
        if (light.IsParallel) return new BoundingBox(new Vector3(-1e9f), new Vector3(1e9f));

        var r = new Vector3(light.Range);
        var box = new BoundingBox(light.Position - r, light.Position + r);

        if (light.Type == RenderLightType.Spot && light.SpotAngle < 89f)
        {
            // Bound the cone: apex plus the far cap's circle.
            var axis = Vector3.Normalize(light.Direction);
            float radius = light.Range * MathF.Tan(MathHelper.ToRadians(light.SpotAngle));
            var capCenter = light.Position + axis * light.Range;
            var e = new Vector3(
                radius * MathF.Sqrt(MathF.Max(0f, 1f - axis.X * axis.X)),
                radius * MathF.Sqrt(MathF.Max(0f, 1f - axis.Y * axis.Y)),
                radius * MathF.Sqrt(MathF.Max(0f, 1f - axis.Z * axis.Z)));
            var cone = new BoundingBox(Vector3.Min(light.Position, capCenter - e), Vector3.Max(light.Position, capCenter + e));
            box = new BoundingBox(Vector3.Max(box.Min, cone.Min), Vector3.Min(box.Max, cone.Max));
        }
        return box;
    }

    private static void UpdateFlood(RenderLight light)
    {
        bool moved = light.FloodGeneration != mapGeneration
                     || Vector3.DistanceSquared(light.FloodPosition, light.Position) > 1e-6f
                     || light.FloodRange != light.Range;
        if (!moved && light.Type != RenderLightType.Spot) return;
        if (!moved && light.IsStatic) return;

        int start = (int)BSPRoot.Traverse(light.Position);
        Plane? spotPlane = null;
        if (light.Type == RenderLightType.Spot && light.SpotAngle < 89f)
        {
            var axis = Vector3.Normalize(light.Direction);
            spotPlane = new Plane(axis, -Vector3.Dot(axis, light.Position));
        }

        PortalCulling.FloodLightLeaves(start, light.Bounds, spotPlane, light.Leaves, ref light.LeafBits);

        if (moved)
        {
            light.FloodPosition = light.Position;
            light.FloodRange = light.Range;
            light.FloodGeneration = mapGeneration;
            light.GeometryCache = null;
        }
    }

    /// <summary>Screen rectangle (render-target pixels, top-down) that a light volume can touch.</summary>
    public static Rectangle ComputeScissor(BoundingBox bounds, Matrix viewProj, Vector3 camPos, Rectangle full)
    {
        // Camera inside (or nearly inside) the volume: it covers the whole screen.
        var grown = new BoundingBox(bounds.Min - new Vector3(0.25f), bounds.Max + new Vector3(0.25f));
        if (grown.Contains(camPos) != ContainmentType.Disjoint) return full;

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        Span<Vector3> corners = stackalloc Vector3[8];
        corners[0] = new Vector3(bounds.Min.X, bounds.Min.Y, bounds.Min.Z);
        corners[1] = new Vector3(bounds.Max.X, bounds.Min.Y, bounds.Min.Z);
        corners[2] = new Vector3(bounds.Min.X, bounds.Max.Y, bounds.Min.Z);
        corners[3] = new Vector3(bounds.Max.X, bounds.Max.Y, bounds.Min.Z);
        corners[4] = new Vector3(bounds.Min.X, bounds.Min.Y, bounds.Max.Z);
        corners[5] = new Vector3(bounds.Max.X, bounds.Min.Y, bounds.Max.Z);
        corners[6] = new Vector3(bounds.Min.X, bounds.Max.Y, bounds.Max.Z);
        corners[7] = new Vector3(bounds.Max.X, bounds.Max.Y, bounds.Max.Z);

        for (int i = 0; i < 8; i++)
        {
            var c = Vector4.Transform(new Vector4(corners[i], 1f), viewProj);
            if (c.W <= 0.01f) return full; // crosses the near plane: be conservative
            float x = c.X / c.W, y = c.Y / c.W;
            minX = MathF.Min(minX, x); maxX = MathF.Max(maxX, x);
            minY = MathF.Min(minY, y); maxY = MathF.Max(maxY, y);
        }

        int left = (int)MathF.Floor((minX * 0.5f + 0.5f) * full.Width) - 1;
        int right = (int)MathF.Ceiling((maxX * 0.5f + 0.5f) * full.Width) + 1;
        int top = (int)MathF.Floor((0.5f - maxY * 0.5f) * full.Height) - 1;
        int bottom = (int)MathF.Ceiling((0.5f - minY * 0.5f) * full.Height) + 1;

        left = Math.Clamp(left, 0, full.Width);
        right = Math.Clamp(right, 0, full.Width);
        top = Math.Clamp(top, 0, full.Height);
        bottom = Math.Clamp(bottom, 0, full.Height);

        return new Rectangle(left, top, right - left, bottom - top);
    }

    private static readonly List<(float key, RenderLight light)> forwardScratch = new();

    private static void SelectForwardLights(Vector3 camPos)
    {
        forwardScratch.Clear();
        foreach (var l in forwardCandidates)   // the visible lights and the occluded ones, in the lights' order
        {
            if (l.IsParallel || l.Ambient) continue;
            float d = MathF.Max(0f, Vector3.Distance(camPos, l.Position) - l.Range);
            forwardScratch.Add((d, l));
        }
        forwardScratch.Sort((a, b) => a.key.CompareTo(b.key));

        ForwardCount = Math.Min(MaxForwardLights, forwardScratch.Count);
        for (int i = 0; i < ForwardCount; i++)
        {
            var l = forwardScratch[i].light;
            forwardLights.Add(l);
            WriteForward(l, out ForwardPositions[i], out ForwardColors[i], out ForwardSpotData[i]);
        }
    }

    /// <summary>Packs a light for the forward-light uniform arrays in Common.glsl.</summary>
    public static void WriteForward(RenderLight l, out Vector4 position, out Vector4 color, out Vector4 spot)
    {
        position = new Vector4(l.Position, l.Range);
        color = new Vector4(l.FrameColor, 1f);
        spot = l.Type == RenderLightType.Spot
            ? new Vector4(Vector3.Normalize(l.Direction), MathHelper.ToRadians(l.SpotAngle))
            : new Vector4(Vector3.Forward, -1f);
    }

    /// <summary>
    /// Picks up to <paramref name="max"/> forward lights nearest a point, for per-object
    /// shading of things the interaction pass doesn't reach (transparent models).
    /// </summary>
    public static int GatherForwardLightsNear(Vector3 position, Vector4[] positions, Vector4[] colors, Vector4[] spots, int max)
    {
        int n = 0;
        for (int i = 0; i < forwardLights.Count && n < max; i++)
        {
            var l = forwardLights[i];
            if (Vector3.DistanceSquared(position, l.Position) > l.Range * l.Range) continue;
            WriteForward(l, out positions[n], out colors[n], out spots[n]);
            n++;
        }
        return n;
    }

    /// <summary>Uploads the forward-light arrays and the base-pass lighting switches to a shader.</summary>
    public static void ApplyForwardLights(ShaderHandle shader, bool includeLights = true)
    {
        if (shader == null) return;
        shader.Param("realtimeLightCount").SetValue(includeLights ? ForwardCount : 0);
        shader.Param("realtimeLightPositions").SetValue(ForwardPositions);
        shader.Param("realtimeLightColors").SetValue(ForwardColors);
        shader.Param("realtimeLightSpotData").SetValue(ForwardSpotData);
        ApplyBaseLighting(shader);
    }

    /// <summary>Baked-vs-dynamic switch and the ambient colour for the base (ambient) pass.</summary>
    public static void ApplyBaseLighting(ShaderHandle shader)
    {
        if (shader == null) return;
        shader.Param("BakedLighting").SetValue((bool)BakedLighting);
        shader.Param("AmbientLightColor").SetValue(AmbientColor);
    }
}
