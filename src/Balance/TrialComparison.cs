using System;
using System.Collections.Generic;
using System.Linq;

namespace OniResourceBalance;

// Compare the same installed devices, even if the user has since selected
// another group. A direction without any events has no observed rate.
internal sealed class TrialComparison
{
    internal readonly Trial Before, After;
    internal readonly struct Rate(double? made, double? used)
    {
        internal readonly double? Made = made, Used = used;
        internal double? Net => Made.HasValue || Used.HasValue ? (Made ?? 0) - (Used ?? 0) : null;
    }
    internal readonly List<(ResourceKey Key, Rate A, Rate B)> Rates = new();

    internal static TrialComparison Create(Trial a, Trial b) =>
        a is { Complete: true } && b is { Complete: true } && a.SameGroup(b.World, b.Members) &&
        b.Started >= a.Ended ? new(a, b) : null;

    private TrialComparison(Trial a, Trial b)
    {
        Before = a;
        After = b;
        static Dictionary<ResourceKey, Rate> Observed(Trial trial)
        {
            double? Normalize(double amount) => amount > 0 ? amount * PlanningMath.SecondsPerCycle / trial.Duration : null;
            return trial.Flows.Where(f => f.Input > 0 || f.Output > 0)
                .ToDictionary(f => new ResourceKey(f.Id, (FlowUnit)f.Unit),
                    f => new Rate(Normalize(f.Output), Normalize(f.Input)));
        }
        var first = Observed(a);
        var second = Observed(b);
        foreach (var key in first.Keys.Union(second.Keys))
            Rates.Add((key, first.GetValueOrDefault(key), second.GetValueOrDefault(key)));
    }

    internal static double? Activity(Trial trial) =>
        trial.DeviceSamples > 0 ? 100.0 * trial.Active / trial.DeviceSamples : null;

    internal bool StockDiffers => Before.Opening.Keys.Union(After.Opening.Keys)
        .Any(k => Math.Abs(Before.Opening.GetValueOrDefault(k) - After.Opening.GetValueOrDefault(k)) > 0.001);
    internal bool TemperatureDiffers => Before.Temperatures.Keys.Union(After.Temperatures.Keys)
        .Any(k => !Before.Temperatures.TryGetValue(k, out var a) || !After.Temperatures.TryGetValue(k, out var b) ||
            Math.Abs(a - b) > 0.1);
}
