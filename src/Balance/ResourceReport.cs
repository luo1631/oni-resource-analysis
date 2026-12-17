using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace OniResourceBalance;

internal enum FlowUnit { Kilograms, Units, Kilocalories, PlantGrowth, Kilojoules }

[Flags]
internal enum PlanBasis
{
    None = 0, Recipe = 1, CurrentConditions = 2, Capacity = 4, Queue = 8, LongRun = 16, ManualBatches = 64,
    NaturalTurnover = 128, TimedHarvest = 256, AutomaticBatches = 512, RepeatingOrder = 1024, ObservedInput = 2048,
    ObservedDemand = 4096, PerBatch = 8192, PerMeal = 16384, PerUse = 32768, PerHarvest = 65536, UnfundedCapacity = 131072
}

internal readonly record struct ResourceKey
{
    internal static readonly ResourceKey FoodEnergy = new("OniResourceBalance.FoodEnergy", FlowUnit.Kilocalories);
    internal static readonly ResourceKey GearOil = new("OniResourceBalance.GearOil", FlowUnit.Kilograms);
    internal static readonly ResourceKey Electricity = new("OniResourceBalance.Electricity", FlowUnit.Kilojoules);
    internal static readonly ResourceKey[] Defaults = {
        new("Water", FlowUnit.Kilograms), Electricity, new("Oxygen", FlowUnit.Kilograms)
    };

    internal readonly string Id;
    internal readonly FlowUnit Unit;

    internal ResourceKey(string id, FlowUnit unit)
    {
        Id = id;
        Unit = unit;
    }
}

internal readonly record struct FlowSource
{
    internal readonly string Id;
    internal readonly string Name;
    internal readonly string Recipe;
    internal readonly string Option;
    internal readonly string PrefabId;
    internal readonly string Room;
    internal readonly PlanBasis Basis;
    internal readonly string Detail;
    internal readonly GameObject Entity;

    internal FlowSource(string id, string name, string recipe = "", string option = "", string prefabId = "",
        string room = "", PlanBasis basis = PlanBasis.None, string detail = "", GameObject entity = null)
    {
        Id = id;
        Name = name;
        Recipe = recipe;
        Option = option;
        PrefabId = prefabId;
        Room = room;
        Basis = basis;
        Detail = detail;
        Entity = entity;
    }

    internal FlowSource WithRecipe(string recipe) => new(Id, Name, recipe, Option, PrefabId, Room, Basis, Detail, Entity);

    internal FlowSource WithOption(string option) => new(Id, Name, Recipe, option, PrefabId, Room, Basis, Detail, Entity);

    internal FlowSource WithBasis(PlanBasis basis) => new(Id, Name, Recipe, Option, PrefabId, Room, basis, Detail, Entity);

    internal FlowSource WithDetail(string detail) => new(Id, Name, Recipe, Option, PrefabId, Room, Basis, detail, Entity);

    internal FlowSource WithPrefab(string prefabId) => new(Id, Name, Recipe, Option, prefabId, Room, Basis, Detail, Entity);
}

internal sealed class FlowAmounts
{
    internal double Produced { get; private set; }
    internal double Consumed { get; private set; }
    internal double Net => PlanningMath.NetFlow(Produced, Consumed);
    private bool pendingOutput;
    private bool pendingInput;

    internal bool NeedsFormula(bool output) => output ? pendingOutput : pendingInput;

    internal void MarkMissing(bool output)
    {
        if (output)
            pendingOutput = true;
        else
            pendingInput = true;
    }

    internal void Add(double produced, double consumed)
    {
        Produced += produced;
        Consumed += consumed;
    }
}

internal sealed class ResourceRow(bool includeUnfundedInput = true)
{
    internal const double NetTolerance = 0.0005;
    internal readonly FlowAmounts Totals = new();
    internal readonly Dictionary<FlowSource, FlowAmounts> Sources = new();
    internal bool HasOptions { get; private set; }
    internal bool HasFabricatorRecipe;
    internal bool LacksModel => Sources.Count == 0 && !HasFabricatorRecipe;
    internal bool HasUnknownProduction => LacksModel || Totals.NeedsFormula(true);
    internal bool HasUnknownConsumption => LacksModel || Totals.NeedsFormula(false);
    private bool optionalOutput;
    private bool optionalInput;
    internal double? AvailableStock;
    internal double RepeatCapacityInput { get; private set; }
    internal double RepeatPlannedInput { get; private set; }
    internal double? TheoryProduced => !HasUnknownProduction || Totals.Produced > 0 ? Totals.Produced : null;
    internal double? TheoryConsumed => !HasUnknownConsumption || Totals.Consumed > 0 ? Totals.Consumed : null;
    internal double? TheoryNet => !HasUnknownProduction && !HasUnknownConsumption ? Totals.Net : null;
    internal double? DeficitRunway => TheoryNet is double net && net < 0 ? AvailableStock / -net : null;
    internal double UnsupportedOutput;
    internal double UnfundedInput { get; private set; }
    internal double? SupplyGap => TheoryNet.HasValue
        ? Math.Max(0, -PlanningMath.NetFlow(Math.Max(0, Totals.Produced - UnsupportedOutput), Totals.Consumed + UnfundedInput))
        : null;

    internal void AddRepeatInput(double capacity, double planned)
    {
        RepeatCapacityInput += Math.Max(capacity, planned);
        RepeatPlannedInput += planned;
        if (includeUnfundedInput)
            UnfundedInput += Math.Max(0, -PlanningMath.NetFlow(planned, capacity));
    }

    internal bool HasAlternative(bool output) => output ? optionalOutput : optionalInput;

    internal void AddUnquantified(FlowSource source, bool output)
    {
        Totals.MarkMissing(output);
        GetAmounts(source).MarkMissing(output);
    }

    internal void Add(FlowSource source, double amount, bool output)
    {
        double produced = output ? amount : 0;
        double consumed = output ? 0 : amount;
        GetAmounts(source).Add(produced, consumed);
        if (source.Option.Length == 0)
        {
            Totals.Add(produced, consumed);
        }
        else
        {
            // Repeating orders account for unfed capacity once per machine and material.
            if (includeUnfundedInput && !output &&
                (source.Basis & (PlanBasis.UnfundedCapacity | PlanBasis.RepeatingOrder)) == PlanBasis.UnfundedCapacity)
                UnfundedInput += amount;
            HasOptions = true;
            optionalOutput |= output;
            optionalInput |= !output;
        }
    }

    private FlowAmounts GetAmounts(FlowSource source)
    {
        if (!Sources.TryGetValue(source, out var amounts))
            Sources.Add(source, amounts = new FlowAmounts());
        return amounts;
    }
}

internal readonly struct MeasuredQuantity(double? amount, bool partial, bool estimated = false)
{
    internal readonly double? Amount = amount;
    internal readonly bool Partial = partial;
    internal readonly bool Estimated = estimated;

    internal MeasuredQuantity NetOf(MeasuredQuantity consumption) =>
        Amount is double produced && consumption.Amount is double consumed
            ? new MeasuredQuantity(PlanningMath.NetFlow(produced, consumed), Partial || consumption.Partial, Estimated || consumption.Estimated)
            : default;

    internal MeasuredQuantity WithPartialScope() => Amount > 0 ? new(Amount, true, Estimated) : default;
}

internal readonly struct ResourceAverage
{
    internal const int MinimumDemandCycles = 3;
    private readonly double total;
    internal readonly int Samples;
    internal readonly bool Estimated;
    internal double? Amount => Samples == 0 ? null : total / Samples;
    internal double? SustainedAmount => Samples >= MinimumDemandCycles && !Estimated ? Amount : null;
    internal MeasuredQuantity Reading => new(Amount, Samples < CycleMeasurements.AverageCycles, Estimated);

    private ResourceAverage(double total, int samples, bool estimated)
    {
        this.total = total;
        Samples = samples;
        Estimated = estimated;
    }

    internal ResourceAverage Add(double amount, bool estimated) => new(total + amount, Samples + 1, Estimated || estimated);
}

internal readonly struct ResourceReading(MeasuredQuantity produced, MeasuredQuantity consumed, MeasuredQuantity net)
{
    internal readonly MeasuredQuantity Produced = produced;
    internal readonly MeasuredQuantity Consumed = consumed;
    internal readonly MeasuredQuantity Net = net;
}

internal readonly struct CycleEvidence(MeasuredQuantity estimatedOutput, MeasuredQuantity estimatedInput,
    bool olderOutputScope, bool olderInputScope)
{
    internal readonly MeasuredQuantity EstimatedOutput = estimatedOutput;
    internal readonly MeasuredQuantity EstimatedInput = estimatedInput;
    internal readonly bool OlderOutputScope = olderOutputScope;
    internal readonly bool OlderInputScope = olderInputScope;
    internal bool HasEstimates => EstimatedOutput.Amount.HasValue || EstimatedInput.Amount.HasValue;
    internal bool HasOlderScope => OlderOutputScope || OlderInputScope;
}

internal sealed class BuildingComparison
{
    internal readonly FlowAmounts Theory = new();
    internal readonly FlowAmounts Conditional = new();
    internal PlanBasis TheoryBasis;
    internal PlanBasis ConditionalBasis;
    internal MeasurementSeries ProducedMeasurement;
    internal MeasurementSeries ConsumedMeasurement;
    internal MeasuredQuantity ActualProduced;
    internal MeasuredQuantity ActualConsumed;
    internal bool HasMeasurements => ActualProduced.Amount.HasValue || ActualConsumed.Amount.HasValue;
    internal bool HasTimeline => ProducedMeasurement != null || ConsumedMeasurement != null;

    internal MeasuredQuantity Measured(bool output) => output ? ActualProduced : ActualConsumed;

    internal void AddMeasurement(MeasurementSeries source, double scale, bool output)
    {
        if (output)
        {
            ProducedMeasurement ??= new MeasurementSeries();
            ProducedMeasurement.Merge(source, scale);
        }
        else
        {
            ConsumedMeasurement ??= new MeasurementSeries();
            ConsumedMeasurement.Merge(source, scale);
        }
    }
}

internal sealed class WorldReport
{
    internal readonly int Id;
    internal readonly string Name;
    internal readonly Dictionary<ResourceKey, ResourceRow> Resources = new();
    internal readonly Dictionary<ResourceKey, Dictionary<Tag, BuildingComparison>> Comparisons = new();
    internal readonly WorldHistory Records;
    internal readonly List<BuildingComplete> Sites = new();
    internal readonly List<BuildingComplete> Electrolyzers = new();
    internal readonly List<BuildingComplete> WaterPurifiers = new();
    private string[] filterMedia;
    internal string[] FilterMedia => filterMedia ??= ResourceCatalog.FindFilterMedia(WaterPurifiers);
    private PipeRoutes pipes;
    private int pipeFrame;
    // Production, diagnostics and tracing can share a scan in the same frame.
    // A later map action must see changes to valves, filters and pumps.
    internal PipeRoutes Pipes
    {
        get
        {
            int frame = Time.frameCount;
            if (pipes == null || pipeFrame != frame)
            {
                pipes = new PipeRoutes(Sites);
                pipeFrame = frame;
            }
            return pipes;
        }
    }
    private ResourceSearch search;
    internal ResourceSearch Search => search ??= new(this);
    private EquipmentIndex equipment;
    internal EquipmentIndex Equipment => equipment ??= new(this, PlannerSession.Measurements.Operations);
    internal StockBook Stocks;
    internal double CrewCalories, BreathingDemand;
    internal readonly MealForecast Meals = new();
    internal readonly Dictionary<ResourceKey, (double Time, double Amount)> NextHarvest = new();

    internal void RecordHarvest(ResourceKey key, double? cycles, double amount)
    {
        if (cycles is not double eta || !double.IsFinite(eta) || eta < 0 || !(amount > 0) || !double.IsFinite(amount)) return;
        if (NextHarvest.TryGetValue(key, out var prior))
        {
            if (prior.Time < eta) return;
            if (prior.Time == eta) amount += prior.Amount;
        }
        NextHarvest[key] = (eta, amount);
    }
    private readonly Dictionary<ResourceKey, SupplyTrend> trends = new();

    internal SupplyTrend Trend(ResourceKey key)
    {
        if (!trends.TryGetValue(key, out var trend))
        {
            var recent = Records.CycleReadings(key);
            var older = Records.Older?.Value?.CycleReadings(key);
            var stock = Stocks?.Read(key);
            trend = SupplyTrend.Analyze(Records.ReportCycle - 1,
                day => recent != null && recent.TryGetValue(day, out var r)
                    ? r : older?.GetValueOrDefault(day) ?? default,
                stock?.Now, stock?.Mean, stock?.Cycles ?? 0, Records.Period(key).Conflict);
            trends.Add(key, trend);
        }
        return trend;
    }
    internal readonly List<SupplyRoute> SupplyRoutes = new();
    private readonly Dictionary<(ResourceKey, int, int, int), SupplyStudy> studies = new();
    private ILookup<ResourceKey, SupplyRoute> producers;
    // Routes are complete before the first study, and live for one report only.
    internal ILookup<ResourceKey, SupplyRoute> Producers => producers ??= SupplyRoutes
        .Where(r => r.Valid && r.Source.Option == "" && r.Source.PrefabId?.StartsWith("Dev", StringComparison.Ordinal) != true)
        .SelectMany(r => r.Outputs.Keys.Select(key => (key, r))).ToLookup(p => p.key, p => p.r);

    internal SupplyStudy Study(ResourceKey key, int horizon, int percent = 100, int fieldPercent = 0)
    {
        var identity = (key, horizon, percent, fieldPercent);
        if (!studies.TryGetValue(identity, out var study))
        {
            if (studies.Count >= 16) studies.Clear();
            studies.Add(identity, study = SupplyStudy.Analyze(this, key, horizon, percent, fieldPercent));
        }
        return study;
    }
    internal readonly List<RanchReport> Ranches = new();
    internal readonly List<GameObject> Plants = new();
    internal readonly Dictionary<GameObject, double> NaturalDeathIn = new();
    internal readonly Dictionary<GameObject, List<HarvestTiming>> HarvestTimings = new();
    internal readonly Dictionary<GameObject, FabricatorWorkEstimate> FabricatorWork = new();
    internal readonly Dictionary<ResourceKey, HashSet<string>> FabricatorSources = new();
    internal Dictionary<ResourceKey, double> AmbientGasStock { get; set; }
    internal Lazy<SourceHistory> SourceHistory { get; set; }

    internal WorldReport(int id, string name) : this(new WorldHistory(id), name) { }

    internal WorldReport(WorldHistory records, string name)
    {
        Id = records.Id;
        Name = name;
        Records = records;
        foreach (var key in records.Keys) GetResource(key);
        foreach (var (key, tag, reading, output) in records.Sources)
        {
            var comparison = GetComparison(key, tag);
            if (output) comparison.ActualProduced = reading;
            else comparison.ActualConsumed = reading;
        }
    }

    internal void EnsureDefaultResources()
    {
        foreach (var key in ResourceKey.Defaults)
            GetResource(key);
    }

    internal void IncludeTrackedResource(ResourceKey key) => GetResource(key);

    internal void RegisterFabricatorSource(ResourceKey key, string prefabId, bool configured)
    {
        if (string.IsNullOrEmpty(key.Id))
            return;
        if (!FabricatorSources.TryGetValue(key, out var sources))
            FabricatorSources.Add(key, sources = new HashSet<string>(StringComparer.Ordinal));
        sources.Add(prefabId);
        if (Resources.TryGetValue(key, out var existing))
            existing.HasFabricatorRecipe = true;
        if (configured)
            GetResource(key);
    }

    internal void AddRepeatInput(ResourceKey key, double capacity, double planned) => GetResource(key).AddRepeatInput(capacity, planned);

    internal void Add(ResourceKey resource, FlowSource source, double amount, bool output = false, bool rollupFoodEnergy = true)
    {
        if (string.IsNullOrEmpty(resource.Id) || !(amount > 0) || double.IsInfinity(amount))
            return;

        GetResource(resource).Add(source, amount, output);
        if (rollupFoodEnergy && resource.Unit == FlowUnit.Kilocalories && resource != ResourceKey.FoodEnergy)
            GetResource(ResourceKey.FoodEnergy).Add(source, amount, output);
    }

    internal void AddUnquantifiedOutput(ResourceKey resource, FlowSource source) =>
        AddUnquantified(resource, source, true);

    internal void AddUnquantified(ResourceKey resource, FlowSource source, bool output)
    {
        if (string.IsNullOrEmpty(resource.Id))
            return;
        GetResource(resource).AddUnquantified(source, output);
        if (resource.Unit == FlowUnit.Kilocalories && resource != ResourceKey.FoodEnergy)
            GetResource(ResourceKey.FoodEnergy).AddUnquantified(source, output);
    }

    internal void AddComparison(ResourceKey resource, Tag prefab, double amount, bool output, bool conditional = false,
        PlanBasis basis = PlanBasis.None)
    {
        if (string.IsNullOrEmpty(resource.Id) || !prefab.IsValid || !(amount > 0) || double.IsInfinity(amount))
            return;

        AddComparisonToResource(resource, prefab, amount, output, conditional, basis);
        if (resource.Unit == FlowUnit.Kilocalories && resource != ResourceKey.FoodEnergy)
            AddComparisonToResource(ResourceKey.FoodEnergy, prefab, amount, output, conditional, basis);
    }

    internal void AddTimeline(ResourceKey resource, Tag prefab, MeasurementSeries series, double scale, bool output)
    {
        if (string.IsNullOrEmpty(resource.Id) || !prefab.IsValid || !(scale > 0 && double.IsFinite(scale)) ||
            (series.ObservedSlots == 0 && series.Total == 0))
            return;

        GetComparison(resource, prefab).AddMeasurement(series, scale, output);
        if (resource.Unit == FlowUnit.Kilocalories && resource != ResourceKey.FoodEnergy)
            GetComparison(ResourceKey.FoodEnergy, prefab).AddMeasurement(series, scale, output);
    }

    private void AddComparisonToResource(ResourceKey resource, Tag prefab, double amount, bool output, bool conditional,
        PlanBasis basis)
    {
        var comparison = GetComparison(resource, prefab);
        if (conditional)
            comparison.ConditionalBasis |= basis;
        else
            comparison.TheoryBasis |= basis;
        var amounts = conditional ? comparison.Conditional : comparison.Theory;
        amounts.Add(output ? amount : 0, output ? 0 : amount);
    }

    private BuildingComparison GetComparison(ResourceKey resource, Tag prefab)
    {
        GetResource(resource);
        if (!Comparisons.TryGetValue(resource, out var devices))
        {
            devices = new Dictionary<Tag, BuildingComparison>();
            Comparisons.Add(resource, devices);
        }
        if (!devices.TryGetValue(prefab, out var comparison))
        {
            comparison = new BuildingComparison();
            devices.Add(prefab, comparison);
        }

        return comparison;
    }

    private ResourceRow GetResource(ResourceKey resource)
    {
        if (!Resources.TryGetValue(resource, out var row))
        {
            // Only individual ingredients carry the demand from unfed orders. The calorie total
            // counts both sides of each food conversion at the rate it can actually support.
            row = new ResourceRow(resource != ResourceKey.FoodEnergy) { HasFabricatorRecipe = FabricatorSources.ContainsKey(resource) };
            Resources.Add(resource, row);
            search = null;
        }

        return row;
    }
}

internal sealed class ResourceReport(int cycle, float elapsedSeconds)
{
    internal readonly int Cycle = cycle;
    internal readonly float ElapsedSeconds = elapsedSeconds;
    internal readonly List<WorldReport> Worlds = new();
    private ColonyJournal journal;
    internal ColonyJournal Journal => journal ??= ColonyJournal.Read(ReportManager.Instance);

    internal void RefreshJournal() => journal = null;
}

internal static class PlanningMath
{
    internal static double NetFlow(double produced, double consumed)
    {
        // Native quantities enter the calculation as floats. Cancel only differences within their relative rounding precision.
        const double FloatUnitRoundoff = 1d / 16777216;
        double net = produced - consumed;
        return Math.Abs(net) <= Math.Min(produced, consumed) * FloatUnitRoundoff ? 0 : net;
    }

    internal const double SecondsPerCycle = 600;

    internal static double PerCycle(double ratePerSecond) => ratePerSecond * SecondsPerCycle;

    internal static double PerRecipe(double amount, double recipeSeconds) =>
        recipeSeconds > 0 ? PerCycle(amount / recipeSeconds) : 0;

    internal static double? CyclesToComplete(double progressLeft, double ratePerSecond)
    {
        if (progressLeft == 0)
            return 0;
        double perCycle = PerCycle(ratePerSecond);
        if (!(progressLeft > 0) || !(perCycle > 0) || double.IsInfinity(progressLeft) || double.IsInfinity(perCycle))
            return null;
        double cycles = progressLeft / perCycle;
        return double.IsInfinity(cycles) ? null : cycles;
    }

    internal static double Kilocalories(double calories) => calories / 1000;
    internal static double CycleEnergy(double watts) => PerCycle(watts) / 1000;
    internal static double AverageWatts(double kilojoules) => kilojoules * 1000 / SecondsPerCycle;

    internal static double TurbineWatts(double rated, double ratedFlow, double temperatureFlow, double ratedDifference)
    {
        double nominal = ratedFlow * ratedDifference;
        return nominal > 0 && rated > 0 ? Math.Max(0, Math.Min(rated, rated * temperatureFlow / nominal)) : 0;
    }

    internal static double SteamBatchPowerCeiling(double rated, double steamPerSecond, double stepSeconds)
    {
        double massPerStep = steamPerSecond * stepSeconds;
        if (!(massPerStep > 0))
            return 0;
        // SteamTurbine.EnergySim200ms consumes only when the steam store exceeds 0.1 kg.
        double stepsPerBatch = Math.Floor((double)0.1f / massPerStep) + 1;
        return rated / stepsPerBatch;
    }

    internal static bool NearlyEqual(double first, double second) =>
        Math.Abs(first - second) <= 1e-6 * Math.Max(Math.Abs(first), Math.Abs(second));

    internal static float Median(IEnumerable<float> samples)
    {
        var sorted = new List<float>(samples);
        sorted.Sort();
        int count = sorted.Count;
        return count == 0 ? 0 : (sorted[(count - 1) / 2] + sorted[count / 2]) / 2;
    }

}
