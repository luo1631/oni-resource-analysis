using System;
using System.Collections.Generic;
using System.Linq;

namespace OniResourceBalance;

// One variable represents a fraction of a native machine's time, or a
// fraction of an independent biological/vent yield. Co-products stay together.
internal sealed class SupplyRoute(FlowSource source, double credited = 0, double batches = 0,
    double energy = 0)
{
    internal readonly FlowSource Source = source;
    internal readonly double Credited = credited, Batches = batches, Energy = energy;
    internal ResourceKey[] Piped = Array.Empty<ResourceKey>();
    internal readonly Dictionary<ResourceKey, double> Inputs = new(), Outputs = new();
    internal double Dormancy;
    internal object SharedTime = batches > 0 ? source.Entity : null;
    internal bool Valid = true;

    internal void Add(ResourceKey key, double quantity, bool output)
    {
        if (string.IsNullOrEmpty(key.Id) || !(quantity > 0) || !double.IsFinite(quantity))
        {
            Valid = false;
            return;
        }
        var terms = output ? Outputs : Inputs;
        terms[key] = terms.GetValueOrDefault(key) + quantity;
    }

    internal static SupplyRoute Vent(FlowSource source, ResourceKey key, double amount, double off)
    {
        var result = new SupplyRoute(source, 1) { Dormancy = off };
        result.Add(key, amount, true);
        return result;
    }
}

internal sealed partial class SupplyStudy
{
    private enum Mode { Steady, Stocks, Imports }
    private const double Epsilon = 1e-7;
    internal ResourceKey Target;
    internal int Horizon;
    internal double Demand, InternalDemand, Output, Runway, Supported, Load;
    internal bool TrialTarget, StartupUnverified;
    internal double Battery, ReplacedLoad;
    internal readonly Dictionary<SupplyRoute, double> StockDispatch = new(), RecurringDispatch = new();
    internal readonly Dictionary<ResourceKey, double> UsedStock = new();
    internal double StockLoad, RecurringLoad;
    private double Export => Demand - InternalDemand;
    internal bool Complete, HasCycle, NoDemand, Uncertain, NoModel, TooLarge;
    internal readonly List<SupplyRoute> Routes = new();
    internal readonly List<ResourceKey> Materials = new();
    internal readonly Dictionary<ResourceKey, double> Competition = new(), Imports = new(), Excess = new(),
        Unmodeled = new(), Draw = new(), Startup = new(), Buffers = new();
    internal readonly Dictionary<SupplyRoute, double> Dispatch = new();
    internal readonly HashSet<ResourceKey> MissingStock = new(), Depleted = new();
    internal readonly HashSet<SupplyRoute> AtCapacity = new();
    internal bool Meets => Complete && Output + Epsilon * Math.Max(1, Demand) >= Demand;
    private readonly Dictionary<ResourceKey, double> stocks = new();

    internal double? Reserve(ResourceKey key) => stocks.TryGetValue(key, out var amount) ? amount : null;
    internal readonly Dictionary<ResourceKey, double> FromTiles = new();

    // Pool identical orders before rounding. Counts are workload estimates,
    // independent of the continuous material balance and shared machine time.
    internal double WholeBatches(IEnumerable<KeyValuePair<SupplyRoute, double>> orders)
    {
        double total = orders.Sum(p => p.Key.Batches * p.Value) * Horizon;
        // Native rates originate in floats. A tiny overshoot of a whole
        // order must not add another shift, even over a long horizon.
        double whole = Math.Floor(total);
        return total - whole <= 1e-5 && PlanningMath.NearlyEqual(total, whole)
            ? whole : Math.Ceiling(total);
    }

    internal static SupplyStudy Analyze(WorldReport world, ResourceKey target, int horizon, int percent = 100, int fieldPercent = 0)
    {
        var s = new SupplyStudy { Target = target, Horizon = horizon };
        if (!world.Resources.TryGetValue(target, out var row) || horizon < 1 || percent <= 0 || fieldPercent is < 0 or > 100)
            return s;
        var producers = world.Producers;
        var seen = new HashSet<ResourceKey>();
        var stack = new HashSet<ResourceKey>();
        var added = new HashSet<SupplyRoute>();
        void Upstream(ResourceKey key)
        {
            if (s.TooLarge) return;
            if (stack.Contains(key)) s.HasCycle = true;
            if (!seen.Add(key)) return;
            if (seen.Count > 96) { s.TooLarge = true; return; }
            stack.Add(key);
            s.Materials.Add(key);
            foreach (var route in producers[key])
            {
                if (added.Add(route))
                {
                    if (added.Count > 4096) { s.TooLarge = true; return; }
                    s.Routes.Add(route);
                }
                foreach (var input in route.Inputs.Keys) Upstream(input);
            }
            stack.Remove(key);
        }
        Upstream(target);
        if (s.TooLarge || !s.GroupRoutes()) { s.TooLarge = true; return s; }
        s.NoModel = s.Routes.Count == 0;
        foreach (var key in s.Materials)
        {
            var data = world.Resources.GetValueOrDefault(key);
            if (key == ResourceKey.Electricity && world.Stocks?.Read(key).Now is double stored && stored >= 0 && double.IsFinite(stored))
                s.stocks[key] = s.Battery = stored;
            else if (data?.AvailableStock is double stock && double.IsFinite(stock) && stock >= 0)
                s.stocks[key] = stock;
            else if (key.Unit != FlowUnit.Kilojoules) s.MissingStock.Add(key);
            // Hypothetical recovery is a one-time inventory. The steady state
            // and imported feed requirements cannot use it as production.
            if (fieldPercent > 0 && world.AmbientGasStock?.GetValueOrDefault(key) is double amount && amount > 0 && double.IsFinite(amount))
            {
                s.FromTiles[key] = amount * fieldPercent / 100;
                s.stocks[key] = s.stocks.GetValueOrDefault(key) + s.FromTiles[key];
                s.MissingStock.Remove(key);
            }
            double outside = (data?.Totals.Consumed ?? 0) - s.Routes.Sum(r => r.Inputs.GetValueOrDefault(key) * r.Credited);
            double otherOutput = (data?.Totals.Produced ?? 0) - s.Routes.Sum(r => r.Outputs.GetValueOrDefault(key) * r.Credited);
            if (otherOutput > Epsilon) s.Unmodeled[key] = otherOutput;
            if (key == target)
            {
                s.Demand = DemandFor(target, row.Totals.Consumed, world.CrewCalories, percent);
                if (target == ResourceKey.Electricity)
                {
                    // Replace the matched machines' baseline draw once. Their
                    // actual scheduled load belongs on the energy balance row.
                    var powered = s.Routes.Where(r => r.Energy > 0 && r.Source.Entity != null)
                        .Select(r => r.Source.Entity).ToHashSet();
                    s.ReplacedLoad = Math.Min(row.Totals.Consumed, row.Sources.Where(p => p.Key.Option == "" &&
                        p.Key.Entity != null && powered.Contains(p.Key.Entity)).Sum(p => p.Value.Consumed));
                    s.Demand = Math.Max(0, row.Totals.Consumed - s.ReplacedLoad) * percent / 100;
                    outside -= s.ReplacedLoad;
                }
                s.InternalDemand = Math.Max(0, s.Demand - Math.Max(0, outside * percent / 100));
            }
            else if (outside > Epsilon) s.Competition[key] = outside;
            if (data == null || data.HasUnknownConsumption || data.HasUnknownProduction) s.Uncertain = true;
        }
        // A product without an identified sink can be tested at its own
        // reported capacity. This is a scenario, not colony demand.
        if (s.Demand <= Epsilon && !s.NoModel)
        {
            s.Demand = s.Routes.GroupBy(r => r.SharedTime ?? r)
                .Sum(g => g.Max(r => r.Outputs.GetValueOrDefault(target))) * percent / 100;
            s.TrialTarget = true;
        }
        if (!(s.Demand > Epsilon) || !double.IsFinite(s.Demand))
        {
            s.NoDemand = true;
            return s;
        }
        if (s.NoModel) return s;
        if (!s.Optimize(Mode.Steady)) return s;
        s.Complete = true;
        foreach (var entry in s.Dispatch) s.RecurringDispatch.Add(entry.Key, entry.Value);
        s.RecurringLoad = s.Load;
        if (s.Meets)
        {
            s.Runway = horizon;
            foreach (var entry in s.Dispatch) s.StockDispatch.Add(entry.Key, entry.Value * horizon);
            s.StockLoad = s.Load * horizon;
        }
        else if (!s.Optimize(Mode.Stocks) || !s.Optimize(Mode.Imports))
        {
            s.Complete = false;
            return s;
        }
        s.CheckStartup(world);
        return s;
    }

    // All balances are per cycle except Stocks, whose variables count total
    // machine cycles during the interval. Stock is available once, never per day.
    private bool Optimize(Mode mode)
    {
        bool finite = mode == Mode.Stocks, assisted = mode == Mode.Imports;
        int goal = groups.Count;
        int count = goal + 1 + (assisted ? Materials.Count - 1 : 0);
        var program = new SupplyProgram(count);
        var materialRows = new Dictionary<ResourceKey, int>();
        var stationRows = new Dictionary<int, SupplyRoute[]>();
        var avoidIntermediate = new double[count];
        var avoidOutside = new double[count];
        var minimizeWork = new double[count];
        var maximize = new double[count];
        var scales = new double[Materials.Count];
        var balanceRows = new List<double[]>();
        var limit = new double[count];
        limit[goal] = maximize[goal] = 1;
        program.Bound(limit, finite ? Horizon : 1);
        program.Maximize(maximize);
        for (int k = 0; k < Materials.Count; k++)
        {
            var key = Materials[k];
            var row = new double[count];
            double scale = k == 0 ? Demand : 0;
            for (int j = 0; j < goal; j++)
            {
                var route = groups[j][0];
                row[j] = route.Inputs.GetValueOrDefault(key) - route.Outputs.GetValueOrDefault(key);
                if (key == ResourceKey.Electricity && Target == key && !route.Inputs.ContainsKey(key))
                    row[j] += route.Energy;
                scale = Math.Max(scale, Math.Abs(row[j]));
            }
            scales[k] = scale = Math.Max(1e-8, scale);
            for (int j = 0; j < goal; j++) row[j] /= scale;
            if (k == 0) row[goal] = Export / scale;
            else if (assisted)
            {
                // Prefer bringing raw inputs to a chain over bypassing an
                // existing transformation. Never import the target itself.
                row[goal + k] = -1;
                if (Routes.Any(r => r.Outputs.ContainsKey(key))) avoidIntermediate[goal + k] = -1;
                avoidOutside[goal + k] = -1;
            }
            if (finite) balanceRows.Add((double[])row.Clone());
            materialRows[key] = program.Bound(row, finite ? stocks.GetValueOrDefault(key) / scale : 0);
        }
        // Count actual internal use towards the gross target. Asking for the
        // same material again as a net export would double-charge the loop.
        if (InternalDemand > Epsilon)
        {
            var service = new double[count];
            service[goal] = 1;
            for (int j = 0; j < goal; j++)
                service[j] = -groups[j][0].Inputs.GetValueOrDefault(Target) / InternalDemand;
            program.Bound(service, 0);
        }
        var indexed = groups.Select((items, index) => (route: items[0], index));
        foreach (var group in indexed.GroupBy(x => x.route.SharedTime ?? x.route))
        {
            var row = new double[count];
            foreach (var (route, index) in group)
            {
                row[index] = 1;
                minimizeWork[index] = -1;
            }
            int parallel = groups[group.First().index].Count;
            if (finite) row[goal] = -parallel;
            stationRows.Add(program.Bound(row, finite ? 0 : parallel), group.SelectMany(x => groups[x.index]).ToArray());
        }
        if (assisted)
        {
            program.Maximize(avoidIntermediate);
            program.Maximize(avoidOutside);
        }
        program.Maximize(minimizeWork);
        var solution = program.Solve();
        if (solution == null) return false;
        if (finite)
        {
            Runway = solution[goal];
            for (int k = 0; k < Materials.Count; k++)
            {
                double debit = 0;
                for (int j = 0; j <= goal; j++) debit += balanceRows[k][j] * solution[j];
                if (debit * scales[k] > Epsilon) UsedStock[Materials[k]] = debit * scales[k];
            }
            foreach (var (route, duration) in Expand(solution, Runway))
            {
                StockDispatch[route] = duration;
                StockLoad += route.Energy * duration;
            }
            if (Runway + Epsilon < Horizon)
                foreach (var (key, index) in materialRows)
                    if (program.Prices[index] > Epsilon && stocks.GetValueOrDefault(key) > Epsilon)
                        Depleted.Add(key);
            return true;
        }
        if (assisted)
        {
            for (int k = 1; k < Materials.Count; k++)
            {
                double quantity = solution[goal + k] * scales[k];
                if (quantity > Epsilon) Imports[Materials[k]] = quantity;
            }
        }
        else Output = solution[goal] * Demand;
        Supported = solution[goal] * Demand;
        AtCapacity.Clear();
        if (Supported + Epsilon < Demand)
            foreach (var (index, group) in stationRows)
                if (program.Prices[index] > Epsilon)
                    foreach (var r in group) AtCapacity.Add(r);
        Dispatch.Clear();
        Excess.Clear();
        Draw.Clear();
        Load = 0;
        foreach (var (route, rate) in Expand(solution))
        {
            Dispatch[route] = rate;
            Load += route.Energy * rate;
            foreach (var (key, value) in route.Inputs)
                Draw[key] = Draw.GetValueOrDefault(key) + value * rate;
            foreach (var (key, value) in route.Outputs)
                Excess[key] = Excess.GetValueOrDefault(key) + value * rate;
        }
        foreach (var key in Excess.Keys.ToArray())
        {
            double net = Excess[key] - Draw.GetValueOrDefault(key) - (key == Target ? Export * solution[goal] : 0);
            if (key == Target && key == ResourceKey.Electricity) net -= Load;
            if (net <= Epsilon) Excess.Remove(key);
            else Excess[key] = net;
        }
        return true;
    }

    private void CheckStartup(WorldReport world)
    {
        var ready = new HashSet<ResourceKey>(Imports.Keys);
        var pending = Dispatch.Keys.ToList();
        bool changed;
        do
        {
            changed = false;
            foreach (var route in pending.ToArray())
            {
                bool CanStart(KeyValuePair<ResourceKey, double> part) => ready.Contains(part.Key) ||
                    (route.Batches > 0 ? stocks.GetValueOrDefault(part.Key) + Epsilon >= part.Value / route.Batches :
                        stocks.GetValueOrDefault(part.Key) > Epsilon);
                if (!route.Inputs.All(CanStart)) continue;
                pending.Remove(route);
                ready.UnionWith(route.Outputs.Keys);
                changed = true;
            }
        } while (changed);
        foreach (var route in pending)
            foreach (var (key, value) in route.Inputs)
                if (!ready.Contains(key))
                {
                    double minimum = route.Batches > 0 ? value / route.Batches : 0;
                    double gap = Math.Max(0, minimum - stocks.GetValueOrDefault(key));
                    if (minimum > 0 && gap <= Epsilon || minimum == 0 && stocks.GetValueOrDefault(key) > Epsilon) continue;
                    Startup[key] = Math.Max(gap, Startup.GetValueOrDefault(key));
                }

        if (HasCycle && Startup.Count == 0) CheckBatchSeeds();
        CheckReserves(world);
    }

    // The mean flow can cover demand while two synchronous harvests still
    // leave a long gap. Debit consumption before crediting the harvest.
    internal static double? HarvestReserve(int horizon, double draw,
        IEnumerable<(double First, double Every, double Rate)> crops)
    {
        var calendar = new List<(double Time, double Yield)>();
        foreach (var (first, interval, rate) in crops)
        {
            if (first < 0 || !(interval > 0) || !(rate > 0) || !double.IsFinite(first + interval + rate)) return null;
            for (double time = first; time < horizon; time += interval)
            {
                if (calendar.Count >= 8192) return null;
                calendar.Add((time, rate * interval));
            }
        }
        double reserve = 0, received = 0;
        foreach (var (time, amount) in calendar.OrderBy(e => e.Time))
        {
            reserve = Math.Max(reserve, time * draw - received);
            received += amount;
        }
        return Math.Max(reserve, horizon * draw - received);
    }

    private void CheckReserves(WorldReport world)
    {
        foreach (var key in Dispatch.Keys.SelectMany(r => r.Outputs.Keys).Distinct())
        {
            double use = Draw.GetValueOrDefault(key) + (key == Target ? Export * Supported / Demand : 0);
            if (use <= Epsilon) continue;
            var suppliers = Dispatch.Keys.Where(r => r.Outputs.ContainsKey(key)).ToArray();
            var crops = new List<(double First, double Every, double Rate)>();
            double ventRate = 0, off = 0;
            foreach (var route in suppliers)
            {
                double output = route.Outputs[key] * Dispatch[route];
                if (route.Dormancy > 0)
                {
                    ventRate += output;
                    off = Math.Max(off, route.Dormancy);
                    continue;
                }
                var plant = route.Source.Entity;
                if ((route.Source.Basis & PlanBasis.TimedHarvest) == 0) continue;
                if (plant == null || !world.HarvestTimings.TryGetValue(plant, out var times) || times.Count != 1)
                { Uncertain = true; continue; }
                var timing = times[0];
                var first = plant.GetComponent<HarvestDesignatable>()?.HarvestWhenReady == false ?
                    timing.NaturalHarvestIn : timing.RipeIn;
                if (timing.Stalled || first == null || timing.Interval == null)
                { Uncertain = true; continue; }
                crops.Add((first.Value, timing.Interval.Value, output));
            }
            if (ventRate > 0 && suppliers.Length == 1)
                Buffers[key] = Math.Min(use, ventRate) * off;
            else if (ventRate > 0) Uncertain = true;
            if (crops.Count == 0) continue;
            if (crops.Count != suppliers.Length) { Uncertain = true; continue; }
            double? reserve = HarvestReserve(Horizon, Math.Min(use, crops.Sum(c => c.Rate)), crops);
            if (reserve == null) Uncertain = true;
            else if (reserve > Epsilon) Buffers[key] = reserve.Value;
        }
    }
}
