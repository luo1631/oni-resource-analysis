using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Klei;
using UnityEngine;

namespace OniResourceBalance;

[HarmonyPatch]
internal static class StorageDebits
{
    private sealed class Capture(Storage storage, Tag tag)
    {
        internal readonly Storage Storage = storage;
        internal readonly Tag Tag = tag;
        internal readonly List<(Tag Material, double Units)> Debits = new();
    }

    [ThreadStatic] private static Capture pending;
    internal static bool Available { get; private set; }

    private static System.Reflection.MethodBase TargetMethod() => AccessTools.Method(typeof(Storage),
        nameof(Storage.ConsumeAndGetDisease), new[] { typeof(Tag), typeof(float), typeof(float).MakeByRefType(),
            typeof(SimUtil.DiseaseInfo).MakeByRefType(), typeof(float).MakeByRefType(), typeof(SimHashes).MakeByRefType() });

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        var capture = generator.DeclareLocal(typeof(Capture));
        Available = NativeObservation.WrapCall(code, AccessTools.PropertySetter(typeof(PrimaryElement), nameof(PrimaryElement.Units)),
            new CodeInstruction(OpCodes.Ldloc, capture), AccessTools.Method(typeof(StorageDebits), nameof(Debit)));
        if (Available)
            code.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(StorageDebits), nameof(Claim))),
                new CodeInstruction(OpCodes.Stloc, capture)
            });
        else
            Debug.LogWarning("[OniResourceBalance] Storage debit measurements are unavailable because the native settlement changed.");
        return code;
    }

    internal static List<(Tag Material, double Units)> Consume(Storage storage, Tag tag, float amount, out float consumed,
        out SimUtil.DiseaseInfo disease, out float temperature)
    {
        var capture = NativeObservation.Capture((storage, tag), static args =>
            Available ? new Capture(args.storage, args.tag) : null);
        var previous = pending;
        pending = capture;
        try
        {
            storage.ConsumeAndGetDisease(tag, amount, out consumed, out disease, out temperature);
            return capture?.Debits;
        }
        finally
        {
            pending = previous;
        }
    }

    private static Capture Claim(Storage storage, Tag tag)
    {
        // The caller's capture belongs to this invocation. Native storage callbacks can consume again.
        var capture = pending;
        if (capture == null || !ReferenceEquals(storage, capture.Storage) || tag != capture.Tag)
            return null;
        pending = null;
        return capture;
    }

    private static void Debit(PrimaryElement stock, float units, Capture capture)
    {
        var before = capture == null ? default : NativeObservation.Capture(stock, static item =>
            (Material: item.gameObject.PrefabID(), Units: (double)item.Units));
        stock.Units = units;
        if (before.Material.IsValid && before.Units > units)
            NativeObservation.Record((capture, before, units), static (_, args) =>
                args.capture.Debits.Add((args.before.Material, args.before.Units - args.units)));
    }
}
