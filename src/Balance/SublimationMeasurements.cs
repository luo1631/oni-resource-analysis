using System;
using System.Collections.Generic;
using HarmonyLib;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        internal void ReadSublimation(WorldReport report, Sublimates emitter, int cell)
        {
            if (!MeasureSublimationOutput.TryGetEmission(emitter, out var info) ||
                !emitter.TryGetComponent<PrimaryElement>(out var primary) || primary.Mass <= 0 ||
                !emitter.TryGetComponent<KPrefabID>(out var prefab))
                return;

            var element = ElementLoader.FindElementByHash(info.sublimatedElement);
            if (element == null || info.sublimationRate <= 0)
                return;

            double rate = Math.Max(info.sublimationRate, info.sublimationRate * Math.Pow(primary.Mass, info.massPower));
            double limit = Math.Min(primary.Mass, PlanningMath.PerCycle(rate));
            if (!(limit > 0) || !double.IsFinite(limit))
                return;

            string condition = GameText.Tr("当前堆量的无阻塞一周期上限", "Unobstructed one-cycle limit from this stack");
            if (MeasureSublimationOutput.IsSealed(emitter, prefab))
                condition += GameText.Tr(" · 解除密封后", " · after unsealing");
            if (primary.Temperature <= element.lowTemp)
                condition += GameText.Tr(" · 需升温", " · requires warming");
            if (Grid.Mass[cell] >= info.maxDestinationMass)
                condition += GameText.Tr(" · 需降压", " · requires lower pressure");

            var source = GameText.Source(emitter.gameObject, "Sublimation", GameText.Tr("逸气", "Off-gassing"))
                .WithBasis(PlanBasis.CurrentConditions).WithOption(condition);
            AddMaterial(report, source, prefab.PrefabTag, limit, false, byMass: true);
            report.Add(Mass(element.tag), source, limit, true);
        }
    }
}

[HarmonyPatch(typeof(Sublimates), "Sim200ms")]
internal static class MeasureSublimationInput
{
    private static void Prefix(PrimaryElement ___primaryElement, out float? __state) =>
        __state = NativeObservation.Capture(___primaryElement, static material => material == null ? (float?)null : material.Mass);

    private static void Postfix(Sublimates __instance, PrimaryElement ___primaryElement, float? __state)
    {
        if (__state is float before)
            NativeObservation.Record((__instance, ___primaryElement, before), static (meter, step) =>
            {
                if (step.___primaryElement != null && step.before > step.___primaryElement.Mass &&
                    step.__instance.TryGetComponent<KPrefabID>(out var source))
                    meter.RecordObject(source, source.PrefabTag, (double)step.before - step.___primaryElement.Mass,
                        MeasuredFlow.SublimationInput);
            });
    }
}

[HarmonyPatch(typeof(Sublimates), "Emit")]
internal static class MeasureSublimationOutput
{
    private static readonly System.Reflection.FieldInfo Emission = AccessTools.Field(typeof(Sublimates), "info");
    private static readonly System.Reflection.FieldInfo DecayStorage = AccessTools.Field(typeof(Sublimates), "decayStorage");

    private static void Postfix(Sublimates __instance, Sublimates.Info ___info, float __1) =>
        NativeObservation.Record((__instance, ___info.sublimatedElement, __1), static (meter, packet) =>
            meter.RecordObject(packet.__instance.GetComponent<KPrefabID>(), packet.sublimatedElement.CreateTag(), packet.__1,
                MeasuredFlow.SublimationOutput));

    internal static IEnumerable<(Tag Material, bool Output)> Materials(KPrefabID prefab)
    {
        if (prefab != null && prefab.TryGetComponent<Sublimates>(out var emitter) &&
            TryGetEmission(emitter, out var info))
        {
            yield return (prefab.PrefabTag, false);
            yield return (info.sublimatedElement.CreateTag(), true);
        }
    }

    internal static bool TryGetEmission(Sublimates emitter, out Sublimates.Info info)
    {
        if (Emission?.GetValue(emitter) is Sublimates.Info configured && configured.sublimatedElement != SimHashes.Vacuum)
        {
            info = configured;
            return true;
        }
        info = default;
        return false;
    }

    internal static bool IsSealed(Sublimates emitter, KPrefabID prefab) => prefab.HasTag(GameTags.Sealed) &&
        (DecayStorage?.GetValue(emitter) is not true ||
            emitter.GetComponent<Pickupable>()?.storage?.HasTag(GameTags.CorrosionProof) == true);
}
