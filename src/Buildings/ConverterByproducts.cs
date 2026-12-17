using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

internal static class ConverterByproducts
{
    internal static IConverterByproduct Read(GameObject building)
    {
        var definition = building.GetDefImplementingInterface<IConverterByproduct>();
        return definition != null && definition.ByproductAssociatedInputTag.IsValid &&
            definition.ByproductTag.IsValid && definition.ByproductRate > 0 &&
            float.IsFinite(definition.ByproductRate) && GameRecipes.IsNativeMaterial(definition.ByproductTag)
            ? definition : null;
    }
}

[HarmonyPatch(typeof(MilkSeparator.Instance), nameof(MilkSeparator.Instance.SpawnCaviar))]
internal static class MeasureSeparatorByproduct
{
    internal static bool Available { get; private set; }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var store = AccessTools.Method(typeof(Storage), nameof(Storage.Store), new[]
            { typeof(GameObject), typeof(bool), typeof(bool), typeof(bool), typeof(bool) });
        int site = code.FindIndex(instruction => instruction.Calls(store));
        if (site < 0 || code.FindLastIndex(instruction => instruction.Calls(store)) != site ||
            code[site].labels.Count > 0 || code[site].blocks.Count > 0)
        {
            Available = false;
            Debug.LogWarning("[OniResourceBalance] Separator byproduct measurement is unavailable because the native settlement changed.");
            return code;
        }

        code[site] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(MeasureSeparatorByproduct), nameof(Store)));
        code.Insert(site, new CodeInstruction(OpCodes.Ldarg_0));
        Available = true;
        return code;
    }

    private static GameObject Store(Storage storage, GameObject product, bool hidePopups, bool blockEvents,
        bool transferDisease, bool deserializing, MilkSeparator.Instance separator)
    {
        var before = NativeObservation.Capture(product, static item =>
            item != null && item.TryGetComponent<PrimaryElement>(out var primary)
                ? (Material: item.PrefabID(), Mass: primary.Mass) : default);

        var stored = storage.Store(product, hidePopups, blockEvents, transferDisease, deserializing);
        if (before.Material.IsValid)
            NativeObservation.Record((stored, before, separator), static (meter, args) =>
            {
                if (args.stored != null && args.separator.gameObject.TryGetComponent<KPrefabID>(out var source))
                    meter.RecordObject(source, args.before.Material, args.before.Mass, MeasuredFlow.ConvertedOutput);
            });
        return stored;
    }
}
