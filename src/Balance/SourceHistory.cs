using System;
using System.Collections.Generic;
using System.Linq;

namespace OniResourceBalance;

internal sealed class DailyMeasurement
{
    private MeasurementCoverage coverage;
    internal MeasurementCoverage Coverage => coverage ??= new();
    internal double Amount { get; private set; }
    internal bool Estimated { get; private set; }
    internal SettlementTime? Last { get; private set; }
    internal bool HasGap { get; private set; }
    internal bool HasComparableRate { get; private set; } = true;
    internal MeasuredQuantity Reading => Coverage.Slots > 0 && !HasGap || Amount > 0 ? new(Amount, HasGap, Estimated) : default;

    internal void Add(MeasurementTotals totals, double scale, bool requireCoverage = false)
    {
        Last = Latest(Last, totals.Last);
        if (requireCoverage && (totals.EventOnly || totals.UncertainCoverage || totals.Slots == 0 ||
            coverage?.Slots > 0 && !coverage.SameAs(totals.Coverage)))
        {
            HasComparableRate = false;
            return;
        }
        if (totals.Slots == CycleMeasurements.SamplesPerCycle)
            coverage = totals.Coverage.ForHistory();
        else
            Coverage.Include(totals.Coverage);
        HasGap |= totals.Slots < CycleMeasurements.SamplesPerCycle || totals.EventOnly || totals.UncertainCoverage;
        Amount += (requireCoverage ? totals.CoveredAmount : totals.Amount) * scale;
        Estimated |= totals.Estimated;
    }

    internal static SettlementTime? Latest(SettlementTime? first, SettlementTime? second)
    {
        if (!second.HasValue)
            return first;
        if (!first.HasValue || second.Value.GameSeconds > first.Value.GameSeconds ||
            (second.Value.GameSeconds == first.Value.GameSeconds && second.Value.HasTime))
            return second;
        return first;
    }
}

internal readonly record struct SourceHistoryKey
{
    internal readonly ResourceKey Resource;
    internal readonly string Prefab;
    internal readonly bool Output;
    internal readonly int Instance;
    internal readonly string Recipe;

    internal SourceHistoryKey(ResourceKey resource, string prefab, bool output,
        int instance = KPrefabID.InvalidInstanceID, string recipe = null)
    {
        Resource = resource;
        Prefab = prefab;
        Output = output;
        Instance = instance;
        Recipe = recipe ?? "";
    }
}

internal readonly struct SourceReading(double? rate, int slots, SettlementTime? last, bool estimated,
    int intervals = 0, int harvesters = 0, int expectedHarvesters = 0)
{
    internal readonly double? Rate = rate;
    internal readonly int Slots = slots;
    internal readonly SettlementTime? Last = last;
    internal readonly bool Estimated = estimated;
    internal readonly int Intervals = intervals;
    internal readonly int Harvesters = harvesters;
    internal readonly int ExpectedHarvesters = expectedHarvesters;
    internal bool HasEvidence => Rate.HasValue || Last.HasValue || ExpectedHarvesters > 0;
    internal SourceReading WithLast(SettlementTime? last) =>
        new(Rate, Slots, last, Estimated, Intervals, Harvesters, ExpectedHarvesters);
}

internal sealed class SourceHistory
{
    internal readonly IReadOnlyDictionary<ResourceKey, SourceReading> LivingHarvests;
    private readonly Dictionary<SourceHistoryKey, SourceReading> readings;
    private readonly Func<SourceHistoryKey, SettlementTime?> latest;
    private readonly ILookup<ResourceKey, string> prefabs;
    private readonly ILookup<int, SourceHistoryKey> instances;

    internal SourceHistory(Dictionary<SourceHistoryKey, SourceReading> readings, Func<SourceHistoryKey, SettlementTime?> latest,
        Dictionary<ResourceKey, SourceReading> livingHarvests)
    {
        LivingHarvests = livingHarvests;
        this.readings = readings;
        this.latest = latest;
        prefabs = readings.Where(item => item.Key.Instance == KPrefabID.InvalidInstanceID &&
                (item.Value.Last.HasValue || item.Value.Rate > 0))
            .Select(item => (item.Key.Resource, item.Key.Prefab)).Distinct()
            .ToLookup(item => item.Resource, item => item.Prefab);
        instances = readings.Where(item => item.Key.Instance != KPrefabID.InvalidInstanceID && item.Value.HasEvidence)
            .ToLookup(item => item.Key.Instance, item => item.Key);
    }

    internal SourceReading Read(SourceHistoryKey key)
    {
        var history = readings.GetValueOrDefault(key);
        return history.WithLast(DailyMeasurement.Latest(history.Last, latest?.Invoke(key)));
    }

    internal IEnumerable<string> Prefabs(ResourceKey key) => prefabs[key];

    internal IEnumerable<KeyValuePair<SourceHistoryKey, SourceReading>> ForInstance(int id) =>
        instances[id].Select(key => new KeyValuePair<SourceHistoryKey, SourceReading>(key, Read(key)));
}

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        // Source-level rates use complete harvest intervals for slow crops independently of the table's rolling mean.
        private const int LongHarvestCycles = 10;
        private MeasurementWindow indexedWindow;
        private int indexedWorld;
        private int indexedSlots;
        private readonly Dictionary<(ResourceKey Resource, Tag Prefab, bool Output, int Instance, string Recipe), SettlementTime>
            currentSettlements = new();

        private sealed class HistoryAccumulator
        {
            private double amount;
            private int slots;
            private bool estimated;
            private SettlementTime? last;

            internal void Add(DailyMeasurement day)
            {
                last = DailyMeasurement.Latest(last, day.Last);
                if (!day.HasComparableRate)
                    return;
                amount += day.Amount;
                slots += day.Coverage.Slots;
                estimated |= day.Estimated;
            }

            internal SourceReading Reading => new(slots > 0 ? amount * CycleMeasurements.SamplesPerCycle / slots : null,
                slots, last, estimated);
        }

        internal SourceHistory ReadSourceHistory(WorldReport report, IEnumerable<CycleTotals> history,
            Func<SourceHistoryKey, SettlementTime?> latest = null)
        {
            var days = history.ToDictionary(day => day.Cycle);
            var totals = new Dictionary<SourceHistoryKey, HistoryAccumulator>();
            var daily = new Dictionary<SourceHistoryKey, DailyMeasurement>();
            var conversions = new Dictionary<MeasurementKey, (ResourceKey Resource, double Scale, bool Output)>();
            var harvests = new Dictionary<SourceMeasurementKey, List<HarvestSettlement>>();
            HashSet<(Tag Prefab, ResourceKey Resource)> unassignedInputs = null;
            foreach (var day in days.Values)
            {
                daily.Clear();
                unassignedInputs = UnassignedInputs(day, report.Id).ToHashSet();
                foreach (var (flow, observation) in day.Observations)
                {
                    if (flow.WorldId == report.Id)
                        AddFlow(day, flow, observation);
                }
                foreach (var (source, observation) in day.Sources)
                {
                    if (source.Flow.WorldId != report.Id)
                        continue;
                    AddFlow(day, source.Flow, observation, source.Instance);
                    if (source.Recipe.Length > 0)
                        AddFlow(day, source.Flow, observation, source.Instance, source.Recipe);
                }
                foreach (var (source, events) in day.Harvests)
                {
                    if (source.Flow.WorldId != report.Id)
                        continue;
                    if (!harvests.TryGetValue(source, out var series))
                        harvests.Add(source, series = new List<HarvestSettlement>());
                    series.AddRange(events);
                }

                foreach (var (key, observation) in daily)
                {
                    if (!totals.TryGetValue(key, out var accumulated))
                        totals.Add(key, accumulated = new HistoryAccumulator());
                    accumulated.Add(observation);
                }
            }

            var result = totals.ToDictionary(entry => entry.Key, entry => entry.Value.Reading);
            var livingHarvests = new Dictionary<ResourceKey, SourceReading>();
            ApplyHarvestHistory(report, days, harvests, result, livingHarvests);
            return new SourceHistory(result, latest, livingHarvests);

            void AddFlow(CycleTotals day, MeasurementKey flow, MeasurementTotals observation,
                int instance = KPrefabID.InvalidInstanceID, string recipe = null)
            {
                if (flow.Flow == MeasuredFlow.GeyserOutput || observation.Estimated)
                    return;
                if (!conversions.TryGetValue(flow, out var units))
                    conversions.Add(flow, units = MeasurementResource(flow));
                var (resource, scale, output) = units;
                if (string.IsNullOrEmpty(resource.Id) || !(scale > 0 && double.IsFinite(scale)))
                    return;
                observation = QualifyPriorGrowth(day, flow, resource, observation);
                string prefab = flow.Building.ToString();
                Add(new SourceHistoryKey(resource, prefab, output, instance, recipe));
                if (resource.Unit == FlowUnit.Kilocalories && resource != ResourceKey.FoodEnergy)
                    Add(new SourceHistoryKey(ResourceKey.FoodEnergy, prefab, output, instance, recipe));

                void Add(SourceHistoryKey key)
                {
                    if (!daily.TryGetValue(key, out var reading))
                        daily.Add(key, reading = new DailyMeasurement());
                    var qualified = !output && unassignedInputs.Contains((flow.Building, key.Resource))
                        ? observation.WithUncertainCoverage() : observation;
                    reading.Add(qualified, scale, requireCoverage: true);
                }
            }
        }

        internal SettlementTime? ReadCurrentSettlement(int world, CycleMeasurements measurements, SourceHistoryKey key)
        {
            var window = measurements.CurrentWindow;
            int completed = measurements.CompletedSlots;
            if (window == null || completed == 0) return null;
            if (indexedWindow != window || indexedWorld != world || indexedSlots != completed)
            {
                currentSettlements.Clear();
                foreach (var (flow, series) in window.Flows)
                    Include(flow, series, KPrefabID.InvalidInstanceID, "");
                foreach (var (source, series) in window.Sources)
                    if (source.Instance != KPrefabID.InvalidInstanceID)
                        Include(source.Flow, series, source.Instance, source.Recipe);
                indexedWindow = window;
                indexedWorld = world;
                indexedSlots = completed;
            }
            return currentSettlements.TryGetValue((key.Resource, new Tag(key.Prefab), key.Output, key.Instance, key.Recipe),
                out var latest) ? latest : null;

            void Include(MeasurementKey flow, MeasurementSeries series, int instance, string recipe)
            {
                if (flow.WorldId != world || series.Total <= 0 || series.Latest(window.Cycle, completed) is not { } settled)
                    return;
                var (resource, _, output) = MeasurementResource(flow);
                if (string.IsNullOrEmpty(resource.Id)) return;
                Remember(resource);
                if (resource.Unit == FlowUnit.Kilocalories && resource != ResourceKey.FoodEnergy)
                    Remember(ResourceKey.FoodEnergy);

                void Remember(ResourceKey material)
                {
                    Store(material, "");
                    if (recipe.Length > 0) Store(material, recipe);
                }

                void Store(ResourceKey material, string order)
                {
                    var index = (material, flow.Building, output, instance, order);
                    if (!currentSettlements.TryGetValue(index, out var current) || current.Seconds < settled.Seconds)
                        currentSettlements[index] = settled;
                }
            }
        }

        private void ApplyHarvestHistory(WorldReport report, Dictionary<int, CycleTotals> days,
            Dictionary<SourceMeasurementKey, List<HarvestSettlement>> events, Dictionary<SourceHistoryKey, SourceReading> result,
            Dictionary<ResourceKey, SourceReading> livingHarvests)
        {
            var expected = new HashSet<SourceMeasurementKey>();
            foreach (var (entity, timings) in report.HarvestTimings)
            {
                if (entity == null || !entity.TryGetComponent<KPrefabID>(out var prefab) ||
                    prefab.InstanceID == KPrefabID.InvalidInstanceID ||
                    entity.GetComponent<Crop>()?.cropVal is not { renewable: true } crop)
                    continue;
                if (!(crop.cropDuration > LongHarvestCycles * PlanningMath.SecondsPerCycle) &&
                    !timings.Any(timing => timing.Interval > LongHarvestCycles))
                    continue;
                foreach (var product in crop.products)
                    expected.Add(new SourceMeasurementKey(new MeasurementKey(report.Id, prefab.PrefabTag,
                        new Tag(product.cropId), MeasuredFlow.Harvest), prefab.InstanceID, ""));
            }

            var livingGroups = expected.Select(key => (key.Flow.Building, key.Flow.Material)).ToHashSet();
            foreach (var source in events.Keys)
            {
                if (livingGroups.Contains((source.Flow.Building, source.Flow.Material)))
                    continue;
                var crop = Assets.TryGetPrefab(source.Flow.Building)?.GetComponent<Crop>()?.cropVal;
                if (crop is { renewable: true } && crop.cropDuration > LongHarvestCycles * PlanningMath.SecondsPerCycle)
                    expected.Add(source);
            }

            var groupKeys = expected.GroupBy(key => (key.Flow.Building, key.Flow.Material));
            foreach (var group in groupKeys)
            {
                var (resource, scale, _) = MeasurementResource(group.First().Flow);
                if (string.IsNullOrEmpty(resource.Id) || !(scale > 0 && double.IsFinite(scale)))
                    continue;
                int measured = 0;
                int intervals = 0;
                int expectedCount = group.Count();
                double rate = 0;
                string prefab = group.Key.Building.ToString();
                foreach (var source in group)
                {
                    var key = new SourceHistoryKey(resource, prefab, true, source.Instance);
                    var previous = result.GetValueOrDefault(key);
                    var (individual, count) = events.TryGetValue(source, out var harvests)
                        ? CompleteHarvestRate(days, source, harvests, scale) : (null, 0);
                    if (individual.HasValue)
                    {
                        measured++;
                        intervals += count;
                        rate += individual.Value;
                    }
                    result[key] = new SourceReading(individual, previous.Slots, previous.Last, false, count,
                        individual.HasValue ? 1 : 0, 1);
                }
                var family = new SourceHistoryKey(resource, prefab, true);
                var observed = result.GetValueOrDefault(family);
                result[family] = new SourceReading(measured > 0 ? rate : null, observed.Slots, observed.Last,
                    false, intervals, measured, expectedCount);
                if (livingGroups.Contains(group.Key))
                {
                    var previous = livingHarvests.GetValueOrDefault(resource);
                    int plants = previous.Harvesters + measured;
                    livingHarvests[resource] = new SourceReading(plants > 0 ? previous.Rate.GetValueOrDefault() + rate : null,
                        0, null, false, previous.Intervals + intervals, plants, previous.ExpectedHarvesters + expectedCount);
                }
            }
        }
    }

    internal static (double? Rate, int Intervals) CompleteHarvestRate(Dictionary<int, CycleTotals> days,
        SourceMeasurementKey source, IEnumerable<HarvestSettlement> harvests, double scale)
    {
        var events = harvests.GroupBy(item => item.Time).OrderBy(group => group.Key.GameSeconds)
            .Select(group => new HarvestSettlement(group.Key, group.Sum(item => item.Amount))).ToArray();
        double amount = 0;
        double duration = 0;
        int intervals = 0;
        for (int i = 1; i < events.Length; i++)
        {
            var start = events[i - 1].Time;
            var end = events[i].Time;
            double seconds = end.GameSeconds - start.GameSeconds;
            if (seconds <= 0)
                continue;
            bool covered = true;
            for (int cycle = start.Cycle; cycle <= end.Cycle; cycle++)
            {
                int first = cycle == start.Cycle ? (int)(start.Seconds / CycleMeasurements.SampleSpacing) : 0;
                int last = cycle == end.Cycle ? (int)(end.Seconds / CycleMeasurements.SampleSpacing) + 1 :
                    CycleMeasurements.SamplesPerCycle;
                if (!days.TryGetValue(cycle, out var day) || !day.Sources.TryGetValue(source, out var observed) ||
                    observed.EventOnly || observed.UncertainCoverage || !observed.Coverage.Contains(first, last))
                {
                    covered = false;
                    break;
                }
            }
            if (!covered)
                continue;
            amount += events[i].Amount * scale;
            duration += seconds;
            intervals++;
        }
        return (duration > 0 ? PlanningMath.PerCycle(amount / duration) : null, intervals);
    }
}
