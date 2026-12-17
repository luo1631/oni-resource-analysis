using System;
using System.Linq;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private static Color MealColor(MealForecast f) => f.WithoutFood > 0 || f.Cover < 1 ||
        f.Window?.CheckSoon == true ? FeedColor : TextColor;

    private static string MealSpan(MealForecast f) => f.WithoutFood > 0 ?
        Tr($"{f.WithoutFood} 人没有获准食用的现货", $"{f.WithoutFood} lack permitted meals") :
        Tr($"按许可分配，现货最多约 {SupplyWindow.Time(f.Cover.Value)} 期", $"Diets · up to {SupplyWindow.Time(f.Cover.Value)} cycles");

    private static string HarvestNote(MealForecast f)
    {
        if (!f.Next.HasValue) return Tr("暂未确认下一批可直接食用的收成。","No confirmed edible harvest.");
        var item = GameText.Label(f.Harvest.Id);
        return f.Next <= 0 ? Tr($"{item}已到收获期。",$"{item} ready.") :
            Tr($"预计约 {SupplyWindow.Time(f.Next.Value)} 期后可收取{item}，条件变化会推迟。", $"{item} in ~{SupplyWindow.Time(f.Next.Value)} cycles at current conditions.");
    }

    private void ShowSurvival()
    {
        var f = world.Meals;
        if (!mealFirst && !showEvidence && world.CrewCalories > 0 && f.Ready && f.WithoutFood == 0 &&
            f.Cover >= 10 && f.Window?.CheckSoon != true)
        {
            var meals = MakeButton(opRight, Tr("口粮  ·  ", "Food  ·  ") + MealSpan(f) + "  ›",
                () => OpenOperations(3, meals: true), 0, RowColor);
            meals.name = "MealSummary";
            Caption(meals).color = TextColor;
            IconButton(meals, ResourceKey.FoodEnergy.Id);
            if (f.AtRisk > 0)
                AddMessage(opRight, Tr($"本周期末前约 {f.AtRisk:#,##0} kcal 有腐坏风险。", $"~{f.AtRisk:#,##0} kcal may spoil this cycle."), FeedColor);
        }
        else if (world.CrewCalories > 0)
        {
            DetailSection(opRight,Tr("口粮能接上吗？","Will food last?"),TableSectionColor);
            if (f.Ready)
            {
                AddMessage(opRight,MealSpan(f),MealColor(f));
                Fact(opRight,Tr("有许可的现货 / 每期需求","Permitted / demand"),$"{f.Permitted:#,##0} / {world.CrewCalories:#,##0} kcal");
                if (f.Blocked.Count > 0)
                    AddMessage(opRight,Tr("无人获准食用 · ","Not permitted · ")+string.Join("、",f.Blocked.Take(4).Select(id=>GameText.Label(id))),SecondaryColor);
                if (f.Window is { Next: not null } window)
                {
                    if (window.CheckSoon) AddMessage(opRight, window.Timing(), FeedColor);
                    else if (window.Cover < 10) AddMessage(opRight, window.Timing(), SecondaryColor);
                }
                AddMessage(opRight,HarvestNote(f),SecondaryColor);
                if (f.Plant != null && f.Next.HasValue)
                {
                    MakeButton(opRight,Tr($"定位这株 · 预计 {f.Yield:#,##0} kcal", $"Locate crop · ~{f.Yield:#,##0} kcal"),()=>
                    {
                        if (f.Plant != null) LocateEntity(f.Plant);
                        else PlannerSession.Refresh();
                    },0).name="LocateHarvest";
                    if (f.Window is { BatchCycles: double batch })
                        AddMessage(opRight,Tr($"单株热量约合全员 {SupplyWindow.Time(batch)} 期需求，进食许可和配送另查。",
                            $"This crop equals ~{SupplyWindow.Time(batch)} cycles of total demand. Check diets and delivery."),SecondaryColor);
                }
            }
            else AddMessage(opRight,Tr("库存或进食许可资料不全，暂不估算可撑时间。","Incomplete inventory or diets. No forecast."),SecondaryColor);
            if (f.AtRisk > 0)
                AddMessage(opRight,Tr($"按已探索食物堆估计，本周期末前约 {f.AtRisk:#,##0} kcal 有腐坏风险，先检查保存条件。",
                    $"~{f.AtRisk:#,##0} kcal at risk before cycle end. Check storage."),FeedColor);
            AddMessage(opRight,Tr("按当前耗量共享本星可用食物。未核对每人的路线。腐坏按当前环境另估，未从库存重复扣除。",
                "Shared stock and current burn. Paths unchecked. Spoilage is separate."),SecondaryColor);
        }
        if (world.Records.Days.Length < 3)
        {
            DetailSection(opRight,Tr("开局先看现场","First checks"),TableSectionColor);
            if (world.BreathingDemand > 0)
                AddMessage(opRight,Tr("先框住床铺和工作区看空气，再查哪些设备能补充氧气。","Inspect air near beds and work, then check available sources."),TextColor);
            AddMessage(opRight,Tr("要瓶装液体，先看取水点能否走到。要接管道，从设备入口往回检查液泵、电源和流向。污水另查出口。",
                "Check access for bottled water. Trace piped supplies to pump and power. Check waste outlets separately."),TextColor);
        }
    }
}
