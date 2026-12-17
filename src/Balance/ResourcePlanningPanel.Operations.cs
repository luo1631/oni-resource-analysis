using System;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private RectTransform operationsView, opLeft, opRight, opTabs;
    private int topic = 3, lastPage = -1, opWorld = -1;
    private bool previousSamples, utilityDetails;
    private int lastSlot = -1, journalDay;
    private float nextUpdate;
    private PipeRoutes waterRoutes;
    private Dictionary<BuildingComplete, BuildingComplete[]> waterLinks;
    private static OperationsMeter Meter => PlannerSession.Measurements.Operations;
    private static string SiteName(BuildingComplete b)
    {
        var cell = Grid.CellToXY(Grid.PosToCell(b.gameObject));
        return GameText.PrefabName(b.PrefabID()) + $"  ({cell.x}, {cell.y})";
    }

    private void BuildOperations(RectTransform parent)
    {
        operationsView = Rect("OperationsView", parent, Vector2.zero, Vector2.one);
        opTabs = TopBand("OperationsTabs", operationsView, FilterHeight);
        ConfigureControls(opTabs);
        var search = TopBand("TrialSearch", operationsView, FilterHeight - 3, 1, 0.72f, 0.995f);
        trialSearch = MakeTextInput(search, Tr("搜索设备或坐标", "Search device or cell"), 64);
        trialSearch.onValueChanged.AddListener(_ => {
            if (view != View.Lab) return;
            scopePage = 0;
            opRight.anchoredPosition = Vector2.zero;
            RenderOperations();
        });
        opLeft = MakeScrollArea(operationsView, "Priorities", Vector2.zero, new Vector2(0.47f, 1), FilterHeight + 2);
        opRight = MakeScrollArea(operationsView, "Evidence", new Vector2(0.485f, 0), Vector2.one, FilterHeight + 2);
        operationsView.gameObject.SetActive(false);
    }

    private bool mealFirst;
    private void OpenOperations(int index, bool meals = false)
    {
        if (mealFirst != meals && opRight != null) opRight.anchoredPosition = Vector2.zero;
        inspectionSite = null;
        mealFirst = meals;
        if (index == 0 && (view != View.Operations || topic != 0)) previousSamples = utilityDetails = false;
        topic = index;
        if (savedView != null) savedView.Topic = index;
        if (view == View.Operations) RenderOperations();
        else NavigateTo(View.Operations);
    }

    private void RenderOperations()
    {
        if (view != View.Lab) trialSearch.gameObject.SetActive(false);
        int page = view == View.Lab ? 5 : topic;
        if (opWorld != worldId) ResetPlan(null);
        lastSlot = PlannerSession.Measurements.CompletedSlots;
        bool same = lastPage == page && worldId == opWorld;
        lastPage = page;
        opWorld = worldId;
        Clear(opLeft, same);
        Clear(opRight, same);
        Clear(opTabs, preservePosition: true);
        if (world == null) return;
        if (view == View.Lab) { RenderExperiment(); return; }
        void Tab(int n, string text)
        {
            var tab = MakeButton(opTabs, text, () => OpenOperations(n), 115);
            tab.name = "Topic" + n;
            SelectTab(tab, topic == n);
        }
        Tab(3, Tr("概况", "Overview"));
        Tab(0, Tr("供氧与用电", "Oxygen & power"));
        Tab(1, Tr("卫生间用水", "Sanitation"));
        Tab(2, Tr("生产计划", "Supply plan"));
        Tab(4, Tr("游戏日报", "Daily report"));
        if (topic == 0) ShowUtilities();
        else if (topic == 1) ShowRooms();
        else if (topic == 2) ShowPlan();
        else if (topic == 4) ShowJournal();
        else ShowRisks();
    }

    private void Fact(RectTransform side, string title, string value, string icon = null, string detail = null) =>
        DetailValueRow(side, icon, title, value, HeaderColor, side.childCount, detail);

    private IEnumerable<BuildingComplete> Sites(params string[] ids) =>
        world.Sites.Where(b => b != null && ids.Contains(b.PrefabID().ToString()));

    private static bool Supplies(PipeRoutes routes, BuildingComplete source, BuildingComplete target)
    {
        foreach (var consumer in target.GetComponents<ConduitConsumer>())
            if (consumer.conduitType == ConduitType.Liquid && PipeRoutes.Inlet(consumer) is { } end)
                foreach (var outlet in source.GetComponents<ConduitDispenser>())
                    if (routes.SupplyOutlets(end, source.gameObject, SimHashes.Water, outlet.Storage, -1).Any())
                        return true;
        return false;
    }

    private (double Amount, bool Complete, int Count) Observed(IEnumerable<BuildingComplete> sites, string material, MeasuredFlow flow)
    {
        var ids = sites.Select(OperationsMeter.Id).ToHashSet();
        if (world.Records.ActualCycle == null || ids.Count == 0) return default;
        var data = world.Records.ActualCycle.Sources.Where(pair => ids.Contains(pair.Key.Instance) &&
            pair.Key.Flow.WorldId == world.Id && pair.Key.Flow.Material == material && pair.Key.Flow.Flow == flow).ToArray();
        return (data.Sum(pair => pair.Value.Amount), world.Records.ActualCycle.HasCurrentScope &&
            data.Select(pair => pair.Key.Instance).Distinct().Count() == ids.Count && data.All(pair =>
                pair.Value.Slots == CycleMeasurements.SamplesPerCycle && !pair.Value.EventOnly && !pair.Value.Estimated &&
                !pair.Value.UncertainCoverage), data.Length);
    }

    private static string MassText((double Amount, bool Complete, int Count) data) =>
        data.Count == 0 ? "—" : $"{data.Amount:0.##} kg" + (data.Complete ? "" : Tr(" · 部分", " · partial"));

    private static (double Input, double Output, double Other) Conversion(BuildingComplete site, SimHashes input, SimHashes output)
    {
        var c = site.GetComponent<ElementConverter>();
        if (c == null) return default;
        double water = 0, product = 0, other = 0;
        foreach (var i in c.consumedElements.Where(i => i.IsActive))
            if (i.Tag == input.CreateTag()) water += c.GetMassConsumptionRateWithModifiers(i);
            else other += c.GetMassConsumptionRateWithModifiers(i);
        foreach (var o in c.outputElements.Where(o => o.IsActive && o.elementHash == output))
            product += c.GetMassGenerationRateWithModifiers(o);
        return (water, product, other);
    }

    private sealed class OxygenCheck(BuildingComplete[] Cells, BuildingComplete[] Sieves,
        Dictionary<BuildingComplete, DeviceSamples> Readings, HashSet<BuildingComplete> Live,
        int Day, BuildingComplete Focus, string Hint, int Overlap, int Hits, int Total, bool Confirmed = false)
    {
        internal readonly BuildingComplete[] cells = Cells, sieves = Sieves;
        internal readonly Dictionary<BuildingComplete, DeviceSamples> readings = Readings;
        internal readonly HashSet<BuildingComplete> live = Live;
        internal readonly int day = Day, hits = Hits, total = Total, overlap = Overlap;
        internal readonly BuildingComplete focus = Focus;
        internal readonly string hint = Hint;
        internal bool Urgent => focus != null && Confirmed;
        internal bool Restored => cells.Any(b => readings[b]?.Recovered == true);
    }

    private OxygenCheck CheckOxygen(bool previousSamples)
    {
        var cells = world.Electrolyzers.Where(b => b != null).ToArray();
        var sieves = world.WaterPurifiers.Where(b => b != null).ToArray();
        if (waterLinks == null || waterLinks.Count != sieves.Length ||
            waterLinks.Values.Any(list => list.Any(b => b == null)))
        {
            branch = null;
            var routes = waterRoutes = world.Pipes;
            waterLinks = sieves.ToDictionary(b => b, b => cells.Where(c => Supplies(routes, b, c)).ToArray());
        }
        var links = waterLinks;
        int day = GameClock.Instance.GetCycle() - (previousSamples ? 1 : 0);
        // A paused colony still has a current machine state. Inspect it once
        // without adding a synthetic point to either period's history.
        var readings = new Dictionary<BuildingComplete, DeviceSamples>();
        var live = new HashSet<BuildingComplete>();
        foreach (var b in sieves.Concat(cells))
        {
            var reading = Meter.Read(b, day);
            if (!previousSamples && (reading == null || reading.Count == 0))
            {
                var probe = new WaterProbe(b, links.ContainsKey(b));
                probe.Observe(day, GameClock.Instance.GetTimeSinceStartOfCycle(), inspectInputs: true);
                reading = probe.For(day);
                live.Add(b);
            }
            readings[b] = reading;
        }
        // The previous cycle is a historical report. Current warnings use the
        // trailing state. A stopped spare or a full output is not starvation.
        var dry = cells.Where(b => readings[b]?.Dry > 0 &&
            (previousSamples || readings[b].Last == DeviceState.Dry)).ToArray();
        if (!previousSamples)
        {
            var stopped = cells.Where(b => readings[b]?.Starved == true).ToArray();
            var candidates = sieves.Where(s => readings[s]?.Starved == true &&
                links[s].Any(c => dry.Contains(c) || readings[c]?.Last == DeviceState.Idle &&
                    !links[s].Any(x => readings[x]?.Last == DeviceState.Active))).ToArray();
            bool Sustained(BuildingComplete b) => !live.Contains(b) && readings[b].Streak >= 3;
            bool Affected(BuildingComplete b) => !links.TryGetValue(b, out var group) || group.Any(dry.Contains);
            bool Confirmed(BuildingComplete b) => Sustained(b) && (!links.TryGetValue(b, out var group) ||
                group.Any(c => dry.Contains(c) && Sustained(c)));
            var failure = candidates.Concat(stopped)
                .OrderByDescending(Confirmed)
                .ThenByDescending(Affected)
                .ThenByDescending(Sustained)
                .ThenByDescending(b => links.ContainsKey(b))
                .ThenByDescending(b => readings[b].Streak).FirstOrDefault();
            if (failure == null)
                return new(cells, sieves, readings, live, day, null, "", 0, 0,
                    cells.Select(c => readings[c]?.Count ?? 0).DefaultIfEmpty().Max());
            var r = readings[failure];
            bool upstream = links.TryGetValue(failure, out var linked);
            string reason = r.Last switch
            {
                DeviceState.Filter => Tr("缺滤料", "No filter"),
                DeviceState.Power => Tr("断电", "No power"),
                _ => upstream ? Tr("缺污水", "No feed") : Tr("缺水", "Dry")
            };
            int simultaneous = upstream ? linked.Select(c => r.OverlapWithDry(readings[c])).DefaultIfEmpty().Max() : 0;
            return new(cells, sieves, readings, live, day, failure, reason, simultaneous, r.Streak, r.Count, Confirmed(failure));
        }
        var pair = (from sieve in sieves
                    let sample = readings[sieve]
                    where sample?.NoFilter > 0
                    from cell in links[sieve].Intersect(dry)
                    let overlap = sample.OverlapWithDry(readings[cell])
                    where overlap > 0
                    orderby overlap descending
                    select (sieve, cell, overlap)).FirstOrDefault();
        var suspect = pair.overlap >= 2 ? pair.sieve : null;
        var stopsBySite = new List<(BuildingComplete Site, int Count, int Total, string Hint)>();
        foreach (var site in cells.Concat(sieves.Where(s => links[s].Length > 0)))
        {
            var sample = readings[site];
            if (sample == null || sample.Count == 0) continue;
            bool purifier = links.ContainsKey(site);
            void Stop(int count, string hint) => stopsBySite.Add((site, count, sample.Count, hint));
            Stop(sample.Power, Tr("断电", "No power"));
            Stop(sample.Disabled, Tr("已停用", "Disabled"));
            Stop(sample.Pressure, Tr("气压过高", "Overpressure"));
            Stop(sample.Dry, purifier ? Tr("缺污水", "No polluted water") : Tr("缺水", "No water"));
            if (!live.Contains(site)) Stop(sample.Other, Tr("停机", "Idle"));
            Stop(sample.NoFilter, Tr("缺滤料", "No filtration medium"));
        }
        var worst = stopsBySite.OrderByDescending(s => s.Count).FirstOrDefault();
        if (suspect != null && pair.overlap >= worst.Count * 0.5)
            return new(cells, sieves, readings, live, day, suspect, Tr("缺滤料", "No filtration medium"),
                pair.overlap, readings[suspect].NoFilter, readings[suspect].Count);
        return new(cells, sieves, readings, live, day, worst.Count > 0 ? worst.Site : null, worst.Hint,
            0, worst.Count, worst.Total);
    }

    private void ShowUtilities()
    {
        var check = CheckOxygen(previousSamples);
        var cells = check.cells;
        var sieves = check.sieves;
        var readings = check.readings;
        var live = check.live;
        var focus = check.focus;
        int day = check.day, overlap = check.overlap, total = check.total;
        var links = waterLinks;
        var target = new ResourceKey("Oxygen", FlowUnit.Kilograms);
        var oxygen = world.Resources.GetValueOrDefault(target);
        DetailSection(opLeft, Tr("供氧排查", "Oxygen supply"), HeaderColor, "Oxygen");
        if (focus != null)
        {
            LocateAction(opLeft, check).name = links.ContainsKey(focus) ? "LocateSieve" : "LocateCell";
            if (overlap > 0)
                Fact(opLeft, Tr("下游同时缺水", "Downstream dry"), Tr($"{overlap} 次", $"{overlap} samples"), "Electrolyzer");
        }
        else
            AddMessage(opLeft, cells.Length == 0 ? Tr("无电解器", "No electrolyzers") :
                total == 0 ? Tr("暂无采样", "No samples") : live.Count > 0 ?
                Tr("进料正常 · 待运行", "Feed present · awaiting samples") :
                check.Restored ? Tr("已恢复运行 · 下方保留停机记录", "Running again · history below") :
                Tr("未见当前断供 · 查看设备状态", "No current supply fault · see equipment"), TextColor);
        if (IsTracked(target))
            MakeButton(opLeft, Tr("全部氧气来源  ›", "All oxygen sources  ›"), () => InspectResource(target, InspectorSection.Sources), 0);
        MakeButton(opLeft, Tr("试算供氧需求  ›", "Estimate oxygen needs  ›"), () => OpenCurrent(target), 0).name = "OpenOxygenSupply";
        if (world.Comparisons.TryGetValue(target, out var outputs))
        {
            foreach (var pair in outputs.Where(p => p.Value.ActualProduced.Amount > 0 &&
                         p.Key.ToString() != "Electrolyzer").OrderByDescending(p => p.Value.ActualProduced.Amount))
                Fact(opRight, Tr("上期 · ", "Last · ") + PrefabName(pair.Key), ActualCell(pair.Value.ActualProduced) + " kg", pair.Key.ToString());
        }
        if (!previousSamples) OfferWatch(opLeft, check);
        if (cells.Length > 0)
        {
            MakeButton(opRight, utilityDetails ? Tr("收起供水历史与试算", "Hide history and estimates") :
                Tr("供水历史与用量试算  ›", "Water history & estimates  ›"), () =>
                {
                    utilityDetails = !utilityDetails;
                    RenderOperations();
                }, 0).name = "UtilityDetails";
        }
        ShowWaterNetwork(check);
        if (cells.Length == 0)
        {
            DetailSection(opRight, Tr("其他制氧来源", "Other oxygen sources"), TableSectionColor);
            if (oxygen != null)
            {
                var actual = world.Records.Reading(target);
                Fact(opLeft, Tr("上期产氧", "Last production"), ActualCell(actual.Produced) + " kg", target.Id);
                Fact(opLeft, Tr("上期耗氧", "Last usage"), ActualCell(actual.Consumed) + " kg", target.Id);
                foreach (var (s, flow) in oxygen.Sources.Where(p => p.Value.Produced > 0 && p.Key.Option.Length == 0))
                    Fact(opRight, s.Name, Rate(target, flow.Produced), s.PrefabId);
            }
            AddMessage(opRight, Tr("上期结算和当前预计产出分别展示。", "Last settlements and projected production are separate."), SecondaryColor);
            ShowElectricity();
            return;
        }
        if (utilityDetails)
        {
            // One dry sample can coincide with several upstream sieves. Count
            // each affected electrolyzer once and never add this to measured use.
            var losses = cells.Where(c => readings[c] != null && !live.Contains(c))
                .Select(c => (Dry: readings[c].Dry, Rate: Conversion(c, SimHashes.Water, SimHashes.Oxygen))).ToArray();
            double missed = losses.Sum(p => p.Dry * p.Rate.Output) * CycleMeasurements.SampleSpacing;
            if (missed > 0)
            {
                Fact(opLeft, Tr("采样缺水 · 潜在少产氧", "Dry samples · potential O₂"), WithUnit(LongValue(missed), target), "Oxygen");
                AddMessage(opLeft, Tr("按缺水采样时长和额定产率估算，未扣除其他限制。勿与实际缺口相加。",
                    "Dry samples times nameplate rate. Other limits are unknown. Do not add to actual loss."), SecondaryColor);
            }
            DetailSection(opLeft, Tr("若全部由电解供氧 · 每周期", "Electrolysis alone · per cycle"), TableSectionColor);
            var rates = cells.Select(b => Conversion(b, SimHashes.Water, SimHashes.Oxygen)).ToArray();
            double rated = rates.Sum(r => r.Output) * PlanningMath.SecondsPerCycle;
            if (oxygen?.TheoryConsumed is double need && need > 0)
            {
                Fact(opLeft, Tr("需氧量", "Demand"), $"{need:0.##} kg", "Oxygen");
                if (rated > 0)
                {
                    double water = need * rates.Sum(r => r.Input) * PlanningMath.SecondsPerCycle / rated;
                    Fact(opLeft, Tr("满载产氧", "Full rate"), $"{rated:0.##} kg");
                    Fact(opLeft, Tr("所需清水", "Water required"), $"{water:0.##} kg", "Water",
                        Tr($"至少开机 {need / rated:P1} · 仅算产氧，不含输送损失", $"Duty {need / rated:P1} · excludes distribution losses"));
                    if (need > rated) AddMessage(opLeft, Tr("全开仍不足，需其他氧源。", "Other oxygen sources required."), DeficitColor);
                    var trend = world.Trend(target);
                    if (trend.Reliable && trend.Net < -ResourceRow.NetTolerance)
                    {
                        double shortfall = -trend.Net;
                        Fact(opLeft, Tr($"实测净消耗 · {trend.Samples} 期均值", $"Loss · {trend.Samples} cycles"), Rate(target, shortfall), "Oxygen");
                        if (need > 0) Fact(opLeft, Tr("若电解补差 · 增量清水", "Extra water for gap"), Rate(ResourceKey.Defaults[0], water * shortfall / need), "Water");
                    }
                    var upstream = sieves.Where(s => links[s].Length == cells.Length)
                        .Select(s => Conversion(s, SimHashes.DirtyWater, SimHashes.Water)).Where(s => s.Output > 0).ToArray();
                    if (upstream.Length > 0)
                    {
                        double rate = upstream.Sum(s => s.Output);
                        double dirty = water * upstream.Sum(s => s.Input) / rate;
                        double filter = water * upstream.Sum(s => s.Other) / rate;
                        Fact(opLeft, Tr("净化需污水", "Water to sieve"), $"{dirty:0.##} kg", "DirtyWater");
                        Fact(opLeft, Tr("净化需滤料", "Filter required"), $"{filter:0.##} kg", "Sand");
                        if (filter > 0 && need > 0 && trend.Reliable && trend.Net < -ResourceRow.NetTolerance)
                        {
                            Fact(opLeft, Tr("若净化补差 · 增量滤料", "Extra media for gap"),
                                Rate(ResourceKey.Defaults[0], -trend.Net * filter / need), "Sand");
                            AddMessage(opLeft, Tr("按历史净消耗折算。假设增量水全部用于制氧，未计共用负载与低谷储备。",
                                "Historical gap only. Assumes all extra water goes to oxygen. Other users and buffers excluded."), SecondaryColor);
                        }
                        if (filter > 0)
                            Fact(opLeft, Tr("100 kg 滤料上限", "Per 100 kg filter"), $"{100 * need / filter:0.##} kg", "Oxygen");
                    }
                }
            }
        }
        Fact(opLeft, Tr("上期电解产氧", "Last cycle output"), MassText(Observed(cells, "Oxygen", MeasuredFlow.ConvertedOutput)), "Oxygen");
        DetailSection(opLeft, Tr("本星库存 · 配送未核实", "World stock · delivery unverified"), HeaderColor);
        foreach (string id in new[] { "Water" }.Concat(world.FilterMedia))
            if (world.Resources.GetValueOrDefault(new(id, FlowUnit.Kilograms))?.AvailableStock is double stock)
                Fact(opLeft, GameText.Label(id), $"{stock:0.##} kg", id);
        ShowElectricity();
        DetailSection(opRight, previousSamples ? Tr($"上期记录 · 第 {day + 1} 周期", $"Previous · cycle {day + 1}") :
            Tr($"当前设备 · 第 {day + 1} 周期", $"Devices now · cycle {day + 1}"), HeaderColor);
        MakeButton(opRight, previousSamples ? Tr("查看本期状态", "Current cycle") : Tr("查看上期状态", "Previous cycle"),
            () => { previousSamples = !previousSamples; RenderOperations(); }, 0).name = "SwitchWindow";
        foreach (var b in sieves.OrderByDescending(b => b == focus).Concat(cells))
        {
            bool sieve = links.TryGetValue(b, out var downstream);
            var s = readings[b];
            string link = sieve ? Tr($" · 连通 {downstream.Length} 台电解器", $" · {downstream.Length} linked") : "";
            var site = MakeButton(opRight, SiteName(b) + link + "  ›", () => LocateEntity(b.gameObject), 0);
            IconButton(site, b.PrefabID().ToString());
            site.name = sieve ? "LocateWaterPurifier" : "LocateElectrolyzer";
            if (s == null || s.Count == 0)
                AddMessage(opRight, previousSamples ? Tr("上期没有状态记录。", "No previous readings.") :
                    Tr("让游戏运行几秒后查看本期。", "Run the game to start sampling."), SecondaryColor);
            else if (!previousSamples && !utilityDetails && !live.Contains(b))
            {
                string state = s.Last switch
                {
                    DeviceState.Active => s.Recovered ? Tr("已恢复运行", "Running again") : Tr("运行中", "Running"),
                    DeviceState.Filter => Tr("有污染水，缺滤料", "Needs filter media"),
                    DeviceState.Power => Tr("断电", "No power"),
                    DeviceState.Dry => sieve ? Tr("缺污染水", "No polluted water") : Tr("缺水", "No water"),
                    DeviceState.Pressure => Tr("气压过高", "Overpressure"),
                    DeviceState.Disabled => Tr("已停用", "Disabled"),
                    _ => Tr("待机", "Idle")
                };
                AddMessage(opRight, state, s.Starved ? FeedColor : SecondaryColor);
            }
            else
            {
                var stops = new List<string>();
                void Reason(int n, string text) { if (n > 0) stops.Add(live.Contains(b) ? text : text + " " + n); }
                Reason(s.Disabled, Tr("停用", "Off"));
                Reason(s.Power, Tr("无电", "Unpowered"));
                Reason(s.Pressure, Tr("过压", "Overpressure"));
                Reason(s.Dry, sieve ? Tr("无污水", "No polluted water") : Tr("无水", "Dry"));
                Reason(s.NoFilter, Tr("有污水无滤料", "Wet, no filter"));
                Reason(s.Other, Tr("其他停机", "Other idle"));
                if (live.Contains(b))
                    AddMessage(opRight, s.Active > 0 ? Tr("当前正在运行", "Running now") :
                        s.Other > 0 ? Tr("进料已到，运行后检查供电和气压", "Feed present. Run to check power and pressure.") :
                        Tr("当前 · ", "Now · ") + string.Join(" / ", stops), SecondaryColor);
                else Fact(opRight, Tr("运行 / 采样", "Active / samples"), $"{s.Active} / {s.Count}");
                if (!live.Contains(b) && stops.Count > 0)
                {
                    string prefix = s.Recovered ? Tr("已恢复运行 · ", "Running again · ") :
                        s.Last == DeviceState.Disabled ? Tr("已停用 · ", "Disabled · ") :
                        s.Last == DeviceState.Idle ? Tr("当前待机 · ", "Idle now · ") : "";
                    AddMessage(opRight, prefix + string.Join("  ·  ", stops), s.Starved ? FeedColor : SecondaryColor);
                }
                int longest = Math.Max(s.LongestDry, s.LongestNoFilter);
                if (longest > 1)
                {
                    string item = s.LongestNoFilter > s.LongestDry ? Tr("滤料", "filter") :
                        sieve ? Tr("污水", "polluted water") : Tr("水", "water");
                    int span = (longest - 1) * CycleMeasurements.SampleSpacing;
                    AddMessage(opRight, Tr($"连续缺{item} {longest} 次 · 跨 {span} 秒",
                        $"Longest run without {item} · {longest} samples spanning {span} s."), SecondaryColor);
                }
                float last = sieve ? s.LastFilter : s.LastWater;
                if (!live.Contains(b) && last >= 0) AddMessage(opRight, (sieve ? Tr("最后见滤料", "Last filter stock") : Tr("最后见供水", "Last water")) +
                    $"  {last:0.#} s", SecondaryColor);
            }
            if (!previousSamples && !utilityDetails) continue;
            string id = sieve ? "Water" : "Oxygen";
            Fact(opRight, Tr("上期产出 · ", "Last cycle · ") + GameText.Label(id),
                MassText(Observed(new[] { b }, id, MeasuredFlow.ConvertedOutput)), id);
        }
        Help(opRight, Tr("采样与连通", "Sampling and pipes"), Tr(
            "管路连通不保证送达。每 3 秒观察一次，每次只记一个状态。短时运行可能漏采，读档后重新采样。",
            "Connected pipes may not deliver. One state per sample. Short runs can be missed. Sampling restarts on load."));
        MakeButton(opRight, Tr("实测供水与制氧设备", "Test water equipment"), () => TrialGroup(sieves.Concat(cells)), 0);
    }

    private void ShowElectricity()
    {
        DetailSection(opLeft, Tr("上期发电和用电", "Last cycle · recorded power"), HeaderColor);
        if (world.Records.ActualCycle == null) return;
        var flows = world.Records.ActualCycle.Observations.Where(p => p.Key.WorldId == worldId).ToArray();
        double Sum(MeasuredFlow f, bool debug = false) => flows.Where(p => p.Key.Flow == f &&
            (!debug || p.Key.Building.ToString().StartsWith("Dev", StringComparison.Ordinal))).Sum(p => p.Value.Amount);
        double gross = Sum(MeasuredFlow.Generated), loss = Sum(MeasuredFlow.PowerLoss);
        double debug = Sum(MeasuredFlow.Generated, true);
        double delivered = Sum(MeasuredFlow.GridDelivery);
        if (gross + delivered <= 0) { AddMessage(opLeft, Tr("上期未记录到发电或用电", "No positive settlements")); return; }
        Fact(opLeft, Tr("发电 / 浪费", "Gross / loss"), $"{gross:0.#} / {loss:0.#} kJ");
        Fact(opLeft, Tr("负载用电", "Load delivery"), $"{delivered:0.#} kJ");
        if (debug > 0)
        {
            Fact(opLeft, Tr("调试发电 / 浪费", "Debug / loss"), $"{debug:0.#} / {Sum(MeasuredFlow.PowerLoss, true):0.#} kJ");
            double normal = gross - debug - (loss - Sum(MeasuredFlow.PowerLoss, true)) - delivered;
            AddMessage(opLeft, Tr($"扣除调试发电和对应的浪费，剩余电量收支为 {LongValue(normal, true)} kJ。未模拟停用后的调度、电池和分网。",
                $"Recorded balance excluding debug generation and its losses {LongValue(normal, true)} kJ. Dispatch, batteries and circuits may change."), FeedColor);
        }
    }

    private void RefreshDiagnosis()
    {
        if (world == null || Time.unscaledTime < nextUpdate || UnityEngine.EventSystems.EventSystem.current?.currentInputModule?.input?.GetMouseButton(0) == true) return;
        nextUpdate = Time.unscaledTime + 1;
        if ((topic == 3 || topic == 0 && !previousSamples) && lastSlot != PlannerSession.Measurements.CompletedSlots)
            RenderOperations();
        if (topic == 4 && ReportManager.Instance?.YesterdaysReport?.day is int day &&
            PlannerSession.Current.Journal.Days.FirstOrDefault()?.Number != day)
        {
            PlannerSession.Current.RefreshJournal();
            journalDay = 0;
            RenderOperations();
        }
    }

    private void ShowRisks()
    {
        ShowPriorities();
    }
}
