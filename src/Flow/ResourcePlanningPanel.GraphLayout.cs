using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private const float RingClearance = 1.12f;
    private const float FullTurn = 2 * Mathf.PI;
    private const float ComponentGap = 18;
    private ChainNode graphLayoutAnchor;

    private Vector2 LayOutNetwork(List<ChainNode> nodes)
    {
        graphLayoutAnchor = null;
        if (nodes.Count == 0)
            return new Vector2(CardWidth, CardHeight);

        var neighbors = nodes.ToDictionary(node => node, node => node.Links.Select(link => link.Other(node))
            .Distinct().OrderBy(other => other.Id, StringComparer.Ordinal).ToArray());
        var degrees = nodes.ToDictionary(node => node, node => IsAggregateNode(node) ? 0 :
            neighbors[node].Count(other => !IsAggregateNode(other)));
        var ranked = nodes.OrderByDescending(node => degrees[node]).ThenByDescending(node => neighbors[node].Length)
            .ThenBy(node => node.Id, StringComparer.Ordinal).ThenBy(node => node.IsMaterial).ToArray();
        var components = new List<(List<ChainNode> Members, ChainNode Root, Vector2 Size)>();
        var unused = new HashSet<ChainNode>(nodes);
        foreach (var root in ranked)
        {
            if (!unused.Remove(root))
                continue;
            var members = new List<ChainNode> { root };
            for (int index = 0; index < members.Count; index++)
                members.AddRange(neighbors[members[index]].Where(unused.Remove));
            var size = LayOutComponent(members, root, neighbors, degrees);
            components.Add((members, root, size));
        }

        float wrap = Mathf.Max(components.Max(component => component.Size.x),
            Mathf.Sqrt(components.Sum(component => component.Size.x * component.Size.y) * 1.5f));
        Vector2 cursor = Vector2.zero;
        float totalWidth = 0;
        float rowHeight = 0;
        foreach (var component in components.OrderByDescending(component => component.Members.Count))
        {
            graphLayoutAnchor ??= component.Root;
            if (cursor.x > 0 && cursor.x + component.Size.x > wrap)
            {
                cursor = new Vector2(0, cursor.y + rowHeight + ComponentGap);
                rowHeight = 0;
            }
            foreach (var node in component.Members)
                node.Position += cursor;
            totalWidth = Mathf.Max(totalWidth, cursor.x + component.Size.x);
            rowHeight = Mathf.Max(rowHeight, component.Size.y);
            cursor.x += component.Size.x + ComponentGap;
        }
        return new Vector2(totalWidth, cursor.y + rowHeight);
    }

    private Vector2 LayOutComponent(List<ChainNode> members, ChainNode root, Dictionary<ChainNode, ChainNode[]> neighbors,
        Dictionary<ChainNode, int> degrees)
    {
        var hubs = new List<ChainNode> { root };
        int threshold = Math.Max(3, Mathf.CeilToInt(degrees[root] * 0.65f));
        int maxHubs = Mathf.Clamp(Mathf.CeilToInt(Mathf.Sqrt(members.Count / 10f)), 2, 5);
        foreach (var candidate in members.Where(node => node != root && degrees[node] >= threshold)
                     .OrderByDescending(node => degrees[node]).ThenBy(node => node.Id, StringComparer.Ordinal))
        {
            if (hubs.Count == maxHubs)
                break;
            if (hubs.Any(hub => neighbors[candidate].Intersect(neighbors[hub])
                    .Count(other => !IsAggregateNode(other)) * 2 >= degrees[candidate]))
                continue;
            hubs.Add(candidate);
        }

        // Measure distance from the closest hub. Degree-one endpoints sit beyond the connected interior.
        var rank = hubs.ToDictionary(hub => hub, _ => 0);
        var parents = new Dictionary<ChainNode, ChainNode>();
        var traversal = new List<ChainNode>(hubs);
        for (int index = 0; index < traversal.Count; index++)
        {
            var node = traversal[index];
            foreach (var other in neighbors[node])
            {
                if (rank.ContainsKey(other))
                    continue;
                rank.Add(other, rank[node] + 1);
                parents.Add(other, node);
                traversal.Add(other);
            }
        }
        // Use normalized card spacing so the geometry stays legible with wide, short cards.
        float radius = hubs.Count == 1 ? 0 : RingClearance / (2 * Mathf.Sin(Mathf.PI / hubs.Count));
        var positions = new Dictionary<ChainNode, Vector2>();
        for (int index = 0; index < hubs.Count; index++)
            positions[hubs[index]] = Polar(radius, -Mathf.PI / 2 + FullTurn * index / hubs.Count);

        foreach (var ring in traversal.Where(node => rank[node] > 0 && neighbors[node].Length > 1)
                     .GroupBy(node => rank[node]).OrderBy(ring => ring.Key))
            PlaceRing(ring);

        var terminals = traversal.Where(node => rank[node] > 0 && neighbors[node].Length == 1)
            .OrderBy(PreferredAngle).ToArray();
        int terminalsPerRing = Mathf.Max(16, Mathf.FloorToInt((radius + RingClearance) * FullTurn / (RingClearance * 1.16f)));
        int outerRings = Mathf.Clamp(Mathf.CeilToInt(terminals.Length / (float)terminalsPerRing), 1, 3);
        for (int ring = 0; ring < outerRings && terminals.Length > 0; ring++)
            PlaceRing(terminals.Where((node, index) => index % outerRings == ring));

        var scale = new Vector2(CardWidth + 36, CardHeight + 34);
        var extent = new Vector2(positions.Values.Max(point => Mathf.Abs(point.x)),
            positions.Values.Max(point => Mathf.Abs(point.y)));
        foreach (var node in members)
            node.Position = Vector2.Scale(positions[node] + extent, scale) + Vector2.one * GraphInset;
        return Vector2.Scale(extent * 2, scale) + new Vector2(CardWidth, CardHeight) + Vector2.one * (2 * GraphInset);

        void PlaceRing(IEnumerable<ChainNode> ring)
        {
            var nodes = ring.Select(node => (Node: node, Angle: PreferredAngle(node)))
                .OrderBy(item => item.Angle).ToArray();
            int count = nodes.Length;
            radius += RingClearance;
            if (count > 1)
                radius = Mathf.Max(radius, 1.16f * RingClearance / (2 * Mathf.Sin(Mathf.PI / count)));

            float minimumAngle = 2 * Mathf.Asin(Mathf.Min(1, RingClearance / (2 * radius)));
            float spare = Mathf.Max(0, FullTurn - count * minimumAngle);
            float angle = nodes[0].Angle;
            var assigned = new float[count];
            Vector2 alignment = Vector2.zero;
            for (int index = 0; index < count; index++)
            {
                if (index > 0)
                    angle += minimumAngle + spare * (nodes[index].Angle - nodes[index - 1].Angle) / FullTurn;
                assigned[index] = angle;
                alignment += Polar(1, nodes[index].Angle - angle);
            }
            float rotation = alignment.sqrMagnitude > 0.0001f ? Mathf.Atan2(alignment.y, alignment.x) : 0;
            for (int index = 0; index < count; index++)
                positions.Add(nodes[index].Node, Polar(radius, assigned[index] + rotation));
        }

        float PreferredAngle(ChainNode node)
        {
            Vector2 direction = Vector2.zero;
            foreach (var other in neighbors[node])
                if (positions.TryGetValue(other, out var position))
                    direction += position.normalized * (IsAggregateNode(other) ? 0.25f : 1);
            if (direction.sqrMagnitude < 0.0001f)
                direction = positions[parents[node]];
            if (direction.sqrMagnitude > 0.0001f)
                return Mathf.Atan2(direction.y, direction.x);
            return node.Links.Any(link => link.From == parents[node]) ? 0 : Mathf.PI;
        }
    }

    private static bool IsAggregateNode(ChainNode node) =>
        node.IsMaterial && (node.Id == ResourceKey.Electricity.Id || node.Id == ResourceKey.FoodEnergy.Id);

    private static Vector2 Polar(float radius, float angle) => radius * new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));

    private void AssignPorts(ChainNode node)
    {
        var size = new Vector2(CardWidth, CardHeight);
        var sides = node.Links.GroupBy(link => FacingSide(link.Other(node).Position - node.Position, size));
        foreach (var side in sides)
        {
            var normal = side.Key;
            bool horizontal = normal.x != 0;
            var ports = side.OrderBy(link => horizontal ? link.Other(node).Position.y : link.Other(node).Position.x)
                .ThenBy(link => link.From == node).ToArray();
            for (int index = 0; index < ports.Length; index++)
            {
                var link = ports[index];
                float slot = (index + 1f) / (ports.Length + 1);
                var point = node.Position + (horizontal
                    ? new Vector2(normal.x > 0 ? CardWidth : 0, 4 + (CardHeight - 8) * slot)
                    : new Vector2(4 + (CardWidth - 8) * slot, normal.y > 0 ? CardHeight : 0));
                if (link.From == node)
                {
                    link.Start = point;
                    link.StartNormal = normal;
                }
                else
                {
                    link.End = point;
                    link.EndNormal = normal;
                }
            }
        }
    }

    private static Vector2 FacingSide(Vector2 delta, Vector2 size)
    {
        if (Mathf.Abs(delta.x) * size.y > Mathf.Abs(delta.y) * size.x)
            return new Vector2(Mathf.Sign(delta.x), 0);
        return new Vector2(0, Mathf.Sign(delta.y));
    }
}
