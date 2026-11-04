using System;
using Microsoft.Xna.Framework;

namespace Engine.Rendering;

/// <summary>the sky's colour multiplier; the game's time of day dims it at night (Skybox.Draw).</summary>
public static class SkyTint
{
    public static Vector3 Color = Vector3.One;
}

/// <summary>The game draws its own sky in place of the sky picture (Skybox.Draw), e.g. one coloured by the hour with
/// the sun moving through it. Given the view and projection; true: drawn, skip the
/// picture. The picture still lights reflections (Skybox.GetSkyTexture).</summary>
public static class SkyOverride
{
    public static Func<Matrix, Matrix, bool> Draw;
}

/// <summary>extra lines the game adds under the FPS overlay (showfps / Tab), e.g. the time of day.</summary>
public static class DebugOverlay
{
    public static Func<string> Extra;
    public static string Lines() => Extra == null ? "" : Extra();
}

/// <summary>a brush whose faces the map compiler trimmed (it overlaps another brush) can be left
/// with points all in one plane; Jolt can't make a hull of them and crashes reading it
/// (PhysicsEngine.BuildBrushSetShape), so such a brush is skipped.</summary>
public static class SafeHull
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
}

/// <summary>when a brush entity's hull can't be built, its collision is its bounding box
/// (every brush in our generated maps is a box), so it still blocks.</summary>
public static class BrushBoxFallback
{
    public static void Add(JoltPhysicsSharp.StaticCompoundShapeSettings compound, Microsoft.Xna.Framework.BoundingBox bounds, Microsoft.Xna.Framework.Vector3 anchor, float density)
    {
        var half = Microsoft.Xna.Framework.Vector3.Max((bounds.Max - bounds.Min) * 0.5f, new Microsoft.Xna.Framework.Vector3(0.01f));
        var center = (bounds.Max + bounds.Min) * 0.5f - anchor;
        var box = new JoltPhysicsSharp.BoxShape(new System.Numerics.Vector3(half.X, half.Y, half.Z), MathF.Min(0.01f, MathF.Min(half.X, MathF.Min(half.Y, half.Z)) * 0.5f));
        box.Density *= density;
        compound.AddShape(new System.Numerics.Vector3(center.X, center.Y, center.Z), System.Numerics.Quaternion.Identity, box);
    }
}
