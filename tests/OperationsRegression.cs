using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

// Run only on the isolated cycle-291 colony fixture. No inventory edits.
[HarmonyPatch(typeof(Game), "Update")]
internal static class OperationsRegression
{
    private static readonly string Root = Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_DIRECTORY");
    private static int first = -1, frame, step;
    private static BuildingComplete[] water;
    private static bool done;
    private static void Require(bool ok, string text)
    {
        if (!ok) throw new InvalidOperationException(text);
    }
    private static void Line(params object[] data) =>
        File.AppendAllText(Path.Combine(Root, "operations.txt"), string.Join("\t", data) + "\n");

    // The cycle ledger records covered zeroes, trials store positive events only.
    private static bool OutputMatches(TrialFlow events, double observed) =>
        observed == 0 ? events == null :
        observed > 0 && events != null && events.Events > 0 && Math.Abs(events.Output - observed) < 0.0001;

    private static void Postfix()
    {
        var meter = PlannerSession.Measurements;
        if (done || string.IsNullOrEmpty(Root) || Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_PHASE") != "operations" ||
            meter.CurrentWindow == null || ClusterManager.Instance?.activeWorld?.worldInventory?.HasValidCount != true ||
            SpeedControlScreen.Instance == null || ++frame < 20) return;
        try
        {
            int world = ClusterManager.Instance.activeWorldId, day = GameClock.Instance.GetCycle();
            var ops = meter.Operations;
            if (first < 0)
            {
                Require(Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)).Equals(
                    Path.Combine(Root, "profile", "Documents"), StringComparison.OrdinalIgnoreCase), "Profile not isolated");
                var sample = new TrialFlow { Events = 1, Output = 5.328 };
                Require(OutputMatches(null, 0) && !OutputMatches(null, sample.Output) &&
                    OutputMatches(sample, sample.Output) && !OutputMatches(sample, 0), "Sparse trial output contract");
                first = day;
                var initial = GameRecipes.Read(day, GameClock.Instance.GetTimeSinceStartOfCycle(), meter);
                PlannerSession.Baseline = new StockBaseline(initial.Worlds.Single(w => w.Id == world), initial);
                var sites = Components.BuildingCompletes.WorldItemsEnumerate(world, false).Where(b => b != null).ToArray();
                water = sites.Where(b => b.PrefabID().ToString() is "Electrolyzer" or "WaterPurifier").ToArray();
                ops.Start(world, sites.Where(b => b.PrefabID() == "SludgePress"), 0, 1, 0, false);
                Require(ops.Running && water.Length == 3, "Check fixture");
                var speed = SpeedControlScreen.Instance;
                speed.SetSpeed(2);
                AccessTools.Method(typeof(SpeedControlScreen), "ToggleRidiculousSpeed").Invoke(speed, null);
                for (int i = 0; i < 8 && speed.IsPaused; i++) speed.TogglePause(false);
                Require(!speed.IsPaused, "Paused");
            }
            if (!ops.Running)
            {
                var t = ops.Log.Current;
                Line("Trial", step, t.Ended - t.Started, t.Batches, t.Samples, t.Gaps, t.Changed);
                Line("Stock endpoints", t.FirstStockTime - t.Started, t.LastStockTime - t.Ended);
                Require(t.Minimum != null && t.Opening.All(p => t.Minimum.ContainsKey(p.Key) &&
                    t.Minimum[p.Key] <= Math.Min(p.Value, t.Closing.GetValueOrDefault(p.Key))), "Stock minimum covers both endpoints");
                foreach (var p in t.Minimum) Line("Stock low", p.Key, p.Value);
                Require(Math.Abs(t.FirstStockTime - t.Started) < 0.5 && Math.Abs(t.LastStockTime - t.Ended) < 0.5,
                    "Trial clock and stock samples diverged");
                foreach (var f in t.Flows) Line(f.Id, f.Input, f.Output, f.Events);
                Require(!t.Changed && !t.Interrupted && t.Gaps == 0, "Trial lost coverage");
                if (step == 0)
                {
                    Require(t.Batches == 1 && t.Flows.Single(f => f.Id == "DirtyWater").Output == 90 &&
                        t.Flows.Single(f => f.Id == "ToxicSand").Output == 60 &&
                        t.Flows.Single(f => f.Id == "ToxicMud").Input == 150, "A native press batch must be 150 → 60 + 90");
                    ops.Start(world, water, 60, 0, 30, false);
                }
                else if (step == 1)
                {
                    Require(t.Ended - t.Started == 60 && Math.Abs(t.Samples - 20) <= 1, "Warmup or timer");
                    ops.Log.Baseline = t;
                    ops.Start(world, water, 600, 0, 0, true);
                }
                else
                {
                    Require(t.Ended - t.Started == 600 && t.Samples == 200 &&
                        ops.Log.Baseline.Ended - ops.Log.Baseline.Started == 60, "Whole-cycle comparison");
                    var last = meter.RecentCycles.Single(d => d.Cycle == day - 1);
                    var rooms = last.Sources.Where(p => p.Key.Flow.WorldId == world &&
                        p.Key.Flow.Building.ToString() is "FlushToilet" or "WashSink" &&
                        p.Key.Flow.Material.ToString() is "Water" or "DirtyWater" &&
                        p.Key.Flow.Flow is MeasuredFlow.WorkInput or MeasuredFlow.WorkOutput).ToArray();
                    foreach (var usage in rooms.GroupBy(p => p.Key.Flow.Material))
                        Line("Room", usage.Key, usage.Count(), usage.Sum(p => p.Value.Amount), usage.Min(p => p.Value.Slots));
                    Require(rooms.Length == 12 && rooms.All(p => p.Value.Slots == 200), "Room fixture sample completeness");
                    var presses = last.Observations.Where(p => p.Key.Building == "SludgePress" && p.Key.Material == "DirtyWater").ToArray();
                    foreach (var p in presses) Line("press", p.Key.Flow, p.Value.Amount, p.Value.Slots, p.Value.EventOnly);
                    Require(presses.Length == 1 && presses[0].Value.Slots == 200 && !presses[0].Value.EventOnly &&
                        presses[0].Value.Amount % 90 == 0, "Liquid product coverage");
                    var dailyOxygen = last.Observations.Single(p => p.Key.WorldId == world && p.Key.Building == "Electrolyzer" &&
                        p.Key.Material == "Oxygen" && p.Key.Flow == MeasuredFlow.ConvertedOutput).Value;
                    var trialOxygen = t.Flows.SingleOrDefault(f => f.Id == "Oxygen" && f.Unit == (int)FlowUnit.Kilograms);
                    Line("Oxygen", trialOxygen?.Output.ToString("R") ?? "no event", dailyOxygen.Amount, dailyOxygen.Slots);
                    Require(dailyOxygen.Slots == CycleMeasurements.SamplesPerCycle && !dailyOxygen.UncertainCoverage &&
                        !dailyOxygen.EventOnly && !dailyOxygen.Estimated, "Electrolyzer daily coverage");
                    Require(OutputMatches(trialOxygen, dailyOxygen.Amount), "Trial and daily output");
                    foreach (var b in water)
                    {
                        var s = ops.Read(b, day - 1);
                        Line(b.PrefabID(), s.Count, s.Active, s.Dry, s.NoFilter, s.Power, s.Disabled, s.Pressure, s.Other);
                        if (b.PrefabID() == "WaterPurifier")
                            foreach (var e in water.Where(e => e.PrefabID() == "Electrolyzer"))
                            {
                                var cell = ops.Read(e, day - 1);
                                int overlap = s.OverlapWithDry(cell);
                                Line("Paired", OperationsMeter.Id(e), overlap, s.LongestNoFilter, cell.LongestDry);
                                Require(overlap <= Math.Min(s.NoFilter, cell.Dry) &&
                                    overlap >= s.NoFilter + cell.Dry - 200, "Paired samples respect both device totals");
                            }
                        Require(s.Count == 200 && s.Active + s.Dry + s.NoFilter + s.Power + s.Disabled + s.Pressure + s.Other == s.Count,
                            "Exactly one status per sample");
                    }
                    Require(water.Any(b => ops.Read(b, day - 1).NoFilter > 0) && water.Any(b => ops.Read(b, day - 1).Dry > 0),
                        "Filter and dry samples");
                    var snapshot = GameRecipes.Read(day, GameClock.Instance.GetTimeSinceStartOfCycle(), meter);
                    var local = snapshot.Worlds.Single(w => w.Id == world);
                    var gas = new ResourceKey("Oxygen", FlowUnit.Kilograms);
                    var sinceMark = PlannerSession.Baseline.Change(local, gas);
                    var air = local.Stocks.Read(gas);
                    var batteries = local.Stocks.Read(ResourceKey.Electricity);
                    Line("Stocks", air.Field, air.Change, air.PipeChange, batteries.Now, batteries.Change, sinceMark);
                    Require(air.Cycles >= 1 && batteries.Cycles >= 1 && sinceMark.HasValue &&
                        Math.Abs(sinceMark.Value) > 1 && air.PipeChange.HasValue, "Saved endpoints and manual mark");
                    var journal = snapshot.Journal.Days.First();
                    Require(journal.Number == ReportManager.Instance.YesterdaysReport.day && journal.FoodUsed > 0 &&
                        journal.Generated > 0 && journal.Wasted > 0 && journal.OxygenUsed > 0, "Native closed report");
                    Line("Daily", journal.Number, journal.OxygenUsed, journal.FoodUsed, journal.PowerBalance);
                    ResourcePlanningPanel.OpenForValidation();
                    var panel = UnityEngine.Object.FindFirstObjectByType<ResourcePlanningPanel>();
                    Require(panel != null, "Report panel after two cycles");
                    var sieve = water.Single(s => s.PrefabID() == "WaterPurifier");
                    var up = ops.Read(sieve, day - 1);
                    int paired = water.Where(s => s.PrefabID() == "Electrolyzer")
                        .Max(c => up.OverlapWithDry(ops.Read(c, day - 1)));
                    var diagnosis = panel.VerifyPreviousSamples();
                    Line("Displayed diagnosis", diagnosis.warning, diagnosis.overlap, diagnosis.canLocate);
                    if (paired >= 100)
                        Require(diagnosis.warning.Contains("净水器 · 缺滤料") &&
                            diagnosis.warning.Contains($"上期 {up.NoFilter}/{up.Count} 次") &&
                            diagnosis.overlap == $"下游同时缺水 {paired} 次" && diagnosis.canLocate,
                            "Dominant coincident fault and native locate action must be visible in the UI");
                    Finish(true);
                }
                step++;
            }
            Require(day < first + 4, "No qualifying press batch");
        }
        catch (Exception e) { Line(e); Finish(false); }
    }

    private static void Finish(bool ok)
    {
        done = true;
        File.WriteAllText(Path.Combine(Root, "operations.done"), ok ? "PASS" : "FAIL");
        Application.Quit(ok ? 0 : 3);
    }
}

internal sealed partial class ResourcePlanningPanel
{
    internal static void OpenForValidation() => Open(null);

    internal (string warning, string overlap, bool canLocate) VerifyPreviousSamples()
    {
        OpenOperations(0);
        previousSamples = true;
        RenderOperations();
        string RowText(Transform row) =>
            string.Join(" ", row.GetComponentsInChildren<TMPro.TextMeshProUGUI>().Select(t => t.text));
        var rows = opLeft.Cast<Transform>().Where(r => r.gameObject.activeInHierarchy).ToArray();
        var warning = rows.FirstOrDefault(r => r.name == "DeviceWarning");
        var overlap = rows.Where(r => r.name == "DetailValue").Select(RowText)
            .FirstOrDefault(text => text.StartsWith("下游同时缺水 ", StringComparison.Ordinal));
        return (warning == null ? "" : RowText(warning), overlap,
            warning != null && warning.GetComponentsInChildren<KButton>().Any(b => b.name == "LocateSieve" && b.isInteractable));
    }
}
