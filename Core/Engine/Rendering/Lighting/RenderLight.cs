using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

public enum RenderLightType
{
    Point,
    Spot,
    /// <summary>Directional light at infinity (sun/moon). Doom 3 "parallel".</summary>
    Parallel,
}

/// <summary>
/// One runtime light. Every light in the world is one of these: map lights, the flashlight,
/// muzzle flashes, fire. They are all drawn the same way: a per-pixel additive interaction
/// pass with a hard shadow map (Doom 3 / The Dark Mod model).
/// </summary>
public sealed class RenderLight
{
    public RenderLightType Type = RenderLightType.Point;

    public Vector3 Position;

    /// <summary>Spot: cone axis. Parallel: the direction the light travels (sun to ground).</summary>
    public Vector3 Direction = Vector3.Down;

    /// <summary>Linear colour, multiplied by <see cref="Intensity"/>.</summary>
    public Vector3 Color = Vector3.One;
    public float Intensity = 1f;

    /// <summary>Point and spot reach, in world units. Nothing past it is lit.</summary>
    public float Range = 10f;

    /// <summary>Spot outer half-angle in degrees; the cone fades to zero here.</summary>
    public float SpotAngle = 45f;

    /// <summary>Spot inner half-angle in degrees; full brightness inside it.</summary>
    public float InnerAngle = 0f;

    public bool Enabled = true;

    /// <summary>
    /// Point lights only: when above zero, the light shades like a point light everywhere but only
    /// casts shadows inside a cone of this half-angle (degrees) along <see cref="Direction"/>, from
    /// one 2D shadow map; outside the cone it lights unshadowed. Killzone 2's "Frankenstein" light,
    /// used for muzzle flashes (KZ2_Valient_GDC09.pdf p.4). Cheaper than a cube map,
    /// and the shadows land where the gun points.
    /// </summary>
    public float ShadowConeAngle;

    /// <summary>
    /// Point lights only: when above zero, the shadow map is a rectangular frustum along
    /// <see cref="Direction"/> with this vertical field of view (degrees) and
    /// <see cref="ShadowAspect"/>, instead of a cone. The player's muzzle flash matches it to the
    /// camera so its shadows cover exactly what's on screen. Overrides <see cref="ShadowConeAngle"/>.
    /// </summary>
    public float ShadowFovY;
    /// <summary>Width / height of the <see cref="ShadowFovY"/> frustum.</summary>
    public float ShadowAspect = 1f;
    /// <summary>Up vector for the <see cref="ShadowFovY"/> frustum (the camera's); zero = world up.</summary>
    public Vector3 ShadowUp;

    /// <summary>Doom 3 "noshadows" spawnarg. Every light casts shadows unless the mapper opts out.</summary>
    public bool CastsShadows = true;

    /// <summary>Shadow map size for this light alone, texels; 0 = the r_shadowmapsize / r_shadowcubesize / r_sunshadowsize cvar.</summary>
    public int ShadowMapSize;

    /// <summary>Doom 3 "nospecular" spawnarg.</summary>
    public bool Specular = true;

    /// <summary>
    /// TDM ambient light: flat, unshadowed, no normal or specular response
    /// (tdm/glprogs/tdm_interaction.glsl computeAmbientInteraction).
    /// </summary>
    public bool Ambient;

    /// <summary>
    /// TDM parallelSky (tdm/renderer/frontend/RenderWorld.h:194, tdm/game/Light.cpp:181):
    /// a parallel light that starts in every area showing sky. Implies <see cref="RenderLightType.Parallel"/>.
    /// </summary>
    public bool ParallelSky;

    /// <summary>
    /// The light never moves (map-placed). Its leaf flood and world geometry are cached, and its
    /// shadow map is only re-rendered when something inside it moves.
    /// </summary>
    public bool IsStatic;

    /// <summary>Entity name, used to resolve light groups (switches and styles).</summary>
    public string Name;

    /// <summary>
    /// Displayables (models) and entities that never cast a shadow from this light. Doom 3 keeps
    /// the shooter's weapon out of its own muzzle flash this way
    /// (dhewm3/neo/game/Weapon.cpp:764-765, suppressShadowInLightID).
    /// </summary>
    public readonly HashSet<object> NoShadowCasters = new(ReferenceEqualityComparer.Instance);

    /// <summary>LightManager.ReceiverBounds, worked out once a frame.</summary>
    internal BoundingBox ReceiverBox;
    internal uint ReceiverFrame = uint.MaxValue;

    /// <summary>Optional per-frame hook, e.g. to follow a parent.</summary>
    public Action<RenderLight> OnPrepare;

    // ---- runtime state owned by LightManager / the interaction renderer ----

    /// <summary>Final linear colour this frame (colour * intensity * group/style scale).</summary>
    internal Vector3 FrameColor;
    internal bool VisibleThisFrame;
    internal Rectangle ScissorRect;
    internal BoundingBox Bounds;

    // Leaf flood (BSP leaf ids the light reaches through portals).
    internal ulong[] LeafBits = Array.Empty<ulong>();
    internal List<uint> Leaves = new();
    internal Vector3 FloodPosition = new(float.NaN);
    internal float FloodRange = -1f;
    internal int FloodGeneration = -1;

    internal object GeometryCache;
    internal object ShadowCache;

    public bool IsParallel => Type == RenderLightType.Parallel;

    /// <summary>Copies position/direction from a matrix (forward = spot axis).</summary>
    public void SetTransform(Vector3 position, Vector3 forward)
    {
        Position = position;
        if (forward.LengthSquared() > 1e-8f) Direction = Vector3.Normalize(forward);
    }
}
