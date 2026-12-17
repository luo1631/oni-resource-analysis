using System;
using System.Collections.Generic;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal readonly struct FiniteOrderWork(int outstanding, int completed, double seconds)
{
    internal readonly int Outstanding = outstanding;
    internal readonly int Completed = completed;
    internal readonly double Seconds = seconds;

    internal string Description => Tr(
        $"剩余 {Outstanding} 批 · 持续供料和工作时，本周期预计可完成 {Completed} 批",
        $"{Outstanding} batches outstanding · {Completed} estimated to finish this cycle with continuous supply and work");
}

internal static class FabricatorOrderProjection
{
    private static readonly IReadOnlyDictionary<ComplexRecipe, FiniteOrderWork> NoFiniteOrders =
        new Dictionary<ComplexRecipe, FiniteOrderWork>();

    private sealed class Order(ComplexRecipe recipe, int count, double seconds)
    {
        internal readonly ComplexRecipe Recipe = recipe;
        internal readonly int Count = count;
        internal readonly double Seconds = seconds;
        internal int Remaining = count;
        internal double Worked;
        internal bool Repeats => Count == ComplexFabricator.QUEUE_INFINITE;
    }

    internal static IReadOnlyDictionary<ComplexRecipe, FiniteOrderWork> Read(ComplexFabricator fabricator, ComplexRecipe[] recipes,
        double timeMultiplier, float elapsed)
    {
        var active = fabricator.CurrentWorkingOrder;
        var next = fabricator.NextOrder;
        var queued = new List<Order>();
        foreach (var recipe in recipes)
        {
            int count = fabricator.GetRecipeQueueCount(recipe);
            if (recipe == active && count == 0)
                count = 1;
            double seconds = recipe.time * timeMultiplier;
            if ((count > 0 || count == ComplexFabricator.QUEUE_INFINITE) && seconds > 0 && double.IsFinite(seconds))
                queued.Add(new Order(recipe, count, seconds));
        }
        if (queued.All(order => order.Repeats))
            return NoFiniteOrders;

        double budget = Math.Max(0, PlanningMath.SecondsPerCycle - Math.Max(0, elapsed));
        int activeIndex = queued.FindIndex(order => order.Recipe == active);
        if (activeIndex >= 0)
        {
            var order = queued[activeIndex];
            // U60 decrements the queue on completion, so it still contains the in-progress batch.
            double progress = Math.Clamp(fabricator.OrderProgress, 0, 1);
            Spend(order, order.Seconds * (1 - progress), ref budget);
        }

        int first = queued.FindIndex(order => order.Recipe == next);
        if (first < 0)
            first = (activeIndex + 1) % queued.Count;
        // Native scheduling walks the machine's recipe list cyclically, starting at the next prepared order.
        var rotation = queued.Skip(first).Concat(queued.Take(first))
            .Where(order => order.Repeats || order.Remaining > 0).ToList();
        while (budget > 0 && rotation.Any(order => !order.Repeats))
        {
            double round = rotation.Sum(order => order.Seconds);
            int rounds = (int)Math.Min(Math.Floor(budget / round),
                rotation.Where(order => !order.Repeats).Min(order => order.Remaining));
            if (rounds == 0)
            {
                foreach (var order in rotation)
                {
                    Spend(order, order.Seconds, ref budget);
                    if (budget <= 0)
                        break;
                }
                break;
            }

            budget = Math.Max(0, budget - rounds * round);
            foreach (var order in rotation)
                if (!order.Repeats)
                {
                    order.Worked += rounds * order.Seconds;
                    order.Remaining -= rounds;
                }
            rotation.RemoveAll(order => !order.Repeats && order.Remaining == 0);
        }

        return queued.Where(order => !order.Repeats).ToDictionary(order => order.Recipe,
            order => new FiniteOrderWork(order.Count, order.Count - order.Remaining, order.Worked));
    }

    private static void Spend(Order order, double seconds, ref double budget)
    {
        double spent = Math.Min(seconds, budget);
        budget -= spent;
        if (order.Repeats)
            return;
        order.Worked += spent;
        if (spent >= seconds)
            order.Remaining--;
    }
}
