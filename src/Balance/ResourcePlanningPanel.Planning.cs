using System;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private ResourceKey? planKey;
    private int planDays = 80, planPercent = 100, recoveryPercent, ventPercent = 100;
    private enum PlanMode { Current, Stock, Sustain }
    private PlanMode mode = PlanMode.Sustain;
    private bool dispatchExpanded;

    private void ResetPlan(ResourceKey? key)
    {
        planKey = key;
        planPercent = ventPercent = 100;
        recoveryPercent = 0;
        dispatchExpanded = false;
        mode = PlanMode.Sustain;
        tracePath.Clear();
    }

    private void OpenPlan(ResourceKey key)
    {
        ResetPlan(key);
        lastPage = -1;
        opWorld = worldId;
        OpenOperations(2);
    }

    private void ShowPlan()
    {
        var key = planKey ?? selected ?? ResourceKey.Defaults[0];
        // A catalog-only preview can disappear from measured rows after refresh.
        if (!world.Resources.ContainsKey(key)) world.IncludeTrackedResource(key);
        planKey = key;
        var study = mode == PlanMode.Current ? null : world.Study(key, planDays, planPercent, mode == PlanMode.Stock ? recoveryPercent : 0);
        var choose = MakeButton(opLeft, Tr("换资源  ·  ", "Choose  ·  ") + UnitName(key) + "  ›", () => { }, 0);
        choose.name = "ChooseTarget";
        choose.onClick += () => OpenPopup(choose, resources.OrderByDescending(IsTracked)
            .Select(k => (UnitName(k), (System.Action)(() => OpenPlan(k)), key == k)));
        var buttons = DetailRow(opLeft, "PlanModes", ButtonHeight + 8, ToolbarColor);
        void Mode(PlanMode value, string name, float from, float to) =>
            QuickButton(buttons, "Mode" + value, name, from, to, () =>
            {
                mode = value;
                dispatchExpanded = false;
                tracePath.Clear();
                lastPage = -1;
                RenderOperations();
            }, value == mode ? HeaderColor : ButtonColor);
        Mode(PlanMode.Current, Tr("保持现状", "Current"), 0, 0.33f);
        Mode(PlanMode.Stock, Tr("动用储备", "Reserves"), 0.335f, 0.665f);
        Mode(PlanMode.Sustain, Tr("持续生产", "Sustain"), 0.67f, 1);
        if (mode == PlanMode.Current)
        {
            CurrentSupply(key);
            return;
        }
        var row = world.Resources[key];
        if (!study.TooLarge && (study.TrialTarget || row.TheoryConsumed > 0) &&
            (key != ResourceKey.FoodEnergy || world.CrewCalories > 0))
        {
            string adjust = key == ResourceKey.FoodEnergy ? Tr("口粮需求", "Crew meals") :
                study.TrialTarget ? Tr("目标产量", "Target output") : Tr("需求量", "Demand");
            var demand = MakeButton(opLeft, adjust + $"  {planPercent}%  ▼", () => { }, 0);
            demand.name = "DemandPercent";
            demand.onClick += () => OpenPopup(demand, new[] { 50, 100, 125, 150 }.Select(n =>
                ($"{n}%", (System.Action)(() => { planPercent = n; RenderOperations(); }), n == planPercent)));
        }
        if (study.Complete)
        {
            var horizon = MakeButton(opLeft, Tr($"预计运行  {planDays} 周期  ▼", $"Run for {planDays} cycles  ▼"), () => { }, 0);
            horizon.name = "BudgetHorizon";
            horizon.onClick += () => OpenPopup(horizon, new[] { 16, 80, 160 }.Select(n =>
                (Tr($"{n} 周期", $"{n} cycles"), (System.Action)(() => { planDays = n; RenderOperations(); }), n == planDays)));
            bool hasField = world.AmbientGasStock != null && study.Materials.Any(k => world.AmbientGasStock.TryGetValue(k, out double mass) && mass > 0);
            if (hasField)
                MakeButton(opLeft, mode == PlanMode.Stock ? Tr($"假设取用环境资源  {recoveryPercent}%  ›", $"Reclaim {recoveryPercent}%  ›") : Tr("试用环境储备  ›", "Try reclaiming stock  ›"), () =>
                {
                    if (mode != PlanMode.Stock) recoveryPercent = 0;
                    mode = PlanMode.Stock;
                    recoveryPercent = (recoveryPercent + 25) % 125;
                    RenderOperations();
                }, 0).name = "RecoverTiles";
        }
        if (key == ResourceKey.Electricity)
        {
            Fact(opLeft, Tr("电池储能", "Stored charge"), Brief(key, world.Stocks.Read(key).Now), key.Id);
            if (study.Complete)
            {
                if (study.ReplacedLoad > 0) Fact(opLeft, Tr("改按方案调度的负载", "Load rescheduled"), Rate(key, study.ReplacedLoad));
                AddMessage(opLeft, Tr("按全星合计，未分电网。排除调试电源。方案内设备按工时计自耗，其余负载按需求比例。",
                    "World total, no circuits or debug supply. Chain loads follow dispatch, other loads scale with demand."), SecondaryColor);
            }
        }
        if (mode == PlanMode.Stock && study.Complete) StockPlan(study);
        else
        {
            SupplySummary(opLeft, study);
            if (study.Complete) SupplyEvidence(opRight, study);
            else KnownRates(key, study, row);
        }
        MakeButton(opLeft, Tr("看来源和设备  ›", "Sources and machines  ›"),
            () => InspectResource(key, InspectorSection.Sources), 0).name = "PlanSources";
        if (mode == PlanMode.Sustain && study.Complete) ShowVents(study);
    }

    private void ShowJournal()
    {
        var days = PlannerSession.Current.Journal.Days;
        var day = days.FirstOrDefault(d => d.Number == journalDay) ?? days.FirstOrDefault();
        DetailSection(opLeft, Tr("全殖民地 · 入夜结算", "Colony · night report"), HeaderColor);
        if (day == null)
            AddMessage(opLeft, Tr("游戏结算第一份日报后，这里就会显示。", "Available after the first game report."), SecondaryColor);
        else
        {
            var choose = MakeButton(opLeft, Tr($"第 {day.Number} 份日报  ·  换日期  ›", $"Report {day.Number}  ·  select day  ›"), () => { }, 0);
            choose.name = "ChooseDay";
            choose.onClick += () => OpenPopup(choose, days.Select(d => (Tr($"第 {d.Number} 周期", $"Cycle {d.Number}"),
                (System.Action)(() => { journalDay = d.Number; RenderOperations(); }), d == day)));
            void Pair(string id, string name, double? plus, double? minus, string unit, double? loss = 0)
            {
                Fact(opLeft, name, TableValue(plus - minus - loss, true) + " " + unit, id,
                    Tr("产出 ", "Made ") + TableValue(plus) + Tr("  ·  消耗 ", "  ·  used ") + TableValue(minus));
            }
            Pair("Oxygen", Tr("氧气结余", "Oxygen"), day.OxygenMade, day.OxygenUsed, "kg");
            Pair(ResourceKey.FoodEnergy.Id, Tr("食物结余", "Food"), day.FoodMade, day.FoodUsed, "kcal");
            Pair(ResourceKey.Electricity.Id, Tr("电力结余", "Energy"), day.Generated, day.Used, "kJ", day.Wasted);
            Fact(opLeft, Tr("已扣除浪费", "Waste deducted"), TableValue(day.Wasted) + " kJ");
            DetailSection(opLeft, Tr("食物明细", "Food details"), HeaderColor, ResourceKey.FoodEnergy.Id);
            var native = ReportManager.Instance.reports.FirstOrDefault(d => d.day == day.Number);
            if (native != null)
                foreach (var e in native.reportEntries.Where(e => e.reportType == ReportManager.ReportType.CaloriesCreated))
                {
                    var notes = new System.Collections.Generic.List<ReportManager.ReportEntry.Note>();
                    e.CollectNotes(notes);
                    foreach (var n in notes.OrderByDescending(n => Math.Abs(n.value)))
                        Fact(opLeft, GameText.Plain(n.note), TableValue(n.value / 1000d, true) + " kcal");
                }
        }
        ShowLocalFood(opRight, day?.Number);
    }

    private void ShowLocalFood(UnityEngine.RectTransform side, int? selectedDay)
    {
        var cycle = selectedDay.HasValue ? world.Records.Days.FirstOrDefault(c => c.Cycle == selectedDay.Value - 1) : world.Records.ActualCycle;
        if (cycle == null)
        {
            AddMessage(side, Tr("本星没有这一天的食物记录。", "No local record for this day."), SecondaryColor);
            return;
        }
        DetailSection(side, Tr($"{world.Name} · 第 {cycle.Cycle + 1} 周期食物记录 · 周期起点", $"{world.Name} · cycle {cycle.Cycle + 1} food"), TableSectionColor);
        var map = GameRecipes.MeasurementMapper();
        var foods = cycle.Observations.Where(p => p.Key.WorldId == worldId && p.Value.Amount > 0 && !p.Value.Estimated)
            .Select(p => (p.Key.Flow, Item: map(p.Key), p.Value.Amount)).Where(p => p.Item.Resource.Unit == FlowUnit.Kilocalories)
            .GroupBy(p => p.Flow switch
            {
                MeasuredFlow.Harvest => Tr("收获", "Harvest"),
                MeasuredFlow.CritterDrop => Tr("动物掉落", "Critter drops"),
                MeasuredFlow.CrewMeal => Tr("进食", "Meals"),
                MeasuredFlow.SpoilageInput => Tr("腐烂", "Rot"),
                MeasuredFlow.FabricatedInput or MeasuredFlow.FabricatedOutput => Tr("加工增减", "Cooking"),
                _ => Tr("其他转化", "Other changes")
            });
        foreach (var group in foods)
        {
            double value = group.Sum(p => p.Amount * p.Item.Scale * (p.Item.Output ? 1 : -1));
            Fact(side, group.Key, TableValue(value, true) + " kcal");
        }
        var delta = world.Records.NativeInventory.Value.Read(ResourceKey.FoodEnergy, cycle.Cycle).Change;
        if (delta.HasValue) Fact(side, Tr("可用库存变化", "Stock change"), TableValue(delta, true) + " kcal");
        AddMessage(side, Tr("库存变化与左侧日报的范围、结算时间不同。", "Local cycles start at dawn. The colony report closes at night."), SecondaryColor);
        if (IsTracked(ResourceKey.FoodEnergy))
            MakeButton(side, Tr("看食物来源  ›", "Food sources  ›"), () => InspectResource(ResourceKey.FoodEnergy, InspectorSection.Sources), 0);
    }
}
