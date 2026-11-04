// Not in upstream Chisel.
using Chisel.Models.Data;
using Microsoft.Xna.Framework;
using System;

namespace Rockwall2.Editor.Model.Utils;

/// <summary>
/// Assimp's CalculateTangentSpace writes NaN tangents/bitangents for vertices whose triangles have no
/// UV area (every corner on one UV point: Kenney's palette-textured props, parts of GE:S models).
/// A NaN tangent makes the lit pixel NaN, and the bloom downsample spreads it into a black,
/// screen-aligned block over the model. Replace any non-finite or zero basis vector with an
/// orthonormal one built from the normal (B = N x T, the handedness the importer's good data has).
/// On such faces the UV is constant, so the normal map is flat there and any basis lights the same.
/// </summary>
public static class TangentRepair
{
    static bool Bad(Vector3 v) =>
        !float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z) || v.LengthSquared() < 1e-12f;

    public static CSkinnedVertex Fix(CSkinnedVertex v)
    {
        Vector3 n = v.Normal;
        bool badT = Bad(v.Tangent), badB = Bad(v.Binormal);
        if (!badT && !badB && !Bad(n)) return v;

        if (Bad(n)) { n = Vector3.Up; v.Normal = n; }
        n = Vector3.Normalize(n);

        Vector3 t = v.Tangent;
        if (badT || Bad(t - n * Vector3.Dot(t, n)))
        {
            // Any axis not parallel to the normal.
            Vector3 axis = MathF.Abs(n.Y) < 0.9f ? Vector3.Up : Vector3.Right;
            t = Vector3.Cross(axis, n);
        }
        t = Vector3.Normalize(t - n * Vector3.Dot(t, n));
        v.Tangent = t;
        v.Binormal = Vector3.Cross(n, t);
        return v;
    }
}
