using Microsoft.Xna.Framework;
using System;

namespace Engine.Rendering.Lighting;

/// <summary>
/// Light probes the game fills at run time, for maps lit live (no compiler bake). Stock Chisel gives models
/// spherical-harmonic ambient only from the compiler's bake (DisplayableEntity.CheckForLights, the baked branch); on a live
/// map it clears them and every model takes the flat AmbientLightColor. Here the game may supply nine coefficients per
/// position (the game projects the captured env_cubemaps), and the model shaders add them to the flat
/// ambient (ModelDefault_High/Med.frag). With no sampler set, the coefficients stay zero and nothing changes.
/// </summary>
public static class RuntimeProbes
{
    /// <summary>Writes nine SH coefficients (ModelCommon.glsl EvaluateSH order) for a world position, or zeros.</summary>
    public static Action<Vector3, Vector3[]> Sample;

    /// <summary>Raised after RenderEngine captures the env_cubemaps (at map load, and on r_buildcubemaps).</summary>
    public static Action Captured;

    /// <summary>One cubemap's capture is in: its six faces at <see cref="ProbeFaceSize"/> pixels (GL face order), already on
    /// the CPU, so the game needs no readback of its own.</summary>
    public static Action<Engine.Entities.EnvCubemap, Microsoft.Xna.Framework.Color[][]> CubeCaptured;

    /// <summary>The face size handed to <see cref="CubeCaptured"/> (128 >> 3).</summary>
    public const int ProbeFaceSize = 16;

    /// <summary>The game bumps this when the probes or their settings change; a model samples again only then, or when it moves.</summary>
    public static int Version;

    /// <summary>A model's SH, sampled again only when it moved 10 cm (the baked branch's threshold) or the probes changed.</summary>
    internal static void Fill(Vector3 position, Vector3[] sh, ref Vector3 lastPos, ref int lastVersion)
    {
        if (lastVersion == Version && Vector3.DistanceSquared(position, lastPos) <= 0.01f) return;
        lastVersion = Version;
        lastPos = position;
        if (Sample != null) Sample(position, sh);
        else Array.Clear(sh);
    }
}
