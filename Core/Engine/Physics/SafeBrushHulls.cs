using System;

namespace Engine.Physics;

/// <summary>A brush whose faces the map compiler trimmed (it overlaps another brush) can be left with points
/// all in one plane; Jolt can't make a hull of them and crashes reading it (PhysicsEngine.BuildBrushSetShape).
/// Such a brush gets its bounding box instead, so it still blocks.</summary>
public static class SafeBrushHulls
{
    public static bool Flat(System.Numerics.Vector3[] p)
    {
        if (p.Length < 4) return true;
        // a plane through three points that aren't in a line; flat if every point lies on it
        for (int i = 1; i < p.Length; i++)
            for (int j = i + 1; j < p.Length; j++)
            {
                var n = System.Numerics.Vector3.Cross(p[i] - p[0], p[j] - p[0]);
                float len = n.Length();
                if (len < 1e-6f) continue;
                n /= len;
                foreach (var q in p)
                    if (MathF.Abs(System.Numerics.Vector3.Dot(q - p[0], n)) > 1e-3f) return false;
                return true;
            }
        return true;
    }

    public static void AddBox(JoltPhysicsSharp.StaticCompoundShapeSettings compound, Microsoft.Xna.Framework.BoundingBox bounds, Microsoft.Xna.Framework.Vector3 anchor, float density)
    {
        var half = Microsoft.Xna.Framework.Vector3.Max((bounds.Max - bounds.Min) * 0.5f, new Microsoft.Xna.Framework.Vector3(0.01f));
        var center = (bounds.Max + bounds.Min) * 0.5f - anchor;
        var box = new JoltPhysicsSharp.BoxShape(new System.Numerics.Vector3(half.X, half.Y, half.Z), MathF.Min(0.01f, MathF.Min(half.X, MathF.Min(half.Y, half.Z)) * 0.5f));
        box.Density *= density;
        compound.AddShape(new System.Numerics.Vector3(center.X, center.Y, center.Z), System.Numerics.Quaternion.Identity, box);
    }
}
