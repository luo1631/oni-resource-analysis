using System;
using System.Collections.Generic;
using System.Linq;
using Klei.AI;

namespace OniResourceBalance;

internal readonly struct HarvestTiming
{
    internal readonly double? Interval;
    internal readonly double? RipeIn;
    internal readonly double? NaturalHarvestIn;
    internal readonly bool Stalled;

    internal HarvestTiming(double? interval, double? ripeIn, double? naturalHarvestIn, bool stalled)
    {
        Interval = interval;
        RipeIn = ripeIn;
        NaturalHarvestIn = naturalHarvestIn;
        Stalled = stalled;
    }
}

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        internal void ReadPlants(WorldReport report, List<PlantablePlot> plots, IEnumerable<Growing> growingPlants)
        {
            // KPrefabID equality compares prefab tags rather than individual plants.
            var seen = new HashSet<int>();
            foreach (var plot in plots)
            {
                if (plot == null || !plot.ValidPlant)
                    continue;
                var plant = plot.plant;
                if (plant == null || plant.HasTag(GameTags.Uprooted) || plant.HasTag(GameTags.Dead))
                    continue;
                var growing = plant.GetComponent<Growing>();
                if (growing != null && growing.IsWildPlanted() || !seen.Add(plant.GetInstanceID()))
                    continue;

                var room = FindRoom(plant);
                bool tended = plant.GetComponent<Effects>()?.Get("FarmTinker") != null;
                report.Plants.Add(plant.gameObject);
                ReadPlant(report, plant, growing, room, tended, default);
                ReadBranches(report, plant, room);
            }

            foreach (var growing in growingPlants)
            {
                var plant = growing.GetComponent<KPrefabID>();
                if (plant == null || !growing.IsWildPlanted() || plant.HasTag(GameTags.Uprooted) || plant.HasTag(GameTags.Dead) ||
                    PlantBranches.FindRoot(plant) != null || !seen.Add(plant.GetInstanceID()))
                    continue;
                var room = FindRoom(plant);
                ReadPlant(report, plant, growing, room, false, default, wild: true);
                ReadBranches(report, plant, room, wild: true);
            }
        }

        private void ReadBranches(WorldReport report, KPrefabID root, Room room, bool wild = false)
        {
            bool recordsGrowth = root.TryGetComponent<DirectlyEdiblePlant_TreeBranches>(out _) ||
                root.GetSMI<SeaTreeRoot.Instance>() != null;
            foreach (var branch in PlantBranches.Read(root))
            {
                var growing = branch.GetComponent<Growing>();
                ReadPlant(report, branch, growing, room, false, default, root, wild);
                if (!recordsGrowth)
                    continue;
                var sea = branch.GetSMI<SeaTreeBranch.Instance>();
                var maturity = Db.Get().Amounts.Maturity.Lookup(branch);
                double rate = ProjectedDelta(maturity, baseline: sea != null
                    ? sea.IsWild ? sea.wildGrowingRate : sea.baseGrowingRate : growing?.smi?.baseGrowingRate);
                var source = PlantSource(root, room, wild)
                    .WithRecipe(GameText.Tr("已成形分枝生长", "Growth of existing branches"));
                if (sea?.IsWilting == true || growing != null && !growing.IsGrowing() && !growing.IsGrown())
                    source = Requires(source, GameText.Tr("等待生长条件", "Waiting for growth conditions"));
                report.Add(PlantGrowth(root.PrefabTag), source, PlanningMath.PerCycle(rate), true);
            }
        }

        private void ReadPlant(WorldReport report, KPrefabID plant, Growing growing, Room room, bool tended,
            ModifierProjection projection, KPrefabID sourcePlant = null, bool wild = false)
        {
            var source = PlantSource(sourcePlant != null ? sourcePlant : plant, room, wild);
            FindConverters(plant);
            ReadConverters(report, source);
            var irrigation = wild ? null : plant.GetDef<IrrigationMonitor.Def>()?.consumedElements;
            var fertilizer = wild ? null : plant.GetDef<FertilizationMonitor.Def>()?.consumedElements;
            if (tended)
                ReadTendingCost(report, source, plant.GetComponent<Tinkerable>());

            var maturity = growing == null ? null : Db.Get().Amounts.Maturity.Lookup(plant);
            var growthModifier = growing?.smi?.baseGrowingRate;
            double progressRate = ProjectedDelta(maturity, projection, growthModifier);
            bool stalled = growing != null && !growing.IsGrowing() && !growing.IsGrown();
            var growth = stalled ? Requires(source, GameText.Tr("等待生长条件", "Waiting for growth conditions")) : source;
            if (plant.TryGetComponent<DirectlyEdiblePlant_Growth>(out _))
                report.Add(PlantGrowth(plant.PrefabTag), growth, PlantGrowthPerCycle(plant.PrefabTag, maturity, progressRate), true);

            if (!ReadHarvest(report, plant, source, growing, maturity, progressRate, stalled, tended, projection, irrigation, fertilizer))
            {
                AddPlantInputs(report, source, irrigation);
                AddPlantInputs(report, source, fertilizer);
            }
        }

        private static FlowSource PlantSource(KPrefabID plant, Room room, bool wild)
        {
            var source = GameText.Source(plant.gameObject, wild ? "WildPlant" : "FarmedPlant", room: room);
            return wild ? source.WithDetail(GameText.Tr("野生植株 · 按本株自然生长速率", "Wild plant · native growth rate")) : source;
        }

        private void AddPlantInputs(WorldReport report, FlowSource source, PlantElementAbsorber.ConsumeInfo[] inputs)
        {
            if (inputs == null)
                return;
            if (inputs.Length > 1)
                source = source.WithOption(GameText.Tr("可替换的灌溉或肥料", "Alternative irrigation or fertilizer"));
            foreach (var input in inputs)
                AddMaterial(report, source, input.tag, PlanningMath.PerCycle(input.massConsumptionRate), false, byMass: true);
        }

        private bool ReadHarvest(WorldReport report, KPrefabID plant, FlowSource source, Growing growing,
            AmountInstance maturity, double progressRate, bool stalled, bool tended, ModifierProjection projection,
            PlantElementAbsorber.ConsumeInfo[] irrigation, PlantElementAbsorber.ConsumeInfo[] fertilizer)
        {
            var crop = PlantBranches.HasDirectCrop(plant) ? plant.GetComponent<Crop>()?.cropVal : null;
            if (crop?.products is not { Count: > 0 })
                return false;

            var branch = plant.GetSMI<SeaTreeBranch.Instance>();
            var ageRate = growing?.shouldGrowOld == true ? growing.smi?.getOldRate : null;
            bool ripe = growing?.IsGrown() ?? (plant.GetComponent<Harvestable>()?.CanBeHarvested == true);
            double? structureIn = 0;
            if (branch != null)
            {
                // The branch grows once. Fruit uses a separate amount and grows after every harvest.
                var structure = Db.Get().Amounts.Maturity.Lookup(plant);
                structureIn = branch.IsGrown ? 0 : RemainingCycles(structure, ProjectedDelta(structure,
                    baseline: branch.IsWild ? branch.wildGrowingRate : branch.baseGrowingRate));
                maturity = Db.Get().Amounts.Maturity2.Lookup(plant);
                progressRate = ProjectedDelta(maturity, projection,
                    branch.IsWild ? branch.wildFruitGrowingRate : branch.baseFruitGrowingRate);
                ageRate = branch.getOldRate;
                ripe = branch.IsReadyForHarvest;
                stalled = branch.IsWilting;
            }

            double? interval = maturity == null
                ? PlanningMath.CyclesToComplete(crop.cropDuration, 1)
                : PlanningMath.CyclesToComplete(maturity.GetMax() - maturity.GetMin(), progressRate);
            double? ripeIn = ripe ? 0 : stalled ? null : structureIn + RemainingCycles(maturity, progressRate);
            var oldAge = ageRate == null ? null : Db.Get().Amounts.OldAge.Lookup(plant);
            double aging = ProjectedDelta(oldAge, baseline: ageRate);
            double? wait = oldAge == null ? null : PlanningMath.CyclesToComplete(oldAge.GetMax() - oldAge.GetMin(), aging);
            double? naturalIn = stalled ? null : ripe ? RemainingCycles(oldAge, aging) : ripeIn + wait;
            var harvest = source.WithRecipe(tended ? GameText.Tr("收获 · 农夫之触", "Harvest · Farmer's Touch") : GameText.Tr("收获", "Harvest"))
                .WithBasis(PlanBasis.TimedHarvest);
            if (!interval.HasValue && PlanningMath.CyclesToComplete(crop.cropDuration, 1) is double nativeInterval && nativeInterval > 0)
            {
                interval = nativeInterval;
                harvest = Requires(harvest, GameText.Tr("恢复生长后 · 按原生种植周期", "After growth resumes · native crop duration"));
            }
            if (plant.GetComponent<HarvestDesignatable>() is { HarvestWhenReady: false })
            {
                if (wait.HasValue)
                {
                    interval += wait;
                    harvest = harvest.WithBasis(harvest.Basis | PlanBasis.LongRun)
                        .WithRecipe(GameText.Tr("自然掉落", "Natural drop"));
                }
                else
                    harvest = Requires(harvest, GameText.Tr("按及时人工收获估算", "With prompt manual harvest"));
            }
            if (!crop.renewable)
                harvest = Requires(harvest, GameText.Tr("每次收获后补种", "Replant after each harvest"));

            if (!report.HarvestTimings.TryGetValue(source.Entity, out var timings))
                report.HarvestTimings.Add(source.Entity, timings = new List<HarvestTiming>());
            timings.Add(new HarvestTiming(interval, ripeIn, naturalIn, stalled));

            double yield = Db.Get().PlantAttributes.YieldFactor.Lookup(plant)?.GetTotalValue() ?? 1;
            if (!PlanningMath.NearlyEqual(yield, 1))
                harvest = harvest.WithDetail(GameText.Tr($"每次采收按产量倍率 ×{yield:0.##}", $"Harvest yield multiplier ×{yield:0.##}"));
            if (interval is > 0)
            {
                string period = GameText.Tr($"采收间隔 {interval.Value:0.####} 周期", $"Harvest interval {interval.Value:0.####} cycles");
                harvest = harvest.WithDetail(harvest.Detail.Length == 0 ? period : period + " · " + harvest.Detail);
            }
            var standalone = stalled
                ? Requires(harvest, GameText.Tr("生长暂停 · 恢复后估算", "Growth paused · rate after recovery")) : harvest;
            var outputs = new List<MaterialFlow>();
            if (plant.TryGetComponent<SeedProducer>(out var seeds) &&
                seeds.seedInfo.productionType is SeedProducer.ProductionType.Harvest or SeedProducer.ProductionType.HarvestOnly)
            {
                double chance = Math.Clamp((seeds.seedDropChances + seedHarvestBonus) * seeds.seedDropChanceMultiplier, 0, 1);
                var seed = source.WithRecipe(GameText.Tr("采收额外掉种", "Bonus seed on harvest")).WithBasis(PlanBasis.PerHarvest)
                    .WithOption(GameText.Tr("复制人完成一次采收的原生期望量", "Native expected yield from one duplicant harvest"));
                var seedTag = new Tag(seeds.seedInfo.seedId);
                AddMaterial(report, seed, seedTag, chance, true);
                if (!stalled && harvest.Option.Length == 0 && interval is > 0 &&
                    plant.GetComponent<HarvestDesignatable>() is { HarvestWhenReady: true })
                {
                    var material = GetMaterial(seedTag);
                    outputs.Add(new MaterialFlow(material.Key, material.Amount(chance / interval.Value, false)));
                }
            }
            foreach (var product in crop.products)
            {
                var tag = new Tag(product.cropId);
                double amount = product.quantity * yield;
                if (!(amount > 0) || !tag.IsValid)
                    continue;
                var material = GetMaterial(tag);
                if (!stalled)
                {
                    double? due = plant.GetComponent<HarvestDesignatable>()?.HarvestWhenReady == false ? naturalIn : ripeIn;
                    double batch = material.Amount(amount, false);
                    report.RecordHarvest(material.Key, due, batch);
                    if (material.Key.Unit == FlowUnit.Kilocalories && eaters?.Any(d=>PermitsFood(d.Consumer,tag)) == true)
                        report.Meals.Consider(source.Entity, material.Key, batch, due);
                }
                if (interval is double cycles && cycles > 0)
                {
                    outputs.Add(new MaterialFlow(material.Key, material.Amount(amount / cycles, false)));
                }
                else
                    report.AddUnquantifiedOutput(GetMaterial(tag).Key, Requires(standalone,
                        GameText.Tr("收获节拍待确认", "Harvest interval pending")));
            }

            bool canProject = outputs.Count > 0 && harvest.Option.Length == 0 && irrigation is not { Length: > 1 } &&
                fertilizer is not { Length: > 1 } && (!stalled || NeedsOnlyPlantSupplies(plant, growing));
            if (canProject)
            {
                var inputs = SumMaterials((irrigation ?? Array.Empty<PlantElementAbsorber.ConsumeInfo>())
                    .Concat(fertilizer ?? Array.Empty<PlantElementAbsorber.ConsumeInfo>())
                    .Select(input =>
                    {
                        var material = GetMaterial(input.tag);
                        return new MaterialFlow(material.Key, material.Amount(PlanningMath.PerCycle(input.massConsumptionRate), true));
                    }).Where(input => input.Amount > 0 && double.IsFinite(input.Amount) && !string.IsNullOrEmpty(input.Key.Id)));
                if (inputs.Length > 0)
                {
                    sustainedProcesses.Add(new SustainedProcess(harvest.WithBasis(harvest.Basis | PlanBasis.LongRun),
                        inputs, SumMaterials(outputs), established: !stalled));
                    return true;
                }
                // Only native renewable crops with no required feed qualify.
                // Failed conversion of a required tag must not create free food.
                if (!stalled && !(irrigation?.Length > 0) && !(fertilizer?.Length > 0))
                {
                    var route = new SupplyRoute(standalone, 1);
                    foreach (var product in SumMaterials(outputs)) route.Add(product.Key, product.Amount, true);
                    if (route.Valid) report.SupplyRoutes.Add(route);
                }
            }

            WriteFlows(report, standalone, Array.Empty<MaterialFlow>(), SumMaterials(outputs), 1);
            return false;
        }

        private static bool NeedsOnlyPlantSupplies(KPrefabID plant, Growing growing)
        {
            if (growing?.smi?.IsStalledByCustomCondition() == true || !plant.TryGetComponent<WiltCondition>(out var wilt))
                return false;
            var causes = new List<WiltCondition.Condition>();
            wilt.CurrentWiltSources(causes);
            return causes.Count > 0 && causes.All(cause => cause is WiltCondition.Condition.Fertilized or WiltCondition.Condition.Irrigation);
        }

        private static double? RemainingCycles(AmountInstance progress, double rate) => progress == null ? null :
            PlanningMath.CyclesToComplete(Math.Max(0, progress.GetMax() - progress.value), rate);
    }
}
