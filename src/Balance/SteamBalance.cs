using System;
using System.Collections.Generic;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal static class SteamBalance
{
    internal static readonly Tag Material = SimHashes.Steam.CreateTag();
    internal static readonly ResourceKey Resource = new(Material.ToString(), FlowUnit.Kilograms);
    internal static readonly Tag Source = new("OniResourceBalance.SteamBalance");
    internal static string Name => Tr("环境蒸汽净变动", "Net environmental steam change");

    internal static void ReadInventory(WorldHistory report, IEnumerable<NativeInventoryBoundary> history)
    {
        foreach (var boundary in history)
            if (boundary.Seconds.HasValue && boundary.Steam != null &&
                boundary.Steam.TryGetValue(report.Id, out double mass) && mass >= 0 && double.IsFinite(mass))
                report.SteamStock[boundary.Cycle] = mass;
    }

    internal static (double Opening, double Closing)? Inventory(WorldHistory report, int cycle) =>
        report.SteamStock.TryGetValue(cycle, out double opening) && report.SteamStock.TryGetValue(cycle + 1, out double closing)
            ? (opening, closing) : null;

    internal static double? Estimate(WorldHistory report, CycleTotals cycle, DailyMeasurement produced, DailyMeasurement consumed)
    {
        if (!cycle.IsComplete || produced?.HasGap == true || consumed?.HasGap == true ||
            Inventory(report, cycle.Cycle) is not { } stock ||
            stock.Opening == 0 && stock.Closing == 0 && produced == null && consumed == null)
            return null;
        // Steam moving between tiles, pipes, storage and canisters changes no world-wide steam inventory.
        return PlanningMath.NetFlow(stock.Closing + (consumed?.Amount ?? 0), stock.Opening + (produced?.Amount ?? 0));
    }

    internal static void Plan(WorldReport report, int cycle)
    {
        if (!report.Resources.TryGetValue(Resource, out var steam) ||
            !steam.Sources.Any(entry => entry.Key.Option.Length == 0 && entry.Value.Consumed > 0 &&
                entry.Key.Entity != null && entry.Key.Entity.TryGetComponent<SteamTurbine>(out _)))
            return;

        var source = new FlowSource(Source.ToString(), Name, prefabId: Source.ToString(), basis: PlanBasis.CurrentConditions);
        report.AddUnquantifiedOutput(Resource, source.WithDetail(Tr("环境蒸发与冷凝的稳定速率缺少公式。上周期库存对账另列。",
            "No stable evaporation or condensation formula. See the previous cycle stock reconciliation.")));
    }
}
