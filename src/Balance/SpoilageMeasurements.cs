using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        private static readonly FieldInfo RotProgress = AccessTools.Field(typeof(Rottable.Instance), "rotAmountInstance");
        private static readonly Tag RotPile = new("RotPile");

        internal void ReadSpoilage(WorldReport report, IEnumerable<Edible> foods, float elapsedSeconds)
        {
            double remaining = Math.Max(0, PlanningMath.SecondsPerCycle - elapsedSeconds);
            foreach (var food in foods)
            {
                var rot = food.GetSMI<Rottable.Instance>();
                if (rot?.primaryElement == null || rot.IsInsideState(rot.sm.Preserved) ||
                    RotProgress?.GetValue(rot) is not Klei.AI.AmountInstance progress)
                    continue;

                double decay = -progress.GetDelta();
                if (!(decay > 0))
                    continue;
                double seconds = Math.Max(0, progress.value - progress.GetMin()) / decay;
                if (seconds > remaining)
                    continue;

                var source = GameText.Source(food.gameObject, "Spoilage", GameText.Tr("食物腐坏", "Food spoilage"))
                    .WithBasis(PlanBasis.CurrentConditions).WithOption(GameText.Tr("本周期剩余时间内 · 维持当前保存环境及堆量",
                        "Rest of this cycle · current storage conditions and stack size"));
                var material = GetMaterial(food.gameObject.PrefabID());
                if (material.Key.Unit == FlowUnit.Kilocalories)
                    report.Meals.AtRisk += material.Amount(rot.primaryElement.Units,false);
                AddMaterial(report, source, food.gameObject.PrefabID(), rot.primaryElement.Units, false);
                AddMaterial(report, source, RotPile, rot.primaryElement.Mass, true, byMass: true);
            }
        }
    }
}

[HarmonyPatch]
internal static class MeasureSpoilage
{
    private static MethodInfo transition;

    private static bool Prepare()
    {
        try
        {
            transition = FindTransition();
            if (transition != null)
                return true;
        }
        catch (Exception error)
        {
            Debug.LogWarning("[OniResourceBalance] Could not inspect the native spoilage transition. " + error);
            return false;
        }
        Debug.LogWarning("[OniResourceBalance] Spoilage measurement is unavailable because the native transition changed.");
        return false;
    }

    private static MethodBase TargetMethod() => transition;

    private static MethodInfo FindTransition()
    {
        var callbacks = AccessTools.Inner(typeof(Rottable), "<>c");
        var spawn = AccessTools.Method(typeof(Scenario), nameof(Scenario.SpawnPrefab),
            new[] { typeof(int), typeof(int), typeof(int), typeof(string), typeof(Grid.SceneLayer) });
        if (callbacks != null && spawn != null)
            foreach (var method in callbacks.GetMethods(AccessTools.allDeclared))
            {
                var parameters = method.GetParameters();
                if (method.ReturnType != typeof(void) || parameters.Length != 1 || parameters[0].ParameterType != typeof(Rottable.Instance))
                    continue;
                var code = PatchProcessor.GetOriginalInstructions(method);
                if (code.Any(instruction => instruction.opcode == OpCodes.Ldstr && Equals(instruction.operand, "RotPile")) &&
                    code.Any(instruction => instruction.Calls(spawn)))
                {
                    return method;
                }
            }
        return null;
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!NativeObservation.WrapCall(code, AccessTools.Method(typeof(GameObject), nameof(GameObject.SetActive)),
                new CodeInstruction(original.IsStatic ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1),
                AccessTools.Method(typeof(MeasureSpoilage), nameof(ActivateRot))))
            Debug.LogWarning("[OniResourceBalance] Spoilage measurement is unavailable because native activation changed.");
        return code;
    }

    private static void ActivateRot(GameObject result, bool active, Rottable.Instance spoiled)
    {
        result.SetActive(active);
        if (active)
            NativeObservation.Record((result, spoiled), static (meter, work) =>
            {
                if (!work.spoiled.gameObject.TryGetComponent<KPrefabID>(out var source))
                    return;
                if (source.TryGetComponent<Edible>(out _) && source.TryGetComponent<PrimaryElement>(out var food))
                    meter.RecordObject(source, source.PrefabTag, food.Units, MeasuredFlow.SpoilageInput);
                if (work.result.TryGetComponent<PrimaryElement>(out var rot))
                    meter.RecordObject(source, work.result.PrefabID(), rot.Units, MeasuredFlow.SpoilageOutput);
            });
    }
}
