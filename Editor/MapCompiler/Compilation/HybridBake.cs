using MapCompiler.Compilation.GPU;
using MapCompiler.Compilation.GPU.Resources;
using Rockwall;
using System;
using System.Collections.Generic;

namespace MapCompiler.Compilation;

/// <summary>
/// Hybrid lighting, the bake side.
/// A lamp that casts shadows stays live, drawn per frame by the game, so characters and props cast real shadows
/// from it; only "No Shadows" lamps (Doom 3's noshadows, most of a Doom 3
/// map's lights, dhewm3 game/Light.cpp:158) are baked whole. Same rule as the runtime's (Engine HybridLighting.IsLive); also
/// live: the sun and moon (the time of day moves them), ambient fills, shootable lamps and lamps marked "Live".
/// A live lamp's direct light is left out of the lightmap (or it would be lit twice), but its bounce is baked: the bounce
/// is seeded from every lamp that stays lit (Unity's "Baked Indirect"), so a room lit by live lamps still gets its soft
/// bounce for free. Shootable lamps and the sun seed no bounce: one goes out, the other moves.
/// </summary>
public static class HybridBake
{
    /// <summary>Live lamps whose bounce is baked (filled by ParseLights).</summary>
    public static readonly List<Light> BounceOnly = new();

    public static bool IsLive(EntityReference ent)
    {
        string Prop(string name) => Array.Find(ent.Properties, p => p.Name == name).Value;
        return ent.EntityName is "DirectionalLight" or "AmbientLight" || Prop("Live") == "1" || Prop("Shootable") == "1"
            || Prop("No Shadows") != "1";
    }

    /// <summary>A live lamp (ParseLights): its bounce is baked unless it can go out or move.</summary>
    public static void KeepForBounce(EntityReference ent, Light light)
    {
        string Prop(string name) => Array.Find(ent.Properties, p => p.Name == name).Value;
        if (ent.EntityName is "DirectionalLight" or "AmbientLight" || Prop("Shootable") == "1") return;
        BounceOnly.Add(light);
    }

    /// <summary>The layer the bounce is seeded from: the baked lamps' direct light, plus the live lamps' when there are
    /// any (one more direct pass into a scratch layer; the lightmap itself keeps only the baked lamps' direct light).</summary>
    public static LightmapLayerResources SeedLayer(GpuLightmapper gpu, List<Light> baked, LightmapLayerResources bakedLayer, int resolution)
    {
        if (BounceOnly.Count == 0) return bakedLayer;
        var seed = gpu.CreateLayer(resolution);
        var all = new List<Light>(baked);
        all.AddRange(BounceOnly);
        gpu.RunDirectLightingPass(all, seed);
        Log($"bounce seeded from {baked.Count} baked + {BounceOnly.Count} live lamps");
        return seed;
    }

    static void Log(string s) => CompilerConsole.Step(s);
}
