using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    internal static (FlowUnit Unit, double Amount) RecipeQuantity(Tag tag, float amount) =>
        RecipeReader.RecipeQuantity(tag, amount);

    internal static Func<MeasurementKey, (ResourceKey Resource, double Scale, bool Output)> MeasurementMapper() =>
        new RecipeReader().MeasurementResource;

    internal static (double? Rate, double? Cracked, double? Raised) BaseEggPlan(Tag adult) => new RecipeReader().ReadBaseEggPlan(adult);

    internal static bool IsNativeResource(ResourceKey key) => IsNativeMaterial(new Tag(key.Id));

    internal static bool IsNativeMaterial(Tag tag) =>
        ElementLoader.FindElementByTag(tag) != null || Assets.TryGetPrefab(tag) != null;

    internal static ResourceKey CanonicalResource(ResourceKey key)
    {
        if (string.IsNullOrEmpty(key.Id) || key == ResourceKey.FoodEnergy || key == ResourceKey.GearOil ||
            key.Unit is not (FlowUnit.Kilograms or FlowUnit.Units or FlowUnit.Kilocalories))
            return key;
        var tag = new Tag(key.Id);
        return IsNativeMaterial(tag) || Assets.GetPrefabsWithTag(tag).Count > 0 ? RecipeReader.MaterialKey(tag) : key;
    }

    // Lightweight comparison: no recipes, source history, pipe graph or UI rebuild.
    internal static Dictionary<ResourceKey, double?> ReadPinnedStock(WorldContainer container,
        IEnumerable<ResourceKey> keys)
    {
        if (container == null || container.worldInventory?.HasValidCount != true) return null;
        var report = new WorldReport(container.id, "");
        var reader = new RecipeReader { Available = NativeInventoryBoundary.ReadAvailable(container.id, container.worldInventory) };
        bool cells = false, power = false;
        foreach (var key in keys)
        {
            report.IncludeTrackedResource(key);
            power |= key == ResourceKey.Electricity;
            if (!cells && key.Unit == FlowUnit.Kilograms && ElementLoader.FindElementByTag(new Tag(key.Id)) is { } element)
                cells = element.IsGas || element.IsLiquid;
        }
        if (cells) reader.ReadAmbientGas(report, container);
        reader.ReadInventory(report, container.worldInventory);
        var amounts = new Dictionary<ResourceKey, double?>();
        foreach (var key in keys)
        {
            if (power && key == ResourceKey.Electricity)
                amounts[key] = NativeInventoryBoundary.StoredEnergy(Components.BuildingCompletes.WorldItemsEnumerate(container.id, false));
            else if (key.Unit == FlowUnit.Kilograms && ElementLoader.FindElementByTag(new Tag(key.Id)) is { } e && (e.IsGas || e.IsLiquid))
                amounts[key] = report.AmbientGasStock?.GetValueOrDefault(key);
            else amounts[key] = report.Resources[key].AvailableStock;
        }
        return amounts;
    }

    internal static ResourceReport Read(int cycle, float elapsedSeconds, CycleMeasurements measurements)
    {
        var report = new ResourceReport(cycle, elapsedSeconds);
        var settled = measurements.Settled(cycle);
        var emitters = VisibleCells(SceneInventoryIndex.Emitters).ToLookup(e => (int)Grid.WorldIdx[e.Cell]);
        var growingPlants = VisibleCells(SceneInventoryIndex.Plants).ToLookup(e => (int)Grid.WorldIdx[e.Cell], e => e.Item);
        var edibleStacks = VisibleCells(SceneInventoryIndex.Food).ToLookup(e => (int)Grid.WorldIdx[e.Cell], e => e.Item);
        foreach (var world in ClusterManager.Instance.WorldContainers)
        {
            if (world == null || (!world.IsDiscovered && world.id != ClusterManager.Instance.activeWorldId))
                continue;

            string name = world.GetComponent<ClusterGridEntity>()?.Name ?? world.worldName;
            var result = new WorldReport(settled.ForWorld(world.id),
                string.IsNullOrWhiteSpace(name) ? world.id.ToString() : GameText.Plain(name));
            var reader = new RecipeReader { Available = NativeInventoryBoundary.ReadAvailable(world.id, world.worldInventory) };
            foreach (var site in Components.BuildingCompletes.WorldItemsEnumerate(world.id, false))
                if (site != null) result.Sites.Add(site);
            result.Stocks = new StockBook(result, cycle, settled.Inventory);
            reader.ReadBuildings(result, elapsedSeconds);
            SteamBalance.Plan(result, cycle);
            reader.ReadColony(result, Components.LiveMinionIdentities.WorldItemsEnumerate(world.id, false), world.worldInventory);
            reader.ReadCreatures(result, Components.Brains.WorldItemsEnumerate(world.id, false));
            reader.ReadPlants(result, Components.PlantablePlots.GetItems(world.id), growingPlants[world.id]);
            if (settled.Timeline != null)
                reader.ReadTimeline(result, settled.Timeline[world.id]);
            foreach (var geyser in Components.Geysers.GetItems(world.id))
            {
                if (geyser != null)
                    ReadGeyser(result, geyser, elapsedSeconds);
            }
            foreach (var (emitter, cell) in emitters[world.id])
                reader.ReadSublimation(result, emitter, cell);
            reader.ReadSpoilage(result, edibleStacks[world.id], elapsedSeconds);
            reader.ApplySustainedProduction(result, world.worldInventory);
            result.SourceHistory = new(() =>
            {
                // Don't retain the live production solver and its candidate recipes in every snapshot.
                var sources = new RecipeReader();
                return sources.ReadSourceHistory(result, measurements.SourceHistory(),
                    key => sources.ReadCurrentSettlement(result.Id, measurements, key));
            });
            result.EnsureDefaultResources();
            reader.ReadAmbientGas(result, world);
            reader.ReadInventory(result, world.worldInventory);
            report.Worlds.Add(result);
        }
        report.Worlds.Sort((a, b) => a.Id.CompareTo(b.Id));
        return report;
    }

    private static IEnumerable<(T Item, int Cell)> VisibleCells<T>(IEnumerable<T> items) where T : KMonoBehaviour
    {
        foreach (var item in items)
        {
            int cell = Grid.PosToCell(item);
            if (Grid.IsValidCell(cell) && Grid.IsVisible(cell)) yield return (item, cell);
        }
    }

    internal sealed class SettledCycles
    {
        internal readonly int Cycle;
        internal readonly NativeInventoryBoundary[] Inventory;
        internal readonly ILookup<int, KeyValuePair<MeasurementKey, MeasurementSeries>> Timeline;
        private readonly CycleTotals[] history, recent;
        private readonly CycleTotals last;
        private readonly Dictionary<int, WorldHistory> worlds = new();
        private readonly RecipeReader reader = new();

        internal SettledCycles(int cycle, CycleMeasurements measurements)
        {
            Cycle = cycle;
            history = measurements.CompletedHistory.Where(d => d.Cycle < cycle &&
                d.Cycle >= cycle - CycleMeasurements.HistoryCycles).ToArray();
            recent = history.Where(d => d.Cycle >= cycle - CycleMeasurements.AverageCycles).ToArray();
            Inventory = measurements.InventoryHistory.ToArray();
            last = recent.LastOrDefault(day => day.Cycle == cycle - 1);
            if (last != null && measurements.Previous?.Cycle == last.Cycle)
                Timeline = measurements.Previous.Flows.ToLookup(pair => pair.Key.WorldId);
        }

        internal WorldHistory ForWorld(int id)
        {
            if (worlds.TryGetValue(id, out var saved)) return saved;
            var settled = Read(recent, last);
            // Long trends never feed the ledger's 24-cycle means or weak-channel flags.
            if (history.Length > recent.Length)
                settled.Older = new(() => Read(history.Take(history.Length - recent.Length), null));
            settled.NativeInventory = new(() => reader.ReadNativeInventory(id, Inventory));
            worlds.Add(id, settled);
            return settled;

            WorldHistory Read(IEnumerable<CycleTotals> days, CycleTotals actual)
            {
                var result = new WorldHistory(id) { ReportCycle = Cycle, Days = history, ActualCycle = actual };
                SteamBalance.ReadInventory(result, Inventory);
                reader.ReadCycleHistory(result, days);
                return result;
            }
        }
    }

    private sealed partial class RecipeReader
    {
        private readonly struct Material(ResourceKey key, double kcalPerUnit, double kgPerUnit)
        {
            internal readonly ResourceKey Key = key;
            internal readonly double KcalPerUnit = kcalPerUnit;
            internal readonly double KgPerUnit = kgPerUnit;

            internal double Amount(double quantity, bool byMass) => Key.Unit switch
            {
                FlowUnit.Kilograms when !byMass => quantity * KgPerUnit,
                FlowUnit.Units when byMass => quantity / KgPerUnit,
                FlowUnit.Kilocalories => (byMass ? quantity / KgPerUnit : quantity) * KcalPerUnit,
                _ => quantity
            };
        }

        private readonly Dictionary<Tag, Material> materials = new();
        private readonly List<ElementConverter> converters = new();
        private HashSet<(ResourceKey Resource, bool Output)> expandedWorldScope;
        private HashSet<(ResourceKey Resource, bool Output)> expandedSettlementScope;
        private HashSet<ResourceKey> garnishInputs;

        private bool HasComparableWorldScope(CycleTotals cycle, ResourceKey key, bool output)
        {
            if ((!cycle.HasCurrentScope || !MeasureTemperatureCooking.Available) &&
                PlannerSession.Catalog.FoodTransformations.Contains((key, output)))
                return false;
            if (cycle.HasCurrentScope)
                return true;
            if (cycle.ScopeRevision <= 0)
                return false;
            if (cycle.ScopeRevision < 4 && !output)
            {
                garnishInputs ??= MeasureDiningGarnish.Materials().Select(MaterialKey).ToHashSet();
                if (garnishInputs.Contains(key))
                    return false;
            }
            if (cycle.ScopeRevision < 3)
            {
                expandedSettlementScope ??= ExpandedSettlementScope();
                if (expandedSettlementScope.Contains((key, output)))
                    return false;
            }
            if (cycle.ScopeRevision >= 2)
                return true;
            if (output && key.Unit == FlowUnit.PlantGrowth)
            {
                var prefab = Assets.TryGetPrefab(new Tag(key.Id));
                return prefab == null || (prefab.GetComponent<DirectlyEdiblePlant_TreeBranches>() == null &&
                    prefab.GetDef<SeaTreeRoot.Def>() == null);
            }
            expandedWorldScope ??= ExpandedWorldScope();
            return !expandedWorldScope.Contains((key, output));
        }

        private static HashSet<(ResourceKey, bool)> ExpandedSettlementScope()
        {
            var scope = new HashSet<(ResourceKey, bool)> { (ResourceKey.Electricity, true), (ResourceKey.Electricity, false) };
            if (MeasureFlatulence.Material.IsValid)
                scope.Add((MaterialKey(MeasureFlatulence.Material), true));
            foreach (var prefab in Assets.Prefabs)
            {
                if (prefab == null)
                    continue;
                foreach (var (material, output) in MeasureSublimationOutput.Materials(prefab))
                    scope.Add((MaterialKey(material), output));
                if (prefab.TryGetComponent<CreatureBrain>(out _))
                    foreach (var material in MeasureFluidMeals.Materials(prefab.GetDef<GasAndLiquidConsumerMonitor.Def>()))
                        scope.Add((MaterialKey(material), false));
            }
            return scope;
        }

        private static HashSet<(ResourceKey Resource, bool Output)> ExpandedWorldScope()
        {
            var scope = new HashSet<(ResourceKey, bool)>
            {
                (Mass(SimHashes.CarbonDioxide.CreateTag()), true),
                (Mass(GunkMonitor.GunkElement.CreateTag()), true)
            };
            foreach (var definition in Assets.BuildingDefs)
            {
                var prefab = definition?.BuildingComplete;
                if (prefab == null)
                    continue;
                if (prefab.TryGetComponent<OilWellCap>(out var well))
                    scope.Add((Mass(well.gasElement.CreateTag()), true));
                if (prefab.TryGetComponent<SteamTurbine>(out var turbine))
                {
                    scope.Add((Mass(turbine.srcElem.CreateTag()), false));
                    scope.Add((Mass(turbine.destElem.CreateTag()), true));
                }
            }
            return scope;
        }

        private MeasurementTotals QualifyPriorGrowth(CycleTotals cycle, MeasurementKey flow, ResourceKey resource,
            MeasurementTotals totals) =>
            flow.Flow == MeasuredFlow.PlantGrowthOutput && cycle.ScopeRevision == 1 && !HasComparableWorldScope(cycle, resource, true)
                ? totals.WithUncertainCoverage() : totals;

        internal void ReadAmbientGas(WorldReport report, WorldContainer world)
        {
            // Keep the inner loop on native tags. Converting every tile to a
            // string-backed key costs more than converting each distinct fluid.
            var amounts = new Dictionary<Tag, double>();
            var origin = world.WorldOffset;
            var size = world.WorldSize;
            for (int y = origin.y; y < origin.y + size.y; y++)
            for (int x = origin.x; x < origin.x + size.x; x++)
            {
                int cell = Grid.XYToCell(x, y);
                if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] != world.id || !Grid.IsVisible(cell))
                    continue;
                float mass = Grid.Mass[cell];
                if (!(mass > 0) || !float.IsFinite(mass) || Grid.Element[cell] is not { } element ||
                    !(element.IsGas || element.IsLiquid)) continue;
                amounts[element.tag] = amounts.GetValueOrDefault(element.tag) + mass;
            }
            var gas = report.AmbientGasStock = new Dictionary<ResourceKey, double>(amounts.Count);
            foreach (var (tag, amount) in amounts)
            {
                var key = Mass(tag);
                gas[key] = amount;
                report.IncludeTrackedResource(key);
            }
        }

        internal Dictionary<Tag, float> Available;

        internal void ReadInventory(WorldReport report, WorldInventory inventory)
        {
            if (inventory == null || !inventory.HasValidCount)
                return;

            var current = Available ?? inventory.GetAccessibleAmounts();
            // A stock-only resource still belongs in the picker and can have a measured inventory change.
            foreach (var item in current)
                if (item.Value > 0 && IsNativeMaterial(item.Key))
                    report.IncludeTrackedResource(GetMaterial(item.Key).Key);

            foreach (var entry in report.Resources)
            {
                var key = entry.Key;
                if (key == ResourceKey.FoodEnergy)
                {
                    double availableCalories = 0;
                    foreach (var food in current)
                    {
                        if (food.Value <= 0)
                            continue;
                        var material = GetMaterial(food.Key);
                        if (material.Key.Unit == FlowUnit.Kilocalories)
                            availableCalories += material.Amount(food.Value, false);
                    }
                    entry.Value.AvailableStock = availableCalories;
                    continue;
                }

                if (key.Unit is FlowUnit.Kilojoules or FlowUnit.PlantGrowth || key == ResourceKey.GearOil)
                    continue;
                Tag tag = new(key.Id);
                if (Assets.TryGetPrefab(tag) == null && ElementLoader.FindElementByTag(tag) == null)
                    continue;

                var stored = GetMaterial(tag);
                if (key == stored.Key)
                {
                    double amount = stored.Amount(current.GetValueOrDefault(tag), false);
                    var compost = Assets.TryGetPrefab(tag)?.GetComponent<Compostable>();
                    if (compost?.compostPrefab != null && compost.originalPrefab != compost.compostPrefab)
                    {
                        var marked = compost.compostPrefab.PrefabID();
                        amount += GetMaterial(marked).Amount(current.GetValueOrDefault(marked), false);
                    }
                    entry.Value.AvailableStock = amount;
                }
            }
        }

        internal void ReadTimeline(WorldReport report, IEnumerable<KeyValuePair<MeasurementKey, MeasurementSeries>> observed)
        {
            foreach (var entry in observed)
            {
                var (resource, scale, output) = MeasurementResource(entry.Key);
                if (entry.Key.Flow == MeasuredFlow.GeyserOutput || entry.Value.Estimated)
                    continue;
                report.AddTimeline(resource, entry.Key.Building, entry.Value, scale, output);
            }
        }

        private sealed class DailyFlows
        {
            internal DailyMeasurement Produced, Consumed, EstimatedOutput, EstimatedInput;

            internal DailyMeasurement Measured(bool output) => output ? Produced ??= new() : Consumed ??= new();
            internal DailyMeasurement Estimate(bool output) => output ? EstimatedOutput ??= new() : EstimatedInput ??= new();
        }

        internal void ReadCycleHistory(WorldHistory report, IEnumerable<CycleTotals> history)
        {
            var daily = new Dictionary<ResourceKey, DailyFlows>();
            DailyFlows For(ResourceKey key)
            {
                if (!daily.TryGetValue(key, out var flows)) daily.Add(key, flows = new());
                return flows;
            }

            var lastSources = new Dictionary<(ResourceKey Key, Tag Prefab, bool Output), DailyMeasurement>();
            foreach (var cycle in history)
            {
                daily.Clear();
                var unassignedInputs = UnassignedInputs(cycle, report.Id).Select(entry => entry.Resource).ToHashSet();
                bool latest = cycle == report.ActualCycle;
                foreach (var entry in cycle.Observations)
                {
                    if (entry.Key.WorldId != report.Id)
                        continue;
                    if (entry.Key.Flow == MeasuredFlow.PumpedIntoPipe && latest)
                    {
                        var transferred = GetMaterial(entry.Key.Material).Key;
                        report.PumpedIntoPipes[transferred] = report.PumpedIntoPipes.GetValueOrDefault(transferred) + entry.Value.Amount;
                    }
                    var (resource, scale, output) = MeasurementResource(entry.Key);
                    if (string.IsNullOrEmpty(resource.Id) || !(scale > 0) || double.IsInfinity(scale))
                        continue;
                    if (!output && !cycle.IncludesBreathing &&
                        (entry.Key.Material == CycleMeasurements.Oxygen || entry.Key.Material == CycleMeasurements.PollutedOxygen))
                        continue;

                    if (entry.Key.Flow == MeasuredFlow.GeyserOutput || entry.Value.Estimated)
                    {
                        AddEstimate(resource);
                        if (resource.Unit == FlowUnit.Kilocalories && resource != ResourceKey.FoodEnergy)
                            AddEstimate(ResourceKey.FoodEnergy);
                        continue;
                    }

                    void AddEstimate(ResourceKey key)
                    {
                        report.IncludeTrackedResource(key);
                        For(key).Estimate(output).Add(entry.Value, scale);
                    }

                    AddDayFlow(resource, entry.Key.Building, output, QualifyPriorGrowth(cycle, entry.Key, resource, entry.Value), scale);
                    if (resource.Unit == FlowUnit.Kilocalories && resource != ResourceKey.FoodEnergy)
                        AddDayFlow(ResourceKey.FoodEnergy, entry.Key.Building, output, entry.Value, scale);
                }
                var steam = SteamBalance.Resource;
                var steamFlows = daily.GetValueOrDefault(steam);
                double steamEnvironment = 0;
                if (!unassignedInputs.Contains(steam) && HasComparableWorldScope(cycle, steam, true) &&
                    HasComparableWorldScope(cycle, steam, false) && SteamBalance.Estimate(report, cycle,
                        steamFlows?.Produced, steamFlows?.Consumed) is double environment)
                {
                    report.SteamEstimates[cycle.Cycle] = environment;
                    steamEnvironment = environment;
                }
                foreach (var (resource, flows) in daily)
                {
                    var produced = flows.Produced;
                    var consumed = flows.Consumed;
                    var output = produced?.Reading ?? default;
                    var input = consumed?.Reading ?? default;
                    bool comparableOutput = HasComparableWorldScope(cycle, resource, true);
                    bool comparableInput = HasComparableWorldScope(cycle, resource, false);
                    bool olderScope = cycle.ScopeRevision < CycleMeasurements.WorldScopeRevision;
                    report.AddCycleEvidence(resource, cycle.Cycle, new CycleEvidence(flows.EstimatedOutput?.Reading ?? default,
                        flows.EstimatedInput?.Reading ?? default, olderScope && !comparableOutput, olderScope && !comparableInput));
                    if (produced == null && consumed == null)
                        continue;
                    if (flows.EstimatedOutput != null || (resource == steam && steamEnvironment > 0) || !comparableOutput)
                        output = output.WithPartialScope();
                    if (flows.EstimatedInput != null || (resource == steam && steamEnvironment < 0) ||
                        unassignedInputs.Contains(resource) || !comparableInput)
                        input = input.WithPartialScope();
                    var net = !output.Partial && !input.Partial && produced != null && consumed != null && produced.Coverage.SameAs(consumed.Coverage)
                        ? output.NetOf(input) : default;
                    report.AddCycleReading(resource, cycle.Cycle, new ResourceReading(output, input, net));
                }

                void AddDayFlow(ResourceKey resource, Tag prefab, bool output, MeasurementTotals totals, double scale)
                {
                    if (totals.EventOnly || totals.UncertainCoverage || totals.Slots < CycleMeasurements.SamplesPerCycle)
                    {
                        if (!report.WeakChannels.TryGetValue(resource, out var sources))
                            report.WeakChannels.Add(resource, sources = new());
                        sources.Add(prefab.ToString());
                    }
                    For(resource).Measured(output).Add(totals, scale);
                    if (!latest)
                        return;
                    if (!lastSources.TryGetValue((resource, prefab, output), out var source))
                        lastSources.Add((resource, prefab, output), source = new DailyMeasurement());
                    source.Add(totals, scale);
                }
            }
            foreach (var ((resource, prefab, output), source) in lastSources)
                report.Sources.Add((resource, prefab, source.Reading, output));
            if (report.ActualCycle != null)
                ReadInputAudits(report, report.ActualCycle);
        }

        internal (ResourceKey Resource, double Scale, bool Output) MeasurementResource(MeasurementKey key)
        {
            var rule = MeasurementRule.For(key.Flow);
            switch (rule.Basis)
            {
                case MeasurementBasis.Energy: return (ResourceKey.Electricity, 1, rule.Output);
                case MeasurementBasis.Growth: return (PlantGrowth(key.Material), 1, rule.Output);
                case MeasurementBasis.Audit: return default;
                default:
                    var material = GetMaterial(key.Material);
                    return (material.Key, material.Amount(1, rule.Basis == MeasurementBasis.Mass), rule.Output);
            }
        }

        private Material GetMaterial(Tag tag)
        {
            if (!tag.IsValid)
                return default;
            if (materials.TryGetValue(tag, out var material))
                return material;
            material = DescribeMaterial(tag);
            materials.Add(tag, material);
            return material;
        }

        internal static ResourceKey MaterialKey(Tag tag) => DescribeMaterial(tag).Key;

        private static Material DescribeMaterial(Tag tag)
        {
            var prefab = Assets.TryGetPrefab(tag);
            var primary = prefab == null ? null : prefab.GetComponent<PrimaryElement>();
            double kgPerUnit = primary?.MassPerUnit ?? 1;
            // Simulation elements have mass accounting even when an item prefab also advertises a countable tag.
            if (ElementLoader.FindElementByTag(tag) is Element element)
                return new Material(Mass(element.tag), 0, kgPerUnit);

            if (prefab == null)
                return new Material(Mass(tag), 0, kgPerUnit);

            // Marking for compost swaps the native prefab while retaining the same stack and quantity.
            if (prefab.GetComponent<Compostable>()?.originalPrefab is { } original && original != null)
                prefab = original;
            tag = prefab.PrefabID();
            var food = prefab.GetComponent<Edible>();
            var foodInfo = food == null ? null : food.FoodInfo;
            if (foodInfo == null && food != null && !string.IsNullOrEmpty(food.FoodID))
                EdiblesManager.TryGetFoodInfo(food.FoodID, out foodInfo);
            double kcal = PlanningMath.Kilocalories(foodInfo?.CaloriesPerUnit ?? 0);
            bool counted = Assets.IsTagCountable(tag) || prefab.HasTag(GameTags.Egg) || prefab.HasTag(GameTags.Seed);
            var unit = kcal > 0 ? FlowUnit.Kilocalories : counted ? FlowUnit.Units : FlowUnit.Kilograms;
            return new Material(new ResourceKey(tag.ToString(), unit), kcal, kgPerUnit);
        }

        internal static (FlowUnit Unit, double Amount) RecipeQuantity(Tag tag, float amount)
        {
            if (!tag.IsValid)
                return default;
            var material = DescribeMaterial(tag);
            return (material.Key.Unit, material.Amount(amount, false));
        }

        private void AddMaterial(WorldReport report, FlowSource source, Tag tag, double amount, bool output,
            bool byMass = false, bool compare = false, bool rollupFoodEnergy = true)
        {
            var material = GetMaterial(tag);
            double quantity = material.Amount(amount, byMass);
            report.Add(material.Key, source, quantity, output, rollupFoodEnergy);
            if (compare)
                report.AddComparison(material.Key, new Tag(source.PrefabId), quantity, output,
                    conditional: source.Option.Length > 0, basis: source.Basis);
        }
    }

    private static ResourceKey Mass(Tag tag) => new(tag.IsValid ? tag.ToString() : "", FlowUnit.Kilograms);

    private static void AddMass(WorldReport report, FlowSource source, Tag tag, double ratePerSecond, bool output = false) =>
        report.Add(Mass(tag), source, PlanningMath.PerCycle(ratePerSecond), output);

    private static void AddMass(WorldReport report, FlowSource source, SimHashes hash, double ratePerSecond, bool output)
    {
        var element = ElementLoader.FindElementByHash(hash);
        if (element != null)
            AddMass(report, source, element.tag, ratePerSecond, output);
    }
}
