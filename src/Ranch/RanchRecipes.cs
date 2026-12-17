using System;
using System.Collections.Generic;
using System.Linq;
using Klei.AI;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    private static ResourceKey PlantGrowth(Tag tag) => new(tag.ToString(), FlowUnit.PlantGrowth);

    internal static Tag AdultCritter(CreatureBrain creature) =>
        creature.GetSMI<BabyMonitor.Instance>()?.def.adultPrefab ?? creature.gameObject.PrefabID();

    internal static Room StableRoom(CreatureBrain creature)
    {
        if (!IsTameResident(creature))
            return null;
        return PenRoom(FindRoom(creature));
    }

    internal static bool IsLiveCritter(CreatureBrain creature) =>
        creature != null && !creature.HasTag(GameTags.Dead) && !creature.HasTag(GameTags.Stored);

    private static bool IsLiveResident(CreatureBrain creature) =>
        IsLiveCritter(creature) && creature.GetSMI<WildnessMonitor.Instance>() != null;

    private static bool IsTame(CreatureBrain creature) => creature.GetSMI<WildnessMonitor.Instance>()?.IsWild() == false;

    private static bool IsTameResident(CreatureBrain creature) => IsLiveResident(creature) && IsTame(creature);

    private static Room PenRoom(Room room) => room?.roomType == Db.Get().RoomTypes.CreaturePen ? room : null;

    internal static double? OriginalGrowthMaximum(Tag plant, AmountInstance maturity)
    {
        var original = Db.Get().traits.Get(plant + "Original");
        return original?.SelfModifiers.Find(modifier => modifier.AttributeId == maturity.amount.maxAttribute.Id)?.Value;
    }

    private static double PlantGrowthPerCycle(Tag plant, AmountInstance maturity, double rate)
    {
        if (maturity == null || !(maturity.GetMax() > 0))
            return 0;
        double maximum = maturity.GetMax();
        return PlanningMath.PerCycle(rate) * ((OriginalGrowthMaximum(plant, maturity) ?? maximum) / maximum);
    }

    private sealed partial class RecipeReader
    {
        private readonly struct DietChoice
        {
            internal readonly Tag Food;
            internal readonly Diet.Info Info;
            internal readonly bool Checked;

            internal DietChoice(Tag food, Diet.Info info, bool isChecked)
            {
                Food = food;
                Info = info;
                Checked = isChecked;
            }

            internal bool Quantified => Info.foodType is not (Diet.Info.FoodType.EatPrey or Diet.Info.FoodType.EatButcheredPrey)
                && Info.caloriesPerKg > 0 && !float.IsInfinity(Info.caloriesPerKg);
        }

        private sealed class FeederSupply
        {
            internal int Cell;
            internal readonly HashSet<Tag> Tags = new();
            internal readonly HashSet<Storage> Storages = new();
            internal readonly Dictionary<Tag, double> Demand = new();
            internal readonly List<RanchFeed> Rations = new();
            internal bool HasUnresolvedTags;
        }

        private readonly Dictionary<(Room Room, FishOvercrowingManager.Pond Pond), FeederSupply> feederFilters = new();
        private readonly Dictionary<FishOvercrowingManager.Pond, Room> aquaticStables = new();

        private void RegisterAquaticRanch(BuildingComplete building)
        {
            var room = PenRoom(FindRoom(building));
            var ponds = FishOvercrowingManager.Instance;
            if (room == null || ponds == null)
                return;
            foreach (int cell in building.PlacementCells)
            {
                if (Grid.IsValidCell(cell))
                    AssociatePondWithStable(ponds.GetPond(cell), room);
            }
        }

        private void AssociatePondWithStable(FishOvercrowingManager.Pond pond, Room room)
        {
            // A pond touching multiple stables cannot establish a resident's room by itself.
            if (pond != null && room != null && !aquaticStables.TryAdd(pond, room) && aquaticStables[pond] != room)
                aquaticStables[pond] = null;
        }

        private void RegisterFeeder(BuildingComplete building)
        {
            var feeder = building.GetComponent<CreatureFeeder>();
            if (feeder == null)
                return;
            var filter = building.GetComponent<TreeFilterable>()?.AcceptedTags;
            var target = feeder.GetTargetFeederCell();
            int cell = Grid.XYToCell(target.x, target.y);
            if (!Grid.IsValidCell(cell))
                return;
            var room = PenRoom(Game.Instance?.roomProber?.GetCavityForCell(cell)?.room);
            bool aquatic = building.gameObject.PrefabID() == FishFeederConfig.ID;
            var pond = aquatic ? FishOvercrowingManager.Instance?.GetPond(cell) : null;
            if (aquatic ? pond == null : room == null)
                return;
            AssociatePondWithStable(pond, room);
            var site = (aquatic ? null : room, pond);

            if (!feederFilters.TryGetValue(site, out var configured))
            {
                configured = new FeederSupply { Cell = cell };
                feederFilters.Add(site, configured);
            }
            if (filter != null)
            {
                foreach (var tag in filter)
                {
                    if (Assets.TryGetPrefab(tag) == null && ElementLoader.FindElementByTag(tag) == null)
                        configured.HasUnresolvedTags = true;
                    else
                        configured.Tags.Add(tag);
                }
            }
            foreach (var storage in feeder.storages ?? Array.Empty<Storage>())
            {
                if (storage != null)
                    configured.Storages.Add(storage);
            }
        }

        internal void ReadCreatures(WorldReport report, IEnumerable<Brain> brains)
        {
            var creatures = brains.OfType<CreatureBrain>().Where(IsLiveCritter).ToArray();
            var planned = new HashSet<int>();
            foreach (var kelpole in creatures.Where(creature => creature.gameObject.PrefabID() == SeaFairyConfig.ID))
            {
                // Kelpoles have a native lifespan and drops but do not have domestication state.
                var source = GameText.Source(kelpole.gameObject, GameText.Tr("水生动物", "Aquatic critter"), room: FindRoom(kelpole));
                ReadLifetimeDrops(report, source, kelpole);
                planned.Add(kelpole.GetInstanceID());
            }
            var sites = creatures.Where(creature => creature.GetSMI<WildnessMonitor.Instance>() != null).Select(creature =>
            {
                var room = PenRoom(FindRoom(creature));
                bool tame = IsTame(creature);
                bool aquatic = creature.HasTag(GameTags.SwimmingCreature);
                var pond = aquatic ? FishOvercrowingManager.Instance?.GetPond(Grid.PosToCell(creature)) : null;
                if (room == null && tame && pond != null)
                    aquaticStables.TryGetValue(pond, out room);
                var feedKey = (aquatic ? null : room, pond);
                feederFilters.TryGetValue(feedKey, out var feed);
                return (Creature: creature, Room: room, Pond: pond, Tame: tame, Feed: feed);
            }).Where(entry => entry.Room != null || (entry.Tame && entry.Feed != null))
                .GroupBy(entry => (entry.Room, Pond: entry.Room == null ? entry.Pond : null));
            var breeding = new List<(CreatureBrain Creature, Tag Adult, FlowSource Source, AnimalForecast Forecast)>();
            foreach (var site in sites)
            {
                var room = site.Key.Room;
                int siteCell;
                string name;
                if (room != null)
                {
                    var cavity = room.cavity;
                    siteCell = Grid.XYToCell(cavity.minX, cavity.minY);
                    name = GameText.Plain(room.GetProperName()) + $" ({cavity.minX}, {cavity.minY})";
                }
                else
                {
                    siteCell = site.First().Feed.Cell;
                    var cell = Grid.CellToXY(siteCell);
                    name = GameText.Tr("养殖水池", "Managed pond") + $" ({cell.x}, {cell.y})";
                }
                var ranch = new RanchReport(name, siteCell, room != null);
                var groups = site.GroupBy(entry => (Adult: AdultCritter(entry.Creature), entry.Pond, entry.Tame));
                foreach (var group in groups)
                {
                    var samples = group.Select(entry => (entry.Creature, entry.Feed,
                        Rate: ActiveEggRate(entry.Creature, default))).ToArray();
                    double peerRate = PlanningMath.Median(samples.Where(sample => sample.Rate > 0).Select(sample => (float)sample.Rate));
                    foreach (var sample in samples)
                    {
                        var forecast = ForecastAnimal(sample.Creature, group.Key.Adult, sample.Rate, peerRate);
                        forecast.WaterCells = group.Key.Pond?.cellCount;
                        if (sample.Feed != null && group.Key.Tame)
                            forecast.Feeds = sample.Feed.Rations;
                        if (!group.Key.Tame)
                            forecast.Status = GameText.Tr("野生 · ", "Wild · ") + forecast.Status;
                        ranch.Animals.Add(forecast);
                        var source = ReadCreature(report, sample.Creature, room, group.Key.Tame ? sample.Feed : null,
                            group.Key.Tame, forecast);
                        planned.Add(sample.Creature.GetInstanceID());
                        breeding.Add((sample.Creature, group.Key.Adult, source, forecast));
                    }
                }
                report.Ranches.Add(ranch);
            }
            foreach (var creature in creatures)
            {
                int cell = Grid.PosToCell(creature);
                if (!Grid.IsValidCell(cell) || !Grid.IsVisible(cell) || !planned.Add(creature.GetInstanceID()))
                    continue;
                Tag adult = AdultCritter(creature);
                var forecast = ForecastAnimal(creature, adult, ActiveEggRate(creature, default), 0);
                var source = ReadCreature(report, creature, null, null, IsTame(creature), forecast);
                breeding.Add((creature, adult, source, forecast));
            }
            foreach (var feed in feederFilters.Values.Where(feed => feed.Storages.Count > 0))
            {
                foreach (var food in feed.Tags)
                {
                    feed.Demand.TryGetValue(food, out double demand);
                    feed.Rations.Add(new RanchFeed(food.ToString(), demand,
                        feed.Storages.Sum(storage => (double)storage.GetMassAvailable(food))));
                }
            }
            foreach (var (creature, adult, source, forecast) in breeding)
                ReadBreeding(report, source, creature, adult, forecast);
        }

        private FlowSource ReadCreature(WorldReport report, CreatureBrain creature, Room room, FeederSupply feed, bool tame,
            AnimalForecast forecast)
        {
            string kind = tame ? GameText.Tr("驯化动物", "Tame critter") : GameText.Tr("野生动物", "Wild critter");
            var source = GameText.Source(creature.gameObject, kind, room: room)
                .WithPrefab(AdultCritter(creature).ToString());
            if (!tame)
                source = WithRanchCondition(source, GameText.Tr("野生个体", "Wild individual"));
            if (room == null)
                source = WithRanchCondition(source, feed != null
                    ? GameText.Tr("养殖水池 · 畜舍条件待确认", "Managed pond · stable conditions unconfirmed")
                    : GameText.Tr("畜舍外 · 按当前个体条件", "Outside stable · current individual conditions"));
            bool starved = NoCalories(creature);
            string feedCondition = starved ? GameText.Tr("等待补料", "Needs feed") : "";
            var production = WithRanchCondition(source, feedCondition);
            bool happy = creature.HasTag(GameTags.Creatures.Happy);
            FindConverters(creature);
            ReadConverters(report, production);
            ReadDiet(report, source, feedCondition, creature.GetSMI<CreatureCalorieMonitor.Instance>(), default, feed, forecast);
            ReadShearing(report, production.WithRecipe(GameText.Tr("剪毛或刮鳞", "Shearing")), creature, default);
            ReadMilk(report, production, creature, default, happy);
            ReadMolts(report, production, creature, happy);
            ReadLifetimeDrops(report, source, creature, forecast);
            return source;
        }

        private static FlowSource WithRanchCondition(FlowSource source, string condition) => condition.Length == 0 ? source :
            source.WithOption(source.Option.Length > 0 ? source.Option + " · " + condition : condition);

        private void ReadDiet(WorldReport report, FlowSource source, string productionCondition, CreatureCalorieMonitor.Instance monitor,
            ModifierProjection projection, FeederSupply supply, AnimalForecast forecast)
        {
            var diet = monitor?.stomach?.diet;
            if (diet == null || monitor.calories == null)
                return;
            float calories = (float)PlanningMath.PerCycle(-CalorieBurnRate(monitor, projection));
            if (!(calories > 0) || float.IsInfinity(calories))
                return;

            forecast.ReserveCycles = Math.Max(0, monitor.calories.value - monitor.calories.GetMin()) / calories;
            var plan = forecast.Entity.GetComponent<CritterDietPlan>();
            var foods = diet.infos.SelectMany(info => info.consumedTags).Where(food => food.IsValid).Distinct()
                .Select(food => new DietChoice(food, diet.GetDietInfo(food), plan?.IsSelected(food) == true))
                .Where(food => food.Info != null).ToArray();
            bool undisclosedFood = diet.infos.Any(info => info.consumedTags.Count == 0);
            var choices = foods.Where(food => food.Checked).ToArray();
            bool manual = choices.Length > 0;
            bool feeder = false;
            if (choices.Length == 0)
            {
                if (supply != null && !supply.HasUnresolvedTags)
                {
                    choices = foods.Where(food => food.Quantified && food.Info.foodType == Diet.Info.FoodType.EatSolid &&
                        supply.Tags.Contains(food.Food)).ToArray();
                    feeder = choices.Length > 0;
                }
                if (!feeder)
                    choices = foods;
            }
            bool singleChoice = choices.Length == 1 && (manual || feeder || !undisclosedFood);
            forecast.DietBasis = manual
                ? GameText.Tr("手动选择", "Manual selection")
                : feeder ? GameText.Tr("按喂食器筛选", "From configured feeder")
                : singleChoice ? GameText.Tr("唯一食源", "Only diet option") : GameText.Tr("食谱待确认", "Diet unconfirmed");
            if (choices.Length > 1)
                forecast.DietBasis += GameText.Tr(" · 食物占比待确认", " · shares unconfirmed");
            bool otherFeeding = undisclosedFood || foods.Any(food => food.Info.foodType != Diet.Info.FoodType.EatSolid);
            forecast.HasUnquantifiedDiet = (undisclosedFood && !manual) || choices.Any(food => !food.Quantified);
            var selected = choices.ToDictionary(food => food.Food, food =>
                singleChoice ? 1.0 : (double?)null);
            var dietSource = source.WithRecipe(forecast.DietBasis);
            if (feeder && otherFeeding)
                dietSource = WithRanchCondition(dietSource, GameText.Tr("只用喂食器时", "If fed only from the feeder"));
            var alternatives = new List<(FlowSource Source, Tag Product, double Quantity)>();
            foreach (var food in foods)
            {
                bool consider = selected.TryGetValue(food.Food, out double? share);
                float eaten = food.Quantified ? food.Info.ConvertCaloriesToConsumptionMass(calories * (float)(share ?? 1)) : 0;
                float produced = food.Quantified ? food.Info.ConvertConsumptionMassToProducedMass(eaten) : 0;
                forecast.Diets.Add(new RanchDiet(food.Food, food.Info.foodType, food.Quantified ? eaten : null,
                    food.Info.producedElement, produced, food.Checked, share));
                if (!consider || !food.Quantified || !(eaten > 0))
                    continue;
                var candidate = share.HasValue ? dietSource : WithRanchCondition(dietSource, GameText.Label(food.Food.ToString()));
                AddDietInput(report, candidate, food.Food, food.Info.foodType, eaten);
                var production = WithRanchCondition(candidate, productionCondition);
                if (share.HasValue)
                {
                    AddMaterial(report, production, food.Info.producedElement, produced, true, byMass: true);
                    if (production.Option.Length == 0 && food.Info.foodType == Diet.Info.FoodType.EatSolid &&
                        food.Info.producedElement.IsValid && produced > 0)
                    {
                        var material = GetMaterial(food.Food);
                        var product = GetMaterial(food.Info.producedElement);
                        var route = new SupplyRoute(production, 1);
                        route.Add(material.Key, material.Amount(eaten, true), false);
                        route.Add(product.Key, product.Amount(produced, true), true);
                        if (route.Valid) report.SupplyRoutes.Add(route);
                    }
                    if (supply != null && food.Info.foodType == Diet.Info.FoodType.EatSolid && supply.Tags.Contains(food.Food))
                    {
                        supply.Demand.TryGetValue(food.Food, out double previous);
                        supply.Demand[food.Food] = previous + eaten;
                    }
                }
                else
                    alternatives.Add((production, food.Info.producedElement, produced));
            }
            if (alternatives.Count == 0)
                return;
            var first = alternatives[0];
            if (!forecast.HasUnquantifiedDiet && first.Product.IsValid && alternatives.All(option =>
                    option.Product == first.Product && PlanningMath.NearlyEqual(option.Quantity, first.Quantity)))
                AddMaterial(report, WithRanchCondition(dietSource, productionCondition), first.Product, first.Quantity, true, byMass: true);
            else
            {
                foreach (var option in alternatives)
                    AddMaterial(report, option.Source, option.Product, option.Quantity, true, byMass: true);
            }
        }

        private static float CalorieBurnRate(CreatureCalorieMonitor.Instance monitor, ModifierProjection projection)
        {
            // Native updates cache this multiplier on a sim tick and leave it stale during a pause.
            var cached = monitor.deltaCalorieMetabolismModifier;
            float multiplier = 1 - ProjectedValue(monitor.metabolism, projection) / 100f;
            if (cached.Value == multiplier)
                return ProjectedDelta(monitor.calories, projection);

            var current = new AttributeModifier(cached.AttributeId, multiplier, cached.GetDescription(), true);
            return ProjectedDelta(monitor.calories, projection, current, cached);
        }

        private void AddDietInput(WorldReport report, FlowSource source, Tag food, Diet.Info.FoodType type, double eaten)
        {
            if (type == Diet.Info.FoodType.EatSolid)
            {
                AddMaterial(report, source, food, eaten, false, byMass: true);
                return;
            }

            var plant = Assets.TryGetPrefab(food);
            if (plant == null)
                return;
            if (type == Diet.Info.FoodType.EatPlantDirectly &&
                (plant.GetComponent<DirectlyEdiblePlant_Growth>() != null || plant.GetComponent<DirectlyEdiblePlant_TreeBranches>() != null))
                report.Add(PlantGrowth(food), source, eaten);
            if (type == Diet.Info.FoodType.EatPlantStorage)
            {
                var stored = plant.GetComponent<DirectlyEdiblePlant_StorageElement>();
                if (stored != null && stored.tagToConsume.IsValid)
                    AddMaterial(report, source, stored.tagToConsume, eaten, false, byMass: true);
            }
        }

        private void ReadBreeding(WorldReport report, FlowSource source, CreatureBrain creature, Tag adult, AnimalForecast forecast)
        {
            var monitor = creature.GetSMI<FertilityMonitor.Instance>();
            var definition = monitor?.def ?? Assets.TryGetPrefab(adult)?.GetDef<FertilityMonitor.Def>();
            if (definition == null)
                return;

            var eggs = EggShares(definition, monitor?.breedingChances ?? definition.initialBreedingWeights).ToArray();
            forecast.CrackedEggKcal = ExpectedEggKcal(eggs, CrackEggKcal);
            forecast.RaisedOffspringKcal = ExpectedEggKcal(eggs, RaiseOffspringKcal);
            double perCycle = forecast.EggsPerCycle ?? 0;
            var breeding = source.WithRecipe(GameText.Tr("按每周期繁殖速率", "Per-cycle breeding rate"))
                .WithBasis(PlanBasis.CurrentConditions);
            if (!(perCycle > 0))
            {
                if (BaseEggRate(definition) is not double nativeRate)
                    return;
                perCycle = nativeRate;
                breeding = WithRanchCondition(breeding, GameText.Tr("成体可繁殖时 · 原生基础周期", "Fertile adults · native base cycle"));
            }
            else if (forecast.AfterMaturity)
            {
                breeding = WithRanchCondition(breeding, GameText.Tr("成熟后估算 · 持续补料 · 成体初始蛋种概率",
                    "After maturity · stable peers, refills and adult's initial egg weights"));
            }
            else if (forecast.ReserveCycles < 1)
            {
                var foods = forecast.Diets.Where(food => food.Share > 0).ToArray();
                bool supported = foods.Length > 0 && foods.All(food => food.Consumed > 0 && forecast.Feeds.Any(ration =>
                    ration.Id == food.Food.ToString() && ration.KgPerCycle > 0 &&
                    ration.StockKg >= ration.KgPerCycle * (1 - forecast.ReserveCycles)));
                if (!supported)
                    breeding = WithRanchCondition(breeding, GameText.Tr("持续补料条件下", "With continuous feeding"));
            }

            foreach (var (egg, share) in eggs)
                AddMaterial(report, breeding, egg, perCycle * share, true);
        }

        private static IEnumerable<(Tag Egg, double Share)> EggShares(FertilityMonitor.Def definition,
            List<FertilityMonitor.BreedingChance> chances)
        {
            var known = chances?.Where(chance => chance.egg.IsValid && chance.weight > 0 && !float.IsInfinity(chance.weight)).ToArray();
            double total = known?.Sum(chance => (double)chance.weight) ?? 0;
            if (!(total > 0))
            {
                if (definition.eggPrefab.IsValid)
                    yield return (definition.eggPrefab, 1);
                yield break;
            }
            foreach (var chance in known)
                yield return (chance.egg, chance.weight / total);
        }

        private static double? ExpectedEggKcal((Tag Egg, double Share)[] eggs, Func<Tag, double?> kcal)
        {
            if (eggs.Length == 0)
                return null;
            double value = 0;
            foreach (var (egg, share) in eggs)
            {
                if (kcal(egg) is not double food)
                    return null;
                value += share * food;
            }
            return value;
        }

        internal (double? Rate, double? Cracked, double? Raised) ReadBaseEggPlan(Tag adult)
        {
            var definition = Assets.TryGetPrefab(adult)?.GetDef<FertilityMonitor.Def>();
            if (definition == null)
                return default;
            var eggs = EggShares(definition, definition.initialBreedingWeights).ToArray();
            return (BaseEggRate(definition), ExpectedEggKcal(eggs, CrackEggKcal), ExpectedEggKcal(eggs, RaiseOffspringKcal));
        }

        private Dictionary<Tag, double?> eggCrackerHeat;
        private readonly Dictionary<Tag, double?> raisedOffspringHeat = new();

        private double? CrackEggKcal(Tag egg)
        {
            if (eggCrackerHeat == null)
            {
                eggCrackerHeat = new Dictionary<Tag, double?>();
                foreach (var recipe in ComplexRecipeManager.Get().recipes)
                {
                    if (recipe.fabricators?.Contains(new Tag(EggCrackerConfig.ID)) != true ||
                        recipe.ingredients is not { Length: 1 } || recipe.ingredients[0].doNotConsume || recipe.results == null ||
                        recipe.results.Any(output => output.possibleMaterials is { Length: > 1 }))
                        continue;
                    double batchKcal = recipe.results.SelectMany(RecipeMaterials).Sum(product =>
                        FoodKcal(product.Tag, product.Amount, byMass: false));
                    foreach (var (input, amount) in RecipeMaterials(recipe.ingredients[0]))
                    {
                        if (!input.IsValid || !(amount > 0) || float.IsInfinity(amount))
                            continue;
                        double heat = batchKcal / amount;
                        if (!eggCrackerHeat.TryGetValue(input, out var known))
                            eggCrackerHeat.Add(input, heat);
                        else if (known.HasValue && !PlanningMath.NearlyEqual(known.Value, heat))
                            eggCrackerHeat[input] = null;
                    }
                }
            }
            return eggCrackerHeat.TryGetValue(egg, out var value) ? value : null;
        }

        private double? RaiseOffspringKcal(Tag egg)
        {
            if (raisedOffspringHeat.TryGetValue(egg, out var kcal))
                return kcal;
            var incubation = Assets.TryGetPrefab(egg)?.GetDef<IncubationMonitor.Def>();
            var hatchling = incubation == null ? null : Assets.TryGetPrefab(incubation.spawnedCreature);
            var baby = hatchling?.GetDef<BabyMonitor.Def>();
            var adult = baby == null ? hatchling : Assets.TryGetPrefab(baby.adultPrefab);
            kcal = adult == null ? null : DropsPerDeath(adult.GetComponent<Butcherable>())
                .Sum(drop => FoodKcal(drop.Product, drop.Kg, byMass: true));
            raisedOffspringHeat.Add(egg, kcal);
            return kcal;
        }

        private double FoodKcal(Tag food, double amount, bool byMass)
        {
            var material = GetMaterial(food);
            return material.Key.Unit == FlowUnit.Kilocalories && amount > 0 && !double.IsInfinity(amount)
                ? material.Amount(amount, byMass) : 0;
        }

        private void ReadShearing(WorldReport report, FlowSource shear, CreatureBrain creature, ModifierProjection projection)
        {
            shear = shear.WithBasis(shear.Basis | PlanBasis.LongRun);
            var scale = creature.GetSMI<ScaleGrowthMonitor.Instance>();
            if (scale?.scaleGrowth != null)
            {
                var atmosphere = scale.def.targetAtmosphere;
                int cell = Grid.PosToCell(creature);
                var conditional = shear;
                if (atmosphere != 0 && (!Grid.IsValidCell(cell) || Grid.Element[cell].id != atmosphere))
                {
                    var gas = ElementLoader.FindElementByHash(atmosphere);
                    conditional = WithRanchCondition(shear, GameText.Tr("生长气氛 · ", "Growing atmosphere · ") +
                        (gas == null ? atmosphere.ToString() : GameText.Label(gas.tag.ToString())));
                }
                double growth = CompletionsPerCycle(scale.scaleGrowth, ProjectedDelta(scale.scaleGrowth, projection, scale.scaleGrowthModifier));
                AddMaterial(report, conditional, scale.def.itemDroppedOnShear, scale.def.dropMass * growth, true, byMass: true);
            }

            var fed = creature.GetSMI<WellFedShearable.Instance>();
            if (fed?.scaleGrowth != null && fed.def.growthDurationCycles > 0)
            {
                bool wellFed = fed.HasWellFedEffect();
                double growthRate = wellFed ? ProjectedDelta(fed.scaleGrowth, projection) : 0;
                if (!(growthRate > 0))
                    growthRate = (fed.scaleGrowth.GetMax() - fed.scaleGrowth.GetMin()) /
                        (fed.def.growthDurationCycles * PlanningMath.SecondsPerCycle);
                double growth = CompletionsPerCycle(fed.scaleGrowth, growthRate);
                var order = wellFed ? shear : WithRanchCondition(shear, GameText.Tr("等待合适的饲料", "Awaiting suitable feed"));
                string detail = GameText.Tr($"成熟后每次刮取 {fed.def.dropMass:0.##} kg · 基础生长 {fed.def.growthDurationCycles:0.##} 周期",
                    $"{fed.def.dropMass:0.##} kg per full shear · {fed.def.growthDurationCycles:0.##} base growth cycles");
                if (wellFed && RemainingCycles(fed.scaleGrowth, growthRate) is double remaining)
                    detail += remaining > 0
                        ? GameText.Tr($" · 约 {remaining:0.##} 周期成熟", $" · matures in about {remaining:0.##} cycles")
                        : GameText.Tr(" · 已成熟，等待刮取", " · grown and ready to shear");
                AddMaterial(report, order.WithDetail(detail), fed.def.itemDroppedOnShear, fed.def.dropMass * growth, true, byMass: true);
            }

            var element = creature.GetSMI<ElementGrowthMonitor.Instance>();
            if (element?.elementGrowth != null)
            {
                var progress = element.elementGrowth;
                AttributeModifier baseline = null;
                if (element.IsFullyGrown())
                {
                    float temperature = element.lastConsumedTemperature;
                    bool optimal = temperature == 0 ||
                        (temperature >= element.def.minTemperature && temperature <= element.def.maxTemperature);
                    baseline = optimal ? element.growingGrowthModifier : element.stuntedGrowthModifier;
                }
                double growth = CompletionsPerCycle(progress, ProjectedDelta(progress, projection, baseline));
                AddMaterial(report, shear, element.def.itemDroppedOnShear, element.def.dropMass * growth, true, byMass: true);
            }
        }

        private static void ReadMilk(WorldReport report, FlowSource source, CreatureBrain creature, ModifierProjection projection, bool happy)
        {
            var milk = creature.GetSMI<MilkProductionMonitor.Instance>();
            if (milk?.milkAmountInstance != null)
            {
                double max = milk.milkAmountInstance.GetMax();
                if (max > 0)
                    AddMass(report, source.WithRecipe(GameText.Tr("当前产奶效果", "Current milk production effect")),
                        milk.GetMilkElement(), ProjectedDelta(milk.milkAmountInstance, projection) * milk.def.Capacity / max, true);
                if (milk.IsReadyToBeMilked())
                    AddReadyMilk(milk.GetMilkElement(), milk.MilkAmount);
            }

            // Milking can use up the same fertility that would otherwise produce eggs.
            var fertilityMilk = creature.GetSMI<FertilityShearable.Instance>();
            if (fertilityMilk?.IsReadyToBeMilked() == true)
                AddReadyMilk(fertilityMilk.GetMilkElement(), fertilityMilk.def.dropMass);
            if (fertilityMilk?.fertility != null && creature.GetSMI<WildnessMonitor.Instance>()?.IsWild() != true &&
                (!fertilityMilk.def.suppressedByElderly || creature.GetSMI<AgeMonitor.Instance>()?.IsElderly != true) &&
                fertilityMilk.def.percentFertilityConsumedPerMilking > 0)
            {
                var milking = WithRanchCondition(source.WithRecipe(GameText.Tr("挤奶", "Milking")),
                    GameText.Tr("使用生殖进度", "Uses reproduction progress"));
                double fullProgressPerCycle = CompletionsPerCycle(fertilityMilk.fertility, ProjectedDelta(fertilityMilk.fertility, projection));
                if (!(fullProgressPerCycle > 0) || fertilityMilk.def.requiresHappy && !happy)
                {
                    fullProgressPerCycle = BaseEggRate(creature.GetSMI<FertilityMonitor.Instance>()?.def) ?? 0;
                    milking = WithRanchCondition(milking,
                        GameText.Tr("恢复繁殖和挤取条件 · 原生基础周期", "Breeding and milking conditions restored · native base cycle"));
                }
                double mass = fullProgressPerCycle * fertilityMilk.def.dropMass / fertilityMilk.def.percentFertilityConsumedPerMilking;
                AddMass(report, milking, fertilityMilk.GetMilkElement(), mass / PlanningMath.SecondsPerCycle, true);
            }

            void AddReadyMilk(SimHashes element, double amount) =>
                AddMass(report, WithRanchCondition(source.WithRecipe(GameText.Tr("当前已可挤取", "Ready to milk now"))
                    .WithBasis(PlanBasis.Queue | PlanBasis.PerUse), GameText.Tr("安排一次挤取", "With one milking chore")),
                    element, amount / PlanningMath.SecondsPerCycle, true);
        }

        private void ReadMolts(WorldReport report, FlowSource source, CreatureBrain creature, bool happy)
        {
            var molt = creature.GetSMI<MoltDropperMonitor.Instance>();
            if (molt == null || !happy || creature.HasTag(GameTags.Creatures.Hungry))
                return;

            // These native rules limit recurring molts to one per cycle in a suitable cell.
            bool validSite;
            if (molt.def.isReadyToMolt == CrabTuning.IsReadyToMolt)
                validSite = CrabTuning.IsValidDropCell(molt);
            else if (molt.def.isReadyToMolt == BaseSnailConfig.IsReadyToMolt)
                validSite = BaseSnailConfig.IsValidDropCell(molt);
            else
                return;

            var shedding = source.WithRecipe(GameText.Tr("周期性蜕壳", "Recurring molt"));
            if (!validSite)
                shedding = WithRanchCondition(shedding, GameText.Tr("需要合适的蜕壳位置", "Requires a suitable molting cell"));
            AddMaterial(report, shedding, new Tag(molt.def.onGrowDropID), molt.def.massToDrop, true, byMass: true);
        }

        private void ReadLifetimeDrops(WorldReport report, FlowSource source, CreatureBrain creature, AnimalForecast forecast = null)
        {
            var age = creature.GetSMI<AgeMonitor.Instance>()?.age;
            var butcherable = creature.GetComponent<Butcherable>();
            if (butcherable?.drops == null)
                return;

            var deathIn = forecast?.DeathIn ?? (age == null ? null :
                PlanningMath.CyclesToComplete(Math.Max(0, age.GetMax() - age.value), age.GetDelta()));
            if (deathIn is double cycles)
                report.NaturalDeathIn[creature.gameObject] = cycles;
            var turnover = WithRanchCondition(source.WithRecipe(GameText.Tr("死亡掉落", "Death drops")),
                GameText.Tr("按自然寿命与稳定存栏折算", "Natural lifespan at stable population"))
                .WithBasis(PlanBasis.LongRun | PlanBasis.NaturalTurnover);
            double replacements = age != null && creature.GetSMI<BabyMonitor.Instance>() == null ?
                CompletionsPerCycle(age, age.GetDelta()) : 0;
            foreach (var drop in DropsPerDeath(butcherable))
            {
                forecast?.Drops.Add(drop);
                AddMaterial(report, turnover, drop.Product, drop.Kg * replacements, true, byMass: true);
            }
        }

        private static IEnumerable<RanchDrop> DropsPerDeath(Butcherable butcherable)
        {
            if (butcherable?.drops == null)
                yield break;
            foreach (var drop in butcherable.drops)
            {
                var tag = new Tag(drop.Key);
                var prefab = Assets.TryGetPrefab(tag);
                var primary = prefab == null ? null : prefab.GetComponent<PrimaryElement>();
                double kg = primary == null ? 0 : (double)primary.Mass * drop.Value;
                if (kg > 0 && !double.IsInfinity(kg))
                    yield return new RanchDrop(tag, kg);
            }
        }
    }
}
