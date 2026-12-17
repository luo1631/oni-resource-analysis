using System;
using System.Collections.Generic;
using HarmonyLib;
using KSerialization;

namespace OniResourceBalance;

[SerializationConfig(MemberSerialization.OptIn)]
public sealed class FabricatorCyclePlan : KMonoBehaviour
{
    [Serialize] private Dictionary<string, double> recipes;

    internal bool TryGetBatches(string recipeId, out double batches)
    {
        if (recipes != null && recipes.TryGetValue(recipeId, out double value) && IsValidQuota(value))
        {
            batches = value;
            return true;
        }
        batches = 0;
        return false;
    }

    internal void SetBatches(string recipeId, double? batches)
    {
        if (batches.HasValue)
        {
            if (!IsValidQuota(batches.Value))
                return;
            recipes ??= new Dictionary<string, double>(StringComparer.Ordinal);
            recipes[recipeId] = batches.Value;
            return;
        }

        recipes?.Remove(recipeId);
        if (recipes?.Count == 0)
            recipes = null;
    }

    internal static bool IsValidQuota(double batches) => double.IsFinite(batches) && batches >= 0;

    internal static bool Supports(ComplexRecipe recipe) =>
        recipe != null && !string.IsNullOrEmpty(recipe.id) && recipe.time > 0 && !float.IsInfinity(recipe.time);
}

internal readonly struct FabricatorWorkEstimate
{
    private readonly double timeMultiplier;
    internal readonly double RequestedSeconds;
    internal readonly bool HasPlan;
    internal readonly IReadOnlyDictionary<ComplexRecipe, FiniteOrderWork> FiniteOrders;

    internal FabricatorWorkEstimate(double timeMultiplier, double requestedSeconds, bool hasPlan,
        IReadOnlyDictionary<ComplexRecipe, FiniteOrderWork> finiteOrders = null)
    {
        this.timeMultiplier = timeMultiplier;
        RequestedSeconds = requestedSeconds;
        HasPlan = hasPlan;
        FiniteOrders = finiteOrders;
    }

    internal double ReservedSeconds => Math.Min(RequestedSeconds, PlanningMath.SecondsPerCycle);
    internal double Scale => RequestedSeconds > PlanningMath.SecondsPerCycle ? ReservedSeconds / RequestedSeconds : 1;
    internal double SecondsFor(ComplexRecipe recipe) => recipe.time * timeMultiplier;

    internal double? LimitFor(ComplexRecipe recipe, double configured)
    {
        double seconds = SecondsFor(recipe);
        if (!(seconds > 0) || double.IsInfinity(seconds))
            return null;
        double others = Math.Max(0, RequestedSeconds - configured * seconds);
        return Math.Max(0, PlanningMath.SecondsPerCycle - others) / seconds;
    }

    internal static bool TryFitBatches(double requested, double limit, out double accepted)
    {
        if (!FabricatorCyclePlan.IsValidQuota(requested) || !FabricatorCyclePlan.IsValidQuota(limit) ||
            requested - limit > limit * 1e-8)
        {
            accepted = 0;
            return false;
        }
        accepted = Math.Min(requested, limit);
        // Allow the displayed limit to round up without exceeding the real work budget.
        return true;
    }
}

[HarmonyPatch(typeof(BuildingComplete), "OnPrefabInit")]
internal static class AttachFabricatorCyclePlan
{
    private static void Postfix(BuildingComplete __instance)
    {
        if (__instance.TryGetComponent<ComplexFabricator>(out _))
            __instance.gameObject.AddOrGet<FabricatorCyclePlan>();
    }
}
