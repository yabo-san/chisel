namespace Engine.Rendering.Lighting;

/// <summary>Per-frame lighting counters, shown by "showtimings 1".</summary>
public static class LightingStats
{
    public static int InteractionLights;
    public static int InteractionDraws;
    /// <summary>Where the interaction draws went: world (and batched detail) surfaces, brush entities drawn one by one, models.</summary>
    public static int WorldDraws, BrushDraws, ModelDraws;
    /// <summary>Instanced model draws (interaction and shadow) and the copies they drew.</summary>
    public static int InstancedDraws, Instances;
    /// <summary>Moving shadow casters left out because their shadow can't reach the view.</summary>
    public static int CastersCulled;
    /// <summary>Dynamic cube-map faces left as they were (no moving caster in them now or before).</summary>
    public static int ShadowFacesSkipped;
    /// <summary>Lights left out because their whole volume is behind an occluder (BoxOcclusion).</summary>
    public static int LightsOccluded;
    public static int ShadowMapsRendered;
    public static int ShadowMapsCached;
    public static int ShadowDraws;
    public static int ShadowStaticRendered;
    public static int ShadowDynamicRendered;
    /// <summary>CPU time spent building shadow maps this frame (submission, not GPU time).</summary>
    public static double ShadowCpuMs;
    /// <summary>Running totals for perf windows (reset by the caller).</summary>
    public static double ShadowCpuMsTotal;
    public static long ShadowMapsRenderedTotal, ShadowStaticTotal, ShadowDynamicTotal, ShadowCachedTotal;

    internal static void CountDraw(bool shadow)
    {
        if (shadow) ShadowDraws++; else InteractionDraws++;
    }

    public static string Summary { get; private set; } = "";

    internal static void EndFrame()
    {
        Summary = $"{InteractionLights} lit passes, {InteractionDraws} interaction draws (world {WorldDraws}, brushes {BrushDraws}, models {ModelDraws}), " +
                  $"shadow maps {ShadowMapsRendered} drawn ({ShadowStaticRendered} static, {ShadowDynamicRendered} dynamic layers) / {ShadowMapsCached} cached, " +
                  $"{ShadowDraws} shadow draws, shadow cpu {ShadowCpuMs:0.00} ms, {InstancedDraws} instanced draws of {Instances} copies, {CastersCulled} casters culled, {ShadowFacesSkipped} cube faces skipped, {LightsOccluded} lights occluded, {BoxOcclusion.Hidden}/{BoxOcclusion.Tests} boxes occluded, coverage buffer {BoxOcclusion.DrawMs:0.00} ms";
        ShadowCpuMsTotal += ShadowCpuMs;
        ShadowMapsRenderedTotal += ShadowMapsRendered;
        ShadowStaticTotal += ShadowStaticRendered;
        ShadowDynamicTotal += ShadowDynamicRendered;
        ShadowCachedTotal += ShadowMapsCached;
        InteractionLights = InteractionDraws = ShadowMapsRendered = ShadowMapsCached = ShadowDraws = 0;
        WorldDraws = BrushDraws = ModelDraws = 0;
        InstancedDraws = Instances = CastersCulled = ShadowFacesSkipped = LightsOccluded = 0;
        ShadowStaticRendered = ShadowDynamicRendered = 0;
        ShadowCpuMs = 0;
    }
}
