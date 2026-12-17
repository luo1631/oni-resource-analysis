using System;
using System.Collections.Generic;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        private const double FlowTolerance = 1e-7;
        private const int ProjectionPasses = 48;

        private readonly struct MaterialFlow(ResourceKey key, double amount)
        {
            internal readonly ResourceKey Key = key;
            internal readonly double Amount = amount;
        }

        private sealed class RepeatingRecipe(ComplexFabricator building, FlowSource source, double seconds,
            MaterialFlow[] inputs, MaterialFlow[] outputs)
        {
            internal readonly ComplexFabricator Building = building;
            internal readonly FlowSource Source = source;
            internal readonly double Seconds = seconds;
            internal readonly MaterialFlow[] Inputs = inputs;
            internal readonly MaterialFlow[] Outputs = outputs;
        }

        private sealed class SustainedProcess(FlowSource source, MaterialFlow[] inputs, MaterialFlow[] outputs,
            bool established = false, EnergyConsumer load = null, double duty = 0,
            SupplyDemand[] demands = null, bool compare = false, double maximumRate = 1, double batchesPerCycle = 0)
        {
            internal readonly FlowSource Source = source;
            internal readonly MaterialFlow[] Inputs = inputs;
            internal readonly MaterialFlow[] Outputs = outputs;
            internal readonly bool Established = established;
            internal readonly EnergyConsumer Load = load;
            internal readonly double Duty = duty;
            internal readonly SupplyDemand[] Demands = demands;
            internal readonly bool Compare = compare;
            internal readonly double MaximumRate = maximumRate;
            internal readonly double BatchesPerCycle = batchesPerCycle;

            // Pipe delivery has its own budget. Split once, before iterating the production plan.
            internal readonly MaterialFlow[] WorldSupply = demands == null ? inputs :
                inputs.Where(input => !demands.Any(demand => demand.ByPipe && demand.Resource == input.Key)).ToArray();
        }

        private readonly List<RepeatingRecipe> repeatingRecipes = new();
        private readonly List<SustainedProcess> sustainedProcesses = new();

        private bool RegisterRepeatingRecipe(ComplexFabricator fabricator, FlowSource source, ComplexRecipe recipe, double seconds)
        {
            if (source.Option.Length > 0 || recipe.consumedHEP > 0 || recipe.ingredients.Any(input => input.doNotConsume) ||
                !TryReadMaterials(recipe.ingredients, out var inputs) || !TryReadMaterials(recipe.results, out var outputs))
                return false;

            // The native catalog expands alternative ingredients into separately queued recipe IDs.
            repeatingRecipes.Add(new RepeatingRecipe(fabricator, source, seconds, inputs, outputs));
            return true;
        }

        private bool TryReadMaterials(ComplexRecipe.RecipeElement[] elements, out MaterialFlow[] flows)
        {
            var materials = elements.Select(element =>
            {
                var material = GetMaterial(element.material);
                return new MaterialFlow(material.Key, material.Amount(element.amount, false));
            }).ToArray();
            flows = SumMaterials(materials);
            return materials.Length > 0 && elements.All(element => !element.inheritElement) && materials.All(flow =>
                !string.IsNullOrEmpty(flow.Key.Id) && flow.Amount > 0 && double.IsFinite(flow.Amount) && IsNativeResource(flow.Key));
        }

        internal void ApplySustainedProduction(WorldReport report, WorldInventory inventory = null)
        {
            LinkOperatingRecipes(report);
            var processes = sustainedProcesses.ToArray();
            if (repeatingRecipes.Count == 0 && processes.Length == 0)
                return;

            var ordered = OrderByInput();
            var initial = InitialProcessRates(report, inventory, processes);
            var baseline = report.Resources.ToDictionary(item => item.Key,
                item => item.Value.Totals.Net - item.Value.UnsupportedOutput - item.Value.UnfundedInput);
            var stations = repeatingRecipes.GroupBy(recipe => recipe.Building).ToArray();
            var limits = new Dictionary<RepeatingRecipe, double>();
            foreach (var station in stations)
            {
                double capacity = PlanningMath.SecondsPerCycle / station.Sum(recipe => recipe.Seconds);
                foreach (var recipe in station)
                    limits.Add(recipe, capacity);
            }
            var (delivered, proportions) = Project(baseline, ordered, processes, initial, limits);

            for (int i = 0; i < processes.Length; i++)
            {
                var process = processes[i];
                double rate = proportions[i];
                var supply = Tr($"当前供料支持 {rate:P1} 配置产能", $"Current feed supports {rate:P1} of configured capacity");
                var source = process.Source.WithDetail(process.Source.Detail.Length == 0 ? supply : process.Source.Detail + " · " + supply);
                RegisterSupplyRoute(report, source, process.Inputs, process.Outputs, process.MaximumRate,
                    (source.Basis & PlanBasis.TimedHarvest) != 0 ? 1 : rate,
                    process.Load, process.Duty, process.BatchesPerCycle, process.Demands);
                if ((source.Basis & PlanBasis.TimedHarvest) != 0)
                {
                    // Keep the plant's native cycle visible. Downstream machines receive only the supported yield.
                    WriteFlows(report, source, process.Inputs, process.Outputs, 1, process.Compare);
                    RecordUnsupportedOutput(report, process.Outputs, 1 - rate);
                }
                else
                    WriteProjectedOperation(report, source, process.Inputs, process.Outputs, rate, 1, process.Compare);
                AddSustainedPower(report, source, process.Load, process.Duty * rate);
            }

            foreach (var station in stations)
            {
                var totalInputs = new Dictionary<ResourceKey, (double Capacity, double Planned)>();
                foreach (var recipe in station)
                {
                    double rotation = limits[recipe];
                    double supplied = delivered.GetValueOrDefault(recipe);
                    double capacity = Math.Max(rotation, supplied);
                    // A station is one shared time budget even when several orders
                    // have different batch sizes, co-products or idle time.
                    double batches = PlanningMath.SecondsPerCycle / recipe.Seconds;
                    RegisterSupplyRoute(report, recipe.Source, recipe.Inputs, recipe.Outputs, batches, supplied,
                        recipe.Building.GetComponent<EnergyConsumer>(), 1 / batches, batchesPerCycle: batches);
                    string Batch(MaterialFlow[] flows) => string.Join(" + ", flows.Select(flow =>
                        $"{Label(flow.Key.Id)} {flow.Amount:0.####} {UnitSymbol(flow.Key.Unit)}"));
                    string suppliers = string.Join("；", recipe.Inputs.Select(input =>
                    {
                        var producers = report.Resources.TryGetValue(input.Key, out var row)
                            ? row.Sources.Where(entry => entry.Key.Option.Length == 0 && entry.Value.Produced > 0)
                                .Select(entry => entry.Key.Name) : Enumerable.Empty<string>();
                        var names = producers.Concat(ordered.Where(other => other.Outputs.Any(flow => flow.Key == input.Key))
                            .Select(other => other.Source.Name)).Distinct().ToArray();
                        return Label(input.Key.Id) + " ← " + (names.Length > 0 ? string.Join(" / ", names) :
                            Tr("无已识别的持续产源", "No identified recurring source"));
                    }));
                    string redistribution = supplied > rotation + FlowTolerance
                        ? Tr($"\n已用其他订单空出的工时 · 全部有料时轮转 {rotation:0.####} 批/周期",
                            $"\nUses time freed by other orders · {rotation:0.####} batches/cycle when all orders are supplied")
                        : "";
                    var source = recipe.Source.WithDetail(Tr(
                        $"每批 {Batch(recipe.Inputs)} → {Batch(recipe.Outputs)}\n供料支持 {supplied:0.####} 批/周期 · 工时上限 {capacity:0.####} 批/周期",
                        $"Per batch {Batch(recipe.Inputs)} → {Batch(recipe.Outputs)}\nFeed supports {supplied:0.####} batches/cycle · machine limit {capacity:0.####}") +
                        redistribution + "\n" + suppliers);
                    WriteProjectedOperation(report, source, recipe.Inputs, recipe.Outputs, supplied, capacity, false);
                    foreach (var ingredient in recipe.Inputs)
                    {
                        var input = totalInputs.GetValueOrDefault(ingredient.Key);
                        totalInputs[ingredient.Key] = (input.Capacity + ingredient.Amount * rotation,
                            input.Planned + ingredient.Amount * supplied);
                    }
                    AddSustainedPower(report, source, recipe.Building.GetComponent<EnergyConsumer>(),
                        supplied * recipe.Seconds / PlanningMath.SecondsPerCycle);
                }
                foreach (var (key, input) in totalInputs)
                    report.AddRepeatInput(key, input.Capacity, input.Planned);
            }
        }

        private static void RegisterSupplyRoute(WorldReport report, FlowSource source, MaterialFlow[] inputs,
            MaterialFlow[] outputs, double capacity, double credited, EnergyConsumer load, double duty,
            double batchesPerCycle = 0, SupplyDemand[] demands = null)
        {
            if (source.Option.Length != 0 || !(capacity > 0) || !double.IsFinite(capacity) ||
                inputs.Length == 0 || outputs.Length == 0 || source.PrefabId?.StartsWith("Dev", StringComparison.Ordinal) == true) return;
            var power = load != null ? load : source.Entity?.GetComponent<EnergyConsumer>();
            double joules = power == null ? 0 :
                PlanningMath.CycleEnergy(power.WattsNeededWhenActive * (load == null ? 1 : duty) * capacity);
            var route = new SupplyRoute(source, credited / capacity, batchesPerCycle, joules);
            if (demands != null)
                route.Piped = demands.Where(d => d.ByPipe).Select(d => d.Resource).Distinct().ToArray();
            foreach (var flow in inputs) route.Add(flow.Key, flow.Amount * capacity, false);
            foreach (var flow in outputs) route.Add(flow.Key, flow.Amount * capacity, true);
            if (route.Valid) report.SupplyRoutes.Add(route);
        }

        internal static string CapacityCondition => Tr("补足供料后可增加", "Additional capacity with feed");

        private static void WriteProjectedOperation(WorldReport report, FlowSource source, MaterialFlow[] inputs,
            MaterialFlow[] outputs, double supplied, double capacity, bool compare)
        {
            WriteFlows(report, source, inputs, outputs, supplied, compare);
            double remaining = capacity - supplied;
            if (remaining > FlowTolerance)
                WriteFlows(report, source.WithOption(CapacityCondition).WithBasis(source.Basis | PlanBasis.UnfundedCapacity),
                    inputs, outputs, remaining, compare);
        }

        private static void RecordUnsupportedOutput(WorldReport report, MaterialFlow[] outputs, double rate)
        {
            if (rate <= FlowTolerance)
                return;
            foreach (var output in outputs)
            {
                if (report.Resources.TryGetValue(output.Key, out var row))
                    row.UnsupportedOutput += output.Amount * rate;
                if (output.Key.Unit == FlowUnit.Kilocalories && output.Key != ResourceKey.FoodEnergy &&
                    report.Resources.TryGetValue(ResourceKey.FoodEnergy, out var food))
                    food.UnsupportedOutput += output.Amount * rate;
            }
        }

        private double[] InitialProcessRates(WorldReport report, WorldInventory inventory, SustainedProcess[] processes)
        {
            var available = new HashSet<ResourceKey>(report.Resources
                .Where(item => item.Value.Totals.Produced > FlowTolerance).Select(item => item.Key));
            if (fixedOutput != null)
                available.UnionWith(fixedOutput.Where(item => item.Value > FlowTolerance).Select(item => item.Key.Resource));
            foreach (var process in processes)
                if (process.Established)
                    available.UnionWith(process.Inputs.Select(flow => flow.Key));

            var transfers = processes.Select(process => (process.Inputs, process.Outputs))
                .Concat(repeatingRecipes.Select(recipe => (recipe.Inputs, recipe.Outputs))).ToArray();
            // Inventory may start a feedback loop. It never adds kg/cycle to the production budget.
            if (inventory?.HasValidCount == true)
                foreach (var key in transfers.SelectMany(transfer => transfer.Inputs).Select(flow => flow.Key).Distinct())
                    if (inventory.GetAmount(new Tag(key.Id), false) > 0)
                        available.Add(key);

            int before;
            do
            {
                before = available.Count;
                foreach (var (inputs, outputs) in transfers)
                    if (inputs.All(flow => available.Contains(flow.Key)))
                        available.UnionWith(outputs.Select(flow => flow.Key));
            }
            while (available.Count > before);

            return processes.Select(process => process.Inputs.All(flow => available.Contains(flow.Key))
                ? process.MaximumRate : 0d).ToArray();
        }

        private RepeatingRecipe[] OrderByInput()
        {
            var producers = repeatingRecipes.SelectMany(recipe => recipe.Outputs.Select(flow => (flow.Key, Recipe: recipe)))
                .ToLookup(item => item.Key, item => item.Recipe);
            var ordered = new List<RepeatingRecipe>(repeatingRecipes.Count);
            var visited = new HashSet<RepeatingRecipe>();
            foreach (var recipe in repeatingRecipes)
                Visit(recipe);
            return ordered.ToArray();

            void Visit(RepeatingRecipe recipe)
            {
                if (!visited.Add(recipe))
                    return;
                foreach (var input in recipe.Inputs)
                    foreach (var supplier in producers[input.Key])
                        Visit(supplier);
                ordered.Add(recipe);
            }
        }

        private (Dictionary<RepeatingRecipe, double> Batches, double[] Rates) Project(
            Dictionary<ResourceKey, double> baseline, RepeatingRecipe[] ordered, SustainedProcess[] processes, double[] initial,
            Dictionary<RepeatingRecipe, double> limits)
        {
            var rates = (double[])initial.Clone();
            for (int pass = 0; ; pass++)
            {
                var balance = new Dictionary<ResourceKey, double>(baseline);
                var needs = new Dictionary<ResourceKey, double>();
                for (int i = 0; i < processes.Length; i++)
                {
                    if (rates[i] <= 0)
                        continue;
                    var process = processes[i];
                    foreach (var input in process.WorldSupply)
                        needs[input.Key] = needs.GetValueOrDefault(input.Key) + input.Amount * rates[i];
                    Transfer(balance, process.Inputs, process.Outputs, rates[i]);
                }

                var batches = RunRecipes(balance, ordered, limits);
                var routeFractions = SupplyFractions(processes, rates, batches);
                bool changed = false;
                for (int i = 0; i < processes.Length; i++)
                {
                    if (rates[i] <= 0)
                        continue;
                    double fraction = 1;
                    foreach (var input in processes[i].WorldSupply)
                    {
                        double deficit = Math.Min(0, balance.GetValueOrDefault(input.Key));
                        fraction = Math.Min(fraction, Math.Max(0, 1 + deficit / needs[input.Key]));
                    }
                    if (routeFractions != null)
                        fraction = Math.Min(fraction, routeFractions[i]);
                    if (fraction >= 1 - FlowTolerance)
                        continue;
                    // Slow or nonviable loops must not leave provisional output in the committed report.
                    double reduced = pass >= ProjectionPasses ? 0 : rates[i] * fraction;
                    rates[i] = reduced > FlowTolerance ? reduced : 0;
                    changed = true;
                }
                if (!changed)
                    return (batches, rates);
            }
        }

        private static Dictionary<RepeatingRecipe, double> RunRecipes(Dictionary<ResourceKey, double> balance,
            RepeatingRecipe[] ordered, Dictionary<RepeatingRecipe, double> limits)
        {
            var batches = new Dictionary<RepeatingRecipe, double>();
            var secondsUsed = new Dictionary<ComplexFabricator, double>();
            var remaining = new List<RepeatingRecipe>(ordered);
            // Give each order its normal turn first. An upstream recipe may free a later turn's inputs.
            for (bool progress = true; progress && remaining.Count > 0;)
            {
                progress = false;
                for (int i = 0; i < remaining.Count;)
                {
                    var recipe = remaining[i];
                    if (!Allocate(recipe, limits[recipe]))
                    {
                        i++;
                        continue;
                    }
                    remaining.RemoveAt(i);
                    progress = true;
                }
            }
            // Native scheduling skips orders without ingredients. Share remaining time among the runnable
            // orders in the same rotation. Re-evaluate supply after each round for dependent recipes.
            for (int pass = 0; pass < ProjectionPasses; pass++)
            {
                var runnable = ordered.Where(recipe => AvailableBatches(recipe) > FlowTolerance).ToArray();
                var turns = runnable.GroupBy(recipe => recipe.Building).ToDictionary(station => station.Key,
                    station => SecondsLeft(station.Key) / station.Sum(recipe => recipe.Seconds));
                bool progress = false;
                foreach (var recipe in runnable)
                    progress |= Allocate(recipe, turns[recipe.Building]);
                if (!progress)
                    break;
            }
            return batches;

            double SecondsLeft(ComplexFabricator building) =>
                Math.Max(0, PlanningMath.SecondsPerCycle - secondsUsed.GetValueOrDefault(building));

            double AvailableBatches(RepeatingRecipe recipe) => Math.Min(SecondsLeft(recipe.Building) / recipe.Seconds,
                recipe.Inputs.Min(input => Math.Max(0, balance.GetValueOrDefault(input.Key)) / input.Amount));

            bool Allocate(RepeatingRecipe recipe, double limit)
            {
                double rate = Math.Min(limit, AvailableBatches(recipe));
                if (rate <= FlowTolerance)
                    return false;
                batches[recipe] = batches.GetValueOrDefault(recipe) + rate;
                secondsUsed[recipe.Building] = secondsUsed.GetValueOrDefault(recipe.Building) + rate * recipe.Seconds;
                Transfer(balance, recipe.Inputs, recipe.Outputs, rate);
                return true;
            }
        }

        private static void Transfer(Dictionary<ResourceKey, double> balance, MaterialFlow[] inputs, MaterialFlow[] outputs, double rate)
        {
            foreach (var input in inputs)
                balance[input.Key] = balance.GetValueOrDefault(input.Key) - input.Amount * rate;
            foreach (var output in outputs)
                balance[output.Key] = balance.GetValueOrDefault(output.Key) + output.Amount * rate;
        }

        private static void WriteFlows(WorldReport report, FlowSource source, MaterialFlow[] inputs, MaterialFlow[] outputs,
            double rate, bool compare = false)
        {
            foreach (var input in inputs)
                Add(input, false);
            foreach (var output in outputs)
                Add(output, true);

            void Add(MaterialFlow flow, bool output)
            {
                double quantity = flow.Amount * rate;
                report.Add(flow.Key, source, quantity, output);
                if (compare)
                    report.AddComparison(flow.Key, new Tag(source.PrefabId), quantity, output,
                        conditional: source.Option.Length > 0, basis: source.Basis);
            }
        }

        private static void AddSustainedPower(WorldReport report, FlowSource source, EnergyConsumer load, double duty)
        {
            if (load == null)
                return;
            var power = load.CircuitID == CircuitManager.INVALID_ID
                ? Requires(source, Tr("用电设备待接线", "Load needs a power circuit")) : source;
            AddPower(report, power, load.WattsNeededWhenActive * duty, false);
        }

        private static MaterialFlow[] SumMaterials(IEnumerable<MaterialFlow> materials) => materials
            .GroupBy(material => material.Key).Select(group => new MaterialFlow(group.Key, group.Sum(material => material.Amount)))
            .ToArray();
    }
}
