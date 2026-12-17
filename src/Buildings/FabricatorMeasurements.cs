using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Klei;
using UnityEngine;

namespace OniResourceBalance;

[HarmonyPatch(typeof(ComplexFabricator), "SpawnOrderProduct")]
internal static class MeasureFabrication
{
    internal static bool MeasuresInputs => wrapsInputs && StorageDebits.Available;
    internal static bool MeasuresLiquids { get; private set; }
    private static bool wrapsInputs;

    // A native recipe may fill storage directly or return a bottled element alongside solids.
    // Match the scope registered by ObserveFabricator. Deduplicate only within one invocation.
    internal sealed class Batch
    {
        internal Batch Parent;
        internal readonly HashSet<PrimaryElement> Accounted = new();
    }

    [System.ThreadStatic] private static Batch active;

    private static void Prefix(out Batch __state) =>
        active = __state = new Batch { Parent = active };

    private static void Finalizer(Batch __state)
    {
        if (__state != null)
            active = __state.Parent;
    }

    internal static MeasuredFlow OutputChannel(Tag material) =>
        ElementLoader.FindElementByTag(material)?.IsLiquid == true
            ? MeasuredFlow.ConvertedOutput : MeasuredFlow.FabricatedOutput;

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var consume = AccessTools.Method(typeof(Storage), nameof(Storage.ConsumeAndGetDisease), new[]
        {
            typeof(Tag), typeof(float), typeof(float).MakeByRefType(), typeof(SimUtil.DiseaseInfo).MakeByRefType(),
            typeof(float).MakeByRefType()
        });
        var addLiquid = AccessTools.Method(typeof(Storage), nameof(Storage.AddLiquid), new[]
        {
            typeof(SimHashes), typeof(float), typeof(float), typeof(byte), typeof(int), typeof(bool), typeof(bool)
        });

        foreach (var instruction in instructions)
        {
            string observer = instruction.Calls(consume) ? nameof(Consume) : instruction.Calls(addLiquid) ? nameof(AddLiquid) : null;
            if (observer == null || instruction.blocks.Count > 0)
            {
                yield return instruction;
                continue;
            }
            wrapsInputs |= observer == nameof(Consume);
            MeasuresLiquids |= observer == nameof(AddLiquid);
            yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(instruction);
            yield return new CodeInstruction(OpCodes.Ldarg_1);
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(MeasureFabrication), observer));
        }
    }

    private static void Consume(Storage storage, Tag tag, float amount, out float consumed,
        out SimUtil.DiseaseInfo disease, out float temperature, ComplexFabricator fabricator, ComplexRecipe recipe)
    {
        var debits = StorageDebits.Consume(storage, tag, amount, out consumed, out disease, out temperature);
        if (debits == null)
            return;
        NativeObservation.Record((debits, fabricator, recipe), static (meter, args) =>
        {
            if (!args.fabricator.TryGetComponent<KPrefabID>(out var source))
                return;
            foreach (var (material, units) in args.debits)
                meter.RecordObject(source, material, units, MeasuredFlow.FabricatedInput, recipe: args.recipe?.id);
        });
    }

    private static PrimaryElement AddLiquid(Storage storage, SimHashes element, float amount, float temperature,
        byte disease, int germs, bool keepZeroMass, bool merge, ComplexFabricator fabricator, ComplexRecipe recipe)
    {
        var result = storage.AddLiquid(element, amount, temperature, disease, germs, keepZeroMass, merge);
        NativeObservation.Record((result, fabricator, element, amount, recipe), static (meter, args) =>
        {
            if (args.result != null && args.fabricator.TryGetComponent<KPrefabID>(out var source) &&
                ElementLoader.FindElementByHash(args.element) is Element material)
            {
                active?.Accounted.Add(args.result);
                meter.RecordObject(source, material.tag, args.amount, MeasuredFlow.ConvertedOutput, recipe: args.recipe?.id);
            }
        });
        return result;
    }

    private static void Postfix(ComplexFabricator __instance, ComplexRecipe __0, List<GameObject> __result, Batch __state)
    {
        NativeObservation.Record((__instance, __0, __result, __state), static (meter, args) =>
        {
            if (args.__result == null || !args.__instance.TryGetComponent<KPrefabID>(out var source))
                return;
            foreach (var item in args.__result)
                if (item != null && item.TryGetComponent<PrimaryElement>(out var material) &&
                    args.__state?.Accounted.Add(material) != false)
                {
                    Tag tag = item.PrefabID();
                    var channel = OutputChannel(tag);
                    meter.RecordObject(source, tag, channel == MeasuredFlow.ConvertedOutput ? material.Mass : material.Units,
                        channel, recipe: args.__0?.id);
                }
            meter.Operations.CompleteBatch(source.InstanceID);
        });
    }
}
