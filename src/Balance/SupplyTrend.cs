using System;
using System.Collections.Generic;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal enum TrendState { Declining, Watch, Uncertain, Batch, Growing, Balanced, Unknown }

// Separate a rate (paired complete measurements) from an inventory delta.
// Never count gaps as idle time or infer periodicity across a recording gap.
internal sealed class SupplyTrend
{
    internal int Samples, Span, ShortSamples, LastOutput = -1, Longest, Median, Intervals, Since, StockDays;
    internal int HistorySamples, HistorySpan;
    internal bool RecentOnly => Span < HistorySpan;
    internal double Net, ShortNet, Demand, Production;
    internal double? InventoryMean, Cover;
    internal TrendState State;
    // A discontinued order is not a missed delivery. Only extrapolate a gap
    // if production was observed continuously since the last delivery.
    private bool observedGap = true, recentUse;
    private bool CheckInterval => Reliable && Intermittent && observedGap && recentUse;
    internal bool RecentDemand => recentUse;
    internal int? RemainingGap => CheckInterval && Since < Longest ? Longest - Since : null;
    internal bool ReasonToCheckBuffer => CheckInterval && Cover.HasValue && Since < Longest && Cover + Since < Longest;
    internal bool Intermittent => Intervals >= 2 && Median >= 2;
    internal bool Reversal, Conflict;
    internal bool Reliable => Samples >= 6 && ShortSamples >= 3 && Samples * 4 >= Span * 3 && !Conflict;
    internal bool NeedsAttention => State is TrendState.Declining or TrendState.Watch;

    internal static SupplyTrend Analyze(int end, Func<int, ResourceReading> read, double? stock,
        double? change, int stockDays, bool conflict)
    {
        var t = new SupplyTrend { InventoryMean = change, StockDays = stockDays, Conflict = conflict };
        var gaps = new List<int>();
        double recentDemand = 0, recentProduction = 0;
        int next = -1;
        for (int i = 0; i < CycleMeasurements.HistoryCycles && i <= end; i++)
        {
            int day = end - i;
            var r = read(day);
            if (r.Produced.Amount.HasValue || r.Consumed.Amount.HasValue) t.Span = i + 1;
            if (r.Produced is { Amount: double made, Partial: false, Estimated: false })
            {
                if (made > ResourceRow.NetTolerance)
                {
                    if (t.LastOutput < 0) { t.LastOutput = day; t.Since = i; }
                    if (next >= 0) gaps.Add(next - day);
                    next = day;
                }
            }
            else
            {
                if (t.LastOutput < 0) t.observedGap = false;
                next = -1;
            }
            if (r.Net is not { Amount: double net, Partial: false, Estimated: false } ||
                r.Consumed.Amount is not double consumed || r.Produced.Amount is not double produced) continue;
            t.Samples++;
            t.Demand += consumed;
            t.Production += produced;
            t.Net += net;
            if (i < CycleMeasurements.AverageCycles)
            {
                t.ShortSamples++;
                t.ShortNet += net;
                recentDemand += consumed;
                recentProduction += produced;
                if (consumed > ResourceRow.NetTolerance) t.recentUse = true;
            }
        }
        // Older saves can have a full recent ledger after a change of scope.
        // Fall back to one fixed window, never select a window by net sign.
        t.HistorySamples = t.Samples;
        t.HistorySpan = t.Span;
        int recent = CycleMeasurements.AverageCycles;
        if (!conflict && t.Span > recent && t.Samples * 4 < t.Span * 3 && t.ShortSamples * 4 >= recent * 3)
        {
            t.Span = recent;
            t.Samples = t.ShortSamples;
            t.Net = t.ShortNet;
            t.Demand = recentDemand;
            t.Production = recentProduction;
        }
        if (t.Samples > 0)
        {
            t.Net /= t.Samples;
            t.Demand /= t.Samples;
            t.Production /= t.Samples;
        }
        if (t.ShortSamples > 0) t.ShortNet /= t.ShortSamples;
        if (gaps.Count > 0)
        {
            gaps.Sort();
            t.Intervals = gaps.Count;
            t.Longest = gaps[gaps.Count - 1];
            t.Median = gaps[gaps.Count / 2];
        }
        double tolerance = Math.Max(ResourceRow.NetTolerance, t.Demand * 0.02);
        bool down = stockDays >= 3 && change < -tolerance;
        bool up = stockDays >= 3 && change > tolerance;
        bool usable = t.Reliable;
        bool loss = usable && t.Net < -tolerance;
        bool recentLoss = usable && t.ShortNet < -tolerance;
        t.Reversal = usable && t.ShortSamples < t.Samples && Math.Abs(t.ShortNet) > tolerance &&
            Math.Abs(t.Net) > tolerance && Math.Sign(t.ShortNet) != Math.Sign(t.Net);
        if (usable && t.Demand > tolerance && stock.HasValue) t.Cover = stock.Value / t.Demand;
        bool exposed = t.CheckInterval && t.Since > t.Longest || t.ReasonToCheckBuffer && down;
        t.State = loss && !up && (down || !change.HasValue || recentLoss) ? TrendState.Declining :
            down || loss || recentLoss || exposed ? TrendState.Watch :
            up ? TrendState.Growing :
            conflict || t.Samples > 0 && !usable ? TrendState.Uncertain :
            usable && t.Intermittent ? TrendState.Batch :
            usable && t.Demand > tolerance ? TrendState.Balanced : TrendState.Unknown;
        return t;
    }

    internal string Label => State switch
    {
        TrendState.Declining => Tr("持续净消耗", "Net loss"),
        TrendState.Watch => Tr("留意补给", "Check supply"),
        TrendState.Batch => Tr("间歇补给", "In batches"),
        TrendState.Growing => Tr("库存增长", "Stock rising"),
        TrendState.Balanced => Tr("近期有供给", "Supplied"),
        TrendState.Uncertain => Tr("记录有缺口", "Partial records"),
        _ => Tr("趋势待确认", "Trend pending")
    };
}
