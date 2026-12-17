using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

namespace OniResourceBalance;

internal sealed class MaterialInputAudit(Tag prefab, int instance, Tag configured)
{
    internal readonly Tag Prefab = prefab;
    internal readonly int Instance = instance;
    internal readonly Tag Configured = configured;
    internal readonly Dictionary<ResourceKey, double> Debits = new();
    internal bool Kilograms = true;
    private readonly MeasurementCoverage coverage = new();
    internal MeasurementTotals? Counter;
    internal double Debited => Debits.Values.Sum();
    internal bool Aligned => Counter is { } counter &&
        (Debits.Count == 0 || counter.Coverage.SameAs(coverage));

    internal void AddDebit(ResourceKey material, MeasurementTotals totals, bool kilograms)
    {
        Debits[material] = Debits.GetValueOrDefault(material) + totals.Amount;
        Kilograms &= kilograms;
        coverage.Include(totals.Coverage);
    }
}

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        private static readonly System.Reflection.FieldInfo ConverterStorage = AccessTools.Field(typeof(ElementConverter), "storage");
        private readonly Dictionary<Tag, Tag[]> registeredInputs = new();

        private static Storage ReadConverterStorage(ElementConverter converter) => ConverterStorage?.GetValue(converter) as Storage;

        private Tag[] RegisteredInputs(Tag tag)
        {
            if (!registeredInputs.TryGetValue(tag, out var candidates))
            {
                var matching = Assets.GetPrefabsWithTag(tag).Where(item => item != null && item.TryGetComponent<Pickupable>(out _))
                    .Select(item => item.PrefabID());
                if (IsNativeMaterial(tag))
                    matching = matching.Append(tag);
                registeredInputs.Add(tag, candidates = matching.Distinct().ToArray());
            }
            return candidates;
        }

        private IEnumerable<(Tag Prefab, ResourceKey Resource)> UnassignedInputs(CycleTotals cycle, int world)
        {
            foreach (var (flow, observation) in cycle.Observations)
            {
                // Legacy category totals preserve the amount, but cannot establish any member's full consumption.
                if (flow.WorldId != world || flow.Flow != MeasuredFlow.ConvertedInput || flow.ConfiguredMaterial.IsValid ||
                    !(observation.Amount > 0) || IsNativeMaterial(flow.Material))
                    continue;
                yield return (flow.Building, GetMaterial(flow.Material).Key);
                foreach (var child in RegisteredInputs(flow.Material))
                {
                    var resource = GetMaterial(child).Key;
                    yield return (flow.Building, resource);
                    if (resource.Unit == FlowUnit.Kilocalories)
                        yield return (flow.Building, ResourceKey.FoodEnergy);
                }
            }
        }

        private void AddConfiguredInput(WorldReport report, FlowSource source, Storage storage, Tag tag, double quantity,
            MeasuredFlow flow, bool compare)
        {
            if (!tag.IsValid || !(quantity > 0 && double.IsFinite(quantity)))
                return;
            bool byMass = flow == MeasuredFlow.ConvertedInput;
            var candidates = RegisteredInputs(tag);
            if (candidates.Length == 1 && candidates[0] == tag)
            {
                AddMaterial(report, source, tag, quantity, false, byMass: byMass, compare: compare);
                return;
            }

            // The enabled recipe has one input budget. Use matching stacks in native storage order.
            var stocked = new Dictionary<Tag, double>();
            double remaining = quantity;
            if (storage != null)
                foreach (var item in storage.items)
                {
                    if (item == null || !item.HasTag(tag) || !item.TryGetComponent<PrimaryElement>(out var primary))
                        continue;
                    var material = item.PrefabID();
                    double available = byMass ? primary.Mass : primary.Units;
                    if (!material.IsValid || !(available > 0 && double.IsFinite(available)))
                        continue;
                    double used = Math.Min(available, remaining);
                    stocked[material] = stocked.GetValueOrDefault(material) + used;
                    remaining -= used;
                    if (remaining <= 0)
                        break;
                }

            var route = stocked;
            if (route.Count > 0)
            {
                var evidence = source.WithBasis(source.Basis | PlanBasis.CurrentConditions)
                    .WithDetail(GameText.Tr("按本机当前库存构成分摊", "Allocated by current stock in this machine"));
                double total = route.Values.Sum();
                foreach (var (material, used) in route)
                    AddMaterial(report, evidence, material, quantity * (used / total), false, byMass: byMass, compare: compare);
                return;
            }

            if (candidates.Length <= 1)
            {
                AddMaterial(report, source, candidates.Length == 1 ? candidates[0] : tag, quantity, false,
                    byMass: byMass, compare: compare);
                return;
            }

            var group = GameText.Label(tag.ToString());
            AddMaterial(report, source.WithDetail(GameText.Tr("共享配方用量，由任一可用材料承担",
                "Shared recipe demand fulfilled by any eligible material")), tag, quantity, false, byMass: byMass, compare: compare);
            string option = GameText.Tr($"可替代供料 · 共用{group}的用量", $"Eligible alternative · shares the {group} demand");
            if (source.Option.Length > 0)
                option = source.Option + " · " + option;
            foreach (var candidate in candidates.GroupBy(material => GetMaterial(material).Key).Select(matches => matches.First()))
                AddMaterial(report, source.WithOption(option).WithBasis(source.Basis & ~PlanBasis.UnfundedCapacity), candidate, quantity, false, byMass: byMass, compare: compare,
                    rollupFoodEnergy: false);
        }

        private void ReadInputAudits(WorldHistory report, CycleTotals cycle)
        {
            var audits = new Dictionary<(Tag Prefab, int Instance, Tag Configured, MeasuredFlow Counter), MaterialInputAudit>();
            foreach (var (flow, totals) in cycle.Observations)
                Add(flow, KPrefabID.InvalidInstanceID, totals);
            foreach (var (source, totals) in cycle.Sources)
                Add(source.Flow, source.Instance, totals);
            report.InputAudits.AddRange(audits.Values.Where(audit => audit.Counter.HasValue));

            void Add(MeasurementKey flow, int instance, MeasurementTotals totals)
            {
                if (flow.WorldId != report.Id)
                    return;
                bool isCounter = flow.Flow is MeasuredFlow.ConverterInputCounter or MeasuredFlow.FuelInputCounter;
                var configured = isCounter ? flow.Material : flow.ConfiguredMaterial;
                if (!configured.IsValid)
                    return;
                var counter = isCounter ? flow.Flow : MeasurementRule.CounterFor(flow.Flow);
                var key = (flow.Building, instance, configured, counter);
                if (!audits.TryGetValue(key, out var audit))
                    audits.Add(key, audit = new MaterialInputAudit(flow.Building, instance, configured));
                if (isCounter)
                    audit.Counter = totals;
                else
                {
                    var material = GetMaterial(flow.Material);
                    audit.AddDebit(material.Key, totals, counter == MeasuredFlow.ConverterInputCounter || material.KgPerUnit == 1);
                }
            }
        }
    }
}
