using System;
using System.Linq;
using System.Collections.Generic;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        private readonly Dictionary<(Tag Input, SimHashes Output, float Intake, float Waste), List<BuildingComplete>> toilets = new();

        private void AddToilet((Tag, SimHashes, float, float) recipe, BuildingComplete building)
        {
            if (!toilets.TryGetValue(recipe, out var group))
                toilets.Add(recipe, group = new());
            group.Add(building);
        }
        private readonly List<BuildingComplete> diningTables = new();
        private float agriculture;
        private float seedHarvestBonus;

        private void RegisterToilet(BuildingComplete building)
        {
            if (building.GetComponent<ToiletWorkableUse>() == null)
                return;

            var flush = building.GetComponent<FlushToilet>();
            if (flush != null)
            {
                AddToilet((FlushToilet.WaterTag, SimHashes.DirtyWater, flush.massConsumedPerUse, flush.massEmittedPerUse), building);
                return;
            }

            var outhouse = building.GetComponent<Toilet>();
            if (outhouse != null)
                AddToilet((SimHashes.Dirt.CreateTag(), outhouse.solidWastePerUse.elementID,
                    outhouse.dirtUsedPerFlush, outhouse.solidWastePerUse.mass), building);
        }

        private void RegisterDiningTable(BuildingComplete building)
        {
            if (building.HasTag(RoomConstraints.ConstraintTags.DiningTableType) && building.TryGetComponent<Storage>(out _))
                diningTables.Add(building);
        }

        private static void ReadSanitizer(WorldReport report, BuildingComplete building)
        {
            if (!building.TryGetComponent<HandSanitizer>(out var sanitizer))
                return;
            var source = GameText.Source(building.gameObject, "Sanitation", GameText.Tr("洗手", "Hand washing"))
                .WithBasis(PlanBasis.PerUse).WithOption(GameText.Tr("供料充足并完成一次使用", "One full use with enough supply"));
            report.Add(Mass(sanitizer.consumedElement.CreateTag()), source, sanitizer.massConsumedPerUse);
            if (sanitizer.outputElement != SimHashes.Vacuum)
                report.Add(Mass(sanitizer.outputElement.CreateTag()), source, sanitizer.massConsumedPerUse, true);
        }

        internal void ReadColony(WorldReport report, IEnumerable<MinionIdentity> minions, WorldInventory inventory)
        {
            var amounts = Db.Get().Amounts;
            var farming = Db.Get().Attributes.Botanist;
            var farmPerk = Db.Get().SkillPerks.CanFarmTinker;
            var farmers = new List<float>();
            var seedHarvesters = new List<float>();
            var diners = new List<(ConsumableConsumer Consumer, double Hunger)>();
            double visits = 0;
            foreach (var minion in minions)
            {
                if (minion == null || minion.HasTag(GameTags.Dead) || minion.HasTag(GameTags.Stored))
                    continue;
                double hunger = ReadMinion(report, minion);
                if (hunger > 0 && minion.TryGetComponent<ConsumableConsumer>(out var consumer))
                    diners.Add((consumer, hunger));
                var seedBonus = minion.GetComponent<Klei.AI.AttributeConverters>()?.Get(Db.Get().AttributeConverters.SeedHarvestChance);
                if (seedBonus != null)
                    seedHarvesters.Add(seedBonus.Evaluate());

                var bladder = amounts.Bladder.Lookup(minion);
                if (bladder != null && bladder.GetDelta() > 0)
                    visits += CompletionsPerCycle(bladder, bladder.GetDelta());
                if (minion.GetComponent<MinionResume>()?.HasPerk(farmPerk) == true)
                    farmers.Add(farming.Lookup(minion)?.GetTotalValue() ?? 0);
            }

            agriculture = PlanningMath.Median(farmers);
            seedHarvestBonus = PlanningMath.Median(seedHarvesters);
            AddToiletFlows(report, visits);
            if (diners.Count > 0)
            {
                AddGarnishFlows(report);
                AddFoodAlternatives(report, inventory, diners);
            }
        }

        private void AddGarnishFlows(WorldReport report)
        {
            if (Garnish.All == null)
                return;
            foreach (var table in diningTables)
            {
                var garnish = Garnish.GetActive(table.GetComponent<Storage>());
                if (garnish == null)
                    continue;
                var source = GameText.Source(table.gameObject, "Garnish", GameText.Tr("餐桌调味", "Dining garnish"))
                    .WithBasis(PlanBasis.PerMeal).WithOption(GameText.Tr("此桌使用当前备料", "A meal at this table with current stock"));
                AddMaterial(report, source, garnish.itemTag, garnish.consumeRate, false, byMass: true);
            }
        }

        private List<(ConsumableConsumer Consumer, double Hunger)> eaters;
        private void AddFoodAlternatives(WorldReport report, WorldInventory inventory,
            List<(ConsumableConsumer Consumer, double Hunger)> diners)
        {
            if (inventory?.HasValidCount != true)
                return;
            eaters = diners;
            var forecast = report.Meals;
            if (Math.Abs(diners.Sum(d=>d.Hunger) - report.CrewCalories) < 0.01)
                forecast.Demand = diners.Select(d=>d.Hunger).ToArray();
            foreach (var food in Available ?? inventory.GetAccessibleAmounts())
            {
                var material = GetMaterial(food.Key);
                if (food.Value <= 0 || material.Key.Unit != FlowUnit.Kilocalories) continue;
                double stock = material.Amount(food.Value, false);
                if (!double.IsFinite(stock) || stock <= 0) continue;
                var allowed = diners.Select(d=>PermitsFood(d.Consumer,food.Key)).ToArray();
                forecast.Food.Add((stock,allowed));
                if (!allowed.Any(a=>a)) forecast.Blocked.Add(material.Key.Id);
                if (report.Resources.TryGetValue(material.Key, out var row) && row.Totals.Consumed > 0) continue;
                double demand = diners.Where((_,i)=>allowed[i]).Sum(d=>d.Hunger);
                var name = GameText.Tr("复制人口粮选择", "Duplicant food choices");
                var source = new FlowSource("RationChoice", name, GameText.Tr("按当前饮食许可", "Current food permissions"),
                    GameText.Tr("以当前库存替换为该餐品的一周期上限", "One-cycle limit if existing stock is chosen"));
                report.Add(material.Key, source, Math.Min(demand, stock), rollupFoodEnergy: false);
            }
            forecast.Allocate();
        }

        private void AddToiletFlows(WorldReport report, double visits)
        {
            if (!(visits > 0))
                return;

            foreach (var entry in toilets)
            {
                var (input, output, intake, waste) = entry.Key;
                var source = GameText.Source(entry.Value[0].gameObject, GameText.Tr("卫生设施", "Sanitation"),
                    GameText.Tr("全殖民地满膀胱折算", "Colony-wide full-bladder visits"));
                if (entry.Value.Count > 1)
                    source = new FlowSource(source.Id, source.Name + $" ×{entry.Value.Count}", source.Recipe,
                        prefabId: source.PrefabId, detail: GameText.Tr("全星球共享一份需求，房间分配见诊断。",
                            "One shared demand. See room readings in Diagnostics."));
                if (toilets.Count > 1)
                    source = source.WithOption(GameText.Tr("按本类厕所统一使用", "If this is the only toilet type used"));
                AddMaterial(report, source, input, intake * visits, false, byMass: true);
                AddMass(report, source, output, waste * visits / PlanningMath.SecondsPerCycle, true);
                if (source.Option.Length == 0 && output == SimHashes.DirtyWater && input == FlushToilet.WaterTag)
                {
                    var route = new SupplyRoute(source, 1);
                    route.Add(Mass(input), intake * visits, false);
                    route.Add(Mass(output.CreateTag()), waste * visits, true);
                    report.SupplyRoutes.Add(route);
                }
            }
        }

        private void ReadTendingCost(WorldReport report, FlowSource source, Tinkerable tinker)
        {
            if (tinker == null || tinker.addedEffect != "FarmTinker")
                return;

            var effect = Db.Get().effects.Get(tinker.addedEffect);
            double duration = (effect?.duration ?? 0) * (1 + agriculture * tinker.effectMultiplier);
            var tending = source.WithRecipe(GameText.Tr("持续维持农夫之触", "Maintain Farmer's Touch"));
            AddMaterial(report, tending, FarmStationConfig.MATERIAL_FOR_TINKER,
                PlanningMath.PerRecipe(tinker.tinkerMass, duration), false, byMass: true);
        }
    }
}
