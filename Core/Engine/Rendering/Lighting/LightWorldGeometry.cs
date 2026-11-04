using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rockwall;
using System;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

/// <summary>
/// The static world triangles one light touches, built from the leaves its portal flood reached.
/// Doom 3 keeps a list of light/surface interactions per light and only redraws those
/// (dhewm3/neo/renderer/Interaction.cpp idInteraction::CreateInteraction); this is that
/// list for the BSP world, as two index buffers into the shared static vertex buffer:
/// <list type="bullet">
/// <item>Lit: surfaces that face the light, grouped by material (the interaction pass).</item>
/// <item>Casters: every surface in the light volume, both facings (the shadow map).</item>
/// </list>
/// Static lights cull per polygon against the light volume once. Moving lights only cull per
/// leaf, so the list stays valid until the light's leaf set changes.
/// </summary>
internal sealed class LightWorldGeometry : IDisposable
{
    public IndexBuffer Lit;
    public readonly List<(int material, int start, int count)> LitRanges = new();
    public IndexBuffer Casters;
    public int CasterIndexCount;
    /// <summary>Detail brushes (FuncDetail) in the light volume, indexing <see cref="DetailBatch.VertexBuffer"/>, grouped by material.</summary>
    public IndexBuffer DetailLit;
    public readonly List<(int material, int start, int count)> DetailRanges = new();
    public long Key;
    public int MapGeneration;

    public void Dispose()
    {
        Lit?.Dispose();
        Casters?.Dispose();
        DetailLit?.Dispose();
        Lit = null;
        Casters = null;
        DetailLit = null;
    }

    private static readonly List<int> litPolys = new();
    private static readonly List<int> casterIndices = new();
    private static readonly List<int> litIndices = new();
    private static readonly HashSet<int> seenPolys = new();
    private static readonly List<int> detailIndices = new();

    public static long ComputeKey(RenderLight light)
    {
        long h = 1469598103934665603L;
        foreach (var leaf in light.Leaves) h = (h ^ leaf) * 1099511628211L;
        if (light.IsStatic)
        {
            h = (h ^ light.Position.GetHashCode()) * 1099511628211L;
            h = (h ^ light.Range.GetHashCode()) * 1099511628211L;
        }
        return h;
    }

    /// <summary>Returns the light's geometry, building it if the leaf set or map changed.</summary>
    public static LightWorldGeometry Get(RenderLight light)
    {
        if (!MainEngine.LoadedMapHasVis || RenderEngine.StaticGeometryVertexBuffer == null) return null;

        long key = ComputeKey(light);
        if (light.GeometryCache is LightWorldGeometry cached && cached.Key == key && cached.MapGeneration == LightManager.MapGeneration)
            return cached;

        (light.GeometryCache as LightWorldGeometry)?.Dispose();
        var geometry = Build(light);
        geometry.Key = key;
        geometry.MapGeneration = LightManager.MapGeneration;
        light.GeometryCache = geometry;
        return geometry;
    }

    private static LightWorldGeometry Build(RenderLight light)
    {
        var map = GlobalMapData.ActiveMap;
        var polys = map.LeafPolygons;
        var verts = map.StaticGeomVertices;
        var result = new LightWorldGeometry();

        litPolys.Clear();
        casterIndices.Clear();
        litIndices.Clear();
        seenPolys.Clear();

        var bounds = light.Bounds;
        bool perPolyCull = light.IsStatic;

        foreach (var leaf in light.Leaves)
        {
            if (leaf >= map.LeafPolyStart.Length) continue;
            int start = map.LeafPolyStart[leaf], count = map.LeafPolyCount[leaf];

            for (int p = start; p < start + count; p++)
            {
                var poly = polys[p];
                if (poly.VertexCount < 3) continue;
                // A polygon can be listed by several leaves; additive light must see it once.
                if (!seenPolys.Add(poly.VertexStart)) continue;

                bool facing = true;
                if (perPolyCull)
                {
                    var min = new Vector3(float.MaxValue);
                    var max = new Vector3(float.MinValue);
                    for (int v = poly.VertexStart; v < poly.VertexStart + poly.VertexCount; v++)
                    {
                        min = Vector3.Min(min, verts[v].Position);
                        max = Vector3.Max(max, verts[v].Position);
                    }
                    if (!new BoundingBox(min, max).Intersects(bounds)) continue;

                    // Doom 3 culls surfaces that face away from the light (R_CalcInteractionFacing).
                    facing = Vector3.Dot(poly.Normal, light.Position - verts[poly.VertexStart].Position) > -0.01f;
                }

                if (facing) litPolys.Add(p);
            }
        }

        litPolys.Sort((a, b) => polys[a].MaterialID.CompareTo(polys[b].MaterialID));
        int currentMaterial = int.MinValue, rangeStart = 0;
        foreach (var p in litPolys)
        {
            var poly = polys[p];
            if (poly.MaterialID != currentMaterial)
            {
                if (litIndices.Count > rangeStart) result.LitRanges.Add((currentMaterial, rangeStart, litIndices.Count - rangeStart));
                currentMaterial = poly.MaterialID;
                rangeStart = litIndices.Count;
            }
            for (int v = poly.VertexStart; v < poly.VertexStart + poly.VertexCount; v++) litIndices.Add(v);
        }
        if (litIndices.Count > rangeStart) result.LitRanges.Add((currentMaterial, rangeStart, litIndices.Count - rangeStart));

        // Shadow casters: the closed brush solids near the light, not the visible leaf polygons.
        // The BSP keeps only faces that face playable space, so a map of those has holes over
        // the inside of every wall and light leaks through seams.
        var selectBounds = bounds;
        if (!light.IsStatic && light.Leaves.Count > 0)
        {
            var u = LightManager.GetLeafBounds(light.Leaves[0]);
            foreach (var leaf in light.Leaves) u = BoundingBox.CreateMerged(u, LightManager.GetLeafBounds(leaf));
            selectBounds = u;
        }
        BrushHulls.GatherIndices(selectBounds, casterIndices);

        // Detail brushes in the light volume, grouped by material: a few draws instead of one per
        // brush per light (they were drawn as brush entities, one by one, in every light's pass).
        detailIndices.Clear();
        DetailBatch.Gather(perPolyCull ? bounds : selectBounds, detailIndices, result.DetailRanges);

        var gd = MainEngine.Instance.GraphicsDevice;
        if (litIndices.Count > 0)
        {
            result.Lit = new IndexBuffer(gd, IndexElementSize.ThirtyTwoBits, litIndices.Count, BufferUsage.WriteOnly);
            result.Lit.SetData(litIndices.ToArray());
        }
        if (detailIndices.Count > 0)
        {
            result.DetailLit = new IndexBuffer(gd, IndexElementSize.ThirtyTwoBits, detailIndices.Count, BufferUsage.WriteOnly);
            result.DetailLit.SetData(detailIndices.ToArray());
        }
        if (casterIndices.Count > 0)
        {
            result.Casters = new IndexBuffer(gd, IndexElementSize.ThirtyTwoBits, casterIndices.Count, BufferUsage.WriteOnly);
            result.Casters.SetData(casterIndices.ToArray());
            result.CasterIndexCount = casterIndices.Count;
        }
        return result;
    }

    // ---- whole-world caster list for parallel lights ----

    private static IndexBuffer allWorld;
    private static int allWorldCount;
    private static int allWorldGeneration = -1;

    /// <summary>Every world brush solid (parallel-light shadow casters), indexing <see cref="BrushHulls.VertexBuffer"/>.</summary>
    public static IndexBuffer GetAllWorld(out int indexCount)
    {
        indexCount = 0;
        if (allWorldGeneration != LightManager.MapGeneration)
        {
            allWorld?.Dispose();
            allWorld = null;
            allWorldGeneration = LightManager.MapGeneration;

            var indices = new List<int>();
            BrushHulls.GatherIndices(new BoundingBox(new Vector3(float.MinValue), new Vector3(float.MaxValue)), indices);

            if (indices.Count > 0)
            {
                allWorld = new IndexBuffer(MainEngine.Instance.GraphicsDevice, IndexElementSize.ThirtyTwoBits, indices.Count, BufferUsage.WriteOnly);
                allWorld.SetData(indices.ToArray());
            }
            allWorldCount = indices.Count;
        }

        indexCount = allWorldCount;
        return allWorld;
    }
}

/// <summary>
/// Every detail brush (FuncDetail) of the map in one world-space vertex buffer, split into pieces
/// of one brush and one material. Detail brushes never move, so a light can light them in one
/// draw per material (<see cref="LightWorldGeometry.DetailLit"/>) instead of one draw per brush
/// per light, the way static world surfaces already are. Filled while the map's brush buffers are
/// uploaded (MainEngine.FinishMapLoad). Brushes with planar-reflection faces stay per brush.
/// </summary>
internal static class DetailBatch
{
    private static readonly List<VertexLightmapped> verts = new();
    private static readonly List<(BoundingBox bounds, int material, int[] indices)> pieces = new();
    private static readonly HashSet<int> batched = new();
    private static Brush[] builtFor;

    public static VertexBuffer VertexBuffer { get; private set; }
    /// <summary>Every piece, grouped by material: what a parallel light (the sun) draws.</summary>
    public static IndexBuffer All { get; private set; }
    public static readonly List<(int material, int start, int count)> AllRanges = new();

    /// <summary>True when this brush is drawn through the batch on the current map.</summary>
    public static bool IsBatched(int brush) =>
        VertexBuffer != null && ReferenceEquals(builtFor, GlobalMapData.ActiveMap.Brushes) && batched.Contains(brush);

    // ---- the base pass (main view): the visible detail brushes, one draw per material ----

    /// <summary>Set while the main view's entities draw: batched brushes mark themselves instead of drawing.</summary>
    public static bool CollectBase;
    private static readonly List<int> baseBrushes = new();
    private static readonly Dictionary<int, (int first, int count)> piecesOfBrush = new();
    private static IndexBuffer baseIb;
    private static int[] baseIndices = Array.Empty<int>();
    private static long baseKey = long.MinValue;
    private static readonly Dictionary<int, List<int>> baseByMaterial = new();
    public static readonly List<(int material, int start, int count)> BaseRanges = new();
    private static bool[] batchableMaterial = Array.Empty<bool>();

    /// <summary>
    /// Whether the base pass draws this material through the batch: opaque, and none of the
    /// per-face extras (refraction, planar reflection) the per-brush path sets up.
    /// </summary>
    public static bool BaseBatchable(int material)
    {
        var mats = GlobalMapData.LoadedMaterials;
        if (batchableMaterial.Length != mats.Length)
        {
            batchableMaterial = new bool[mats.Length];
            for (int i = 0; i < mats.Length; i++)
                batchableMaterial[i] = !mats[i].Transparent
                    && !mats[i].GetFlag("receiveRefractionTexture") && !mats[i].GetFlag("receivePlanarReflection");
        }
        return material >= 0 && material < batchableMaterial.Length && batchableMaterial[material];
    }

    public static void MarkBase(int brush) => baseBrushes.Add(brush);

    /// <summary>
    /// The index buffer and per-material ranges for the brushes marked this frame, rebuilt only
    /// when the visible set changes. Returns null if none.
    /// </summary>
    public static IndexBuffer TakeBase()
    {
        if (baseBrushes.Count == 0 || VertexBuffer == null) { baseBrushes.Clear(); return null; }

        long key = baseBrushes.Count;
        foreach (var b in baseBrushes) key = key * 1000003 + b;
        if (key != baseKey || baseIb == null)
        {
            baseKey = key;
            foreach (var l in baseByMaterial.Values) l.Clear();
            foreach (var b in baseBrushes)
            {
                if (!piecesOfBrush.TryGetValue(b, out var r)) continue;
                for (int p = r.first; p < r.first + r.count; p++)
                {
                    var (_, material, idx) = pieces[p];
                    if (!BaseBatchable(material)) continue;
                    if (!baseByMaterial.TryGetValue(material, out var list)) baseByMaterial[material] = list = new List<int>();
                    list.AddRange(idx);
                }
            }
            BaseRanges.Clear();
            int total = 0;
            foreach (var l in baseByMaterial.Values) total += l.Count;
            if (baseIndices.Length < total) baseIndices = new int[Math.Max(total, baseIndices.Length * 2)];
            int at = 0;
            foreach (var (material, list) in baseByMaterial)
            {
                if (list.Count == 0) continue;
                list.CopyTo(baseIndices, at);
                BaseRanges.Add((material, at, list.Count));
                at += list.Count;
            }
            if (at > 0)
            {
                if (baseIb == null || baseIb.IndexCount < at)
                {
                    baseIb?.Dispose();
                    baseIb = new DynamicIndexBuffer(MainEngine.Instance.GraphicsDevice, IndexElementSize.ThirtyTwoBits, Math.Max(at, 1024) * 2, BufferUsage.WriteOnly);
                }
                ((DynamicIndexBuffer)baseIb).SetData(baseIndices, 0, at, SetDataOptions.Discard);
            }
        }
        baseBrushes.Clear();
        return BaseRanges.Count > 0 ? baseIb : null;
    }

    public static void Begin()
    {
        verts.Clear();
        pieces.Clear();
        batched.Clear();
        VertexBuffer?.Dispose();
        VertexBuffer = null;
        All?.Dispose();
        All = null;
        AllRanges.Clear();
        builtFor = null;
        piecesOfBrush.Clear();
        baseBrushes.Clear();
        BaseRanges.Clear();
        baseKey = long.MinValue;
        baseIb?.Dispose();
        baseIb = null;
        batchableMaterial = Array.Empty<bool>();
    }

    public static void Add(int brush, VertexLightmapped[] brushVerts, (int FaceIdx, ushort[] Indices)[] faces)
    {
        ref var b = ref GlobalMapData.ActiveMap.Brushes[brush];
        if (!b.IsDetail || b.IsSkybox || b.RenderPiecewise || brushVerts.Length == 0) return;

        int baseVertex = verts.Count;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var v in brushVerts)
        {
            var w = v;
            w.Position += b.Position;   // the per-brush transform of a brush that never moves
            min = Vector3.Min(min, w.Position);
            max = Vector3.Max(max, w.Position);
            verts.Add(w);
        }
        var bounds = new BoundingBox(min, max);

        var byMaterial = new Dictionary<int, List<int>>();
        foreach (var (faceIdx, indices) in faces)
        {
            int surface = b.Faces[faceIdx].Surface;
            if (!b.Faces[faceIdx].Drawn) continue;
            if (!byMaterial.TryGetValue(surface, out var list)) byMaterial[surface] = list = new List<int>();
            foreach (var i in indices) list.Add(baseVertex + i);
        }
        int first = pieces.Count;
        foreach (var (material, list) in byMaterial)
            pieces.Add((bounds, material, list.ToArray()));
        piecesOfBrush[brush] = (first, pieces.Count - first);
        batched.Add(brush);
    }

    public static void End()
    {
        if (verts.Count == 0) return;
        VertexBuffer = new VertexBuffer(MainEngine.Instance.GraphicsDevice, typeof(VertexLightmapped), verts.Count, BufferUsage.WriteOnly);
        VertexBuffer.SetData(verts.ToArray());
        builtFor = GlobalMapData.ActiveMap.Brushes;
        var all = new List<int>();
        Gather(new BoundingBox(new Vector3(float.MinValue), new Vector3(float.MaxValue)), all, AllRanges);
        if (all.Count > 0)
        {
            All = new IndexBuffer(MainEngine.Instance.GraphicsDevice, IndexElementSize.ThirtyTwoBits, all.Count, BufferUsage.WriteOnly);
            All.SetData(all.ToArray());
        }
        System.Console.WriteLine($"[detail] {batched.Count} detail brushes batched for lighting ({pieces.Count} pieces, {verts.Count} vertices)");
    }

    /// <summary>Appends the pieces touching <paramref name="bounds"/>, sorted by material, and their ranges.</summary>
    public static void Gather(BoundingBox bounds, List<int> indices, List<(int material, int start, int count)> ranges)
    {
        if (VertexBuffer == null || !ReferenceEquals(builtFor, GlobalMapData.ActiveMap.Brushes)) return;
        var hit = new List<(int material, int[] indices)>();
        foreach (var (b, material, idx) in pieces)
            if (b.Intersects(bounds)) hit.Add((material, idx));
        hit.Sort((a, b) => a.material.CompareTo(b.material));
        int current = int.MinValue, start = 0;
        foreach (var (material, idx) in hit)
        {
            if (material != current)
            {
                if (indices.Count > start) ranges.Add((current, start, indices.Count - start));
                current = material;
                start = indices.Count;
            }
            indices.AddRange(idx);
        }
        if (indices.Count > start) ranges.Add((current, start, indices.Count - start));
    }
}

/// <summary>
/// Closed solids of the static world brushes, for shadow maps. One shared vertex buffer in world
/// space; each brush owns a contiguous index range. Tool brushes (sky, clip, trigger, nodraw)
/// are left out so the sky doesn't block the sun.
/// </summary>
internal static class BrushHulls
{
    private static VertexBuffer vertexBuffer;
    private static (int brush, BoundingBox bounds, int start, int count)[] ranges = Array.Empty<(int, BoundingBox, int, int)>();
    private static int generation = -1;
    private static VertexLightmapped[] cpuVerts = Array.Empty<VertexLightmapped>();

    /// <summary>Debug: which hulls does the segment a-b cross?</summary>
    public static IEnumerable<(int brush, float t)> Trace(Vector3 a, Vector3 b)
    {
        Ensure();
        var ray = new Ray(a, Vector3.Normalize(b - a));
        float len = Vector3.Distance(a, b);
        foreach (var (brush, _, start, count) in ranges)
        {
            for (int i = start; i + 2 < start + count; i += 3)
            {
                float? t = RayTriangle(ray, cpuVerts[i].Position, cpuVerts[i + 1].Position, cpuVerts[i + 2].Position);
                if (t.HasValue && t.Value <= len) { yield return (brush, t.Value); break; }
            }
        }
    }

    private static float? RayTriangle(Ray r, Vector3 v0, Vector3 v1, Vector3 v2)
    {
        var e1 = v1 - v0; var e2 = v2 - v0;
        var p = Vector3.Cross(r.Direction, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-7f) return null;
        float inv = 1f / det;
        var tv = r.Position - v0;
        float u = Vector3.Dot(tv, p) * inv; if (u < 0 || u > 1) return null;
        var q = Vector3.Cross(tv, e1);
        float v = Vector3.Dot(r.Direction, q) * inv; if (v < 0 || u + v > 1) return null;
        float t = Vector3.Dot(e2, q) * inv;
        return t >= 0 ? t : null;
    }

    public static VertexBuffer VertexBuffer { get { Ensure(); return vertexBuffer; } }

    private static void Ensure()
    {
        if (generation == LightManager.MapGeneration) return;
        generation = LightManager.MapGeneration;
        vertexBuffer?.Dispose();
        vertexBuffer = null;

        var map = GlobalMapData.ActiveMap;
        var verts = new List<VertexLightmapped>();
        var list = new List<(int, BoundingBox, int, int)>();
        if (map.Brushes == null) { ranges = list.ToArray(); return; }

        for (int b = 0; b < map.Brushes.Length; b++)
        {
            var brush = map.Brushes[b];
            // Detail brushes (FuncDetail) are static world too: they cast with it. Other brush
            // entities can move or vanish, so they cast from their per-frame draws instead.
            if ((brush.IsEntity && !brush.IsDetail) || brush.IsClip || brush.IsTrigger || brush.IsSkybox || brush.IsLightNodeVolume) continue;
            if (brush.Faces == null || brush.Vertices == null) continue;

            bool tool = false;
            foreach (var face in brush.Faces)
                if (face.MaterialName != null && face.MaterialName.StartsWith("tool_", StringComparison.OrdinalIgnoreCase)) { tool = true; break; }
            if (tool) continue;

            int start = verts.Count;
            AppendSolid(brush, map.BrushBounds[b], verts);
            if (verts.Count > start)
                list.Add((b, map.BrushBounds[b], start, verts.Count - start));
        }

        ranges = list.ToArray();
        cpuVerts = verts.ToArray();
        if (verts.Count > 0)
        {
            vertexBuffer = new VertexBuffer(MainEngine.Instance.GraphicsDevice, typeof(VertexLightmapped), verts.Count, BufferUsage.WriteOnly);
            vertexBuffer.SetData(verts.ToArray());
        }
    }

    /// <summary>
    /// The compiler drops brush faces that are completely hidden (a wall's top under the ceiling,
    /// a box's bottom on the floor), so a brush's stored faces don't close. Rebuild the convex
    /// solid from its face planes plus its bounding box planes (the box stands in for dropped
    /// faces; exact for axis-aligned brushes), turning each plane into a polygon by clipping a
    /// large quad against all the others (the Quake/Doom "base winding" construction,
    /// dhewm3/neo/idlib/geometry/Winding.cpp BaseForPlane / ClipInPlace).
    /// </summary>
    private static void AppendSolid(Brush brush, BoundingBox bounds, List<VertexLightmapped> output)
    {
        var planes = new List<Plane>(brush.Faces.Length + 6);
        var mid = (bounds.Min + bounds.Max) * 0.5f;
        foreach (var face in brush.Faces)
        {
            if (face.Indices == null || face.Indices.Length == 0) continue;
            var n = Vector3.Normalize(face.Normal);
            var p = brush.Vertices[face.Indices[0]] + brush.Position;
            var plane = new Plane(n, -Vector3.Dot(n, p));
            // Some faces are stored facing inward; a convex solid keeps its middle on the inside.
            if (plane.DotCoordinate(mid) > 0.001f) plane = new Plane(-n, -plane.D);
            planes.Add(plane);
        }
        planes.Add(new Plane(Vector3.UnitX, -bounds.Max.X));
        planes.Add(new Plane(-Vector3.UnitX, bounds.Min.X));
        planes.Add(new Plane(Vector3.UnitY, -bounds.Max.Y));
        planes.Add(new Plane(-Vector3.UnitY, bounds.Min.Y));
        planes.Add(new Plane(Vector3.UnitZ, -bounds.Max.Z));
        planes.Add(new Plane(-Vector3.UnitZ, bounds.Min.Z));

        float extent = (bounds.Max - bounds.Min).Length() * 2f + 1f;
        var center = (bounds.Min + bounds.Max) * 0.5f;
        var poly = new List<Vector3>();
        var clipped = new List<Vector3>();

        for (int i = 0; i < planes.Count; i++)
        {
            var pl = planes[i];
            // Skip duplicates (a box face and its bounding box plane coincide).
            bool dup = false;
            for (int j = 0; j < i && !dup; j++)
                dup = Vector3.Dot(planes[j].Normal, pl.Normal) > 0.9999f && MathF.Abs(planes[j].D - pl.D) < 0.001f;
            if (dup) continue;

            // Large quad on the plane, centred on the brush.
            var n = pl.Normal;
            var origin = center - n * (Vector3.Dot(n, center) + pl.D);
            var axis = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            var u = Vector3.Normalize(Vector3.Cross(axis, n)) * extent;
            var v = Vector3.Normalize(Vector3.Cross(n, u)) * extent;
            poly.Clear();
            poly.Add(origin - u - v);
            poly.Add(origin + u - v);
            poly.Add(origin + u + v);
            poly.Add(origin - u + v);

            for (int j = 0; j < planes.Count && poly.Count >= 3; j++)
            {
                if (j == i) continue;
                var clip = planes[j];
                if (Vector3.Dot(clip.Normal, n) > 0.9999f && MathF.Abs(clip.D - pl.D) < 0.001f) continue;
                clipped.Clear();
                for (int k = 0; k < poly.Count; k++)
                {
                    var a = poly[k];
                    var b = poly[(k + 1) % poly.Count];
                    float da = clip.DotCoordinate(a), db = clip.DotCoordinate(b);
                    if (da <= 0.001f) clipped.Add(a);
                    if ((da < -0.001f && db > 0.001f) || (da > 0.001f && db < -0.001f))
                        clipped.Add(a + (b - a) * (da / (da - db)));
                }
                (poly, clipped) = (clipped, poly);
            }

            for (int k = 1; k + 1 < poly.Count; k++)
            {
                output.Add(new VertexLightmapped(poly[0], n, Vector2.Zero, Vector2.Zero));
                output.Add(new VertexLightmapped(poly[k], n, Vector2.Zero, Vector2.Zero));
                output.Add(new VertexLightmapped(poly[k + 1], n, Vector2.Zero, Vector2.Zero));
            }
        }
    }

    /// <summary>Appends the triangle indices of every hull touching <paramref name="bounds"/>.</summary>
    public static void GatherIndices(BoundingBox bounds, List<int> indices)
    {
        Ensure();
        foreach (var (_, b, start, count) in ranges)
        {
            if (!b.Intersects(bounds)) continue;
            for (int i = start; i < start + count; i++) indices.Add(i);
        }
    }
}
