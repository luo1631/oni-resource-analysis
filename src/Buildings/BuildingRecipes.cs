using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using TUNING;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    internal static IEnumerable<(Tag Tag, float Amount)> RecipeMaterials(ComplexRecipe.RecipeElement element)
    {
        var choices = element.possibleMaterials;
        var quantities = element.possibleMaterialAmounts;
        if (choices == null || choices.Length <= 1)
        {
            yield return (choices is { Length: 1 } ? choices[0] : element.material,
                quantities is { Length: 1 } ? quantities[0] : element.amount);
            yield break;
        }

        for (int index = 0; index < choices.Length; index++)
            yield return (choices[index], quantities?.Length == choices.Length ? quantities[index] : element.amount);
    }

    internal static IEnumerable<ComplexRecipe> PlannableFabricatorRecipes(ComplexFabricator fabricator)
    {
        var current = fabricator.CurrentWorkingOrder;
        var discovered = DiscoveredResources.Instance;
        var inventory = fabricator.GetMyWorld()?.worldInventory;
        var forbidden = fabricator.ForbiddenTags;
        foreach (var recipe in fabricator.GetRecipes())
        {
            if (!FabricatorCyclePlan.Supports(recipe))
                continue;
            if (recipe == current || fabricator.IsRecipeQueued(recipe) || DebugHandler.InstantBuildMode)
            {
                yield return recipe;
                continue;
            }

            // The native machine catalog includes recipes the save has yet to discover or unlock.
            if (recipe.RequiresTechUnlock())
            {
                if (recipe.IsRequiredTechOrPOIUnlocked() &&
                    (!recipe.RequiresAllIngredientsDiscovered || recipe.ingredients.All(IsDiscovered)))
                    yield return recipe;
            }
            else if (recipe.ingredients.Length == 0 || recipe.ingredients.Any(IsDiscovered) || recipe.ingredients.Any(HasMaterial))
                yield return recipe;
        }

        bool IsDiscovered(ComplexRecipe.RecipeElement input) => discovered?.IsDiscovered(input.material) == true;

        bool HasMaterial(ComplexRecipe.RecipeElement input) =>
            (inventory?.GetAmountWithoutTag(input.material, true, forbidden) ?? 0) +
            (fabricator.inStorage?.GetAmountAvailable(input.material, forbidden) ?? 0) +
            (fabricator.buildStorage?.GetAmountAvailable(input.material, forbidden) ?? 0) >= input.amount;
    }

    private sealed partial class RecipeReader
    {
        private static readonly FieldInfo WorkableUsesLighting = typeof(Workable)
            .GetField("lightEfficiencyBonus", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo WorkableUsesLaboratory = typeof(Workable)
            .GetField("useLaboratoryEfficiencyBonus", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo WorkableInLaboratory = typeof(Workable)
            .GetField("currentlyInLaboratory", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo WorkableMinimumSpeed = typeof(Workable)
            .GetField("minimumAttributeMultiplier", BindingFlags.Instance | BindingFlags.NonPublic);

        private void ReadBuilding(WorldReport report, BuildingComplete building, ComplexFabricator fabricator, float workerBonus,
            bool enabled, float elapsedSeconds)
        {
            FindConverters(building);
            var power = building.GetComponent<Generator>();
            var load = building.GetComponent<EnergyConsumer>();
            var battery = building.GetComponent<Battery>();
            var oilWell = building.GetComponent<OilWellCap>();
            var drill = building.GetSMI<UnderwaterVentDrill.Instance>();
            if (converters.Count == 0 && power == null && load == null && battery == null && fabricator == null && oilWell == null && drill == null)
                return;
            var source = GameText.Source(building.gameObject, GameText.Tr("建筑", "Building"), room: FindRoom(building));
            if (!enabled)
                source = source.WithOption(GameText.Tr("已手动停用", "Manually disabled"));
            else if (building.GetComponent<Operational>()?.IsFunctional == false)
                source = source.WithOption(GameText.Tr("设备未就绪", "Building not functional"));
            double duty = oilWell == null ? 1 : ReadOilWellGas(report, source, oilWell);
            var vent = drill == null ? null : MarineVentRecipes.ConnectedVent(building);
            if (vent != null)
                ReadMarineVent(report, source, drill, vent, load);
            var conversion = oilWell == null ? source : source.WithRecipe(GameText.Tr("含泄压时间", "Including pressure release"));
            if (building.Def.PrefabID == CompostConfig.ID)
                conversion = source.WithRecipe(GameText.Tr("满负荷堆肥 · 需供料与翻堆", "Continuous composting · needs feedstock and turning"));
            ReadConverters(report, conversion, duty, building.gameObject.PrefabID(), allowSupplyPlan: oilWell == null && vent == null);
            if (power is EnergyGenerator generator)
                ReadFuelGenerator(report, building, source, generator);
            if (fabricator != null)
                ReadFabricator(report, source, fabricator, workerBonus, load, elapsedSeconds);
            ReadBuildingPower(report, building, source, source, power is EnergyGenerator ? null : power,
                fabricator == null && vent == null ? load : null, battery, duty);
        }

        private void ReadFuelGenerator(WorldReport report, BuildingComplete building, FlowSource source, EnergyGenerator generator)
        {
            var storage = ReadFuelStorage(generator);
            var inputs = (generator.formula.inputs ?? Array.Empty<EnergyGenerator.InputItem>()).Select(input =>
                (input.tag, PlanningMath.PerCycle(input.consumptionRate))).ToArray();
            var outputs = (generator.formula.outputs ?? Array.Empty<EnergyGenerator.OutputItem>())
                .Select(output => (Element: ElementLoader.FindElementByHash(output.element), output.creationRate))
                .Where(output => output.Element != null)
                .Select(output => new MaterialFlow(Mass(output.Element.tag), PlanningMath.PerCycle(output.creationRate))).ToArray();
            var rated = source.WithBasis(PlanBasis.Recipe);
            var generation = FuelledSource(generator, rated);
            var generated = new MaterialFlow(ResourceKey.Electricity, PlanningMath.CycleEnergy(generator.WattageRating));
            if (generator.CircuitID == CircuitManager.INVALID_ID ||
                !DeferOperatingRecipe(report, rated, storage, inputs, outputs.Append(generated).ToArray(),
                    MeasuredFlow.FuelInput, MeasureFuel.Available, WriteRated))
                WriteRated();

            void WriteRated(string supplyCondition = null)
            {
                var estimate = RatedSupplyCondition(generation, supplyCondition);
                WriteRatedOperation(report, estimate, storage, inputs, outputs, MeasuredFlow.FuelInput,
                    MeasureFuel.Available, MeasureFuel.Available);
                ReadBuildingPower(report, building, source, estimate, generator, null, null, 1);
            }
        }

        private void FindConverters(Component entity)
        {
            converters.Clear();
            entity.GetComponents(converters);
        }

        private void ReadConverters(WorldReport report, FlowSource source, double duty = 1, Tag measuredBuilding = default,
            bool allowSupplyPlan = false)
        {
            source = source.WithBasis(PlanBasis.Recipe);
            var byproduct = converters.Count > 0 ? ConverterByproducts.Read(source.Entity) : null;
            foreach (var converter in converters)
            {
                var inputs = converter.consumedElements ?? Array.Empty<ElementConverter.ConsumedElement>();
                if (inputs.Length > 0 && !inputs.Any(input => input.IsActive))
                    continue;

                var outputs = converter.outputElements ?? Array.Empty<ElementConverter.OutputElement>();
                var configured = inputs.Where(input => input.IsActive).Select(input =>
                    (input.Tag, PlanningMath.PerCycle(converter.GetMassConsumptionRateWithModifiers(input) * duty))).ToArray();
                var products = outputs.Where(output => output.IsActive)
                    .Select(output => (Element: ElementLoader.FindElementByHash(output.elementHash), Output: output))
                    .Where(output => output.Element != null)
                    .Select(output => new MaterialFlow(Mass(output.Element.tag),
                        PlanningMath.PerCycle(converter.GetMassGenerationRateWithModifiers(output.Output) * duty))).ToArray();
                var storage = ReadConverterStorage(converter);
                bool hasByproduct = byproduct != null && inputs.Any(input => input.IsActive &&
                    input.Tag == byproduct.ByproductAssociatedInputTag);
                if (allowSupplyPlan && !hasByproduct &&
                    DeferOperatingRecipe(report, source, storage, configured, products, MeasuredFlow.ConvertedInput,
                        measuredBuilding.IsValid && MeasureConversions.Available, WriteRated))
                    continue;
                WriteRated();

                if (!hasByproduct)
                    continue;
                // Some native converters declare an extra byproduct on the building state machine.
                if (!outputs.Any(output => output.IsActive && ElementLoader.FindElementByHash(output.elementHash)?.tag == byproduct.ByproductTag))
                {
                    var byproductSource = source.WithRecipe(GameText.Label(byproduct.ByproductAssociatedInputTag.ToString()) +
                        " → " + GameText.Label(byproduct.ByproductTag.ToString()));
                    if (byproduct.ByproductIsContinuous)
                        AddMaterial(report, byproductSource.WithBasis(source.Basis | PlanBasis.Capacity), byproduct.ByproductTag,
                            PlanningMath.PerCycle(byproduct.ByproductRate * duty), true, byMass: true, compare: measuredBuilding.IsValid);
                    else
                        report.AddUnquantifiedOutput(GetMaterial(byproduct.ByproductTag).Key, byproductSource);
                }
                byproduct = null;

                void WriteRated(string supplyCondition = null) => WriteRatedOperation(report,
                    RatedSupplyCondition(source, supplyCondition), storage, configured, products, MeasuredFlow.ConvertedInput,
                    measuredBuilding.IsValid && MeasureConversions.Available, measuredBuilding.IsValid);
            }
        }

        private static FlowSource RatedSupplyCondition(FlowSource source, string condition) => condition == null ? source :
            source.WithOption(source.Option.Length == 0 ? condition : source.Option + " · " + condition)
                .WithBasis(condition == CapacityCondition ? source.Basis | PlanBasis.UnfundedCapacity : source.Basis);

        private void WriteRatedOperation(WorldReport report, FlowSource source, Storage storage, (Tag Tag, double Amount)[] inputs,
            MaterialFlow[] outputs, MeasuredFlow flow, bool compareInputs, bool compareOutputs)
        {
            foreach (var input in inputs)
                AddConfiguredInput(report, source, storage, input.Tag, input.Amount, flow, compareInputs);
            WriteFlows(report, source, Array.Empty<MaterialFlow>(), outputs, 1, compare: compareOutputs);
        }

        private void AddRecipe(WorldReport report, FlowSource source, ComplexRecipe recipe, double batches)
        {
            var recipeSource = FabricationSource(source, recipe);
            foreach (var input in recipe.ingredients)
            {
                if (!input.doNotConsume)
                    AddRecipeElement(report, recipeSource, input, batches, false);
            }
            foreach (var output in recipe.results)
                AddRecipeElement(report, recipeSource, output, batches, true);
        }

        private static FlowSource FabricationSource(FlowSource source, ComplexRecipe recipe) =>
            new(source.Id + "/" + recipe.id, source.Name, GameText.Plain(recipe.GetUIName(false)),
                source.Option, source.PrefabId, source.Room, source.Basis, source.Detail, source.Entity);

        private void AddRecipeElement(WorldReport report, FlowSource source, ComplexRecipe.RecipeElement element, double batches, bool output)
        {
            bool alternative = element.possibleMaterials is { Length: > 1 };
            double? commonKcal = null;
            foreach (var (tag, amount) in RecipeMaterials(element))
            {
                double perCycle = amount * batches;
                if (!alternative)
                {
                    AddMaterial(report, source, tag, perCycle, output);
                    continue;
                }
                double kcal = GetMaterial(tag).KcalPerUnit * perCycle;
                if (!commonKcal.HasValue)
                    commonKcal = kcal;
                else if (!PlanningMath.NearlyEqual(commonKcal.Value, kcal))
                    commonKcal = 0;
                string option = GameText.Label(tag.ToString());
                if (source.Option.Length > 0)
                    option = source.Option + " · " + option;
                AddMaterial(report, source.WithOption(option), tag, perCycle, output);
            }
            if (commonKcal is double shared)
                report.Add(ResourceKey.FoodEnergy, source, shared, output);
        }

        internal void ReadBuildings(WorldReport report, float elapsedSeconds)
        {
            // Only fabricators need the typical worker bonus. Don't duplicate every site into routing arrays.
            var fabricators = new Dictionary<BuildingComplete, ComplexFabricator>();
            foreach (var site in report.Sites)
                if (site.Def != null && site.TryGetComponent<ComplexFabricator>(out var machine))
                    fabricators.Add(site, machine);
            var workerBonuses = fabricators.Select(pair => (Prefab: pair.Key.PrefabID(), Bonus: ReadWorkerBonus(pair.Value)))
                .Where(entry => entry.Bonus.HasValue)
                .GroupBy(entry => entry.Prefab)
                .ToDictionary(group => group.Key, group => PlanningMath.Median(group.Select(entry => entry.Bonus.Value)));

            foreach (var building in report.Sites)
            {
                if (building.Def == null) continue;
                var prefab = building.PrefabID();
                if (prefab == "Electrolyzer") report.Electrolyzers.Add(building);
                if (prefab == "WaterPurifier") report.WaterPurifiers.Add(building);
                fabricators.TryGetValue(building, out var fabricator);
                workerBonuses.TryGetValue(prefab, out float bonus);
                bool enabled = building.GetComponent<BuildingEnabledButton>()?.IsEnabled != false;
                if (prefab == UnderwaterRanchStationConfig.ID || prefab == UnderwaterShearingStationConfig.ID ||
                    prefab == UnderwaterMilkingStationConfig.ID)
                    RegisterAquaticRanch(building);
                if (enabled)
                {
                    RegisterToilet(building);
                    RegisterDiningTable(building);
                    ReadSanitizer(report, building);
                    RegisterFeeder(building);
                }
                ReadBuilding(report, building, fabricator, bonus, enabled, elapsedSeconds);
            }
        }

        private static double ReadOilWellGas(WorldReport report, FlowSource source, OilWellCap well)
        {
            double fillRate = well.addGasRate;
            double releaseRate = well.releaseGasRate;
            if (!(fillRate > 0))
                return 1;
            if (!(releaseRate > 0))
                return 0;

            // A complete pressure cycle accumulates and releases the same mass.
            double drillingShare = releaseRate / (fillRate + releaseRate);
            AddMass(report, source.WithRecipe(GameText.Tr("周期泄压", "Periodic pressure release")), well.gasElement,
                fillRate * drillingShare, true);
            return drillingShare;
        }

        private static float? ReadWorkerBonus(ComplexFabricator fabricator)
        {
            var workable = fabricator == null ? null : fabricator.Workable;
            var worker = workable == null ? null : workable.worker;
            var attribute = workable == null ? null : workable.AttributeConverter;
            if (worker == null || attribute == null)
                return null;
            return worker.GetAttributeConverter(attribute.Id)?.Evaluate();
        }

        private static (double Speed, bool Lit, bool Laboratory) FabricatorSpeed(ComplexFabricator fabricator, float typicalWorkerBonus)
        {
            var workable = fabricator.Workable;
            if (workable == null)
                return (1, false, false);
            var worker = workable.worker;
            var light = DUPLICANTSTATS.STANDARD.Light;
            int cell = worker == null ? Grid.InvalidCell : Grid.PosToCell(worker);
            bool lit = WorkableUsesLighting?.GetValue(workable) is true && Grid.IsValidCell(cell) &&
                Grid.LightIntensity[cell] > light.NO_LIGHT;
            bool lab = WorkableUsesLaboratory?.GetValue(workable) is true &&
                WorkableInLaboratory?.GetValue(workable) is true;

            // The native efficiency method publishes status items. Read the terms without changing the worker.
            double bonus = worker == null ? typicalWorkerBonus : ReadWorkerBonus(fabricator) ?? 0;
            double speed = 1 + bonus + workable.GetTotalEfficiencyBoost() +
                (lit ? light.LIGHT_WORK_EFFICIENCY_BONUS : 0) + (lab ? 0.1 : 0);
            return (Math.Max(WorkableMinimumSpeed?.GetValue(workable) is float minimum ? minimum : 0.5, speed), lit, lab);
        }

        private void ReadFabricator(WorldReport report, FlowSource source, ComplexFabricator fabricator, float workerBonus,
            EnergyConsumer load, float elapsedSeconds)
        {
            var recipes = PlannableFabricatorRecipes(fabricator).ToArray();
            var current = fabricator.CurrentWorkingOrder;
            var (speed, lit, lab) = FabricatorSpeed(fabricator, workerBonus);
            double timeMultiplier = fabricator.GetTotalSpeedModifier() / speed;
            string speedDetail = GameText.Tr($"工速 ×{speed:0.##}", $"Work speed ×{speed:0.##}");
            if (lit)
                speedDetail += GameText.Tr(" · 含照明", " · lit workspace");
            if (lab)
                speedDetail += GameText.Tr(" · 含实验室", " · laboratory");
            source = source.WithDetail(speedDetail);
            var plan = fabricator.GetComponent<FabricatorCyclePlan>();
            var manual = new List<(ComplexRecipe Recipe, double Batches)>();
            double manualSeconds = 0;
            foreach (var recipe in recipes)
            {
                double seconds = recipe.time * timeMultiplier;
                if (!(seconds > 0) || double.IsInfinity(seconds))
                    continue;
                double batches = 0;
                bool configured = plan?.TryGetBatches(recipe.id, out batches) == true;
                RegisterRecipeMaterials(report, source.PrefabId, recipe,
                    configured || recipe == current || fabricator.IsRecipeQueued(recipe));
                if (configured)
                {
                    manual.Add((recipe, batches));
                    manualSeconds += batches * seconds;
                }
            }

            var queue = FabricatorOrderProjection.Read(fabricator, recipes, timeMultiplier, elapsedSeconds);
            var work = new FabricatorWorkEstimate(timeMultiplier, manualSeconds, manual.Count > 0, queue);
            report.FabricatorWork[fabricator.gameObject] = work;
            if (work.HasPlan)
            {
                var reference = Requires(source, GameText.Tr("手动批次参考", "Manual batch reference")).WithBasis(PlanBasis.ManualBatches);
                foreach (var (recipe, batches) in manual)
                    if (batches > 0)
                        AddRecipe(report, reference, recipe, batches * work.Scale);
            }

            foreach (var recipe in recipes)
            {
                int count = fabricator.GetRecipeQueueCount(recipe);
                double seconds = work.SecondsFor(recipe);
                if (!(seconds > 0) || !double.IsFinite(seconds))
                    continue;

                if (count == ComplexFabricator.QUEUE_INFINITE)
                {
                    var steady = source.WithBasis(PlanBasis.LongRun | PlanBasis.AutomaticBatches | PlanBasis.RepeatingOrder);
                    if (!RegisterRepeatingRecipe(fabricator, FabricationSource(steady, recipe), recipe, seconds))
                        AddRecipe(report, Requires(steady, GameText.Tr("持续订单待确认条件", "Repeating order needs confirmed conditions")),
                            recipe, 1);
                    continue;
                }

                if (!queue.TryGetValue(recipe, out var projected))
                    continue;
                var shortTerm = Requires(source, GameText.Tr("有限订单 · 本周期", "Finite order · this cycle"))
                    .WithBasis(PlanBasis.Queue).WithDetail(speedDetail + " · " + projected.Description);
                if (projected.Completed > 0)
                    AddRecipe(report, shortTerm, recipe, projected.Completed);
                AddSustainedPower(report, FabricationSource(shortTerm, recipe), load, projected.Seconds / PlanningMath.SecondsPerCycle);
            }
        }

        private void RegisterRecipeMaterials(WorldReport report, string prefabId, ComplexRecipe recipe, bool configured)
        {
            foreach (var element in recipe.ingredients.Where(input => !input.doNotConsume).Concat(recipe.results))
            {
                foreach (var (tag, _) in RecipeMaterials(element))
                {
                    var key = GetMaterial(tag).Key;
                    report.RegisterFabricatorSource(key, prefabId, configured);
                    if (key.Unit == FlowUnit.Kilocalories)
                        report.RegisterFabricatorSource(ResourceKey.FoodEnergy, prefabId, configured);
                }
            }
        }
    }
}
