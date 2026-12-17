using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using KSerialization;
using UnityEngine;

namespace OniResourceBalance;

[SerializationConfig(MemberSerialization.OptIn)]
public sealed class CritterDietPlan : KMonoBehaviour
{
    [Serialize] private List<string> selectedFoods;
    private int maturitySubscription;

    internal bool IsSelected(Tag food) => selectedFoods?.Contains(food.ToString()) == true;

    internal void Toggle(Tag food)
    {
        if (!food.IsValid || this.GetSMI<CreatureCalorieMonitor.Instance>()?.stomach?.diet?.GetDietInfo(food) == null)
            return;
        string id = food.ToString();
        selectedFoods ??= new List<string>();
        if (!selectedFoods.Remove(id))
            selectedFoods.Add(id);
        if (selectedFoods.Count == 0)
            selectedFoods = null;
    }

    internal void ApplyFoods(IEnumerable<Tag> foods)
    {
        var requested = foods?.Distinct().ToArray();
        if (requested == null || requested.Length == 0)
        {
            selectedFoods = null;
            return;
        }
        var diet = this.GetSMI<CreatureCalorieMonitor.Instance>()?.stomach?.diet;
        if (diet == null)
            return;
        var compatible = requested.Where(food => food.IsValid && diet.GetDietInfo(food) != null).Select(food => food.ToString()).ToList();
        if (compatible.Count > 0)
            selectedFoods = compatible;
    }

    protected override void OnSpawn()
    {
        base.OnSpawn();
        maturitySubscription = Subscribe((int)GameHashes.BabyToAdult, CopyToAdult);
    }

    protected override void OnCleanUp()
    {
        Unsubscribe(ref maturitySubscription);
        base.OnCleanUp();
    }

    private void CopyToAdult(object data)
    {
        if (data is not GameObject adult || !adult.TryGetComponent<CritterDietPlan>(out var plan))
            return;
        plan.selectedFoods = selectedFoods is { Count: > 0 } ? new List<string>(selectedFoods) : null;
    }
}

[HarmonyPatch(typeof(CreatureBrain), "OnPrefabInit")]
internal static class AttachCritterDietPlan
{
    private static void Postfix(CreatureBrain __instance) => __instance.gameObject.AddOrGet<CritterDietPlan>();
}
