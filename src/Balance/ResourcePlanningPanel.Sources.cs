using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private float SourceRowHeight => compactUi ? 17 : 24;
    private float LocateButtonWidth => compactUi ? 43 : 62;
    private string openedSource;
    private GameObject sourceInstance;
    private Vector2 sourceListOffset;
    private readonly Dictionary<string, (SourceGroup Group, TextMeshProUGUI Amount, bool Timeline)> sourceReadings = new();
    private readonly HashSet<(int World, string Type)> collapsedSources = new();
    private readonly HashSet<(int World, string Type)> expandedLargeGroups = new();
    private int sourceReadingSlot = -1;

    private sealed class SourceGroup
    {
        internal readonly string Id;
        internal readonly string Name;
        internal readonly string Icon;
        internal readonly FlowAmounts Theory = new();
        internal readonly List<KeyValuePair<FlowSource, FlowAmounts>> Entries = new();
        internal BuildingComparison Comparison;
        internal bool HasOptions;
        internal bool HasRecipes;

        internal SourceGroup(string id, string name, string icon)
        {
            Id = id;
            Name = name;
            Icon = icon;
        }
    }

    private void ShowSourcePane(ResourceKey key, ResourceRow row, bool restoreBatchFocus)
    {
        if (timelineCycle != null)
        {
            SetSourceHeading(timelineTitle + " · " + UnitName(key), true);
            ShowSourceActual(key);
            return;
        }
        if (sourceInstance != null && openedSource != null)
        {
            var groups = GroupSources(key, row, includeFabricators: true);
            if (groups.TryGetValue(openedSource, out var chosen))
            {
                SetSourceHeading(InstanceName(sourceInstance, chosen.Name), true);
                ShowSourceInstance(sourceInstance, restoreBatchFocus);
                return;
            }
        }

        ResetSourceSelection();
        SetSourceHeading(UnitName(key), false);
        switch (inspectorSection)
        {
            case InspectorSection.Overview:
                ShowResourceOverview(key, row);
                break;
            case InspectorSection.Sources:
                ShowResourceSources(key, row);
                break;
            case InspectorSection.Measurements:
                ShowResourceMeasurements(key);
                break;
        }
    }

    private void ShowResourceOverview(ResourceKey key, ResourceRow row)
    {
        var f = world.Stocks.Read(key);
        string Amount(double? n, bool sign = false) => n.HasValue ? WithUnit(LongValue(n.Value, sign), key) : "—";
        DetailSection(details, f.InCells ? Tr("已探索区域", "Explored tiles") :
            f.Battery ? Tr("电池", "Batteries") : Tr("可用库存", "Available inventory"), TableSectionColor, key.Id);
        if (f.Now.HasValue)
            Fact(details, Tr("当前", "Now"), Amount(f.Now), key.Id);
        if (Comparing)
            Fact(details, Tr("从标记到现在", "Since mark"), Amount(StockChange(key), true));
        if (f.Change.HasValue)
            Fact(details, Tr("上周期变化", "Last change"), Amount(f.Change, true));
        else if (!Comparing && f.Now.HasValue)
            Fact(details, Tr("上周期变化", "Last change"), Tr("待记录", "Pending"));
        if (f.Cycles > 1)
            Fact(details, Tr($"近 {f.Cycles} 期平均变化", $"{f.Cycles}-cycle mean change"), Amount(f.Mean, true));
        if (f.InCells)
        {
            if (f.Available > 0 || Math.Abs(f.AvailableChange ?? 0) > 0.001)
                Fact(details, Tr("可搬运", "Available"), Amount(f.Available), null,
                    f.AvailableChange.HasValue ? Tr("上期变化 ", "Last change ") + Amount(f.AvailableChange, true) : null);
            if (f.Pipes > 0 || Math.Abs(f.PipeChange ?? 0) > 0.001)
                Fact(details, Tr("上期末管内", "In pipes at close"), Amount(f.Pipes), null,
                    f.PipeChange.HasValue ? Tr("上期变化 ", "Last change ") + Amount(f.PipeChange, true) : null);
        }
        if (key.Id is "Oxygen" or "DirtyWater" or "Water" or "Sand" || key == ResourceKey.Electricity)
            MakeButton(details, Tr("供氧与用电  ›", "Oxygen & power  ›"), () => OpenOperations(0), 0).name = "CheckUtilities";
        if (key.Id is "Water" or "DirtyWater")
            MakeButton(details, Tr("卫生间用水  ›", "Sanitation  ›"), () => OpenOperations(1), 0).name = "CheckRooms";

        var output = MainFlow(key, true);
        var input = MainFlow(key, false);
        if (output != null || input != null)
        {
            DetailSection(details, Tr("主要产耗 · 上周期", "Top flows · last cycle"), TableSectionColor);
            if (output is { } made) Fact(details, made.Name, Amount(made.Amount, true));
            if (input is { } used) Fact(details, used.Name, Amount(used.Amount, true));
            if (key == ResourceKey.Electricity && world.Records.ActualCycle is { } cycle)
            {
                double loss = cycle.Observations.Where(p => p.Key.WorldId == worldId && p.Key.Flow == MeasuredFlow.PowerLoss)
                    .Sum(p => p.Value.Amount);
                if (loss > 0) Fact(details, Tr("电网浪费合计", "Grid waste"), Amount(-loss, true));
            }
        }
        if (row.TheoryProduced > 0 || row.TheoryConsumed > 0)
        {
            DetailSection(details, Tr("按当前配置 · 每周期", "Current plan per cycle"), TableSectionColor);
            if (row.TheoryProduced.HasValue) Fact(details, Tr("预计产出", "Planned output"), Amount(row.TheoryProduced));
            if (row.TheoryConsumed.HasValue) Fact(details, Tr("预计消耗", "Planned use"), Amount(row.TheoryConsumed));
            if (row.TheoryNet < 0)
                AddMessage(details, Tr("按此速度每周期还缺 ", "Short per cycle ") + Amount(-row.TheoryNet), FeedColor);
        }
        MakeButton(details, Tr("试算能供应多久  ›", "Plan supply  ›"), () => OpenPlan(key), 0).name = "OpenSupplyPlan";
        if (key.Id == "Oxygen" || key == ResourceKey.FoodEnergy || key == ResourceKey.Electricity)
            MakeButton(details, Tr("全殖民地游戏日报  ›", "Colony report  ›"), () => OpenOperations(4), 0).name = "OpenJournal";
        MakeButton(details, Tr("在流向图查看  ›", "Open in flow graph  ›"), () => OpenResourceGraph(key), 0).name = "GraphFromResource";
    }

    private void ShowSupplyEvidence(ResourceKey key, ResourceRow row, bool overview = false)
    {
        var groups = row.Sources.Where(entry => entry.Value.Produced > 0 &&
                     (entry.Key.Option.Length == 0 || (entry.Key.Basis & PlanBasis.UnfundedCapacity) != 0))
                 .GroupBy(entry => (entry.Key.Id, entry.Key.Detail, entry.Key.Name))
                 .Where(group => group.Any(entry => (entry.Key.Basis & (PlanBasis.RepeatingOrder | PlanBasis.UnfundedCapacity | PlanBasis.TimedHarvest)) != 0))
                 .OrderByDescending(group => group.Where(entry => (entry.Key.Basis & PlanBasis.UnfundedCapacity) != 0)
                     .Sum(entry => entry.Value.Produced));
        foreach (var group in overview ? groups.Take(1) : groups)
        {
            double supported = group.Where(entry => entry.Key.Option.Length == 0).Sum(entry => entry.Value.Produced);
            double maximum = group.Sum(entry => entry.Value.Produced);
            string basis = group.Key.Detail;
            string text = group.Key.Name + Tr(" · 供料支持 ", " · supplied ") + WithUnit(LongValue(supported), key) +
                Tr("/周期 · 满载 ", "/cycle · capacity ") + WithUnit(LongValue(maximum), key) + Tr("/周期", "/cycle");
            if (group.Any(entry => (entry.Key.Basis & PlanBasis.TimedHarvest) != 0))
                text = group.Key.Name + Tr(" · 按采收周期 ", " · harvest rate ") + WithUnit(LongValue(supported), key) + Tr("/周期", "/cycle");
            AddMessage(details, overview || basis.Length == 0 ? text : text + "\n" + basis, TextColor);
        }
        if (overview)
            return;
        string repeat = RepeatDemand(key, row);
        if (repeat.Length > 0)
            AddMessage(details, repeat, SecondaryColor);
    }

    private void ShowResourceMeasurements(ResourceKey key)
    {
        DetailSection(details, TablePeriodCaption(), TableSectionColor);
        var actual = world.Records.Reading(key);
        if (showAverages)
        {
            AddMessage(details, AverageSummary(key), SecondaryColor);
            string history = CycleTotalsSummary(key);
            if (history.Length > 0)
            {
                var historyButton = MakeButton(details, showDailyHistory
                    ? Tr("收起逐周期记录", "Hide daily records") : Tr("查看逐周期记录", "Show daily records"), () =>
                {
                    showDailyHistory = !showDailyHistory;
                    ShowDetails(key);
                }, 0);
                historyButton.name = "DailyResourceHistory";
                if (showDailyHistory)
                    foreach (string day in history.Split('\n'))
                        AddMessage(details, day, SecondaryColor);
            }
        }
        else if (world.Records.ActualCycle != null)
        {
            string output = actual.Produced.Amount.HasValue ? WithUnit(ActualCell(actual.Produced), key) : ActualCell(actual.Produced);
            string input = actual.Consumed.Amount.HasValue ? WithUnit(ActualCell(actual.Consumed), key) : ActualCell(actual.Consumed);
            string net = actual.Net.Amount.HasValue ? WithUnit(ActualCell(actual.Net, signed: true), key) : ActualCell(actual.Net);
            AddMessage(details, DirectionalText(output, input) + "\n" + Tr("同期净额 ", "Paired net ") + net);
            if (actual.Produced.Partial || actual.Consumed.Partial)
                AddMessage(details, PartialCycleNote, SecondaryColor);
        }
        if (world.Records.ActualCycle is { } cycle)
        {
            var evidence = world.Records.Evidence(key, cycle.Cycle);
            if (evidence.EstimatedOutput.Amount.HasValue)
                AddMessage(details, Tr("上周期产出估算 ", "Last estimated output ") +
                    EstimateValue(key, evidence.EstimatedOutput), SecondaryColor);
            if (evidence.EstimatedInput.Amount.HasValue)
                AddMessage(details, Tr("上周期消耗估算 ", "Last estimated input ") +
                    EstimateValue(key, evidence.EstimatedInput), SecondaryColor);
        }
        string inventory = NativeStockEvidence(key, actual);
        if (inventory.Length > 0)
        {
            DetailSection(details, Tr("上周期库存对账", "Last cycle stock reconciliation"), UtilitySectionColor);
            Help(details, Tr("查看清点与差额", "Counts and differences"), inventory);
        }
    }

    private void ShowResourceSources(ResourceKey key, ResourceRow row)
    {
        if (key.Id == "Oxygen")
        {
            var check = CheckOxygen(false);
            if (check.focus != null) LocateAction(details, check);
        }
        var groups = GroupSources(key, row, includeFabricators: true);
        if (groups.Count == 0)
        {
            AddMessage(details, Tr("此资源暂无可列出的来源。", "There are no sources to list for this resource."), SecondaryColor);
            return;
        }

        var instances = SourceInstances(groups.Keys);
        foreach (var group in groups.Values.OrderBy(group => group.Theory.Produced > 0 ? 0 : group.Theory.Consumed > 0 ? 1 : 2)
                     .ThenByDescending(group => group.Theory.Produced + group.Theory.Consumed)
                     .ThenByDescending(group => group.HasOptions).ThenBy(group => group.Name))
        {
            var members = instances[group.Id];
            var groupKey = (world.Id, group.Id);
            bool collapsed = members.Length > 0 && (collapsedSources.Contains(groupKey) ||
                members.Length > 3 && !expandedLargeGroups.Contains(groupKey));
            AddSourceGroup(key, group, members.Length, collapsed);
            if (collapsed)
                continue;
            for (int index = 0; index < members.Length; index++)
            {
                GameObject member = members[index];
                AddInstanceRow(details, group.Name, group.Icon, member, index, () => OpenSourceInstance(group.Id, member));
            }
        }
        ShowSupplyEvidence(key, row);
    }

    private void AddSourceGroup(ResourceKey key, SourceGroup group, int count, bool collapsed)
    {
        var band = DetailBand(details, "SourceGroup", TableSectionColor);
        var layout = band.GetComponent<LayoutElement>();
        layout.minHeight = layout.preferredHeight = SourceRowHeight + (compactUi ? 16 : 20);
        var upper = Rect("SourceCategory", band, new Vector2(0, 0.47f), Vector2.one);
        string name = count == 0 ? group.Name : $"{group.Name} ({count})";
        if (count > 0)
        {
            var button = MakeNativeButton(upper, Blend(ListSurfaceColor, TableSectionColor, 0.11f), () =>
            {
                var id = (world.Id, group.Id);
                if (collapsed)
                {
                    collapsedSources.Remove(id);
                    expandedLargeGroups.Add(id);
                }
                else
                {
                    expandedLargeGroups.Remove(id);
                    collapsedSources.Add(id);
                }
                RememberFolds();
                ShowDetails(key);
            }, "ToggleSourceInstances");
            upper = (RectTransform)button.transform;
            name = (collapsed ? "› " : "▼ ") + name;
        }
        AddSourceColumns(upper, group.Icon, name, SourceRecipe(group));

        string theory = SourceTheory(group, key);
        var estimates = Rect("SourceTheory", band, Vector2.zero, new Vector2(0.52f, 0.47f));
        MakeNativeButton(estimates, Color.clear, () => UpdateSourceReading(key, group, true), "ExplainSource");
        var value = FitText(Label(estimates, Tr("› 理论 ", "› Theory ") + theory, BodyTextSize - 1), MinimumTextSize);
        value.margin = new Vector4(8, 0, 1, 0);
        var readings = Rect("SourceActual", band, new Vector2(0.52f, 0), new Vector2(1, 0.47f));
        Transform labelParent = readings;
        bool timeline = group.Comparison?.HasTimeline == true;
        if (timeline)
        {
            var button = MakeNativeButton(readings, Blend(RowColor, UtilitySectionColor, 0.09f),
                () => OpenSourceTimeline(key, group), "SourceTimeline");
            labelParent = button.transform;
        }
        var label = FitText(Label(labelParent, "", BodyTextSize - 1, TextAlignmentOptions.Right,
            timeline ? UtilitySectionColor : SecondaryColor), MinimumTextSize);
        label.margin = new Vector4(3, 0, 5, 0);
        sourceReadings.Add(group.Id, (group, label, timeline));
        UpdateSourceReading(key, group);
    }

    private void RefreshSourceReadings()
    {
        if (world == null || openedSource != null || sourceReadings.Count == 0 || selected is not ResourceKey key)
            return;
        int slot = PlannerSession.Measurements.CompletedSlots;
        if (sourceReadingSlot == slot)
            return;
        sourceReadingSlot = slot;
        foreach (var reading in sourceReadings.Values)
            UpdateSourceReading(key, reading.Group);
    }

    private void UpdateSourceReading(ResourceKey key, SourceGroup group, bool explain = false)
    {
        var widgets = sourceReadings[group.Id];
        var produced = group.Comparison?.Measured(true) ?? default;
        var consumed = group.Comparison?.Measured(false) ?? default;
        bool estimated = produced.Estimated || consumed.Estimated;
        string measured = WithUnit((estimated ? "≈" : "") + CompactFlows(produced.Amount, consumed.Amount), key);
        string actual = Tr("该周期实测 ", "Cycle actual ") + measured;
        bool hasActual = group.Comparison?.HasMeasurements == true;
        var history = world.SourceHistory?.Value;
        var made = history?.Read(new SourceHistoryKey(key, group.Id, true)) ?? default;
        var used = history?.Read(new SourceHistoryKey(key, group.Id, false)) ?? default;
        string historical = made.Rate.HasValue || used.Rate.HasValue
            ? Tr("长期 ", "Long-run ") + WithUnit((made.Estimated || used.Estimated ? "≈" : "") + CompactFlows(made.Rate, used.Rate), key)
            : CompactSettlement(DailyMeasurement.Latest(made.Last, used.Last));
        string line = historical.Length > 0 ? historical : hasActual ? actual : "";
        widgets.Amount.text = line + (widgets.Timeline ? "  ›" : "");
        if (!explain) return;
        var summary = new List<string> { group.Name, Tr("理论 ", "Theory ") + SourceTheory(group, key) };
        var longRun = new[]
        {
            SourceEvidence(key, made, Tr("产出", "Output")),
            SourceEvidence(key, used, Tr("消耗", "Input"))
        }.Where(value => value.Length > 0).ToArray();
        summary.AddRange(longRun);
        if (hasActual)
        {
            string period = MeasurementCaption();
            summary.Add(period);
            summary.Add(actual);
            if (produced.Partial || consumed.Partial)
                summary.Add(PartialCycleNote);
            if (estimated)
                summary.Add(EstimatedMeasurementNote(key));
        }
        string audit = InputAuditEvidence(key, group.Id);
        if (audit.Length > 0)
            summary.Add(audit);
        summary.AddRange(SourceConditions(key, group));
        Explain(group.Name, string.Join("\n", summary));
    }

    private string InputAuditEvidence(ResourceKey resource, string prefab, int instance = KPrefabID.InvalidInstanceID)
    {
        return string.Join("\n", world.Records.InputAudits.Where(audit => audit.Instance == instance &&
            audit.Prefab.ToString() == prefab &&
            (audit.Debits.ContainsKey(resource) || audit.Configured.ToString() == resource.Id))
            .Take(4).Select(audit =>
            {
                string unit = audit.Kilograms ? "kg" : Tr("原生单位", "native units");
                string amount = Number(audit.Counter.Value.Amount) + " " + unit;
                string debit = Number(audit.Debited) + " " + unit;
                string grouped = GameText.Label(audit.Configured.ToString());
                string difference = audit.Aligned
                    ? Tr($" · 差 {Number(audit.Debited - audit.Counter.Value.Amount, withSign: true)} {unit}",
                        $" · Δ {Number(audit.Debited - audit.Counter.Value.Amount, withSign: true)} {unit}")
                    : Tr(" · 观测范围不同", " · different coverage");
                string breakdown = string.Join(" / ", audit.Debits.Where(item => item.Value > 0)
                    .OrderByDescending(item => item.Value).Take(4)
                    .Select(item => $"{GameText.Label(item.Key.Id)} {Number(item.Value)} {unit}"));
                return Tr($"{grouped} · 原生累计 {amount} · 库存实扣 {debit}",
                    $"{grouped} · native counter {amount} · stock debits {debit}") + difference +
                    (breakdown.Length > 0 ? "\n" + breakdown : "");
            }));
    }

    private static string CompactSettlement(SettlementTime? last) => last is { } stamp
        ? Tr($"末次 第 {stamp.Cycle + 1} 周期", $"Last cycle {stamp.Cycle + 1}") : "";

    private static string SourceEvidence(ResourceKey resource, SourceReading reading, string direction)
    {
        if (!reading.HasEvidence)
            return "";
        string last = CompactSettlement(reading.Last);
        if (reading.Last is { HasTime: true } stamp)
            last += Tr($" · {Number(stamp.Seconds)} 秒", $" · {Number(stamp.Seconds)} s");
        string rate = reading.Rate is double amount
            ? Tr("长期实测 ", "Long-run actual ") + (reading.Estimated ? "≈" : "") + CompactNumber(amount) + " " + UnitSymbol(resource.Unit) + Tr("/周期", "/cycle")
            : "";
        string coverage = reading.ExpectedHarvesters > 0
            ? reading.Intervals > 0
                ? Tr($"完整收获间隔 {reading.Intervals} · 已计作物 {reading.Harvesters}/{reading.ExpectedHarvesters}",
                    $"{reading.Intervals} complete harvest intervals · {reading.Harvesters}/{reading.ExpectedHarvesters} plants")
                : Tr("等待完整收获间隔", "Waiting for a complete harvest interval")
            : reading.Slots > 0
                ? Tr($"观测 {Number((double)reading.Slots / CycleMeasurements.SamplesPerCycle)} 周期",
                    $"Observed {Number((double)reading.Slots / CycleMeasurements.SamplesPerCycle)} cycles")
                : "";
        return string.Join(" · ", new[] { direction, rate, coverage, last }.Where(value => value.Length > 0));
    }

    private static string WithUnit(string flow, ResourceKey key) =>
        flow.Length > 0 && (char.IsDigit(flow[0]) || flow[0] is '+' or '-' or '−' or '≈')
            ? flow + "\u00a0" + UnitSymbol(key.Unit) : flow;

    private static string SourceRecipe(SourceGroup group)
    {
        var recipes = group.Entries.Select(entry => entry.Key.Recipe).Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        string description = recipes.Length == 1 ? recipes[0] : recipes.Length > 1 ?
            Tr($"{recipes.Length} 项配方／工况", $"{recipes.Length} recipes / modes") : "";
        if (description.Length > 0)
            return description;
        if (group.HasRecipes)
            return Tr("配方可设", "Configurable");
        if (group.Entries.Any(entry => (entry.Key.Basis & PlanBasis.Recipe) != 0))
            return Tr("固定配方", "Fixed recipe");
        return group.HasOptions ? Tr("备选工况", "Conditional") : "—";
    }

    private static string SourceIdentity(FlowSource source) =>
        source.PrefabId.Length > 0 ? source.PrefabId : source.Id;

    private static string SourceGroupName(FlowSource source)
    {
        if (source.PrefabId.Length == 0)
            return source.Name;
        var name = PrefabName(new Tag(source.PrefabId));
        return name == source.PrefabId ? source.Name : name;
    }

    private Dictionary<string, SourceGroup> GroupSources(ResourceKey key, ResourceRow row, string only = null,
        bool includeFabricators = false, bool includeHistory = false)
    {
        var groups = new Dictionary<string, SourceGroup>(StringComparer.Ordinal);
        foreach (var entry in row.Sources)
        {
            var source = entry.Key;
            string id = SourceIdentity(source);
            if (only != null && id != only)
                continue;
            if (!groups.TryGetValue(id, out var group))
            {
                group = new SourceGroup(id, SourceGroupName(source), source.PrefabId);
                groups.Add(id, group);
            }
            group.Entries.Add(entry);
            if (source.Option.Length == 0)
                group.Theory.Add(entry.Value.Produced, entry.Value.Consumed);
            else
                group.HasOptions = true;
        }

        if (world.Comparisons.TryGetValue(key, out var comparisons))
        {
            foreach (var entry in comparisons)
            {
                string id = entry.Key.ToString();
                if (only != null && id != only)
                    continue;
                if (!groups.TryGetValue(id, out var group))
                {
                    if (!entry.Value.HasMeasurements)
                        continue;
                    group = new SourceGroup(id, PrefabName(entry.Key), id);
                    groups.Add(id, group);
                }
                group.Comparison = entry.Value;
            }
        }
        if (includeFabricators && world.FabricatorSources.TryGetValue(key, out var fabricators))
        {
            foreach (string id in fabricators)
            {
                if (!groups.TryGetValue(id, out var group))
                {
                    group = new SourceGroup(id, PrefabName(new Tag(id)), id);
                    groups.Add(id, group);
                }
                group.HasRecipes = true;
            }
        }
        if ((includeFabricators || includeHistory) && world.SourceHistory?.Value is { } history)
            foreach (string id in history.Prefabs(key))
                if ((only == null || id == only) && !groups.ContainsKey(id))
                    groups.Add(id, new SourceGroup(id, PrefabName(new Tag(id)), id));
        return groups;
    }

    private void AddSourceColumns(RectTransform row, string icon, string name, string caption)
    {
        const float nameEnd = 0.55f;
        var cell = Rect("SourceName", row, Vector2.zero, new Vector2(nameEnd, 1));
        FitText(Label(WithIcon(cell, icon, compactUi ? 12 : 16), name, BodyTextSize), MinimumTextSize);
        AddValue(row, nameEnd, 1, caption, SecondaryColor);
    }

    private static string SourceTheory(SourceGroup group, ResourceKey key)
    {
        var theory = group.Theory;
        bool hasTheory = theory.Produced > 0 || theory.Consumed > 0;
        string known = hasTheory ? WithUnit(CompactFlows(theory.Produced, theory.Consumed), key) : "";
        double turnover = group.Entries.Where(entry => (entry.Key.Basis & PlanBasis.NaturalTurnover) != 0)
            .Sum(entry => entry.Value.Produced);
        double harvest = group.Entries.Where(entry => entry.Key.Option.Length > 0 && (entry.Key.Basis & PlanBasis.TimedHarvest) != 0)
            .Sum(entry => entry.Value.Produced);
        string[] values = { known,
            turnover > 0 ? Tr("换代备选 ", "Turnover estimate ") + WithUnit(CompactFlows(turnover, null), key) : "",
            harvest > 0 ? Tr("收获备选 ", "Harvest estimate ") + WithUnit(CompactFlows(harvest, null), key) : "",
            group.Entries.Any(entry => entry.Value.NeedsFormula(true) || entry.Value.NeedsFormula(false)) ? Tr("缺计算公式", "Formula missing") : "" };
        string amounts = string.Join(" · ", values.Where(value => value.Length > 0));
        if (amounts.Length > 0)
            return amounts;
        var option = group.Entries.FirstOrDefault(entry => entry.Key.Option.Length > 0 &&
            (entry.Value.Produced > 0 || entry.Value.Consumed > 0));
        return option.Value != null ? ((option.Key.Basis & PlanBasis.UnfundedCapacity) != 0 ? Tr("补足供料可增 ", "Additional with feed ") : Tr("备选 ", "Conditional ")) +
            WithUnit(CompactFlows(option.Value.Produced, option.Value.Consumed), key) + PerUseSuffix(option.Key.Basis) : "—";
    }

    private static string CompactFlows(double? produced, double? consumed)
    {
        if (produced > 0 && consumed > 0)
            return "+" + TableValue(produced) + " / −" + TableValue(consumed);
        if (produced > 0)
            return "+" + TableValue(produced);
        if (consumed > 0)
            return "−" + TableValue(consumed);
        return produced.HasValue || consumed.HasValue ? "0" : "—";
    }

    private static string CompactNumber(double amount) => amount is > 0 and < 0.0005 ? "<0.001" : Number(amount);

    private void SetSourceHeading(string title, bool back)
    {
        bool locate = back && sourceInstance != null && sourceInstance.GetComponent<KSelectable>() != null;
        bool showBack = back || tableNarrow && compactDetailOpen;
        detailTitle.text = title;
        detailTitle.margin = new Vector4(showBack ? InspectorBackWidth + 5 : 7, 0, locate ? LocateButtonWidth + 4 : 5, 0);
        Caption(detailBack).text = back ? Tr("‹ 来源", "‹ Sources") : Tr("‹ 明细表", "‹ Ledger");
        detailBack.gameObject.SetActive(showBack);
        detailLocate.gameObject.SetActive(locate);
        inspectorTabs.gameObject.SetActive(!back && selected.HasValue);
        foreach (var (section, button) in inspectorButtons)
            SelectTab(button, section == inspectorSection);
        ((RectTransform)details.parent.parent).offsetMax = new Vector2(0, -FilterHeight * (back ? 1 : 2));
    }

    private void OpenSourceTimeline(ResourceKey key, SourceGroup group)
    {
        if (world.Records.ActualCycle == null || group.Comparison?.HasTimeline != true)
            return;
        sourceListOffset = details.anchoredPosition;
        inspectorSection = InspectorSection.Sources;
        openedSource = group.Id;
        sourceInstance = null;
        timelineTitle = group.Name;
        timelineCycle = world.Records.ActualCycle;
        timelineAudit = InputAuditEvidence(key, group.Id);
        timelineComparison = new BuildingComparison
        {
            ProducedMeasurement = group.Comparison.ProducedMeasurement,
            ConsumedMeasurement = group.Comparison.ConsumedMeasurement,
            ActualProduced = group.Comparison.ActualProduced,
            ActualConsumed = group.Comparison.ActualConsumed
        };
        showIndividualSlots = false;
        timelineSegment = 0;
        ShowSourceLevel(Vector2.zero);
    }

    private void OpenSourceInstance(string id, GameObject entity)
    {
        sourceListOffset = details.anchoredPosition;
        inspectorSection = InspectorSection.Sources;
        openedSource = id;
        sourceInstance = entity;
        timelineCycle = null;
        ResetBatchEditor();
        ShowSourceLevel(Vector2.zero);
    }

    private void ShowSourceLevel(Vector2 position)
    {
        details.GetComponentInParent<KScrollRect>(true).StopMovement();
        ShowDetails(selected);
        details.anchoredPosition = position;
    }

    private void CloseSource()
    {
        Vector2 position = sourceListOffset;
        ResetSourceSelection();
        ShowSourceLevel(position);
    }

    private void ResetSourceSelection()
    {
        openedSource = null;
        sourceInstance = null;
        timelineCycle = null;
        timelineComparison = null;
        timelineTitle = null;
        ResetBatchEditor();
    }

    private Dictionary<string, GameObject[]> SourceInstances(IEnumerable<string> ids)
    {
        var instances = ids.ToDictionary(id => id, _ => new HashSet<GameObject>(), StringComparer.Ordinal);
        foreach (var row in world.Resources.Values)
        {
            foreach (var source in row.Sources.Keys)
                if (source.Entity != null && instances.TryGetValue(SourceIdentity(source), out var members))
                    members.Add(source.Entity);
        }
        foreach (var building in Components.BuildingCompletes.WorldItemsEnumerate(world.Id, false))
        {
            if (building != null && instances.TryGetValue(building.gameObject.PrefabID().ToString(), out var members))
                members.Add(building.gameObject);
        }
        return instances.ToDictionary(pair => pair.Key, pair => pair.Value.OrderBy(entity => Grid.PosToCell(entity))
            .ThenBy(entity => entity.GetInstanceID()).ToArray(), StringComparer.Ordinal);
    }

    private void ShowSourceInstance(GameObject entity, bool restoreBatchFocus)
    {
        AddInstanceStatus(details, entity);
        if (world.NaturalDeathIn.TryGetValue(entity, out double deathIn))
            AddMessage(details, Tr("距自然死亡 ", "Time to natural death ") + Cycles(deathIn), SecondaryColor);
        ShowHarvestTiming(details, entity);
        AddInspectorFlows(details, ReadInstanceFlows(entity).ToArray(), material: false);
        ShowBatchPlans(entity, restoreBatchFocus);
    }

    private static string[] SourceConditions(ResourceKey key, SourceGroup group)
    {
        return group.Entries.GroupBy(entry => (entry.Key.Recipe, entry.Key.Option, entry.Key.Basis, entry.Key.Detail,
                Dose: IsPerUse(entry.Key.Basis) ? (entry.Value.Produced, entry.Value.Consumed) : default))
            .OrderBy(entries => entries.Key.Option.Length > 0)
            .Select(entries =>
            {
                var (recipe, option, basis, detail, dose) = entries.Key;
                double produced = IsPerUse(basis) ? dose.Produced : entries.Sum(entry => entry.Value.Produced);
                double consumed = IsPerUse(basis) ? dose.Consumed : entries.Sum(entry => entry.Value.Consumed);
                string flow = DescribeAmounts(key, produced, consumed, basis,
                    entries.Any(entry => entry.Value.NeedsFormula(true)), entries.Any(entry => entry.Value.NeedsFormula(false)));
                return string.Join(" · ", new[] { FlowContext(recipe, basis, option), flow, detail }.Where(line => line.Length > 0));
            }).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string DescribeAmounts(ResourceKey key, double produced, double consumed, PlanBasis basis,
        bool missingOutput = false, bool missingInput = false)
    {
        return DirectionalText(Format(produced, missingOutput), Format(consumed, missingInput));

        string Format(double amount, bool missing)
        {
            string known = amount > 0 ? DescribeQuantity(key, amount, basis) : "";
            return missing ? (known.Length > 0 ? known + " · " : "") + Tr("缺计算公式", "Formula missing") : known;
        }
    }

    private static bool IsPerUse(PlanBasis basis) => (basis & (PlanBasis.PerBatch | PlanBasis.PerMeal | PlanBasis.PerUse | PlanBasis.PerHarvest)) != 0;

    private static string PerUseSuffix(PlanBasis basis) => (basis & PlanBasis.PerBatch) != 0 ? Tr("/批", "/batch") :
        (basis & PlanBasis.PerMeal) != 0 ? Tr("/餐", "/meal") :
        (basis & PlanBasis.PerHarvest) != 0 ? Tr("/次收获", "/harvest") :
        (basis & PlanBasis.PerUse) != 0 ? Tr("/次", "/use") : "";

    private static string DescribeQuantity(ResourceKey key, double amount, PlanBasis basis) => IsPerUse(basis)
        ? WithUnit(TableValue(amount), key) + PerUseSuffix(basis) : ComparisonAmount(key.Unit, amount);

    private static string FlowContext(string recipe, PlanBasis basis, string condition) =>
        string.Join(" · ", new[] { recipe, DescribeBasis(basis), condition }.Where(note => note.Length > 0).Distinct());
}
