using System.Reflection;
using HarmonyLib;
using Klei.AI;
using UnityEngine;

namespace OniResourceBalance;

[HarmonyPatch(typeof(AmountInstance), nameof(AmountInstance.Publish))]
internal static class MeasurePlantGrowth
{
    private static void Prefix(AmountInstance __instance, float __0, float __1)
    {
        if (__0 > 0 && __instance.value > __1 && __instance.amount == Db.Get()?.Amounts.Maturity)
            NativeObservation.Record((__instance, Delta: (double)__instance.value - __1), static (meter, change) =>
                meter.RecordMaturation(change.__instance, change.Delta));
    }
}

[HarmonyPatch(typeof(Growing), "ConsumeGrowthUnits")]
internal static class MeasurePlantBite
{
    private static void Prefix(AmountInstance ___maturity, out float? __state) =>
        __state = NativeObservation.Capture(___maturity, static amount => (float?)amount.value);

    private static void Postfix(Growing __instance, float __1, AmountInstance ___maturity, float? __state)
    {
        if (__state is float before)
            NativeObservation.Record((__instance, ___maturity, before, __1), static (meter, bite) =>
            {
                var plant = bite.__instance.GetComponent<KPrefabID>();
                if (plant != null)
                    meter.RecordObject(plant, plant.PrefabTag, ((double)bite.before - bite.___maturity.value) * bite.__1,
                        MeasuredFlow.PlantGrowthInput);
            });
    }
}

[HarmonyPatch(typeof(DirectlyEdiblePlant_TreeBranches), nameof(DirectlyEdiblePlant_TreeBranches.ConsumePlant))]
internal static class MeasureBranchBite
{
    private static readonly MethodInfo FindBranch = AccessTools.Method(typeof(DirectlyEdiblePlant_TreeBranches), "GetMostMatureBranch");
    internal static bool Available => FindBranch != null;

    private static void Prefix(DirectlyEdiblePlant_TreeBranches __instance, out (AmountInstance Maturity, float Previous) __state) =>
        __state = NativeObservation.Capture(__instance, static tree =>
        {
            if (FindBranch?.Invoke(tree, null) is GameObject branch &&
                Db.Get().Amounts.Maturity.Lookup(branch) is { } maturity)
                return (maturity, maturity.value);
            return default;
        });

    private static void Postfix(DirectlyEdiblePlant_TreeBranches __instance, (AmountInstance Maturity, float Previous) __state)
    {
        if (__state.Maturity != null)
            NativeObservation.Record((__instance, __state), static (meter, bite) =>
            {
                var root = bite.__instance.GetComponent<KPrefabID>();
                if (root != null)
                    meter.RecordObject(root, root.PrefabTag, (double)bite.__state.Previous - bite.__state.Maturity.value,
                        MeasuredFlow.PlantGrowthInput);
            });
    }
}
