using Microsoft.Xna.Framework;

namespace Engine.Rendering.Lighting;

/// <summary>
/// Light groups and light styles, applied to dynamic lights. A LightGroup entity that targets a
/// light by name is now a switch and a colour/intensity curve on that light: disabled groups turn
/// the light off, the group's colour tints it, and its style (LightStyleRegistry) scales it over
/// time. With the bake gone these used to recomposite lightmap layers
/// (LightGroupRuntime.Update); now they drive the light directly.
/// </summary>
public static class LightStyles
{
    /// <summary>Per-channel multiplier for this frame (zero when the light's group is off).</summary>
    public static Vector3 GetTint(RenderLight light)
    {
        if (string.IsNullOrEmpty(light.Name)) return Vector3.One;

        var group = LightGroupRuntime.GetCorrespondingGroup(light.Name);
        if (string.IsNullOrEmpty(group)) return Vector3.One;

        // Resolved every LightGroupRuntime tick: enabled groups only, style already applied.
        if (LightGroupRuntime.TryGetResolvedTint(group, out var tint, out var intensity))
            return tint * intensity;

        return Vector3.Zero;
    }
}
