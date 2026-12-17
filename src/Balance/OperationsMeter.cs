using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using KSerialization;

namespace OniResourceBalance;

// Save only the two trials. Native building probes are deliberately session-local.
[SerializationConfig(MemberSerialization.OptIn)]
public sealed class ExperimentLog
{
    [Serialize] internal Trial Current;
    [Serialize] internal Trial Baseline;
}

[SerializationConfig(MemberSerialization.OptIn)]
public sealed class Trial
{
    [Serialize] internal int World, Limit, Batches, Samples, Active, DeviceSamples, Gaps;
    [Serialize] internal double Started, Deadline, Ended, LastSample, Loss, External;
    [Serialize] internal double FirstStockTime, LastStockTime;
    [Serialize] internal bool Pending, Running, Interrupted, Changed, HasDebug;
    [Serialize] internal string Setup;
    [Serialize] internal Dictionary<int, string> Members = new();
    [Serialize] internal Dictionary<string, double> Opening = new(), Closing = new(), Temperatures = new();
    [Serialize] internal Dictionary<string, double> Minimum;
    [Serialize] internal List<TrialFlow> Flows = new();

    internal double Duration => Ended - Started;
    internal bool Complete => !Running && !Pending && !Interrupted && !Changed && Gaps == 0 &&
        Duration > 0 && double.IsFinite(Duration) && Members.Count > 0;

    internal bool SameGroup(int world, IReadOnlyDictionary<int, string> other) =>
        World == world && Members.Count == other.Count &&
        Members.All(p => other.TryGetValue(p.Key, out var prefab) && p.Value == prefab);

    // The serializer can restore A and Current as two separate objects.
    internal bool SameWindow(Trial other) => other != null && Started == other.Started && Ended == other.Ended &&
        SameGroup(other.World, other.Members);

    internal double? UnassignedMass(string id)
    {
        if (Running || Pending || Interrupted || Changed || Gaps > 0 ||
            !Opening.ContainsKey(id) && !Closing.ContainsKey(id)) return null;
        var flow = Flows.Find(f => f.Id == id && f.Unit == (int)FlowUnit.Kilograms);
        if (flow == null) return null;
        return Closing.GetValueOrDefault(id) - Opening.GetValueOrDefault(id) + flow.Input - flow.Output;
    }
}

[SerializationConfig(MemberSerialization.OptIn)]
public sealed class TrialFlow
{
    [Serialize] internal string Id;
    [Serialize] internal int Unit, Events;
    [Serialize] internal double Input, Output, Last, LongestGap;
}

internal enum DeviceState { Unknown, Active, Dry, Filter, Power, Disabled, Pressure, Idle }

internal sealed class DeviceSamples
{
    internal int Count, Active, Dry, NoFilter, Power, Disabled, Pressure, Other;
    internal float LastWater = -1, LastFilter = -1;
    internal int LongestDry, LongestNoFilter;
    internal DeviceState Last;
    internal int Streak;
    internal bool Recovered => Last == DeviceState.Active && Streak >= 3 && Dry + NoFilter + Power + Pressure > 0;
    internal bool Starved => Last is DeviceState.Dry or DeviceState.Filter or DeviceState.Power;
    private int lastSlot = -2, dryRun, filterRun;
    private readonly byte[] shortages = new byte[CycleMeasurements.SamplesPerCycle];

    internal int OverlapWithDry(DeviceSamples downstream)
    {
        if (downstream == null) return 0;
        int both = 0;
        for (int i = 0; i < shortages.Length; i++)
            if (shortages[i] == 2 && downstream.shortages[i] == 1) both++;
        return both;
    }

    internal void TrackGap(float time, bool dry, bool filter, DeviceState state = DeviceState.Unknown)
    {
        int slot = (int)(time / CycleMeasurements.SampleSpacing);
        if ((uint)slot < shortages.Length)
            shortages[slot] = filter ? (byte)2 : dry ? (byte)1 : (byte)0;
        if (dry) state = DeviceState.Dry;
        else if (filter) state = DeviceState.Filter;
        Streak = state == Last && slot == lastSlot + 1 ? Streak + 1 : 1;
        Last = state;
        if (slot != lastSlot + 1) dryRun = filterRun = 0;
        dryRun = dry ? dryRun + 1 : 0;
        filterRun = filter ? filterRun + 1 : 0;
        LongestDry = Math.Max(LongestDry, dryRun);
        LongestNoFilter = Math.Max(LongestNoFilter, filterRun);
        lastSlot = slot;
    }
}

internal sealed class WaterProbe
{
    private readonly Operational operational;
    private readonly KSelectable selectable;
    private readonly EnergyConsumer power;
    private readonly Electrolyzer cell;
    private readonly Storage storage;
    private readonly ConduitConsumer consumer;
    private readonly Tag medium;
    private readonly SimHashes input;
    private static readonly System.Reflection.PropertyInfo Pressure =
        AccessTools.Property(typeof(Electrolyzer), "RoomForPressure");
    private int cycle = -1;
    private DeviceSamples current, previous;

    internal WaterProbe(BuildingComplete site, bool sieve)
    {
        operational = site.GetComponent<Operational>();
        selectable = site.GetComponent<KSelectable>();
        power = site.GetComponent<EnergyConsumer>();
        cell = site.GetComponent<Electrolyzer>();
        input = sieve ? SimHashes.DirtyWater : SimHashes.Water;
        consumer = site.GetComponents<ConduitConsumer>().FirstOrDefault(c => c.conduitType == ConduitType.Liquid);
        storage = consumer?.Storage;
        if (sieve && site.TryGetComponent<ElementConverter>(out var converter))
            foreach (var entry in converter.consumedElements)
                if (entry.Tag != input.CreateTag() && entry.IsActive)
                    medium = entry.Tag;
    }

    internal DeviceSamples For(int day) => day == cycle ? current : day == cycle - 1 ? previous : null;

    internal void Observe(int day, float seconds, bool inspectInputs = false)
    {
        if (day != cycle)
        {
            previous = day == cycle + 1 ? current : null;
            cycle = day;
            current = new();
        }
        if (storage == null || operational == null)
            return;
        var port = PipeRoutes.Inlet(consumer);
        var packet = port.HasValue ? Game.Instance.liquidConduitFlow.GetContents(port.Value.Cell) : default;
        bool wet = storage.GetMassAvailable(input) > 0 || (packet.mass > 0 && packet.element == input);
        bool filter = medium.IsValid && storage.GetMassAvailable(medium) > 0;
        var status = Db.Get().BuildingStatusItems;
        int dryBefore = current.Dry, filterBefore = current.NoFilter;
        current.Count++;
        if (wet) current.LastWater = seconds;
        if (filter) current.LastFilter = seconds;
        DeviceState state;
        if (operational.IsActive) { current.Active++; state = DeviceState.Active; }
        else if (MachineProbe.AutomationOff(operational) || selectable != null && selectable.HasStatusItem(status.BuildingDisabled))
            { current.Disabled++; state = DeviceState.Disabled; }
        // The first electrical tick may not have run on a paused load.
        else if (!inspectInputs && power != null && !power.IsPowered)
            { current.Power++; state = DeviceState.Power; }
        else if (!inspectInputs && cell != null && Pressure?.GetValue(cell) is false)
            { current.Pressure++; state = DeviceState.Pressure; }
        else if (!wet) { current.Dry++; state = DeviceState.Dry; }
        else if (medium.IsValid && !filter) { current.NoFilter++; state = DeviceState.Filter; }
        else { current.Other++; state = DeviceState.Idle; }
        current.TrackGap(seconds, current.Dry > dryBefore, current.NoFilter > filterBefore, state);
    }
}

internal sealed class OperationsMeter
{
    private readonly Dictionary<BuildingComplete, WaterProbe> probes = new();
    internal readonly Dictionary<int, EquipmentWatch> Watches = new();

    internal readonly Dictionary<BuildingComplete,MachineProbe> Machines = new();
    internal bool HasSample { get; private set; }
    internal bool TryWatch(WorldReport world, IEnumerable<BuildingComplete> selected)
    {
        if (Watches.ContainsKey(world.Id)) return false;
        var targets = selected.Distinct().ToArray();
        if (targets.Length == 0 || targets.Any(b => !world.Equipment.Available(b) ||
            !b.TryGetComponent<Operational>(out _))) return false;
        Watches.Add(world.Id, new EquipmentWatch(world.Name, targets, Now));
        return true;
    }
    private readonly Dictionary<int, BuildingComplete> sites = new();
    private readonly Dictionary<string, double> observedStock = new();
    private readonly HashSet<PrimaryElement> stockItems = new();
    private readonly List<Storage> stores = new();
    private GameClock clock;
    private SchedulerHandle boundary;
    private Func<MeasurementKey, (ResourceKey Resource, double Scale, bool Output)> map;
    internal ExperimentLog Log { get; private set; }
    internal bool Running => Log?.Current?.Running == true;
    internal double Now => clock.GetCycle() * (double)PlanningMath.SecondsPerCycle + clock.GetTimeSinceStartOfCycle();
    internal DeviceSamples Read(BuildingComplete site, int day) => probes.GetValueOrDefault(site)?.For(day);

    internal void Begin(GameClock gameClock, ExperimentLog log)
    {
        HasSample = false;
        clock = gameClock;
        Log = log ?? new();
        map = GameRecipes.MeasurementMapper();
    }

    internal void End()
    {
        CancelBoundary();
        Watches.Clear();
        probes.Clear();
        Machines.Clear();
        sites.Clear();
        Log = null;
        map = null;
        clock = null;
    }

    internal void Track(BuildingComplete site, Tag prefab, KPrefabID source)
    {
        if (source == null) return;
        sites[source.InstanceID] = site;
        if (site.TryGetComponent<Operational>(out var op)) Machines[site] = new MachineProbe(site, op);
        if (prefab == "Electrolyzer" || prefab == "WaterPurifier")
            probes[site] = new(site, prefab == "WaterPurifier");
    }

    internal void Untrack(BuildingComplete site)
    {
        probes.Remove(site);
        Machines.Remove(site);
        if (site != null && site.TryGetComponent<KPrefabID>(out var id))
        {
            if (Running && Log.Current.Members.ContainsKey(id.InstanceID)) Log.Current.Changed = true;
            sites.Remove(id.InstanceID);
        }
    }

    internal static int Id(BuildingComplete site) => site.GetComponent<KPrefabID>().InstanceID;
    internal bool Accepts(BuildingComplete site) => site != null && site.TryGetComponent<KPrefabID>(out var identity) &&
        sites.TryGetValue(identity.InstanceID, out var registered) && registered == site;

    // A full-cycle trial starts at the next day boundary. Stop before accepting the first
    // transaction outside the half-open interval, even when the sampling callback runs late.
    internal void Start(int world, IEnumerable<BuildingComplete> selected, double seconds, int batches, int warmup, bool align)
    {
        if (Running) return;
        var members = selected.Where(b => Accepts(b) && b.GetMyWorldId() == world)
            .Distinct().ToDictionary(Id, b => b.PrefabID().ToString());
        if (members.Count == 0) return;
        double start = Now + warmup;
        if (align) start = Math.Ceiling(start / PlanningMath.SecondsPerCycle) * PlanningMath.SecondsPerCycle;
        Log.Current = new Trial
        {
            World = world, Members = members, Pending = true, Running = true,
            Started = start, Deadline = seconds > 0 ? start + seconds : 0, Limit = batches
        };
        Tick();
        ScheduleBoundary();
    }

    private void CancelBoundary()
    {
        if (boundary.IsValid) boundary.ClearScheduler();
        boundary = default;
    }

    internal void ScheduleBoundary()
    {
        if (!Running || GameScheduler.Instance == null) return;
        var t = Log.Current;
        double next = t.Pending ? t.Started : t.Deadline;
        if (next <= 0) return;
        CancelBoundary();
        boundary = GameScheduler.Instance.Schedule("Resource trial boundary", (float)Math.Max(0.05, next - Now), _ =>
        {
            boundary = default;
            CheckBoundary();
            ScheduleBoundary();
        });
    }

    internal void CheckBoundary()
    {
        if (!Running) return;
        try { Tick(); }
        catch (Exception error) { Fail(error); }
    }

    internal void Fail(Exception error)
    {
        Interrupt();
        UnityEngine.Debug.LogWarning("[OniResourceBalance] Trial interrupted. " + error);
    }

    private IEnumerable<BuildingComplete> Members(Trial trial)
    {
        foreach (var (id, prefab) in trial.Members)
            if (sites.TryGetValue(id, out var site) && site != null && site.GetMyWorldId() == trial.World && site.PrefabID() == prefab)
                yield return site;
            else
                trial.Changed = true;
    }

    private void Snapshot(Trial trial, bool opening)
    {
        if (opening) trial.FirstStockTime = Now;
        else trial.LastStockTime = Now;
        var stock = opening ? trial.Opening : trial.Closing;
        stockItems.Clear();
        var orders = new List<string>();
        foreach (var site in Members(trial))
        {
            if (opening)
            {
                var id = Id(site).ToString();
                trial.HasDebug |= site.PrefabID().ToString().StartsWith("Dev", StringComparison.Ordinal);
                if (site.TryGetComponent<PrimaryElement>(out var body))
                    trial.Temperatures[id] = body.Temperature;
                if (site.TryGetComponent<ComplexFabricator>(out var machine))
                    foreach (var recipe in machine.GetRecipes())
                    {
                        int count = machine.GetRecipeQueueCount(recipe);
                        if (count != 0)
                            orders.Add($"{id}/{recipe.id}/{count}");
                    }
            }
            CountStock(site, stock);
        }
        stockItems.Clear();
        stores.Clear();
        if (opening)
        {
            trial.Setup = string.Join("|", orders.OrderBy(s => s));
            trial.Minimum = new Dictionary<string, double>(trial.Opening);
        }
        else UpdateMinimum(trial, stock);
    }

    private void CountStock(BuildingComplete site, Dictionary<string, double> stock)
    {
        site.GetComponents(stores);
        foreach (var storage in stores)
            foreach (var item in storage.items)
                if (item != null && item.TryGetComponent<PrimaryElement>(out var primary) && stockItems.Add(primary))
                {
                    string tag = item.PrefabID().ToString();
                    stock[tag] = stock.GetValueOrDefault(tag) + primary.Mass;
                }
    }

    private static void UpdateMinimum(Trial trial, Dictionary<string, double> stock)
    {
        // An older trial that started before min sampling keeps unknown lows.
        if (trial.Minimum == null) return;
        foreach (var key in trial.Opening.Keys)
            trial.Minimum[key] = Math.Min(trial.Minimum.GetValueOrDefault(key), stock.GetValueOrDefault(key));
    }

    private bool Tick()
    {
        if (!Running) return false;
        var trial = Log.Current;
        double now = Now;
        if (now < trial.Started) return false;
        if (trial.Pending)
        {
            trial.Pending = false;
            trial.LastSample = trial.Started;
            if (now - trial.Started > CycleMeasurements.SampleSpacing) trial.Gaps++;
            Snapshot(trial, true);
        }
        if (trial.Deadline > 0 && now >= trial.Deadline)
        {
            Stop();
            return false;
        }
        return true;
    }

    internal void Stop()
    {
        if (!Running) return;
        CancelBoundary();
        var trial = Log.Current;
        trial.Running = false;
        trial.Interrupted |= trial.Pending;
        trial.Ended = trial.Deadline > 0 ? Math.Min(Now, trial.Deadline) : Now;
        Snapshot(trial, false);
    }

    internal void Interrupt()
    {
        if (!Running) return;
        CancelBoundary();
        Log.Current.Interrupted = true;
        Log.Current.Running = false;
        Log.Current.Ended = Now;
    }

    internal void Sample()
    {
        HasSample = true;
        int slot = (int)(Now / CycleMeasurements.SampleSpacing);
        foreach (var sensor in Machines.Values)
            sensor.Observe(slot, sensor.Read());
        foreach (var probe in probes.Values)
            probe.Observe(clock.GetCycle(), clock.GetTimeSinceStartOfCycle());
        foreach (var watch in Watches.Values)
            if (watch.Result == null) watch.Sample(Now, static b => b.GetComponent<Operational>()?.IsActive == true);
        if (!Tick()) return;
        var trial = Log.Current;
        if (Now - trial.LastSample > CycleMeasurements.SampleSpacing * 1.5) trial.Gaps++;
        trial.LastSample = Now;
        trial.Samples++;
        observedStock.Clear();
        foreach (var site in Members(trial))
        {
            CountStock(site, observedStock);
            if (site.TryGetComponent<Operational>(out var operational))
            {
                trial.DeviceSamples++;
                if (operational.IsActive) trial.Active++;
            }
        }
        stockItems.Clear();
        stores.Clear();
        UpdateMinimum(trial, observedStock);
    }

    internal void CompleteBatch(int id)
    {
        if (!Running || !Log.Current.Members.ContainsKey(id) || !Tick()) return;
        var trial = Log.Current;
        if (++trial.Batches == trial.Limit) Stop();
    }

    internal void Record(SourceMeasurementKey source, double amount)
    {
        var trial = Log.Current;
        var key = source.Flow;
        if (key.WorldId != trial.World || !(amount > 0) ||
            !trial.Members.TryGetValue(source.Instance, out var prefab) || key.Building != prefab || !Tick()) return;
        if (key.Flow == MeasuredFlow.PowerLoss) { trial.Loss += amount; return; }
        if (key.Flow is MeasuredFlow.GeyserOutput or MeasuredFlow.Consumed) return;
        var (resource, scale, output) = map(key);
        if (string.IsNullOrEmpty(resource.Id) || !(scale > 0)) return;
        var line = trial.Flows.Find(f => f.Id == resource.Id && f.Unit == (int)resource.Unit);
        if (line == null)
            trial.Flows.Add(line = new TrialFlow { Id = resource.Id, Unit = (int)resource.Unit });
        if (output)
        {
            line.Output += amount * scale;
            if (key.Flow == MeasuredFlow.Generated && prefab.StartsWith("Dev", StringComparison.Ordinal))
                trial.External += amount * scale;
            if (line.Events++ > 0)
                line.LongestGap = Math.Max(line.LongestGap, Now - line.Last);
            line.Last = Now;
        }
        else line.Input += amount * scale;
    }
}
