using Engine.Utils;
using Microsoft.Xna.Framework;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

/// <summary>
/// The Dark Mod's ambient model (design-rulings.md, "Ambient and outdoors: whatever TDM does").
/// <list type="bullet">
/// <item>One main ambient light, the one named <c>ambient_world</c>; if there is none, the ambient
/// light with the largest radius plays that role (tdm/game/Game_local.cpp:8024
/// FindMainAmbientLight, name set at :1543). Its colour is the base-pass ambient of every surface.</item>
/// <item>Location entities override it: while the player is inside a location that sets an ambient
/// colour, the main ambient takes that colour (Game_local.cpp:6062-6105: "Location color works by
/// setting the main ambient's color to the location's ambient color").</item>
/// <item>Every other ambient light the mapper places adds its own flat, unshadowed light inside
/// its radius, as an interaction pass (Game_local.cpp:6096-6105 treats them as uniform inside their
/// bounds).</item>
/// </list>
/// </summary>
public static class AmbientLighting
{
    /// <summary>Multiplier on the final ambient, for tuning.</summary>
    public readonly static CVarFloat Scale = new CVarFloat("r_ambientscale", 1f);

    /// <summary>
    /// Grey level used when a map has no ambient light at all (old maps). TDM would leave such a map
    /// black; see docs/lighting-questions.md.
    /// </summary>
    public readonly static CVarFloat Fallback = new CVarFloat("r_ambientfallback", 0.03f);

    public const string MainAmbientName = "ambient_world";

    public sealed class AmbientSource
    {
        public string Name;
        public RenderLight Light;      // colour, intensity, range, position
    }

    public sealed class Location
    {
        public string Name;
        public Engine.BrushEntity Volume;
        public Vector3 AmbientColor;   // linear colour * intensity; zero = "doesn't set ambient"
    }

    private static readonly List<AmbientSource> sources = new();
    private static readonly List<Location> locations = new();

    /// <summary>The main ambient light this frame (null if the map has none).</summary>
    public static AmbientSource Main { get; private set; }

    /// <summary>The location the player is in this frame (null outside every location).</summary>
    public static Location CurrentLocation { get; private set; }

    public static void Register(AmbientSource source)
    {
        if (!sources.Contains(source)) sources.Add(source);
    }

    public static void Unregister(AmbientSource source)
    {
        sources.Remove(source);
        if (Main == source) Main = null;
    }

    public static void Register(Location location)
    {
        if (!locations.Contains(location)) locations.Add(location);
    }

    public static void Unregister(Location location)
    {
        locations.Remove(location);
        if (CurrentLocation == location) CurrentLocation = null;
    }

    /// <summary>Is this source the main ambient? (It lights through the base pass, not a light pass.)</summary>
    public static bool IsMain(AmbientSource source) => FindMain() == source;

    private static AmbientSource FindMain()
    {
        foreach (var s in sources)
            if (string.Equals(s.Name, MainAmbientName, System.StringComparison.OrdinalIgnoreCase)) return s;

        AmbientSource largest = null;
        foreach (var s in sources)
            if (largest == null || s.Light.Range > largest.Light.Range) largest = s;
        return largest;
    }

    /// <summary>Resolves this frame's base-pass ambient colour.</summary>
    public static void Update()
    {
        Main = FindMain();

        // Only the non-main ambient lights draw as light passes.
        foreach (var s in sources)
            s.Light.Enabled = s != Main;

        Vector3 color;
        if (Main != null)
            color = Main.Light.Color * Main.Light.Intensity * LightStyles.GetTint(Main.Light);
        else
            color = new Vector3(Fallback);

        CurrentLocation = null;
        var eye = RenderEngine.CameraPosition;
        foreach (var location in locations)
        {
            if (location.Volume == null || location.Volume.IsDespawned) continue;
            if (!Contains(location.Volume, eye)) continue;
            CurrentLocation = location;
            break;
        }

        if (CurrentLocation != null && CurrentLocation.AmbientColor != Vector3.Zero)
            color = CurrentLocation.AmbientColor;

        LightManager.AmbientColor = color * Scale;
    }

    private static bool Contains(Engine.BrushEntity volume, Vector3 point)
    {
        foreach (var brush in volume.brushSet)
            if (RenderEngine.GetBrushWorldBounds(brush).Contains(point) != ContainmentType.Disjoint)
                return true;
        return false;
    }

    public static void Clear()
    {
        sources.Clear();
        locations.Clear();
        Main = null;
        CurrentLocation = null;
    }
}
