using System;
using System.Collections.Generic;
using Klei.AI;
using Klei;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed class RanchReport
{
    internal readonly string Name;
    internal readonly int Site;
    internal readonly bool ConfirmedStable;
    internal readonly List<AnimalForecast> Animals = new();

    internal RanchReport(string name, int site, bool confirmedStable)
    {
        Name = name;
        Site = site;
        ConfirmedStable = confirmedStable;
    }
}

internal readonly struct RanchFeed
{
    internal readonly string Id;
    internal readonly double KgPerCycle;
    internal readonly double StockKg;

    internal RanchFeed(string id, double kgPerCycle, double stockKg)
    {
        Id = id;
        KgPerCycle = kgPerCycle;
        StockKg = stockKg;
    }
}

internal readonly struct RanchDiet
{
    internal readonly Tag Food;
    internal readonly Diet.Info.FoodType Type;
    internal readonly double? Consumed;
    internal readonly Tag Product;
    internal readonly double Produced;
    internal readonly bool Checked;
    internal readonly double? Share;

    internal RanchDiet(Tag food, Diet.Info.FoodType type, double? consumed, Tag product, double produced, bool isChecked, double? share)
    {
        Food = food;
        Type = type;
        Consumed = consumed;
        Product = product;
        Produced = produced;
        Checked = isChecked;
        Share = share;
    }
}

internal readonly struct RanchDrop
{
    internal readonly Tag Product;
    internal readonly double Kg;

    internal RanchDrop(Tag product, double kg)
    {
        Product = product;
        Kg = kg;
    }
}

internal sealed class AnimalForecast
{
    internal int Id;
    internal string Name;
    internal string PrefabId;
    internal Tag AdultTag;
    internal string Status;
    internal UnityEngine.GameObject Entity;
    internal int? WaterCells;
    internal bool HasUnquantifiedDiet;
    internal string DietBasis;
    internal readonly List<RanchDiet> Diets = new();
    internal readonly List<RanchDrop> Drops = new();
    internal IReadOnlyList<RanchFeed> Feeds = Array.Empty<RanchFeed>();
    internal double? Age;
    internal double? NaturalLife;
    internal double? DeathIn;
    internal double? MaturesIn;
    internal double? LifetimeEggs;
    internal double? EggsPerCycle;
    internal double? NextEggIn;
    internal double? CrackedEggKcal;
    internal double? RaisedOffspringKcal;
    internal double ReserveCycles;
    internal bool AfterMaturity;

    internal static double LifetimeProduction(double cycles, double rate)
    {
        if (!(cycles >= 0) || !(rate > 0) || double.IsInfinity(cycles) || double.IsInfinity(rate))
            return 0;
        return Math.Floor(cycles * rate + 1e-6);
    }
}

internal static partial class GameRecipes
{
    internal static double? BaseEggRate(Tag adult) => BaseEggRate(Assets.TryGetPrefab(adult)?.GetDef<FertilityMonitor.Def>());

    private static double? BaseEggRate(FertilityMonitor.Def definition)
    {
        float cycles = definition?.baseFertileCycles ?? 0;
        return cycles > 0 && !float.IsInfinity(cycles) ? 1d / cycles : null;
    }

    private static bool NoCalories(CreatureBrain creature) => creature.GetSMI<CreatureCalorieMonitor.Instance>()?.IsOutOfCalories() == true;

    private static double ActiveEggRate(CreatureBrain creature, ModifierProjection projection)
    {
        var fertility = creature.GetSMI<FertilityMonitor.Instance>();
        if (creature.GetSMI<BabyMonitor.Instance>() != null || fertility?.fertility == null ||
            !FertilityMonitor.IsFertile(fertility) || NoCalories(creature))
            return 0;
        return Math.Max(0, CompletionsPerCycle(fertility.fertility, ProjectedDelta(fertility.fertility, projection)));
    }

    private static AnimalForecast ForecastAnimal(CreatureBrain creature, Tag adultTag, double adultRate, double peerRate)
    {
        var projected = new AnimalForecast
        {
            Id = creature.GetInstanceID(),
            Entity = creature.gameObject,
            PrefabId = creature.gameObject.PrefabID().ToString(),
            AdultTag = adultTag,
            Name = Plain(creature.GetComponent<KSelectable>()?.entityName)
        };
        if (string.IsNullOrWhiteSpace(projected.Name) || projected.Name.StartsWith("MISSING.", StringComparison.OrdinalIgnoreCase))
            projected.Name = Label(projected.PrefabId);

        var age = creature.GetSMI<AgeMonitor.Instance>()?.age;
        if (age != null)
        {
            projected.Age = age.value;
            projected.NaturalLife = age.GetMax();
            projected.DeathIn = PlanningMath.CyclesToComplete(Math.Max(0, age.GetMax() - age.value), age.GetDelta());
        }

        var baby = creature.GetSMI<BabyMonitor.Instance>();
        var monitor = creature.GetSMI<FertilityMonitor.Instance>();
        var adult = Assets.TryGetPrefab(adultTag);
        var fertilityDef = monitor?.def ?? adult?.GetDef<FertilityMonitor.Def>();
        var egg = fertilityDef == null ? null : Assets.TryGetPrefab(fertilityDef.eggPrefab);
        var incubation = egg?.GetDef<IncubationMonitor.Def>();
        var young = incubation == null ? null : Assets.TryGetPrefab(incubation.spawnedCreature);
        var youngDef = baby?.def ?? young?.GetDef<BabyMonitor.Def>();
        double aging = PlanningMath.PerCycle(age?.GetDelta() ?? 0);
        bool accelerated = GenericGameSettings.instance.acceleratedLifecycle;
        double? maturityAge = youngDef?.adultPrefab == adultTag ? accelerated ? 0.005 : (double)youngDef.adultThreshold
            : incubation?.spawnedCreature == adultTag ? 0 : (double?)null;
        if (baby != null && age != null && maturityAge.HasValue && aging > 0)
            projected.MaturesIn = Math.Max(0, maturityAge.Value - age.value) / aging;

        if (adultRate > 0)
            projected.Status = Tr("可繁殖 · 按当前畜舍条件", "Fertile · current stable conditions");
        else if (NoCalories(creature))
            projected.Status = Tr("热量耗尽 · 等待补料", "Out of calories · needs feed");
        else if (baby != null)
            projected.Status = peerRate > 0 ? Tr("幼体 · 等待成熟", "Juvenile · maturing") :
                Tr("幼体 · 无可参考的同舍繁殖速率", "Juvenile · no fertile peers to estimate rate");
        else if (fertilityDef == null)
            projected.Status = Tr("无常规产卵配方", "No regular egg-laying recipe");
        else
        {
            if (creature.HasTag(GameTags.Creatures.Confined))
                projected.Status = Tr("封闭 · 繁殖暂停", "Confined · breeding paused");
            else if (creature.GetComponent<Effects>()?.Get("FutureOvercrowded") != null)
                projected.Status = Tr("狭窄 · 房内的蛋占用潜在空间", "Cramped · eggs count toward future crowding");
            else
                projected.Status = Tr("繁殖暂停 · 查看个体状态和幸福度", "Breeding paused · check conditions and happiness");
        }

        double rate = adultRate;
        if (baby != null && !NoCalories(creature) && projected.MaturesIn.HasValue && peerRate > 0)
        {
            rate = peerRate;
            projected.AfterMaturity = true;
            projected.Status += Tr(" · 成年后按同舍个体估算", " · adult estimate from stable peers");
        }
        if (fertilityDef != null && (baby == null || projected.AfterMaturity) && rate >= 0 && !double.IsInfinity(rate))
            projected.EggsPerCycle = rate;
        if (adultRate > 0 && monitor?.fertility is AmountInstance progress)
        {
            double range = progress.GetMax() - progress.GetMin();
            if (range > 0)
                projected.NextEggIn = Math.Max(0, progress.GetMax() - progress.value) / (range * adultRate);
        }
        if (projected.EggsPerCycle.HasValue && maturityAge.HasValue && projected.NaturalLife.HasValue && aging > 0)
            projected.LifetimeEggs = AnimalForecast.LifetimeProduction(
                Math.Max(0, projected.NaturalLife.Value - maturityAge.Value) / aging, rate);
        return projected;
    }
}
