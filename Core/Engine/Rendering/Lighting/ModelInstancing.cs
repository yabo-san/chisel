using Chisel.Models;
using Engine.Console;
using Engine.Utils;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rockwall;
using System;
using System.Collections.Generic;

namespace Engine.Rendering.Lighting;

/// <summary>
/// Instanced light passes for rigid models: every copy of one mesh with one material that a light
/// touches is drawn in one call (GraphicsDevice.DrawInstancedPrimitives), its world matrices in a
/// second vertex stream (ModelDefault_Instanced.vert), instead of one draw per copy per light.
/// The engine is bound by draw submission, and the copies are many: a car is two crates and four
/// drums, trees repeat, props repeat. Interaction passes and shadow maps both use it; the base
/// pass keeps its per-model path (it sets the forward lights per model).
///
/// Skinned models (guards, pedestrians) stay one draw per model: each copy has its own bone
/// palette (up to 200 matrices), which would need a bone texture read in the vertex shader.
/// </summary>
internal static class ModelInstancing
{
    public readonly static CVarBool Enabled = new CVarBool("r_instancing", true);

    internal struct Part
    {
        public CSkinnedMesh Mesh;
        public int Material;
        public Matrix World;
    }

    private struct InstanceData : IVertexType
    {
        public Vector4 C0, C1, C2, C3;   // world matrix columns

        public static readonly VertexDeclaration Declaration = new VertexDeclaration(
            new VertexElement(0, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 4),
            new VertexElement(16, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 5),
            new VertexElement(32, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 6),
            new VertexElement(48, VertexElementFormat.Vector4, VertexElementUsage.TextureCoordinate, 7));

        VertexDeclaration IVertexType.VertexDeclaration => Declaration;
    }

    private const int Capacity = 16384;
    private static DynamicVertexBuffer instanceBuffer;
    private static int ringOffset;
    private static InstanceData[] data = new InstanceData[256];
    private static readonly List<Part> parts = new();
    private static int[] order = new int[256];
    private static long[] keys = new long[256];
    private static readonly Dictionary<CSkinnedMesh, int> meshIds = new(ReferenceEqualityComparer.Instance);
    private static readonly VertexBufferBinding[] bindings = new VertexBufferBinding[2];

    public static ShaderHandle RigidShader => rigidShader ??= (ShaderHandle)AssetManager.GetAsset("modelDefaultShader");
    private static ShaderHandle rigidShader;

    /// <summary>
    /// Draws the given model records for one light (or one shadow map face): rigid ones instanced,
    /// the rest one by one. Records must have been drawn with <paramref name="view"/> / <paramref name="projection"/>
    /// (or be shadow casters, which use the light's).
    /// </summary>
    public static void Draw(bool shadowDepth, Matrix view, Matrix projection, IReadOnlyList<InteractionRenderer.ModelRecord> records,
        List<int> which, RasterizerState rasterizer, RasterizerState noCull)
    {
        parts.Clear();
        foreach (int i in which)
        {
            var r = records[i];
            bool viewMatches = shadowDepth || (r.View == view && r.Projection == projection);
            if (!Enabled || !viewMatches || !r.Model.TryAddInstanceParts(r.World, shadowDepth, parts))
                r.Model.DrawLightPass(shadowDepth, shadowDepth ? view : r.View, shadowDepth ? projection : r.Projection, r.World, rasterizer, noCull);
        }
        if (parts.Count == 0) return;
        DrawParts(shadowDepth, view, projection, rasterizer, noCull);
    }

    private static void DrawParts(bool shadowDepth, Matrix view, Matrix projection, RasterizerState rasterizer, RasterizerState noCull)
    {
        var gd = MainEngine.Instance.GraphicsDevice;
        int n = parts.Count;
        if (order.Length < n) { order = new int[n * 2]; keys = new long[n * 2]; }
        if (data.Length < n) data = new InstanceData[n * 2];

        // sort by (mesh, material) so each run is one draw
        if (meshIds.Count > 4096) meshIds.Clear();
        for (int i = 0; i < n; i++)
        {
            var p = parts[i];
            if (!meshIds.TryGetValue(p.Mesh, out int id)) meshIds[p.Mesh] = id = meshIds.Count;
            keys[i] = ((long)id << 32) | (uint)p.Material;
            order[i] = i;
        }
        Array.Sort(keys, order, 0, n);

        for (int k = 0; k < n; k++)
        {
            ref readonly var m = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(parts)[order[k]].World;
            data[k] = new InstanceData
            {
                C0 = new Vector4(m.M11, m.M21, m.M31, m.M41),
                C1 = new Vector4(m.M12, m.M22, m.M32, m.M42),
                C2 = new Vector4(m.M13, m.M23, m.M33, m.M43),
                C3 = new Vector4(m.M14, m.M24, m.M34, m.M44),
            };
        }

        instanceBuffer ??= new DynamicVertexBuffer(gd, InstanceData.Declaration, Capacity, BufferUsage.WriteOnly);
        for (int at = 0; at < n;)
        {
            int count = Math.Min(n - at, Capacity);
            if (ringOffset + count > Capacity)
            {
                ringOffset = 0;
                instanceBuffer.SetData(0, data, at, count, InstanceData.Declaration.VertexStride, SetDataOptions.Discard);
            }
            else
            {
                instanceBuffer.SetData(ringOffset * InstanceData.Declaration.VertexStride, data, at, count, InstanceData.Declaration.VertexStride, SetDataOptions.NoOverwrite);
            }
            DrawRuns(gd, shadowDepth, view, projection, rasterizer, noCull, at, count, ringOffset);
            ringOffset += count;
            at += count;
        }

        // later draws set their own vertex buffer; leave a single stream bound
        gd.SetVertexBuffer(null);
    }

    private static void DrawRuns(GraphicsDevice gd, bool shadowDepth, Matrix view, Matrix projection,
        RasterizerState rasterizer, RasterizerState noCull, int first, int count, int bufferStart)
    {
        var fx = RigidShader;
        fx.SetTechnique(shadowDepth ? "ShadowDepthInstanced" : "InteractionInstanced");
        fx.Param("View").SetValue(view);
        fx.Param("Projection").SetValue(projection);
        fx.Param("cameraPos").SetValue(RenderEngine.CameraPosition);

        int end = first + count;
        for (int k = first; k < end;)
        {
            long key = keys[k];
            int run = 1;
            while (k + run < end && keys[k + run] == key) run++;

            var part = parts[order[k]];
            var mat = GlobalMapData.LoadedMaterials[part.Material];
            if (!shadowDepth)
            {
                fx.Param("MainTex").SetValue(mat.Texture ?? RenderEngine.WhiteTexture);
                fx.Param("SpecTex").SetValue(mat.Specular ?? RenderEngine.BlankSpecTexture);
                fx.Param("NormalTex").SetValue(mat.Normal ?? RenderEngine.FlatNormalTexture);
                fx.Param("AlphaClip").SetValue(mat.AlphaClip);
            }
            gd.RasterizerState = mat.NoCull ? noCull : rasterizer;

            bindings[0] = new VertexBufferBinding(part.Mesh.VertexBuffer);
            bindings[1] = new VertexBufferBinding(instanceBuffer, bufferStart + (k - first), 1);
            gd.SetVertexBuffers(bindings);
            gd.Indices = part.Mesh.IndexBuffer;
            fx.ApplyPass(0);
            gd.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, part.Mesh.IndexBuffer.IndexCount / 3, run);
            LightingStats.CountDraw(shadowDepth);
            LightingStats.InstancedDraws++;
            LightingStats.Instances += run;
            k += run;
        }
    }
}
