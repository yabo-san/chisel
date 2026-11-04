using Rockwall;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Engine.Rendering.Lighting;

/// <summary>
/// Terrain under the per-pixel lights. Doom 3 and TDM
/// light ground like any other surface, the sun's parallel light included
/// (tdm/game/Light.cpp:179-182); Chisel's terrain got only the ambient (or a bake) plus the
/// nearest forward lights, unshadowed, so it stayed black at dusk and would never follow a moving sun.
/// Each visible light adds one pass over the terrain patches it reaches, like the world's DrawWorld.
/// </summary>
internal static class TerrainInteraction
{
    /// <summary>The interaction pass for one light over every terrain patch it reaches.</summary>
    internal static void Draw(RenderLight light, Matrix view, Matrix projection, RasterizerState raster)
    {
        var terrains = GlobalMapData.ActiveMap.Terrains;
        if (terrains == null || terrains.Length == 0) return;

        var gd = MainEngine.Instance.GraphicsDevice;
        var shader = MainEngine.Instance.TerrainShader;
        shader.SetTechnique("Interaction");
        shader.Param("World").SetValue(RenderEngine.WorldMatrix);
        shader.Param("View").SetValue(view);
        shader.Param("Projection").SetValue(projection);
        shader.Param("Skybox3DView").SetValue(false);
        gd.RasterizerState = raster;

        for (int i = 0; i < terrains.Length; i++)
        {
            var t = terrains[i];
            if (!RenderEngine.IsAnyLeafInMainPVS(t.LeafBits)) continue;
            if (RenderEngine.CameraBoundingFrustum.Contains(t.Bounds) == ContainmentType.Disjoint) continue;
            if (!light.IsParallel && !t.Bounds.Intersects(light.Bounds)) continue;

            shader.Param("mainTexture").SetValue(GlobalMapData.LoadedMaterials[t.Surface].Texture);
            shader.Param("blendTexture").SetValue(GlobalMapData.LoadedMaterials[t.BlendedSurface].Texture);
            shader.Param("normalTexture").SetValue(GlobalMapData.LoadedMaterials[t.Surface].Normal ?? RenderEngine.FlatNormalTexture);
            shader.ApplyPass(0);
            gd.DrawUserIndexedPrimitives(PrimitiveType.TriangleList, t.Vertices, 0, t.Vertices.Length,
                                         t.Triangles, 0, t.Triangles.Length / 3);
            LightingStats.CountDraw(false);
        }

        shader.SetTechnique("BasicColorDrawing");
    }
}
