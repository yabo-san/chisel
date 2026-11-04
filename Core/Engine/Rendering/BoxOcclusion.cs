using Engine.Utils;
using Microsoft.Xna.Framework;
using Rockwall;
using System;
using System.Collections.Generic;

namespace Engine.Rendering;

/// <summary>
/// Software occlusion culling for open maps, where the PVS sees everything: under an open sky one
/// leaf sees the whole grid, so the lights and traffic behind a building were all drawn. Each frame
/// the big occluders in view are rasterized on the CPU into a tiny depth buffer (a coverage buffer,
/// BufferWidth x BufferHeight, CryEngine 3's idea, also Killzone's and Frostbite's), and every light's
/// lit space, model box and brush box is tested against it: hidden when, everywhere it lands on
/// screen, an occluder is nearer. Occluders fuse (half behind one building and half behind the next
/// is hidden), and the buffer is redrawn every frame, so climbing a roof shows what's behind.
///
/// The occluders find themselves: world brushes that are axis-aligned boxes (buildings, thick
/// walls) with no see-through or tool faces, big enough to hide something (r_occluderminarea of
/// face, at least 2 m tall); the ones in view within r_occluderdist that cover the most screen are
/// drawn (r_occluders). Source asks the mapper to place them instead (func_occluder). GPU occlusion
/// queries are not used (not approved).
/// </summary>
public static class BoxOcclusion
{
    /// <summary>r_occlusion: what is tested, a sum of 1 lights, 2 models, 4 brush entities (0 off). Brush
    /// entities are off by default: culling them changed how tree leaves in front of the wall look
    /// (the frozen-frame comparison wasn't identical; the cause isn't found yet), and they are few.</summary>
    public readonly static CVarInt Enabled = new CVarInt("r_occlusion", 3);
    public readonly static CVarInt MaxOccluders = new CVarInt("r_occluders", 48);
    public readonly static CVarFloat MinArea = new CVarFloat("r_occluderminarea", 30f);
    public readonly static CVarFloat MaxDistance = new CVarFloat("r_occluderdist", 200f);
    /// <summary>r_occlusiondebug 1: print the occluders every 300 frames.</summary>
    public readonly static CVarInt Debug = new CVarInt("r_occlusiondebug", 0);

    private static BoundingBox[] all = Array.Empty<BoundingBox>();
    private static float[] allArea = Array.Empty<float>();
    private static int generation = -1;
    private static Brush[] builtFor;

    private static readonly List<BoundingBox> active = new();
    private static readonly List<(float score, int index)> scratch = new();
    private static Vector3 eye;
    private static readonly Vector3[] corners = new Vector3[8];

    /// <summary>Occlusion tests this frame and how many were hidden (for perf lines).</summary>
    public static int Tests, Hidden;
    /// <summary>CPU time the coverage buffer took to draw this frame.</summary>
    public static double DrawMs;

    private static void Build()
    {
        var map = GlobalMapData.ActiveMap;
        if (generation == Lighting.LightManager.MapGeneration && ReferenceEquals(builtFor, map.Brushes)) return;
        generation = Lighting.LightManager.MapGeneration;
        builtFor = map.Brushes;
        var boxes = new List<BoundingBox>();
        var areas = new List<float>();
        if (map.Brushes != null)
        {
            for (int b = 0; b < map.Brushes.Length; b++)
            {
                ref var brush = ref map.Brushes[b];
                if (brush.IsEntity || brush.IsClip || brush.IsTrigger || brush.IsSkybox || brush.IsLightNodeVolume) continue;
                if (brush.Faces == null || brush.Vertices == null) continue;
                var box = map.BrushBounds[b];
                var size = box.Max - box.Min;
                // the largest face
                float area = MathF.Max(size.X * size.Y, MathF.Max(size.X * size.Z, size.Y * size.Z));
                if (area < MinArea || size.Y < 2f) continue;   // ground slabs and curbs hide nothing that matters
                if (!IsAxisBox(brush) || !IsSolid(brush)) continue;
                boxes.Add(box);
                areas.Add(area);
            }
        }
        all = boxes.ToArray();
        allArea = areas.ToArray();
        System.Console.WriteLine($"[occlusion] {all.Length} box occluders");
    }

    /// <summary>
    /// A brush is convex, so one whose faces all face along an axis fills its bounding box. The
    /// compiler drops faces hidden against other brushes and splits others, so the faces' count and
    /// the vertices don't tell; their normals do.
    /// </summary>
    private static bool IsAxisBox(in Brush brush)
    {
        if (brush.Faces.Length == 0) return false;
        foreach (var f in brush.Faces)
        {
            var n = f.Normal;
            float m = MathF.Max(MathF.Abs(n.X), MathF.Max(MathF.Abs(n.Y), MathF.Abs(n.Z)));
            if (m < 0.999f) return false;
        }
        return true;
    }

    /// <summary>No face you could see through: transparent, alpha-tested or tool (nodraw, clip) faces,
    /// except a bottom face (nobody looks at a building from below the ground).</summary>
    private static bool IsSolid(in Brush brush)
    {
        var mats = GlobalMapData.LoadedMaterials;
        foreach (var face in brush.Faces)
        {
            if (face.Normal.Y < -0.9f) continue;
            if (face.MaterialName != null && face.MaterialName.StartsWith("tool_", StringComparison.OrdinalIgnoreCase)) return false;
            if (face.Surface < 0 || face.Surface >= mats.Length) return false;
            if (mats[face.Surface].Transparent || mats[face.Surface].AlphaClip) return false;
        }
        return true;
    }

    // ---- the coverage buffer ----

    public const int BufferWidth = 192, BufferHeight = 144;
    private static readonly float[] depth = new float[BufferWidth * BufferHeight];
    private const int Tile = 8, TilesX = BufferWidth / Tile, TilesY = BufferHeight / Tile;
    private static readonly float[] tileMax = new float[TilesX * TilesY];
    private static Matrix viewProj;
    private static bool bufferReady;
    private static readonly Vector4[] clipCorners = new Vector4[8];
    private static readonly Vector4[] polyA = new Vector4[4], polyB = new Vector4[8];
    // box faces as BoundingBox.GetCorners indices (0-3 at Max.Z, 4-7 at Min.Z)
    private static readonly int[][] faces =
    {
        new[] { 0, 1, 2, 3 }, new[] { 4, 5, 6, 7 },   // +z, -z
        new[] { 1, 5, 6, 2 }, new[] { 0, 4, 7, 3 },   // +x, -x
        new[] { 0, 1, 5, 4 }, new[] { 3, 2, 6, 7 },   // +y, -y
    };
    private static readonly Vector3[] faceNormals = { Vector3.UnitZ, -Vector3.UnitZ, Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY };

    /// <summary>Draws this frame's occluders into the coverage buffer: in view, near enough, the biggest on screen first.</summary>
    public static void BeginFrame(Vector3 camera, BoundingFrustum frustum, Matrix cameraViewProj)
    {
        active.Clear();
        Tests = Hidden = 0;
        eye = camera;
        bufferReady = false;
        if (Enabled == 0 || frustum == null || !MainEngine.Instance.IsMapLoaded) return;
        Build();
        scratch.Clear();
        float maxD2 = MaxDistance * MaxDistance;
        for (int i = 0; i < all.Length; i++)
        {
            var b = all[i];
            if (b.Contains(camera) != ContainmentType.Disjoint) continue;   // inside it: it hides nothing
            var c = (b.Min + b.Max) * 0.5f;
            float d2 = MathF.Max(Vector3.DistanceSquared(c, camera), 1f);
            if (d2 > maxD2) continue;
            if (frustum.Contains(b) == ContainmentType.Disjoint) continue;
            scratch.Add((allArea[i] / d2, i));
        }
        scratch.Sort((a, b) => b.score.CompareTo(a.score));
        for (int k = 0; k < scratch.Count && k < MaxOccluders; k++) active.Add(all[scratch[k].index]);
        if (Debug > 0 && MainEngine.FrameCount % 300 == 0)
        {
            System.Console.WriteLine($"[occlusion] eye {camera}: {scratch.Count} candidates, active:");
            foreach (var b in active) System.Console.WriteLine($"[occlusion]   {b.Min} - {b.Max}");
        }

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        viewProj = cameraViewProj;
        Array.Fill(depth, 1f);
        foreach (var box in active) DrawBox(box);
        bufferReady = active.Count > 0;
        // the farthest depth of each tile, so big boxes are tested a tile at a time
        for (int ty = 0; ty < TilesY; ty++)
            for (int tx = 0; tx < TilesX; tx++)
            {
                float m = 0f;
                for (int y = ty * Tile; y < ty * Tile + Tile; y++)
                {
                    int row = y * BufferWidth;
                    for (int x = tx * Tile; x < tx * Tile + Tile; x++) m = MathF.Max(m, depth[row + x]);
                }
                tileMax[ty * TilesX + tx] = m;
            }
        DrawMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }

    private static void DrawBox(BoundingBox box)
    {
        box.GetCorners(corners);
        for (int i = 0; i < 8; i++) clipCorners[i] = Vector4.Transform(new Vector4(corners[i], 1f), viewProj);
        for (int f = 0; f < 6; f++)
        {
            // faces turned away are hidden by the ones facing the camera
            if (Vector3.Dot(faceNormals[f], eye - corners[faces[f][0]]) <= 0f) continue;
            for (int k = 0; k < 4; k++) polyA[k] = clipCorners[faces[f][k]];
            int n = ClipNear(polyA, 4, polyB);
            for (int k = 1; k + 1 < n; k++) FillTriangle(polyB[0], polyB[k], polyB[k + 1]);
        }
    }

    /// <summary>Sutherland-Hodgman against the near plane (clip z >= 0: XNA's 0..1 depth).</summary>
    private static int ClipNear(Vector4[] input, int count, Vector4[] output)
    {
        int n = 0;
        for (int i = 0; i < count; i++)
        {
            var a = input[i];
            var b = input[(i + 1) % count];
            bool aIn = a.Z >= 0f, bIn = b.Z >= 0f;
            if (aIn) output[n++] = a;
            if (aIn != bIn) output[n++] = Vector4.Lerp(a, b, a.Z / (a.Z - b.Z));
        }
        return n;
    }

    private static Vector3 ToScreen(Vector4 c)
    {
        float iw = 1f / c.W;
        return new Vector3((c.X * iw * 0.5f + 0.5f) * BufferWidth, (0.5f - c.Y * iw * 0.5f) * BufferHeight, c.Z * iw);
    }

    private static void FillTriangle(Vector4 c0, Vector4 c1, Vector4 c2)
    {
        var a = ToScreen(c0); var b = ToScreen(c1); var c = ToScreen(c2);
        float area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        if (MathF.Abs(area) < 1e-6f) return;
        float sgn = MathF.Sign(area);
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
        int y1 = Math.Min(BufferHeight - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
        // depth plane z = zc + zx * x + zy * y (NDC depth is linear across the screen)
        float zx = ((b.Z - a.Z) * (c.Y - a.Y) - (c.Z - a.Z) * (b.Y - a.Y)) / area;
        float zy = ((c.Z - a.Z) * (b.X - a.X) - (b.Z - a.Z) * (c.X - a.X)) / area;
        float zc = a.Z - zx * a.X - zy * a.Y;
        for (int y = y0; y <= y1; y++)
        {
            float py = y + 0.5f;
            // the row's span: where all three edges agree (each edge is linear in x along a row)
            float lo = 0f, hi = BufferWidth;
            if (!Span(a, b, py, sgn, ref lo, ref hi) || !Span(b, c, py, sgn, ref lo, ref hi) || !Span(c, a, py, sgn, ref lo, ref hi)) continue;
            int x0 = Math.Max(0, (int)MathF.Ceiling(lo - 0.5f));
            int x1 = Math.Min(BufferWidth - 1, (int)MathF.Floor(hi - 0.5f));
            int row = y * BufferWidth;
            float z = zc + zx * (x0 + 0.5f) + zy * py;
            for (int x = x0; x <= x1; x++, z += zx)
                if (z < depth[row + x]) depth[row + x] = z;
        }
    }

    /// <summary>Narrows [lo, hi] to where edge p-q has the triangle's inside, along row y.</summary>
    private static bool Span(Vector3 p, Vector3 q, float y, float sgn, ref float lo, ref float hi)
    {
        // E(x) = (q.x - p.x)(y - p.y) - (q.y - p.y)(x - p.x); inside where E * sgn >= 0
        float k = -(q.Y - p.Y) * sgn;
        float m = ((q.X - p.X) * (y - p.Y) + (q.Y - p.Y) * p.X) * sgn;
        if (MathF.Abs(k) < 1e-9f) return m >= 0f;
        float x = -m / k;
        if (k > 0f) lo = MathF.Max(lo, x); else hi = MathF.Min(hi, x);
        return lo <= hi;
    }

    /// <summary>
    /// True if the box can't be seen: everywhere it lands on screen (one pixel wider all round, for
    /// the occluders' edge pixels) an occluder is nearer than its nearest point. <paramref name="kind"/>
    /// is 1 lights, 2 models, 4 brush entities (r_occlusion).
    /// </summary>
    public static bool IsOccluded(BoundingBox box, int kind)
    {
        if (!bufferReady || (Enabled & kind) == 0) return false;
        if (box.Contains(eye) != ContainmentType.Disjoint) return false;
        Tests++;
        box.GetCorners(corners);
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue, minZ = float.MaxValue;
        for (int i = 0; i < 8; i++)
        {
            var c = Vector4.Transform(new Vector4(corners[i], 1f), viewProj);
            if (c.Z < 0f || c.W <= 1e-4f) return false;   // reaches the near plane: in your face, not hidden
            var s = ToScreen(c);
            minX = MathF.Min(minX, s.X); maxX = MathF.Max(maxX, s.X);
            minY = MathF.Min(minY, s.Y); maxY = MathF.Max(maxY, s.Y);
            minZ = MathF.Min(minZ, s.Z);
        }
        int x0 = Math.Max(0, (int)MathF.Floor(minX) - 1), x1 = Math.Min(BufferWidth - 1, (int)MathF.Ceiling(maxX) + 1);
        int y0 = Math.Max(0, (int)MathF.Floor(minY) - 1), y1 = Math.Min(BufferHeight - 1, (int)MathF.Ceiling(maxY) + 1);
        if (x0 > x1 || y0 > y1) return false;   // off screen: that's the frustum's call
        // 8x8 tiles wholly inside the box's rectangle are checked by their farthest depth
        for (int ty = y0 / Tile; ty <= y1 / Tile; ty++)
        {
            int py0 = Math.Max(y0, ty * Tile), py1 = Math.Min(y1, ty * Tile + Tile - 1);
            for (int tx = x0 / Tile; tx <= x1 / Tile; tx++)
            {
                int px0 = Math.Max(x0, tx * Tile), px1 = Math.Min(x1, tx * Tile + Tile - 1);
                if (px1 - px0 == Tile - 1 && py1 - py0 == Tile - 1)
                {
                    if (tileMax[ty * TilesX + tx] >= minZ) return false;
                    continue;
                }
                for (int y = py0; y <= py1; y++)
                {
                    int row = y * BufferWidth;
                    for (int x = px0; x <= px1; x++)
                        if (depth[row + x] >= minZ) return false;
                }
            }
        }
        Hidden++;
        return true;
    }
}
