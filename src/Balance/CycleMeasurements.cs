using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Klei.AI;

namespace OniResourceBalance;

internal sealed class CycleMeasurements
{
    internal const int SampleSpacing = 3;
    internal const int SamplesPerCycle = (int)PlanningMath.SecondsPerCycle / SampleSpacing;
    internal const int AverageCycles = 24;
    internal const int HistoryCycles = 64;
    internal const int WorldScopeRevision = 5;
    private const int ColonyObservationSlots = 10;
    internal static readonly Tag Oxygen = new("Oxygen");
    internal static readonly Tag PollutedOxygen = new("ContaminatedOxygen");

    private sealed class Device(BuildingComplete building, Generator generator, EnergyConsumer load, Battery battery, ElementConverter[] converters,
            ComplexFabricator fabricator, Tag byproduct, (Tag Material, MeasuredFlow Flow, bool Available)[] workScopes)
    {
        internal readonly BuildingComplete Building = building;
        internal readonly Tag Prefab = building.gameObject.PrefabID();
        internal readonly KPrefabID Source = building.GetComponent<KPrefabID>();
        internal readonly Generator Generator = generator;
        internal readonly EnergyConsumer Load = load;
        internal readonly Battery Battery = battery;
        internal readonly ElementConverter[] Converters = converters;
        internal readonly ComplexFabricator Fabricator = fabricator;
        internal readonly Tag Byproduct = byproduct;
        internal readonly (Tag Material, MeasuredFlow Flow, bool Available)[] WorkScopes = workScopes;
    }

    private readonly Dictionary<BuildingComplete, Device> devices = new();
    internal readonly OperationsMeter Operations = new();
    private GameRecipes.SettledCycles settledCycles;
    internal GameRecipes.SettledCycles Settled(int cycle)
    {
        if (settledCycles?.Cycle != cycle) settledCycles = new(cycle, this);
        return settledCycles;
    }
    private readonly Dictionary<KMonoBehaviour, Device> owners = new();
    private readonly Dictionary<MinionIdentity, (OxygenBreather Breather, Tag Prefab,
        KPrefabID Source, Action<SimHashes, float, float, byte, int> Consumed)> breathers = new();
    private readonly List<ElementConverter> converters = new();
    private readonly Queue<CycleTotals> recentCycles = new(HistoryCycles);
    private readonly Queue<NativeInventoryBoundary> inventoryHistory = new(AverageCycles + 1);
    private readonly HashSet<SourceMeasurementKey> periodicScopes = new();
    private bool scopesChanged;
    private readonly Dictionary<int, HashSet<string>> knownRecipes = new();
    private readonly Dictionary<int, Dictionary<(MeasuredFlow Flow, Tag Configured), HashSet<Tag>>> knownInputs = new();
    private readonly Dictionary<(int World, Tag Prefab), HashSet<Tag>> knownCrewMeals = new();
    private readonly Dictionary<Tag, bool> concreteMaterials = new();
    private readonly Dictionary<Tag, double?> originalGrowthMaxima = new();
    private readonly Dictionary<Tag, bool> sourcePrefabs = new();
    private readonly HashSet<(string File, int Line)> reportedObservationFailures = new();
    private readonly Action<object> collectSample;
    private MeasurementWindow current;
    private ResourceBalanceSaveHistory history;
    private GameClock clock;
    private SchedulerHandle pendingSample;
    private int nextSlot;
    private int firstNewInstance;
    private bool jumping;

    internal MeasurementWindow Previous { get; private set; }
    internal MeasurementWindow CurrentWindow => IsCollecting ? current : null;
    internal int CompletedSlots => clock == null ? 0 :
        Math.Min(SamplesPerCycle, Math.Max(0, (int)(clock.GetTimeSinceStartOfCycle() / SampleSpacing)));
    internal IEnumerable<CycleTotals> CompletedHistory => recentCycles;
    internal IEnumerable<CycleTotals> RecentCycles => clock == null ? recentCycles :
        recentCycles.Where(day => day.Cycle >= clock.GetCycle() - AverageCycles);
    internal IEnumerable<NativeInventoryBoundary> InventoryHistory => inventoryHistory;
    internal IEnumerable<CycleTotals> SourceHistory()
    {
        foreach (var day in recentCycles)
            yield return day;
        if (clock != null && current?.Cycle == clock.GetCycle())
        {
            int complete = CompletedSlots;
            if (complete > 0 && current.HasReadings)
                yield return new CycleTotals(current, Math.Min(complete, SamplesPerCycle));
        }
    }
    internal bool IsCollecting
    {
        get
        {
            if (jumping || current == null || clock == null)
                return false;
            // A native settlement in an earlier NewDay listener already belongs to the new cycle.
            if (current.Cycle != clock.GetCycle())
                Advance();
            return true;
        }
    }

    internal CycleMeasurements() => collectSample = TakeSample;

    internal void Begin(GameClock gameClock, ResourceBalanceSaveHistory savedHistory)
    {
        clock = gameClock;
        history = savedHistory;
        Operations.Begin(clock, history?.Experiments);
        firstNewInstance = KPrefabID.NextUniqueID;
        if (history != null)
        {
            foreach (var boundary in history.ReadInventory(clock.GetCycle()))
                inventoryHistory.Enqueue(boundary);
            foreach (var cycle in history.Read(clock.GetCycle()))
            {
                recentCycles.Enqueue(cycle);
                foreach (var flow in cycle.Observations.Keys)
                    RememberCrewMeal(flow);
                foreach (var (source, totals) in cycle.Sources)
                    RememberSource(source, totals.Amount > 0);
            }
        }
        Components.BuildingCompletes.OnAdd += OnBuildingAdded;
        Components.BuildingCompletes.OnRemove += OnBuildingRemoved;
        foreach (var building in Components.BuildingCompletes.Items)
            Track(building);
        Operations.ScheduleBoundary();
        Components.LiveMinionIdentities.OnAdd += OnMinionAdded;
        Components.LiveMinionIdentities.OnRemove += OnMinionRemoved;
        foreach (var minion in Components.LiveMinionIdentities.Items)
            TrackBreather(minion);

        int restoredSlot = 0;
        var checkpoint = history?.ReadCheckpoint(clock.GetCycle(), clock.GetTimeSinceStartOfCycle(), out restoredSlot);
        if (checkpoint == null)
            StartWindow(atBoundary: false);
        else
        {
            current = checkpoint;
            nextSlot = restoredSlot;
            foreach (var flow in current.Flows.Keys)
                RememberCrewMeal(flow);
            foreach (var (source, series) in current.Sources)
                RememberSource(source, series.Total > 0);
            ScheduleNextSample();
        }
    }

    internal void End()
    {
        CancelSample();
        if (clock != null)
        {
            Components.BuildingCompletes.OnAdd -= OnBuildingAdded;
            Components.BuildingCompletes.OnRemove -= OnBuildingRemoved;
            Components.LiveMinionIdentities.OnAdd -= OnMinionAdded;
            Components.LiveMinionIdentities.OnRemove -= OnMinionRemoved;
        }
        clock = null;
        history = null;
        Operations.End();
        devices.Clear();
        owners.Clear();
        foreach (var device in breathers.Values)
            device.Breather.onBreathableGasConsumed -= device.Consumed;
        breathers.Clear();
        converters.Clear();
        settledCycles = null;
        recentCycles.Clear();
        inventoryHistory.Clear();
        periodicScopes.Clear();
        knownRecipes.Clear();
        knownInputs.Clear();
        knownCrewMeals.Clear();
        concreteMaterials.Clear();
        originalGrowthMaxima.Clear();
        sourcePrefabs.Clear();
        reportedObservationFailures.Clear();
        current = Previous = null;
        jumping = false;
    }

    private void CancelSample()
    {
        if (pendingSample.IsValid)
            pendingSample.ClearScheduler();
        pendingSample = default;
    }

    internal void Advance()
    {
        if (clock == null)
            return;
        int cycle = clock.GetCycle();
        if (current?.Cycle == cycle)
            return;

        settledCycles = null;
        SceneInventoryIndex.Prune();
        var outgoing = current;
        CancelSample();
        StartWindow(atBoundary: !jumping);
        Operations.CheckBoundary();
        bool rewound = outgoing != null && cycle < outgoing.Cycle;
        if (rewound)
        {
            recentCycles.Clear();
            inventoryHistory.Clear();
        }
        while (recentCycles.Count > 0 && recentCycles.Peek().Cycle < cycle - HistoryCycles)
            recentCycles.Dequeue();
        Previous = outgoing?.Cycle == cycle - 1 && outgoing.HasReadings ? outgoing : null;
        var settled = Previous == null ? null : new CycleTotals(Previous);
        history?.CompleteCycle(cycle, settled, rewound);
        if (settled != null)
            recentCycles.Enqueue(settled);

        while (inventoryHistory.Count > 0 && inventoryHistory.Peek().Cycle < cycle - AverageCycles)
            inventoryHistory.Dequeue();
        float elapsed = clock.GetTimeSinceStartOfCycle();
        if (!jumping && elapsed >= 0 && elapsed < SampleSpacing &&
            NativeObservation.Capture((cycle, elapsed), static boundary =>
                NativeInventoryBoundary.Capture(boundary.cycle, boundary.elapsed)) is { } stock)
            inventoryHistory.Enqueue(stock);
    }

    internal void ReportObservationFailure(string file, int line, Exception error)
    {
        int slot = ActiveSlot();
        if (slot >= 0)
            current.RejectSlot(slot);
        if (Operations.Running)
            Operations.Log.Current.Gaps++;
        if (reportedObservationFailures.Add((file, line)))
            UnityEngine.Debug.LogWarning($"[OniResourceBalance] Observation failed at {file}:{line}. " + error);
    }

    private int ActiveSlot()
    {
        if (clock == null || current == null || current.Cycle != clock.GetCycle())
            return -1;
        float elapsed = clock.GetTimeSinceStartOfCycle();
        return elapsed >= 0 && elapsed < PlanningMath.SecondsPerCycle ? (int)(elapsed / SampleSpacing) : -1;
    }

    internal void RecordPresence(KPrefabID source, bool present)
    {
        int instance = source.InstanceID;
        if (instance < 0 || present && instance < firstNewInstance)
            return;
        var prefab = source.PrefabTag;
        if (!sourcePrefabs.TryGetValue(prefab, out bool tracked))
            sourcePrefabs.Add(prefab, tracked = source.HasTag(GameTags.Creature) || source.HasTag(GameTags.Plant) ||
                source.TryGetComponent<MinionIdentity>(out _) || source.TryGetComponent<BuildingComplete>(out _) ||
                source.TryGetComponent<Geyser>(out _) || source.TryGetComponent<ObserveMarineVent>(out _));
        int slot = tracked ? ActiveSlot() : -1;
        if (slot >= 0)
        {
            scopesChanged = true;
            current.SetPresence(instance, slot, present);
        }
    }

    internal void SaveCheckpoint(ResourceBalanceSaveHistory target)
    {
        if (target == history && clock != null)
        {
            target.StoreInventory(inventoryHistory);
            if (current?.Cycle == clock.GetCycle() && !jumping)
                target.WriteCheckpoint(current, clock.GetTimeSinceStartOfCycle(), nextSlot);
        }
    }

    internal void BeginTimeJump()
    {
        Operations.Interrupt();
        if (current != null)
        {
            int slot = (int)(clock.GetTimeSinceStartOfCycle() / SampleSpacing);
            if (slot >= 0 && slot < SamplesPerCycle)
                current.InvalidateSlot(slot);
        }
        jumping = true;
        CancelSample();
    }

    internal void EndTimeJump()
    {
        jumping = false;
        if (current == null)
            return;

        nextSlot = Math.Max(nextSlot, FirstWholeSlot());
        ScheduleNextSample();
    }

    private void StartWindow(bool atBoundary)
    {
        current = new MeasurementWindow(clock.GetCycle());
        periodicScopes.Clear();
        nextSlot = atBoundary ? 0 : FirstWholeSlot();
        ScheduleNextSample();
    }

    private int FirstWholeSlot()
    {
        float elapsed = clock.GetTimeSinceStartOfCycle();
        return Math.Max(0, (int)Math.Ceiling(elapsed / SampleSpacing));
    }

    private float NextSampleTime => (nextSlot + 0.5f) * SampleSpacing;

    private void ScheduleNextSample()
    {
        if (jumping || nextSlot >= SamplesPerCycle || GameScheduler.Instance == null)
            return;
        float delay = Math.Max(0, NextSampleTime - clock.GetTimeSinceStartOfCycle());
        pendingSample = GameScheduler.Instance.Schedule("Resource balance observation", delay, collectSample);
    }

    private void TakeSample(object _)
    {
        pendingSample = default;
        if (jumping || current == null || current.Cycle != clock.GetCycle())
            return;

        float elapsed = clock.GetTimeSinceStartOfCycle();
        nextSlot = Math.Max(nextSlot, (int)(elapsed / SampleSpacing));
        if (nextSlot < SamplesPerCycle && elapsed >= NextSampleTime - 0.01f)
        {
            try
            {
                bool scanColony = scopesChanged || periodicScopes.Count == 0 || nextSlot % ColonyObservationSlots == 0;
                if (scanColony)
                {
                    scopesChanged = false;
                    periodicScopes.Clear();
                }
                ObserveDevices(scanColony);
                if (scanColony)
                {
                    ObserveRanches();
                    ObserveBreathers();
                    ObserveCrewMeals();
                    ObserveNaturalSources();
                }
                foreach (var scope in periodicScopes)
                    current.Observe(scope, nextSlot);
                current.ObserveSlot(nextSlot);
            }
            catch (Exception error)
            {
                current.RejectSlot(nextSlot);
                ReportObservationFailure(nameof(TakeSample), 0, error);
            }
            try { Operations.Sample(); }
            catch (Exception error)
            {
                Operations.Interrupt();
                if (reportedObservationFailures.Add((nameof(Operations.Sample), 0)))
                    UnityEngine.Debug.LogWarning("[OniResourceBalance] Device status sample failed. " + error);
            }
            nextSlot++;
        }
        ScheduleNextSample();
    }

    private void ObserveDevices(bool scanColony)
    {
        foreach (var device in devices.Values)
        {
            var building = device.Building;
            if (building == null || !building.isActiveAndEnabled)
                continue;

            int worldId = building.GetMyWorldId();
            if (worldId < 0)
                continue;

            var prefab = device.Prefab;
            if (device.Generator != null && device.Generator.isSpawned)
            {
                ObserveNow(worldId, prefab, default, MeasuredFlow.Generated, device.Source);
                if (device.Generator is EnergyGenerator fuelled)
                    ObserveFuel(worldId, prefab, fuelled, device.Source);
            }
            if (device.Generator != null && device.Generator.isSpawned ||
                device.Battery != null && device.Battery.isSpawned && device.Battery.joulesLostPerSecond > 0)
                ObserveNow(worldId, prefab, default, MeasuredFlow.PowerLoss, device.Source);
            if (device.Load != null && device.Load.isSpawned)
                ObserveNow(worldId, prefab, default, MeasuredFlow.GridDelivery, device.Source);
            if (scanColony && device.Fabricator != null && device.Fabricator.isSpawned)
                ObserveFabricator(worldId, prefab, device.Fabricator, device.Source);
            if (device.Byproduct.IsValid)
                ObserveNow(worldId, prefab, device.Byproduct, MeasuredFlow.ConvertedOutput, device.Source);
            foreach (var (material, flow, available) in device.WorkScopes)
                ObserveNow(worldId, prefab, material, flow, device.Source, available);
            foreach (var converter in device.Converters)
            {
                if (converter == null || !converter.isSpawned)
                    continue;

                if (converter.consumedElements != null)
                {
                    foreach (var input in converter.consumedElements)
                    {
                        if (input.Accumulator.IsValid() && input.Tag.IsValid)
                            ObserveConfiguredInput(worldId, device.Prefab, device.Source, input.Tag,
                                MeasuredFlow.ConvertedInput, MeasureConversions.Available);
                    }
                }
                if (converter.outputElements != null)
                {
                    foreach (var output in converter.outputElements)
                    {
                        if (output.accumulator.IsValid() && ElementLoader.FindElementByHash(output.elementHash) is Element element)
                            ObserveNow(worldId, prefab, element.tag, MeasuredFlow.ConvertedOutput, device.Source, MeasureConversions.Available);
                    }
                }
            }
        }
    }

    private void ObserveConfiguredInput(int world, Tag prefab, KPrefabID source, Tag configured, MeasuredFlow flow, bool available)
    {
        ObserveNow(world, prefab, configured, MeasurementRule.CounterFor(flow), source, available);
        if (!available)
            return;
        if (!concreteMaterials.TryGetValue(configured, out bool concrete))
            concreteMaterials.Add(configured, concrete = GameRecipes.IsNativeMaterial(configured));
        if (concrete)
            Register(configured);
        if (source != null && knownInputs.TryGetValue(source.InstanceID, out var groups) &&
            groups.TryGetValue((flow, configured), out var materials))
            foreach (var tag in materials)
                Register(tag);

        void Register(Tag material) => current.Register(Identify(world, prefab, material,
            flow, source, configuredMaterial: configured));
    }

    private void ObserveFabricator(int world, Tag prefab, ComplexFabricator fabricator, KPrefabID source)
    {
        int instance = source != null ? source.InstanceID : KPrefabID.InvalidInstanceID;
        foreach (var recipe in fabricator.GetRecipes())
        {
            bool selected = recipe == fabricator.CurrentWorkingOrder || fabricator.IsRecipeQueued(recipe);
            if (selected)
                RememberRecipe(instance, recipe.id);
            // After seeing a recipe on this station, its idle time is also observable.
            if (!selected && knownRecipes.GetValueOrDefault(instance)?.Contains(recipe.id) != true)
                continue;

            if (MeasureFabrication.MeasuresInputs)
                foreach (var ingredient in recipe.ingredients)
                    if (!ingredient.doNotConsume)
                    {
                        var material = ingredient.material;
                        if (ElementLoader.FindElementByTag(material) != null || Assets.TryGetPrefab(material) != null)
                            Observe(world, prefab, material, MeasuredFlow.FabricatedInput, source, recipe.id);
                    }

            foreach (var result in recipe.results)
            {
                if (result.inheritElement)
                    continue;
                var material = result.material;
                var channel = MeasureFabrication.OutputChannel(material);
                if (channel == MeasuredFlow.ConvertedOutput ? MeasureFabrication.MeasuresLiquids : Assets.TryGetPrefab(material) != null)
                    Observe(world, prefab, material, channel, source, recipe.id);
            }
        }
    }

    private void RememberRecipe(int instance, string recipe)
    {
        if (instance == KPrefabID.InvalidInstanceID || string.IsNullOrEmpty(recipe))
            return;
        if (!knownRecipes.TryGetValue(instance, out var known))
            knownRecipes.Add(instance, known = new HashSet<string>(StringComparer.Ordinal));
        known.Add(recipe);
    }

    private void RememberSource(SourceMeasurementKey source, bool settled)
    {
        RememberRecipe(source.Instance, source.Recipe);
        var flow = source.Flow;
        RememberCrewMeal(flow);
        if (!settled || !flow.ConfiguredMaterial.IsValid || flow.ConfiguredMaterial == flow.Material ||
            source.Instance == KPrefabID.InvalidInstanceID)
            return;
        if (!knownInputs.TryGetValue(source.Instance, out var groups))
            knownInputs.Add(source.Instance, groups = new());
        if (!groups.TryGetValue((flow.Flow, flow.ConfiguredMaterial), out var tags))
            groups.Add((flow.Flow, flow.ConfiguredMaterial), tags = new());
        tags.Add(flow.Material);
    }

    private void RememberCrewMeal(MeasurementKey flow)
    {
        if (flow.Flow != MeasuredFlow.CrewMeal)
            return;
        var key = (flow.WorldId, flow.Building);
        if (!knownCrewMeals.TryGetValue(key, out var foods))
            knownCrewMeals.Add(key, foods = new());
        foods.Add(flow.Material);
    }

    private void ObserveCrewMeals()
    {
        if (knownCrewMeals.Count == 0)
            return;
        foreach (var minion in Components.LiveMinionIdentities.Items)
        {
            if (minion == null || !minion.TryGetComponent<KPrefabID>(out var source))
                continue;
            int world = minion.GetMyWorldId();
            if (knownCrewMeals.TryGetValue((world, source.PrefabTag), out var foods))
                foreach (var food in foods)
                    Observe(world, source.PrefabTag, food, MeasuredFlow.CrewMeal, source);
        }
    }

    private void ObserveFuel(int worldId, Tag prefab, EnergyGenerator generator, KPrefabID source)
    {
        foreach (var input in generator.formula.inputs ?? Array.Empty<EnergyGenerator.InputItem>())
        {
            if (input.consumptionRate > 0 && input.tag.IsValid)
                ObserveConfiguredInput(worldId, prefab, source, input.tag, MeasuredFlow.FuelInput, MeasureFuel.Available);
        }
        foreach (var output in generator.formula.outputs ?? Array.Empty<EnergyGenerator.OutputItem>())
        {
            if (output.creationRate > 0 && ElementLoader.FindElementByHash(output.element) is Element element)
                ObserveNow(worldId, prefab, element.tag, MeasuredFlow.ConvertedOutput, source);
        }
    }

    private void ObserveRanches()
    {
        foreach (var brain in Components.Brains.Items)
        {
            if (brain is not CreatureBrain creature || !GameRecipes.IsLiveCritter(creature))
                continue;
            int worldId = creature.GetMyWorldId();
            int cell = Grid.PosToCell(creature);
            if (worldId < 0 || !Grid.IsValidCell(cell) || !Grid.IsVisible(cell))
                continue;
            var adult = GameRecipes.AdultCritter(creature);
            var source = creature.GetComponent<KPrefabID>();
            if (creature.GetSMI<ScaleGrowthMonitor.Instance>() is { } scale)
                Observe(worldId, adult, scale.def.itemDroppedOnShear, MeasuredFlow.CritterDrop, source);
            if (creature.GetSMI<WellFedShearable.Instance>() is { } fed)
                Observe(worldId, adult, fed.def.itemDroppedOnShear, MeasuredFlow.CritterDrop, source);
            if (creature.GetSMI<ElementGrowthMonitor.Instance>() is { } element)
                Observe(worldId, adult, element.def.itemDroppedOnShear, MeasuredFlow.CritterDrop, source);
            if (creature.GetSMI<MoltDropperMonitor.Instance>() is { } molt && molt.def.massToDrop > 0)
                Observe(worldId, adult, new Tag(molt.def.onGrowDropID), MeasuredFlow.CritterDrop, source);
            var milk = (IMilkable)creature.GetSMI<MilkProductionMonitor.Instance>() ?? creature.GetSMI<FertilityShearable.Instance>();
            if (milk != null &&
                ElementLoader.FindElementByHash(milk.GetMilkElement()) is Element milkElement)
                Observe(worldId, adult, milkElement.tag, MeasuredFlow.CritterDrop, source);
            if (creature.GetComponent<Butcherable>()?.drops is { } drops)
                foreach (var drop in drops)
                    if (drop.Value > 0)
                        Observe(worldId, adult, new Tag(drop.Key), MeasuredFlow.CritterDrop, source);
            var diet = creature.GetSMI<CreatureCalorieMonitor.Instance>()?.stomach?.diet;
            bool hasSolidSettlement = creature.GetSMI<SolidConsumerMonitor.Instance>() != null;
            if (diet != null)
                foreach (var info in diet.infos)
                {
                    if (MeasureExcretion.Available && info.producedElement.IsValid &&
                        info.ConvertConsumptionMassToProducedMass(1) > 0)
                        Observe(worldId, adult, info.producedElement, MeasuredFlow.CritterDrop, source);
                    if (hasSolidSettlement && info.foodType == Diet.Info.FoodType.EatSolid)
                        foreach (var food in info.consumedTags)
                            Observe(worldId, adult, food, MeasuredFlow.CritterSolidMeal, source);
                }
            foreach (var food in MeasureFluidMeals.Materials(creature.GetSMI<GasAndLiquidConsumerMonitor.Instance>()?.def))
                Observe(worldId, adult, food, MeasuredFlow.CritterFluidMeal, source);
            if (GameRecipes.StableRoom(creature) == null)
                continue;

            var fertility = creature.GetSMI<FertilityMonitor.Instance>();
            var definition = fertility?.def ?? Assets.TryGetPrefab(adult)?.GetDef<FertilityMonitor.Def>();
            if (definition == null)
                continue;

            ObserveEgg(definition.eggPrefab);
            if ((fertility?.breedingChances ?? definition.initialBreedingWeights) is { } chances)
            {
                foreach (var chance in chances)
                    ObserveEgg(chance.egg);
            }

            void ObserveEgg(Tag egg)
            {
                if (egg.IsValid)
                    Observe(worldId, adult, egg, MeasuredFlow.RanchEgg, source);
            }
        }
    }

    internal void RecordRanchEgg(CreatureBrain creature, Tag egg)
    {
        if (IsCollecting && egg.IsValid && GameRecipes.StableRoom(creature) != null)
            Add(creature.GetMyWorldId(), GameRecipes.AdultCritter(creature), egg, MeasuredFlow.RanchEgg, 1, creature.GetComponent<KPrefabID>());
    }

    internal void RecordCritterMass(CreatureBrain creature, Tag material, double mass, MeasuredFlow flow)
    {
        if (IsCollecting && creature != null && material.IsValid && mass > 0 && !double.IsInfinity(mass))
            Add(creature.GetMyWorldId(), GameRecipes.AdultCritter(creature), material, flow, mass, creature.GetComponent<KPrefabID>());
    }

    private void ObserveNaturalSources()
    {
        foreach (var world in ClusterManager.Instance.WorldContainers)
        {
            if (world == null)
                continue;
            foreach (var geyser in Components.Geysers.GetItems(world.id))
            {
                if (geyser != null && geyser.TryGetComponent<ElementEmitter>(out var emitter))
                    Observe(world.id, geyser.gameObject.PrefabID(), GeyserMaterial(geyser, emitter), MeasuredFlow.GeyserOutput,
                        geyser.GetComponent<KPrefabID>());
            }
            foreach (var plot in Components.PlantablePlots.GetItems(world.id))
                if (plot != null && plot.ValidPlant && plot.plant != null && IsVisible(plot.plant.gameObject))
                    ObservePlant(world.id, plot.plant);
        }
        foreach (var observed in ObserveMarineVent.Instances)
            if (observed != null && IsVisible(observed.gameObject) &&
                observed.GetSMI<UnderwaterVent.Instance>() is { } vent &&
                MarineVentRecipes.SettlementSource(vent) is { } source)
            {
                int world = source.GetMyWorldId();
                var data = vent.def.data;
                if (data.BubbleMassRate > 0 && ElementLoader.FindElementByHash(data.BubbleElement) is Element gas)
                    Observe(world, source.PrefabTag, gas.tag, MeasuredFlow.ConvertedOutput, source);
                if (data.SolidMass > 0 && ElementLoader.FindElementByHash(data.SolidElement) is Element solid)
                    Observe(world, source.PrefabTag, solid.tag, MeasuredFlow.ConvertedOutput, source);
                if (source.GetSMI<UnderwaterVentDrill.Instance>() is { } drill && drill.def.DiamondConsumptionRate > 0)
                    Observe(world, source.PrefabTag, drill.def.DiamondTag, MeasuredFlow.ConvertedInput, source);
            }
    }

    private void ObservePlant(int world, KPrefabID plant)
    {
        bool directlyEdible = plant.TryGetComponent<DirectlyEdiblePlant_Growth>(out _);
        bool branchEdible = plant.TryGetComponent<DirectlyEdiblePlant_TreeBranches>(out _);
        if (directlyEdible || branchEdible || plant.GetSMI<SeaTreeRoot.Instance>() != null)
            Observe(world, plant.PrefabTag, plant.PrefabTag, MeasuredFlow.PlantGrowthOutput, plant);
        if (directlyEdible || branchEdible)
            Observe(world, plant.PrefabTag, plant.PrefabTag, MeasuredFlow.PlantGrowthInput, plant,
                available: !branchEdible || MeasureBranchBite.Available);
        if (plant.TryGetComponent<Tinkerable>(out var tinker))
            Observe(world, plant.PrefabTag, tinker.tinkerMaterialTag, MeasuredFlow.WorkInput, plant);
        ObserveHarvest(plant);
        foreach (var branch in PlantBranches.Read(plant))
            ObserveHarvest(branch);
        ObserveInputs(plant.GetDef<IrrigationMonitor.Def>()?.consumedElements);
        ObserveInputs(plant.GetDef<FertilizationMonitor.Def>()?.consumedElements);

        void ObserveHarvest(KPrefabID crop)
        {
            if (PlantBranches.HasDirectCrop(crop) && crop.GetComponent<Crop>()?.cropVal?.products is { } products)
                foreach (var product in products)
                    Observe(world, plant.PrefabTag, new Tag(product.cropId), MeasuredFlow.Harvest, plant);
        }

        void ObserveInputs(PlantElementAbsorber.ConsumeInfo[] inputs)
        {
            if (inputs != null)
                foreach (var input in inputs)
                    Observe(world, plant.PrefabTag, input.tag, MeasuredFlow.ConvertedInput, plant);
        }
    }

    private void Observe(int world, Tag prefab, Tag material, MeasuredFlow flow, KPrefabID source = null,
        string recipe = null, bool available = true)
    {
        if (world < 0 || !prefab.IsValid || !material.IsValid)
            return;
        var scope = Identify(world, prefab, material, flow, source, recipe);
        if (available)
            periodicScopes.Add(scope);
        else
            current.Register(scope);
    }

    private void ObserveNow(int world, Tag prefab, Tag material, MeasuredFlow flow, KPrefabID source, bool available = true)
    {
        var scope = Identify(world, prefab, material, flow, source);
        if (available)
            current.Observe(scope, nextSlot);
        else
            current.Register(scope);
    }

    private static SourceMeasurementKey Identify(int world, Tag prefab, Tag material, MeasuredFlow flow,
        KPrefabID source, string recipe = null, Tag configuredMaterial = default) =>
        new(new MeasurementKey(world, prefab, material, flow, configuredMaterial),
            source != null ? source.InstanceID : KPrefabID.InvalidInstanceID, recipe);

    private static bool IsVisible(UnityEngine.GameObject entity)
    {
        int cell = Grid.PosToCell(entity);
        return Grid.IsValidCell(cell) && Grid.IsVisible(cell);
    }

    private static Tag GeyserMaterial(Geyser geyser, ElementEmitter emitter)
    {
        int cell = Grid.PosToCell(geyser);
        return geyser.configuration != null && Grid.IsValidCell(cell) && Grid.IsVisible(cell) &&
            ElementLoader.FindElementByHash(emitter.outputElement.elementHash) is Element element ? element.tag : default;
    }

    internal void RecordGeyser(Geyser geyser, ElementEmitter emitter, float simulatedSeconds)
    {
        if (!IsCollecting || !(emitter.emissionFrequency > 0) ||
            GeyserMaterial(geyser, emitter) is not { IsValid: true } material)
            return;

        // The native emitter reports pressure changes. Integrate its live rate over unblocked sim time.
        double mass = (double)emitter.outputElement.massGenerationRate / emitter.emissionFrequency * simulatedSeconds;
        if (mass > 0 && !double.IsInfinity(mass))
            Add(geyser.GetMyWorldId(), geyser.gameObject.PrefabID(), material, MeasuredFlow.GeyserOutput, mass, geyser.GetComponent<KPrefabID>());
    }

    internal void RecordPlant(KPrefabID plant, Tag material, double amount, MeasuredFlow flow)
    {
        if (!IsCollecting || plant == null || !material.IsValid || !(amount > 0) || double.IsInfinity(amount))
            return;
        bool harvestedCrop = false;
        if (PlantBranches.FindRoot(plant) is { } root)
            plant = root;
        else if (flow == MeasuredFlow.Harvest && plant.GetComponent<Crop>()?.cropVal is { renewable: true } crop)
            harvestedCrop = crop.products.Any(product => new Tag(product.cropId) == material);
        Add(plant.GetMyWorldId(), plant.PrefabTag, material, flow, amount, plant, harvest: harvestedCrop);
    }

    internal void RecordMaturation(AmountInstance maturity, double amount)
    {
        var entity = maturity.gameObject;
        if (entity == null || !entity.TryGetComponent<KPrefabID>(out var plant))
            return;
        if (plant.TryGetComponent<DirectlyEdiblePlant_Growth>(out _))
        {
            if (!originalGrowthMaxima.TryGetValue(plant.PrefabTag, out double? original))
                originalGrowthMaxima.Add(plant.PrefabTag, original = GameRecipes.OriginalGrowthMaximum(plant.PrefabTag, maturity));
            double maximum = maturity.GetMax();
            if (maximum > 0)
                RecordObject(plant, plant.PrefabTag, amount * ((original ?? maximum) / maximum), MeasuredFlow.PlantGrowthOutput);
        }
        else if (PlantBranches.FindRoot(plant) is { } root &&
            (root.GetSMI<SeaTreeRoot.Instance>() != null || root.TryGetComponent<DirectlyEdiblePlant_TreeBranches>(out _)))
            RecordObject(root, root.PrefabTag, amount, MeasuredFlow.PlantGrowthOutput);
    }

    internal void RecordObject(KPrefabID source, Tag material, double amount, MeasuredFlow flow, Tag prefab = default, string recipe = null)
    {
        if (IsCollecting && source != null && material.IsValid && amount > 0 && double.IsFinite(amount))
            Add(source.GetMyWorldId(), prefab.IsValid ? prefab : source.PrefabTag, material, flow, amount, source, recipe);
    }

    private void TrackBreather(MinionIdentity minion)
    {
        if (minion == null || breathers.ContainsKey(minion) || !minion.TryGetComponent<OxygenBreather>(out var breather))
            return;
        Tag prefab = minion.gameObject.PrefabID();
        var source = minion.GetComponent<KPrefabID>();
        void Consume(SimHashes gas, float mass, float _, byte __, int ___)
        {
            NativeObservation.Record((minion, prefab, source, gas, mass), static (meter, args) =>
            {
                if (args.minion != null && args.mass > 0 && float.IsFinite(args.mass) &&
                    ElementLoader.FindElementByHash(args.gas) is Element element)
                    meter.Add(args.minion.GetMyWorldId(), args.prefab, element.tag, MeasuredFlow.Breathed, args.mass, args.source);
            });
        }
        breather.onBreathableGasConsumed += Consume;
        breathers.Add(minion, (breather, prefab, source, Consume));
    }

    private void UntrackBreather(MinionIdentity minion)
    {
        if (minion is not null && breathers.Remove(minion, out var device))
            device.Breather.onBreathableGasConsumed -= device.Consumed;
    }

    private void ObserveBreathers()
    {
        foreach (var (minion, device) in breathers)
        {
            if (minion == null || !device.Breather.isSpawned || !device.Breather.O2Accumulator.IsValid())
                continue;
            int worldId = minion.GetMyWorldId();
            if (worldId < 0)
                continue;
            // Both vanilla breathable gases are covered by the same callback, including suit supply.
            Observe(worldId, device.Prefab, Oxygen, MeasuredFlow.Breathed, device.Source);
            Observe(worldId, device.Prefab, PollutedOxygen, MeasuredFlow.Breathed, device.Source);
            if (device.Breather.O2toCO2conversion > 0 && minion.GetSMI<BionicOxygenTankMonitor.Instance>() == null)
                Observe(worldId, device.Prefab, SimHashes.CarbonDioxide.CreateTag(), MeasuredFlow.ExhaustOutput,
                    device.Source, available: MeasureExhalation.Available);
            if (MeasureFlatulence.Material.IsValid && minion.TryGetComponent<Flatulence>(out _))
                Observe(worldId, device.Prefab, MeasureFlatulence.Material, MeasuredFlow.ExhaustOutput,
                    device.Source, available: MeasureFlatulence.Available);
            if (minion.GetSMI<GunkMonitor.Instance>() != null)
                Observe(worldId, device.Prefab, GunkMonitor.GunkElement.CreateTag(), MeasuredFlow.WorkOutput, device.Source);
        }
    }

    internal void Record(KMonoBehaviour component, MeasuredFlow flow, double amount, Tag material = default)
    {
        if (jumping || current == null || !(amount > 0) || double.IsInfinity(amount) ||
            !owners.TryGetValue(component, out var device))
            return;

        Record(device, flow, amount, material);
    }

    internal void RecordMaterialOutput(KMonoBehaviour component, SimHashes hash, float mass)
    {
        if (jumping || current == null || !(mass > 0) || float.IsInfinity(mass) ||
            !owners.TryGetValue(component, out var device) || ElementLoader.FindElementByHash(hash) is not Element element)
            return;

        Record(device, MeasuredFlow.ConvertedOutput, mass, element.tag);
    }

    internal void RecordConfiguredInput(KMonoBehaviour component, Tag configured, Tag material, double amount, MeasuredFlow flow)
    {
        if (configured.IsValid && material.IsValid && amount > 0 && double.IsFinite(amount) &&
            owners.TryGetValue(component, out var device) && device.Building != null && IsCollecting)
            Add(device.Building.GetMyWorldId(), device.Prefab, material, flow, amount, device.Source,
                configuredMaterial: configured);
    }

    private void Record(Device device, MeasuredFlow flow, double amount, Tag material)
    {
        if (device.Building == null || !IsCollecting)
            return;

        Add(device.Building.GetMyWorldId(), device.Prefab, material, flow, amount, device.Source);
    }

    private void Add(int worldId, Tag prefab, Tag material, MeasuredFlow flow, double amount, KPrefabID source = null,
        string recipe = null, bool harvest = false, Tag configuredMaterial = default)
    {
        float elapsed = clock.GetTimeSinceStartOfCycle();
        if (worldId >= 0 && elapsed >= 0 && elapsed < PlanningMath.SecondsPerCycle)
        {
            int slot = (int)(elapsed / SampleSpacing);
            var key = Identify(worldId, prefab, material, flow, source, recipe, configuredMaterial);
            RememberSource(key, settled: true);
            current.Record(key, slot, amount, elapsed, harvest);
            if (Operations.Running)
            {
                try { Operations.Record(key, amount); }
                catch (Exception error) { Operations.Fail(error); }
            }
        }
    }

    // Native generators settle through GenerateJoules. These two devices forward stored power.
    internal static bool MeasuresGeneration(Generator generator) =>
        generator is not (null or PowerTransformer or ElectrobankDischarger);

    private void OnBuildingAdded(BuildingComplete building) =>
        NativeObservation.Record(building, static (meter, value) => meter.Track(value), requireCollection: false);

    private void OnBuildingRemoved(BuildingComplete building) =>
        NativeObservation.Record(building, static (meter, value) => meter.Untrack(value), requireCollection: false);

    private void OnMinionAdded(MinionIdentity minion) =>
        NativeObservation.Record(minion, static (meter, value) => meter.TrackBreather(value), requireCollection: false);

    private void OnMinionRemoved(MinionIdentity minion) =>
        NativeObservation.Record(minion, static (meter, value) => meter.UntrackBreather(value), requireCollection: false);

    private void Track(BuildingComplete building)
    {
        if (building == null)
            return;

        var generator = building.GetComponent<Generator>();
        if (!MeasuresGeneration(generator))
            generator = null;
        var load = building.GetComponent<EnergyConsumer>();
        var battery = building.GetComponent<Battery>();
        var fabricator = building.GetComponent<ComplexFabricator>();
        var workScopes = StorageWork.BuildingScopes(building).ToArray();
        var byproduct = MeasureSeparatorByproduct.Available &&
            ConverterByproducts.Read(building.gameObject) is MilkSeparator.Def separator ? separator.ByproductTag : default;
        converters.Clear();
        building.GetComponents(converters);
        if (generator == null && load == null && battery == null && converters.Count == 0 && fabricator == null &&
            !byproduct.IsValid && workScopes.Length == 0)
            return;

        Untrack(building);
        var device = new Device(building, generator, load, battery,
            converters.Count > 0 ? converters.ToArray() : Array.Empty<ElementConverter>(), fabricator, byproduct, workScopes);
        devices.Add(building, device);
        Operations.Track(building, device.Prefab, device.Source);
        if (generator != null)
            owners.Add(generator, device);
        if (load != null)
            owners.Add(load, device);
        if (battery != null)
            owners.Add(battery, device);
        foreach (var converter in device.Converters)
            owners.Add(converter, device);
    }

    private void Untrack(BuildingComplete building)
    {
        if (!devices.TryGetValue(building, out var device))
            return;
        devices.Remove(building);
        Operations.Untrack(building);
        if (device.Source != null)
        {
            knownRecipes.Remove(device.Source.InstanceID);
            knownInputs.Remove(device.Source.InstanceID);
        }
        if (device.Generator is not null)
            owners.Remove(device.Generator);
        if (device.Load is not null)
            owners.Remove(device.Load);
        if (device.Battery is not null)
            owners.Remove(device.Battery);
        foreach (var converter in device.Converters)
            owners.Remove(converter);
    }
}

[HarmonyPatch(typeof(GameClock), nameof(GameClock.SetTime))]
internal static class MeasurementTimeJump
{
    private static void Prefix(GameClock __instance, float __0, out bool __state)
    {
        __state = __instance == GameClock.Instance && __0 > __instance.GetTime();
        if (__state)
            NativeObservation.Record(__instance, static (meter, _) => meter.BeginTimeJump(), requireCollection: false);
    }

    private static void Postfix(bool __state)
    {
        if (__state)
            NativeObservation.Record(__state, static (meter, _) => meter.EndTimeJump(), requireCollection: false);
    }
}

[HarmonyPatch(typeof(KPrefabID), "OnSpawn")]
internal static class MeasureSourceSpawn
{
    private static void Postfix(KPrefabID __instance) =>
        NativeObservation.Record(__instance, static (meter, source) => meter.RecordPresence(source, true));
}

[HarmonyPatch(typeof(KPrefabID), "OnCleanUp")]
internal static class MeasureSourceRemoval
{
    private static void Prefix(KPrefabID __instance) =>
        NativeObservation.Record(__instance, static (meter, source) => meter.RecordPresence(source, false));
}
