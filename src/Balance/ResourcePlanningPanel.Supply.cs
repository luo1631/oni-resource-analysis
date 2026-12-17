using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private static string Rate(ResourceKey key, double amount) =>
        WithUnit(LongValue(amount), key) + Tr("/周期", "/cycle");

    private static string MaterialList(IEnumerable<ResourceKey> keys) =>
        string.Join(Tr("、", ", "), keys.Select(k => GameText.Label(k.Id)).OrderBy(n => n));

    // Report the fractional rate in Sources, but translate a one-time
    // reserve into a count the player can actually set aside.
    private static string ReserveAmount(ResourceKey key, double amount) =>
        key.Unit == FlowUnit.Units
            ? WithUnit(LongValue(Math.Ceiling(amount - 1e-7)), key) + Tr("（整份）", " (whole)")
            : WithUnit(LongValue(amount), key);

    private static string StockSpan(SupplyStudy study)
    {
        if (study.Runway >= study.Horizon - 1e-6)
            return Tr($"≥ {study.Horizon} 周期", $"≥ {study.Horizon} cycles");
        if (study.Runway < 1 && study.Runway > 1e-7)
        {
            double seconds = study.Runway * PlanningMath.SecondsPerCycle;
            return seconds < 1 ? Tr("不足 1 秒", "under 1 s") :
                Tr($"{seconds:0.#} 秒", $"{seconds:0.#} s");
        }
        return Tr($"{study.Runway:0.##} 周期", $"{study.Runway:0.##} cycles");
    }

    private void SupplySummary(RectTransform side, SupplyStudy s)
    {
        if (s.TooLarge)
        {
            AddMessage(side, Tr($"生产链超出求解范围（{s.Materials.Count} 种资源，{s.Routes.Count} 条已读取路径），供给量未知。",
                $"Chain exceeds limits ({s.Materials.Count} resources, {s.Routes.Count} routes read). Supply unknown."), FeedColor);
            return;
        }
        if (s.NoModel || s.NoDemand)
        {
            AddMessage(side, s.NoModel ? Tr("没有找到能连续生产它的配方。可以看现有库存和消耗。", "No recurring recipe found. Check stock and demand.") :
                Tr("当前没有生产或消耗目标，试试其他资源。", "No production or demand target. Choose another resource."), SecondaryColor);
            return;
        }
        DetailSection(side, Tr("目标与缺口 · 每周期", "Supply per cycle"), HeaderColor);
        if (!s.Complete)
        {
            AddMessage(side, Tr("这条生产链还算不完整，可查看已知产耗。", "No complete chain result. Check individual rates."), FeedColor);
            return;
        }
        Fact(side, s.TrialTarget ? Tr("试产目标", "Trial target") : Tr("预计需要", "Demand"), Rate(s.Target, s.Demand), s.Target.Id);
        Fact(side, Tr("只用持续来源", "Recurring output"), Rate(s.Target, s.Output), s.Target.Id);
        string gap = Rate(s.Target, Math.Max(0, s.Demand - s.Output));
        var shortages = s.Buffers.Where(p => s.Reserve(p.Key) is double stock &&
            p.Value > stock + 1e-5).ToArray();
        bool conditional = s.StartupUnverified || shortages.Length > 0 || s.Startup.Count > 0 || s.Uncertain || s.Unmodeled.Count > 0;
        AddMessage(side, s.Meets && s.Startup.Count > 0 ?
            Tr("平均产能足够，启动原料不足", "Enough average capacity. Startup materials missing.") :
            s.Meets ? Tr("平均产量能满足目标", "Average output meets the target.") :
            Tr($"持续供给缺口  {gap}", $"Short without stocks · {gap}."),
            !s.Meets ? FeedColor : conditional ? TextColor : SurplusColor);
        if (!s.Meets)
        {
            AddMessage(side, Tr("如需估算耗尽时间，请切到「动用储备」。", "See Reserves for the finite inventory scenario."), SecondaryColor);
            if (s.AtCapacity.Count > 0)
                AddMessage(side, Tr("补料后仍受限 · ", "Capacity limit · ") +
                    string.Join(" / ", s.AtCapacity.Select(r => r.Source.Name).Distinct()), FeedColor);
        }
        if (s.StartupUnverified)
            AddMessage(side, Tr("循环启动顺序尚未核实，平均产能不保证能开机。", "Loop startup is unverified. A mean rate does not prove ignition."), FeedColor);
        if (s.Startup.Count > 0)
            AddMessage(side, Tr("开机前先准备 ", "Check seed stock for ") + MaterialList(s.Startup.Keys), FeedColor);
        foreach (var (key, buffer) in shortages)
        {
            double missing = buffer - s.Reserve(key).Value;
            AddMessage(side, GameText.Label(key.Id) + Tr(" · 跨过等待期还需 ", " · bridge short by ") +
                ReserveAmount(key, missing), FeedColor);
        }

        if (s.Uncertain || s.Unmodeled.Count > 0)
            AddMessage(side, Tr("部分配方未计入", "Coverage is partial. Results apply to modeled processes only."), SecondaryColor);
        Help(side, Tr("计算条件", "Assumptions"), Tr("原料优先分配给目标。环境取用只计一次，未核实运输和供电。", "Priority feed. Recovered fluids count once. Check delivery and power."));
    }

    private void SupplyEvidence(RectTransform side, SupplyStudy s)
    {
        if (!s.Complete) return;
        DetailSection(side, s.Meets ? Tr("持续生产 · 每周期", "Recurring · per cycle") :
            Tr("补料方案 · 每周期", "With imports · per cycle"), HeaderColor);
        if (!s.Meets && s.RecurringDispatch.Count > 0)
            Fact(side, Tr("不补料时设备用电", "Load before imports"), Rate(ResourceKey.Electricity, s.RecurringLoad), ResourceKey.Electricity.Id);
        if (s.Meets) Fact(side, Tr("能供应", "Recurring coverage"), Rate(s.Target, s.Output), s.Target.Id);

        if (s.InternalDemand > 1e-6)
            Fact(side, Tr("其中生产自用", "Internal demand"), Rate(s.Target, s.InternalDemand), s.Target.Id);
        if (!s.Meets)
        {
            Fact(side, Tr("补料后能供应", "With extra inputs"), Rate(s.Target, s.Supported), s.Target.Id);
            if (s.Imports.Count > 0)
                DetailSection(side, Tr("建议补料", "Suggested inputs"), FeedColor);
        }
        void Rows(Dictionary<ResourceKey, double> entries, string prefix)
        {
            foreach (var (key, quantity) in entries.OrderBy(p => GameText.Label(p.Key.Id)))
                Fact(side, prefix + GameText.Label(key.Id), Rate(key, quantity), key.Id);
        }
        Rows(s.Imports, Tr("补入 · ", "Add · "));
        if (s.Load > 0)
            Fact(side, Tr("方案设备用电", "Machine load"), Rate(ResourceKey.Electricity, s.Load), ResourceKey.Electricity.Id);
        if (s.Startup.Count > 0)
        {
            AddMessage(side, Tr("循环缺少启动料。先满足其中一条配方的首批条件，再复查其余环节。", "Check one recipe's startup needs first, then recheck the loop."), FeedColor);
            foreach (var (key, missing) in s.Startup)
                Fact(side, GameText.Label(key.Id), missing > 0 ? WithUnit(LongValue(missing), key) : Tr("需先到料", "Needs seed"), key.Id);
        }
        foreach (var (key, buffer) in s.Buffers)
            Fact(side, Tr("等待期备料 · ", "Reserve · ") + GameText.Label(key.Id), ReserveAmount(key, buffer), key.Id);
        if (s.Dispatch.Count > 0 || s.Excess.Count > 0)
        {
            string caption = (dispatchExpanded ? "▼  " : "›  ") + Tr("工时与副产物", "Workload and byproducts");
            MakeButton(side, caption, () =>
            {
                dispatchExpanded = !dispatchExpanded;
                RenderOperations();
            }, 0).name = "ToggleDispatch";
            if (dispatchExpanded)
            {
                Rows(s.Excess, Tr("需接收 · ", "Offload · "));
                ShowDispatch(side, s);
            }
        }
        if (s.Competition.Count > 0)
        {
            AddMessage(side, Tr("用料竞争 · 未预留", "Other users below have no reservation. Do not add independent plans."), FeedColor);
            Rows(s.Competition, Tr("另需 · ", "Other · "));
        }
        Rows(s.Unmodeled, Tr("未计产出 · ", "Excluded · "));
        LocalFeed(side, s);
    }

    private void ShowDispatch(RectTransform side, SupplyStudy study)
    {
        bool hasBatches = false;
        foreach (var group in study.Dispatch.GroupBy(p => (p.Key.Source.Id, p.Key.Source.Name, p.Key.Source.Recipe)))
        {
            var first = group.First().Key.Source;
            string label = first.Name + (group.Count() > 1 ? $" ×{group.Count()}" : "");
            string share = group.Average(p => p.Value).ToString("P1");
            double batches = study.WholeBatches(group);
            if (batches > 0)
            {
                hasBatches = true;
                share += Tr($" · {batches:0} 次", $" · {batches:0} batches");
            }
            Fact(side, label, share, first.PrefabId);
            var products = group.SelectMany(p => p.Key.Outputs.Select(o => (o.Key, Amount: o.Value * p.Value)))
                .GroupBy(o => o.Key).Select(g => GameText.Label(g.Key.Id) + " " + Rate(g.Key, g.Sum(o => o.Amount)));
            AddMessage(side, string.Join("  ·  ", products), SecondaryColor);
        }
        if (!hasBatches) return;
        AddMessage(side, Tr($"次数按 {study.Horizon} 周期的平均工时逐配方向上取整。排产前需另核对首批用料与共用工时。",
            $"Batches round up per recipe over {study.Horizon} cycles. Check startup stock and shared time before scheduling."), SecondaryColor);
        var machines = study.Dispatch.Keys.Where(r => r.Batches > 0 && r.Source.Entity != null)
            .Select(r => r.Source.Entity.GetComponent<BuildingComplete>()).Where(b => b != null && Meter.Accepts(b)).Distinct().ToArray();
        if (machines.Length > 0)
            MakeButton(side, Tr("实测 · 方案加工设备", "Trial · planned machines"), () => TrialGroup(machines), 0).name = "TrialDispatch";
    }

    private void LocalFeed(RectTransform side, SupplyStudy s)
    {
        var devices = s.Routes.Where(r => r.Piped.Length > 0 && r.Source.Entity != null)
            .GroupBy(r => r.Source.Entity).Where(g => g.Key.GetComponent<BuildingComplete>() != null).ToArray();
        if (devices.Length == 0) return;
        DetailSection(side, Tr("机内余量 · 断料满载", "Pipe-fed machines · local stock"), HeaderColor);
        foreach (var group in devices)
        {
            var site = group.Key.GetComponent<BuildingComplete>();
            var stores = group.Key.GetComponents<ConduitConsumer>().Select(c => c.Storage).Where(st => st != null).Distinct().ToArray();
            if (stores.Length == 0) continue;
            var demands = group.SelectMany(r => r.Inputs.Where(p => r.Piped.Contains(p.Key)))
                .Where(p => p.Key.Unit == FlowUnit.Kilograms).GroupBy(p => p.Key);
            foreach (var demand in demands)
            {
                double stored = stores.Sum(st => (double)st.GetMassAvailable(new Tag(demand.Key.Id)));
                double seconds = PlanningMath.SecondsPerCycle * stored / demand.Max(p => p.Value);
                Fact(side, SiteName(site), $"{LongValue(stored)} kg", site.PrefabID().ToString(),
                    GameText.Label(demand.Key.Id) + Tr($" · 可供满载 {seconds:0.##} 秒", $" · {seconds:0.##} s at full rate"));
            }
            if (Meter.Read(site, GameClock.Instance.GetCycle()) is { Count: > 0 } sample)
                AddMessage(side, Tr($"本期运行 {sample.Active}/{sample.Count} 次采样 · 无水 {sample.Dry} · 缺滤料 {sample.NoFilter} · 无电 {sample.Power} · 过压 {sample.Pressure}",
                    $"Active {sample.Active}/{sample.Count} samples · dry {sample.Dry} · filter {sample.NoFilter} · power {sample.Power} · pressure {sample.Pressure}"), SecondaryColor);
        }
    }

    private void ShowVents(SupplyStudy study)
    {
        // Show only deposits feeding this target, including unstudied vents
        // that have no dispatch route yet.
        bool found = false;
        foreach (var key in study.Materials)
        {
            if (!world.Resources.TryGetValue(key, out var row)) continue;
            foreach (var (source, flow) in row.Sources)
            {
                if ((source.Basis & PlanBasis.LongRun) == 0 || source.Option.Length != 0 ||
                    source.Entity == null || source.Entity.GetComponent<Geyser>() is not { } geyser) continue;
                if (!found)
                {
                    found = true;
                    DetailSection(opRight, Tr("间歇泉 · 休眠储备", "Vents · dormancy reserves"), HeaderColor);
                    MakeButton(opRight, Tr($"承担预计用量的 {ventPercent}%  ›", $"Cover {ventPercent}% of demand  ›"), () =>
                    {
                        ventPercent = ventPercent == 100 ? 25 : ventPercent + 25;
                        RenderOperations();
                    }, 0).name = "VentShare";
                }
                MakeButton(opRight, source.Name + "  " + source.Room + "  ›", () => LocateEntity(source.Entity), 0);
                if (geyser.GetComponent<Studyable>()?.Studied != true)
                {
                    AddMessage(opRight, Tr("请先在游戏中分析该喷口。", "Analyze this vent first."), SecondaryColor);
                    continue;
                }
                double off = geyser.configuration.GetYearOffDuration() / PlanningMath.SecondsPerCycle;
                double demand = key == study.Target ? study.Demand : study.Draw.GetValueOrDefault(key);
                bool fallback = !(demand > 0);
                demand = (fallback ? flow.Produced : demand) * ventPercent / 100;
                double need = off * demand;
                Fact(opRight, GameText.Label(key.Id), WithUnit(LongValue(need), key), key.Id,
                    Tr($"休眠 {off:0.##} 周期 × 用量 {demand:0.##} kg/周期", $"{off:0.##} cycles × {demand:0.##} kg/cycle"));
                if (fallback)
                    AddMessage(opRight, Tr("无已知需求，按单泉长期均值折算。", "Unknown demand. Using vent mean."), SecondaryColor);
                if (demand > flow.Produced + 1e-5)
                    AddMessage(opRight, Tr("该泉长期均值不足。", "Target exceeds vent mean."), FeedColor);
                else if (row.AvailableStock < need)
                    AddMessage(opRight, Tr("请对照水池、储罐或仓库，确认能否撑过休眠。", "Mean sufficient, stock below a full dormancy."), FeedColor);
            }
        }
        if (found)
            AddMessage(opRight, Tr("各泉单独测算，共享库存不可重复分配。", "Per vent. Do not allocate shared stock twice."), SecondaryColor);
    }
}
