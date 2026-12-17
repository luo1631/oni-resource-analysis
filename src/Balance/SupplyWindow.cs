using System;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

// Times in cycles, quantity and demand in the same resource unit.
// Cover is an upper bound for diets and a no-delivery scenario for materials.
// A historical gap is a stress test, never a scheduled delivery.
internal readonly struct SupplyWindow
{
    internal readonly double Cover;
    internal readonly double? Next, BatchCycles;
    internal readonly bool Historical;
    internal double? Margin => Cover - Next;
    internal bool Late => Margin < 0;
    internal bool Tight => Margin is >= 0 and <= 0.5;
    internal bool CheckSoon => Late || Tight || Cover < 1;

    private SupplyWindow(double cover, double? next, double? batchCycles, bool historical)
    {
        Cover = cover;
        Next = next;
        BatchCycles = batchCycles;
        Historical = historical;
    }

    internal static SupplyWindow? Compare(double? cover, double? next, double? batch, double demand, bool historical = false)
    {
        if (cover is not double span || !double.IsFinite(span) || span < 0) return null;
        if (next is not double eta || !double.IsFinite(eta) || eta < 0) next = null;
        double? extra = !historical && next.HasValue && batch > 0 && demand > 0 ? batch / demand : null;
        if (extra.HasValue && !double.IsFinite(extra.Value)) extra = null;
        return new SupplyWindow(span, next, extra, historical && next.HasValue);
    }

    internal static SupplyWindow? Material(StockBook.Fact stock, SupplyTrend trend, (double Time, double Amount)? harvest)
    {
        if (stock.Battery || stock.InCells || stock.Now is not double now || !trend.Reliable ||
            trend.Reversal || !trend.RecentDemand || !(trend.Demand > ResourceRow.NetTolerance)) return null;
        double span = now / trend.Demand;
        if (harvest.HasValue) return Compare(span, harvest.Value.Time, harvest.Value.Amount, trend.Demand);
        if (trend.RemainingGap is int gap) return Compare(span, gap, null, trend.Demand, true);
        return null;
    }

    internal static string Time(double n) => n is > 0 and < 0.01 ? "<0.01" :
        n.ToString(n >= 10 ? "0" : n >= 1 ? "0.#" : "0.##");

    internal string Timing()
    {
        if (Margin is not double margin) return Tr("下一批时间未确认", "Next supply unknown");
        string dt = Time(Math.Abs(margin));
        if (Historical)
            return Late ? Tr($"若重复最长间隔，现货可能差约 {dt} 期", $"Longest past gap: ~{dt} cycles short") :
                Tr($"若重复最长间隔，现货约余 {dt} 期", $"Longest past gap: ~{dt} cycles spare");
        if (Late) return Tr($"现货可能比收成早约 {dt} 期用完，先查其他来源", $"May run out ~{dt} cycles before harvest. Check alternatives.");
        if (Tight) return Tr($"采收和搬运最多约有 {dt} 期，留意配送", $"At most ~{dt} cycles for harvest and hauling.");
        return Tr($"按当前条件，收成预计提前约 {dt} 期", $"Harvest may precede depletion by ~{dt} cycles.");
    }

    internal string BatchNote() => BatchCycles is double extra ?
        Tr($"这批产量相当于约 {Time(extra)} 期用量，未核实配送。", $"Yield equals ~{Time(extra)} cycles of demand. Delivery unchecked.") : "";
}
