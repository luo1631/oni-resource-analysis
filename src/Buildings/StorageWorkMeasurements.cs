using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

// These native work methods commit resource changes synchronously in their own storage.
internal sealed class StorageWork
{
    private readonly Storage storage;
    private readonly Dictionary<Tag, double> opening;

    internal StorageWork(Storage storage)
    {
        this.storage = storage;
        opening = Read(storage);
    }

    internal void Record(CycleMeasurements meter, KPrefabID source)
    {
        var closing = Read(storage);
        foreach (var (tag, units) in opening)
            meter.RecordObject(source, tag, units - closing.GetValueOrDefault(tag), MeasuredFlow.WorkInput);
        foreach (var (tag, units) in closing)
            meter.RecordObject(source, tag, units - opening.GetValueOrDefault(tag), MeasuredFlow.WorkOutput);
    }

    private static Dictionary<Tag, double> Read(Storage storage)
    {
        var amounts = new Dictionary<Tag, double>();
        foreach (var item in storage.items)
        {
            if (item == null || !item.TryGetComponent<PrimaryElement>(out var element) ||
                !item.TryGetComponent<KPrefabID>(out var prefab))
                continue;
            float units = element.Units;
            if (units > 0 && float.IsFinite(units))
                amounts[prefab.PrefabTag] = amounts.GetValueOrDefault(prefab.PrefabTag) + units;
        }
        return amounts;
    }

    internal static IEnumerable<(Tag Material, MeasuredFlow Flow, bool Available)> BuildingScopes(BuildingComplete building)
    {
        if (building.TryGetComponent<FlushToilet>(out _))
        {
            yield return (FlushToilet.WaterTag, MeasuredFlow.WorkInput, true);
            yield return (SimHashes.DirtyWater.CreateTag(), MeasuredFlow.WorkOutput, true);
            if (GunkMonitor.GunkElement != SimHashes.DirtyWater)
                yield return (GunkMonitor.GunkElement.CreateTag(), MeasuredFlow.WorkOutput, true);
        }
        if (building.TryGetComponent<Toilet>(out var outhouse))
        {
            yield return (SimHashes.Dirt.CreateTag(), MeasuredFlow.WorkInput, true);
            yield return (outhouse.solidWastePerUse.elementID.CreateTag(), MeasuredFlow.WorkOutput, true);
        }
        if (building.TryGetComponent<HandSanitizer>(out var sanitizer))
        {
            yield return (sanitizer.consumedElement.CreateTag(), MeasuredFlow.WorkInput, true);
            if (sanitizer.outputElement != SimHashes.Vacuum)
                yield return (sanitizer.outputElement.CreateTag(), MeasuredFlow.WorkOutput, true);
        }
        if (building.TryGetComponent<GunkEmptierWorkable>(out _))
            yield return (GunkMonitor.GunkElement.CreateTag(), MeasuredFlow.WorkOutput, true);
        if (building.HasTag(RoomConstraints.ConstraintTags.DiningTableType) && building.TryGetComponent<Storage>(out _))
            foreach (var material in MeasureDiningGarnish.Materials())
                yield return (material, MeasuredFlow.WorkInput, true);
        if (building.TryGetComponent<SteamTurbine>(out var turbine))
        {
            yield return (turbine.srcElem.CreateTag(), MeasuredFlow.WorkInput, true);
            yield return (turbine.destElem.CreateTag(), MeasuredFlow.WorkOutput, true);
        }
        if (building.TryGetComponent<OilWellCap>(out var well))
            yield return (well.gasElement.CreateTag(), MeasuredFlow.ExhaustOutput, MeasureOilRelease.Available);
        if (building.TryGetComponent<TinkerStation>(out var station))
        {
            if (GameRecipes.IsNativeMaterial(station.inputMaterial))
                yield return (station.inputMaterial, MeasuredFlow.WorkInput, true);
            if (station.outputPrefab.IsValid)
                yield return (station.outputPrefab, MeasuredFlow.WorkOutput, MeasureToolProduction.Available);
        }
        if (building.TryGetComponent<Tinkerable>(out var tinker) && tinker.tinkerMaterialTag.IsValid)
            yield return (tinker.tinkerMaterialTag, MeasuredFlow.WorkInput, true);
    }
}

[HarmonyPatch]
internal static class MeasureStorageWork
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(FlushToilet), "Flush");
        yield return AccessTools.Method(typeof(Toilet), "FlushMultiple");
        yield return AccessTools.Method(typeof(TinkerStation), "OnCompleteWork");
        yield return AccessTools.Method(typeof(Tinkerable), "OnCompleteWork");
        yield return AccessTools.Method(typeof(DirectlyEdiblePlant_StorageElement), nameof(DirectlyEdiblePlant_StorageElement.ConsumePlant));
        yield return AccessTools.Method(typeof(GunkEmptierWorkable), "OnWorkTick");
        yield return AccessTools.Method(typeof(GunkEmptierWorkable), "OnCompleteWork");
    }

    private static void Prefix(Storage ___storage, out StorageWork __state) =>
        __state = NativeObservation.Capture(___storage, static storage => storage != null ? new StorageWork(storage) : null);

    private static void Postfix(KMonoBehaviour __instance, StorageWork __state)
    {
        if (__state != null)
            NativeObservation.Record((__instance, __state), static (meter, work) =>
                work.__state.Record(meter, work.__instance.GetComponent<KPrefabID>()));
    }
}

[HarmonyPatch(typeof(HandSanitizer.Work), "OnWorkTick")]
internal static class MeasureSanitizingWork
{
    private static void Prefix(HandSanitizer.Work __instance, out StorageWork __state) =>
        __state = NativeObservation.Capture(__instance, static work =>
            work.TryGetComponent<Storage>(out var storage) ? new StorageWork(storage) : null);

    private static void Postfix(HandSanitizer.Work __instance, StorageWork __state)
    {
        if (__state != null)
            NativeObservation.Record((__instance, __state), static (meter, work) =>
                work.__state.Record(meter, work.__instance.GetComponent<KPrefabID>()));
    }
}

[HarmonyPatch(typeof(Garnish), nameof(Garnish.Activate))]
internal static class MeasureDiningGarnish
{
    internal static IEnumerable<Tag> Materials()
    {
        if (Garnish.All == null)
            yield break;
        foreach (var garnish in Garnish.All)
            if (garnish.itemTag.IsValid)
                yield return garnish.itemTag;
    }

    private static void Prefix(Storage __0, out StorageWork __state) =>
        __state = NativeObservation.Capture(__0, static storage => storage != null ? new StorageWork(storage) : null);

    private static void Postfix(Storage __0, StorageWork __state)
    {
        if (__state != null)
            NativeObservation.Record((__0, __state), static (meter, change) =>
                change.__state.Record(meter, change.__0.GetComponent<KPrefabID>()));
    }
}

[HarmonyPatch(typeof(TinkerStation), "OnCompleteWork")]
internal static class MeasureToolProduction
{
    internal static bool Available { get; private set; }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        Available = NativeObservation.WrapCall(code, AccessTools.Method(typeof(GameObject), nameof(GameObject.SetActive)),
            new CodeInstruction(OpCodes.Ldarg_0),
            AccessTools.Method(typeof(MeasureToolProduction), nameof(ActivateProduct)));
        if (!Available)
            Debug.LogWarning("[OniResourceBalance] Tool output measurement is unavailable because native activation changed.");
        return code;
    }

    private static void ActivateProduct(GameObject product, bool active, TinkerStation station)
    {
        product.SetActive(active);
        if (active)
            NativeObservation.Record((station, product), static (meter, work) =>
            {
                var source = work.station.GetComponent<KPrefabID>();
                if (work.product.TryGetComponent<PrimaryElement>(out var material))
                    meter.RecordObject(source, work.product.PrefabID(), material.Units, MeasuredFlow.WorkOutput);
            });
    }
}
