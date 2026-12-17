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
    private const int SegmentSeconds = 60;
    private const int SlotsPerSegment = SegmentSeconds / CycleMeasurements.SampleSpacing;
    private const int SegmentCount = CycleMeasurements.SamplesPerCycle / SlotsPerSegment;
    private int timelineSegment;
    private bool showIndividualSlots;
    private CycleTotals timelineCycle;
    private BuildingComparison timelineComparison;
    private string timelineTitle;
    private string timelineAudit;

    private static string EstimatedMeasurementNote(ResourceKey key) => key == SteamBalance.Resource
        ? Tr("≈ 环境蒸汽按存量变化扣除已入账产耗估算。喷口产出按未过压时间折算。",
            "≈ Environmental steam is inferred from stock changes and recorded flows. Vent output uses unblocked eruption time.")
        : Tr("≈ 含按喷发期间未过压时间折算的间歇泉产量。", "≈ Includes vent output estimated from unblocked eruption time.");

    private string MeasurementCaption() => MeasurementCaption(world?.Records.ActualCycle);

    private static string MeasurementCaption(CycleTotals cycle)
    {
        if (cycle == null)
            return Tr("上周期缺测", "Previous cycle unmeasured");
        string caption = Tr($"第 {cycle.Cycle + 1} 周期实测", $"Cycle {cycle.Cycle + 1} actual");
        if (!cycle.HasCurrentScope)
            return caption + Tr(" · 旧计量范围", " · earlier accounting scope");
        return cycle.IsComplete ? caption : caption + Tr(" · 部分观测", " · partial coverage");
    }

    private static string MeasuredValue(MeasuredQuantity quantity) => quantity.Amount is double amount
        ? (quantity.Estimated ? "≈" : "") + CompactNumber(amount) : "—";

    private void ShowSourceActual(ResourceKey key)
    {
        var made = timelineComparison.Measured(true);
        var used = timelineComparison.Measured(false);
        string amount = DirectionalText(ActualAmount(key.Unit, made), ActualAmount(key.Unit, used));
        AddMessage(details, MeasurementCaption(timelineCycle) + "\n" + amount +
            (made.Partial || used.Partial ? "\n" + PartialCycleNote : "") +
            (made.Estimated || used.Estimated ? "\n" + EstimatedMeasurementNote(key) : ""), SecondaryColor);
        if (timelineAudit.Length > 0)
            AddMessage(details, timelineAudit, SecondaryColor);
        RenderTimeline(key, timelineComparison);
    }

    private static string PartialCycleNote =>
        Tr("部分缺测，显示该周期已记录的总量。", "Partial coverage. Totals include the readings recorded this cycle.");

    private static string ActualAmount(FlowUnit unit, MeasuredQuantity reading)
    {
        return reading.Amount is double amount ? (reading.Estimated ? "≈" : "") + ComparisonAmount(unit, amount) : "";
    }

    private static string DirectionalText(string output, string input)
    {
        string text = output.Length > 0 ? Tr("产出 ", "Out ") + output : "";
        if (input.Length > 0)
            text += (text.Length > 0 ? " · " : "") + Tr("消耗 ", "In ") + input;
        return text;
    }

    private void RenderTimeline(ResourceKey key, BuildingComparison comparison)
    {
        AddMessage(details, Tr("从本周期起点起每格 60 秒原始量 · 左产右耗 · 黄边为缺测",
            "From the start of the cycle · raw totals per 60 s · out left, in right · amber for gaps"), SecondaryColor);
        var rows = Rect("MeasuredTimeline", details, Vector2.zero, Vector2.one);
        rows.gameObject.AddComponent<LayoutElement>().minHeight = ButtonHeight + 6;
        ConfigureControls(rows, 2);
        var produced = new (double Total, double Peak, int Slots)[SegmentCount];
        var consumed = new (double Total, double Peak, int Slots)[SegmentCount];
        double maximum = 0;
        for (int index = 0; index < SegmentCount; index++)
        {
            produced[index] = Segment(comparison.ProducedMeasurement, index);
            consumed[index] = Segment(comparison.ConsumedMeasurement, index);
            maximum = Math.Max(maximum, Math.Max(produced[index].Total, consumed[index].Total));
        }

        for (int index = 0; index < SegmentCount; index++)
        {
            int segment = index;
            var button = MakeButton(rows, null, () => { timelineSegment = segment; ShowDetails(key); }, 0,
                timelineSegment == segment ? SelectedColor : RowColor);
            button.name = "MeasuredSegment";
            var layout = button.GetComponent<LayoutElement>();
            layout.flexibleWidth = 1;
            layout.minHeight = layout.preferredHeight = ButtonHeight + 2;
            var rect = (RectTransform)button.transform;
            var output = produced[index];
            var input = consumed[index];
            bool missing = output.Slots == 0 && input.Slots == 0 && output.Total == 0 && input.Total == 0;
            bool partial = (comparison.ProducedMeasurement != null && output.Slots < SlotsPerSegment) ||
                (comparison.ConsumedMeasurement != null && input.Slots < SlotsPerSegment);
            Tip(button, SegmentTitle(segment));
            AddSegmentBar(rect, output.Total, maximum, 0.12f, 0.46f, SurplusColor);
            AddSegmentBar(rect, input.Total, maximum, 0.54f, 0.88f, DeficitColor);
            if (missing)
                Label(rect, "—", 11, TextAlignmentOptions.Center, SecondaryColor);
            else if (!partial && output.Total == 0 && input.Total == 0)
                Label(rect, "0", 11, TextAlignmentOptions.Center, SecondaryColor);
            if (partial && !missing)
            {
                var gap = Rect("PartialCoverage", rect, Vector2.up, Vector2.one);
                gap.offsetMin = new Vector2(2, -2);
                gap.offsetMax = new Vector2(-2, 0);
                var indicator = gap.gameObject.AddComponent<Image>();
                indicator.color = PartialCoverageColor;
                indicator.raycastTarget = false;
            }
        }

        string outputDetail = DirectionalText(SegmentText(key.Unit, comparison.ProducedMeasurement, produced[timelineSegment]), "");
        string inputDetail = DirectionalText("", SegmentText(key.Unit, comparison.ConsumedMeasurement, consumed[timelineSegment]));
        AddMessage(details, string.Join("\n", new[] { SegmentTitle(timelineSegment), outputDetail, inputDetail }
            .Where(line => line.Length > 0)));
        MakeButton(details, showIndividualSlots ? Tr("收起 3 秒明细", "Hide 3-second readings") :
            Tr("展开 3 秒明细", "Show 3-second readings"), () => { showIndividualSlots = !showIndividualSlots; ShowDetails(key); }, 0);
        if (showIndividualSlots)
            ShowSlots(key.Unit, comparison);
    }

    private static (double Total, double Peak, int Slots) Segment(MeasurementSeries series, int segment)
    {
        if (series == null)
            return default;
        double total = 0;
        double peak = 0;
        int observed = 0;
        for (int slot = segment * SlotsPerSegment; slot < (segment + 1) * SlotsPerSegment; slot++)
        {
            double amount = series.Amount(slot);
            total += amount;
            peak = Math.Max(peak, amount);
            if (series.IsObserved(slot))
                observed++;
        }
        return (total, peak, observed);
    }

    private static string SegmentTitle(int index) => $"{index * SegmentSeconds}–{(index + 1) * SegmentSeconds}" +
        Tr(" 游戏秒", " game seconds");

    private static string SegmentText(FlowUnit unit, MeasurementSeries series, (double Total, double Peak, int Slots) segment)
    {
        if (series == null)
            return "";
        if (segment.Slots == 0 && segment.Total == 0)
            return Tr("— 缺测", "— missing");
        string peak = unit == FlowUnit.Kilojoules
            ? Number(segment.Peak * 1000 / CycleMeasurements.SampleSpacing) + "\u00a0W"
            : Number(segment.Peak / CycleMeasurements.SampleSpacing) + "\u00a0" + UnitSymbol(unit) + "/s";
        return Number(segment.Total) + "\u00a0" + UnitSymbol(unit) +
            Tr($" · {segment.Slots * CycleMeasurements.SampleSpacing}/60 秒\n3 秒均值峰值 {peak}",
                $" · {segment.Slots * CycleMeasurements.SampleSpacing}/60 s\nPeak 3-second rate {peak}");
    }

    private static void AddSegmentBar(RectTransform rect, double amount, double maximum, float left, float right, Color color)
    {
        if (amount <= 0)
            return;
        float height = (float)(amount / maximum) * 0.81f;
        var bar = Rect("MeasuredBar", rect, new Vector2(left, 0.07f), new Vector2(right, 0.07f + Mathf.Max(0.045f, height)));
        var image = bar.gameObject.AddComponent<Image>();
        image.color = color;
        image.raycastTarget = false;
    }

    private void ShowSlots(FlowUnit unit, BuildingComparison comparison)
    {
        var lines = new List<string>();
        int start = timelineSegment * SlotsPerSegment;
        for (int slot = start; slot < start + SlotsPerSegment; slot++)
        {
            int second = slot * CycleMeasurements.SampleSpacing;
            string output = SlotText(comparison.ProducedMeasurement, unit, slot);
            string input = SlotText(comparison.ConsumedMeasurement, unit, slot);
            lines.Add($"{second}–{second + CycleMeasurements.SampleSpacing}s  " + DirectionalText(output, input));
        }
        AddMessage(details, string.Join("\n", lines), SecondaryColor);
    }

    private static string SlotText(MeasurementSeries series, FlowUnit unit, int slot)
    {
        if (series == null)
            return "";
        double amount = series.Amount(slot);
        bool observed = series.IsObserved(slot);
        return observed || amount > 0 ? Number(amount) + "\u00a0" + UnitSymbol(unit) + (observed ? "" : "*") : "—";
    }
}
