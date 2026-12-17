using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace OniResourceBalance;

internal static class GameText
{
    internal static string UnitName(ResourceKey key) => Label(key.Id) + " (" + UnitSymbol(key.Unit) + ")";

    internal static string UnitSymbol(FlowUnit unit) => unit switch
    {
        FlowUnit.Kilograms => "kg",
        FlowUnit.Kilocalories => "kcal",
        FlowUnit.Kilojoules => "kJ",
        FlowUnit.PlantGrowth => Tr("株成熟量", "full growths"),
        _ => Tr("份", "units")
    };

    internal static string DescribeBasis(PlanBasis basis)
    {
        if (basis == PlanBasis.None)
            return "";
        var labels = new List<string>();
        if ((basis & PlanBasis.Recipe) != 0)
            labels.Add(Tr("按配方", "Recipe rate"));
        if ((basis & PlanBasis.CurrentConditions) != 0)
            labels.Add(Tr("当前工况", "Current conditions"));
        if ((basis & PlanBasis.Capacity) != 0)
            labels.Add(Tr("额定上限", "Rated capacity"));
        if ((basis & PlanBasis.Queue) != 0)
            labels.Add(Tr("按当前订单", "Current recipe"));
        if ((basis & PlanBasis.ManualBatches) != 0)
            labels.Add(Tr("配方计划", "Recipe plan"));
        if ((basis & PlanBasis.AutomaticBatches) != 0)
            labels.Add(Tr("订单轮转", "Queue rotation"));
        if ((basis & PlanBasis.LongRun) != 0)
            labels.Add(Tr("长期均值", "Long-run average"));
        if ((basis & PlanBasis.ObservedInput) != 0)
            labels.Add(Tr($"近 {CycleMeasurements.AverageCycles} 周期实扣比例",
                $"Debited mix over the last {CycleMeasurements.AverageCycles} cycles"));
        if ((basis & PlanBasis.ObservedDemand) != 0)
            labels.Add(Tr("按最近最多 3 个完整周期的实耗构成分摊当前需求", "Current demand allocated by up to 3 complete cycles of actual use"));
        if ((basis & PlanBasis.PerBatch) != 0)
            labels.Add(Tr("每批", "Per batch"));
        if ((basis & PlanBasis.PerMeal) != 0)
            labels.Add(Tr("每餐", "Per meal"));
        if ((basis & PlanBasis.PerUse) != 0)
            labels.Add(Tr("每次", "Per use"));
        if ((basis & PlanBasis.PerHarvest) != 0)
            labels.Add(Tr("每次收获", "Per harvest"));
        return string.Join(" / ", labels);
    }

    private static readonly Regex Markup = new("<[^>]+>");

    internal static string Tr(string chinese, string english) =>
        Localization.GetLocale()?.Code?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true ? chinese : english;

    internal static string Plain(string value) => Markup.Replace(value ?? "", "");

    internal static string PrefabName(Tag tag)
    {
        string id = tag.ToString();
        if (id == MinionConfig.ID)
            return Tr("复制人", "Duplicants");
        if (id == BionicMinionConfig.ID)
            return Tr("仿生复制人", "Bionic duplicants");
        if (tag == SteamBalance.Source)
            return SteamBalance.Name;
        return DisplayName(Assets.TryGetPrefab(tag)?.GetComponent<Building>()?.Def?.Name) ?? Label(id);
    }

    internal static string Label(string id)
    {
        if (id == ResourceKey.FoodEnergy.Id)
            return Tr("食物总热量", "Total food energy");
        if (id == ResourceKey.GearOil.Id)
            return Tr("齿轮润滑油需求", "Gear oil requirement");
        if (id == ResourceKey.Electricity.Id)
            return Tr("电力", "Electricity");
        if (id == CompostConfig.COMPOST_TAG.ToString())
            return Tr("可堆肥物", "Compostables");
        var tag = new Tag(id);
        return DisplayName(ElementLoader.FindElementByTag(tag)?.name)
            ?? DisplayName(TagManager.GetProperName(tag, true))
            ?? id;
    }

    internal static FlowSource Source(GameObject entity, string category, string recipe = "", Room room = null)
    {
        string id = entity.PrefabID().ToString();
        string name = DisplayName(entity.GetComponent<Building>()?.Def?.Name)
            ?? DisplayName(entity.GetComponent<KSelectable>()?.entityName)
            ?? Label(id);
        var cavity = room?.cavity;
        string place = cavity == null || room.roomType == null ? "" : Plain(room.GetProperName()) + $" ({cavity.minX}, {cavity.minY})";
        return new FlowSource(category + "/" + id, name, recipe, prefabId: id, room: place, entity: entity);
    }

    private static string DisplayName(string value)
    {
        string name = Plain(value).Trim();
        return name.Length == 0 || name.StartsWith("MISSING.", StringComparison.OrdinalIgnoreCase) ? null : name;
    }
}
