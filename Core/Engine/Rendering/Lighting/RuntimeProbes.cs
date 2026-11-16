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

    internal static void Fill(Vector3 position, Vector3[] sh)
    {
        if (Sample != null) Sample(position, sh);
        else Array.Clear(sh);
    }
}
