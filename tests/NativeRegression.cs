using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

[HarmonyPatch(typeof(Game), "Update")]
internal static class NativeRegression
{
    private static readonly string RunDirectory = Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_DIRECTORY");
    private static readonly string Phase = Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_PHASE");
    private const int TestInstance = 1500000001;
    private static bool started;
    internal static int ConverterFault;
    internal static bool ReportFault;
    internal static bool HarvestFault;
    internal static int LatestCalls;

    private static int World => ClusterManager.Instance.activeWorldId;
    private static GameClock Clock => GameClock.Instance;
    private static CycleMeasurements Meter => PlannerSession.Measurements;
    private static MeasurementKey CheckpointKey => new(World, new Tag("OniValidationSource"), new Tag("Water"), MeasuredFlow.ConvertedOutput);

    private static void Postfix()
    {
        if (started || string.IsNullOrEmpty(RunDirectory) || Meter.CurrentWindow == null ||
            ClusterManager.Instance?.activeWorld?.worldInventory?.HasValidCount != true || GameScreenManager.Instance == null)
            return;

        started = true;
        try
        {
            if (Phase == "legacy")
            {
                var log = Meter.Operations.Log;
                Require(log.Baseline?.Flows.Single().Output == 90 && Meter.Operations.Running &&
                    log.Current.Batches == 1 && log.Current.Limit == 5, "Legacy checkpoint is incomplete");
                Meter.Operations.Sample();
                Meter.Operations.Stop();
                Require(!log.Current.Changed, "Rebind old trial devices");
                if (Environment.GetEnvironmentVariable("ONI_RESOURCE_LEGACY_VERSION") == "1.2.0")
                {
                    Require(log.Baseline.Minimum?["HistoryProbe"] == 2.75 && log.Current.Minimum != null, "1.2 minima");
                    Note("1.2.0 restored the baseline, current measurements, device selection and 1 of 5 batches.");
                }
                else
                {
                    Require(log.Current.Minimum == null && log.Baseline.Minimum == null, "Legacy minima must stay unknown");
                    Note("1.1.0 restored the baseline and 1 of 5 batches. Both old minima remain unknown.");
                }
            }
            else if (Phase == "reload")
                CheckReload();
            else
            {
                CheckCoverage();
                CheckSupplyStudies();
                CheckAverageWindow();
                CheckTheoryZeros();
                CheckFlowSerialization();
                CheckDiningScopes();
                CheckNativeConverter();
                CheckNativeStorageIdentity();
                CheckPipeInventory();
                CheckStockBook();
                CheckSteamBalance();
                CheckTemperatureCooking();
                GameRecipes.ValidateSupplySharing();
                GameRecipes.ValidateKilnThroughput();
                GameRecipes.ValidateRepeatingRotation();
                CheckReportAndQueue();
                CheckSpawnAndHarvest();
                CheckStoredHistory();
                WriteCheckpoint();
            }
            File.WriteAllText(Path.Combine(RunDirectory, Phase + ".done"), "PASS");
            Application.Quit(0);
        }
        catch (Exception error)
        {
            Note(error.ToString());
            File.WriteAllText(Path.Combine(RunDirectory, Phase + ".done"), "FAIL");
            Application.Quit(3);
        }
    }

    private static void CheckSupplyStudies()
    {
        var a = new ResourceKey("A", FlowUnit.Kilograms);
        var b = new ResourceKey("B", FlowUnit.Kilograms);
        var c = new ResourceKey("C", FlowUnit.Units);
        var d = new ResourceKey("D", FlowUnit.Kilograms);
        var source = new FlowSource("test", "test");
        WorldReport New(double demand)
        {
            var report = new WorldReport(42, "trial");
            report.Add(a, source, demand);
            foreach (var key in new[] { a, b, c, d })
            {
                report.IncludeTrackedResource(key);
                report.Resources[key].AvailableStock = 0;
            }
            return report;
        }
        SupplyRoute Route(WorldReport world, ResourceKey input, double cost, ResourceKey output,
            double yield, double batches = 0, object station = null)
        {
            var route = new SupplyRoute(source, batches: batches) { SharedTime = station };
            route.Add(input, cost, false);
            route.Add(output, yield, true);
            world.SupplyRoutes.Add(route);
            return route;
        }
        bool Near(double x, double y) => Math.Abs(x - y) < 0.00001;
        var deficit = New(10);
        Require(SupplyStudy.HarvestReserve(16, 10, new[] { (4d, 4d, 5d), (4d, 4d, 5d) }) == 40 &&
            SupplyStudy.HarvestReserve(16, 10, new[] { (2d, 4d, 5d), (4d, 4d, 5d) }) == 20 &&
            SupplyStudy.HarvestReserve(16, 10, new[] { (1d, 0d, 5d) }) == null,
            "Synchronised harvests require twice the buffer of staggered harvests with identical mean yields");
        Route(deficit, b, 10, a, 10).Add(c, 5, false);
        deficit.SupplyRoutes.Add(SupplyRoute.Vent(source, b, 10, 2));
        deficit.Resources[c].AvailableStock = 15;
        deficit.Resources[a].AvailableStock = 10;
        var plan = deficit.Study(a, 80);
        Require(plan.Complete && Near(plan.Output, 0) && Near(plan.Runway, 4) && Near(plan.Imports[c], 5) &&
            Near(plan.Buffers[b], 20) && plan.Depleted.SetEquals(new[] { a, c }) && !plan.Meets,
            "Stocks bridge four cycles and never fund a recurring input");
        Require(Near(deficit.Study(a, 80, 50).Runway, 8) && Near(deficit.Study(a, 2).Runway, 2),
            "Target changes rescale runway, and the horizon limits the calculation");
        deficit.AmbientGasStock = new() { [c] = 40 };
        var recovered = deficit.Study(a, 80, 100, 50);
        Require(Near(recovered.Runway, 8) && Near(recovered.Output, 0) && Near(recovered.Imports[c], 5) &&
            Near(recovered.FromTiles[c], 20) && Near(deficit.Study(a, 80).Runway, 4),
            "Recovering half a reservoir extends runway without creating an infinite source or changing the baseline");
        var loop = New(5);
        Route(loop, b, 10, a, 15, 2);
        Route(loop, a, 10, b, 10, 2);
        var empty = loop.Study(a, 80);
        Require(empty.HasCycle && empty.Meets && empty.Startup.Count == 2 && Near(empty.Startup[b], 5),
            "A productive cycle can be cold-start blocked");
        loop.Resources[b].AvailableStock = 5;
        Require(SupplyStudy.Analyze(loop, a, 80).Startup.Count == 0, "One seed batch unlocks both stations");
        // Exercise shapes and boundaries that are not present in the save.
        foreach (int seed in new[] { 0, 1, 2 })
        {
            var fork = New(1);
            fork.Resources[a].AvailableStock = seed;
            Route(fork, a, 1, b, 1, 1);
            Route(fork, a, 1, c, 1, 1);
            Route(fork, b, 1, a, 3, 1).Add(c, 1, false);
            var result = fork.Study(a, 80);
            Require(result.Meets && !result.StartupUnverified && (result.Startup.Count == 0) == (seed == 2),
                "Fork must debit shared seed stock before crediting the return batch");
        }
        var bank = New(200);
        for (int j = 0; j < 240; j++) bank.SupplyRoutes.Add(SupplyRoute.Vent(source, a, 1, 0));
        var pooled = bank.Study(a, 80);
        Require(pooled.Meets && pooled.SolverColumns == 1 && pooled.Dispatch.Count == 200 &&
            Near(pooled.Dispatch.Values.Sum(), 200), "Identical independent sources retain dispatch identities");
        var limited = New(2);
        object singleStation = new();
        for (int j = 0; j < 161; j++) limited.SupplyRoutes.Add(new SupplyRoute(source) { SharedTime = singleStation });
        foreach (var r in limited.SupplyRoutes) r.Add(a, 1, true);
        Require(limited.Study(a, 80).TooLarge, "Shared machine constraints must never be pooled into independent capacity");
        Require(Near(recovered.UsedStock[c], 35) && Near(recovered.StockDispatch.Values.Max(), 7) &&
            Near(recovered.Dispatch.Values.Max(), 1), "Finite allocations remain separate from import-supported dispatch");
        Require(Near(SupplyStudy.DemandFor(ResourceKey.FoodEnergy, 17, 12, 50), 11) &&
            Near(SupplyStudy.DemandFor(ResourceKey.FoodEnergy, 17, 12, 150), 23), "Only eating scales with crew demand");
        var power = new WorldReport(55, "power");
        power.Add(ResourceKey.Electricity, source, 9);
        var generator = new SupplyRoute(source, energy: 2);
        generator.Add(ResourceKey.Electricity, 10, true);
        power.SupplyRoutes.Add(generator);
        var netPower = power.Study(ResourceKey.Electricity, 16);
        Require(!netPower.Meets && Near(netPower.Output, 8) && Near(netPower.Load, 2), "Only net power can be exported");
        ResourceReading Day(double made, double used) => new(new(made, false), new(used, false), new(made-used,false));
        var falling = SupplyTrend.Analyze(63, i => Day(i < 40 ? 2 : 11, 10), null, null, 0, false);
        var batching = SupplyTrend.Analyze(63, i => Day(i % 8 == 0 ? 8 : 0, 1), 60, 0, 10, false);
        var sparse = SupplyTrend.Analyze(63, i => i % 2 == 0 ? Day(0, 1) : default, 30, null, 0, false);
        Require(falling.State == TrendState.Declining && falling.Reversal && batching.State == TrendState.Batch &&
            batching.Median == 8 && !sparse.Reliable, "Trend separates recovery, cadence and missing coverage");
        // A complete recent ledger should remain usable when older scopes
        // covered only one direction. Reject sparse or contradictory windows.
        SupplyTrend Upgraded(int n, bool conflict = false) => SupplyTrend.Analyze(63,
            i => i >= 64 - n ? Day(3, 5) : i < 8 ? Day(100, 0) : default, null, null, 0, conflict);
        var upgraded = Upgraded(18);
        Require(upgraded.RecentOnly && upgraded.Reliable && upgraded.HistorySamples == 26 &&
            upgraded.State == TrendState.Declining && Near(upgraded.Production, 3) && Near(upgraded.Demand, 5) &&
            Near(upgraded.Net, -2) && !upgraded.Reversal && !Upgraded(17).Reliable && !Upgraded(24, true).Reliable,
            "Recent coverage may replace a sparse ledger without mixing periods or ignoring a conflict");
        var discontinued = SupplyTrend.Analyze(63, i => Day(i < 40 && i % 4 == 0 ? 5 : 0, i < 40 ? 1 : 0), 50, 0, 24, false);
        var missed = SupplyTrend.Analyze(63, i => Day(i < 54 && i % 4 == 0 ? 6 : 0, 1), 4, 0, 24, false);
        var unseen = SupplyTrend.Analyze(63, i => i == 60 ? default : Day(i < 54 && i % 4 == 0 ? 6 : 0, 1), 4, 0, 24, false);
        Require(!discontinued.NeedsAttention && missed.NeedsAttention && !unseen.NeedsAttention,
            "Only flag overdue batches with ongoing consumption and gap-free observations");
        var observed = new DeviceSamples();
        observed.TrackGap(0, true, false);
        for (int i = 1; i <= 3; i++) observed.TrackGap(3*i, false, false, DeviceState.Active);
        observed.Dry = 1;
        Require(observed.Recovered && !observed.Starved, "A past outage is not an active warning");
        observed.TrackGap(15, false, true);
        Require(observed.Streak == 1 && observed.Starved, "Recurrent starvation after missing samples starts a new streak");
        Note("Synthetic coverage, duty cycles, recovery, grouped routes, energy, finite stock and forked ignition passed.");
        var closed = New(10);
        Route(closed, b, 10, a, 10);
        var consumer = new SupplyRoute(source, 1, energy: 72);
        consumer.Add(a, 10, false);
        consumer.Add(b, 10, true);
        closed.SupplyRoutes.Add(consumer);
        var internalUse = closed.Study(a, 80);
        Require(internalUse.Meets && Near(internalUse.InternalDemand, 10) && Near(internalUse.Output, 10)
            && Near(internalUse.Load, 72), "Internal deliveries count once and preserve device load");
        var gaps = new DeviceSamples();
        foreach (float time in new[] { 0f, 3f, 9f, 12f, 15f }) gaps.TrackGap(time, true, time < 12);
        Require(gaps.LongestDry == 3 && gaps.LongestNoFilter == 2, "Missing observations break consecutive gaps");
        var upstream = new DeviceSamples();
        upstream.TrackGap(6, false, true);
        Require(upstream.OverlapWithDry(gaps) == 0, "Disjoint stops are not contemporaneous");
        upstream.TrackGap(12, false, true);
        Require(upstream.OverlapWithDry(gaps) == 1, "Count only paired shortage samples");
        var local = new Trial();
        local.Opening["Water"] = 25;
        local.Closing["Water"] = 10;
        local.Flows.Add(new TrialFlow { Id = "Water", Input = 30, Output = 5 });
        Require(local.UnassignedMass("Water") == 10 && local.UnassignedMass("Sand") == null,
            "Residual is the transfer needed to reconcile stock and settled flows");
        local.Gaps = 1;
        Require(local.UnassignedMass("Water") == null, "Interrupted sampling blocks stock reconciliation");
        var loss = New(10);
        Route(loss, b, 10, a, 10);
        Route(loss, a, 10, b, 9);
        var losing = loss.Study(a, 80);
        Require(!losing.Meets && Near(losing.Output, 0) && Near(losing.Runway, 0), "No positive output from a lossy cycle");
        var shared = New(10);
        var station = new object();
        Route(shared, b, 10, a, 10, 10, station);
        Route(shared, c, 10, b, 10, 10, station);
        shared.SupplyRoutes.Add(SupplyRoute.Vent(source, c, 10, 0));
        var half = shared.Study(a, 80);
        Require(half.Complete && Near(half.Output, 5), "Two orders on a shared machine cannot both use full time");
        var work = new SupplyStudy { Horizon = 16 };
        var orders = new Dictionary<SupplyRoute, double>
        {
            [new SupplyRoute(source, batches: 2)] = 0.1,
            [new SupplyRoute(source, batches: 2)] = 0.025
        };
        Require(work.WholeBatches(orders) == 4, "Pool identical orders across machines before rounding");
        work.Horizon = 80;
        var rounded = new Dictionary<SupplyRoute, double> { [new SupplyRoute(source, batches: 1)] = 0.25000001 };
        Require(work.WholeBatches(rounded) == 20, "Ignore float drift just above an exact batch");
        work.Horizon = 17;
        Require(work.WholeBatches(orders) == 5, "One partial batch rounds up once");
        Require(work.WholeBatches(new Dictionary<SupplyRoute, double> { [consumer] = 1 }) == 0,
            "Continuous operations do not invent batches");
        var idle = New(0);
        Route(idle, b, 10, a, 10, 10, station);
        Route(idle, c, 10, a, 12, 10, station);
        Require(idle.Study(a, 80).TrialTarget && Near(idle.Study(a, 80).Demand, 12),
            "A no-demand scenario takes only the best recipe rate per machine");
        var co = New(10);
        var make = Route(co, b, 10, a, 5);
        make.Add(d, 10, true);
        Route(co, d, 10, a, 5);
        co.SupplyRoutes.Add(SupplyRoute.Vent(source, b, 10, 0));
        Require(co.Study(a, 80).Meets && co.Study(a, 80).Excess.Count == 0, "Co-product is consumed exactly once");
        var debug = New(10);
        debug.SupplyRoutes.Add(SupplyRoute.Vent(new FlowSource("dev", "debug", prefabId: "DevGenerator"), a, 20, 0));
        Require(debug.Study(a, 80).NoModel, "Debug sources never prove independence");
        var timer = Stopwatch.StartNew();
        var current = GameRecipes.Read(Clock.GetCycle(), Clock.GetTimeSinceStartOfCycle(), Meter).Worlds.Single(w => w.Id == World);
        timer.Restart();
        int solved = 0;
        foreach (var key in current.Resources.Keys)
        {
            var s = current.Study(key, 80);
            Require(s.Complete || s.NoModel || s.NoDemand || s.TooLarge, $"Undetermined solve for {key.Id}");
            if (s.Complete) solved++;
            if (key.Id is "Oxygen" or "Sulfur" or "Water" or "RefinedCarbon" or "Sand")
                Note($"Study {key.Id}: routes {s.Routes.Count} demand {s.Demand:0.###} supply {s.Output:0.###} assisted {s.Supported:0.###} stocks {s.Runway:0.###} cycle {s.HasCycle} external " +
                    string.Join(", ", s.Imports.Select(p => $"{p.Key.Id}={p.Value:0.###}")));
        }
        Require(solved > 0, "Live reports populate process capacities");
        Note($"Supply studies passed including startup, stock, shared time, imports, co-products and debug exclusion. {solved} solved in {timer.Elapsed.TotalMilliseconds:0.0} ms including logging.");
    }

    private static void CheckAverageWindow()
    {
        const int window = 24;
        int cycle = Clock.GetCycle();
        int slots = CycleMeasurements.SamplesPerCycle;
        var water = new ResourceKey("Water", FlowUnit.Kilograms);
        var dirt = new ResourceKey("Dirt", FlowUnit.Kilograms);
        var device = new Tag("AveragingValidation");
        var waterOutput = new MeasurementKey(World, device, new Tag(water.Id), MeasuredFlow.ConvertedOutput);
        var dirtOutput = new MeasurementKey(World, device, new Tag(dirt.Id), MeasuredFlow.ConvertedOutput);
        var dirtInput = new MeasurementKey(World, device, new Tag(dirt.Id), MeasuredFlow.ConvertedInput);
        var minion = Components.LiveMinionIdentities.WorldItemsEnumerate(World, false).First();
        var crop = GameUtil.KInstantiate(Assets.GetPrefab(new Tag("UrchinPlant")), minion.transform.position,
            Grid.SceneLayer.BuildingFront, null, 0);
        crop.SetActive(true);
        var harvest = new SourceMeasurementKey(new MeasurementKey(World, crop.PrefabID(), new Tag("Urchin"),
            MeasuredFlow.Harvest), crop.GetComponent<KPrefabID>().InstanceID, "");
        double harvestMass = Assets.GetPrefab(harvest.Flow.Material).GetComponent<PrimaryElement>().MassPerUnit;
        try { WithHistory(CheckWindow); }
        finally { UnityEngine.Object.Destroy(crop); }
        Note("Of 25 ended cycles, the window keeps cycles 2–25 and drops cycle 1. Missing and partial readings, 25 inventory endpoints, and the 16-cycle harvest rate passed.");

        void CheckWindow(ResourceBalanceSaveHistory store)
        {
            int firstCycle = cycle - window - 1;
            for (int ordinal = 1; ordinal <= window + 1; ordinal++)
            {
                int day = firstCycle + ordinal - 1;
                var totals = new Dictionary<MeasurementKey, MeasurementTotals>
                {
                    [waterOutput] = Observed(ordinal switch { 1 => 2400, 2 => 24, 25 => 12, _ => 0 }, slots)
                };
                if (ordinal != 18)
                {
                    totals.Add(dirtOutput, Observed(ordinal == 2 ? 22 : ordinal == 17 ? 2200 : 0, ordinal == 17 ? slots - 1 : slots));
                    totals.Add(dirtInput, Observed(ordinal == 25 ? 23 : 0, slots));
                }
                bool gathered = ordinal is 5 or 21;
                totals[harvest.Flow] = Observed(gathered ? harvestMass : 0, slots);
                var sources = new Dictionary<SourceMeasurementKey, MeasurementTotals> { [harvest] = Observed(gathered ? harvestMass : 0, slots) };
                var events = new Dictionary<SourceMeasurementKey, List<HarvestSettlement>>();
                if (gathered)
                    events.Add(harvest, new() { new HarvestSettlement(new SettlementTime(day, 12), harvestMass) });
                store.CompleteCycle(cycle, new CycleTotals(day, slots, true, totals, sources, events,
                    CycleMeasurements.WorldScopeRevision), rewound: false);
            }
            store.StoreInventory(Enumerable.Range(firstCycle, window + 2).Select(day =>
                new NativeInventoryBoundary(day, new() { [World] = new() { [new Tag(water.Id)] = day } }, 0.25f)));

            var meter = new CycleMeasurements();
            try
            {
                meter.Begin(Clock, store);
                Require(meter.RecentCycles.Select(day => day.Cycle).SequenceEqual(Enumerable.Range(firstCycle + 1, window)),
                    "given 25 settled cycles in chronological order, the report keeps 2–25 and drops 1");
                var report = GameRecipes.Read(cycle, Clock.GetTimeSinceStartOfCycle(), meter).Worlds.Single(world => world.Id == World);
                var full = report.Records.Average(water, true);
                Require(full.Samples == window && full.Amount == 1.5 && !full.Reading.Partial && report.Records.Reading(water).Produced.Amount == 12,
                    "both ends of the window contribute, observed zero counts, and the latest settled cycle stays separate");
                Require(report.Records.Average(dirt, true) is { Samples: 22, Amount: 1 } &&
                    report.Records.Average(dirt, false) is { Samples: 23, Amount: 1 } &&
                    report.Records.AverageNet(dirt) is { Samples: 22, Amount: -1d / 22 },
                    "missing and partial observations are excluded, and net uses matching complete directions");
                var period = report.Records.Period(dirt);
                Require(period.Output.Samples == 22 && period.Input.Samples == 22 && period.Conflict &&
                    period.Recorded == 23 && period.Subtotal > 2000,
                    "A partial production day reverses the raw subtotal. Both paired columns keep the same denominator.");
                Require(MeasureFabrication.OutputChannel("DirtyWater") == MeasuredFlow.ConvertedOutput &&
                    MeasureFabrication.OutputChannel("Dirt") == MeasuredFlow.FabricatedOutput,
                    "Fabrication coverage uses the same units as liquid and solid settlement");
                Require(meter.InventoryHistory.Select(boundary => boundary.Cycle).SequenceEqual(Enumerable.Range(cycle - window, window + 1)) &&
                    report.Records.NativeInventory.Value.Read(water, cycle - window).Change == 1,
                    "25 stored inventory endpoints cover all 24 days, with the oldest pair available to the report");
                Require(report.Records.NativeInventory.Value.LatestTrend(water) is { Cycles: window, PerCycle: 1 } &&
                    report.Records.NativeInventory.Value.LatestTrend(ResourceKey.Electricity) == null,
                    "stock trends use consecutive measured boundaries and never invent a power inventory");
                var gapped = GameRecipes.ValidationInventory(World, new[] {
                    new NativeInventoryBoundary(cycle - 5, new() { [World] = new() { [new Tag("Water")] = 10 } }, 0),
                    new NativeInventoryBoundary(cycle - 3, new() { [World] = new() { [new Tag("Water")] = 500 } }, null),
                    new NativeInventoryBoundary(cycle - 2, new() { [World] = new() { [new Tag("Water")] = 20 } }, 0),
                    new NativeInventoryBoundary(cycle - 1, new() { [World] = new() { [new Tag("Water")] = 20 } }, 0)
                });
                Require(gapped.LatestTrend(water) is { Cycles: 1, PerCycle: 0 } measuredStock &&
                    measuredStock.FirstCycle == cycle - 2, "equal measured endpoints are zero; gaps and legacy cache endpoints cannot extend the trend");
                var history = GameRecipes.ValidationHistory(World, meter.SourceHistory().ToArray(), crop);
                var plant = history.Read(new SourceHistoryKey(new ResourceKey("Urchin", FlowUnit.Units), "UrchinPlant", true, harvest.Instance));
                Require(plant.Intervals == 1 && plant.Rate == 1d / 16,
                    $"source history keeps the exact 16-cycle harvest interval (rate {plant.Rate}, intervals {plant.Intervals})");
                var key = new ResourceKey("Urchin", FlowUnit.Units);
                Require(report.Records.Average(key, true) is { Samples: window } harvestMean && harvestMean.Amount == 2d / window &&
                    history.LivingHarvests[key] is { Rate: 0.0625, Harvesters: 1, ExpectedHarvesters: 1, Intervals: 1 },
                    "two urchin harvests in 24 cycles yield a window mean of 2/24 and an interval rate of 1/16");
                var missingDay = meter.SourceHistory().Where(day => day.Cycle != firstCycle + 10).ToArray();
                Require(GameRecipes.ValidationHistory(World, missingDay, crop).LivingHarvests[key] is { Rate: null, Intervals: 0 },
                    "a missing day between harvests prevents a stable rate even with both endpoints present");
            }
            finally { meter.End(); }
        }

        static MeasurementTotals Observed(double amount, int count) =>
            new(amount, MeasurementCoverage.FirstSlots(count), null, false, false);
    }

    private static void CheckTheoryZeros()
    {
        var theoryCell = AccessTools.Method(typeof(ResourcePlanningPanel), "TheoryCell");
        var theoryNet = AccessTools.Method(typeof(ResourcePlanningPanel), "TheoryNetCell");
        var tableValue = AccessTools.Method(typeof(ResourcePlanningPanel), "TableValue");
        var classify = AccessTools.Method(typeof(ResourcePlanningPanel), "ClassifyBalance");
        var source = new FlowSource("Test", "Test");
        var row = new ResourceRow();
        Require(row.TheoryProduced == null && row.TheoryConsumed == null && row.TheoryNet == null,
            "no recognized current model leaves theory undetermined");
        row.HasFabricatorRecipe = true;
        Require(row.TheoryProduced == 0 && row.TheoryConsumed == 0 && row.TheoryNet == 0 && Cell(row, true) == "0",
            "no modeled flow in the current scenario is an explicit zero");

        row.Add(source.WithOption("Test option"), 10, true);
        Require(Cell(row, true) == "—" && Cell(row, false) == "0" && (string)theoryNet.Invoke(null, new object[] { row }) == "—",
            "quantified alternatives distinguish the affected zero and leave the opposing direction unchanged");

        row.AddUnquantified(source, false);
        Require(Cell(row, false) == "—" && row.TheoryNet == null && (string)theoryNet.Invoke(null, new object[] { row }) == "—",
            "a missing input formula cannot look like a known zero or a balanced net");
        row.Add(source, 2, false);
        Require(row.TheoryConsumed == 2 && row.TheoryNet == null && Cell(row, false) == "2*",
            "the known subtotal remains visible when another source is missing its formula");

        string tiny = (string)tableValue.Invoke(null, new object[] { (double?)0.0002614786, false });
        string smaller = (string)tableValue.Invoke(null, new object[] { (double?)-4.1e-8, true });
        Require(double.Parse(tiny) > 0 && double.Parse(smaller) < 0,
            "small actual and theoretical values preserve their sign and cannot round to zero in the table");
        Require(classify.Invoke(null, new object[] { (double?)0.0002614786 }).ToString() == "Surplus" &&
            classify.Invoke(null, new object[] { (double?)-4.1e-8 }).ToString() == "Deficit",
            "tiny nonzero net values enter the same surplus and deficit filters as larger net values");
        var balanced = new ResourceRow();
        balanced.Add(source, 70, true);
        balanced.Add(source, 70.00000029802322, false);
        Require(balanced.TheoryNet == 0 && classify.Invoke(null, new object[] { balanced.TheoryNet }).ToString() == "Balanced" &&
            new MeasuredQuantity(70, false).NetOf(new MeasuredQuantity(70.00000029802322, false)).Amount == 0 &&
            new MeasuredQuantity(0, false).NetOf(new MeasuredQuantity(4.1e-8, false)).Amount == -4.1e-8,
            "relative rounding noise cancels with both directions present while a small one-sided deficit still counts");
        var world = new WorldReport(World, "Test");
        var food = new ResourceKey("TestFood", FlowUnit.Kilocalories);
        world.Add(food, source, 100);
        world.Add(food, source.WithOption("One menu option"), 1000, rollupFoodEnergy: false);
        Require(world.Resources[food].HasAlternative(false) && world.Resources[ResourceKey.FoodEnergy].TheoryConsumed == 100 &&
            !world.Resources[ResourceKey.FoodEnergy].HasAlternative(false),
            "choosing another dish cannot repeat the colony's already accounted calorie requirement");
        Note("Theory distinguishes numeric zero, quantified alternatives, missing formulas, partial subtotals, and tiny nonzero values.");

        string Cell(ResourceRow value, bool output) => (string)theoryCell.Invoke(null, new object[] { value, output });
    }

    private static void CheckDiningScopes()
    {
        var materials = MeasureDiningGarnish.Materials().ToHashSet();
        var tables = Assets.BuildingDefs.Select(definition => definition?.BuildingComplete)
            .Where(table => table != null && table.HasTag(RoomConstraints.ConstraintTags.DiningTableType) &&
                table.TryGetComponent<Storage>(out _)).ToArray();
        Require(materials.Count > 0 && tables.Length > 0, "native dining prefabs and garnish catalog are available");
        foreach (var prefab in tables)
        {
            var building = prefab.GetComponent<BuildingComplete>();
            var measured = StorageWork.BuildingScopes(building).Where(scope => scope.Flow == MeasuredFlow.WorkInput && scope.Available)
                .Select(scope => scope.Material);
            Require(materials.IsSubsetOf(measured), $"{prefab.PrefabID()} observes the native garnish catalog");
        }
        Note($"Garnish input scope registered on {tables.Length} native dining table prefabs.");
    }

    private static void CheckFlowSerialization()
    {
        const int cycle = 10;
        var window = new MeasurementWindow(cycle);
        // Frozen wire IDs and accounting directions from the pre-refactor saves. Do not infer the oracle from the mapper.
        var legacy = new[] {
            MeasuredFlow.Generated, MeasuredFlow.Consumed, MeasuredFlow.ConvertedOutput, MeasuredFlow.ConvertedInput, MeasuredFlow.RanchEgg,
            MeasuredFlow.Breathed, MeasuredFlow.FeederMeal, MeasuredFlow.CritterDrop, MeasuredFlow.GeyserOutput, MeasuredFlow.Harvest,
            MeasuredFlow.FabricatedInput, MeasuredFlow.FabricatedOutput, MeasuredFlow.ConverterInputCounter, MeasuredFlow.CrewMeal, MeasuredFlow.CritterSolidMeal,
            MeasuredFlow.GridDelivery, MeasuredFlow.PowerLoss, MeasuredFlow.WorkInput, MeasuredFlow.WorkOutput, MeasuredFlow.SpoilageInput,
            MeasuredFlow.SpoilageOutput, MeasuredFlow.PlantGrowthInput, MeasuredFlow.PlantGrowthOutput, MeasuredFlow.ExhaustOutput, MeasuredFlow.SublimationInput,
            MeasuredFlow.SublimationOutput, MeasuredFlow.CritterFluidMeal, MeasuredFlow.FuelInput, MeasuredFlow.FuelInputCounter, MeasuredFlow.PipeDiscard,
            MeasuredFlow.PumpedIntoPipe, MeasuredFlow.TransformedInput, MeasuredFlow.TransformedOutput,
        };
        var map = GameRecipes.MeasurementMapper();
        for (int code = 0; code < legacy.Length; code++)
        {
            var saved = new ResourceBalanceSaveHistory.SavedFlow { World = World, Prefab = "ValidationSource", Flow = code };
            bool power = code is 0 or 1 or 15 or 16;
            Require(saved.TryReadKey(out _) == power, "Material requirement for " + code);
            if (!power) saved.Material = "Water";
            Require(saved.TryReadKey(out var key) && key.Flow == legacy[code], "Legacy flow ID " + code);
            var (resource, scale, output) = map(key);
            if (code is 12 or 28 or 30)
                Require(scale == 0 && string.IsNullOrEmpty(resource.Id), "Counters and transfers stay outside totals");
            else
            {
                var expected = power ? ResourceKey.Electricity :
                    new ResourceKey("Water", code is 21 or 22 ? FlowUnit.PlantGrowth : FlowUnit.Kilograms);
                Require(resource == expected && scale == 1 && output == (code is 0 or 2 or 4 or 7 or 8 or 9 or 11 or 18 or 20 or 22 or 23 or 25 or 32),
                    "Resource and direction for legacy ID " + code);
            }
            saved.ConfiguredMaterial = "Water";
            Require(saved.TryReadKey(out _) == (code is 3 or 27), "Configured input contract for " + code);
        }
        Note("33 historical flow IDs, directions, transfer exclusions and input requirements passed.");
        var flows = Enum.GetValues(typeof(MeasuredFlow)).Cast<MeasuredFlow>();
        var keys = flows.Select(flow => new SourceMeasurementKey(new MeasurementKey(World, new Tag("ValidationSource"),
            MeasurementRule.For(flow).NeedsMaterial ? SimHashes.Water.CreateTag() : default, flow,
            flow is MeasuredFlow.ConvertedInput or MeasuredFlow.FuelInput ? SimHashes.Water.CreateTag() : default),
            TestInstance, "")).ToArray();
        window.ObserveSlot(0);
        foreach (var key in keys)
        {
            window.Observe(key, 0);
            window.Record(key, 0, 1, 0.5f, false);
        }
        WithHistory(store =>
        {
            store.CompleteCycle(cycle + 1, new CycleTotals(window), rewound: false);
            var restored = store.Read(cycle + 1).Single();
            Require(restored.Observations.Count == keys.Length && restored.Sources.Count == keys.Length &&
                keys.All(key => restored.Observations[key.Flow].Amount == 1 && restored.Sources[key].Amount == 1),
                "all defined measurement flows survive the same native save reader");
        });
        Require(!new ResourceBalanceSaveHistory.SavedFlow { World = World, Prefab = "ValidationSource", Flow = int.MaxValue }
            .TryReadKey(out _), "the save reader still rejects undefined flow codes");
        Note($"All {keys.Length} defined flow codes round-trip through aggregate and per-instance save data.");
    }

    private static void CheckCoverage()
    {
        var bytes = MeasurementCoverage.FirstSlots(CycleMeasurements.SamplesPerCycle).Pack();
        var settled = MeasurementCoverage.FromBytes(bytes);
        Require(ReferenceEquals(settled, MeasurementCoverage.FromBytes(bytes)), "Full masks share settled storage");
        bytes[0] &= 0xfe;
        var oneMissing = MeasurementCoverage.FromBytes(bytes);
        var writable = settled.Copy();
        writable.Require(oneMissing, 0, CycleMeasurements.SamplesPerCycle);
        Require(!writable.IsObserved(0) && writable.SameAs(oneMissing) && settled.IsObserved(0) &&
            oneMissing.Slots == CycleMeasurements.SamplesPerCycle - 1, "One missing slot survives without corrupting complete days");
        bool blocked = false;
        try { settled.Set(0, false); }
        catch (InvalidOperationException) { blocked = true; }
        Require(blocked && settled.IsObserved(0), "Immutable shared coverage");
        var a = new SourceMeasurementKey(new MeasurementKey(World, new Tag("WaterPurifier"), new Tag("Water"),
            MeasuredFlow.ConvertedOutput), 10001, "");
        var b = new SourceMeasurementKey(a.Flow, 10002, "");
        var key = new ResourceKey("Water", FlowUnit.Kilograms);
        var partial = new MeasurementWindow(1);
        for (int slot = 0; slot < CycleMeasurements.SamplesPerCycle; slot++)
        {
            partial.ObserveSlot(slot);
            partial.Observe(a, slot);
            if (slot >= 100)
                partial.Observe(b, slot);
        }
        partial.Record(a, 50, 50, 150, false);
        partial.Record(b, 150, 100, 450, false);
        var day = new CycleTotals(partial);
        CheckDay(day, 150, true, 0);
        Require(day.Observations[a.Flow].Slots == 100 && day.Observations[a.Flow].CoveredAmount == 100,
            "complete group coverage is the overlap of applicable instances");

        partial.SetPresence(b.Instance, 100, true);
        CheckDay(new CycleTotals(partial), 150, false, 1);
        partial.RejectSlot(160);
        partial.ObserveSlot(160);
        CheckDay(new CycleTotals(partial), 150, true, 0);
        Require(!partial.Coverage.IsObserved(160), "a rejected slot stays rejected after sampling");

        var replacement = new MeasurementWindow(2);
        replacement.SetPresence(a.Instance, 99, false);
        replacement.SetPresence(b.Instance, 100, true);
        for (int slot = 0; slot < CycleMeasurements.SamplesPerCycle; slot++)
        {
            replacement.ObserveSlot(slot);
            replacement.Observe(slot < 100 ? a : b, slot);
        }
        CheckDay(new CycleTotals(replacement), 0, false, 1);

        var missing = new SourceMeasurementKey(new MeasurementKey(World, new Tag("UnobservedWaterSource"),
            new Tag("Water"), MeasuredFlow.WorkOutput), 10003, "");
        replacement.Register(missing);
        var declared = new CycleTotals(replacement);
        CheckDay(declared, null, false, 0);
        Require(declared.Observations[missing.Flow].Slots == 0 && declared.Sources[missing].Slots == 0,
            "a contributor without any coverage remains distinguishable from a complete zero");
        WithHistory(store =>
        {
            store.CompleteCycle(3, declared, rewound: false);
            CheckDay(store.Read(3).Single(), null, false, 0);
        });

        var estimate = new MeasurementKey(World, "ValidationVent", "Water", MeasuredFlow.GeyserOutput);
        var exact = new MeasurementKey(World, "ValidationConverter", "Water", MeasuredFlow.ConvertedOutput);
        var debit = new MeasurementKey(World, "ValidationConsumer", "Water", MeasuredFlow.ConvertedInput);
        var full = MeasurementCoverage.FirstSlots(CycleMeasurements.SamplesPerCycle);
        var mixed = new CycleTotals(1, full.Slots, true, new()
        {
            [estimate] = new MeasurementTotals(70, full, null, true, false),
            [exact] = new MeasurementTotals(12, full, null, false, false),
            [debit] = new MeasurementTotals(3, full, null, false, false)
        }, new(), new(), CycleMeasurements.WorldScopeRevision);
        var priorVent = new CycleTotals(0, full.Slots, true, new()
        {
            [estimate] = new MeasurementTotals(35, full, null, true, false)
        }, new(), new(), CycleMeasurements.WorldScopeRevision);
        var mixedReport = GameRecipes.ValidationReport(World, priorVent, mixed);
        Require(mixedReport.Records.Reading(key).Produced is { Amount: 12, Partial: true } &&
            mixedReport.Records.Reading(key).Consumed.Amount == 3 && mixedReport.Records.Reading(key).Net.Amount == null &&
            mixedReport.Records.Average(key, true).Samples == 0 &&
            mixedReport.Records.Evidence(key, 0).EstimatedOutput is { Amount: 35, Partial: false } &&
            mixedReport.Records.Evidence(key, 1).EstimatedOutput is { Amount: 70, Partial: false },
            "two daily vent estimates stay separate from the real output subtotal, paired net and historical mean");
        Require(mixedReport.Records.AverageNet(key).Samples == 0 && mixedReport.Records.Period(key).Output.Samples == 0 &&
            mixedReport.Records.Reading(key).Net.Amount == null,
            "Keep partial readings in details without inventing a net or an average sample");

        var eventOnly = new MeasurementWindow(3);
        for (int slot = 0; slot < CycleMeasurements.SamplesPerCycle; slot++)
            eventOnly.ObserveSlot(slot);
        eventOnly.Record(a, 4, 3, 13.5f, false);
        var eventDay = new CycleTotals(eventOnly);
        Require(eventDay.Observations[a.Flow].Slots == 1, "a single settlement only qualifies its own slot");
        CheckDay(eventDay, 3, true, 0);

        var secondPath = new SourceMeasurementKey(new MeasurementKey(World, a.Flow.Building, a.Flow.Material, MeasuredFlow.WorkOutput),
            a.Instance, "");
        var historyKey = new SourceHistoryKey(key, a.Flow.Building.ToString(), true);
        var disjoint = GameRecipes.ValidationHistory(World, DayWithTwoPaths(disjoint: true)).Read(historyKey);
        Require(!disjoint.Rate.HasValue && disjoint.Last.HasValue, "different observation intervals do not form a pooled rate");
        var shared = GameRecipes.ValidationHistory(World, DayWithTwoPaths(disjoint: false)).Read(historyKey);
        Require(shared.Rate == 200 && shared.Slots == 100, "two paths observed over the same interval have one combined rate");

        var legacy = new ResourceBalanceSaveHistory.SavedCycle
        {
            Cycle = 1,
            ObservedSlots = 200,
            IncludesBreathing = true,
            ScopeRevision = CycleMeasurements.WorldScopeRevision,
            Flows = new() { ResourceBalanceSaveHistory.SavedFlow.FromTotals(a.Flow,
                new MeasurementTotals(150, MeasurementCoverage.FirstSlots(200), null, false, false)) },
            Sources = new() { ResourceBalanceSaveHistory.SavedFlow.FromTotals(b.Flow, day.Sources[b], b) }
        };
        WithHistory(store =>
        {
            var stored = AccessTools.Field(typeof(ResourceBalanceSaveHistory), "cycles");
            stored.SetValue(store, new List<ResourceBalanceSaveHistory.SavedCycle> { legacy });
            var restored = store.Read(2).Single();
            CheckDay(restored, 150, true, 0);
            Require(restored.Observations[a.Flow].UncertainCoverage, "legacy ambiguous observation remains usable as actual only");

            legacy.Sources.Clear();
            restored = store.Read(2).Single();
            CheckDay(restored, 150, false, 1);

            legacy.ScopeRevision = 0;
            CheckDay(store.Read(2).Single(), 150, true, 0);

            legacy.ScopeRevision = 1;
            CheckDay(store.Read(2).Single(), 150, true, 0);
            var unaffected = new MeasurementKey(World, a.Flow.Building, SimHashes.Dirt.CreateTag(), MeasuredFlow.ConvertedOutput);
            legacy.Flows[0] = ResourceBalanceSaveHistory.SavedFlow.FromTotals(unaffected,
                new MeasurementTotals(20, MeasurementCoverage.FirstSlots(200), null, false, false));
            var dirt = new ResourceKey("Dirt", FlowUnit.Kilograms);
            var stable = GameRecipes.ValidationReport(World, store.Read(2).Single());
            Require(stable.Records.Reading(dirt).Produced.Amount == 20 && !stable.Records.Reading(dirt).Produced.Partial &&
                stable.Records.Average(dirt, true).Samples == 1, "unchanged world directions keep compatible saved averages");

            legacy.ScopeRevision = 2;
            var generator = new Tag(DevGeneratorConfig.ID);
            var fullCoverage = MeasurementCoverage.FirstSlots(CycleMeasurements.SamplesPerCycle);
            legacy.Flows.Add(ResourceBalanceSaveHistory.SavedFlow.FromTotals(
                new MeasurementKey(World, generator, default, MeasuredFlow.Generated),
                new MeasurementTotals(120, fullCoverage, null, false, false)));
            legacy.Flows.Add(ResourceBalanceSaveHistory.SavedFlow.FromTotals(
                new MeasurementKey(World, generator, default, MeasuredFlow.PowerLoss),
                new MeasurementTotals(20, fullCoverage, null, false, false)));
            var beforeAllGenerators = GameRecipes.ValidationReport(World, store.Read(2).Single());
            var electricity = beforeAllGenerators.Records.Reading(ResourceKey.Electricity);
            Require(electricity.Produced.Amount == 120 && electricity.Produced.Partial &&
                electricity.Consumed.Amount == 20 && electricity.Consumed.Partial &&
                beforeAllGenerators.Records.Average(ResourceKey.Electricity, true).Samples == 0 &&
                beforeAllGenerators.Records.Average(ResourceKey.Electricity, false).Samples == 0 &&
                beforeAllGenerators.Records.Average(dirt, true).Samples == 1,
                "old power totals remain visible and stay out of averages after generator scope expands");

            legacy.ScopeRevision = 3;
            var seasoning = MeasureDiningGarnish.Materials().First();
            var seasoningKey = GameRecipes.CanonicalResource(new ResourceKey(seasoning.ToString(), FlowUnit.Kilograms));
            legacy.Flows.Add(ResourceBalanceSaveHistory.SavedFlow.FromTotals(
                new MeasurementKey(World, a.Flow.Building, seasoning, MeasuredFlow.WorkInput),
                new MeasurementTotals(1, fullCoverage, null, false, false)));
            var beforeDining = GameRecipes.ValidationReport(World, store.Read(2).Single());
            Require(beforeDining.Records.Reading(seasoningKey).Consumed.Amount > 0 && beforeDining.Records.Reading(seasoningKey).Consumed.Partial &&
                beforeDining.Records.Average(seasoningKey, false).Samples == 0 && beforeDining.Records.Average(ResourceKey.Electricity, true).Samples == 1,
                "adding native dining inputs only disqualifies older averages for the expanded food directions");

            legacy.ScopeRevision = CycleMeasurements.WorldScopeRevision;
            var fuelFamily = new Tag("CombustibleLiquid");
            var ethanol = new ResourceKey("Ethanol", FlowUnit.Kilograms);
            var legacyFuel = new MeasurementKey(World, new Tag("PetroleumGenerator"), fuelFamily, MeasuredFlow.ConvertedInput);
            legacy.Flows.Add(ResourceBalanceSaveHistory.SavedFlow.FromTotals(legacyFuel,
                new MeasurementTotals(200, fullCoverage, null, false, false)));
            legacy.Flows.Add(ResourceBalanceSaveHistory.SavedFlow.FromTotals(
                new MeasurementKey(World, new Tag("ValidationSource"), SimHashes.Ethanol.CreateTag(), MeasuredFlow.WorkInput),
                new MeasurementTotals(10, fullCoverage, null, false, false)));
            var mixedScope = GameRecipes.ValidationReport(World, store.Read(2).Single());
            var family = mixedScope.Records.Reading(new ResourceKey(fuelFamily.ToString(), FlowUnit.Kilograms));
            Require(family.Consumed.Amount == 200 && family.Consumed.Partial && mixedScope.Records.Reading(ethanol).Consumed.Amount == 10 &&
                mixedScope.Records.Reading(ethanol).Consumed.Partial && mixedScope.Records.Average(ethanol, false).Samples == 0 &&
                mixedScope.Records.Average(dirt, true).Samples == 1, "a legacy family total stays visible without creating complete child data");
        });
        Note("Scope coverage, missing scopes, event-only data, shared rate intervals and compatible saved averages passed.");

        CycleTotals DayWithTwoPaths(bool disjoint)
        {
            var window = new MeasurementWindow(4);
            for (int slot = 0; slot < CycleMeasurements.SamplesPerCycle; slot++)
            {
                window.ObserveSlot(slot);
                if (slot < 100)
                    window.Observe(a, slot);
                if ((slot >= 100) == disjoint)
                    window.Observe(secondPath, slot);
            }
            window.Record(a, 50, 40, 151.5f, false);
            int second = disjoint ? 150 : 50;
            window.Record(secondPath, second, 60, second * CycleMeasurements.SampleSpacing + 1.5f, false);
            return new CycleTotals(window);
        }

        void CheckDay(CycleTotals value, double? amount, bool isPartial, int samples)
        {
            var report = GameRecipes.ValidationReport(World, value);
            var reading = report.Records.Reading(key).Produced;
            Require(reading.Amount == amount && reading.Partial == isPartial &&
                report.Records.Average(key, true).Samples == samples, "world actual and mean use the same completeness rule");
        }
    }

    private static void CheckNativeConverter()
    {
        Require(MeasureConversions.Available, "native converter measurement is installed");
        var building = Components.BuildingCompletes.WorldItemsEnumerate(World, false)
            .First(item => item.gameObject.PrefabID() == WaterPurifierConfig.ID);
        var converter = building.GetComponent<ElementConverter>();
        var storage = (Storage)AccessTools.Field(typeof(ElementConverter), "storage").GetValue(converter);
        storage.DropAll(false, false, Vector3.zero, false, null);
        storage.AddLiquid(SimHashes.DirtyWater, 30, 300, byte.MaxValue, 0, false, false);
        var sand = ElementLoader.FindElementByHash(SimHashes.Sand).substance.SpawnResource(
            building.transform.position, 20, 300, byte.MaxValue, 0, false, false);
        storage.Store(sand, false, false, false, false);
        var convert = AccessTools.Method(typeof(ElementConverter), "ConvertMass");
        var before = Masses();
        convert.Invoke(converter, null);
        var control = Difference(before, Masses());
        int slot = (int)(Clock.GetTimeSinceStartOfCycle() / CycleMeasurements.SampleSpacing);
        Meter.CurrentWindow.ObserveSlot(slot);
        Require(control == (5, 1, 5), "native water purifier control batch");
        for (int fault = 1; fault <= 2; fault++)
        {
            before = Masses();
            try
            {
                ConverterFault = fault;
                convert.Invoke(converter, null);
            }
            finally { ConverterFault = 0; }
            Require(Difference(before, Masses()) == control && Meter.CurrentWindow.Rejected.IsObserved(slot),
                "native conversion remains identical on read and recording failure");
        }
        Note("Native purifier consumed 5 kg dirty water and 1 kg sand and produced 5 kg water with both observation failures.");

        (float Dirty, float Sand, float Water) Masses() => (storage.GetMassAvailable(SimHashes.DirtyWater),
            storage.GetMassAvailable(SimHashes.Sand), storage.GetMassAvailable(SimHashes.Water));
        static (float, float, float) Difference((float Dirty, float Sand, float Water) a, (float Dirty, float Sand, float Water) b) =>
            (a.Dirty - b.Dirty, a.Sand - b.Sand, b.Water - a.Water);
    }

    private static void CheckNativeStorageIdentity()
    {
        Require(StorageDebits.Available && MeasureFuel.Available && MeasureFabrication.MeasuresInputs,
            "native storage debits are hooked for generators and fabricators");
        var purifier = Components.BuildingCompletes.WorldItemsEnumerate(World, false)
            .First(item => item.gameObject.PrefabID() == WaterPurifierConfig.ID);
        var storage = purifier.GetComponent<Storage>();
        storage.DropAll(false, false, Vector3.zero, false, null);
        var ethanol = storage.AddLiquid(SimHashes.Ethanol, 0.125f, 300, byte.MaxValue, 0, false, false);
        var oil = storage.AddLiquid(SimHashes.Petroleum, 1, 300, byte.MaxValue, 0, false, false);
        var water = storage.AddLiquid(SimHashes.Water, 1, 300, byte.MaxValue, 0, false, false);
        var fuelTag = new Tag("CombustibleLiquid");
        var values = StorageDebits.Consume(storage, fuelTag, 0.5f, out float total, out _, out _);
        Require(total == 0.5f && ethanol.Units == 0 && oil.Units == 0.625f && water.Units == 1 &&
            values.SequenceEqual(new[] { (SimHashes.Ethanol.CreateTag(), 0.125), (SimHashes.Petroleum.CreateTag(), 0.375) }),
            "one native mixed fuel debit records both real stacks and leaves non-members alone");

        bool reentered = false;
        storage.OnStorageChange += ConsumeAgain;
        try
        {
            var outer = StorageDebits.Consume(storage, fuelTag, 0.125f, out float outerTotal, out _, out _);
            Require(reentered && outerTotal == 0.125f && oil.Units == 0.25f &&
                outer.SequenceEqual(new[] { (SimHashes.Petroleum.CreateTag(), 0.125) }),
                "native reentrant storage consumption is left to its own caller");
        }
        finally { storage.OnStorageChange -= ConsumeAgain; }

        var standard = new Tag(BasicPlantFoodConfig.ID);
        var compost = Assets.GetPrefab(standard).GetComponent<Compostable>().compostPrefab.PrefabID();
        Require(compost != standard && PlannerSession.Catalog.Names.ContainsKey(new ResourceKey(standard.ToString(), FlowUnit.Kilocalories)),
            "the native compostable prefab points to a playable original");
        var key = new ResourceKey(standard.ToString(), FlowUnit.Kilocalories);
        var alias = new ResourceKey(compost.ToString(), FlowUnit.Kilocalories);
        Require(GameRecipes.CanonicalResource(new ResourceKey(standard.ToString().ToLowerInvariant(), FlowUnit.Kilograms)) == key &&
            GameRecipes.CanonicalResource(alias) == key && !PlannerSession.Catalog.Names.ContainsKey(alias),
            "normal, alternate casing and marked-for-compost stock all resolve to one resource row");
        var window = new MeasurementWindow(Clock.GetCycle());
        window.ObserveSlot(0);
        var prefab = new Tag(CompostConfig.ID);
        var counter = new SourceMeasurementKey(new MeasurementKey(World, prefab, GameTags.Compostable,
            MeasuredFlow.ConverterInputCounter), TestInstance, "");
        var debit = new SourceMeasurementKey(new MeasurementKey(World, prefab, compost,
            MeasuredFlow.ConvertedInput, GameTags.Compostable), TestInstance, "");
        window.Observe(counter, 0);
        window.Record(counter, 0, 2, 0.5f, false);
        window.Record(debit, 0, 2, 0.5f, false);
        var report = GameRecipes.ValidationReport(World, new CycleTotals(window));
        Require(report.Records.Reading(key).Consumed.Amount > 0 && !report.Records.Reading(alias).Consumed.Amount.HasValue &&
            report.Records.Reading(ResourceKey.FoodEnergy).Consumed.Amount == report.Records.Reading(key).Consumed.Amount &&
            report.Records.InputAudits.Single(audit => audit.Instance == TestInstance).Debited == 2,
            "the marked item is debited once under the original food and its two kilos stay in the native audit");

        VerifyAlternatives(new Tag("BuildingWood"), MeasuredFlow.FuelInput, new[] { "WoodLog", "PalmWood", "FabricatedWood" });
        VerifyAlternatives(new Tag("PlastifiableLiquid"), MeasuredFlow.ConvertedInput, new[] { "Petroleum", "NaturalResin", "SugarWater" });
        VerifyAlternatives(GameTags.Compostable, MeasuredFlow.ConvertedInput, new[] { key.Id });
        Note("Mixed fuel: native 0.5 kg = 0.125 ethanol + 0.375 petroleum. Nested native debits stay separate.");
        Note("Compost forms share a resource key and a single food-energy settlement. Unstocked wood, plastic and compost recipes keep one shared amount.");

        void ConsumeAgain(GameObject _)
        {
            if (reentered)
                return;
            reentered = true;
            storage.ConsumeIgnoringDisease(fuelTag, 0.25f);
        }

        static void VerifyAlternatives(Tag group, MeasuredFlow flow, string[] children)
        {
            var readerType = AccessTools.Inner(typeof(GameRecipes), "RecipeReader");
            var reader = Activator.CreateInstance(readerType, nonPublic: true);
            var report = new WorldReport(World, "Unstocked validation");
            AccessTools.Method(readerType, "AddConfiguredInput").Invoke(reader, new object[]
            {
                report, new FlowSource("Validation", "Validation"), null, group, 60d, flow, false
            });
            var shared = new ResourceKey(group.ToString(), FlowUnit.Kilograms);
            Require(report.Resources[shared].TheoryConsumed == 60 && !report.Resources.ContainsKey(ResourceKey.FoodEnergy) &&
                children.All(id => report.Resources.Any(entry => entry.Key.Id == id && entry.Value.TheoryConsumed == 0 &&
                    entry.Value.HasOptions)), "eligible materials share one known recipe budget for " + group);
        }
    }

    private static void CheckReportAndQueue()
    {
        var station = Components.BuildingCompletes.WorldItemsEnumerate(World, false)
            .Where(building => building.gameObject.PrefabID() == RockCrusherConfig.ID)
            .Select(building => building.GetComponent<ComplexFabricator>())
            .First(machine => machine != null && machine.CurrentWorkingOrder == null);
        var recipes = station.GetRecipes();
        var ore = new Tag("IronOre");
        var iron = recipes.First(recipe => recipe.ingredients.Any(input => input.material == ore));
        foreach (var recipe in recipes)
            station.SetRecipeQueueCount(recipe, 0);
        station.SetRecipeQueueCount(iron, 2);
        AdvanceTo(37.5f);
        var early = ReadWorld();
        var caviar = new ResourceKey(CaviarConfig.ID, FlowUnit.Kilograms);
        Require(early.Records.Reading(caviar).Produced.Amount == 1, "old save caviar settlement and resource unit are retained");
        var key = new ResourceKey("IronOre", FlowUnit.Kilograms);
        Require(early.FabricatorWork[station.gameObject].FiniteOrders[iron].Completed == 2 && Ore(early) == 200,
            "early finite queue produces two batches and corresponding inputs");

        // On U60 an in-progress batch remains in the count, and a prepared repeat can be the next order.
        var repeat = recipes.First(recipe => recipe != iron && Math.Abs(recipe.time - iron.time) < 0.001);
        station.SetRecipeQueueCount(repeat, ComplexFabricator.QUEUE_INFINITE);
        var currentIndex = AccessTools.Field(typeof(ComplexFabricator), "workingOrderIdx");
        var nextIndex = AccessTools.Field(typeof(ComplexFabricator), "nextOrderIdx");
        var workable = AccessTools.Field(typeof(ComplexFabricator), "nextOrderIsWorkable");
        var progress = AccessTools.Field(typeof(ComplexFabricator), "orderProgress");
        var fields = new[] { currentIndex, nextIndex, workable, progress };
        var original = fields.Select(field => field.GetValue(station)).ToArray();
        try
        {
            currentIndex.SetValue(station, Array.IndexOf(recipes, iron));
            nextIndex.SetValue(station, Array.IndexOf(recipes, repeat));
            workable.SetValue(station, true);
            progress.SetValue(station, 0.75f);
            float budget = iron.time * 0.25f + repeat.time + iron.time - 1;
            var mixed = FabricatorOrderProjection.Read(station, recipes, 1, 600 - budget)[iron];
            Require(mixed.Outstanding == 2 && mixed.Completed == 1 && mixed.Seconds == iron.time * 1.25 - 1,
                "in-progress batch and prepared repeat share the native rotation budget");
        }
        finally
        {
            for (int index = 0; index < fields.Length; index++)
                fields[index].SetValue(station, original[index]);
        }
        station.SetRecipeQueueCount(repeat, 0);

        ResourcePlanningPanel.OpenForValidation();
        var panel = UnityEngine.Object.FindObjectsByType<ResourcePlanningPanel>(FindObjectsInactive.Exclude,
            FindObjectsSortMode.None).First();
        panel.VerifyRefresh(World);
        panel.VerifyIndexedGraph(World);
        AdvanceTo(599);
        var late = ReadWorld();
        var projected = late.FabricatorWork[station.gameObject].FiniteOrders[iron];
        Require(projected.Outstanding == 2 && projected.Completed == 0 && Ore(late) == 0,
            "late finite orders keep their backlog and do not contribute uncompleted resource flows");
        PlannerSession.Refresh();
        panel.VerifyFiniteDetails(key, station.gameObject, iron, projected.Description);
        Note("Native finite queue: 200 kg and 2 completions early, 0 kg and 0 completions with the same two orders at 599 seconds.");

        double Ore(WorldReport report) => report.Resources[key].Sources
            .Where(entry => entry.Key.Entity == station.gameObject && (entry.Key.Basis & PlanBasis.Queue) != 0)
            .Sum(entry => entry.Value.Consumed);
    }

    private static void CheckStockBook()
    {
        var key = new ResourceKey("Dirt", FlowUnit.Kilograms);
        var oxygen = new ResourceKey("Oxygen", FlowUnit.Kilograms);
        var w = new WorldReport(World, "Validation") { AmbientGasStock = new() { [oxygen] = 72 } };
        WithHistory(store =>
        {
            NativeInventoryBoundary Sample(int cycle, float stock, float air, double charge) =>
                new(cycle, new() { [World] = new() { ["Dirt"] = stock } }, 0.01f,
                    new() { [World] = new() { ["Oxygen"] = 90 - air } },
                    field: new() { [World] = new() { ["Oxygen"] = air } }, storedPower: new() { [World] = charge });
            store.StoreInventory(new[] { Sample(5, 100, 40, 5), Sample(6, 99, 50, 4),
                Sample(8, 470, 84, 120), Sample(9, 150, 72, 130), Sample(10, 150, 72, 130) });
            var history = store.ReadInventory(10).ToArray();
            w.Records.NativeInventory = new(() => GameRecipes.ValidationInventory(World, history));
            var stocks = new StockBook(w, 10, history);
            Require(stocks.Read(key) is { Cycles: 2, Change: 0, Mean: -160 }, "No interpolation across missing day");
            Require(stocks.Read(oxygen) is { Change: 0, Mean: -6, Now: 72, PipeChange: 0 } &&
                stocks.Read(ResourceKey.Electricity) is { Change: 0, Mean: 5 }, "Cell mass and battery readings survive persistence");
            var earlier = new StockBook(w, 9, history);
            Require(earlier.Read(key).Change == -320 && earlier.Read(oxygen) is { Change: -12, PipeChange: 12 },
                "Moving to pipes does not imply consumption");
            Require(new StockBook(w, 8, history).Read(oxygen).Change == null &&
                new StockBook(w, 8, history).Read(key).Mean == null, "Missing endpoint does not fall back to older decline");
        });
        Note("Stock changes, equal endpoints, gaps, tile mass, pipes and batteries passed.");
    }

    private static void CheckPipeInventory()
    {
        var world = ClusterManager.Instance.activeWorld;
        var game = Game.Instance;
        var connected = Components.BuildingCompletes.WorldItemsEnumerate(World, false)
            .SelectMany(building => building.GetComponents<ConduitConsumer>())
            .Select(PipeRoutes.Inlet).First(port => port.HasValue).Value;
        var flow = PipeRoutes.Flow(connected.Type);
        var element = connected.Type == ConduitType.Gas ? SimHashes.Methane : SimHashes.Water;
        var material = element.CreateTag();
        var original = flow.GetContents(connected.Cell);
        try
        {
            flow.RemoveElement(connected.Cell, 100);
            var before = NativeInventoryBoundary.PipeStock(world, game.gasConduitFlow, game.liquidConduitFlow);
            float inserted = flow.AddElement(connected.Cell, element, 0.375f, 300, byte.MaxValue, 0);
            var after = NativeInventoryBoundary.PipeStock(world, game.gasConduitFlow, game.liquidConduitFlow);
            Require(inserted == 0.375f && Math.Abs(after.GetValueOrDefault(material) - before.GetValueOrDefault(material) - inserted) < 0.001,
                "real pipe inventory includes the native packet once");

            var raw = new Dictionary<int, Dictionary<Tag, float>> { [World] = new() };
            var current = Clock.GetCycle();
            WithHistory(store =>
            {
                store.StoreInventory(new[]
                {
                    new NativeInventoryBoundary(current - 2, raw, 0),
                    new NativeInventoryBoundary(current - 1, raw, 0, new() { [World] = before }),
                    new NativeInventoryBoundary(current, raw, 0, new() { [World] = after })
                });
                var restored = GameRecipes.ValidationInventory(World, store.ReadInventory(current));
                var key = new ResourceKey(material.ToString(), FlowUnit.Kilograms);
                Require(!restored.Read(key, current - 2).PipeOpening.HasValue &&
                    Math.Abs(restored.Read(key, current - 1).PipeChange.GetValueOrDefault() - inserted) < 0.001,
                    "legacy pipe endpoints are missing and new endpoints retain the native change");
            });
        }
        finally
        {
            flow.SetContents(connected.Cell, original);
        }
        Note("Native pipe stock and its saved endpoints count the same 0.375 kg packet, with legacy absence kept distinct from zero.");
    }

    private static void CheckStoredHistory()
    {
        int now = Clock.GetCycle();
        var days = Meter.SourceHistory().Where(day => day.Cycle < now).ToArray();
        Require(days.Length > 1 && days.Length <= CycleMeasurements.HistoryCycles, "restored retained history");
        WithHistory(store =>
        {
            foreach (var day in days)
                store.CompleteCycle(day.Cycle + 1, day, false);
            var field = AccessTools.Field(typeof(ResourceBalanceSaveHistory), "cycles");
            var list = (List<ResourceBalanceSaveHistory.SavedCycle>)field.GetValue(store);
            var retained = list[^2];
            var timer = new Stopwatch();
            var times = new double[5];
            var counts = new long[5];
            var method = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread");
            var allocated = method == null ? null : (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), method);
            for (int index = 0; index < times.Length; index++)
            {
                long start = allocated?.Invoke() ?? 0;
                timer.Restart();
                store.CompleteCycle(now, days[^1], false);
                timer.Stop();
                counts[index] = (allocated?.Invoke() ?? 0) - start;
                times[index] = timer.Elapsed.TotalMilliseconds;
            }
            Array.Sort(times);
            Array.Sort(counts);
            Require(list.Count == days.Length && list[^2] == retained, "settling or retrying only replaces the new day");
            Note(FormattableString.Invariant($"One-day packing in an existing {days.Length}-day history, median {times[2]:F2} ms, {counts[2]} bytes."));
            store.CompleteCycle(now + CycleMeasurements.HistoryCycles, null, false);
            Require(list.Count == 0, "jump expires both old and tied window entries");
            store.CompleteCycle(now, days[^1], false);
            store.CompleteCycle(now - 1, null, true);
            Require(list.Count == 0, "rewind clears serialized history");
        });
    }

    private static void CheckSteamBalance()
    {
        int cycle = Clock.GetCycle() - 1;
        var window = new MeasurementWindow(cycle);
        for (int slot = 0; slot < CycleMeasurements.SamplesPerCycle; slot++)
            window.ObserveSlot(slot);
        var day = new CycleTotals(window);
        var report = new WorldHistory(World);
        var raw = new Dictionary<int, Dictionary<Tag, float>> { [World] = new() };
        WithHistory(store =>
        {
            store.StoreInventory(new[]
            {
                new NativeInventoryBoundary(cycle - 1, raw, 0),
                new NativeInventoryBoundary(cycle, raw, 0, steam: new() { [World] = 1200 }),
                new NativeInventoryBoundary(cycle + 1, raw, 0, steam: new() { [World] = 1150 })
            });
            SteamBalance.ReadInventory(report, store.ReadInventory(cycle + 1));
        });
        Require(SteamBalance.Inventory(report, cycle - 1) == null && SteamBalance.Inventory(report, cycle) == (1200, 1150),
            "steam inventory round-trips with the older unavailable endpoint still missing");
        Require(SteamBalance.Estimate(report, day, Reading(100), Reading(350)) == 200,
            "steam environment gain complements actual turbine and known production without double counting");
        Require(SteamBalance.Estimate(report, day, null, Reading(50)) == 0 &&
            SteamBalance.Estimate(report, day, Reading(100, 199), Reading(350)) == null,
            "known condensation alone and incomplete observations do not invent an environmental supply");
        Note("Steam inventories distinguish missing boundaries, net environmental supply and tracked transformations.");

        static DailyMeasurement Reading(double amount, int slots = CycleMeasurements.SamplesPerCycle)
        {
            var reading = new DailyMeasurement();
            reading.Add(new MeasurementTotals(amount, MeasurementCoverage.FirstSlots(slots), null, false, false), 1);
            return reading;
        }
    }

    private static void CheckTemperatureCooking()
    {
        int cell = Grid.PosToCell(Components.LiveMinionIdentities.WorldItemsEnumerate(World, false).First());
        var raw = GameUtil.KInstantiate(Assets.GetPrefab(FoodTransformation.RawEgg), Grid.CellToPosCCC(cell, Grid.SceneLayer.Ore),
            Grid.SceneLayer.Ore, null, 0);
        raw.SetActive(true);
        var identity = raw.GetComponent<KPrefabID>().InstanceID;
        var material = raw.GetComponent<PrimaryElement>();
        material.Temperature = 350;
        material.Mass = 0.75f;
        raw.GetComponent<TemperatureCookable>().Sim1000ms(1);
        var rows = Meter.CurrentWindow.Sources.Where(entry => entry.Key.Instance == identity).ToArray();
        Require(rows.Any(entry => entry.Key.Flow.Flow == MeasuredFlow.TransformedInput &&
                entry.Key.Flow.Material == FoodTransformation.RawEgg && entry.Value.Total == 0.75) &&
            rows.Any(entry => entry.Key.Flow.Flow == MeasuredFlow.TransformedOutput &&
                entry.Key.Flow.Material == new Tag("CookedEgg") && entry.Value.Total == 0.75),
            "native temperature conversion debits 0.75 raw egg and credits 0.75 cooked egg once");
        Note("The native temperature cook method settles both original and transformed units.");
    }

    private static void CheckSpawnAndHarvest()
    {
        int slot = (int)(Clock.GetTimeSinceStartOfCycle() / CycleMeasurements.SampleSpacing);
        var minion = Components.LiveMinionIdentities.WorldItemsEnumerate(World, false).First();
        var plant = GameUtil.KInstantiate(Assets.GetPrefab(new Tag(BasicSingleHarvestPlantConfig.ID)), minion.transform.position,
            Grid.SceneLayer.BuildingFront, null, 0);
        plant.SetActive(true);
        var identity = plant.GetComponent<KPrefabID>();
        // Unity schedules Start after this update. Execute its normal, idempotent spawn step within the controlled slot.
        identity.Spawn();
        int id = identity.InstanceID;
        var window = Meter.CurrentWindow;
        Require(id >= 0 && window.Lifetimes.TryGetValue(id, out var lifetime) && lifetime.FirstSlot == slot,
            $"Klei prefab spawn records its lifetime. ID {id}, tag {identity.PrefabTag}, plant tag {identity.HasTag(GameTags.Plant)}, spawned {identity.isSpawned}.");
        var crop = plant.GetComponent<Crop>();
        var mealLice = new Tag(BasicPlantFoodConfig.ID);
        GameObject result;
        try
        {
            HarvestFault = true;
            result = crop.SpawnAndGetSomeFruit(mealLice, 2);
        }
        finally { HarvestFault = false; }
        Require(result != null && result.GetComponent<PrimaryElement>().Units == 2 && window.Rejected.IsObserved(slot),
            "harvest produces its native output despite a recording exception");
        Note("Native crop spawn registered its real instance lifetime. Native harvest produced two items despite a measurement fault.");
    }

    private static void WriteCheckpoint()
    {
        var window = Meter.CurrentWindow;
        int slot = (int)(Clock.GetTimeSinceStartOfCycle() / CycleMeasurements.SampleSpacing);
        var source = new SourceMeasurementKey(CheckpointKey, TestInstance, "validation");
        window.SetPresence(TestInstance, slot, true);
        window.Observe(source, slot);
        window.Record(source, slot, 8, Clock.GetTimeSinceStartOfCycle(), false);
        float untilNext = (float)PlanningMath.SecondsPerCycle - Clock.GetTimeSinceStartOfCycle() + 0.25f;
        AddTime(untilNext);
        window = Meter.CurrentWindow;
        window.RejectSlot(1);
        window.SetPresence(TestInstance, 1, false);
        var advicePrefs = SaveGame.Instance.GetComponent<ResourceBalanceSaveHistory>().View;
        advicePrefs.HideAdvice = true;
        advicePrefs.AdviceDeferredUntil = new() { [World + 1] = Clock.GetCycle() + 1 };
        advicePrefs.TrackedByWorld = new()
        {
            [World] = "",
            [World + 1] = "0:Water"
        };
        File.WriteAllText(Path.Combine(RunDirectory, "cycle.txt"), Clock.GetCycle().ToString());
        var site = Components.BuildingCompletes.WorldItemsEnumerate(World, false).First(Meter.Operations.Accepts);
        var id = OperationsMeter.Id(site);
        Meter.Operations.Start(World, new[] { site }, 0, 1, 0, false);
        Meter.Operations.Record(new SourceMeasurementKey(new MeasurementKey(World, site.PrefabID(),
            "DirtyWater", MeasuredFlow.ConvertedOutput), id, "trial"), 90);
        Meter.Operations.CompleteBatch(id);
        Require(!Meter.Operations.Running && Meter.Operations.Log.Current.Batches == 1, "Batch stop");
        Meter.Operations.Log.Baseline = Meter.Operations.Log.Current;
        Meter.Operations.Log.Baseline.Minimum["HistoryProbe"] = 2.75;
        Meter.Operations.Start(World, new[] { site }, 0, 5, 0, false);
        Meter.Operations.CompleteBatch(id);
        var fields = (Queue<NativeInventoryBoundary>)AccessTools.Field(typeof(CycleMeasurements), "inventoryHistory").GetValue(Meter);
        fields.Clear();
        fields.Enqueue(new NativeInventoryBoundary(Clock.GetCycle(), new() { [World] = new() }, 0.25f,
            field: new() { [World] = new() { ["Water"] = 3000000.0003 } }, storedPower: new() { [World] = 12.345 }));
        SaveLoader.Instance.Save(Path.Combine(RunDirectory, "reload.sav"), false, false);
        Note("Wrote completed data and current checkpoint through native SaveLoader.");
    }

    private static void CheckReload()
    {
        int cycle = int.Parse(File.ReadAllText(Path.Combine(RunDirectory, "cycle.txt")));
        Require(Clock.GetCycle() == cycle, "native reload selected the newly written save");
        var boundary = Meter.InventoryHistory.Single(b => b.Cycle == cycle);
        Require(boundary.Field[World]["Water"] == 3000000.0003 && boundary.StoredPower[World] == 12.345,
            "Stock history preserves sub-gram changes and battery readings through a native save");
        Note("Double-precision tile inventory and battery history survived native reload.");
        var log = Meter.Operations.Log;
        Require(log.Baseline.Minimum?["HistoryProbe"] == 2.75 && log.Current.Minimum != null,
            "Native reload kept the baseline stock minimum and current sampler");
        Require(Meter.Operations.Running && log.Current.Batches == 1 && log.Current.Limit == 5 &&
            log.Baseline.Flows.Single().Output == 90 && log.Current.Members.Keys.SequenceEqual(log.Baseline.Members.Keys),
            "Native reload kept active trial and independent A result");
        Meter.Operations.Sample();
        Require(!log.Current.Changed, "Selected trial devices rebound by persistent instance");
        Meter.Operations.Stop();
        Note("Batch target, stock minima, A result, active B and selected device IDs survived native save/reload.");
        var current = Meter.CurrentWindow;
        var previous = Meter.RecentCycles.Single(day => day.Cycle == cycle - 1);
        Require(previous.Observations[CheckpointKey].Amount == 8 &&
            previous.Sources[new SourceMeasurementKey(CheckpointKey, TestInstance, "validation")].Last?.HasTime == true,
            "new completed cycle and instance timestamp survived native reload");
        Require(current.Rejected.IsObserved(1) && current.Lifetimes[TestInstance].EndSlot == 2,
            "current checkpoint retains rejected observation and native lifetime");
        var advicePrefs = SaveGame.Instance.GetComponent<ResourceBalanceSaveHistory>().View;
        Require(advicePrefs.HideAdvice && advicePrefs.AdviceDeferredUntil[World + 1] == Clock.GetCycle() + 1 &&
            !advicePrefs.AdviceDeferredUntil.ContainsKey(World), "Advice opt-out and per-world defer survive native reload.");
        var picks = advicePrefs.TrackedByWorld;
        Require(picks.GetValueOrDefault(World) == "" && picks.GetValueOrDefault(World + 1) == "0:Water",
            "an explicitly cleared selection and a second world's selection survived native reload independently");
        Note("Native save and reload round-trip passed.");
    }

    private static WorldReport ReadWorld() =>
        GameRecipes.Read(Clock.GetCycle(), Clock.GetTimeSinceStartOfCycle(), Meter).Worlds.Single(world => world.Id == World);

    private static void AdvanceTo(float target)
    {
        if (Clock.GetTimeSinceStartOfCycle() > target)
            AddTime(601 - Clock.GetTimeSinceStartOfCycle());
        AddTime(target - Clock.GetTimeSinceStartOfCycle());
    }

    internal static void AddTime(float seconds) =>
        AccessTools.Method(typeof(GameClock), "AddTime").Invoke(Clock, new object[] { seconds });

    private static void WithHistory(System.Action<ResourceBalanceSaveHistory> action)
    {
        var owner = new GameObject("Validation history");
        owner.SetActive(false);
        try { action(owner.AddComponent<ResourceBalanceSaveHistory>()); }
        finally { UnityEngine.Object.Destroy(owner); }
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    internal static void Note(string message) =>
        File.AppendAllText(Path.Combine(RunDirectory, Phase + ".txt"), message + "\n");
}

[HarmonyPatch(typeof(MeasureConversions), "ReadStock")]
internal static class ValidationReadFailure
{
    private static void Prefix()
    {
        if (NativeRegression.ConverterFault == 1)
            throw new InvalidOperationException("Validation stock observation failure");
    }
}

[HarmonyPatch(typeof(CycleMeasurements), nameof(CycleMeasurements.RecordConfiguredInput))]
internal static class ValidationRecordingFailure
{
    private static void Prefix()
    {
        if (NativeRegression.ConverterFault == 2)
            throw new InvalidOperationException("Validation converter recording failure");
    }
}

[HarmonyPatch(typeof(GameRecipes), nameof(GameRecipes.Read))]
internal static class ValidationReportFailure
{
    private static void Prefix()
    {
        if (NativeRegression.ReportFault)
            throw new InvalidOperationException("Validation report failure");
    }
}

[HarmonyPatch(typeof(CycleMeasurements), nameof(CycleMeasurements.RecordPlant))]
internal static class ValidationHarvestFailure
{
    private static void Prefix()
    {
        if (NativeRegression.HarvestFault)
            throw new InvalidOperationException("Validation harvest observation failure");
    }
}

[HarmonyPatch(typeof(MeasurementSeries), nameof(MeasurementSeries.Latest))]
internal static class ValidationSettlementLookup
{
    private static void Prefix() => NativeRegression.LatestCalls++;
}

internal static partial class GameRecipes
{
    internal static NativeInventoryHistory ValidationInventory(int world, IEnumerable<NativeInventoryBoundary> boundaries) =>
        new RecipeReader().ReadNativeInventory(world, boundaries);

    internal static void ValidateKilnThroughput() => RecipeReader.ValidateKilnThroughput(
        Components.BuildingCompletes.Items.Select(building => building.GetComponent<ComplexFabricator>()).First(machine => machine != null));

    internal static void ValidateRepeatingRotation() => RecipeReader.ValidateRepeatingRotation(
        Components.BuildingCompletes.Items.Select(building => building.GetComponent<ComplexFabricator>()).First(machine => machine != null));

    internal static void ValidateSupplySharing() => RecipeReader.ValidateSupplySharing();

    private sealed partial class RecipeReader
    {
        internal static void ValidateKilnThroughput(ComplexFabricator machine)
        {
            var wood = new ResourceKey("PalmWood", FlowUnit.Kilograms);
            var carbon = new ResourceKey("RefinedCarbon", FlowUnit.Kilograms);
            var kiln = new FlowSource("ValidationKiln", "Kiln", basis: PlanBasis.RepeatingOrder);
            foreach (var (feed, reserved, expected) in new[] { (0d, 0d, 0d), (70d, 0d, 35d),
                         (70d, 40d, 15d), (70d, 250d, 0d), (4000d, 0d, 1500d) })
            {
                var world = new WorldReport(0, "Kiln throughput");
                world.Add(wood, new FlowSource("Grower", "Grower"), feed, true);
                world.Add(wood, new FlowSource("OtherUse", "Other use"), reserved);
                var reader = new RecipeReader();
                reader.repeatingRecipes.Add(new RepeatingRecipe(machine, kiln, 40,
                    new[] { new MaterialFlow(wood, 200) }, new[] { new MaterialFlow(carbon, 100) }));
                reader.ApplySustainedProduction(world);
                var product = world.Resources[carbon];
                NativeRegression.Require(product.TheoryProduced == expected &&
                    world.Resources[wood].TheoryConsumed == reserved + 2 * expected &&
                    product.Sources.Values.Sum(amount => amount.Produced) == 1500 &&
                    Math.Abs(world.Resources[wood].SupplyGap.Value - Math.Max(0, 3000 + reserved - feed)) < 1e-7,
                    $"kiln with {feed} recurring wood and {reserved} reserved must produce {expected}");
            }
            NativeRegression.Note("Kiln order with 200:100 recipe: empty, supplied, shared, exhausted and machine-limited feed budgets passed.");
        }

        internal static void ValidateRepeatingRotation(ComplexFabricator machine)
        {
            var rawA = new ResourceKey("ValidationRawA", FlowUnit.Kilocalories);
            var rawB = new ResourceKey("ValidationRawB", FlowUnit.Kilocalories);
            var cookedA = new ResourceKey("ValidationCookedA", FlowUnit.Kilocalories);
            var cookedB = new ResourceKey("ValidationCookedB", FlowUnit.Kilocalories);
            var source = new FlowSource("Validation kitchen", "Kitchen", basis: PlanBasis.RepeatingOrder);
            foreach (var (feedA, expectedA, expectedB) in new[] { (60d, 30d, 30d), (0d, 0d, 60d), (20d, 20d, 40d) })
            {
                var world = new WorldReport(0, "Kitchen rotation");
                world.Add(rawA, new FlowSource("RawA", "Raw A"), feedA, true);
                world.Add(rawB, new FlowSource("RawB", "Raw B"), 1000, true);
                world.Add(ResourceKey.FoodEnergy, new FlowSource("Crew", "Crew"), 2000);
                var reader = new RecipeReader();
                reader.repeatingRecipes.Add(Order(rawA, cookedA));
                reader.repeatingRecipes.Add(Order(rawB, cookedB));
                reader.ApplySustainedProduction(world);
                var calories = world.Resources[ResourceKey.FoodEnergy];
                NativeRegression.Require(world.Resources[cookedA].TheoryProduced == 2 * expectedA &&
                    world.Resources[cookedB].TheoryProduced == 2 * expectedB &&
                    world.Resources[rawB].TheoryConsumed == expectedB &&
                    world.Resources[rawA].SupplyGap == Math.Max(0, 30 - feedA) &&
                    calories.SupplyGap == 2000 - 1000 - feedA - expectedA - expectedB,
                    $"rotation with {feedA} kcal from A should use {expectedA} and {expectedB} batches and pair both calorie flows");
            }
            var shared = new WorldReport(0, "Shared food");
            shared.Add(rawA, new FlowSource("Shared", "Shared"), 60, true);
            var sharedReader = new RecipeReader();
            sharedReader.repeatingRecipes.Add(Order(rawA, cookedA));
            sharedReader.repeatingRecipes.Add(new RepeatingRecipe(machine, source.WithRecipe(cookedB.Id), 10,
                new[] { new MaterialFlow(rawA, 1), new MaterialFlow(rawB, 1) }, new[] { new MaterialFlow(cookedB, 2) }));
            sharedReader.ApplySustainedProduction(shared);
            NativeRegression.Require(shared.Resources[cookedA].TheoryProduced == 120 &&
                shared.Resources[cookedB].TheoryProduced == 0 &&
                shared.Resources[rawA] is { RepeatCapacityInput: 60, RepeatPlannedInput: 60, SupplyGap: 0 } &&
                shared.Resources[rawB].SupplyGap == 30,
                "a shared ingredient covers the same full rotation while the specific missing ingredient keeps its gap");
            NativeRegression.Note("Kitchen rotation reused idle time for empty and partly supplied orders. Aggregate calories and shared ingredients used the machine's single work budget.");

            RepeatingRecipe Order(ResourceKey input, ResourceKey output) =>
                new(machine, source.WithRecipe(output.Id), 10,
                    new[] { new MaterialFlow(input, 1) }, new[] { new MaterialFlow(output, 2) });
        }

        internal static void ValidateSupplySharing()
        {
            var producer = new GameObject("Validation gas supply");
            try
            {
                var methane = new ResourceKey("Methane", FlowUnit.Kilograms);
                var reader = new RecipeReader
                {
                    fixedOutput = new() { [(producer, methane)] = 30 }
                };
                var a = new FlowSource("Validation first load", "First load");
                var b = new FlowSource("Validation second load", "Second load");
                var shared = new[] { new Delivery(producer, 600) };
                var availableRate = reader.SupplyFractions(new[] { Consumer(a, shared), Consumer(b, shared) },
                    new[] { 1d, 1d }, new());
                NativeRegression.Require(availableRate.All(rate => Math.Abs(rate * 54 - 15) < 1e-6),
                    "two connected consumers share the same 30 kg upstream budget");

                reader.fixedIntakes.Add(new(methane, 10, shared, byPipe: false));
                var remainder = reader.SupplyFractions(new[] { Consumer(a, shared), Consumer(b, shared) },
                    new[] { 1d, 1d }, new());
                NativeRegression.Require(remainder.All(rate => Math.Abs(rate * 54 - 10) < 1e-6),
                    "an existing load's reserved supply is spent before new forecasts");

                var network = new SupplyNetwork();
                int supply = network.AddNode(), fork = network.AddNode(), sharedOutlet = network.AddNode();
                int first = network.AddNode(), second = network.AddNode(), bypass = network.AddNode();
                network.Connect(SupplyNetwork.Source, supply, 66);
                network.Connect(supply, fork, 600);
                network.Connect(fork, sharedOutlet, 18);
                network.Connect(sharedOutlet, first, 600);
                network.Connect(sharedOutlet, second, 600);
                network.Connect(fork, bypass, 48);
                var mainA = network.Connect(first, SupplyNetwork.Sink, 0);
                var mainB = network.Connect(second, SupplyNetwork.Sink, 0);
                var separate = network.Connect(bypass, SupplyNetwork.Sink, 0);
                network.Share(new[] { (mainA, 54d), (mainB, 54d), (separate, 54d) });
                NativeRegression.Require(Math.Abs(mainA.Delivered - 9) < 1e-6 && Math.Abs(mainB.Delivered - 9) < 1e-6 &&
                    Math.Abs(separate.Delivered - 48) < 1e-6, "shared valve capacity is spent once and the separate route retains its own capacity");

                var merger = new SupplyNetwork();
                int entry = merger.AddNode(), outlet = merger.AddNode();
                for (int i = 0; i < 2; i++)
                {
                    int origin = merger.AddNode();
                    merger.Connect(SupplyNetwork.Source, origin, 30);
                    merger.Connect(origin, entry, 600);
                }
                merger.Connect(entry, outlet, 20);
                var merged = merger.Connect(outlet, SupplyNetwork.Sink, 0);
                merger.Share(new[] { (merged, 54d) });
                NativeRegression.Require(Math.Abs(merged.Delivered - 20) < 1e-6,
                    "multiple upstream sources share the receiving valve's limit");
                NativeRegression.Note("One 66 kg source feeds 9 + 9 through a common valve and 48 through a bypass. Two sources share one 20 kg valve.");

                SustainedProcess Consumer(FlowSource source, Delivery[] deliveries) =>
                    new(source, new[] { new MaterialFlow(methane, 54) }, Array.Empty<MaterialFlow>(),
                        demands: new[] { new SupplyDemand(methane, 54, deliveries, byPipe: true) });
            }
            finally
            {
                UnityEngine.Object.Destroy(producer);
            }
        }
    }

    internal static WorldReport ValidationReport(int world, params CycleTotals[] days)
    {
        var records = new WorldHistory(world) { ActualCycle = days[^1] };
        new RecipeReader().ReadCycleHistory(records, days);
        return new WorldReport(records, "Validation");
    }

    internal static SourceHistory ValidationHistory(int world, CycleTotals day) => ValidationHistory(world, new[] { day });

    internal static SourceHistory ValidationHistory(int world, CycleTotals[] days, GameObject plant = null)
    {
        var report = new WorldReport(world, "Validation");
        if (plant != null)
            report.HarvestTimings.Add(plant, new() { new HarvestTiming(16, null, null, false) });
        return new RecipeReader().ReadSourceHistory(report, days);
    }
}

internal sealed partial class ResourcePlanningPanel
{
    internal static void OpenForValidation() => Open(null);

    internal void VerifyRefresh(int id)
    {
        worldId = id;
        var ready = PlannerSession.Current;
        try
        {
            NativeRegression.ReportFault = true;
            foreach (var tab in new[] { View.Table, View.Graph, View.Ranch, View.Guide, View.Calculator, View.Operations, View.Lab, View.Picker })
            {
                SetView(tab);
                PlannerSession.Refresh();
                NativeRegression.Require(cycleLabel.gameObject.activeInHierarchy &&
                    cycleLabel.text.StartsWith(Tr("刷新失败 · 快照", "Failed · snapshot"), StringComparison.Ordinal) &&
                    Caption(refresher).text == Tr("重试", "Retry") &&
                    ReferenceEquals(ready, PlannerSession.Current) &&
                    cycleLabel.text.Contains($"{ready.Cycle + 1}/{ready.ElapsedSeconds:0}") &&
                    cycleLabel.GetComponent<ReadingHint>() is { } hint &&
                    (string)AccessTools.Field(typeof(ReadingHint), "body").GetValue(hint) == PlannerSession.Failure,
                    "shared refresh state and snapshot time are available in " + tab);
            }
        }
        finally
        {
            NativeRegression.ReportFault = false;
            SetView(View.Table);
            PlannerSession.Refresh();
        }
        NativeRegression.Require(PlannerSession.Failure == null && Caption(refresher).text == Tr("刷新", "Refresh"),
            "successful refresh clears the shared failure");
        NativeRegression.Note("All eight views show the shared failure and retained snapshot time. Recovery cleared it.");
    }

    internal void VerifyIndexedGraph(int id)
    {
        world = PlannerSession.Current.Worlds.Single(report => report.Id == id);
        var measurements = PlannerSession.Measurements;
        var window = measurements.CurrentWindow;
        var caviar = new ResourceKey(CaviarConfig.ID, FlowUnit.Kilograms);
        var key = new MeasurementKey(id, new Tag(MilkFatSeparatorConfig.ID), new Tag(CaviarConfig.ID), MeasuredFlow.ConvertedOutput);
        int slot = measurements.CompletedSlots;
        float elapsed = GameClock.Instance.GetTimeSinceStartOfCycle();
        var historyKey = new SourceHistoryKey(caviar, MilkFatSeparatorConfig.ID, true, 1500000002, "validation");
        var reportHistory = world.SourceHistory.Value;
        window.Record(new SourceMeasurementKey(key, 1500000002, "validation"), slot, 1, elapsed, false);
        NativeRegression.Require(reportHistory.Read(historyKey).Last == null, "latest hides a settlement until its slot finishes");
        NativeRegression.AddTime(CycleMeasurements.SampleSpacing);
        var keys = world.Resources.Keys.OrderBy(key => key.Id, StringComparer.Ordinal).Take(60).ToArray();
        NativeRegression.LatestCalls = 0;
        var (nodes, edges) = BuildChain(keys);
        int first = NativeRegression.LatestCalls;
        var latest = reportHistory.Read(historyKey).Last;
        NativeRegression.Require(latest?.Cycle == window.Cycle && latest.Value.Seconds == elapsed,
            "settlement index includes recipe-scoped events from completed slots");
        var (_, second) = BuildChain(keys);
        NativeRegression.Require(first > 0 && NativeRegression.LatestCalls == first &&
            edges.Select(Edge).SequenceEqual(second.Select(Edge)),
            "same completed slot reuses the index across graph reads");
        NativeRegression.Note($"Graph projection {nodes.Count} nodes and {edges.Count} edges. First lookup pass searched {first} positive series, repeated pass searched 0.");

        static (string, string, bool, double?, double?, double?, SettlementTime?, string) Edge(ChainLink link) =>
            (link.From.Id, link.To.Id, link.Flow.Output, link.Flow.Estimate, link.Flow.Actual.Amount,
                link.Flow.History.Rate, link.Flow.History.Last, link.Flow.Context);
    }

    internal void VerifyFiniteDetails(ResourceKey key, GameObject station, ComplexRecipe recipe, string expected)
    {
        SetView(View.Table);
        ShowDetails(key);
        OpenSourceInstance(RockCrusherConfig.ID, station);
        static void Click(KButton button)
        {
            var pointer = new UnityEngine.EventSystems.PointerEventData(UnityEngine.EventSystems.EventSystem.current)
                { button = UnityEngine.EventSystems.PointerEventData.InputButton.Left };
            UnityEngine.EventSystems.ExecuteEvents.Execute(button.gameObject, pointer,
                UnityEngine.EventSystems.ExecuteEvents.pointerClickHandler);
        }
        if (batchRecipeId != recipe.id)
            Click(details.GetComponentsInChildren<KButton>().Single(b => b.name == "BatchRecipe" &&
                b.GetComponentsInChildren<TMPro.TextMeshProUGUI>().Any(t => t.text == Plain(recipe.GetUIName(false)))));
        NativeRegression.Require(batchRecipeId == recipe.id, "Selected the queued recipe");
        Click(details.GetComponentsInChildren<KButton>().Single(b => b.name == "Help_" + Tr("订单和历史记录", "Order and history")));
        NativeRegression.Require(details.GetComponentsInChildren<TMPro.TextMeshProUGUI>()
            .Any(t => t.text.Contains(expected)),
            "actual station details retain the backlog when no batch can complete");
    }
}
