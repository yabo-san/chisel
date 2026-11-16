using Engine.Utils;
using Microsoft.Xna.Framework;

namespace Engine.Rendering.Lighting;

/// <summary>
/// Lit cubemap captures. Stock Chisel captures env_cubemaps with the base pass only (the per-light passes record
/// for the main view alone, RenderEngine.RenderWorld mainView), so on a live-lit map every capture held the sky and black
/// walls. Here each cube face gets the main view's light setup for its own camera: the lights it can see (PVS from the
/// probe), their shadow maps, then the same per-light passes the main view draws. The game turns the captures into light
/// probes and recaptures when the hour or the weather changes; between captures this costs
/// nothing. r_cubemap_lit 0 goes back to stock (sky only).
/// </summary>
public static class CaptureLighting
{
    public static readonly CVarBool Enabled = new CVarBool("r_cubemap_lit", true);

    /// <summary>True while a capture draws with light passes (RenderWorld's mainView for the capture).</summary>
    public static bool Lit => Enabled && InteractionRenderer.Enabled;

    /// <summary>A face's view matrix is set, its render target not yet bound: lights and shadow maps for this view.</summary>
    static readonly System.Diagnostics.Stopwatch watch = new();
    static int faces;

    internal static void BeginFace(int size)
    {
        if (!watch.IsRunning) { watch.Restart(); faces = 0; }
        faces++;
        if (!Lit) return;
        LightManager.PrepareFrame();
        var whole = new Rectangle(0, 0, size, size);   // the main view's scissors are in its own pixels: light the whole face
        foreach (var light in LightManager.VisibleLights) light.ScissorRect = whole;
        InteractionRenderer.BeginFrame();
        ShadowMaps.RenderVisible(LightManager.VisibleLights);   // leaves the screen target bound; the capture binds its face next
        RenderEngine.ApplyFrameLighting();
    }

    /// <summary>All faces done and the main view's matrices restored: the main view's lights and shadows again.</summary>
    internal static void End()
    {
        if (watch.IsRunning)
        {
            watch.Stop();
            System.Console.WriteLine($"[cubemaps] {faces} faces captured{(Lit ? ", lit" : "")} in {watch.Elapsed.TotalMilliseconds:0} ms");
        }
        if (!Lit) return;
        InteractionRenderer.BeginFrame();
        LightManager.PrepareFrame();
        RenderEngine.ApplyFrameLighting();
    }
}
