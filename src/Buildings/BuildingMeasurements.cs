using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

[HarmonyPatch(typeof(Generator), nameof(Generator.GenerateJoules))]
internal static class MeasureGeneration
{
    private static void Prefix(Generator __instance, out float? __state) =>
        __state = NativeObservation.Capture(__instance, static generator => (float?)generator.JoulesAvailable);

    private static void Postfix(Generator __instance, float __0, float? __state) =>
        NativeObservation.Record((__instance, __0, __state), static (meter, args) =>
        {
            var (generator, gross, previous) = args;
            meter.Record(generator, MeasuredFlow.Generated, gross / 1000.0);
            if (previous is float before && gross > 0)
            {
                float unclamped = before + gross;
                meter.Record(generator, MeasuredFlow.PowerLoss, ((double)unclamped - generator.JoulesAvailable) / 1000);
            }
        });
}

[HarmonyPatch(typeof(Battery), nameof(Battery.ConsumeEnergy), typeof(float), typeof(bool))]
internal static class MeasureBatteryLoss
{
    private static void Prefix(Battery __instance, bool __1, out float? __state) =>
        __state = !__1 ? null : NativeObservation.Capture(__instance, static battery => (float?)battery.JoulesAvailable);

    private static void Postfix(Battery __instance, float? __state)
    {
        if (__state is float before)
            NativeObservation.Record((__instance, before), static (meter, args) =>
                meter.Record(args.__instance, MeasuredFlow.PowerLoss, ((double)args.before - args.__instance.JoulesAvailable) / 1000));
    }
}

[HarmonyPatch]
internal static class MeasurePowerSupply
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(CircuitManager), "PowerFromGenerator");
        yield return AccessTools.Method(typeof(CircuitManager), "PowerFromBatteries");
    }

    private static void Prefix(float __0, out float __state) => __state = __0;

    private static void Postfix(float __state, IEnergyConsumer __2, float __result)
    {
        if (__2 is EnergyConsumer device)
            NativeObservation.Record((device, __state, __result), static (meter, args) =>
                meter.Record(args.device, MeasuredFlow.GridDelivery, ((double)args.__state - args.__result) / 1000));
    }
}

[HarmonyPatch(typeof(ElementConverter), "ConvertMass")]
internal static class MeasureConversions
{
    internal static bool Available { get; private set; }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var accumulate = AccessTools.Method(typeof(Accumulators), nameof(Accumulators.Accumulate));
        var inputHandle = AccessTools.Field(typeof(ElementConverter.ConsumedElement), nameof(ElementConverter.ConsumedElement.Accumulator));
        var outputHandle = AccessTools.Field(typeof(ElementConverter.OutputElement), nameof(ElementConverter.OutputElement.accumulator));
        var setMass = AccessTools.PropertySetter(typeof(PrimaryElement), nameof(PrimaryElement.Mass));
        int input = FindSettlement(code, accumulate, inputHandle);
        int output = FindSettlement(code, accumulate, outputHandle);
        int debit = code.FindIndex(instruction => instruction.Calls(setMass));
        if (input < 0 || debit <= input || debit >= output ||
            code.FindLastIndex(instruction => instruction.Calls(setMass)) != debit ||
            code[debit].labels.Count > 0 || code[debit].blocks.Count > 0)
        {
            Available = false;
            UnityEngine.Debug.LogWarning("[OniResourceBalance] Converter measurements are unavailable because the native settlement changed.");
            return code;
        }

        // The accumulator names the recipe input. The stock debit identifies the actual stack.
        var inputTag = AccessTools.Field(typeof(ElementConverter.ConsumedElement), nameof(ElementConverter.ConsumedElement.Tag));
        AttachObserver(code, output, AccessTools.Field(typeof(ElementConverter.OutputElement), nameof(ElementConverter.OutputElement.elementHash)),
            AccessTools.Method(typeof(MeasureConversions), nameof(AccumulateOutput)));
        AttachObserver(code, debit, inputTag, AccessTools.Method(typeof(MeasureConversions), nameof(DebitInput)), code[input - 3]);
        AttachObserver(code, input, inputTag, AccessTools.Method(typeof(MeasureConversions), nameof(AccumulateInput)));
        Available = true;
        return code;
    }

    private static int FindSettlement(List<CodeInstruction> code, MethodInfo accumulate, FieldInfo handle)
    {
        int settlement = -1;
        for (int i = 3; i < code.Count; i++)
        {
            if (!code[i].Calls(accumulate) || code[i - 2].opcode != OpCodes.Ldfld ||
                !Equals(code[i - 2].operand, handle) || !code[i - 3].IsLdloc() || !code[i - 1].IsLdloc())
                continue;

            if (settlement >= 0 || code[i].labels.Count > 0 || code[i].blocks.Count > 0)
                return -1;
            settlement = i;
        }
        return settlement;
    }

    private static void AttachObserver(List<CodeInstruction> code, int index, FieldInfo material, MethodInfo observer, CodeInstruction load = null)
    {
        load ??= code[index - 3];
        code[index] = new CodeInstruction(OpCodes.Call, observer);
        code.InsertRange(index, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(load.opcode, load.operand),
            new CodeInstruction(OpCodes.Ldfld, material)
        });
    }

    private static void AccumulateInput(Accumulators accumulators, HandleVector<int>.Handle handle,
        float mass, ElementConverter converter, Tag material)
    {
        accumulators.Accumulate(handle, mass);
        NativeObservation.Record((converter, mass, material), static (meter, args) =>
            meter.Record(args.converter, MeasuredFlow.ConverterInputCounter, args.mass, args.material));
    }

    private static void DebitInput(PrimaryElement stock, float newMass, ElementConverter converter, Tag configured)
    {
        var before = NativeObservation.Capture(stock, ReadStock);
        stock.Mass = newMass;
        if (before.Material.IsValid)
            NativeObservation.Record((converter, configured, stock, before), static (meter, args) =>
                meter.RecordConfiguredInput(args.converter, args.configured, args.before.Material,
                    args.before.Mass - args.stock.Mass, MeasuredFlow.ConvertedInput));
    }

    private static (Tag Material, double Mass) ReadStock(PrimaryElement stock)
    {
        var prefab = stock.GetComponent<KPrefabID>();
        var material = prefab != null ? prefab.PrefabTag : stock.Element?.tag ?? default;
        return (material, stock.Mass);
    }

    private static void AccumulateOutput(Accumulators accumulators, HandleVector<int>.Handle handle,
        float mass, ElementConverter converter, SimHashes element)
    {
        accumulators.Accumulate(handle, mass);
        NativeObservation.Record((converter, element, mass), static (meter, args) =>
            meter.RecordMaterialOutput(args.converter, args.element, args.mass));
    }
}

[HarmonyPatch(typeof(EnergyGenerator), nameof(EnergyGenerator.EnergySim200ms))]
internal static class MeasureFuel
{
    internal static bool Available => wrapsFuel && StorageDebits.Available;
    private static bool wrapsFuel;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var consume = AccessTools.Method(typeof(Storage), nameof(Storage.ConsumeIgnoringDisease), new[] { typeof(Tag), typeof(float) });
        wrapsFuel = NativeObservation.WrapCall(code, consume, new CodeInstruction(OpCodes.Ldarg_0),
            AccessTools.Method(typeof(MeasureFuel), nameof(Consume)));
        if (!wrapsFuel)
            UnityEngine.Debug.LogWarning("[OniResourceBalance] Fuel measurements are unavailable because the native settlement changed.");
        return code;
    }

    private static void Consume(Storage storage, Tag material, float requested, EnergyGenerator generator)
    {
        var debits = StorageDebits.Consume(storage, material, requested, out float consumed, out _, out _);
        if (debits == null)
            return;
        NativeObservation.Record((generator, consumed, material, debits), static (meter, args) =>
        {
            meter.Record(args.generator, MeasuredFlow.FuelInputCounter, args.consumed, args.material);
            foreach (var (tag, units) in args.debits)
                meter.RecordConfiguredInput(args.generator, args.material, tag, units, MeasuredFlow.FuelInput);
        });
    }
}

[HarmonyPatch(typeof(EnergyGenerator), "Emit")]
internal static class MeasureGeneratorByproducts
{
    private static void Postfix(EnergyGenerator __instance, EnergyGenerator.OutputItem __0, float __1)
    {
        NativeObservation.Record((__instance, __0, __1), static (meter, args) =>
            meter.RecordMaterialOutput(args.__instance, args.__0.element, args.__0.creationRate * args.__1));
    }
}
