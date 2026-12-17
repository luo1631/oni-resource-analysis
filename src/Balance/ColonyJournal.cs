using System;
using System.Collections.Generic;
using System.Linq;

namespace OniResourceBalance;

// ReportManager closes its own colony-wide day before the cycle counter rolls over.
// Copy the closed entries intact. A missing row is different from an observed zero.
internal sealed class ColonyJournal
{
    internal readonly List<Day> Days = new();
    internal sealed class Day(int number)
    {
        internal readonly int Number = number;
        internal double? OxygenMade, OxygenUsed, FoodMade, FoodUsed, Generated, Used, Wasted;
        internal double? PowerBalance => Generated - Used - Wasted;
    }

    internal static ColonyJournal Read(ReportManager manager)
    {
        var result = new ColonyJournal();
        if (manager?.YesterdaysReport == null) return result;
        foreach (var report in manager.reports.Where(r => r != null && r.day <= manager.YesterdaysReport.day)
            .OrderByDescending(r => r.day).Take(24))
        {
            var d = new Day(report.day);
            foreach (var e in report.reportEntries)
            {
                if (!float.IsFinite(e.Positive) || !float.IsFinite(e.Negative)) continue;
                switch (e.reportType)
                {
                    case ReportManager.ReportType.OxygenCreated:
                        d.OxygenMade = e.Positive;
                        d.OxygenUsed = -e.Negative;
                        break;
                    case ReportManager.ReportType.CaloriesCreated:
                        d.FoodMade = e.Positive / 1000d;
                        d.FoodUsed = -e.Negative / 1000d;
                        break;
                    case ReportManager.ReportType.EnergyCreated:
                        d.Generated = e.Positive / 1000d;
                        d.Used = -e.Negative / 1000d;
                        break;
                    case ReportManager.ReportType.EnergyWasted:
                        d.Wasted = -e.Negative / 1000d;
                        break;
                }
            }
            result.Days.Add(d);
        }
        return result;
    }
}

// The player can close the panel, change a build and reopen to compare.
// A session owns only numbers, never a previous report or Unity objects.
internal sealed class StockBaseline
{
    internal readonly int World;
    internal readonly double Start;
    private readonly Dictionary<ResourceKey, double> values = new();
    internal StockBaseline(WorldReport world, ResourceReport at)
    {
        World = world.Id;
        Start = Seconds(at);
        foreach (var key in world.Resources.Keys)
            if (world.Stocks.Read(key).Now is double amount) values[key] = amount;
    }

    internal static double Seconds(ResourceReport at) => at.Cycle * (double)PlanningMath.SecondsPerCycle + at.ElapsedSeconds;
    internal double? Change(WorldReport world, ResourceKey key) => Change(world.Id, key, world.Stocks.Read(key).Now);
    internal double? Change(int world, ResourceKey key, double? value) =>
        world == World && values.TryGetValue(key, out double old) ? value - old : null;
}

// Keep distinct inventories separate. Pumping water moves mass out of the visible
// cells but doesn't consume water. Never splice an older trend across a save gap.
internal sealed class StockBook(WorldReport world, int cycle, NativeInventoryBoundary[] history)
{
    internal sealed class Fact
    {
        internal double? Available, Field, Pipes, Now, Change, PipeChange, AvailableChange, Mean;
        internal int Cycles;
        internal bool Battery;
        internal bool InCells => Field.HasValue;
        internal bool Falling => Change < 0;
    }

    private readonly Dictionary<int, NativeInventoryBoundary> samples = history.ToDictionary(b => b.Cycle);
    private readonly Dictionary<ResourceKey, Fact> cache = new();
    private readonly double charge = NativeInventoryBoundary.StoredEnergy(world.Sites);

    internal Fact Read(ResourceKey key)
    {
        if (cache.TryGetValue(key, out var value)) return value;
        var f = new Fact { Available = world.Resources.GetValueOrDefault(key)?.AvailableStock, Battery = key == ResourceKey.Electricity };
        var tag = new Tag(key.Id);
        if (key.Unit == FlowUnit.Kilograms && world.AmbientGasStock != null &&
            ElementLoader.FindElementByTag(tag) is { } element && (element.IsGas || element.IsLiquid))
            f.Field = world.AmbientGasStock.GetValueOrDefault(key);
        f.Now = f.Battery ? charge : f.Field ?? f.Available;
        var last = world.Records.NativeInventory.Value.Read(key, cycle - 1);
        f.AvailableChange = last.Change;
        f.Pipes = last.PipeClosing;
        f.PipeChange = last.PipeChange;
        double total = 0;
        for (int day = cycle - 1; day >= cycle - CycleMeasurements.AverageCycles; day--)
        {
            double? delta = f.Battery || f.InCells ? SpecialChange(key, day) :
                world.Records.NativeInventory.Value.Read(key, day).Change;
            if (!delta.HasValue || !double.IsFinite(delta.Value)) break;
            f.Change ??= delta;
            f.Cycles++;
            total += delta.Value;
        }
        if (f.Cycles > 0) f.Mean = total / f.Cycles;
        return cache[key] = f;
    }

    internal double? SpecialChange(ResourceKey key, int start)
    {
        if (key != ResourceKey.Electricity && key.Unit != FlowUnit.Kilograms) return null;
        var tag = new Tag(key.Id);
        if (key != ResourceKey.Electricity && !(ElementLoader.FindElementByTag(tag) is { } element && (element.IsGas || element.IsLiquid)))
            return null;
        return Boundary(start + 1) - Boundary(start);

        double? Boundary(int day)
        {
            if (!samples.TryGetValue(day, out var b) || !b.Seconds.HasValue) return null;
            if (key == ResourceKey.Electricity)
                return b.StoredPower != null && b.StoredPower.TryGetValue(world.Id, out double kJ) ? kJ : null;
            return b.Field?.GetValueOrDefault(world.Id)?.GetValueOrDefault(tag);
        }
    }
}
