using System;
using System.Collections.Generic;

namespace OniResourceBalance;

// Completed cycles only. A refresh can reuse this data without sharing live devices or projected amounts.
internal sealed class WorldHistory(int id)
{
    internal readonly int Id = id;
    internal int ReportCycle;
    internal CycleTotals[] Days = Array.Empty<CycleTotals>();
    internal CycleTotals ActualCycle;
    internal Lazy<WorldHistory> Older;
    internal Lazy<NativeInventoryHistory> NativeInventory;
    internal readonly Dictionary<ResourceKey, HashSet<string>> WeakChannels = new();
    internal readonly List<MaterialInputAudit> InputAudits = new();
    internal readonly Dictionary<ResourceKey, double> PumpedIntoPipes = new();
    internal readonly Dictionary<int, double> SteamStock = new();
    internal readonly Dictionary<int, double> SteamEstimates = new();
    internal readonly List<(ResourceKey Key, Tag Prefab, MeasuredQuantity Reading, bool Output)> Sources = new();

    private readonly Dictionary<ResourceKey, Series> rows = new();
    internal IEnumerable<ResourceKey> Keys => rows.Keys;

    private sealed class Series
    {
        internal Dictionary<int, ResourceReading> Readings;
        internal Dictionary<int, CycleEvidence> Evidence;
        internal PeriodBalance Period;
        internal ResourceAverage Produced, Consumed, Net;
    }

    private Series GetSeries(ResourceKey key)
    {
        if (!rows.TryGetValue(key, out var row)) rows.Add(key, row = new());
        return row;
    }

    internal void IncludeTrackedResource(ResourceKey key) => GetSeries(key);

    internal void AddCycleEvidence(ResourceKey key, int cycle, CycleEvidence evidence)
    {
        if (evidence.HasEstimates || evidence.HasOlderScope)
            (GetSeries(key).Evidence ??= new())[cycle] = evidence;
    }

    // Saved cycles are deduplicated at load and each resource is settled once per day.
    internal void AddCycleReading(ResourceKey key, int cycle, ResourceReading reading)
    {
        var row = GetSeries(key);
        (row.Readings ??= new()).Add(cycle, reading);
        row.Period.Include(reading);
        Add(ref row.Produced, reading.Produced);
        Add(ref row.Consumed, reading.Consumed);
        Add(ref row.Net, reading.Net);

        static void Add(ref ResourceAverage mean, MeasuredQuantity value)
        {
            if (!value.Estimated && !value.Partial && value.Amount is double amount)
                mean = mean.Add(amount, false);
        }
    }

    internal PeriodBalance Period(ResourceKey key) => rows.GetValueOrDefault(key)?.Period ?? default;
    internal IReadOnlyDictionary<int, ResourceReading> CycleReadings(ResourceKey key) => rows.GetValueOrDefault(key)?.Readings;
    internal CycleEvidence Evidence(ResourceKey key, int cycle) => rows.GetValueOrDefault(key)?.Evidence?.GetValueOrDefault(cycle) ?? default;
    internal ResourceAverage AverageNet(ResourceKey key) => rows.GetValueOrDefault(key)?.Net ?? default;
    internal ResourceAverage Average(ResourceKey key, bool output) =>
        rows.TryGetValue(key, out var row) ? output ? row.Produced : row.Consumed : default;

    internal ResourceReading Reading(ResourceKey key, bool history = false)
    {
        if (!rows.TryGetValue(key, out var row)) return default;
        if (history) return new(row.Produced.Reading, row.Consumed.Reading, row.Net.Reading);
        return ActualCycle is { } day ? row.Readings?.GetValueOrDefault(day.Cycle) ?? default : default;
    }
}
