using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

internal static class FoodTransformation
{
    internal static readonly Tag RawEgg = new("RawEgg");
    internal static readonly Tag Shell = new("EggShell");
    internal static readonly System.Reflection.FieldInfo CookedPrefab = AccessTools.Field(typeof(TemperatureCookable), "cookedID");

    internal static void Record(CycleMeasurements meter, KPrefabID source, GameObject item, MeasuredFlow flow)
    {
        if (item != null && item.TryGetComponent<PrimaryElement>(out var element))
            meter.RecordObject(source, item.PrefabID(), element.Units, flow);
    }
}

[HarmonyPatch(typeof(TemperatureCookable), "Cook")]
internal static class MeasureTemperatureCooking
{
    internal static bool Available { get; private set; }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        Available = NativeObservation.WrapCall(code, AccessTools.PropertySetter(typeof(PrimaryElement), nameof(PrimaryElement.Mass)),
            new CodeInstruction(OpCodes.Ldarg_0), AccessTools.Method(typeof(MeasureTemperatureCooking), nameof(FinishCooking)));
        if (!Available)
            Debug.LogWarning("[OniResourceBalance] Temperature cooking measurement is unavailable because native mass settlement changed.");
        return code;
    }

    private static void FinishCooking(PrimaryElement result, float mass, TemperatureCookable input)
    {
        result.Mass = mass;
        NativeObservation.Record((result, input), static (meter, cooking) =>
        {
            var source = cooking.input.GetComponent<KPrefabID>();
            FoodTransformation.Record(meter, source, cooking.input.gameObject, MeasuredFlow.TransformedInput);
            FoodTransformation.Record(meter, source, cooking.result.gameObject, MeasuredFlow.TransformedOutput);
        });
    }
}

[HarmonyPatch]
internal static class MeasureEggConsumption
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(IncubationMonitor), "SpawnGenericEgg");
        yield return AccessTools.Method(typeof(IncubationMonitor), "SpawnBaby");
    }

    private static void Prefix(IncubationMonitor.Instance __0, out (KPrefabID Source, double Units) __state) =>
        __state = NativeObservation.Capture(__0, static egg =>
            (egg.GetComponent<KPrefabID>(), (double)egg.GetComponent<PrimaryElement>().Units));

    private static void Postfix((KPrefabID Source, double Units) __state)
    {
        if (__state.Source != null)
            NativeObservation.Record(__state, static (meter, egg) =>
                meter.RecordObject(egg.Source, egg.Source.PrefabTag, egg.Units, MeasuredFlow.TransformedInput));
    }
}

[HarmonyPatch]
internal static class MeasureEggProducts
{
    private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(IncubationMonitor), "SpawnEggInnards");
        yield return AccessTools.Method(typeof(IncubationMonitor), "SpawnShell");
    }

    private static void Postfix(IncubationMonitor.Instance __0, GameObject __result) =>
        NativeObservation.Record((__0, __result), static (meter, egg) =>
            FoodTransformation.Record(meter, egg.__0.GetComponent<KPrefabID>(), egg.__result, MeasuredFlow.TransformedOutput));
}

