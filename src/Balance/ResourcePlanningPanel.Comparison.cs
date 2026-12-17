using System;
using System.Collections.Generic;
using System.Linq;
using static OniResourceBalance.GameText;
using Role = OniResourceBalance.EquipmentIndex.Role;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private void ShowGroupFlows(BuildingComplete[] members)
    {
        var flows = world.Equipment.FlowsOf(members).ToArray();
        void List(string heading, Role include, Role exclude = Role.None)
        {
            var names = flows.Where(p => (p.Roles & include) != 0 && (p.Roles & exclude) == 0)
                .Select(p => GameText.Label(p.Key.Id)).Distinct().OrderBy(n => n).ToArray();
            if (names.Length == 0) return;
            var brief = string.Join(Tr("、", ", "), names.Take(3));
            if (names.Length > 3) brief += Tr($" 等 {names.Length} 项", $" ({names.Length})");
            var label = AddMessage(opLeft, heading + "  ·  " + brief, SecondaryColor);
            if (names.Length <= 3) return;
            label.raycastTarget = true;
            Tip(label, heading + "\n" + string.Join(Tr("、", ", "), names));
        }
        List(Tr("上期消耗", "Used last cycle"), Role.Used);
        List(Tr("上期产出", "Made last cycle"), Role.Made);
        List(Tr("配方另需", "Other recipe inputs"), Role.Input, Role.Used);
        List(Tr("配方可产", "Other recipe outputs"), Role.Output, Role.Made);
        if (flows.Length == 0)
            AddMessage(opLeft, Tr("暂无产耗记录。可开始测量查看实际结算。", "No flow data yet. Run a trial to measure."), SecondaryColor);
    }

    private void ShowComparison(TrialComparison result)
    {
        var a = result.Before;
        var b = result.After;
        var differences = new List<string>();
        if (a.Setup != b.Setup) differences.Add(Tr("订单", "orders"));
        if (result.StockDiffers) differences.Add(Tr("初始库存", "starting stock"));
        if (result.TemperatureDiffers) differences.Add(Tr("机温", "temperature"));
        if (Math.Abs(a.Duration - b.Duration) > 0.1) differences.Add(Tr("时长", "duration"));
        if (differences.Count == 0)
            AddMessage(opRight, Tr("已核对的起始条件一致", "Initial checks match"), SurplusColor);
        else
        {
            var warning = DetailRow(opRight, "Conditions", ButtonHeight + 6, WarningColor);
            var text = Tr("条件有差异 · ", "Differences · ") + string.Join(" / ", differences);
            var label = QuickText(warning, text, 0, 1, FeedColor, size: BodyTextSize);
            label.raycastTarget = true;
            Tip(label, text, label);
        }

        int count = 0;
        void Row(string name, string before, string after, string change, bool header = false, string icon = null)
        {
            var row = DetailRow(opRight, header ? "CompareHead" : "CompareRow", ButtonHeight + 4,
                header ? ButtonColor : count++ % 2 == 0 ? RowColor : AlternateRowColor);
            var color = header ? SecondaryColor : TextColor;
            float size = compactUi ? 13 : 16;
            bool hasIcon = PutIcon(row, icon, compactUi ? 14 : 18, 4);
            QuickText(row, name, hasIcon ? 0.056f : 0, 0.34f, color, size: size);
            QuickText(row, before, 0.34f, 0.56f, color, true, size);
            QuickText(row, after, 0.56f, 0.78f, color, true, size);
            bool changed = !header && change != "—" && change != "0" && change != Tr("0 个百分点", "0 pp");
            QuickText(row, change, 0.78f, 1, changed ? HeaderColor : SecondaryColor, true, size, changed);
        }
        bool normalized = comparePerCycle || Math.Abs(a.Duration - b.Duration) > 0.001;
        if (normalized && !comparePerCycle)
            AddMessage(opRight, Tr("两次时长不同，按每周期折算后比较。", "Unequal durations. Comparing per-cycle rates."), SecondaryColor);
        double scale = normalized ? 1 : a.Duration / PlanningMath.SecondsPerCycle;
        Row(normalized ? Tr("净额 / 周期", "Net / cycle") : Tr("实测净额", "Net total"),
            Tr($"前 {a.Duration:0.##} 秒", $"Before {a.Duration:0.##} s"),
            Tr($"后 {b.Duration:0.##} 秒", $"After {b.Duration:0.##} s"), Tr("变化", "Change"), true);
        string Value(double? n, bool sign = false) => n.HasValue ? LongValue(n.Value, sign) : "—";
        var first = TrialComparison.Activity(a);
        var last = TrialComparison.Activity(b);
        if (first.HasValue || last.HasValue)
            Row(Tr("运行占比 (%)", "Active (%)"), Value(first), Value(last), last.HasValue && first.HasValue ? Value(last - first, true) + Tr(" 个百分点", " pp") : "—");
        string Flow(double? n, bool signed = false) => Value(n * scale, signed);
        foreach (var (key, av, bv) in result.Rates.OrderByDescending(p => p.A.Net.HasValue && p.B.Net.HasValue)
                     .ThenBy(p => GameText.Label(p.Key.Id)))
        {
            Row(UnitName(key), Flow(av.Net, true), Flow(bv.Net, true), Flow(bv.Net - av.Net, true), icon: key.Id);
            if ((av.Made ?? bv.Made) == null || (av.Used ?? bv.Used) == null) continue;
            Row(Tr("　其中产出", "   Output"), Flow(av.Made), Flow(bv.Made), Flow(bv.Made - av.Made, true));
            Row(Tr("　其中消耗", "   Used"), Flow(av.Used), Flow(bv.Used), Flow(bv.Used - av.Used, true));
        }
        if (result.Rates.Count == 0)
            AddMessage(opRight, Tr("两段都没有资源结算记录。", "No resource events in either trial."), SecondaryColor);
        else
            AddMessage(opRight, Tr("正数为净产出，负数为净消耗。— 表示记录不足。",
                "Net output is positive, use negative. Missing events show —. Activity change is in percentage points."), SecondaryColor);
        DetailSection(opRight, Tr("本次实测总量", "B · Observed totals"), TableSectionColor);
    }
}
