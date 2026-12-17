using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

[HarmonyPatch(typeof(Crop), nameof(Crop.SpawnAndGetSomeFruit))]
internal static class MeasureHarvest
{
    private static void Postfix(Crop __instance, GameObject __result) => Record(__result, __instance);

    internal static void Record(GameObject product, KMonoBehaviour plant) =>
        NativeObservation.Record((product, plant), static (meter, args) =>
        {
            if (args.product != null && args.product.TryGetComponent<PrimaryElement>(out var material) &&
                args.plant.TryGetComponent<KPrefabID>(out var prefab))
                meter.RecordPlant(prefab, args.product.PrefabID(), material.Mass, MeasuredFlow.Harvest);
        });
}

[HarmonyPatch(typeof(SeedProducer), "CropPickedInternal", typeof(WorkerBase), typeof(bool))]
internal static class MeasureHarvestSeed
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var spawn = AccessTools.Method(typeof(SeedProducer), "ProduceSeed");
        var record = AccessTools.Method(typeof(MeasureHarvest), nameof(MeasureHarvest.Record));
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (!instruction.Calls(spawn))
                continue;

            // Only bonus seeds from picking. Uprooting uses a different caller of ProduceSeed.
            yield return new CodeInstruction(OpCodes.Dup);
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Call, record);
        }
    }
}

[HarmonyPatch(typeof(PlantElementAbsorber), "PlanConsume", typeof(float),
    typeof(List<PlantElementAbsorber.Planner.ConsumeCommand>))]
internal static class MeasurePlantInputs
{
    private static void Postfix(ref PlantElementAbsorber __instance,
        List<PlantElementAbsorber.Planner.ConsumeCommand> __1, bool __result)
    {
        if (!__result)
            return;

        // Sim200ms applies every command after a successful plan.
        NativeObservation.Record((__instance, __1), static (meter, args) =>
        {
            var storage = args.__instance.storage;
            if (storage == null || !storage.TryGetComponent<PlantablePlot>(out var plot) || !plot.ValidPlant)
                return;
            foreach (var command in args.__1)
                if (command.primaryElement != null)
                    meter.RecordPlant(plot.plant, command.primaryElement.gameObject.PrefabID(),
                        command.deltaMass, MeasuredFlow.ConvertedInput);
        });
    }
}

[HarmonyPatch(typeof(CreatureCalorieMonitor.Stomach), nameof(CreatureCalorieMonitor.Stomach.PoopInStorage))]
internal static class MeasureExcretion
{
    internal static bool Available { get; private set; }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var invalid = AccessTools.Field(typeof(Tag), nameof(Tag.Invalid));
        var total = AccessTools.Method(typeof(CreatureCalorieMonitor.Stomach), nameof(CreatureCalorieMonitor.Stomach.GetTotalConsumedCalories));
        int material = code.FindIndex(instruction => instruction.LoadsField(invalid));
        int settled = code.FindIndex(instruction => instruction.Calls(total)) - 1;
        if (material < 2 || settled <= material + 1 || !code[material - 1].IsStloc() || !code[material + 1].IsStloc() ||
            !code[material - 2].LoadsConstant(0.0) || !code[settled].IsLdarg(0) || code[settled].blocks.Count > 0)
        {
            Debug.LogWarning("[OniResourceBalance] Critter excretion settlement changed. Excretion is unmetered.");
            return code;
        }

        // This point is reached after the drop or emission, or when the caller skips spawning it.
        code.InsertRange(settled, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[settled]),
            CodeInstruction.LoadField(typeof(CreatureCalorieMonitor.Stomach), "owner"),
            CodeInstruction.LoadLocal(code[material + 1].LocalIndex()),
            CodeInstruction.LoadLocal(code[material - 1].LocalIndex()),
            new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(MeasureExcretion), nameof(Record)))
        });
        Available = true;
        return code;
    }

    private static void Record(GameObject owner, Tag material, float mass, bool skipSpawn)
    {
        if (!skipSpawn)
            AnimalOutput.Record(owner, material, mass);
    }
}

internal static class AnimalOutput
{
    internal static void Record(GameObject source, Tag material, float mass) =>
        NativeObservation.Record((source, material, mass), static (meter, args) =>
            Record(meter, args.source, args.material, args.mass));

    internal static void Record(CycleMeasurements meter, GameObject source, Tag material, float mass)
    {
        if (source != null && source.TryGetComponent<CreatureBrain>(out var creature))
            meter.RecordCritterMass(creature, material, mass, MeasuredFlow.CritterDrop);
    }
}

[HarmonyPatch(typeof(ElementDropperMonitor.Instance), nameof(ElementDropperMonitor.Instance.DropElement))]
internal static class MeasureAnimalElementDrop
{
    private static void Postfix(ElementDropperMonitor.Instance __instance, float __0, SimHashes __1) =>
        NativeObservation.Record((__instance, __0, __1), static (meter, args) =>
        {
            if (ElementLoader.FindElementByHash(args.__1) is Element element && (element.IsGas || element.IsLiquid || element.IsSolid))
                AnimalOutput.Record(meter, args.__instance.gameObject, element.tag, args.__0);
        });
}

[HarmonyPatch(typeof(MoltDropperMonitor.Instance), "Drop")]
internal static class MeasureMolt
{
    private static void Postfix(MoltDropperMonitor.Instance __instance) =>
        NativeObservation.Record(__instance, static (meter, molt) =>
            AnimalOutput.Record(meter, molt.gameObject, new Tag(molt.def.onGrowDropID), molt.def.massToDrop));
}

[HarmonyPatch]
internal static class MeasureShearing
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(ShearingStationConfig), "DropShearable");
        yield return AccessTools.Method(typeof(UnderwaterShearingStationConfig), "StoreShearable");
    }

    private static void Postfix(GameObject __1, Tag __2, float __3) => AnimalOutput.Record(__1, __2, __3);
}

[HarmonyPatch]
internal static class MeasureMilk
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        var type = typeof(MilkProductionMonitor.Instance);
        yield return AccessTools.Method(type, nameof(MilkProductionMonitor.Instance.MilkingComplete));
        yield return AccessTools.Method(type, nameof(MilkProductionMonitor.Instance.ExtractMilk));
        yield return AccessTools.Method(type, nameof(MilkProductionMonitor.Instance.ExtractMilkIntoElementChunk));
        yield return AccessTools.Method(type, nameof(MilkProductionMonitor.Instance.ExtractMilkIntoStorage));
    }

    private static void Prefix(MilkProductionMonitor.Instance __instance, out float __state) =>
        __state = NativeObservation.Capture(__instance, static animal => animal.MilkAmount);

    private static void Postfix(MilkProductionMonitor.Instance __instance, float __state)
    {
        if (__state > 0)
            NativeObservation.Record((__instance, __state), static (meter, args) =>
            {
                var animal = args.__instance;
                if (ElementLoader.FindElementByHash(animal.GetMilkElement()) is Element element)
                    AnimalOutput.Record(meter, animal.gameObject, element.tag, args.__state - animal.MilkAmount);
            });
    }
}

[HarmonyPatch(typeof(FertilityShearable.Instance), nameof(FertilityShearable.Instance.MilkingComplete))]
internal static class MeasureFertilityMilk
{
    private static void Prefix(FertilityShearable.Instance __instance, Storage __0, out float? __state) =>
        __state = NativeObservation.Capture((__instance, __0), static args => args.__0 == null
            ? (float?)null : args.__0.GetMassAvailable(args.__instance.GetMilkElement()));

    private static void Postfix(FertilityShearable.Instance __instance, Storage __0, float? __state)
    {
        if (__state is float before)
            NativeObservation.Record((__instance, __0, before), static (meter, args) =>
            {
                if (ElementLoader.FindElementByHash(args.__instance.GetMilkElement()) is Element element)
                    AnimalOutput.Record(meter, args.__instance.gameObject, element.tag, args.__0.GetMassAvailable(element.id) - args.before);
            });
    }
}

[HarmonyPatch(typeof(FertilityMonitor.Instance), nameof(FertilityMonitor.Instance.ShowEgg))]
internal static class MeasureRanchEggs
{
    private static void Prefix(GameObject ___egg, out GameObject __state)
    {
        __state = NativeObservation.Capture(___egg, static egg => egg != null && !egg.activeSelf ? egg : null);
    }

    private static void Postfix(FertilityMonitor.Instance __instance, GameObject __state)
    {
        if (__state != null)
            NativeObservation.Record((__instance, __state), static (meter, args) =>
            {
                if (args.__state.activeSelf && args.__instance.PrefabId != null &&
                    args.__instance.PrefabId.TryGetComponent<CreatureBrain>(out var creature))
                    meter.RecordRanchEgg(creature, args.__state.PrefabID());
            });
    }
}

[HarmonyPatch(typeof(SolidConsumerMonitor.Instance), "OnEatSolidComplete")]
internal static class MeasureSolidMeals
{
    private static void Prefix(SolidConsumerMonitor.Instance __instance, object __0, Diet ___diet,
        out (CreatureBrain Eater, PrimaryElement Portion, Tag Food, float Before) __state)
    {
        __state = NativeObservation.Capture((__instance, __0, ___diet), static args =>
        {
            if (args.__0 is not KPrefabID food ||
                args.___diet?.GetDietInfo(food.PrefabTag)?.foodType != Diet.Info.FoodType.EatSolid ||
                !food.TryGetComponent<PrimaryElement>(out var portion) ||
                !args.__instance.gameObject.TryGetComponent<CreatureBrain>(out var eater))
                return default;
            return (eater, portion, food.PrefabTag, portion.Mass);
        });
    }

    private static void Postfix((CreatureBrain Eater, PrimaryElement Portion, Tag Food, float Before) __state)
    {
        if (__state.Portion != null)
            NativeObservation.Record(__state, static (meter, meal) =>
                meter.RecordCritterMass(meal.Eater, meal.Food, meal.Before - meal.Portion.Mass, MeasuredFlow.CritterSolidMeal));
    }
}

[HarmonyPatch(typeof(Butcherable), nameof(Butcherable.CreateDrops))]
internal static class MeasureCritterDrops
{
    private static void Postfix(Butcherable __instance, GameObject[] __result)
    {
        NativeObservation.Record((__instance, __result), static (meter, args) =>
        {
            if (args.__result == null || !args.__instance.TryGetComponent<CreatureBrain>(out var creature))
                return;
            foreach (var drop in args.__result)
                if (drop != null && drop.TryGetComponent<PrimaryElement>(out var primary))
                    meter.RecordCritterMass(creature, drop.PrefabID(), primary.Mass, MeasuredFlow.CritterDrop);
        });
    }
}

[HarmonyPatch(typeof(GasAndLiquidConsumerMonitor.Instance), "OnMassConsumed")]
internal static class MeasureFluidMeals
{
    private static void Postfix(GasAndLiquidConsumerMonitor.Instance __instance, Sim.MassConsumedCallback __0) =>
        NativeObservation.Record((__instance, __0), static (meter, meal) =>
        {
            var animal = meal.__instance;
            if (!(meal.__0.mass > 0) || meal.__0.elemIdx >= ElementLoader.elements.Count || !animal.IsRunning())
                return;
            var material = ElementLoader.elements[meal.__0.elemIdx].tag;
            if (animal.def.diet?.GetDietInfo(material) != null && animal.GetComponent<CreatureBrain>() is { } creature)
                meter.RecordCritterMass(creature, material, meal.__0.mass, MeasuredFlow.CritterFluidMeal);
        });

    internal static IEnumerable<Tag> Materials(GasAndLiquidConsumerMonitor.Def definition)
    {
        if (definition?.diet == null)
            yield break;
        foreach (var item in definition.diet.infos)
            foreach (var tag in item.consumedTags)
                if (ElementLoader.FindElementByTag(tag) is { } element && (element.IsGas || element.IsLiquid))
                    yield return element.tag;
    }
}
