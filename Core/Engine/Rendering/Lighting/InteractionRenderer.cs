using System.Linq;
using Engine.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rockwall;
using System;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

/// <summary>
/// Per-light additive lighting, Doom 3 style
/// (dhewm3/neo/renderer/draw_common.cpp RB_STD_DrawView: depth pre-pass, then
/// RB_ARB2_DrawInteractions once per light). The base pass lays down depth and the ambient term;
/// then, for every visible light, everything that light touches is drawn again with additive
/// blending, depth test LESS-EQUAL against the existing depth, no depth writes, clipped to the
/// light's scissor rectangle.
///
/// Opaque models and brush entities are recorded as the base pass draws them and replayed per
/// light, so the light passes use exactly the matrices and bones of the base pass.
/// </summary>
public static class InteractionRenderer
{
    public readonly static CVarInt DebugMode = new CVarInt("r_lightdebug", 0);

    public static bool Enabled => LightManager.DrawLights;   // the hybrid draws live lights on a baked map too (HybridLighting.cs)

    /// <summary>True while the main player view is drawing (not reflections, cubemaps or the 3D skybox).</summary>
    public static bool Recording;

    /// <summary>The entity whose OnRender is running, so its models can be matched to no-shadow lists.</summary>
    public static object CurrentOwner;

    internal struct ModelRecord
    {
        public CModelDisplay Model;
        public Matrix View, Projection, World;
        public BoundingBox Bounds;
        public bool OnScreen;
        public object Owner;
        /// <summary>Submitted only to cast shadows (a first-person body); always a world caster.</summary>
        public bool ShadowOnly;
    }

    /// <summary>A brush drawn this frame: its world bounds worked out once, not once per light.</summary>
    internal struct BrushRecord
    {
        public int Brush;
        public BoundingBox Bounds;
        public bool OnScreen;
    }

    private static readonly List<ModelRecord> models = new();
    private static readonly List<BrushRecord> brushes = new();
    private static readonly HashSet<int> brushSet = new();
    private static int modelsFlushed, brushesFlushed;
    private static bool worldFlushed;

    internal static IReadOnlyList<ModelRecord> Models => models;
    internal static IReadOnlyList<BrushRecord> Brushes => brushes;

    private static readonly BlendState additive = new BlendState
    {
        ColorSourceBlend = Blend.One,
        ColorDestinationBlend = Blend.One,
        AlphaSourceBlend = Blend.Zero,
        AlphaDestinationBlend = Blend.One,
        ColorBlendFunction = BlendFunction.Add,
        AlphaBlendFunction = BlendFunction.Add,
    };

    private static readonly DepthStencilState lightDepth = new DepthStencilState
    {
        DepthBufferEnable = true,
        DepthBufferWriteEnable = false,
        DepthBufferFunction = CompareFunction.LessEqual,
    };

    // World brushes are wound one way, models the other (see RenderEngine.Render).
    // A mirrored view (a cubemap capture, Displayable.FlipWinding) turns both windings round (CaptureLighting.cs).
    private static readonly RasterizerState worldScissor = new RasterizerState { CullMode = CullMode.CullClockwiseFace, ScissorTestEnable = true };
    private static readonly RasterizerState modelScissor = new RasterizerState { CullMode = CullMode.CullCounterClockwiseFace, ScissorTestEnable = true };
    internal static RasterizerState WorldScissor => Displayable.FlipWinding ? modelScissor : worldScissor;
    internal static RasterizerState ModelScissor => Displayable.FlipWinding ? worldScissor : modelScissor;
    internal static readonly RasterizerState NoCullScissor = new RasterizerState { CullMode = CullMode.None, ScissorTestEnable = true };

    /// <summary>Another view in the same frame (a cubemap face): forget the draws, keep this frame's shadow maps.</summary>
    internal static void BeginView()
    {
        models.Clear();
        brushes.Clear();
        brushSet.Clear();
        modelsFlushed = brushesFlushed = 0;
        worldFlushed = false;
        Recording = false;
    }

    /// <summary>Start of a frame: forget last frame's draws.</summary>
    public static void BeginFrame()
    {
        LightingStats.EndFrame();
        models.Clear();
        brushes.Clear();
        brushSet.Clear();
        modelsFlushed = brushesFlushed = 0;
        worldFlushed = false;
        Recording = false;
        ShadowMaps.BeginFrame();
    }

    public static void RecordModel(CModelDisplay model, Matrix view, Matrix projection, Matrix world, BoundingBox bounds, bool onScreen, bool shadowOnly = false)
    {
        // Shadow-only casters may be submitted before the main view starts recording (from
        // OnBeforeRender), so they exist when the first flush renders the shadow maps.
        if (!Recording && !shadowOnly) return;
        models.Add(new ModelRecord
        {
            Model = model,
            View = view,
            Projection = projection,
            World = world,
            Bounds = bounds,
            OnScreen = onScreen,
            Owner = CurrentOwner,
            ShadowOnly = shadowOnly,
        });
    }

    /// <summary>
    /// Records a brush the base pass draws (or culls: off-screen brush entities still cast shadows).
    /// Brushes that are all glass are left out: no light pass draws or shadows them.
    /// </summary>
    public static void RecordBrush(int brush, BoundingBox bounds)
    {
        if (!Recording) return;
        if (!brushSet.Add(brush)) return;
        if (!RenderEngine.BrushHasOpaqueSurface(brush)) return;
        brushes.Add(new BrushRecord
        {
            Brush = brush,
            Bounds = bounds,
            OnScreen = RenderEngine.CameraBoundingFrustum == null
                || (RenderEngine.CameraBoundingFrustum.Contains(bounds) != ContainmentType.Disjoint && !BoxOcclusion.IsOccluded(bounds, 4)),
        });
    }

    /// <summary>
    /// Draws every visible light over what the base pass has drawn since the last flush.
    /// The first flush of a frame also lights the static world and props.
    /// </summary>
    public static void Flush()
    {
        if (!Enabled || !Recording)
        {
            modelsFlushed = models.Count;
            brushesFlushed = brushes.Count;
            return;
        }

        var gd = MainEngine.Instance.GraphicsDevice;
        bool includeWorld = !worldFlushed;
        worldFlushed = true;

        // Nothing new since the last flush (usually the deferred-entity flush): skip the light loop.
        if (!includeWorld && modelsFlushed == models.Count && brushesFlushed == brushes.Count) return;

        // Shadow maps first, all at once, so the scene target is only left and re-bound once.
        ShadowMaps.RenderVisible(LightManager.VisibleLights);

        var oldBlend = gd.BlendState;
        var oldDepth = gd.DepthStencilState;
        var oldRaster = gd.RasterizerState;
        var oldScissor = gd.ScissorRectangle;

        gd.BlendState = additive;
        gd.DepthStencilState = lightDepth;

        var view = RenderEngine.ViewMatrix;
        var projection = RenderEngine.ProjectionMatrix;

        foreach (var light in LightManager.VisibleLights)
        {
            LightingStats.InteractionLights++;
            gd.ScissorRectangle = light.ScissorRect;

            ApplyLightUniforms(light);

            int d0 = LightingStats.InteractionDraws;
            if (includeWorld)
            {
                DrawWorld(light, view, projection);
                DrawProps(light, view, projection);
                TerrainInteraction.Draw(light, view, projection, NoCullScissor);
            }
            int d1 = LightingStats.InteractionDraws;
            LightingStats.WorldDraws += d1 - d0;
            int brushDraws = 0;

            for (int i = brushesFlushed; i < brushes.Count; i++)
            {
                var b = brushes[i];
                int brush = b.Brush;
                if (!b.OnScreen) continue;
                // Batched detail brushes come with the light's world geometry (DrawWorld).
                if (includeWorld && DetailBatch.IsBatched(brush)) continue;
                if (!light.IsParallel && !b.Bounds.Intersects(light.Bounds)) continue;
                RenderEngine.Instance_WorldShaderViewProjection(view, projection);
                RenderEngine.DrawBrushLightPass(brush, false, WorldScissor, NoCullScissor);
                brushDraws++;
            }
            LightingStats.BrushDraws += brushDraws;
            int m0 = LightingStats.InteractionDraws;

            litModels.Clear();
            for (int i = modelsFlushed; i < models.Count; i++)
            {
                var r = models[i];
                if (!r.OnScreen) continue;
                if (!light.IsParallel && !r.Bounds.Intersects(light.Bounds)) continue;
                litModels.Add(i);
            }
            // copies of one rigid mesh in one draw (ModelInstancing); the rest one by one
            ModelInstancing.Draw(false, view, projection, models, litModels, ModelScissor, NoCullScissor);
            LightingStats.ModelDraws += LightingStats.InteractionDraws - m0;
        }

        modelsFlushed = models.Count;
        brushesFlushed = brushes.Count;

        // Leave the shared shaders the way the base pass expects them.
        RenderEngine.Instance_WorldShaderViewProjection(view, projection);
        RestoreBaseTechniques();

        gd.BlendState = oldBlend;
        gd.DepthStencilState = oldDepth;
        gd.RasterizerState = oldRaster;
        gd.ScissorRectangle = oldScissor;
    }

    private static void DrawWorld(RenderLight light, Matrix view, Matrix projection)
    {
        var gd = MainEngine.Instance.GraphicsDevice;
        IndexBuffer ib = null;
        List<(int material, int start, int count)> ranges = null;

        if (light.IsParallel)
        {
            if (!RenderEngine.TryGetCameraLeafGeometry(out ib, out ranges)) ib = null;
        }
        else
        {
            var geometry = LightWorldGeometry.Get(light);
            ib = geometry?.Lit;
            ranges = geometry?.LitRanges;
        }

        var shader = MainEngine.Instance.WorldShader;
        shader.SetTechnique("Interaction");
        shader.Param("World").SetValue(RenderEngine.WorldMatrix);
        shader.Param("View").SetValue(view);
        shader.Param("Projection").SetValue(projection);

        if (ib != null)
        {
            gd.SetVertexBuffer(RenderEngine.StaticGeometryVertexBuffer);
            gd.Indices = ib;
        }

        foreach (var (material, start, count) in ib != null ? ranges : Enumerable.Empty<(int, int, int)>())
        {
            if (material < 0 || material >= GlobalMapData.LoadedMaterials.Length) continue;
            var mat = GlobalMapData.LoadedMaterials[material];
            if (mat.Transparent) continue;

            RenderEngine.ApplyInteractionTextures(shader, mat);
            gd.RasterizerState = mat.NoCull ? NoCullScissor : WorldScissor;
            shader.ApplyPass(0);
            gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, start, count / 3);
            LightingStats.CountDraw(false);
        }

        // Detail brushes in the light volume (all of them for the sun): one draw per material (DetailBatch).
        IndexBuffer detailIb = null;
        List<(int material, int start, int count)> detailRanges = null;
        if (DetailBatch.VertexBuffer != null)
        {
            if (light.IsParallel) { detailIb = DetailBatch.All; detailRanges = DetailBatch.AllRanges; }
            else if (LightWorldGeometry.Get(light) is { DetailLit: not null } lg) { detailIb = lg.DetailLit; detailRanges = lg.DetailRanges; }
        }
        if (detailIb != null)
        {
            gd.SetVertexBuffer(DetailBatch.VertexBuffer);
            gd.Indices = detailIb;
            foreach (var (material, start, count) in detailRanges)
            {
                if (material < 0 || material >= GlobalMapData.LoadedMaterials.Length) continue;
                var mat = GlobalMapData.LoadedMaterials[material];
                if (mat.Transparent) continue;

                RenderEngine.ApplyInteractionTextures(shader, mat);
                gd.RasterizerState = mat.NoCull ? NoCullScissor : WorldScissor;
                shader.ApplyPass(0);
                gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, start, count / 3);
                LightingStats.CountDraw(false);
            }
        }
    }

    private static readonly List<uint> leafScratch = new();
    private static readonly List<int> litModels = new();

    /// <summary>
    /// Leaves a light lights in this view: its flood (limited to the camera PVS unless the
    /// leaves are wanted for shadow casting), or the camera PVS for parallel lights.
    /// </summary>
    internal static List<uint> GetLitLeaves(RenderLight light, bool forShadows = false)
    {
        leafScratch.Clear();
        if (!MainEngine.LoadedMapHasVis) return leafScratch;

        uint camLeaf = RenderEngine.CameraLeaf;
        if (light.IsParallel)
        {
            if (camLeaf < VisRoot.VisLeaves.Length && VisRoot.VisLeaves[camLeaf]?.PVS != null)
            {
                leafScratch.Add(camLeaf);
                leafScratch.AddRange(VisRoot.VisLeaves[camLeaf].PVS);
            }
            return leafScratch;
        }

        foreach (var leaf in light.Leaves)
            if (forShadows || RenderEngine.IsLeafInMainPVS(leaf)) leafScratch.Add(leaf);
        return leafScratch;
    }

    private static void DrawProps(RenderLight light, Matrix view, Matrix projection)
    {
        var gd = MainEngine.Instance.GraphicsDevice;
        var shader = MainEngine.Instance.PropModelShader;
        shader.SetTechnique("Interaction");
        shader.Param("World").SetValue(RenderEngine.WorldMatrix);
        shader.Param("View").SetValue(view);
        shader.Param("Projection").SetValue(projection);

        foreach (var leaf in GetLitLeaves(light))
        {
            var props = MapModelManager.GetModelsAtLeaf(leaf);
            if (props == null) continue;
            foreach (var prop in props)
            {
                var mat = GlobalMapData.LoadedMaterials[prop.MaterialID];
                if (mat.Transparent) continue;

                shader.Param("MainTex").SetValue(mat.Texture ?? RenderEngine.WhiteTexture);
                gd.RasterizerState = prop.NoCull ? NoCullScissor : ModelScissor;
                gd.SetVertexBuffer(prop.VertexBuffer);
                gd.Indices = prop.IndexBuffer;
                shader.ApplyPass(0);
                gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, prop.PrimitiveCount);
                LightingStats.CountDraw(false);
            }
        }
    }

    private static IEnumerable<ShaderHandle> LitShaders()
    {
        yield return MainEngine.Instance.WorldShader;
        yield return MainEngine.Instance.PropModelShader;
        yield return MainEngine.Instance.TerrainShader;
        yield return (ShaderHandle)AssetManager.GetAsset("modelDefaultShader");
        yield return (ShaderHandle)AssetManager.GetAsset("skinnedModelDefaultShader");
    }

    internal static void ApplyLightUniforms(RenderLight light)
    {
        var shadow = ShadowMaps.GetShadowInfo(light);

        foreach (var s in LitShaders())
        {
            if (s == null) continue;
            s.Param("lightType").SetValue(light.Type switch { RenderLightType.Spot => 1, RenderLightType.Parallel => 2, _ => 0 });
            s.Param("lightAmbient").SetValue(light.Ambient);
            s.Param("lightSpecular").SetValue(light.Specular);
            s.Param("lightOrigin").SetValue(light.Position);
            s.Param("lightDirection").SetValue(Vector3.Normalize(light.Direction));
            s.Param("lightColor").SetValue(light.FrameColor);
            s.Param("lightRange").SetValue(MathF.Max(light.Range, 0.001f));
            // A point light with a shadow cone (shadow mode 3) passes the cone's half-angle in x
            // (0 = a rectangular frustum, faded at its edges); point lights don't use the spot
            // angles otherwise.
            s.Param("lightSpotAngles").SetValue(shadow.Mode == 3
                ? new Vector2(light.ShadowFovY > 0f ? 0f : MathHelper.ToRadians(light.ShadowConeAngle), 0f)
                : new Vector2(
                    MathHelper.ToRadians(light.SpotAngle),
                    MathHelper.ToRadians(MathF.Min(light.InnerAngle, light.SpotAngle - 0.01f))));

            s.Param("lightShadowMode").SetValue(shadow.Mode);
            s.Param("lightDebugMode").SetValue((int)DebugMode);
            s.Param("lightShadowMatrix").SetValue(shadow.Matrix);
            s.Param("lightShadowParams").SetValue(shadow.Params);
            s.Param("lightShadowMap").SetValue(shadow.Map2D ?? ShadowMaps.DummyMap2D);
            s.Param("lightShadowCube").SetValue(shadow.MapCube ?? ShadowMaps.DummyCube);
            s.Param("lightShadowHasDynamic").SetValue(shadow.HasDynamic);
            s.Param("shadowSamples").SetValue(ShadowMaps.Samples.GetValue());
            s.Param("shadowSoftTexels").SetValue(ShadowMaps.Softness.GetValue());
            s.Param("lightShadowMapDyn").SetValue(shadow.DynMap2D ?? ShadowMaps.DummyMap2D);
            s.Param("lightShadowCubeDyn").SetValue(shadow.DynMapCube ?? ShadowMaps.DummyCube);
        }
    }

    private static void RestoreBaseTechniques()
    {
        MainEngine.Instance.PropModelShader.SetTechnique("BasicColorDrawing");
        RenderEngine.ApplyMaterialTechniqueDefault(MainEngine.Instance.WorldShader);
    }
}
