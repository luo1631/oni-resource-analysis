using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace OniResourceBalance;

// Plan equal time coverage, not equal portions. Stock is shared between
// overlapping diets. A common ration must not be allocated more than once.
internal sealed class MealForecast
{
    internal double[] Demand;
    internal readonly List<(double Kcal, bool[] Allowed)> Food = new();
    internal readonly HashSet<string> Blocked = new();
    internal double Permitted, AtRisk;
    internal int WithoutFood;
    internal double? Cover, Next;
    internal ResourceKey Harvest;
    internal GameObject Plant;
    internal double Yield;
    internal bool Ready => Demand is { Length: > 0 } && Cover.HasValue;

    internal SupplyWindow? Window => Ready && WithoutFood == 0 ?
        SupplyWindow.Compare(Cover, Next, Yield, Demand.Sum()) : null;

    internal void Allocate()
    {
        if (Demand == null || Demand.Length == 0) return;
        Permitted = Food.Where(f => f.Allowed.Any(x => x)).Sum(f => f.Kcal);
        var diets = Enumerable.Range(0,Demand.Length)
            .GroupBy(i => string.Concat(Food.Select(f => f.Allowed[i] ? '1' : '0')))
            .Select(g => (Menu:g.Key, Need:g.Sum(i=>Demand[i]), Count:g.Count())).ToArray();
        WithoutFood = diets.Where(d=>!d.Menu.Contains('1')).Sum(d=>d.Count);
        if (WithoutFood > 0) { Cover = 0; return; }
        if (diets.Length == 1) { Cover = Permitted / diets[0].Need; return; }
        var foods = Enumerable.Range(0,Food.Count)
            .GroupBy(j => string.Concat(diets.Select(d => d.Menu[j])))
            .Where(g=>g.Key.Contains('1')).Select(g=>(Allowed:g.Key, Amount:g.Sum(j=>Food[j].Kcal))).ToArray();
        int variables = 1 + foods.Sum(f=>f.Allowed.Count(c=>c=='1'));
        if (variables + foods.Length + diets.Length > 700) return;
        var plan = new SupplyProgram(variables);
        var needs = diets.Select(d => { var row = new double[variables]; row[0] = d.Need; return row; }).ToArray();
        int next = 1;
        foreach (var (allowed,amount) in foods)
        {
            var use = new double[variables];
            for (int i=0; i<diets.Length; i++)
                if (allowed[i]=='1') { use[next]=1; needs[i][next++]=-1; }
            plan.Bound(use,amount);
        }
        foreach (var need in needs) plan.Bound(need,0);
        var objective = new double[variables];
        objective[0] = 1;
        plan.Maximize(objective);
        Cover = plan.Solve()?[0];
    }

    internal void Consider(GameObject plant, ResourceKey key, double kcal, double? cycles)
    {
        if (cycles is not double eta || !double.IsFinite(eta) || eta < 0 || !(kcal > 0)) return;
        if (Next.HasValue && eta >= Next.Value) return;
        Next = eta;
        Harvest = key;
        Yield = kcal;
        Plant = plant;
    }
}
