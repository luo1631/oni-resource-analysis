using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

[HarmonyPatch(typeof(OilWellCap), "ReleaseGasPressure")]
internal static class MeasureOilRelease
{
    internal static bool Available { get; private set; }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var emit = AccessTools.Method(typeof(SimMessages), nameof(SimMessages.AddRemoveSubstance), new[]
        {
            typeof(int), typeof(ushort), typeof(CellAddRemoveSubstanceEvent), typeof(float),
            typeof(float), typeof(byte), typeof(int), typeof(bool), typeof(int)
        });
        Available = NativeObservation.WrapCall(code, emit, new CodeInstruction(OpCodes.Ldarg_0),
            AccessTools.Method(typeof(MeasureOilRelease), nameof(EmitGas)));
        if (!Available)
            Debug.LogWarning("[OniResourceBalance] Oil well exhaust measurement is unavailable because native emission changed.");
        return code;
    }

    private static void EmitGas(int cell, ushort element, CellAddRemoveSubstanceEvent reason,
        float mass, float temperature, byte disease, int germs, bool displace, int callback, OilWellCap well)
    {
        SimMessages.AddRemoveSubstance(cell, element, reason, mass, temperature, disease, germs, displace, callback);
        NativeObservation.Record((well, mass), static (meter, release) =>
            meter.RecordObject(release.well.GetComponent<KPrefabID>(), release.well.gasElement.CreateTag(),
                release.mass, MeasuredFlow.ExhaustOutput));
    }
}

[HarmonyPatch(typeof(OxygenBreather), nameof(OxygenBreather.Sim200ms))]
internal static class MeasureExhalation
{
    internal static bool Available { get; private set; }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var original = new List<CodeInstruction>(instructions);
        var code = new List<CodeInstruction>(original);
        var mouth = AccessTools.Method(typeof(CO2Manager), nameof(CO2Manager.SpawnBreath));
        var suit = AccessTools.Method(typeof(Storage), nameof(Storage.AddGasChunk), new[]
        {
            typeof(SimHashes), typeof(float), typeof(float), typeof(byte), typeof(int), typeof(bool), typeof(bool)
        });
        Available = NativeObservation.WrapCall(code, mouth, new CodeInstruction(OpCodes.Ldarg_0),
                AccessTools.Method(typeof(MeasureExhalation), nameof(SpawnBreath))) &&
            NativeObservation.WrapCall(code, suit, new CodeInstruction(OpCodes.Ldarg_0),
                AccessTools.Method(typeof(MeasureExhalation), nameof(StoreBreath)));
        if (!Available)
            Debug.LogWarning("[OniResourceBalance] Exhalation measurement is unavailable because native respiration changed.");
        return Available ? code : original;
    }

    private static void SpawnBreath(CO2Manager manager, Vector3 position, float mass, float temperature, bool facing,
        OxygenBreather breather)
    {
        manager.SpawnBreath(position, mass, temperature, facing);
        Record(breather, SimHashes.CarbonDioxide, mass);
    }

    private static PrimaryElement StoreBreath(Storage storage, SimHashes element, float mass, float temperature,
        byte disease, int germs, bool keep, bool emit, OxygenBreather breather)
    {
        var stored = storage.AddGasChunk(element, mass, temperature, disease, germs, keep, emit);
        if (stored != null)
            Record(breather, element, mass);
        return stored;
    }

    private static void Record(OxygenBreather breather, SimHashes element, float mass) =>
        NativeObservation.Record((breather, element, mass), static (meter, breath) =>
            meter.RecordObject(breath.breather.GetComponent<KPrefabID>(), breath.element.CreateTag(),
                breath.mass, MeasuredFlow.ExhaustOutput));
}

[HarmonyPatch(typeof(SteamTurbine), nameof(SteamTurbine.EnergySim200ms))]
internal static class MeasureCondensation
{
    private static void Prefix(SteamTurbine __instance, Storage ___gasStorage, Storage ___liquidStorage,
        out (float Steam, float Liquid)? __state) =>
        __state = NativeObservation.Capture((__instance, ___gasStorage, ___liquidStorage), static turbine =>
            turbine.___gasStorage != null && turbine.___liquidStorage != null
                ? ((float, float)?)(turbine.___gasStorage.GetMassAvailable(turbine.__instance.srcElem),
                    turbine.___liquidStorage.GetMassAvailable(turbine.__instance.destElem))
                : null);

    private static void Postfix(SteamTurbine __instance, Storage ___gasStorage, Storage ___liquidStorage,
        (float Steam, float Liquid)? __state)
    {
        if (__state is { } previous)
            NativeObservation.Record((__instance, ___gasStorage, ___liquidStorage, previous), static (meter, step) =>
            {
                var turbine = step.__instance;
                var source = turbine.GetComponent<KPrefabID>();
                var input = turbine.srcElem;
                var output = turbine.destElem;
                meter.RecordObject(source, input.CreateTag(),
                    (double)step.previous.Steam - step.___gasStorage.GetMassAvailable(input), MeasuredFlow.WorkInput);
                meter.RecordObject(source, output.CreateTag(),
                    (double)step.___liquidStorage.GetMassAvailable(output) - step.previous.Liquid, MeasuredFlow.WorkOutput);
            });
    }
}

[HarmonyPatch(typeof(Flatulence), "Emit")]
internal static class MeasureFlatulence
{
    internal static readonly Tag Material = AccessTools.Field(typeof(Flatulence), "EmitElement") is { IsLiteral: true } emit &&
        emit.GetRawConstantValue() is int value ? ((SimHashes)value).CreateTag() : Tag.Invalid;
    internal static readonly float MassPerEmission = AccessTools.Field(typeof(Flatulence), "EmitMass") is { IsLiteral: true } mass &&
        mass.GetRawConstantValue() is float amount ? amount : 0;
    internal static bool Available { get; private set; }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var original = new List<CodeInstruction>(instructions);
        var code = new List<CodeInstruction>(original);
        var add = AccessTools.Method(typeof(SimMessages), nameof(SimMessages.AddRemoveSubstance), new[]
        {
            typeof(int), typeof(SimHashes), typeof(CellAddRemoveSubstanceEvent), typeof(float),
            typeof(float), typeof(byte), typeof(int), typeof(bool), typeof(int)
        });
        var store = AccessTools.Method(typeof(Storage), nameof(Storage.AddGasChunk), new[]
        {
            typeof(SimHashes), typeof(float), typeof(float), typeof(byte), typeof(int), typeof(bool), typeof(bool)
        });
        Available = NativeObservation.WrapCall(code, add, new CodeInstruction(OpCodes.Ldarg_0),
                AccessTools.Method(typeof(MeasureFlatulence), nameof(EmitGas))) &&
            NativeObservation.WrapCall(code, store, new CodeInstruction(OpCodes.Ldarg_0),
                AccessTools.Method(typeof(MeasureFlatulence), nameof(StoreGas)));
        if (!Available)
            Debug.LogWarning("[OniResourceBalance] Flatulence measurement is unavailable because native emission changed.");
        return Available ? code : original;
    }

    private static void EmitGas(int cell, SimHashes element, CellAddRemoveSubstanceEvent reason,
        float mass, float temperature, byte disease, int germs, bool displace, int callback, Flatulence source)
    {
        SimMessages.AddRemoveSubstance(cell, element, reason, mass, temperature, disease, germs, displace, callback);
        Record(source, element, mass);
    }

    private static PrimaryElement StoreGas(Storage storage, SimHashes element, float mass, float temperature,
        byte disease, int germs, bool keep, bool emit, Flatulence source)
    {
        var stored = storage.AddGasChunk(element, mass, temperature, disease, germs, keep, emit);
        if (stored != null)
            Record(source, element, mass);
        return stored;
    }

    private static void Record(Flatulence source, SimHashes element, float mass) =>
        NativeObservation.Record((source, element, mass), static (meter, packet) =>
            meter.RecordObject(packet.source.GetComponent<KPrefabID>(), packet.element.CreateTag(), packet.mass,
                MeasuredFlow.ExhaustOutput));
}

[HarmonyPatch(typeof(GunkMonitor.Instance), nameof(GunkMonitor.Instance.ExpellGunk))]
internal static class MeasureDirectGunkRelease
{
    private static void Prefix(GunkMonitor.Instance __instance, Storage __1, out float? __state) =>
        __state = __1 != null ? null : NativeObservation.Capture(__instance, static monitor => (float?)monitor.CurrentGunkMass);

    private static void Postfix(GunkMonitor.Instance __instance, float? __state)
    {
        if (__state is float before)
            NativeObservation.Record((__instance, before), static (meter, release) =>
                meter.RecordObject(release.__instance.GetComponent<KPrefabID>(), GunkMonitor.GunkElement.CreateTag(),
                    (double)release.before - release.__instance.CurrentGunkMass, MeasuredFlow.WorkOutput));
    }
}
