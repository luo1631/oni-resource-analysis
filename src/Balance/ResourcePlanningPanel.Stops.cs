using System;
using System.Collections.Generic;
using System.Linq;
using static OniResourceBalance.GameText;
using Role = OniResourceBalance.EquipmentIndex.Role;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private sealed class StopGroup
    {
        internal BuildingComplete[] Sites;
        internal StopReason Cause;
        internal ResourceKey? Material;
        internal int Samples, Score, Downstream;
        internal string Basis;
        internal string Title => Tr($"{Sites.Length} 台", $"{Sites.Length} × ") +
            PrefabName(Sites[0].PrefabID()) + " · " + MachineProbe.Description(Cause);
        internal string Why => Tr($"连续 {Samples} 次采样 · ", $"{Samples} checks · ") + Basis;
    }

    private static bool ReportStop(StopReason cause, bool ordered, bool recent, bool demand, bool linked)
    {
        if (cause < StopReason.Broken) return false;
        if (cause is StopReason.Broken or StopReason.Hot or StopReason.Flooded) return true;
        // A full output is often the desired end state. A previous delivery alone is not a new request.
        if (cause == StopReason.Blocked) return linked || ordered || demand;
        return linked || ordered || demand || recent;
    }

    private StopGroup[] sampledStops;
    private StopGroup[] CurrentStops => sampledStops ??= MachineStops();

    private StopGroup[] MachineStops()
    {
        if (world == null || PlannerSession.Failure != null) return Array.Empty<StopGroup>();
        var index = world.Equipment;
        var stopped = Meter.Machines.Values.Where(p => p.Sustained && index.Available(p.Site) &&
            p.Read() == p.Last).ToDictionary(p => p.Site);
        if (stopped.Count == 0) return Array.Empty<StopGroup>();
        // A recipe match alone cannot identify a supplier. Accept only directed
        // pipe paths into an empty consumer, and do not attribute sole causation.
        var links = new Dictionary<BuildingComplete,HashSet<BuildingComplete>>();
        if (stopped.Count > 1)
        {
            foreach (var sink in stopped.Values.Where(p => p.Last == StopReason.EmptyPipe))
            {
                var chain = new Chain(world, sink.Site, null, waterRoutes, inputsOnly:true);
                foreach (var step in chain.Steps)
                foreach (var peer in step.Peers)
                {
                    if (!peer.Piped || !stopped.ContainsKey(peer.Site)) continue;
                    if (!links.TryGetValue(peer.Site, out var clients)) links[peer.Site] = clients = new();
                    clients.Add(sink.Site);
                }
            }
        }

        var rows = new List<(MachineProbe Probe, ResourceKey? Material, int Score, string Basis)>();
        foreach (var probe in stopped.Values)
        {
            var site = probe.Site;
            var flows = index.At(site);
            bool recent = probe.RecentlyActive || flows.Any(f => (f.Value & (Role.Made | Role.Used)) != 0);
            var related = links.GetValueOrDefault(site);
            bool linked = related != null;
            bool ordered = probe.Ordered;
            // A falling output with actual consumption is relevant even for a new producer.
            ResourceKey? demand = null;
            foreach (var (key, role) in flows)
            {
                if ((role & (Role.Output | Role.Made)) == 0 || key == ResourceKey.Electricity) continue;
                if (world.Stocks.Read(key) is not { Falling:true, Cycles:>=3, Mean:<0 } ||
                    world.Trend(key) is not { Reliable:true, Reversal:false, ShortNet:<0, RecentDemand:true }) continue;
                demand = key;
                break;
            }
            if (!ReportStop(probe.Last, ordered, recent, demand.HasValue, linked)) continue;
            ResourceKey? input = null;
            if (probe.Last == StopReason.Fuel && probe.MissingFuel() is { IsValid:true } fuel)
                input = new ResourceKey(fuel.ToString(),FlowUnit.Kilograms);
            else if (probe.Last == StopReason.Materials)
            {
                var missing = flows.Where(p => p.Key.Unit == FlowUnit.Kilograms && (p.Value & Role.Input) != 0 &&
                    probe.Empty(new Tag(p.Key.Id))).Take(2).ToArray();
                if (missing.Length == 1) input = missing[0].Key;
            }
            int score = linked ? 5 : probe.Failure ? 4 : demand.HasValue ? 3 : ordered ? 2 : 1;
            string basis = linked ? Tr("下游也在等料。管路可达，实际输送仍需确认。","Connected consumer lacks feed. Check delivery.") :
                probe.Failure ? Tr("建筑状态显示故障。先检查现场。","Building reports a fault.") :
                demand is { } product ? Tr($"{GameText.Label(product.Id)}库存下降且近期净消耗。", $"{GameText.Label(product.Id)} stock and net declining.") :
                ordered ? Tr("设备仍有生产订单。","Orders remain.") :
                Tr("近期有运行或产耗记录，请核实是否还需要供给。","Recently used. Check current demand.");
            rows.Add((probe,input,score,basis));
        }

        return rows.GroupBy(x => (Prefab:x.Probe.Site.PrefabID(), x.Probe.Last, x.Material, x.Score, x.Basis))
            .Select(g => new StopGroup {
                Sites = g.Select(x => x.Probe.Site).OrderBy(s => s.GetCell()).ToArray(),
                Cause = g.Key.Last, Material = g.Key.Material, Score = g.Key.Score, Basis = g.Key.Basis,
                Samples = g.Min(x => x.Probe.Streak),
                Downstream = g.Where(x => links.ContainsKey(x.Probe.Site)).SelectMany(x => links[x.Probe.Site]).Distinct().Count()
            }).OrderByDescending(g => g.Score).ThenByDescending(g => g.Downstream)
            .ThenByDescending(g => g.Sites.Length).ThenBy(g => g.Sites[0].GetCell()).ToArray();
    }

    private Advice MachineAdvice(StopGroup group)
    {
        var step = group.Cause switch
        {
            StopReason.Broken => Tr("检查维修任务、材料和可达性。","Check repairs, materials and access."),
            StopReason.Hot => Tr("检查设备温度和冷却条件。","Check temperature and cooling."),
            StopReason.Flooded => Tr("检查积液和排水。","Check flooding and drainage."),
            StopReason.Power => Tr("沿电线检查供电和负载。","Check wiring, supply and load."),
            StopReason.Blocked => Tr("检查出口、下游储存和管线。","Check outlets and storage."),
            StopReason.EmptyPipe => Tr("沿入口检查上游供给和管道方向。","Trace inlet and pipe direction."),
            StopReason.NoIntake => Tr("检查入口附近是否还有可抽取的物质。","Check material around the intake."),
            _ => Tr("检查机内余量、原料和配送。","Check supplies and hauling.")
        };
        if (group.Material is { } key)
        {
            string name = GameText.Label(key.Id);
            step = world.Stocks.Read(key).Available > 0 ?
                Tr($"本星有{name}，核对机内余量和配送。",$"Check delivery of {name}.") :
                Tr($"检查{name}的供应和配送。",$"Check supply of {name}.");
        }
        if (group.Downstream > 0)
            step = Tr($"相连的 {group.Downstream} 台设备也在等进料。", $"{group.Downstream} connected machines lack feed.");
        return new(Issue.Machine, group.Title, step, Tr("多次采样均停机 · ","Repeated stop · ") + group.Basis, group.Sites[0], group:group);
    }

    private void InspectStops(StopGroup group)
    {
        var targets = group.Sites.Where(world.Equipment.Available).ToArray();
        if (targets.Length == 0) { PlannerSession.Refresh(); return; }
        StartSurvey(MapMode.Devices, group:targets);
    }
}
