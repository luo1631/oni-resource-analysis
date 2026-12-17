using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace OniResourceBalance;

// One snapshot, one membership index. A planned flow and a settled event have
// different meanings. Neither alone proves the machine is operating right now.
internal sealed class EquipmentIndex
{
    [Flags]
    internal enum Role { None = 0, Input = 1, Output = 2, Used = 4, Made = 8 }

    private readonly Dictionary<ResourceKey, Dictionary<BuildingComplete, Role>> roles = new();
    private readonly Dictionary<BuildingComplete, Dictionary<ResourceKey, Role>> bySite = new();
    private readonly int world;
    private readonly OperationsMeter meter;
    private readonly Dictionary<int, BuildingComplete> members;

    internal EquipmentIndex(WorldReport report, OperationsMeter operations)
    {
        world = report.Id;
        meter = operations;
        members = report.Sites.Where(meter.Accepts).Where(b => b.GetMyWorldId() == world)
            .Distinct().ToDictionary(OperationsMeter.Id);
        foreach (var (key, row) in report.Resources)
            foreach (var (source, amounts) in row.Sources)
            {
                if (source.Entity == null || !source.Entity.TryGetComponent<BuildingComplete>(out var b) ||
                    !meter.Accepts(b) || !string.IsNullOrEmpty(source.Option)) continue;
                if (amounts.Consumed > 0) Add(key, b, Role.Input);
                if (amounts.Produced > 0) Add(key, b, Role.Output);
            }
        foreach (var route in report.SupplyRoutes)
        {
            if (!route.Valid || route.Source.Entity == null || !string.IsNullOrEmpty(route.Source.Option) ||
                !route.Source.Entity.TryGetComponent<BuildingComplete>(out var b) || !meter.Accepts(b)) continue;
            foreach (var key in route.Inputs.Keys) Add(key, b, Role.Input);
            foreach (var key in route.Outputs.Keys) Add(key, b, Role.Output);
        }
        if (report.Records.ActualCycle == null) return;
        var map = GameRecipes.MeasurementMapper();
        foreach (var (source, value) in report.Records.ActualCycle.Sources)
        {
            if (source.Flow.WorldId != world || source.Flow.Flow == MeasuredFlow.PowerLoss ||
                !(value.Amount > 0) || value.Estimated ||
                !members.TryGetValue(source.Instance, out var site) || site.PrefabID() != source.Flow.Building) continue;
            var (key, scale, output) = map(source.Flow);
            if (!string.IsNullOrEmpty(key.Id) && scale > 0)
                Add(key, site, output ? Role.Made : Role.Used);
        }
    }

    private void Add(ResourceKey key, BuildingComplete site, Role role)
    {
        if (members.GetValueOrDefault(OperationsMeter.Id(site)) != site) return;
        if (!roles.TryGetValue(key, out var set)) roles[key] = set = new();
        set[site] = set.GetValueOrDefault(site) | role;
        if (!bySite.TryGetValue(site, out var flows)) bySite[site] = flows = new();
        flows[key] = set[site];
    }

    internal IEnumerable<KeyValuePair<ResourceKey,Role>> At(BuildingComplete site) =>
        bySite.TryGetValue(site, out var flows) ? flows : Enumerable.Empty<KeyValuePair<ResourceKey,Role>>();

    internal Role For(ResourceKey key, BuildingComplete site) =>
        roles.TryGetValue(key, out var set) ? set.GetValueOrDefault(site) : Role.None;

    internal IEnumerable<BuildingComplete> Related(ResourceKey key) =>
        roles.TryGetValue(key, out var set) ? set.Keys.Where(Available) : Enumerable.Empty<BuildingComplete>();

    internal IEnumerable<(ResourceKey Key, Role Roles)> FlowsOf(IEnumerable<BuildingComplete> selection)
    {
        var group = selection.Where(Available).ToHashSet();
        foreach (var (key, bySite) in roles)
        {
            var combined = Role.None;
            foreach (var (site, role) in bySite)
                if (group.Contains(site)) combined |= role;
            if (combined != Role.None) yield return (key, combined);
        }
    }

    internal bool Available(BuildingComplete b) => b != null && b.isActiveAndEnabled && meter.Accepts(b) &&
        b.GetMyWorldId() == world && Visible(b.GetCell());

    private bool Visible(int cell) => Grid.IsValidCellInWorld(cell, world) && Grid.IsVisible(cell);

    internal BuildingComplete[] Select(RectInt? bounds, ResourceKey? key, SurveyRoom room = null)
    {
        var candidates = key.HasValue ? Related(key.Value) : members.Values.Where(Available);
        return candidates.Where(b => !bounds.HasValue || Intersects(b, bounds.Value, room))
            .OrderBy(b => b.GetCell()).ThenBy(OperationsMeter.Id).ToArray();
    }

    private bool Intersects(BuildingComplete b, RectInt bounds, SurveyRoom room)
    {
        bool Inside(int cell)
        {
            if (!Visible(cell)) return false;
            if (room != null) return room.Cells.Contains(cell);
            var xy = Grid.CellToXY(cell);
            return bounds.Contains(new Vector2Int(xy.x, xy.y));
        }
        var cells = b.PlacementCells;
        return cells == null || cells.Length == 0 ? Inside(b.GetCell()) : cells.Any(Inside);
    }
}
