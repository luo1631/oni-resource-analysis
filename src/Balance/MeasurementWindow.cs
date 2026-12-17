using System;
using System.Collections.Generic;
using System.Linq;

namespace OniResourceBalance;

internal sealed class MeasurementCoverage
{
    internal const int ByteCount = (CycleMeasurements.SamplesPerCycle + 7) / 8;
    private readonly byte[] observed = new byte[ByteCount];
    // Only completed observations share this mask. Live samples and intersections own their bits.
    private static readonly MeasurementCoverage full = FirstSlots(CycleMeasurements.SamplesPerCycle);
    internal MeasurementCoverage ForHistory() => Slots == CycleMeasurements.SamplesPerCycle ? full : this;

    private void EnsureWritable()
    {
        if (ReferenceEquals(this, full))
            throw new InvalidOperationException("Cannot edit settled coverage. Copy it first.");
    }

    internal int Slots { get; private set; }
    internal bool IsObserved(int slot) => (observed[slot / 8] & (1 << (slot % 8))) != 0;

    internal void Set(int slot, bool value = true)
    {
        if (IsObserved(slot) == value)
            return;
        EnsureWritable();
        observed[slot / 8] ^= (byte)(1 << (slot % 8));
        Slots += value ? 1 : -1;
    }

    internal void Include(MeasurementCoverage other)
    {
        if (ReferenceEquals(this, other) || Slots == CycleMeasurements.SamplesPerCycle)
            return;
        for (int index = 0; index < observed.Length; index++)
        {
            int additional = other.observed[index] & ~observed[index];
            observed[index] |= other.observed[index];
            while (additional != 0)
            {
                Slots++;
                additional &= additional - 1;
            }
        }
    }

    internal bool Contains(int start, int end)
    {
        for (int slot = start; slot < end; slot++)
            if (!IsObserved(slot))
                return false;
        return true;
    }

    internal bool Covers(MeasurementCoverage other)
    {
        for (int index = 0; index < observed.Length; index++)
            if ((observed[index] & other.observed[index]) != other.observed[index])
                return false;
        return true;
    }

    internal void Require(MeasurementCoverage evidence, int start, int end)
    {
        EnsureWritable();
        if (start == 0 && end == CycleMeasurements.SamplesPerCycle)
        {
            for (int index = 0; index < observed.Length; index++)
            {
                int missing = observed[index] & ~evidence.observed[index];
                observed[index] &= evidence.observed[index];
                while (missing != 0)
                {
                    Slots--;
                    missing &= missing - 1;
                }
            }
            return;
        }
        for (int slot = start; slot < end; slot++)
            if (!evidence.IsObserved(slot))
                Set(slot, false);
    }

    internal MeasurementCoverage Copy()
    {
        var result = new MeasurementCoverage { Slots = Slots };
        observed.CopyTo(result.observed, 0);
        return result;
    }

    internal bool SameAs(MeasurementCoverage other) => observed.SequenceEqual(other.observed);
    internal byte[] Pack() => (byte[])observed.Clone();

    internal static MeasurementCoverage FromBytes(byte[] bytes)
    {
        if (bytes?.Length != ByteCount)
            return null;
        if (bytes.AsSpan().SequenceEqual(full.observed)) return full;
        var result = new MeasurementCoverage();
        for (int slot = 0; slot < CycleMeasurements.SamplesPerCycle; slot++)
            if ((bytes[slot / 8] & (1 << (slot % 8))) != 0)
                result.Set(slot);
        return result;
    }

    internal static MeasurementCoverage FirstSlots(int slots)
    {
        var result = new MeasurementCoverage();
        for (int slot = 0; slot < slots; slot++)
            result.Set(slot);
        return result;
    }
}

internal readonly record struct SourceMeasurementKey
{
    internal readonly MeasurementKey Flow;
    internal readonly int Instance;
    internal readonly string Recipe;

    internal SourceMeasurementKey(MeasurementKey flow, int instance, string recipe)
    {
        Flow = flow;
        Instance = instance;
        Recipe = recipe ?? "";
    }
}

internal readonly record struct SettlementTime
{
    internal readonly int Cycle;
    internal readonly float Seconds;
    internal bool HasTime => Seconds >= 0;
    internal double GameSeconds => Cycle * PlanningMath.SecondsPerCycle + Math.Max(0, Seconds);

    internal SettlementTime(int cycle, float seconds)
    {
        Cycle = cycle;
        Seconds = seconds;
    }
}

internal readonly struct HarvestSettlement(SettlementTime time, double amount)
{
    internal readonly SettlementTime Time = time;
    internal readonly double Amount = amount;
}

internal readonly struct MeasurementTotals(double amount, MeasurementCoverage coverage, SettlementTime? last, bool estimated,
    bool eventOnly, double? coveredAmount = null, bool uncertainCoverage = false)
{
    internal readonly double Amount = amount;
    internal readonly double CoveredAmount = coveredAmount ?? amount;
    internal readonly MeasurementCoverage Coverage = coverage;
    internal readonly SettlementTime? Last = last;
    internal readonly bool Estimated = estimated;
    internal readonly bool EventOnly = eventOnly;
    // A legacy aggregate can be proven incomplete without knowing its amount in each usable slot.
    internal readonly bool UncertainCoverage = uncertainCoverage;
    internal int Slots => Coverage.Slots;
    internal bool HasEvidence => Slots > 0 || Amount > 0;

    internal MeasurementTotals WithUncertainCoverage() =>
        new(Amount, Coverage, Last, Estimated, EventOnly, CoveredAmount, uncertainCoverage: true);
}

internal sealed class MeasurementSeries
{
    private readonly MeasurementCoverage local = new();
    private readonly MeasurementCoverage window;
    private readonly MeasurementSeries channel;
    private readonly bool observedBySettlement;
    private double[] amounts;
    private float[] settlements;
    private bool includesEstimate;

    internal double Total { get; private set; }
    internal bool Estimated => includesEstimate && Total > 0;
    internal int ObservedSlots => window == null ? local.Slots :
        Enumerable.Range(0, CycleMeasurements.SamplesPerCycle).Count(IsObserved);
    private bool UsesEventCoverage => window != null && !observedBySettlement && local.Slots == 0 &&
        (channel?.local.Slots ?? 0) == 0 && Total > 0;
    internal bool IsObserved(int slot) => window == null ? local.IsObserved(slot) : window.IsObserved(slot) &&
        (observedBySettlement || local.IsObserved(slot) || channel?.local.IsObserved(slot) == true || Amount(slot) > 0);
    internal double Amount(int slot) => amounts?[slot] ?? 0;

    internal MeasurementSeries(MeasurementCoverage window = null, bool estimated = false, MeasurementSeries channel = null,
        bool observedBySettlement = false)
    {
        this.window = window;
        includesEstimate = estimated;
        this.channel = channel;
        this.observedBySettlement = observedBySettlement;
    }

    internal void Observe(int slot) => local.Set(slot);

    internal void Add(int slot, double amount, float elapsed = -1)
    {
        amounts ??= new double[CycleMeasurements.SamplesPerCycle];
        amounts[slot] += amount;
        Total += amount;
        if (elapsed >= 0)
        {
            settlements ??= new float[CycleMeasurements.SamplesPerCycle];
            // Store zero elapsed distinctly from an unrecorded slot.
            settlements[slot] = Math.Max(settlements[slot], elapsed + 1);
        }
    }

    internal SettlementTime? Latest(int cycle, int end)
    {
        if (settlements != null)
            for (int slot = end - 1; slot >= 0; slot--)
                if (settlements[slot] > 0)
                    return new SettlementTime(cycle, settlements[slot] - 1);
        return null;
    }

    internal MeasurementTotals Summarize(int cycle, int end, MeasurementCoverage qualified = null)
    {
        var coverage = new MeasurementCoverage();
        double amount = 0;
        double coveredAmount = 0;
        SettlementTime? last = null;
        for (int slot = 0; slot < end; slot++)
        {
            double material = Amount(slot);
            if (qualified?.IsObserved(slot) ?? IsObserved(slot))
            {
                coverage.Set(slot);
                coveredAmount += material;
            }
            amount += material;
            if (settlements != null && settlements[slot] > 0)
                last = new SettlementTime(cycle, settlements[slot] - 1);
        }
        return new MeasurementTotals(amount, coverage.ForHistory(), last, includesEstimate && amount > 0, UsesEventCoverage, coveredAmount);
    }

    internal void Merge(MeasurementSeries source, double scale)
    {
        includesEstimate |= source.Estimated;
        for (int slot = 0; slot < CycleMeasurements.SamplesPerCycle; slot++)
        {
            if (source.IsObserved(slot))
                Observe(slot);
            double amount = source.Amount(slot) * scale;
            if (amount > 0)
                Add(slot, amount);
        }
    }

    internal (byte[] Coverage, double[] Amounts, float[] Settlements) Save() =>
        (local.Pack(), amounts, settlements);

    internal bool Restore(byte[] mask, double[] values, float[] stamps)
    {
        var saved = MeasurementCoverage.FromBytes(mask);
        int slots = CycleMeasurements.SamplesPerCycle;
        if (saved == null || (values != null && values.Length != slots) || (stamps != null && stamps.Length != slots))
            return false;
        local.Include(saved);
        amounts = values;
        settlements = stamps;
        Total = values?.Sum() ?? 0;
        return true;
    }
}

internal readonly struct SourceLifetime(int firstSlot, int endSlot)
{
    internal readonly int FirstSlot = firstSlot;
    internal readonly int EndSlot = endSlot;
    internal static SourceLifetime FullCycle => new(0, CycleMeasurements.SamplesPerCycle);
}

internal sealed class MeasurementWindow
{
    internal readonly int Cycle;
    internal readonly int ScopeRevision;
    internal readonly Dictionary<MeasurementKey, MeasurementSeries> Flows = new();
    internal readonly Dictionary<SourceMeasurementKey, MeasurementSeries> Sources = new();
    internal readonly Dictionary<SourceMeasurementKey, List<HarvestSettlement>> Harvests = new();
    internal readonly MeasurementCoverage Coverage = new();
    internal readonly MeasurementCoverage Rejected = new();
    internal readonly Dictionary<int, SourceLifetime> Lifetimes = new();
    internal int ObservedSlots => Coverage.Slots;
    internal bool HasReadings => ObservedSlots > 0 || Flows.Values.Any(series => series.Total > 0);
    internal MeasurementWindow(int cycle, int scopeRevision = CycleMeasurements.WorldScopeRevision)
    {
        Cycle = cycle;
        ScopeRevision = scopeRevision;
    }

    internal void ObserveSlot(int slot)
    {
        if (!Rejected.IsObserved(slot))
            Coverage.Set(slot);
    }

    internal void InvalidateSlot(int slot) => Coverage.Set(slot, false);

    internal void RejectSlot(int slot)
    {
        Rejected.Set(slot);
        InvalidateSlot(slot);
    }

    internal void SetPresence(int instance, int slot, bool present)
    {
        if (present)
        {
            if (Lifetimes.TryGetValue(instance, out var existing))
                Lifetimes[instance] = new SourceLifetime(existing.FirstSlot, CycleMeasurements.SamplesPerCycle);
            else if (slot > 0)
                Lifetimes.Add(instance, new SourceLifetime(slot, CycleMeasurements.SamplesPerCycle));
            return;
        }
        var bounds = Lifetimes.GetValueOrDefault(instance, SourceLifetime.FullCycle);
        Lifetimes[instance] = new SourceLifetime(bounds.FirstSlot, slot + 1);
    }

    internal MeasurementSeries GetFlow(MeasurementKey key)
    {
        if (!Flows.TryGetValue(key, out var series))
        {
            var channel = key.ConfiguredMaterial.IsValid ? GetFlow(key.InputCounter) : null;
            Flows.Add(key, series = new MeasurementSeries(Coverage, key.Flow == MeasuredFlow.GeyserOutput, channel,
                MeasurementRule.For(key.Flow).Settlement));
        }
        return series;
    }

    internal MeasurementSeries GetSource(SourceMeasurementKey key)
    {
        if (!Sources.TryGetValue(key, out var series))
        {
            var channel = key.Flow.ConfiguredMaterial.IsValid
                ? GetSource(new SourceMeasurementKey(key.Flow.InputCounter, key.Instance, key.Recipe)) : null;
            Sources.Add(key, series = new MeasurementSeries(Coverage, key.Flow.Flow == MeasuredFlow.GeyserOutput, channel,
                MeasurementRule.For(key.Flow.Flow).Settlement));
        }
        return series;
    }

    internal void Observe(SourceMeasurementKey key, int slot)
    {
        GetFlow(key.Flow).Observe(slot);
        GetSource(key).Observe(slot);
    }

    internal void Register(SourceMeasurementKey key)
    {
        GetFlow(key.Flow);
        GetSource(key);
    }

    internal void Record(SourceMeasurementKey key, int slot, double amount, float elapsed, bool harvest)
    {
        GetFlow(key.Flow).Add(slot, amount, elapsed);
        GetSource(key).Add(slot, amount, elapsed);
        if (!harvest || key.Instance == KPrefabID.InvalidInstanceID)
            return;
        if (!Harvests.TryGetValue(key, out var events))
            Harvests.Add(key, events = new List<HarvestSettlement>());
        var time = new SettlementTime(Cycle, elapsed);
        if (events.Count > 0 && events[^1].Time == time)
            events[^1] = new HarvestSettlement(time, events[^1].Amount + amount);
        else
            events.Add(new HarvestSettlement(time, amount));
    }
}

internal sealed class CycleTotals
{
    internal readonly int Cycle;
    internal readonly Dictionary<MeasurementKey, MeasurementTotals> Observations;
    internal readonly Dictionary<SourceMeasurementKey, MeasurementTotals> Sources;
    internal readonly Dictionary<SourceMeasurementKey, List<HarvestSettlement>> Harvests;
    internal readonly bool IncludesBreathing;
    internal readonly int ObservedSlots;
    internal readonly int ScopeRevision;
    internal bool HasCurrentScope => ScopeRevision == CycleMeasurements.WorldScopeRevision;
    internal bool IsComplete => ObservedSlots == CycleMeasurements.SamplesPerCycle;

    internal CycleTotals(MeasurementWindow window, int end = CycleMeasurements.SamplesPerCycle)
        : this(window, end, Summarize(window, end))
    {
    }

    private CycleTotals(MeasurementWindow window, int end,
        (Dictionary<MeasurementKey, MeasurementTotals> Flows, Dictionary<SourceMeasurementKey, MeasurementTotals> Sources) totals)
        : this(window.Cycle, end == CycleMeasurements.SamplesPerCycle ? window.ObservedSlots :
                Enumerable.Range(0, end).Count(window.Coverage.IsObserved), true,
            totals.Flows, totals.Sources,
            window.Harvests.Select(entry => (entry.Key, Events: entry.Value.Where(harvest =>
            {
                int slot = (int)(harvest.Time.Seconds / CycleMeasurements.SampleSpacing);
                return slot < end;
            }).ToList())).Where(entry => entry.Events.Count > 0).ToDictionary(entry => entry.Key, entry => entry.Events),
            window.ScopeRevision)
    {
    }

    internal CycleTotals(int cycle, int observedSlots, bool includesBreathing,
        Dictionary<MeasurementKey, MeasurementTotals> observations, Dictionary<SourceMeasurementKey, MeasurementTotals> sources,
        Dictionary<SourceMeasurementKey, List<HarvestSettlement>> harvests, int scopeRevision)
    {
        Cycle = cycle;
        ObservedSlots = observedSlots;
        IncludesBreathing = includesBreathing;
        ScopeRevision = scopeRevision;
        Observations = observations;
        Sources = sources;
        Harvests = harvests;
    }

    internal CycleTotals(int cycle, Dictionary<MeasurementKey, double> flows, bool includesBreathing, int observedSlots)
        : this(cycle, observedSlots, includesBreathing, flows.ToDictionary(entry => entry.Key, entry =>
            new MeasurementTotals(entry.Value, MeasurementCoverage.FirstSlots(observedSlots),
                entry.Value > 0 ? new SettlementTime(cycle, -1) : null,
                entry.Key.Flow == MeasuredFlow.GeyserOutput && entry.Value > 0, true)), new(), new(), scopeRevision: 0)
    {
    }

    private static (Dictionary<MeasurementKey, MeasurementTotals>, Dictionary<SourceMeasurementKey, MeasurementTotals>)
        Summarize(MeasurementWindow window, int end)
    {
        var sources = new Dictionary<SourceMeasurementKey, MeasurementTotals>(window.Sources.Count);
        var qualified = new Dictionary<MeasurementKey, MeasurementCoverage>();
        foreach (var (key, series) in window.Sources)
        {
            var totals = key.Flow.Qualify(series.Summarize(window.Cycle, end));
            if (key.Instance != KPrefabID.InvalidInstanceID)
                sources.Add(key, totals);

            if (!qualified.TryGetValue(key.Flow, out var mask))
                qualified.Add(key.Flow, mask = window.Coverage.Copy());
            var active = window.Lifetimes.GetValueOrDefault(key.Instance, SourceLifetime.FullCycle);
            // Slots outside the native lifetime contribute a known zero. Inside it, each registered scope needs evidence.
            mask.Require(totals.Coverage, active.FirstSlot, Math.Min(active.EndSlot, end));
        }

        var flows = new Dictionary<MeasurementKey, MeasurementTotals>(window.Flows.Count);
        foreach (var (key, series) in window.Flows)
        {
            var totals = key.Qualify(series.Summarize(window.Cycle, end, qualified.GetValueOrDefault(key)));
            if (totals.HasEvidence || qualified.ContainsKey(key))
                flows.Add(key, totals);
        }
        return (flows, sources);
    }
}
