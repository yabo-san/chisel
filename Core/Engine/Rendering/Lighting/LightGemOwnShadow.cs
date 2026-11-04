using Engine.Utils;
using Microsoft.Xna.Framework.Graphics;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

/// <summary>
/// The player's own body never shadows the light gem. The Dark Mod hides the player's model and its
/// shadow from the gem's render (thedarkmod/renderer/frontend/tr_subview.cpp:594-607,
/// suppressShadowInViewID = VID_LIGHTGEM on the body and the head): the gem sphere sits inside the body,
/// so with a lamp overhead the head and shoulders would otherwise darken it, and how lit you are would
/// depend on your own silhouette. Everything else still shadows the gem (walls, guards, doors), and the
/// body still casts its shadow everywhere else (the floor, guards' shadow checks).
///
/// The shadow maps are shared with the main view, which has already drawn this frame with the body in
/// them. So for the gem's lights the body goes on each light's no-shadow list and their maps are drawn
/// again (only the dynamic layer changes: the static layer's cache key doesn't include the body), then
/// the list is put back. The next frame's main view sees the body again and redraws the dynamic layer,
/// which it does every frame anyway for an animated body.
/// r_lightgemownshadow 1 brings the old behaviour back (the body shadows the gem), for comparing.
/// </summary>
public static class LightGemOwnShadow
{
    /// <summary>What never shadows the gem: the player's entity and body models. The game fills it.</summary>
    public static readonly HashSet<object> Casters = new(ReferenceEqualityComparer.Instance);

    public readonly static CVarBool BodyShadowsGem = new CVarBool("r_lightgemownshadow", false);

    private static readonly List<(RenderLight light, object caster)> added = new();

    /// <summary>Draws the shadow maps of the gem's lights, leaving out <see cref="Casters"/>.</summary>
    internal static void RenderShadows(List<RenderLight> lights)
    {
        if (Casters.Count == 0 || BodyShadowsGem)
        {
            ShadowMaps.RenderVisible(lights, requireVisible: false);
            return;
        }

        added.Clear();
        foreach (var l in lights)
            foreach (var c in Casters)
                if (c != null && l.NoShadowCasters.Add(c)) added.Add((l, c));

        ShadowMaps.RenderVisible(lights, requireVisible: false);   // the ones the view didn't draw this frame
        ShadowMaps.RenderAgain(lights);                            // the ones it did, with the body in them

        foreach (var (l, c) in added) l.NoShadowCasters.Remove(c);
        added.Clear();
    }
}

internal static partial class ShadowMaps
{
    /// <summary>
    /// Draws the maps of shadowed lights again even if they were drawn this frame (their casters changed
    /// since: see <see cref="LightGemOwnShadow"/>). A map whose casters didn't change stays cached.
    /// </summary>
    internal static void RenderAgain(IReadOnlyList<RenderLight> lights)
    {
        if (!Enabled) return;
        var gd = MainEngine.Instance.GraphicsDevice;
        var oldBlend = gd.BlendState;
        var oldDepth = gd.DepthStencilState;
        var oldRaster = gd.RasterizerState;
        bool switched = false;

        var cpuWatch = System.Diagnostics.Stopwatch.StartNew();
        using (RenderTimings.Section(TimingSection.ShadowMaps))
        {
            foreach (var light in lights)
            {
                if (!WantsShadow(light, requireVisible: false)) continue;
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
        }
        LightingStats.ShadowCpuMs += cpuWatch.Elapsed.TotalMilliseconds;

        gd.BlendState = oldBlend;
        gd.DepthStencilState = oldDepth;
        gd.RasterizerState = oldRaster;
    }
}
