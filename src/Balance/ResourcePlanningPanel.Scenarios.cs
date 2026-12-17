using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private readonly List<ResourceKey> tracePath = new();

    private void OpenCurrent(ResourceKey key)
    {
        ResetPlan(key);
        mode = PlanMode.Current;
        lastPage = -1;
        opWorld = worldId;
        OpenOperations(2);
    }
    private void KnownRates(ResourceKey key, SupplyStudy study, ResourceRow row)
    {
        DetailSection(opRight, Tr("已知产耗 · 本次假设", "Known rates · scenario"), HeaderColor);
        double? demand = row.TheoryConsumed.HasValue && !study.TooLarge && !study.TrialTarget
            ? study.Demand : row.TheoryConsumed;
        if (key == ResourceKey.FoodEnergy)
        {
            Fact(opRight, Tr("复制人口粮", "Crew meals"), Rate(key, world.CrewCalories * planPercent / 100), key.Id);
            Fact(opRight, Tr("其他已知消耗", "Other uses"), Rate(key, Math.Max(0, row.Totals.Consumed - world.CrewCalories)), key.Id);
            AddMessage(opRight, Tr("只调整进食，不缩放加工用料。已知配方可能漏算收获和掉落。",
                "Only meals scale. Known recipes may omit harvests and drops."), SecondaryColor);
        }
        if (row.TheoryProduced > 0) Fact(opRight, Tr("预计产出", "Planned output"), Rate(key, row.TheoryProduced.Value), key.Id);
        if (demand > 0) Fact(opRight, Tr("预计消耗", "Planned use"), Rate(key, demand.Value), key.Id);
        var stock = world.Stocks.Read(key);
        var trend = world.Trend(key);
        if (trend.StockDays >= 3 || trend.Reliable) AddMessage(opRight, trend.Label + " · " + TrendAmount(key, trend), SecondaryColor);
        if (stock.Battery || stock.InCells || study.TooLarge || study.TrialTarget) return;
        if (row.TheoryProduced is double produced && demand is double required && stock.Now is double available)
        {
            double loss = required - produced;
            if (loss > ResourceRow.NetTolerance && required > 0)
            {
                double span = available / loss;
                if (trend.State == TrendState.Growing || trend.Conflict)
                    AddMessage(opRight, Tr("库存趋势与估算不一致，暂不预测耗尽日期。", "Stock trend conflicts with this estimate. No exhaustion forecast."), SecondaryColor);
                else Fact(opRight, Tr("按此假设还够", "At this rate"), Tr($"{SupplyWindow.Time(span)} 周期", $"{SupplyWindow.Time(span)} cycles"));
            }
            else if (required > 0) AddMessage(opRight, Tr("按已知产耗没有净缺口。", "No gap in known rates."), SecondaryColor);
        }
    }

    private void StockPlan(SupplyStudy study)
    {
        var key = study.Target;
        DetailSection(opLeft, Tr("动用储备 · 不持续补料", "Reserves · no imports"), HeaderColor);
        Fact(opLeft, Tr("目标", "Target"), Rate(key, study.Demand), key.Id);
        Fact(opLeft, Tr("理论上限", "Model ceiling"), StockSpan(study));
        if (study.Depleted.Count > 0)
            AddMessage(opLeft, Tr("限制续航的库存 · ", "Binding stock · ") + MaterialList(study.Depleted), FeedColor);
        if (study.MissingStock.Count > 0)
            AddMessage(opLeft, Tr("缺少库存数据 · ", "Unknown inventory · ") + MaterialList(study.MissingStock), SecondaryColor);
        if (study.HasCycle || study.Uncertain || study.Unmodeled.Count > 0)
            AddMessage(opLeft, Tr("存在循环或未覆盖来源，尚未验证启动和连续运行。", "Cycles or partial coverage. Startup and continuity are unverified."), FeedColor);
        AddMessage(opLeft, Tr("库存优先给当前目标。未模拟运输、分网、间歇停机或其他用户抢料。环境取用需自行接入。",
            "Target gets priority. Ignores delivery, circuits, interruptions and competing users. Reclaimed fluids need a connection."), SecondaryColor);
        DetailSection(opRight, Tr("预计净动用量 · 整段合计", "Total stock drawn"), HeaderColor);
        foreach (var (k, value) in study.UsedStock.OrderBy(x => GameText.Label(x.Key.Id)))
        {
            Fact(opRight, GameText.Label(k.Id), Brief(k, value), k.Id);
            if (study.FromTiles.TryGetValue(k, out var cap))
            {
                double taken = Math.Min(cap, Math.Max(0, value - (study.Reserve(k).GetValueOrDefault() - cap)));
                Fact(opRight, Tr("其中假设取用 · ", "Reclaimed · ") + GameText.Label(k.Id), Brief(k, taken), k.Id);
            }
        }
        if (study.UsedStock.Count == 0)
            AddMessage(opRight, study.Runway > 0 ? Tr("本方案无需净动用库存。", "No net draw.") :
                Tr("当前约束下无法覆盖一个有效时段。", "No feasible duration under these constraints."), SecondaryColor);
        if (study.FromTiles.Count > 0)
            AddMessage(opRight, Tr("假设取用上限仅一次，优先使用现有库存。", "One-time reclaim ceiling. Existing stock is used first."), SecondaryColor);
        if (study.StockLoad > 0) Fact(opRight, Tr("设备总用电", "Total machine load"), Brief(ResourceKey.Electricity, study.StockLoad), ResourceKey.Electricity.Id);
        foreach (var group in study.StockDispatch.GroupBy(p => (p.Key.Source.Name, p.Key.Source.PrefabId)))
        {
            double seconds = group.Sum(p => p.Value) * PlanningMath.SecondsPerCycle;
            Fact(opRight, group.Key.Name, Tr($"等效 {seconds:0.#} 秒", $"{seconds:0.#} s equiv."), group.Key.PrefabId);
        }
    }

    private void CurrentSupply(ResourceKey root)
    {
        if (tracePath.Count == 0 || tracePath[0] != root) { tracePath.Clear(); tracePath.Add(root); }
        var key = tracePath[tracePath.Count - 1];
        if (tracePath.Count > 1)
        {
            MakeButton(opLeft, "‹   " + GameText.Label(tracePath[tracePath.Count - 2].Id), () =>
            {
                tracePath.RemoveAt(tracePath.Count - 1);
                lastPage = -1;
                RenderOperations();
            }, 0).name = "TraceBack";
            AddMessage(opLeft, string.Join("  ›  ", tracePath.Select(x => GameText.Label(x.Id))), SecondaryColor);
        }
        var trend = world.Trend(key);
        var f = world.Stocks.Read(key);
        DetailSection(opLeft, GameText.Label(key.Id) + " · " + trend.Label, HeaderColor, key.Id);
        Fact(opLeft, StockLabel(f), Brief(key, f.Now), key.Id);
        if (trend.Reliable)
        {
            Fact(opLeft, Tr("实际平均产出", "Mean production"), Rate(key, trend.Production), key.Id);
            Fact(opLeft, Tr("实际平均消耗", "Mean usage"), Rate(key, trend.Demand), key.Id);
            Fact(opLeft, Tr("平均净额", "Mean balance"), Rate(key, trend.Net), key.Id);
        }
        else AddMessage(opLeft, Tr("完整记录不足，暂不推算净消耗。", "Insufficient complete cycles for a rate."), SecondaryColor);
        string notes = TrendNote(key, trend);
        if (notes.Length > 0) AddMessage(opLeft, notes, SecondaryColor);
        if (f.Cycles >= 3 && f.Mean < -ResourceRow.NetTolerance && f.Now > 0 && !f.InCells && !f.Battery &&
            !trend.Conflict && !trend.Intermittent && trend.State == TrendState.Declining)
        {
            double days = f.Now.Value / -f.Mean.Value;
            Fact(opLeft, Tr("若库存降速不变", "If drawdown persists"), Tr($"{SupplyWindow.Time(days)} 周期", $"{SupplyWindow.Time(days)} cycles"));
        }
        if (MaterialWindow(key, f, trend) is { } timing)
            AddMessage(opLeft, timing.Timing() + "\n" + SupplyBasis(timing), timing.CheckSoon ? FeedColor : SecondaryColor);
        else if (trend.Intermittent && trend.Cover.HasValue && !f.InCells && !f.Battery)
            Fact(opLeft, Tr("若停止补给", "Without replenishment"), Tr($"约 {SupplyWindow.Time(trend.Cover.Value)} 期", $"~{SupplyWindow.Time(trend.Cover.Value)} cycles"));
        if (trend.ReasonToCheckBuffer && !f.InCells && !f.Battery)
        {
            double amount = Math.Max(0, (trend.Longest - trend.Since) * trend.Demand - f.Now.GetValueOrDefault());
            Fact(opLeft, Tr("若再遇最长间隔 · 差额", "Longest gap · shortfall"), Brief(key, amount), key.Id);
            AddMessage(opLeft, Tr("按平均消耗且无其他补给估算。请另查机内量与在途物资。", "Mean usage without replenishment. Check local and in-transit stock."), SecondaryColor);
        }
        if (root == ResourceKey.Defaults[2] && world.Electrolyzers.Any(site => site != null))
        {
            var check = CheckOxygen(false);
            if (check.focus != null) LocateAction(opLeft, check);
            MakeButton(opLeft, Tr("查看制氧管线  ›", "Oxygen network  ›"), () => OpenOperations(0), 0);
            if (key == ResourceKey.Defaults[0]) ShowWaterNetwork(check);
        }
        if (key == ResourceKey.Electricity) ShowElectricity();
        MakeButton(opLeft, Tr("查看来源与用途  ›", "Sources & uses  ›"), () => InspectResource(key, InspectorSection.Sources), 0);
        DetailSection(opRight, Tr("沿配方检查上游", "Trace recipe inputs"), TableSectionColor);
        AddMessage(opRight, Tr("按当前可识别配方列出候选路径。点原料继续追溯。机内量单列，未核实配送。",
            "Candidate recipes only. Follow an input upstream. Local stocks are separate and delivery is unverified."), SecondaryColor);
        var choices = world.Producers[key].GroupBy(r => (r.Source.PrefabId, r.Source.Recipe,
            Inputs: string.Join("|", r.Inputs.Keys.Select(k => k.Id).OrderBy(x => x)))).ToArray();
        if (choices.Length == 0)
            AddMessage(opRight, Tr("未识别到可追溯的持续配方。可查实际来源。", "No recurring recipe found. Check actual sources."), SecondaryColor);
        foreach (var producers in choices)
        {
            var route = producers.First();
            var sites = producers.Select(r => r.Source.Entity).Where(x => x != null).Distinct().ToArray();
            string name = route.Source.Name + (sites.Length > 1 ? $" ×{sites.Length}" : "");
            if (sites.Length > 0) MakeButton(opRight, name + "   ›", () =>
            {
                var site = sites.FirstOrDefault(x => x != null && x.GetComponent<Operational>() is { IsActive: false })
                    ?? sites.FirstOrDefault(x => x != null);
                if (site != null) LocateEntity(site);
            }, 0);
            else AddMessage(opRight, name, TextColor);
            foreach (var input in route.Inputs.Keys)
            {
                bool loop = tracePath.Contains(input);
                var stock = world.Stocks.Read(input);
                string detail = GameText.Label(input.Id) + " · " + StockLabel(stock) + " " + Brief(input, stock.Now);
                if (loop) AddMessage(opRight, detail + Tr(" · 回到本链", " · loop"), SecondaryColor);
                else MakeButton(opRight, detail + "  ›", () =>
                {
                    tracePath.Add(input);
                    lastPage = -1;
                    RenderOperations();
                }, 0, ToolbarColor).name = "Trace_" + input.Id;
                if (input.Unit != FlowUnit.Kilograms) continue;
                var stores = sites.SelectMany(s => s.GetComponents<Storage>()).Distinct().ToArray();
                if (stores.Length == 0) continue;
                double local = stores.Sum(s => (double)s.GetMassAvailable(new Tag(input.Id)));
                Fact(opRight, Tr("机内合计", "Local total"), Brief(input, local), input.Id);
                if (local <= 0 && sites.Any(s => s.GetComponent<Operational>() is { IsActive: false }))
                    AddMessage(opRight, Tr("机内未见此料且有设备未运行。请核对停机原因和替代料。", "Input absent and machines idle. Check stop reasons and alternatives."), SecondaryColor);
            }
        }
    }
}
