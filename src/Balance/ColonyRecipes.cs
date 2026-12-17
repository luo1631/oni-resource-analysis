using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Klei.AI;
using Klei.CustomSettings;
using TUNING;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        private static bool PermitsFood(ConsumableConsumer consumer, Tag tag)
        {
            string id = Assets.TryGetPrefab(tag)?.GetComponent<Edible>()?.FoodID;
            return consumer != null && !string.IsNullOrEmpty(id) && consumer.IsPermitted(id);
        }

        private double ReadMinion(WorldReport report, MinionIdentity minion)
        {
            string name = GameText.Plain(minion.GetProperName());
            var prefab = minion.gameObject.PrefabID();
            var source = new FlowSource(prefab + "/" + minion.GetInstanceID(), name, prefabId: prefab.ToString(), entity: minion.gameObject);
            var standard = DUPLICANTSTATS.STANDARD.BaseStats;
            var calories = minion.GetSMI<CalorieMonitor.Instance>()?.calories;
            double hunger = 0;
            if (calories != null)
            {
                hunger = PlanningMath.Kilocalories(PlanningMath.PerCycle(-calories.GetDelta()));
                double baseline = PlanningMath.Kilocalories(-standard.CALORIES_BURNED_PER_CYCLE);
                string recipe = DescribeDemand(minion, calories.deltaAttribute, GameText.Tr("口粮需求", "Food requirement"),
                    hunger - baseline, "kcal", FoodDifficulty());
                var meals = source.WithRecipe(recipe);
                report.Add(ResourceKey.FoodEnergy, meals, hunger);
                report.CrewCalories += Math.Max(0, hunger);
            }

            var breather = minion.GetComponent<OxygenBreather>();
            if (breather != null)
            {
                bool bionic = minion.GetSMI<BionicOxygenTankMonitor.Instance>() != null;
                double consumption = breather.ConsumptionRate;
                if (!bionic && consumption > 0)
                    report.BreathingDemand += PlanningMath.PerCycle(consumption);
                string recipe = bionic ? GameText.Tr("氧气罐补给", "Oxygen tank refill") :
                    DescribeDemand(minion, Db.Get().Attributes.AirConsumptionRate.Lookup(minion), GameText.Tr("呼吸", "Breathing"),
                        PlanningMath.PerCycle(consumption - standard.OXYGEN_USED_PER_SECOND), "kg");
                var respiration = source.WithRecipe(recipe);
                AddMass(report, respiration, SimHashes.Oxygen, consumption, false);
                if (!bionic)
                    AddMass(report, respiration, SimHashes.CarbonDioxide, consumption * breather.O2toCO2conversion, true);
            }

            var oil = minion.GetSMI<BionicOilMonitor.Instance>()?.oilAmount;
            if (oil != null)
                report.Add(ResourceKey.GearOil, source.WithRecipe(GameText.Tr("齿轮润滑", "Gear lubrication")), PlanningMath.PerCycle(-oil.GetDelta()));

            var gunk = Db.Get().Amounts.BionicGunk.Lookup(minion);
            if (gunk != null)
                AddMass(report, source.WithRecipe(GameText.Tr("仿生废料积累", "Bionic gunk buildup"))
                    .WithOption(GameText.Tr("需定期排出", "Requires periodic extraction")), GunkMonitor.GunkElement, gunk.GetDelta(), true);

            if (minion.TryGetComponent<Flatulence>(out _))
                report.Add(Mass(MeasureFlatulence.Material), source.WithRecipe(GameText.Tr("排气特质", "Flatulence trait"))
                    .WithBasis(PlanBasis.PerUse).WithOption(GameText.Tr("每次原生排气结算", "When the native emission fires")), MeasureFlatulence.MassPerEmission, true);
            return hunger;
        }

    }

    internal static string FoodDifficulty()
    {
        var config = CustomGameSettingConfigs.CalorieBurn;
        var setting = CustomGameSettings.Instance.GetCurrentQualitySetting(config);
        return setting != null && setting.id != config.GetDefaultLevelId() ? GameText.Plain(setting.label) : "";
    }

    private static string DescribeDemand(MinionIdentity minion, AttributeInstance attribute, string activity,
        double difference, string unit, string difficulty = "")
    {
        var labels = new List<string>();
        if (attribute != null && minion.GetComponent<Traits>() is Traits traits)
        {
            foreach (var trait in traits.TraitList)
            {
                if (trait.SelfModifiers.Exists(modifier => modifier.AttributeId == attribute.Id && HasModifier(attribute, modifier)))
                    labels.Add(GameText.Plain(trait.GetName()));
            }
        }
        if (difficulty.Length > 0)
            labels.Add(difficulty);
        if (Math.Abs(difference) >= 0.005)
        {
            string delta = difference.ToString("+#,##0.##;-#,##0.##");
            labels.Add(GameText.Tr("较基础 ", "vs. base ") + delta + " " + unit + GameText.Tr("/周期", "/cycle"));
        }
        return labels.Count > 0 ? activity + " · " + string.Join(" · ", labels) : activity;
    }

    private static double CompletionsPerCycle(AmountInstance progress, double perSecond)
    {
        double range = progress.GetMax() - progress.GetMin();
        return range > 0 ? PlanningMath.PerCycle(perSecond) / range : 0;
    }
}

[HarmonyPatch(typeof(Edible), "OnTickConsume")]
internal static class MeasureCrewMeal
{
    private static void Prefix(PrimaryElement ___primaryElement, out float __state) =>
        __state = NativeObservation.Capture(___primaryElement, static food => food != null ? food.Units : 0);

    private static void Postfix(Edible __instance, WorkerBase __0, PrimaryElement ___primaryElement, float __state)
    {
        if (__state > 0)
            NativeObservation.Record((__instance, __0, ___primaryElement, __state), static (meter, args) =>
            {
                if (args.___primaryElement != null && args.__0 != null &&
                    args.__0.TryGetComponent<MinionIdentity>(out var minion) && minion.TryGetComponent<KPrefabID>(out var source))
                    meter.RecordObject(source, args.__instance.gameObject.PrefabID(), args.__state - args.___primaryElement.Units,
                        MeasuredFlow.CrewMeal);
            });
    }
}
