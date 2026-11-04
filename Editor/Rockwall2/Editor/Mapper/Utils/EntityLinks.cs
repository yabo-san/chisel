using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Rockwall;
using Rockwall2.Editor.Common;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Rockwall2.Editor.Mapper.Utils;

public enum LinkKind
{
    Next,    // [AutoConnectOnDuplicate] chain (waypoints)
    Target,  // an EntityTarget property (Filter Name, Entity A, Track Target, ...)
    Output,  // an I/O output wired to a target entity
    Parent,  // Move Parent
}

/// <summary>One drawn link between two entities, from the source to its target.</summary>
public sealed class EntityLink
{
    public LinkKind Kind;
    public EntityReference From, To;
    public string Label;
    public Vector3 A, B;
}

/// <summary>
/// Every link in the map, drawn as lines so "this button rings that bell, which wakes that squad"
/// reads at a glance (DarkRadiant's target lines, Dark's ControlDevice links). Rebuilt each frame
/// from the entity list; pickable in every viewport, and picking one selects both ends.
/// </summary>
public static class EntityLinks
{
    public static readonly List<EntityLink> Links = new();
    /// <summary>Index into Links of the link under the mouse, or -1.</summary>
    public static int Highlighted = -1;

    public static Color ColorFor(LinkKind kind) => kind switch
    {
        LinkKind.Next => Color.Goldenrod,
        LinkKind.Target => Color.DeepSkyBlue,
        LinkKind.Output => Color.LimeGreen,
        LinkKind.Parent => Color.Gray,
        _ => Color.White,
    };

    /// <summary>Where a link attaches: the entity's position, or the middle of a brush entity's brushes.</summary>
    public static Vector3 AnchorOf(EntityReference ent)
    {
        if (!ent.IsBrushEntity) return ent.Position;

        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        bool any = false;
        foreach (int bi in ent.BrushIndices)
        {
            if (bi < 0 || bi >= MapTools.BrushBounds.Length) continue;
            min = Vector3.Min(min, MapTools.BrushBounds[bi].Min);
            max = Vector3.Max(max, MapTools.BrushBounds[bi].Max);
            any = true;
        }
        return any ? (min + max) * 0.5f : ent.Position;
    }

    public static void Rebuild()
    {
        Links.Clear();
        if (!MapTools.MapLoaded || MapTools.Entities == null) return;

        var entities = MapTools.Entities;
        var byName = new Dictionary<string, List<EntityReference>>();
        foreach (var e in entities)
        {
            if (string.IsNullOrEmpty(e.Name)) continue;
            if (!byName.TryGetValue(e.Name, out var list)) byName[e.Name] = list = new List<EntityReference>();
            list.Add(e);
        }

        void Add(LinkKind kind, EntityReference from, string targetName, string label)
        {
            if (string.IsNullOrEmpty(targetName) || !byName.TryGetValue(targetName, out var targets)) return;
            foreach (var to in targets)
            {
                if (ReferenceEquals(to, from) || VisGroupManager.IsEntityHidden(to)) continue;
                Links.Add(new EntityLink { Kind = kind, From = from, To = to, Label = label, A = AnchorOf(from), B = AnchorOf(to) });
            }
        }

        foreach (var ent in entities)
        {
            if (VisGroupManager.IsEntityHidden(ent)) continue;
            GlobalEditorData.RegisteredEntityMeta.TryGetValue(ent.EntityName, out var meta);

            string nextProperty = meta?.Link?.Next;
            if (meta != null)
            {
                foreach (var prop in meta.Properties)
                {
                    if (prop.Type != EntityPropertyType.EntityTarget) continue;
                    var value = ent.Properties?.FirstOrDefault(p => p.Name == prop.Name).Value;
                    Add(prop.Name == nextProperty ? LinkKind.Next : LinkKind.Target, ent, value, prop.Name);
                }
            }

            Add(LinkKind.Parent, ent, ent.entityMoveParentName, "Move Parent");

            if (ent.EntityOutputs != null)
            {
                foreach (var (output, io) in ent.EntityOutputs)
                {
                    if (io.ScriptSource != null || io.EntityTarget == "_activator") continue;
                    Add(LinkKind.Output, ent, io.EntityTarget, $"{output} > {io.EntityInputTarget}");
                }
            }
        }
    }

    /// <summary>
    /// Line list for every link: the line plus an arrowhead at the target, laid in the plane facing
    /// planeNormal (the camera's forward in 3D, the view normal in a 2D view).
    /// </summary>
    public static VertexPositionColor[] Lines(Vector3 planeNormal)
    {
        var verts = new List<VertexPositionColor>(Links.Count * 6);
        for (int i = 0; i < Links.Count; i++)
        {
            var link = Links[i];
            var color = i == Highlighted ? Color.White : ColorFor(link.Kind);

            verts.Add(new VertexPositionColor(link.A, color));
            verts.Add(new VertexPositionColor(link.B, color));

            var dir = link.B - link.A;
            float length = dir.Length();
            if (length < 0.001f) continue;
            dir /= length;
            var side = Vector3.Cross(dir, planeNormal);
            if (side.LengthSquared() < 0.0001f) side = Vector3.Cross(dir, Vector3.Up);
            if (side.LengthSquared() < 0.0001f) side = Vector3.Right;
            side.Normalize();

            float head = MathF.Min(0.4f, length * 0.25f);
            var back = link.B - dir * head;
            verts.Add(new VertexPositionColor(link.B, color));
            verts.Add(new VertexPositionColor(back + side * head * 0.4f, color));
            verts.Add(new VertexPositionColor(link.B, color));
            verts.Add(new VertexPositionColor(back - side * head * 0.4f, color));
        }
        return verts.ToArray();
    }

    /// <summary>Selects both ends of a link: a point entity itself, a brush entity by its brushes.</summary>
    public static void SelectEnds(EntityLink link, bool additive)
    {
        if (!additive) Toolbelt.SelectedObjects.Clear();

        foreach (var ent in new[] { link.From, link.To })
        {
            if (ent.IsBrushEntity)
            {
                foreach (var bi in ent.BrushIndices)
                    if (!Toolbelt.SelectedObjects.Any(o => o is BrushMoveable bm && bm.brush == bi))
                        Toolbelt.SelectedObjects.Add(new BrushMoveable(bi));
                continue;
            }
            int index = Array.IndexOf(MapTools.Entities, ent);
            if (index >= 0 && !Toolbelt.SelectedObjects.Any(o => o is EntityMoveable em && em.entity == index))
                Toolbelt.SelectedObjects.Add(new EntityMoveable(index));
        }
    }

    /// <summary>
    /// The link closest to a pick ray, if it passes within tolerance(t) of the ray at distance t
    /// (an angular tolerance in 3D, a fixed one in an ortho view). Returns -1 when none.
    /// </summary>
    public static int Raycast(Ray ray, Func<float, float> tolerance, out float distance)
    {
        int best = -1;
        distance = float.MaxValue;
        for (int i = 0; i < Links.Count; i++)
        {
            var link = Links[i];
            if (!ClosestApproach(ray, link.A, link.B, out float t, out float gap)) continue;
            if (t <= 0f || gap > tolerance(t) || t >= distance) continue;
            distance = t;
            best = i;
        }
        return best;
    }

    // Closest points between the ray (origin + d*t, t >= 0) and the segment a..b.
    static bool ClosestApproach(Ray ray, Vector3 a, Vector3 b, out float t, out float gap)
    {
        var d = ray.Direction;
        var e = b - a;
        var w = ray.Position - a;
        float dd = Vector3.Dot(d, d), de = Vector3.Dot(d, e), ee = Vector3.Dot(e, e);
        float dw = Vector3.Dot(d, w), ew = Vector3.Dot(e, w);
        float denom = dd * ee - de * de;

        // Minimise |w + d t - e s|^2: dw + dd t - de s = 0 and ew + de t - ee s = 0.
        float s;
        if (denom < 1e-6f)
        {
            s = MathHelper.Clamp(-ew / MathF.Max(ee, 1e-6f), 0f, 1f);
        }
        else
        {
            s = MathHelper.Clamp((dd * ew - de * dw) / denom, 0f, 1f);
        }
        t = Vector3.Dot(a + e * s - ray.Position, d) / dd;
        if (t < 0f) { t = 0f; }
        var onRay = ray.Position + d * t;
        var onSeg = a + e * s;
        gap = Vector3.Distance(onRay, onSeg);
        return true;
    }
}
