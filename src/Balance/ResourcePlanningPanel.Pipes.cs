using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    // Topology is attached to one report. Only the contents are read live.
    // Merge shared segments before counting packets. A reachable pipe is not
    // a guarantee of throughput, path priority, or an exclusive reservation.
    private sealed class WaterBranch
    {
        internal readonly HashSet<int> PipeCells = new();
        internal readonly List<BuildingComplete> Inlets = new(), Others = new();
        internal int MatchedDays;
        internal double Supply, ToCells, OtherUse;

        // Instance-level records only. Devices with no water accounting (for
        // example an outlet) cannot be assigned a zero flow. Show a subtotal.
        internal void Summarize(WorldReport report, BuildingComplete[] cells)
        {
            var feed = Inlets.Select(OperationsMeter.Id).ToHashSet();
            var targets = cells.Select(OperationsMeter.Id).ToHashSet();
            var shared = Others.Select(OperationsMeter.Id).ToHashSet();
            var water = SimHashes.Water.CreateTag();
            var users = new HashSet<int>();
            var days = new List<(double In, double Primary, double Other, HashSet<int> Recorded)>();
            foreach (var day in report.Records.Days)
            {
                double supply = 0, used = 0, other = 0;
                bool gap = false;
                var recorded = new HashSet<int>();
                foreach (var (source, obs) in day.Sources)
                {
                    if (source.Flow.WorldId != report.Id || source.Flow.Material != water) continue;
                    int id = source.Instance;
                    var type = source.Flow.Flow;
                    if (feed.Contains(id) && type is MeasuredFlow.ConvertedOutput or MeasuredFlow.WorkOutput)
                        supply += obs.Amount;
                    else if (type is MeasuredFlow.ConvertedInput or MeasuredFlow.WorkInput && targets.Contains(id))
                        used += obs.Amount;
                    else if (type is MeasuredFlow.ConvertedInput or MeasuredFlow.WorkInput && shared.Contains(id))
                        other += obs.Amount;
                    else continue;
                    if (obs.Estimated || obs.EventOnly || obs.UncertainCoverage || obs.Slots != CycleMeasurements.SamplesPerCycle)
                        gap = true;
                    users.Add(id);
                    recorded.Add(id);
                }
                if (!gap) days.Add((supply, used, other, recorded));
            }
            if (!users.Overlaps(feed) || !targets.IsSubsetOf(users)) return;
            foreach (var item in days)
            {
                if (!item.Recorded.SetEquals(users)) continue;
                MatchedDays++;
                Supply += item.In;
                ToCells += item.Primary;
                OtherUse += item.Other;
            }
        }
    }

    private WaterBranch branch;
    private WaterBranch WaterLine(OxygenCheck check)
    {
        if (branch != null) return branch;
        var b = new WaterBranch();
        foreach (var cell in check.cells)
            foreach (var consumer in cell.GetComponents<ConduitConsumer>())
                if (consumer.conduitType == ConduitType.Liquid && PipeRoutes.Inlet(consumer) is { } end)
                {
                    b.PipeCells.Add(end.Cell);
                    foreach (var link in waterRoutes.UpstreamConnections(end, SimHashes.Water))
                        b.PipeCells.Add(link.From.Cell);
                }

        var sources = new List<PipeRoutes.Port>();
        foreach (var site in world.Sites)
        {
            if (site == null) continue;
            foreach (var dispenser in site.GetComponents<ConduitDispenser>())
            {
                if (PipeRoutes.Outlet(dispenser) is not { Type: ConduitType.Liquid } port || !b.PipeCells.Contains(port.Cell)) continue;
                if (!PipeRoutes.Allows(dispenser, SimHashes.Water)) continue;
                sources.Add(port);
                b.Inlets.Add(site);
            }
        }
        foreach (var site in world.Sites)
        {
            if (site == null || check.cells.Contains(site) || b.Inlets.Contains(site)) continue;
            if (site.GetComponents<ConduitConsumer>().Any(c => c.conduitType == ConduitType.Liquid &&
                PipeRoutes.Inlet(c) is { } end && sources.Any(p => waterRoutes.Reaches(p, end, SimHashes.Water))))
                b.Others.Add(site);
        }
        b.Summarize(world, check.cells);
        return branch = b;
    }

    private void ShowWaterNetwork(OxygenCheck check)
    {
        if (check.cells.Length == 0) return;
        var b = WaterLine(check);
        var water = ResourceKey.Defaults[0];
        DetailSection(opLeft, Tr("电解器供水线 · 当前", "Electrolyzer inlets · now"), TableSectionColor, "Water");
        double packets = 0;
        var pipe = Game.Instance.liquidConduitFlow;
        foreach (int cell in b.PipeCells)
        {
            if (!pipe.HasConduit(cell)) continue;
            var q = pipe.GetContents(cell);
            if (q.element == SimHashes.Water && q.mass > 0) packets += q.mass;
        }
        Fact(opLeft, Tr("上游管内清水", "Upstream pipe water"), WithUnit(LongValue(packets), water), "Water");
        double inside = check.cells.SelectMany(c => c.GetComponents<ConduitConsumer>())
            .Where(c => c.conduitType == ConduitType.Liquid && c.Storage != null).Select(c => c.Storage)
            .Distinct().Sum(st => (double)st.GetMassAvailable(SimHashes.Water));
        Fact(opLeft, Tr("电解器机内水", "Electrolyzer stock"), Brief(water, inside), "Water");
        string ListSites(IEnumerable<BuildingComplete> sites) => string.Join(" / ", sites.Where(x => x != null)
            .GroupBy(x => x.PrefabID()).Select(g => PrefabName(g.Key) + " ×" + g.Count()));
        if (b.Inlets.Count > 0)
            AddMessage(opLeft, Tr("上游接口 · ", "Upstream ports · ") + ListSites(b.Inlets.Distinct()), SecondaryColor);
        if (utilityDetails && b.Others.Count > 0)
            AddMessage(opLeft, Tr("共用管线 · ", "Shared line · ") + ListSites(b.Others), SecondaryColor);
        if (utilityDetails && b.MatchedDays > 0)
        {
            DetailSection(opLeft, Tr($"供水历史 · {b.MatchedDays} 期均值", $"Water · {b.MatchedDays} cycle mean"), TableSectionColor);
            Fact(opLeft, Tr("入口产水 / 电解用水", "Water in / electrolysis"), $"{b.Supply/b.MatchedDays:0.##} / {b.ToCells/b.MatchedDays:0.##} kg");
            Fact(opLeft, Tr("共用设备耗水", "Other users"), Rate(water, b.OtherUse/b.MatchedDays));
            double margin = (b.Supply - b.ToCells - b.OtherUse)/b.MatchedDays;
            Fact(opLeft, Tr($"设备小计 · {b.MatchedDays} 期均值", $"Subtotal · {b.MatchedDays} cycles"), Rate(water, margin), "Water");
            AddMessage(opLeft, Tr("仅相同设备完整结算，按当前连通关系回看。未计排液、未记录设备与蓄水变化。",
                "Matched devices only, using today's connectivity. Excludes vents, missing devices and stored changes."), SecondaryColor);
        }
        if (waterLinks.Any(x => x.Value.Length > 0))
        {
            var input = waterLinks.Where(x => x.Key != null && x.Value.Length > 0).Select(x => x.Key).ToArray();
            double mediaStock = 0;
            foreach (var unit in input)
            {
                var st = unit.GetComponents<ConduitConsumer>().FirstOrDefault(c => c.conduitType == ConduitType.Liquid)?.Storage;
                if (st != null) mediaStock += world.FilterMedia.Sum(id => (double)st.GetMassAvailable(new Tag(id)));
            }
            Fact(opLeft, Tr("连通净水器内滤料", "Sieve media on hand"), Brief(water, mediaStock), "Sand");
            MediaButton(opLeft);
        }
        AddMessage(opLeft, Tr("管线相连不保证送达。改管后请刷新。",
            "Merged pipe stock, not reserved. Networks may be separate. Refresh after rerouting."), SecondaryColor);
    }
}
