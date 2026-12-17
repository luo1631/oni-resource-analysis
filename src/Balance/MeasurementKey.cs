using System;

namespace OniResourceBalance;

// Numeric IDs are part of both the save and the running experiment format.
internal enum MeasuredFlow
{
    Generated = 0,
    Consumed = 1,
    ConvertedOutput = 2,
    ConvertedInput = 3,
    RanchEgg = 4,
    Breathed = 5,
    FeederMeal = 6,
    CritterDrop = 7,
    GeyserOutput = 8,
    Harvest = 9,
    FabricatedInput = 10,
    FabricatedOutput = 11,
    ConverterInputCounter = 12,
    CrewMeal = 13,
    CritterSolidMeal = 14,
    GridDelivery = 15,
    PowerLoss = 16,
    WorkInput = 17,
    WorkOutput = 18,
    SpoilageInput = 19,
    SpoilageOutput = 20,
    PlantGrowthInput = 21,
    PlantGrowthOutput = 22,
    ExhaustOutput = 23,
    SublimationInput = 24,
    SublimationOutput = 25,
    CritterFluidMeal = 26,
    FuelInput = 27,
    FuelInputCounter = 28,
    PipeDiscard = 29,
    PumpedIntoPipe = 30,
    TransformedInput = 31,
    TransformedOutput = 32,
}

internal enum MeasurementBasis { Energy, Growth, Mass, Quantity, Audit }

internal readonly struct MeasurementRule(MeasurementBasis basis, bool output = false,
    MeasuredFlow? counter = null, bool settlement = false)
{
    internal readonly MeasurementBasis Basis = basis;
    internal readonly bool Output = output;
    internal readonly MeasuredFlow? Counter = counter;
    internal readonly bool Settlement = settlement;
    internal bool NeedsMaterial => Basis != MeasurementBasis.Energy;
    internal static MeasuredFlow CounterFor(MeasuredFlow flow) => For(flow).Counter ??
        throw new ArgumentException("The flow has no configured input counter.", nameof(flow));

    // Accounting basis, direction and optional input counter must agree at save and read time.
    internal static MeasurementRule For(MeasuredFlow flow) => flow switch
    {
        MeasuredFlow.Generated => new(MeasurementBasis.Energy, output: true),
        MeasuredFlow.Consumed or MeasuredFlow.GridDelivery or MeasuredFlow.PowerLoss => new(MeasurementBasis.Energy),
        MeasuredFlow.PlantGrowthInput => new(MeasurementBasis.Growth),
        MeasuredFlow.PlantGrowthOutput => new(MeasurementBasis.Growth, output: true),
        MeasuredFlow.ConvertedInput => new(MeasurementBasis.Mass, counter: MeasuredFlow.ConverterInputCounter),
        MeasuredFlow.PipeDiscard or MeasuredFlow.FeederMeal or MeasuredFlow.CritterSolidMeal or
            MeasuredFlow.CritterFluidMeal or MeasuredFlow.SublimationInput or MeasuredFlow.Breathed => new(MeasurementBasis.Mass),
        MeasuredFlow.CritterDrop or MeasuredFlow.Harvest or MeasuredFlow.ConvertedOutput or MeasuredFlow.GeyserOutput or
            MeasuredFlow.ExhaustOutput or MeasuredFlow.SublimationOutput => new(MeasurementBasis.Mass, output: true),
        MeasuredFlow.FuelInput => new(MeasurementBasis.Quantity, counter: MeasuredFlow.FuelInputCounter),
        MeasuredFlow.FabricatedInput or MeasuredFlow.CrewMeal or MeasuredFlow.WorkInput or
            MeasuredFlow.SpoilageInput => new(MeasurementBasis.Quantity),
        MeasuredFlow.FabricatedOutput or MeasuredFlow.RanchEgg or MeasuredFlow.WorkOutput or
            MeasuredFlow.SpoilageOutput => new(MeasurementBasis.Quantity, output: true),
        MeasuredFlow.TransformedInput => new(MeasurementBasis.Quantity, settlement: true),
        MeasuredFlow.TransformedOutput => new(MeasurementBasis.Quantity, output: true, settlement: true),
        // Counters and transfers reconcile existing readings. Counting them again would double the flow.
        MeasuredFlow.ConverterInputCounter or MeasuredFlow.FuelInputCounter or MeasuredFlow.PumpedIntoPipe => new(MeasurementBasis.Audit),
        _ => throw new ArgumentOutOfRangeException(nameof(flow))
    };
}

internal readonly record struct MeasurementKey
{
    internal readonly int WorldId;
    internal readonly Tag Building;
    internal readonly Tag Material;
    internal readonly MeasuredFlow Flow;
    internal readonly Tag ConfiguredMaterial;

    internal MeasurementKey(int worldId, Tag building, Tag material, MeasuredFlow flow, Tag configuredMaterial = default)
    {
        WorldId = worldId;
        Building = building;
        Material = material;
        Flow = flow;
        ConfiguredMaterial = configuredMaterial;
    }

    internal MeasurementKey InputCounter => new(WorldId, Building, ConfiguredMaterial, MeasurementRule.CounterFor(Flow));

    // Earlier saves covered feeder-only food and delivered electricity only.
    internal MeasurementTotals Qualify(MeasurementTotals totals) =>
        Flow is MeasuredFlow.FeederMeal or MeasuredFlow.Consumed ? totals.WithUncertainCoverage() : totals;
}
