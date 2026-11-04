using Chisel.Utils;
using Engine.Utils;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

/// <summary>
/// Hybrid lighting. Stock Chisel
/// lights a map one way or the other: the compiler's lightmaps and probes (<see cref="LightManager.BakedLighting"/>), or
/// every light drawn per frame. Here a baked map keeps both: the bake holds the lamps that cast no shadows (Rockwall's
/// "No Shadows", Doom 3's noshadows: most of a Doom 3 map's lights, dhewm3 game/Light.cpp:158), and every lamp that
/// casts shadows stays live, so characters and props cast real shadows from it (the bake knows only the walls). Also live: the sun and moon (time of day moves them),
/// shootable lamps, lamps marked "Live", and every light made in code (flashlight, muzzle flash, headlights). Ambient
/// fills are off on a baked map: the bake's bounce replaces them. Why: every live lamp is paid again in each
/// splitscreen view, while baked light costs nothing per view.
/// The compiler leaves the same lamps out of the bake (MapCompiler HybridBake.IsLive), so none is lit twice.
/// </summary>
public static class HybridLighting
{
    /// <summary>"r_hybrid 0" draws a baked map's baked lamps live too, as stock Chisel's all-dynamic mode (for comparing).</summary>
    public static readonly CVarBool Enabled = new CVarBool("r_hybrid", true);

    static readonly HashSet<RenderLight> baked = new(ReferenceEqualityComparer.Instance);

    /// <summary>Lamps the bake holds on this map.</summary>
    public static int BakedCount => baked.Count;

    /// <summary>The sun is always live: the time of day turns it, and a baked sun would stay where the compiler saw it.</summary>
    public static bool SunLive => true;

    /// <summary>Whether a map light entity stays live (drawn per frame) instead of baked. Same rule as the compiler's.</summary>
    public static bool IsLive(string className, Func<string, string> prop) =>
        className is "DirectionalLight" or "AmbientLight" || prop("Live") == "1" || prop("Shootable") == "1"
        || prop("No Shadows") != "1";

    /// <summary>A map lamp spawned (LightEntities ApplyCommon): baked lamps are skipped per frame on a baked map; a live one
    /// leaves the static-light list the models read, or the models would light it twice (baked list + its own pass).</summary>
    public static void Register(WorldEntity entity, RenderLight light)
    {
        if (light.IsParallel || light.Ambient) return;   // the sun stays in the static list (models read its sky bits)
        string Prop(string name) => Array.Find(entity.properties, p => p.Name == name).Value;
        if (IsLive(entity.GetType().Name, Prop))
        {
            MainEngine.ActiveStaticLights.RemoveAll(l => l.TargetName == entity.Name && l.Type != Rockwall.Light.LightType.Directional
                                                          && l.Position == entity.Position);
            return;
        }
        baked.Add(light);
    }

    /// <summary>Whether the per-frame passes (interactions, shadow maps, forward lights, the light gem) skip this light.</summary>
    public static bool SkipLive(RenderLight light) =>
        LightManager.BakedLighting && Enabled && (baked.Contains(light) || light.Ambient);

    /// <summary>A map finished loading: a map compiled with a bake (a .clm next to it) lights the hybrid way.</summary>
    public static void OnMapLoaded(bool hasLightmaps)
    {
        MainEngine.Instance.Console.Execute($"r_bakedlighting {(hasLightmaps ? 1 : 0)}");
    }

    /// <summary>Called as a map starts loading, before its lights spawn.</summary>
    public static void Clear() => baked.Clear();

    // ---- the light gem ----
    static Vector3 gemCenter;

    /// <summary>Where the gem is measured this frame (LightGem.Render).</summary>
    public static void GemAt(Vector3 center) => gemCenter = center;

    /// <summary>
    /// What the gem adds to its rendered live light: on a live-lit map the flat ambient's grey (as before); on a baked map
    /// the baked bounce at the gem (the light probe the models read) plus the baked lamps that reach it and aren't blocked from it, by the models' own static-light falloff
    /// (ModelCommon.glsl CalculateStaticLighting: colour x intensity x (1 - d/range)^2, facing the lamp), masked by the
    /// compiler's per-node visibility bits like the models (DisplayableEntity.cs:209) and Thief's gem
    /// (darkengine/src/render/objlight.c:431-475 compute_object_lighting).
    /// </summary>
    public static float GemBase(Vector3 flatAmbient)
    {
        if (!LightManager.BakedLighting || !Enabled) return Luma(flatAmbient);
        var bundle = LightNodeTraversal.GetClosestNodeBundle(gemCenter);
        Rockwall.LightNodeBundle.LightData[] data = null;
        Vector3 sum = Vector3.Zero;
        if (bundle != null)
        {
            var nodes = bundle.GetClosest(CMath.ClampToBoundingBox(gemCenter, bundle.Box));
            if (nodes.Length > 0)
            {
                data = nodes[0].Data;
                // the baked bounce at the gem, from the probe the models read (ModelDefault EvaluateSH): its brightest
                // side, the constant band plus the linear band's strength, like the gem's brightest triangle
                var c = nodes[0].IndirectCoefficients;
                if (c != null && c.Length >= 4)
                {
                    float dc = Luma(c[0]) * 0.282095f;
                    float lin = new Vector3(Luma(c[3]), Luma(c[1]), Luma(c[2])).Length() * 0.488603f;
                    sum += new Vector3(MathF.Max(0f, dc + lin));
                }
            }
        }
        foreach (var l in MainEngine.ActiveStaticLights)
        {
            if (l.Type == Rockwall.Light.LightType.Directional || l.Intensity <= 0f || l.Range <= 0f) continue;
            float d = Vector3.Distance(gemCenter, l.Position);
            if (d >= l.Range) continue;
            if (data != null)
            {
                bool blocked = false;
                foreach (var n in data) if (n.LightNum == l.ID) { blocked = n.LightBlocked; break; }
                if (blocked) continue;
            }
            float f = 1f - d / l.Range;
            sum += l.Color.ToVector3() * l.Intensity * f * f;
        }
        return Luma(sum);   // the bounce went in as grey, so its luma is itself
    }

    static float Luma(Vector3 c) => 0.299f * c.X + 0.587f * c.Y + 0.114f * c.Z;
}
