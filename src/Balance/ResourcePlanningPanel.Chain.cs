using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using static OniResourceBalance.GameText;
using Role = OniResourceBalance.EquipmentIndex.Role;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    // Each step is a material and a direction. Recipe matches are candidates
    // until a directed conduit route can be established for that material.
    private sealed class Chain
    {
        internal sealed class Step(ResourceKey key, bool upstream, bool settled)
        {
            internal readonly ResourceKey Key = key;
            internal readonly bool Upstream = upstream, Settled = settled;
            internal readonly List<(BuildingComplete Site, bool Piped, bool Actual)> Peers = new();
        }
        internal readonly BuildingComplete Origin;
        internal readonly List<Step> Steps = new();
        internal readonly List<string> Trail = new();
        internal int StepIndex, PeerIndex;
        internal Step Selected => Steps.ElementAtOrDefault(StepIndex);
        internal BuildingComplete Current => Selected?.Peers.ElementAtOrDefault(PeerIndex).Site ?? Origin;

        internal Chain(WorldReport report, BuildingComplete site, ResourceKey? preferred, PipeRoutes routes = null, bool inputsOnly = false)
        {
            Origin = site;
            var index = report.Equipment;
            PipeRoutes pipes = routes;
            foreach (var (key, role) in index.At(site)
                         .OrderByDescending(p => p.Key == preferred)
                         .ThenByDescending(p => (p.Value & (Role.Used | Role.Made)) != 0)
                         .ThenBy(p => p.Key.Id))
            {
                void Connect(bool upstream, Role local, Role occurrence, Role peer, Role remote)
                {
                    if ((role & (local | occurrence)) == 0) return;
                    var step = new Step(key, upstream, (role & occurrence) != 0);
                    var e = key.Unit == FlowUnit.Kilograms ? ElementLoader.FindElementByTag(new Tag(key.Id)) : null;
                    bool Routed(BuildingComplete producer, BuildingComplete consumer)
                    {
                        if (e == null || !(e.IsLiquid || e.IsGas)) return false;
                        var type = e.IsLiquid ? ConduitType.Liquid : ConduitType.Gas;
                        foreach (var inlet in consumer.GetComponents<ConduitConsumer>())
                        {
                            if (inlet.conduitType != type || PipeRoutes.Inlet(inlet) is not { } end ||
                                inlet.capacityTag.IsValid && !e.HasTag(inlet.capacityTag) && inlet.capacityTag != e.id.CreateTag()) continue;
                            foreach (var outlet in producer.GetComponents<ConduitDispenser>())
                            {
                                if (outlet.conduitType != type || PipeRoutes.Outlet(outlet) is not { } start ||
                                    !PipeRoutes.Allows(outlet,e.id)) continue;
                                pipes ??= report.Pipes;
                                if (pipes.Reaches(start, end, e.id)) return true;
                            }
                        }
                        return false;
                    }
                    foreach (var other in index.Related(key))
                    {
                        var otherRole = index.For(key, other);
                        if (other == site || (otherRole & (peer | remote)) == 0) continue;
                        bool piped = upstream ? Routed(other,site) : Routed(site,other);
                        step.Peers.Add((other, piped, (otherRole & remote) != 0));
                    }
                    if (upstream && e is { IsLiquid: true } && site.GetComponent<ConduitConsumer>() != null)
                    {
                        pipes ??= report.Pipes;
                        foreach (var intake in pipes.EnvironmentalLiquidIntakes())
                        {
                            if (intake.Element.id != e.id || !Grid.IsVisible(intake.Cell) ||
                                !intake.Pump.TryGetComponent<BuildingComplete>(out var pump) || pump == site ||
                                !index.Available(pump) || step.Peers.Any(p=>p.Site==pump)) continue;
                            if (Routed(pump,site)) step.Peers.Add((pump,true,false));
                        }
                    }
                    step.Peers.Sort((a,b) => a.Piped != b.Piped ? b.Piped.CompareTo(a.Piped) :
                        a.Actual != b.Actual ? b.Actual.CompareTo(a.Actual) : a.Site.GetCell().CompareTo(b.Site.GetCell()));
                    Steps.Add(step);
                }
                Connect(true, Role.Input, Role.Used, Role.Output, Role.Made);
                if (!inputsOnly) Connect(false, Role.Output, Role.Made, Role.Input, Role.Used);
            }
        }
    }

    private sealed partial class SurveyTool
    {
        private Chain chain;
        private void Trace(BuildingComplete site, bool? upstream = null)
        {
            if (!Equipment.Available(site)) { chain = null; ReadEquipment(false); return; }
            var prior = chain;
            var previous = prior?.Origin;
            chain = new Chain(report, site, upstream.HasValue ? null : filter);
            if (upstream.HasValue && prior?.Selected != null)
            {
                chain.Trail.AddRange(prior.Trail);
                if (chain.Trail.Count == 0) chain.Trail.Add(GameText.PrefabName(previous.PrefabID()));
                chain.Trail.Add(GameText.Label(prior.Selected.Key.Id));
                chain.Trail.Add(GameText.PrefabName(site.PrefabID()));
                if (chain.Trail.Count > 5) chain.Trail.RemoveRange(1, 2);
                int forward = chain.Steps.FindIndex(s => s.Upstream == upstream && s.Peers.Any(p => p.Site != previous && p.Piped));
                if (forward < 0) forward = chain.Steps.FindIndex(s => s.Upstream == upstream && s.Peers.Any(p => p.Site != previous));
                if (forward < 0) forward = chain.Steps.FindIndex(s => s.Upstream == upstream);
                if (forward >= 0)
                {
                    chain.StepIndex = forward;
                    chain.PeerIndex = Math.Max(0,chain.Selected.Peers.FindIndex(p => p.Site != previous));
                }
            }
            DrawControls();
        }

        private void DrawChain(RectTransform header)
        {
            var origin = chain.Origin;
            bool followed = chain.Trail.Count > 0;
            bar.sizeDelta = new Vector2(bar.sizeDelta.x, followed ? 211 : 184);
            Text(header, SiteName(origin) + " · " + CurrentState(origin), 0.83f);
            void Line(int i, string s) => Text(TopBand("Link" + i, bar, 26, 34 + 27*i),s,1);
            var step = chain.Selected;
            if (followed)
            {
                var path = chain.Trail.Count <= 3 ? string.Join(" › ", chain.Trail) :
                    chain.Trail[0] + " › … › " + string.Join(" › ", chain.Trail.Skip(chain.Trail.Count - 3));
                Line(4,Tr("追查路径  ", "Path  ") + path);
            }
            var row = TopBand("TraceActions",bar,36,followed ? 172 : 145);
            Button(row, "ChainBack",Tr("返回选区","Back"),0.78f,1,()=>{ chain = null; ReadEquipment(false); });
            if (step == null)
            {
                Line(0,Tr("无可核对的配方或产耗。可用实验继续记录。","No known flows. Try a trial."));
                return;
            }
            var key = step.Key;
            var direction = step.Upstream ? Tr("用料","Input") : Tr("产物","Output");
            string material = GameText.Label(key.Id);
            var evidence = step.Settled ? Tr("上期有结算","Last cycle") : Tr("配方关系","Recipe");
            var overlay = ResourceOverlay(key);
            var flowRow = TopBand("FlowDirection",bar,28,33);
            bool canOverlay = overlay.HasValue && overlay != MapMode.Farm;
            Text(flowRow,$"{direction} · {material} · {evidence}",canOverlay ? 0.73f : 1);
            if (canOverlay)
                Button(flowRow, "ChainOverlay", MapLabel(overlay.Value),0.74f,0.995f,()=>SetOverlay(overlay.Value));
            if (key.Unit == FlowUnit.Kilograms)
            {
                var buffers = origin.GetComponents<Storage>().Distinct().ToArray();
                var tag = new Tag(key.Id);
                double held = buffers.Sum(s => s.GetMassAvailable(tag));
                string stock = buffers.Length > 0 ? Tr($"机内 {held:0.###} kg", $"Local {held:0.###} kg") : Tr("机内余量未知", "Local stock unknown");
                var stockFact = report.Stocks.Read(key);
                if (!stockFact.InCells && stockFact.Available is double amount)
                    stock += Tr($" · 本星可用 {amount:0.##} kg（快照）", $" · Available {amount:0.##} kg (snapshot)");
                if (step.Upstream && ElementLoader.FindElementByTag(tag) is { } element && (element.IsLiquid || element.IsGas))
                {
                    var type = element.IsLiquid ? ConduitType.Liquid : ConduitType.Gas;
                    var ports = origin.GetComponents<ConduitConsumer>().Where(c => c.conduitType == type)
                        .Select(PipeRoutes.Inlet).Where(p => p.HasValue).Select(p=>p.Value.Cell).Distinct().ToArray();
                    if (ports.Length > 0)
                    {
                        var flow = PipeRoutes.Flow(type);
                        double packet = ports.Select(cell=>flow.GetContents(cell)).Where(q=>q.element == element.id).Sum(q=>q.mass);
                        stock += Tr($" · 入口含此物 {packet:0.###} kg",$" · Inlet {packet:0.###} kg");
                    }
                }
                Line(1,stock);
            }
            else Line(1,Tr("根据机身状态与上周期结算排查。","Review status and last cycle."));
            int n = step.Peers.Count;
            if (n == 0)
            {
                Line(2,step.Upstream ? Tr("未找到可计量的生产设备，另查库存与天然来源。","No metered producer. Check reserves or natural sources.") :
                    Tr("未找到可计量的用户，另查储存与排放。","No metered user. Inspect storage or vents."));
            }
            else
            {
                var link = step.Peers[chain.PeerIndex];
                Line(2,SiteName(link.Site) + " · " + CurrentState(link.Site));
                string proof = link.Piped ? Tr("管路可达，流量未确认","Routed, delivery unconfirmed") :
                    link.Actual ? Tr("上期有对应结算，输送未确认","Recorded, delivery unconfirmed") :
                    Tr("配方匹配，输送未确认","Recipe match only");
                Line(3,(step.Upstream ? Tr("上游候选","Source") : Tr("下游候选","User")) + " · " + proof);
                Button(row, "ChainPeer", (step.Upstream ? Tr("换来源","Source") : Tr("换去向","User")) + $" {chain.PeerIndex+1}/{n}",0.235f,0.47f,()=>
                {
                    chain.PeerIndex = (chain.PeerIndex + 1) % n;
                    DrawControls();
                }).isInteractable = n > 1;
                Button(row, "ChainLocate", Tr("定位设备","Locate"),0.47f,0.63f,()=>
                {
                    if (Equipment.Available(link.Site)) CameraController.Instance.CameraGoTo(link.Site.transform.position,10f,true);
                });
                Button(row,"ChainFollow",step.Upstream ? Tr("查上游","Trace up") : Tr("查下游","Trace down"),0.63f,0.78f,()=>Trace(link.Site,step.Upstream));
            }
            Button(row, "ChainResource",Tr($"换物料 {chain.StepIndex+1}/{chain.Steps.Count}", $"Flow {chain.StepIndex+1}/{chain.Steps.Count}"),0,0.235f,()=>
            {
                chain.StepIndex = (chain.StepIndex + 1) % chain.Steps.Count;
                chain.PeerIndex = 0;
                DrawControls();
            }).isInteractable = chain.Steps.Count > 1;

        }
    }
}
