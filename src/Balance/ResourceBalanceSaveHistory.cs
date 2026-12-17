using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using KSerialization;

namespace OniResourceBalance;

[SerializationConfig(MemberSerialization.OptIn)]
public sealed class ResourceBalanceSaveHistory : KMonoBehaviour
{
    [Serialize] private List<SavedCycle> cycles = new();
    [Serialize] private SavedView view;
    [Serialize] private ExperimentLog experiments;
    internal ExperimentLog Experiments => experiments ??= new();
    [Serialize] private SavedCheckpoint checkpoint;
    [Serialize] private List<SavedInventoryBoundary> inventory;

    internal SavedView View => view ??= new SavedView();

    internal void StoreInventory(IEnumerable<NativeInventoryBoundary> boundaries)
    {
        inventory = boundaries.Select(boundary => new SavedInventoryBoundary
        {
            Cycle = boundary.Cycle,
            HasBoundaryTime = boundary.Seconds.HasValue,
            Seconds = boundary.Seconds.GetValueOrDefault(),
            Worlds = boundary.Worlds.Select(world => new SavedWorldInventory
            {
                World = world.Key,
                Amounts = world.Value.ToDictionary(item => item.Key.ToString(), item => item.Value)
            }).ToList(),
            Pipes = boundary.Pipes?.Select(world => new SavedWorldInventory
            {
                World = world.Key,
                Amounts = world.Value.ToDictionary(item => item.Key.ToString(), item => item.Value)
            }).ToList(),
            Steam = boundary.Steam,
            StoredPower = boundary.StoredPower,
            Field = boundary.Field?.Select(world => new SavedCellInventory
            {
                World = world.Key,
                Amounts = world.Value.ToDictionary(item => item.Key.ToString(), item => item.Value)
            }).ToList()
        }).ToList();
    }

    internal IEnumerable<NativeInventoryBoundary> ReadInventory(int cycle)
    {
        if (inventory == null)
            yield break;
        var seen = new HashSet<int>();
        foreach (var boundary in inventory.Where(item => item?.Worlds != null && item.Cycle >= cycle - CycleMeasurements.AverageCycles &&
                     item.Cycle <= cycle).OrderBy(item => item.Cycle))
        {
            if (!seen.Add(boundary.Cycle))
                continue;
            float? seconds = boundary.HasBoundaryTime && boundary.Seconds >= 0 && boundary.Seconds < CycleMeasurements.SampleSpacing
                ? boundary.Seconds : null;
            yield return new NativeInventoryBoundary(boundary.Cycle, ReadStocks(boundary.Worlds), seconds,
                ReadStocks(boundary.Pipes), boundary.Steam, ReadFields(boundary.Field), boundary.StoredPower);
        }

        static Dictionary<int, Dictionary<Tag, double>> ReadFields(List<SavedCellInventory> saved)
        {
            if (saved == null) return null;
            var worlds = new Dictionary<int, Dictionary<Tag, double>>();
            foreach (var world in saved)
            {
                if (world?.Amounts == null || world.World < 0) continue;
                var masses = new Dictionary<Tag, double>();
                foreach (var (item, mass) in world.Amounts)
                    if (!string.IsNullOrEmpty(item) && mass > 0 && double.IsFinite(mass))
                        masses.TryAdd(new Tag(item), mass);
                worlds.TryAdd(world.World, masses);
            }
            return worlds;
        }

        static Dictionary<int, Dictionary<Tag, float>> ReadStocks(List<SavedWorldInventory> saved)
        {
            if (saved == null)
                return null;
            var worlds = new Dictionary<int, Dictionary<Tag, float>>();
            foreach (var world in saved)
            {
                if (world?.Amounts == null || world.World < 0)
                    continue;
                var stock = new Dictionary<Tag, float>();
                foreach (var item in world.Amounts)
                    if (!string.IsNullOrEmpty(item.Key) && item.Value > 0 && float.IsFinite(item.Value))
                        stock.TryAdd(new Tag(item.Key), item.Value);
                worlds.TryAdd(world.World, stock);
            }
            return worlds;
        }
    }

    internal void CompleteCycle(int currentCycle, CycleTotals settled, bool rewound)
    {
        SavedCycle completed = settled == null ? null : new SavedCycle
        {
            Cycle = settled.Cycle,
            IncludesBreathing = settled.IncludesBreathing,
            ObservedSlots = settled.ObservedSlots,
            HasQualifiedCoverage = true,
            ScopeRevision = settled.ScopeRevision,
            Flows = settled.Observations.Select(entry => SavedFlow.FromTotals(entry.Key, entry.Value)).ToList(),
            Sources = settled.Sources.Select(entry => SavedFlow.FromTotals(entry.Key.Flow, entry.Value, entry.Key)).ToList(),
            Harvests = PackHarvests(settled.Harvests)
        };
        cycles ??= new();
        if (rewound)
            cycles.Clear();
        else
            cycles.RemoveAll(day => day == null || day.Cycle < currentCycle - CycleMeasurements.HistoryCycles ||
                day.Cycle >= currentCycle || day.Cycle == completed?.Cycle);
        if (completed != null)
            cycles.Add(completed);
    }

    internal IEnumerable<CycleTotals> Read(int currentCycle)
    {
        if (cycles == null)
            yield break;
        var accepted = new List<SavedCycle>();
        foreach (var day in cycles.Where(day => day?.Flows != null &&
                     day.Cycle >= currentCycle - CycleMeasurements.HistoryCycles &&
                     day.Cycle < currentCycle).OrderBy(day => day.Cycle))
        {
            // Older saves only stored completed windows and do not carry a slot count.
            int observed = day.ObservedSlots == 0 && !day.Flows.Any(flow => flow?.Coverage != null)
                ? CycleMeasurements.SamplesPerCycle : day.ObservedSlots;
            if (observed < 0 || observed > CycleMeasurements.SamplesPerCycle)
                continue;
            if (accepted.Count > 0 && accepted[^1].Cycle == day.Cycle)
                continue;
            var flows = new Dictionary<MeasurementKey, MeasurementTotals>(day.Flows.Count);
            foreach (var flow in day.Flows)
            {
                if (flow == null || !flow.TryReadKey(out var key) || !flow.TryReadTotals(day.Cycle, observed, out var totals) ||
                    !flows.TryAdd(key, key.Qualify(totals)))
                    break;
            }
            if (flows.Count != day.Flows.Count)
                continue;
            var sources = new Dictionary<SourceMeasurementKey, MeasurementTotals>(day.Sources?.Count ?? 0);
            foreach (var flow in day.Sources ?? Enumerable.Empty<SavedFlow>())
                if (flow != null && flow.TryReadKey(out var key) && flow.TryReadTotals(day.Cycle, observed, out var totals) &&
                    flow.Instance != KPrefabID.InvalidInstanceID)
                    sources.TryAdd(new SourceMeasurementKey(key, flow.Instance, flow.Recipe), key.Qualify(totals));
            if (!day.HasQualifiedCoverage)
                foreach (var (key, totals) in sources)
                    if (flows.TryGetValue(key.Flow, out var aggregate) && !aggregate.UncertainCoverage &&
                        !totals.Coverage.Covers(aggregate.Coverage))
                        flows[key.Flow] = aggregate.WithUncertainCoverage();
            accepted.Add(day);
            yield return new CycleTotals(day.Cycle, observed, day.IncludesBreathing, flows, sources,
                ReadHarvests(day.Cycle, day.Harvests), day.ScopeRevision);
        }
        cycles = accepted;
    }

    [OnSerializing]
    private void CaptureCheckpoint()
    {
        checkpoint = null;
        NativeObservation.Record(this, static (meter, target) => meter.SaveCheckpoint(target), requireCollection: false);
    }

    internal void WriteCheckpoint(MeasurementWindow window, float elapsed, int nextSlot)
    {
        checkpoint = new SavedCheckpoint
        {
            Cycle = window.Cycle, ScopeRevision = window.ScopeRevision,
            Elapsed = elapsed, NextSlot = nextSlot, Coverage = window.Coverage.Pack(),
            Rejected = window.Rejected.Slots > 0 ? window.Rejected.Pack() : null,
            Lifetimes = window.Lifetimes.Count == 0 ? null : window.Lifetimes.Select(entry => new SavedSourceLifetime
            {
                Instance = entry.Key, FirstSlot = entry.Value.FirstSlot, EndSlot = entry.Value.EndSlot
            }).ToList(),
            Flows = window.Flows.Select(entry => SavedFlow.FromSeries(entry.Key, entry.Value)).ToList(),
            Sources = window.Sources.Select(entry => SavedFlow.FromSeries(entry.Key.Flow, entry.Value, entry.Key)).ToList(),
            Harvests = PackHarvests(window.Harvests)
        };
    }

    internal MeasurementWindow ReadCheckpoint(int cycle, float elapsed, out int nextSlot)
    {
        nextSlot = 0;
        if (checkpoint == null || checkpoint.Cycle != cycle || Math.Abs(checkpoint.Elapsed - elapsed) > 0.1f ||
            checkpoint.NextSlot < 0 || checkpoint.NextSlot > CycleMeasurements.SamplesPerCycle ||
            MeasurementCoverage.FromBytes(checkpoint.Coverage) is not { } coverage)
            return null;
        var window = new MeasurementWindow(cycle, checkpoint.ScopeRevision);
        window.Coverage.Include(coverage);
        if (MeasurementCoverage.FromBytes(checkpoint.Rejected) is { } rejected)
            for (int slot = 0; slot < CycleMeasurements.SamplesPerCycle; slot++)
                if (rejected.IsObserved(slot))
                    window.RejectSlot(slot);
        foreach (var life in checkpoint.Lifetimes ?? Enumerable.Empty<SavedSourceLifetime>())
            if (life != null && life.Instance >= 0 && life.FirstSlot >= 0 && life.EndSlot > life.FirstSlot &&
                life.EndSlot <= CycleMeasurements.SamplesPerCycle)
                window.Lifetimes.TryAdd(life.Instance, new SourceLifetime(life.FirstSlot, life.EndSlot));
        foreach (var flow in checkpoint.Flows ?? Enumerable.Empty<SavedFlow>())
            if (flow != null && flow.TryReadKey(out var key))
                window.GetFlow(key).Restore(flow.Coverage, flow.Amounts, flow.Settlements);
        foreach (var flow in checkpoint.Sources ?? Enumerable.Empty<SavedFlow>())
            if (flow != null && flow.TryReadKey(out var key))
                window.GetSource(new SourceMeasurementKey(key, flow.Instance, flow.Recipe))
                    .Restore(flow.Coverage, flow.Amounts, flow.Settlements);
        foreach (var entry in ReadHarvests(cycle, checkpoint.Harvests))
            window.Harvests.Add(entry.Key, entry.Value);
        nextSlot = checkpoint.NextSlot;
        return window;
    }

    private static List<SavedHarvest> PackHarvests(Dictionary<SourceMeasurementKey, List<HarvestSettlement>> harvests) =>
        harvests.Count == 0 ? null : harvests.SelectMany(entry => entry.Value.Select(harvest => new SavedHarvest
        {
            World = entry.Key.Flow.WorldId, Prefab = entry.Key.Flow.Building.ToString(),
            Material = entry.Key.Flow.Material.ToString(), Instance = entry.Key.Instance,
            Seconds = harvest.Time.Seconds, Amount = harvest.Amount
        })).ToList();

    private static Dictionary<SourceMeasurementKey, List<HarvestSettlement>> ReadHarvests(int cycle, List<SavedHarvest> saved)
    {
        var result = new Dictionary<SourceMeasurementKey, List<HarvestSettlement>>();
        foreach (var harvest in saved ?? Enumerable.Empty<SavedHarvest>())
        {
            if (harvest == null || harvest.World < 0 || harvest.Instance == KPrefabID.InvalidInstanceID ||
                string.IsNullOrEmpty(harvest.Prefab) || string.IsNullOrEmpty(harvest.Material) ||
                !(harvest.Seconds >= 0 && harvest.Seconds < PlanningMath.SecondsPerCycle) ||
                !(harvest.Amount > 0 && double.IsFinite(harvest.Amount)))
                continue;
            var key = new SourceMeasurementKey(
                new MeasurementKey(harvest.World, new Tag(harvest.Prefab), new Tag(harvest.Material), MeasuredFlow.Harvest),
                harvest.Instance, "");
            if (!result.TryGetValue(key, out var items))
                result.Add(key, items = new List<HarvestSettlement>());
            items.Add(new HarvestSettlement(new SettlementTime(cycle, harvest.Seconds), harvest.Amount));
        }
        return result;
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SavedInventoryBoundary
    {
        [Serialize] public int Cycle;
        [Serialize] public bool HasBoundaryTime;
        [Serialize] public float Seconds;
        [Serialize] public List<SavedWorldInventory> Worlds;
        [Serialize] public List<SavedWorldInventory> Pipes;
        [Serialize] public Dictionary<int, double> Steam;
        [Serialize] public List<SavedCellInventory> Field;
        [Serialize] public Dictionary<int, double> StoredPower;
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SavedCellInventory
    {
        [Serialize] public int World;
        [Serialize] public Dictionary<string, double> Amounts;
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SavedWorldInventory
    {
        [Serialize] public int World;
        [Serialize] public Dictionary<string, float> Amounts;
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SavedCycle
    {
        [Serialize] public int Cycle;
        [Serialize] public bool IncludesBreathing;
        [Serialize] public int ObservedSlots;
        [Serialize] public bool HasQualifiedCoverage;
        [Serialize] public int ScopeRevision;
        [Serialize] public List<SavedFlow> Flows;
        [Serialize] public List<SavedFlow> Sources;
        [Serialize] public List<SavedHarvest> Harvests;
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SavedFlow
    {
        [Serialize] public int World;
        [Serialize] public string Prefab;
        [Serialize] public string Material;
        [Serialize] public string ConfiguredMaterial;
        [Serialize] public int Flow;
        [Serialize] public double Amount;
        [Serialize] public double UncoveredAmount;
        [Serialize] public int Instance = KPrefabID.InvalidInstanceID;
        [Serialize] public string Recipe;
        [Serialize] public byte[] Coverage;
        [Serialize] public float LastPlusOne;
        [Serialize] public bool EventOnly;
        [Serialize] public bool MissingScope;
        [Serialize] public double[] Amounts;
        [Serialize] public float[] Settlements;

        private static SavedFlow FromKey(MeasurementKey key, SourceMeasurementKey? detail) => new()
        {
            World = key.WorldId, Prefab = key.Building.ToString(),
            Material = key.Material.IsValid ? key.Material.ToString() : "", Flow = (int)key.Flow,
            ConfiguredMaterial = key.ConfiguredMaterial.IsValid ? key.ConfiguredMaterial.ToString() : null,
            Instance = detail?.Instance ?? KPrefabID.InvalidInstanceID, Recipe = detail?.Recipe
        };

        internal static SavedFlow FromTotals(MeasurementKey key, MeasurementTotals totals, SourceMeasurementKey? detail = null)
        {
            var flow = FromKey(key, detail);
            flow.Amount = totals.Amount;
            flow.UncoveredAmount = Math.Max(0, totals.Amount - totals.CoveredAmount);
            flow.Coverage = totals.Coverage.Pack();
            flow.LastPlusOne = totals.Last is { HasTime: true } last ? last.Seconds + 1 : 0;
            flow.EventOnly = totals.EventOnly;
            flow.MissingScope = !totals.HasEvidence;
            return flow;
        }

        internal static SavedFlow FromSeries(MeasurementKey key, MeasurementSeries series, SourceMeasurementKey? detail = null)
        {
            var flow = FromKey(key, detail);
            (flow.Coverage, flow.Amounts, flow.Settlements) = series.Save();
            return flow;
        }

        internal bool TryReadKey(out MeasurementKey key)
        {
            key = default;
            var flow = (MeasuredFlow)Flow;
            if (World < 0 || string.IsNullOrEmpty(Prefab) || !Enum.IsDefined(typeof(MeasuredFlow), flow))
                return false;
            var rule = MeasurementRule.For(flow);
            if ((rule.NeedsMaterial && string.IsNullOrEmpty(Material)) ||
                (!string.IsNullOrEmpty(ConfiguredMaterial) && !rule.Counter.HasValue))
                return false;
            var tag = string.IsNullOrEmpty(Material) ? default : new Tag(Material);
            var configured = string.IsNullOrEmpty(ConfiguredMaterial) ? default : new Tag(ConfiguredMaterial);
            key = new MeasurementKey(World, new Tag(Prefab), tag, flow, configured);
            return true;
        }

        internal bool TryReadTotals(int cycle, int observed, out MeasurementTotals totals)
        {
            totals = default;
            if (!(Amount >= 0 && double.IsFinite(Amount) && UncoveredAmount >= 0 && UncoveredAmount <= Amount))
                return false;
            var coverage = Coverage == null ? MeasurementCoverage.FirstSlots(observed) : MeasurementCoverage.FromBytes(Coverage);
            if (coverage == null || coverage.Slots > observed ||
                (coverage.Slots == 0 && Amount == 0 && (!MissingScope || Coverage == null)))
                return false;
            float elapsed = LastPlusOne >= 1 && LastPlusOne < 1 + PlanningMath.SecondsPerCycle ? LastPlusOne - 1 : -1;
            totals = new MeasurementTotals(Amount, coverage.ForHistory(), Amount > 0 ? new SettlementTime(cycle, elapsed) : null,
                Flow == (int)MeasuredFlow.GeyserOutput && Amount > 0, EventOnly || Coverage == null, Amount - UncoveredAmount);
            return true;
        }
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SavedCheckpoint
    {
        [Serialize] public int Cycle;
        [Serialize] public int ScopeRevision;
        [Serialize] public float Elapsed;
        [Serialize] public int NextSlot;
        [Serialize] public byte[] Coverage;
        [Serialize] public byte[] Rejected;
        [Serialize] public List<SavedSourceLifetime> Lifetimes;
        [Serialize] public List<SavedFlow> Flows;
        [Serialize] public List<SavedFlow> Sources;
        [Serialize] public List<SavedHarvest> Harvests;
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SavedSourceLifetime
    {
        [Serialize] public int Instance;
        [Serialize] public int FirstSlot;
        [Serialize] public int EndSlot;
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SavedHarvest
    {
        [Serialize] public int World;
        [Serialize] public int Instance;
        [Serialize] public string Prefab;
        [Serialize] public string Material;
        [Serialize] public float Seconds;
        [Serialize] public double Amount;
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class SavedView
    {
        [Serialize] public int World = -1;
        [Serialize] public int Tab;
        [Serialize] public int Topic;
        [Serialize] public int Filter;
        [Serialize] public string Resource;
        [Serialize] public int Unit;
        [Serialize] public bool GraphUtilities;
        [Serialize] public bool ExpandedColumns;
        [Serialize] public int LedgerVersion;
        [Serialize] public bool ShowPlants;
        [Serialize] public bool HideAdvice;
        [Serialize] public Dictionary<int, int> AdviceDeferredUntil;
        [Serialize] public int CalculatorMode;
        [Serialize] public Dictionary<string, string> CalculatorInputs = new();
        [Serialize] public List<ClosedGroup> Closed = new();
        [Serialize] public Dictionary<int, string> TrackedByWorld;
    }

    [SerializationConfig(MemberSerialization.OptIn)]
    public sealed class ClosedGroup
    {
        [Serialize] public int World;
        [Serialize] public int Site = -1;
        [Serialize] public string Type;
    }
}
