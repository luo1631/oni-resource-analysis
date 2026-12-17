using HarmonyLib;
using System.Collections.Generic;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal static class MarineVentRecipes
{
    internal static UnderwaterVent.Instance ConnectedVent(Component drill)
    {
        int cell = Grid.PosToCell(drill.gameObject);
        return Grid.IsValidCell(cell) ? Grid.Objects[cell, (int)ObjectLayer.Building]?.GetSMI<UnderwaterVent.Instance>() : null;
    }

    internal static KPrefabID SettlementSource(UnderwaterVent.Instance vent)
    {
        int cell = Grid.PosToCell(vent.gameObject);
        var drill = Grid.IsValidCell(cell) ? Grid.Objects[cell, (int)ObjectLayer.AttachableBuilding] : null;
        var source = drill != null && drill.GetSMI<UnderwaterVentDrill.Instance>() != null ? drill : vent.gameObject;
        return source.GetComponent<KPrefabID>();
    }

    internal static void RecordOutput(CycleMeasurements meter, UnderwaterVent.Instance vent, SimHashes hash, float mass)
    {
        if (!(mass > 0) || ElementLoader.FindElementByHash(hash) is not Element element)
            return;
        int cell = Grid.PosToCell(vent.gameObject);
        if (Grid.IsValidCell(cell) && Grid.IsVisible(cell))
            meter.RecordObject(SettlementSource(vent), element.tag, mass, MeasuredFlow.ConvertedOutput);
    }
}

[HarmonyPatch(typeof(UnderwaterVentConfig), nameof(UnderwaterVentConfig.OnPrefabInit))]
internal static class AttachMarineVentObserver
{
    private static void Postfix(GameObject __0) => __0.AddOrGet<ObserveMarineVent>();
}

public sealed class ObserveMarineVent : KMonoBehaviour
{
    internal static readonly HashSet<ObserveMarineVent> Instances = new();

    protected override void OnSpawn() => Instances.Add(this);
    protected override void OnCleanUp() => Instances.Remove(this);
}

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        private void ReadMarineVent(WorldReport report, FlowSource source, UnderwaterVentDrill.Instance drill,
            UnderwaterVent.Instance vent, EnergyConsumer load)
        {
            var data = vent.def.data;
            double work = drill.def.WorkDuration;
            double duration = data.BuildUpDuration + work;
            double diamondPerClearing = drill.def.DiamondConsumptionRate * work;
            if (!(duration > 0) || !double.IsFinite(duration) || !(diamondPerClearing > 0))
                return;

            if (vent.IsEntombed || !vent.IsSubmerged)
                source = Requires(source, Tr("裂缝需浸没且未掩埋", "Fissure must be submerged and unentombed"));
            source = source.WithRecipe(Tr("热气裂缝清堵循环", "Thermal fissure clearing cycle"))
                .WithBasis(PlanBasis.LongRun).WithDetail(Tr(
                    $"每次清堵用 {diamondPerClearing:0.##} kg 钻石 · 约 {work:0.##} 秒",
                    $"Each clearing uses {diamondPerClearing:0.##} kg of diamond · about {work:0.##} s"));
            double clearings = PlanningMath.SecondsPerCycle / duration;
            var inputs = new[] { new MaterialFlow(Mass(drill.def.DiamondTag), diamondPerClearing * clearings) };
            var outputs = new List<MaterialFlow>();
            AddOutput(data.BubbleElement, data.BubbleMassRate * data.BuildUpDuration * clearings);
            AddOutput(data.SolidElement, data.SolidMass * clearings);
            var products = SumMaterials(outputs);
            if (source.Option.Length > 0)
                WriteFlows(report, source, inputs, products, 1);
            else
                sustainedProcesses.Add(new SustainedProcess(source, inputs, products, established: drill.HasAnyDiamond,
                    load: load, duty: work / duration, batchesPerCycle: clearings));

            void AddOutput(SimHashes hash, double amount)
            {
                if (amount > 0 && ElementLoader.FindElementByHash(hash) is Element element)
                    outputs.Add(new MaterialFlow(Mass(element.tag), amount));
            }
        }
    }
}

[HarmonyPatch(typeof(UnderwaterVentDrill.Instance), nameof(UnderwaterVentDrill.Instance.DrillUpdate))]
internal static class MeasureMarineDrill
{
    private static void Prefix(UnderwaterVentDrill.Instance __instance, Storage ___storage, out float __state) =>
        __state = NativeObservation.Capture((__instance, ___storage), static args =>
            args.___storage.GetMassAvailable(args.__instance.def.DiamondTag));

    private static void Postfix(UnderwaterVentDrill.Instance __instance, Storage ___storage, float __state)
    {
        if (__state > 0)
            NativeObservation.Record((__instance, ___storage, __state), static (meter, args) =>
            {
                var tag = args.__instance.def.DiamondTag;
                if (args.__instance.gameObject.TryGetComponent<KPrefabID>(out var drill))
                    meter.RecordObject(drill, tag, args.__state - args.___storage.GetMassAvailable(tag), MeasuredFlow.ConvertedInput);
            });
    }
}

[HarmonyPatch(typeof(UnderwaterVent.Instance), nameof(UnderwaterVent.Instance.EruptionUpdate))]
internal static class MeasureMarineGas
{
    private static void Postfix(UnderwaterVent.Instance __instance, float __0) =>
        NativeObservation.Record((__instance, __0), static (meter, args) =>
        {
            var data = args.__instance.def.data;
            float mass = data.BubbleMassRate * args.__0;
            if (mass >= 1e-9f)
                MarineVentRecipes.RecordOutput(meter, args.__instance, data.BubbleElement, mass);
        });
}

[HarmonyPatch(typeof(UnderwaterVent.Instance), nameof(UnderwaterVent.Instance.SpawnSolidDebri))]
internal static class MeasureMarineMinerals
{
    private static void Postfix(UnderwaterVent.Instance __instance) =>
        NativeObservation.Record(__instance, static (meter, vent) =>
            MarineVentRecipes.RecordOutput(meter, vent, vent.def.data.SolidElement, vent.def.data.SolidMass));
}
