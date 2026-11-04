using Engine.Compilation;
using Engine.Rendering.Lighting;
using Engine.Scripting.Sound;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rockwall;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection.Metadata;
using System.Text;
using System.Threading.Tasks;

namespace Engine.Entities
{
    /// <summary>Shared spawn/despawn of the runtime light that a map light entity owns.</summary>
    public abstract class MapLightController : EntityController
    {
        public RenderLight RuntimeLight { get; protected set; }

        protected static Vector3 ReadColor(WorldEntity entity, string name)
        {
            var c = (Color)entity.ReadProperty(name, EntityPropertyType.Color);
            return c.ToVector3();
        }

        protected static float ReadFloat(WorldEntity entity, string name, float fallback)
        {
            var raw = Array.Find(entity.properties ?? Array.Empty<EntityProperty>(), p => p.Name == name).Value;
            return string.IsNullOrEmpty(raw) ? fallback : float.Parse(raw, CultureInfo.InvariantCulture);
        }

        protected static bool ReadBool(WorldEntity entity, string name)
        {
            var raw = Array.Find(entity.properties ?? Array.Empty<EntityProperty>(), p => p.Name == name).Value;
            if (string.IsNullOrEmpty(raw)) return false;
            if (int.TryParse(raw, out int i)) return i != 0;
            return bool.TryParse(raw, out bool b) && b;
        }

        /// <summary>Common spawnargs (Doom 3 noshadows / nospecular).</summary>
        protected void ApplyCommon(RenderLight light)
        {
            light.Name = entity.Name;
            light.IsStatic = true;
            light.CastsShadows = !ReadBool(entity, "No Shadows");
            light.Specular = !ReadBool(entity, "No Specular");

            Shootable = ReadBool(entity, "Shootable");
            HitRadius = ReadFloat(entity, "Hit Radius", 0.25f);
            if (Shootable) shootable.Add(this);
            Rendering.Lighting.HybridLighting.Register(entity, light);   // baked or live
        }

        // ---- Shootable lamps: a mapper-set property, off by default. A hit through the normal damage
        // path (OnTakeDamage) puts the light out for good, plays "Break Sound" and fires OnBroken.

        private static readonly List<MapLightController> shootable = new();

        /// <summary>Lamps that can still be shot out.</summary>
        public static IReadOnlyList<MapLightController> ShootableLights => shootable;

        public bool Shootable { get; private set; }
        public bool Broken { get; private set; }
        public float HitRadius { get; private set; }
        public Vector3 LampPosition => entity.Position;

        /// <summary>The nearest shootable lamp whose hit sphere the ray enters before maxDistance.</summary>
        public static MapLightController RayHitShootable(Ray ray, float maxDistance, out float distance)
        {
            MapLightController best = null;
            distance = maxDistance;
            foreach (var lamp in shootable)
            {
                var hit = ray.Intersects(new BoundingSphere(lamp.LampPosition, lamp.HitRadius));
                if (hit is float t && t >= 0f && t < distance) { distance = t; best = lamp; }
            }
            return best;
        }

        public override void OnTakeDamage(DamageInfo info)
        {
            if (!Shootable || Broken) return;
            Broken = true;
            shootable.Remove(this);
            LightManager.Remove(RuntimeLight);

            var sound = Array.Find(entity.properties ?? Array.Empty<EntityProperty>(), p => p.Name == "Break Sound").Value;
            if (!string.IsNullOrEmpty(sound)) SoundScriptManager.PlaySound(sound, entity.Position);

            entity.CallOutput("OnBroken", entity);
        }

        public override void OnDespawn()
        {
            shootable.Remove(this);
            LightManager.Remove(RuntimeLight);
            RuntimeLight = null;
        }

        public override void OnRender(GameTime gameTime) { }
        public override void OnUpdate(GameTime gameTime) { }
    }

    public class DirectionalLightController : MapLightController
    {
        public override void OnSpawn()
        {
            MainEngine.Instance.DirectionalLightDirection = Vector3.Transform(Vector3.Forward, Matrix.CreateFromQuaternion(entity.Rotation));
            MainEngine.Instance.DirectionalLightRightVector = Vector3.Transform(Vector3.Right, Matrix.CreateFromQuaternion(entity.Rotation));
            MainEngine.Instance.DirectionalLightForwardVector = Vector3.Transform(Vector3.Up, Matrix.CreateFromQuaternion(entity.Rotation));
            MainEngine.Instance.DirectionalLightRotation = entity.Rotation;

            string color = Array.Find(entity.properties, prop => prop.Name == "Color").Value;
            string[] colors = color.Split(',');

            string strength = Array.Find(entity.properties, prop => prop.Name == "Intensity").Value;

            MainEngine.Instance.DirectionalLightColor = new Color(byte.Parse(colors[0]), byte.Parse(colors[1]), byte.Parse(colors[2]), (byte)255);
            MainEngine.Instance.DirectionalLightStrength = float.Parse(strength, CultureInfo.InvariantCulture);

            color = Array.Find(entity.properties, prop => prop.Name == "Ambient Color").Value;
            colors = color.Split(',');

            strength = Array.Find(entity.properties, prop => prop.Name == "Ambient Intensity").Value;

            MainEngine.Instance.AmbientSkyColor = new Color(byte.Parse(colors[0]), byte.Parse(colors[1]), byte.Parse(colors[2]), (byte)255);
            MainEngine.Instance.AmbientSkylightStrength = float.Parse(strength, CultureInfo.InvariantCulture);

            MainEngine.ActiveStaticLights.Add(new Rockwall.Light
            {
                Type = Rockwall.Light.LightType.Directional,
                ID = int.Parse(Array.Find(entity.properties, prop => prop.Name == "ID").Value),
                TargetName = entity.Name,
            });

            // The sun/moon is a TDM parallelSky light: a parallel light that starts in every area
            // showing sky (tdm/game/Light.cpp:181), shadowed like any other light.
            RuntimeLight = new RenderLight
            {
                Type = RenderLightType.Parallel,
                ParallelSky = true,
                // DirectionalLightDirection points at the sun; the light travels the other way.
                Direction = -Vector3.Normalize(MainEngine.Instance.DirectionalLightDirection),
                Color = MainEngine.Instance.DirectionalLightColor.ToVector3(),
                Intensity = MainEngine.Instance.DirectionalLightStrength,
            };
            ApplyCommon(RuntimeLight);
            LightManager.Add(RuntimeLight);

            string skybox = Array.Find(entity.properties, prop => prop.Name == "Skybox").Value;
            if (!string.IsNullOrEmpty(skybox)) Skybox.SetSkyTexture(Skybox.LoadSkybox(MainEngine.Instance.Content, MainEngine.Instance.GraphicsDevice, skybox));
        }
    }
    [EntityDescriptor("The sun or moon: a parallel light entering through sky surfaces, plus the sky ambient and the skybox texture. Place one.")]
    [ExposeEntityProperty("Color", Rockwall.EntityPropertyType.Color, "Sun colour.")]
    [ExposeEntityProperty("Intensity", Rockwall.EntityPropertyType.Float, "Sun brightness.")]
    [ExposeEntityProperty("Ambient Color", Rockwall.EntityPropertyType.Color, "Sky ambient colour on surfaces that see the sky.")]
    [ExposeEntityProperty("Ambient Intensity", Rockwall.EntityPropertyType.Float, "Multiplier on Ambient Color.")]
    [ExposeEntityProperty("Skybox", Rockwall.EntityPropertyType.Texture, "Skybox texture set to draw behind sky surfaces.")]
    [ExposeEntityProperty("No Shadows", Rockwall.EntityPropertyType.Bool, "Doom 3 noshadows: this light casts no shadows.", defaultValue: "0")]
    [ExposeEntityProperty("No Specular", Rockwall.EntityPropertyType.Bool, "Doom 3 nospecular: diffuse only.", defaultValue: "0")]
    public class DirectionalLight : WorldEntity
    {
        public DirectionalLight()
        {
            Controller = new DirectionalLightController();
            IsLight = true;
            IgnoreCollision = true;
        }
    }

    [EntityDescriptor("Omni light that reaches Range. Per-pixel and shadowed in game. Shootable lamps go out for good when hit.")]
    // Editor gizmo: the reach of the light (DarkRadiant draws light volumes the same way).
    [EntityVisualize(typeof(SphereVisualizer))]
    [VisualizerProperty(nameof(SphereVisualizer.Radius), "Range")]
    [VisualizerProperty(nameof(SphereVisualizer.Color), "Color")]
    [ExposeEntityProperty("Color", Rockwall.EntityPropertyType.Color, "Light colour.")]
    [ExposeEntityProperty("Intensity", Rockwall.EntityPropertyType.Float, "Brightness at the lamp.")]
    [ExposeEntityProperty("Range", Rockwall.EntityPropertyType.Float, "Radius the light reaches, in units. Drawn as the sphere gizmo.")]
    [ExposeEntityProperty("No Shadows", Rockwall.EntityPropertyType.Bool, "Doom 3 noshadows: this light casts no shadows.", defaultValue: "0")]
    [ExposeEntityProperty("No Specular", Rockwall.EntityPropertyType.Bool, "Doom 3 nospecular: diffuse only.", defaultValue: "0")]
    [ExposeEntityProperty("Shootable", Rockwall.EntityPropertyType.Bool, "A bullet or explosion puts this light out for good, then fires OnBroken.", defaultValue: "0")]
    [ExposeEntityProperty("Hit Radius", Rockwall.EntityPropertyType.Float, "Shootable: radius of the lamp's hit sphere around the light.", defaultValue: "0.25")]
    [ExposeEntityProperty("Break Sound", Rockwall.EntityPropertyType.Sound, "Shootable: sound script played when it breaks.", defaultValue: "")]
    [RegisterEntityOutputs("OnBroken")]
    public class PointLight : WorldEntity
    {
        public PointLight()
        {
            Controller = new PointLightController();
            IsLight = true;
            IgnoreCollision = true;
        }
    }
    public class PointLightController : MapLightController
    {
        public override void OnSpawn()
        {
            string color = Array.Find(entity.properties, prop => prop.Name == "Color").Value;
            string[] colors = color.Split(',');

            string strength = Array.Find(entity.properties, prop => prop.Name == "Intensity").Value;
            string range = Array.Find(entity.properties, prop => prop.Name == "Range").Value;

            var staticLight = new Rockwall.Light
            {
                Color = new Color(byte.Parse(colors[0]), byte.Parse(colors[1]), byte.Parse(colors[2]), (byte)255),
                Intensity = float.Parse(strength, CultureInfo.InvariantCulture),
                Range = float.Parse(range, CultureInfo.InvariantCulture),
                Position = entity.Position,
                Type = Rockwall.Light.LightType.Point,
                TargetName = entity.Name,
                ID = int.Parse(Array.Find(entity.properties, prop => prop.Name == "ID").Value)
            };
            MainEngine.ActiveStaticLights.Add(staticLight);

            RuntimeLight = new RenderLight
            {
                Type = RenderLightType.Point,
                Position = entity.Position,
                Color = staticLight.Color.ToVector3(),
                Intensity = staticLight.Intensity,
                Range = staticLight.Range,
            };
            ApplyCommon(RuntimeLight);
            LightManager.Add(RuntimeLight);
        }
    }
    [EntityDescriptor("Cone light along the entity's forward with Range, Spot Angle and Inner Angle. Shootable lamps go out for good when hit.")]
    // Editor gizmo: the cone, Spot Angle being the half-angle from the axis (LightManager.cs
    // bounds it with Range * tan(SpotAngle)), along the entity's forward like the runtime light.
    [EntityVisualize(typeof(ConeVisualizer))]
    [VisualizerProperty(nameof(ConeVisualizer.Angle), "Spot Angle")]
    [VisualizerProperty(nameof(ConeVisualizer.Length), "Range")]
    [VisualizerProperty(nameof(ConeVisualizer.Color), "Color")]
    [ExposeEntityProperty("Color", Rockwall.EntityPropertyType.Color, "Light colour.")]
    [ExposeEntityProperty("Intensity", Rockwall.EntityPropertyType.Float, "Brightness at the lamp.")]
    [ExposeEntityProperty("Range", Rockwall.EntityPropertyType.Float, "How far the cone reaches, in units. Drawn as the cone gizmo.")]
    [ExposeEntityProperty("Spot Angle", Rockwall.EntityPropertyType.Float, "Full cone angle in degrees (the gizmo's rim).")]
    [ExposeEntityProperty("Inner Angle", Rockwall.EntityPropertyType.Float, "Angle in degrees inside which the light is full; it fades to the Spot Angle. 0 = hard edge.")]
    [ExposeEntityProperty("No Shadows", Rockwall.EntityPropertyType.Bool, "Doom 3 noshadows: this light casts no shadows.", defaultValue: "0")]
    [ExposeEntityProperty("No Specular", Rockwall.EntityPropertyType.Bool, "Doom 3 nospecular: diffuse only.", defaultValue: "0")]
    [ExposeEntityProperty("Shootable", Rockwall.EntityPropertyType.Bool, "A bullet or explosion puts this light out for good, then fires OnBroken.", defaultValue: "0")]
    [ExposeEntityProperty("Hit Radius", Rockwall.EntityPropertyType.Float, "Shootable: radius of the lamp's hit sphere around the light.", defaultValue: "0.25")]
    [ExposeEntityProperty("Break Sound", Rockwall.EntityPropertyType.Sound, "Shootable: sound script played when it breaks.", defaultValue: "")]
    [RegisterEntityOutputs("OnBroken")]
    public class SpotLight : WorldEntity
    {
        public SpotLight()
        {
            Controller = new SpotLightController();
            IsLight = true;
            IgnoreCollision = true;
        }
    }
    public class SpotLightController : MapLightController
    {
        public override void OnSpawn()
        {
            string color = Array.Find(entity.properties, prop => prop.Name == "Color").Value;
            string[] colors = color.Split(',');

            string strength = Array.Find(entity.properties, prop => prop.Name == "Intensity").Value;
            string range = Array.Find(entity.properties, prop => prop.Name == "Range").Value;
            string spotAngle = Array.Find(entity.properties, prop => prop.Name == "Spot Angle").Value;

            var staticLight = new Rockwall.Light
            {
                Color = new Color(byte.Parse(colors[0]), byte.Parse(colors[1]), byte.Parse(colors[2]), (byte)255),
                Intensity = float.Parse(strength, CultureInfo.InvariantCulture),
                Range = float.Parse(range, CultureInfo.InvariantCulture),
                Position = entity.Position,
                Rotation = Matrix.CreateFromQuaternion(entity.Rotation).Forward,
                Angle = float.Parse(spotAngle, CultureInfo.InvariantCulture),
                Type = Rockwall.Light.LightType.SpotLight,
                TargetName = entity.Name,
                ID = int.Parse(Array.Find(entity.properties, prop => prop.Name == "ID").Value)
            };
            MainEngine.ActiveStaticLights.Add(staticLight);

            RuntimeLight = new RenderLight
            {
                Type = RenderLightType.Spot,
                Position = entity.Position,
                // The entity's forward points from the lit surface back at the lamp (that's how
                // the bake reads it: MapCompiler directlight.glsl SpotFalloff); the cone shines the other way.
                Direction = -Vector3.Normalize(staticLight.Rotation),
                Color = staticLight.Color.ToVector3(),
                Intensity = staticLight.Intensity,
                Range = staticLight.Range,
                SpotAngle = staticLight.Angle,
                InnerAngle = ReadFloat(entity, "Inner Angle", 0f),
            };
            ApplyCommon(RuntimeLight);
            LightManager.Add(RuntimeLight);
        }
    }
}
