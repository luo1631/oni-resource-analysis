using System;
using System.Collections.Generic;
using System.Linq;

namespace OniResourceBalance;

internal sealed partial class SupplyStudy
{
    private readonly List<List<SupplyRoute>> groups = new();
    internal int SolverColumns => groups.Count;

    internal static double DemandFor(ResourceKey target, double basic, double meals, int percent) =>
        target == ResourceKey.FoodEnergy
        ? basic + Math.Min(basic, Math.Max(0, meals)) * (percent / 100d - 1)
        : basic * percent / 100;

    // Columns may share a time bound only when their individual bounds
    // are independent. Alternative recipes on a station stay independent
    // columns in one original shared constraint. Preserve all entities.
    private bool GroupRoutes()
    {
        var shared = Routes.Where(r => r.SharedTime != null).GroupBy(r => r.SharedTime)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        static bool Same(Dictionary<ResourceKey, double> a, Dictionary<ResourceKey, double> b) =>
            a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var value) && p.Value == value);
        bool Eligible(SupplyRoute r) => (r.SharedTime == null || !shared.Contains(r.SharedTime)) &&
            r.Dormancy == 0 && (r.Source.Basis & PlanBasis.TimedHarvest) == 0;
        foreach (var route in Routes)
        {
            List<SupplyRoute> pool = null;
            if (Routes.Count > 160 && Eligible(route))
            {
                foreach (var g in groups)
                {
                    var first = g[0];
                    if (Eligible(first) && first.Energy == route.Energy && first.Batches == route.Batches &&
                        first.Source.PrefabId == route.Source.PrefabId && first.Source.Recipe == route.Source.Recipe &&
                        first.Source.Basis == route.Source.Basis && first.Piped.SequenceEqual(route.Piped) &&
                        Same(first.Inputs, route.Inputs) && Same(first.Outputs, route.Outputs))
                    { pool = g; break; }
                }
            }
            if (pool == null) groups.Add(new() { route });
            else pool.Add(route);
            if (groups.Count > 160) return false;
        }
        return true;
    }

    private IEnumerable<(SupplyRoute Route, double Share)> Expand(double[] solution, double limit = 1)
    {
        for (int i = 0; i < groups.Count; i++)
        {
            if (solution[i] < 1e-10) continue;
            // Sequentially fill identical slots so a single first batch
            // does not appear to run on hundreds of machines at once.
            double left = solution[i];
            foreach (var route in groups[i])
            {
                double amount = Math.Min(limit, left);
                if (amount > 1e-10) yield return (route, amount);
                left -= amount;
                if (left <= 1e-10) break;
            }
        }
    }

    // Check actual debits before the first output. A positive seed cannot
    // start two batches at once. Never turn a search limit into an outage.
    private void CheckBatchSeeds()
    {
        var ready = new HashSet<ResourceKey>(Imports.Keys);
        var pending = Dispatch.Keys.ToList();
        bool changed;
        do
        {
            changed = false;
            foreach (var r in pending.ToArray())
                if (r.Inputs.Keys.All(ready.Contains))
                {
                    pending.Remove(r);
                    ready.UnionWith(r.Outputs.Keys);
                    changed = true;
                }
        } while (changed);
        // Peel downstream-only consumers. They do not participate in ignition.
        do
        {
            var required = pending.SelectMany(r => r.Inputs.Keys).ToHashSet();
            changed = pending.RemoveAll(r => !r.Outputs.Keys.Any(required.Contains)) > 0;
        } while (changed);
        if (pending.Count == 0) return;
        if (pending.Count > 10 || pending.Any(r => r.Batches <= 0))
        { StartupUnverified = true; return; }
        var materials = pending.SelectMany(r => r.Inputs.Keys).Where(k => !ready.Contains(k)).Distinct().ToArray();
        if (materials.Any(MissingStock.Contains)) { StartupUnverified = true; return; }
        var start = materials.Select(k => stocks.GetValueOrDefault(k)).ToArray();
        var need = pending.Select(r => materials.Select(k => r.Inputs.GetValueOrDefault(k) / r.Batches).ToArray()).ToArray();
        var credit = pending.Select(r => materials.Select(k => r.Outputs.GetValueOrDefault(k) / r.Batches).ToArray()).ToArray();
        var queue = new Queue<(int Used, double[] Stock, int Depth)>();
        var visited = new HashSet<string>();
        queue.Enqueue((0, start, 0));
        int goal = (1 << pending.Count) - 1;
        bool limited = false;
        int deepest = -1;
        var missing = new Dictionary<ResourceKey, double>();
        while (queue.Count > 0)
        {
            var (used, stock, depth) = queue.Dequeue();
            if (used == goal) return;
            if (depth >= 3 * pending.Count || visited.Count >= 512) { limited = true; continue; }
            string id = used + "/" + string.Join("/", stock.Select(x => Math.Round(x, 8).ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
            if (!visited.Add(id)) continue;
            bool moved = false;
            var blocked = new Dictionary<ResourceKey, double>();
            for (int j = 0; j < pending.Count; j++)
            {
                bool canStart = true;
                for (int k = 0; k < materials.Length; k++)
                {
                    double deficit = need[j][k] - stock[k];
                    if (deficit <= Epsilon) continue;
                    canStart = false;
                    if ((used & (1 << j)) == 0 && (!blocked.TryGetValue(materials[k], out var old) || deficit < old))
                        blocked[materials[k]] = deficit;
                }
                if (!canStart) continue;
                var next = new double[materials.Length];
                for (int k = 0; k < next.Length; k++) next[k] = stock[k] - need[j][k] + credit[j][k];
                queue.Enqueue((used | (1 << j), next, depth + 1));
                moved = true;
            }
            if (!moved && depth > deepest) { deepest = depth; missing = blocked; }
        }
        if (limited || missing.Count == 0) StartupUnverified = true;
        else foreach (var entry in missing) Startup[entry.Key] = entry.Value;
    }
}
