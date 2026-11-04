using Engine.Compilation;
using Engine.Rendering.Lighting;
using Microsoft.Xna.Framework;
using Rockwall;
using System;
using System.Globalization;

namespace Engine.Entities
{
    /// <summary>
    /// TDM ambient light. The one named "ambient_world" (or, failing that, the largest) is the main
    /// ambient and colours every surface; any others add flat, unshadowed light inside their range.
    /// See Rendering/Lighting/AmbientLighting.cs.
    /// </summary>
    [EntityDescriptor("Flat, unshadowed ambient light. Name one ambient_world: it is the main ambient and covers the whole map. Any other adds light inside its Range.")]
    // Editor gizmo: the Range sphere (the editor leaves it out for ambient_world, which covers the map).
    [EntityVisualize(typeof(SphereVisualizer))]
    [VisualizerProperty(nameof(SphereVisualizer.Radius), "Range")]
    [VisualizerProperty(nameof(SphereVisualizer.Color), "Color")]
    [ExposeEntityProperty("Color", Rockwall.EntityPropertyType.Color, "Ambient colour. Keep it dark: it is the floor of the light gem.", defaultValue: "40,40,48")]
    [ExposeEntityProperty("Intensity", Rockwall.EntityPropertyType.Float, "Multiplier on Color.", defaultValue: "1")]
    [ExposeEntityProperty("Range", Rockwall.EntityPropertyType.Float, "Radius. The main ambient (named ambient_world) ignores it and covers the map.", defaultValue: "16")]
    public class AmbientLight : WorldEntity
    {
        public AmbientLight()
        {
            Controller = new AmbientLightController();
            IsLight = true;
            IgnoreCollision = true;
        }
    }

    public class AmbientLightController : EntityController
    {
        private AmbientLighting.AmbientSource source;

        public override void OnSpawn()
        {
            var color = (Color)entity.ReadProperty("Color", EntityPropertyType.Color);
            var light = new RenderLight
            {
                Type = RenderLightType.Point,
                Ambient = true,
                CastsShadows = false,
                Specular = false,
                IsStatic = true,
                Name = entity.Name,
                Position = entity.Position,
                Color = color.ToVector3(),
                Intensity = ReadFloat("Intensity", 1f),
                Range = ReadFloat("Range", 16f),
            };
            source = new AmbientLighting.AmbientSource { Name = entity.Name, Light = light };
            AmbientLighting.Register(source);
            LightManager.Add(light);
        }

        private float ReadFloat(string name, float fallback)
        {
            var raw = Array.Find(entity.properties ?? Array.Empty<EntityProperty>(), p => p.Name == name).Value;
            return string.IsNullOrEmpty(raw) ? fallback : float.Parse(raw, CultureInfo.InvariantCulture);
        }

        public override void OnDespawn()
        {
            if (source == null) return;
            AmbientLighting.Unregister(source);
            LightManager.Remove(source.Light);
            source = null;
        }

        public override void OnRender(GameTime gameTime) { }
        public override void OnUpdate(GameTime gameTime) { }
    }

    /// <summary>
    /// TDM info_location, as a brush volume: while the player is inside it, its ambient colour
    /// replaces the main ambient's (tdm/game/Game_local.cpp:6062-6090). Paint it with a
    /// trigger brush covering the area. An ambient colour of black leaves the main ambient alone.
    /// </summary>
    [EntityDescriptor("Brush volume (TDM info_location): while the player is inside, its Ambient Color replaces the main ambient. Build it from a trigger-textured brush.")]
    [ExposeEntityProperty("Ambient Color", Rockwall.EntityPropertyType.Color, "Ambient light while the player is in this location (TDM ambient_light). Black = keep the main ambient.", defaultValue: "0,0,0")]
    [ExposeEntityProperty("Ambient Intensity", Rockwall.EntityPropertyType.Float, "Multiplier on Ambient Color.", defaultValue: "1")]
    public class InfoLocation : BrushEntity
    {
        public InfoLocation()
        {
            Controller = new InfoLocationController();
            IgnoreCollision = true;
        }
    }

    public class InfoLocationController : EntityController
    {
        private AmbientLighting.Location location;

        public override void OnSpawn()
        {
            var color = (Color)entity.ReadProperty("Ambient Color", EntityPropertyType.Color);
            var raw = Array.Find(entity.properties ?? Array.Empty<EntityProperty>(), p => p.Name == "Ambient Intensity").Value;
            float intensity = string.IsNullOrEmpty(raw) ? 1f : float.Parse(raw, CultureInfo.InvariantCulture);

            location = new AmbientLighting.Location
            {
                Name = entity.Name,
                Volume = entity as BrushEntity,
                AmbientColor = color.ToVector3() * intensity,
            };
            AmbientLighting.Register(location);
        }

        public override void OnDespawn()
        {
            if (location != null) AmbientLighting.Unregister(location);
            location = null;
        }

        public override void OnRender(GameTime gameTime) { }
        public override void OnUpdate(GameTime gameTime) { }
    }
}
