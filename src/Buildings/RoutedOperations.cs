using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        private sealed class OperatingRecipe(FlowSource source, Storage storage, (Tag Tag, double Amount)[] inputs,
            MaterialFlow[] outputs, MeasuredFlow flow, bool compare, bool pipeFed, Action<string> fallback)
        {
            internal readonly FlowSource Source = source;
            internal readonly Storage Storage = storage;
            internal readonly (Tag Tag, double Amount)[] Inputs = inputs;
            internal readonly MaterialFlow[] Outputs = outputs;
            internal readonly MeasuredFlow Flow = flow;
            internal readonly bool Compare = compare;
            internal readonly bool PipeFed = pipeFed;
            internal readonly Action<string> Fallback = fallback;
        }

        private readonly struct Delivery(GameObject origin, double capacity, (PipeRoutes.Port Port, double Rate)[] outlets = null)
        {
            internal readonly GameObject Origin = origin;
            internal readonly double Capacity = capacity;
            internal readonly (PipeRoutes.Port Port, double Rate)[] Outlets = outlets;
        }

        private sealed class SupplyDemand(ResourceKey resource, double amount, Delivery[] deliveries, bool byPipe,
            PipeRoutes.Port? inlet = null, double inletCapacity = double.PositiveInfinity)
        {
            internal readonly ResourceKey Resource = resource;
            internal readonly double Amount = amount;
            internal readonly Delivery[] Deliveries = deliveries;
            internal readonly bool ByPipe = byPipe;
            internal readonly PipeRoutes.Port? Inlet = inlet;
            internal readonly double InletCapacity = inletCapacity;
        }

        private readonly List<OperatingRecipe> operatingRecipes = new();
        private PipeRoutes pipeRoutes;
        private readonly Dictionary<(GameObject Entity, ResourceKey Resource), (PipeRoutes.Port Port, double Rate, double Budget)> environmentalIntakes = new();
        private Dictionary<(GameObject Entity, ResourceKey Resource), double> fixedOutput;
        private readonly List<SupplyDemand> fixedIntakes = new();

        private bool DeferOperatingRecipe(WorldReport report, FlowSource source, Storage storage,
            (Tag Tag, double Amount)[] inputs, MaterialFlow[] outputs, MeasuredFlow flow, bool compare, Action<string> fallback)
        {
            if (source.Option.Length > 0 || storage == null || source.Entity == null || inputs.Length == 0 ||
                !source.Entity.TryGetComponent<KPrefabID>(out var identity))
                return false;

            var eligible = inputs.Where(input => input.Tag.IsValid && input.Amount > 0 && double.IsFinite(input.Amount)).ToArray();
            if (eligible.Length != inputs.Length)
                return false;
            bool pipeFed = source.Entity.GetComponents<ConduitConsumer>().Any(input => input.Storage == storage &&
                input.conduitType is ConduitType.Gas or ConduitType.Liquid);
            operatingRecipes.Add(new OperatingRecipe(source, storage, inputs, outputs, flow, compare, pipeFed, fallback));
            return true;
        }

        private void LinkOperatingRecipes(WorldReport report)
        {
            if (operatingRecipes.Count == 0)
                return;
            pipeRoutes = report.Pipes;
            var direct = FixedFlows(report, output: true);
            foreach (var pool in pipeRoutes.EnvironmentalLiquidIntakes().GroupBy(intake => intake.Cell))
            {
                double mass = Grid.Mass[pool.Key];
                var intakes = pool.Select(intake => (Intake: intake, Budget: Math.Min(PlanningMath.PerCycle(intake.Rate),
                    mass))).ToArray();
                double requested = intakes.Sum(entry => entry.Budget);
                if (requested <= FlowTolerance)
                    continue;
                double fraction = Math.Min(1, mass / requested);
                foreach (var (intake, budget) in intakes)
                    if (fraction * budget > FlowTolerance)
                        environmentalIntakes.TryAdd((intake.Pump, Mass(intake.Element.tag)),
                            (intake.Outlet, intake.Rate, fraction * budget));
            }
            var availableProducers = direct.Keys.Concat(sustainedProcesses.SelectMany(process => Products(process.Source, process.Outputs)))
                .Concat(repeatingRecipes.SelectMany(recipe => Products(recipe.Source, recipe.Outputs))).ToHashSet();
            var origins = availableProducers.Concat(operatingRecipes.SelectMany(recipe => Products(recipe.Source, recipe.Outputs)))
                .Concat(environmentalIntakes.Keys).Where(entry => entry.Entity != null).Distinct()
                .ToLookup(entry => entry.Resource, entry => entry.Entity);

            var linked = new List<(OperatingRecipe Recipe, MaterialFlow[] Inputs, SupplyDemand[] Demands)>();
            foreach (var recipe in operatingRecipes)
            {
                var amounts = new List<MaterialFlow>();
                var demands = new List<SupplyDemand>();
                bool byMass = recipe.Flow == MeasuredFlow.ConvertedInput;
                foreach (var input in recipe.Inputs)
                {
                    var choices = InputChoices(recipe, input.Tag);
                    var candidates = choices.Select(tag => ResolveSupply(recipe, tag, input.Amount, byMass)).ToArray();
                    var supplied = candidates.Where(candidate => candidate.Deliveries.Length > 0).ToArray();
                    if (supplied.Length == 1)
                        demands.Add(supplied[0]);
                    var chosen = supplied.Length == 1 ? supplied[0] : candidates.Length == 1 ? candidates[0] : null;
                    if (chosen == null || chosen.ByPipe && chosen.Deliveries.Length == 0)
                        break;
                    amounts.Add(new MaterialFlow(chosen.Resource, chosen.Amount));
                }
                if (amounts.Count != recipe.Inputs.Length || demands.Count == 0)
                    continue;
                linked.Add((recipe, SumMaterials(amounts), demands.ToArray()));
            }

            var modeled = new Dictionary<OperatingRecipe, double>();
            LinkRecipes();
            var sustained = availableProducers.ToHashSet();
            availableProducers.UnionWith(environmentalIntakes.Keys);
            LinkRecipes();

            void LinkRecipes()
            {
                bool accepted;
                do
                {
                    accepted = false;
                    foreach (var (recipe, _, demands) in linked)
                    {
                        if (modeled.ContainsKey(recipe) || !demands.All(demand => demand.Deliveries.Any(delivery =>
                                availableProducers.Contains((delivery.Origin, demand.Resource)))))
                            continue;
                        availableProducers.UnionWith(Products(recipe.Source, recipe.Outputs));
                        modeled.Add(recipe, 1);
                        accepted = true;
                    }
                }
                while (accepted);
            }

            // Converters sharing one inlet offer alternative feed materials (e.g. the desalinator).
            // A current unique upstream material selects a recipe. With a mixed feed the shares are unknown.
            var alternatives = new HashSet<OperatingRecipe>();
            foreach (var group in operatingRecipes.Where(recipe => recipe.Inputs.Length == 1 && recipe.PipeFed)
                .GroupBy(recipe => MatchingInlet(recipe.Source.Entity, recipe.Storage,
                    ElementLoader.FindElementByTag(recipe.Inputs[0].Tag))))
            {
                if (group.Key == null || group.Select(recipe => recipe.Inputs[0].Tag).Distinct().Count() <= 1)
                    continue;
                var candidates = group.Where(modeled.ContainsKey).ToArray();
                if (candidates.Length == 0)
                    candidates = group.Where(recipe => recipe.Storage.GetMassAvailable(recipe.Inputs[0].Tag) > 0).ToArray();
                foreach (var recipe in group)
                {
                    if (candidates.Length == 1 && recipe == candidates[0])
                        continue;
                    alternatives.Add(recipe);
                    string material = Label(recipe.Inputs[0].Tag.ToString());
                    recipe.Fallback(Tr("共用入口 · 仅供应", "Shared inlet · exclusive feed: ") + material);
                    if (candidates.Length != 1 && (candidates.Length == 0 || candidates.Contains(recipe)))
                        foreach (var output in recipe.Outputs)
                            report.AddUnquantified(output.Key, recipe.Source.WithDetail(
                                Tr("共用入口，无法分辨来料比例", "Feed shares at this inlet are unknown")), true);
                }
            }

            foreach (var (recipe, inputs, demands) in linked.Where(plan => modeled.ContainsKey(plan.Recipe) && !alternatives.Contains(plan.Recipe)))
            {
                bool usesEnvironment = demands.Any(demand => !demand.Deliveries.Any(delivery =>
                    sustained.Contains((delivery.Origin, demand.Resource))));
                var producers = usesEnvironment ? availableProducers : sustained;
                var supplied = demands.Select(demand => new SupplyDemand(demand.Resource, demand.Amount,
                    demand.Deliveries.Where(delivery => producers.Contains((delivery.Origin, demand.Resource))).ToArray(),
                    demand.ByPipe, demand.Inlet, demand.InletCapacity)).ToArray();
                var labels = supplied.SelectMany(demand => demand.Deliveries).Select(delivery => PrefabName(delivery.Origin.PrefabID()))
                    .Distinct().OrderBy(name => name).Take(5);
                var names = string.Join(" / ", labels);
                var detail = usesEnvironment
                    ? Tr($"环境取液 · 按当前泵口存量和接通管路估算供料 · {names}",
                        $"Ambient liquid intake · current intake mass and connected pipes · {names}")
                    : demands.Any(demand => demand.ByPipe)
                    ? Tr($"按接通管路的长期供给折算 · {names}", $"Limited by sustained supply on connected pipes · {names}")
                    : Tr($"按本星球可配送的长期供给折算 · {names}", $"Limited by sustained local supply · {names}");
                var basis = usesEnvironment ? PlanBasis.CurrentConditions : PlanBasis.LongRun;
                var source = recipe.Source.WithBasis(recipe.Source.Basis | basis).WithDetail(detail);
                sustainedProcesses.Add(new SustainedProcess(source, inputs, recipe.Outputs, demands: supplied,
                    compare: recipe.Compare, maximumRate: modeled[recipe]));
            }

            foreach (var recipe in operatingRecipes.Where(recipe => !modeled.ContainsKey(recipe) && !alternatives.Contains(recipe)))
                recipe.Fallback(CapacityCondition);

            fixedOutput = direct;
            foreach (var (key, intake) in environmentalIntakes)
                fixedOutput[key] = intake.Budget;
            foreach (var (target, amount) in FixedFlows(report, output: false))
            {
                if (amount <= 0 || !origins.Contains(target.Resource))
                    continue;
                var element = ElementLoader.FindElementByTag(new Tag(target.Resource.Id));
                var intake = MatchingInlet(target.Entity, null, element);
                var port = PipeRoutes.Inlet(intake);
                if (!port.HasValue)
                    continue;
                var suppliers = origins[target.Resource].Where(origin => origin != target.Entity &&
                    availableProducers.Contains((origin, target.Resource)))
                    .Select(origin => PipeDelivery(port.Value, origin, element)).Where(delivery => delivery.Origin != null).ToArray();
                if (suppliers.Length > 0)
                    fixedIntakes.Add(new(target.Resource, amount, suppliers, byPipe: true, port,
                        PlanningMath.PerCycle(intake.ConsumptionRate)));
            }

            SupplyDemand ResolveSupply(OperatingRecipe recipe, Tag raw, double amount, bool byMass)
            {
                var material = GetMaterial(raw);
                var element = ElementLoader.FindElementByTag(raw);
                var consumer = MatchingInlet(recipe.Source.Entity, recipe.Storage, element);
                var inlet = PipeRoutes.Inlet(consumer);
                var quantity = material.Amount(amount, byMass);
                var preferred = new List<Delivery>();
                foreach (var origin in origins[material.Key])
                {
                    if (origin == recipe.Source.Entity)
                        continue;
                    if (consumer != null)
                    {
                        if (inlet.HasValue && PipeDelivery(inlet.Value, origin, element) is { Origin: not null } delivery)
                            preferred.Add(delivery);
                    }
                    else if (element?.IsGas != true)
                    {
                        if (environmentalIntakes.ContainsKey((origin, material.Key)))
                            continue;
                        var storage = ProductStorage(origin, element);
                        if (storage == null || !HasPipeOutlet(origin, storage, element))
                            preferred.Add(new Delivery(origin, double.PositiveInfinity));
                    }
                }
                return new SupplyDemand(material.Key, quantity, preferred.ToArray(), consumer != null, inlet,
                    consumer == null ? double.PositiveInfinity : PlanningMath.PerCycle(consumer.ConsumptionRate));
            }

            static IEnumerable<(GameObject Entity, ResourceKey Resource)> Products(FlowSource source, MaterialFlow[] outputs) =>
                outputs.Where(item => item.Amount > 0 && item.Key != ResourceKey.Electricity)
                    .Select(item => (source.Entity, item.Key));
        }

        private Tag[] InputChoices(OperatingRecipe recipe, Tag tag)
        {
            if (IsNativeMaterial(tag))
                return new[] { tag };
            var registered = RegisteredInputs(tag);
            var stocked = recipe.Storage.items.Where(item => item != null && item.HasTag(tag) &&
                item.TryGetComponent<PrimaryElement>(out var primary) && primary.Mass > 0)
                .Select(item => item.PrefabID()).Distinct().ToArray();
            return stocked.Length == 1 ? stocked : registered;
        }

        private Dictionary<(GameObject Entity, ResourceKey Resource), double> FixedFlows(WorldReport report, bool output)
        {
            var result = new Dictionary<(GameObject, ResourceKey), double>();
            foreach (var (resource, row) in report.Resources)
            foreach (var (source, amounts) in row.Sources)
            {
                double quantity = output ? amounts.Produced : amounts.Consumed;
                if (source.Entity == null || source.Option.Length > 0 || !(quantity > 0) ||
                    (source.Basis & (PlanBasis.Queue | PlanBasis.PerBatch | PlanBasis.PerMeal | PlanBasis.PerUse | PlanBasis.PerHarvest)) != 0)
                    continue;
                var key = (source.Entity, resource);
                result[key] = result.GetValueOrDefault(key) + quantity;
            }
            return result;
        }

        private static ConduitConsumer MatchingInlet(GameObject entity, Storage storage, Element element)
        {
            if (entity == null || element == null || !(element.IsGas || element.IsLiquid))
                return null;
            var type = element.IsGas ? ConduitType.Gas : ConduitType.Liquid;
            return entity.GetComponents<ConduitConsumer>().FirstOrDefault(input =>
                input.conduitType == type && (storage == null || input.Storage == storage) &&
                (input.capacityTag == GameTags.Any || element.HasTag(input.capacityTag) ||
                    input.wrongElementResult == ConduitConsumer.WrongElementResult.Store));
        }

        private Delivery PipeDelivery(PipeRoutes.Port inlet, GameObject origin, Element element)
        {
            if (element == null)
                return default;
            if (environmentalIntakes.TryGetValue((origin, Mass(element.tag)), out var intake))
                return pipeRoutes.Reaches(intake.Port, inlet, element.id)
                    ? new Delivery(origin, intake.Budget, new[] { (intake.Port, intake.Rate) }) : default;
            var storage = ProductStorage(origin, element);
            int ambient = Grid.InvalidCell;
            if (storage == null)
            {
                if (origin.TryGetComponent<ElementEmitter>(out var emitter) && emitter.outputElement.elementHash == element.id ||
                    origin.TryGetComponent<OilWellCap>(out var well) && well.gasElement == element.id)
                    ambient = Grid.PosToCell(origin);
                else if (origin.TryGetComponent<BuildingComplete>(out var building) &&
                         origin.GetSMI<UnderwaterVentDrill.Instance>() is { } drill &&
                         MarineVentRecipes.ConnectedVent(building) is { } vent && vent.def.data.BubbleElement == element.id)
                    ambient = Grid.PosToCell(Grid.CellToPos(Grid.PosToCell(vent.gameObject)) + vent.def.data.BubbleSpawnOffset);
                else if (origin.GetComponents<ElementConverter>().Any(converter =>
                             converter.outputElements?.Any(output => output.IsActive && !output.storeOutput &&
                                 output.elementHash == element.id) == true))
                    ambient = Grid.PosToCell(origin);
            }
            var outlets = pipeRoutes.SupplyOutlets(inlet, origin, element.id, storage, ambient).ToArray();
            return outlets.Length > 0 ? new Delivery(origin, double.PositiveInfinity, outlets) : default;
        }

        private static Storage ProductStorage(GameObject origin, Element element)
        {
            if (element == null)
                return null;
            if (origin.TryGetComponent<EnergyGenerator>(out var generator) &&
                generator.formula.outputs?.Any(output => output.element == element.id && output.store) == true)
                return ReadFuelStorage(generator);
            foreach (var converter in origin.GetComponents<ElementConverter>())
                if (converter.outputElements?.Any(output => output.IsActive && output.elementHash == element.id && output.storeOutput) == true)
                    return ReadConverterStorage(converter);
            return origin.TryGetComponent<ComplexFabricator>(out var fabricator) && element.IsLiquid ? fabricator.outStorage : null;
        }

        private static bool HasPipeOutlet(GameObject origin, Storage storage, Element element) =>
            element != null && origin.GetComponents<ConduitDispenser>().Any(outlet => outlet.Storage == storage &&
                outlet.isOn && PipeRoutes.Outlet(outlet).HasValue);

        private double[] SupplyFractions(SustainedProcess[] processes, double[] rates, Dictionary<RepeatingRecipe, double> batches)
        {
            if (fixedOutput == null)
                return null;
            var requests = new List<(int Process, SupplyDemand Demand, double Amount)>();
            var available = new Dictionary<(GameObject Entity, ResourceKey Material), double>(fixedOutput);
            for (int index = 0; index < processes.Length; index++)
            {
                var process = processes[index];
                if (rates[index] <= FlowTolerance)
                    continue;
                AddProduction(process.Source, process.Outputs, rates[index]);
                if (process.Demands != null)
                    foreach (var demand in process.Demands)
                        requests.Add((index, demand, rates[index] * demand.Amount));
            }
            foreach (var (recipe, batchesPerCycle) in batches)
                AddProduction(recipe.Source, recipe.Outputs, batchesPerCycle);

            var fractions = Enumerable.Repeat(1d, rates.Length).ToArray();
            var usedPipes = new Dictionary<PipeRoutes.Port, double>();
            var usedOutlets = new Dictionary<PipeRoutes.Port, double>();
            var usedConnections = new Dictionary<(PipeRoutes.Port From, PipeRoutes.Port To), double>();
            var reservations = fixedIntakes.Select(demand => (Process: -1, Demand: demand, Amount: demand.Amount));
            foreach (var group in requests.Concat(reservations).Where(item => item.Amount > FlowTolerance)
                         .GroupBy(item => item.Demand.Resource).OrderBy(group => group.Key.Id, StringComparer.Ordinal))
            {
                var network = new SupplyNetwork();
                var pipes = new Dictionary<PipeRoutes.Port, (int Input, int Output, SupplyNetwork.Link Link)>();
                var outlets = new Dictionary<PipeRoutes.Port, (int Node, SupplyNetwork.Link Link)>();
                var intakes = new Dictionary<PipeRoutes.Port, int>();
                var origins = new Dictionary<GameObject, int>();
                var connectedOutlets = new HashSet<(GameObject Origin, PipeRoutes.Port Port)>();
                var connections = new Dictionary<(PipeRoutes.Port From, PipeRoutes.Port To), SupplyNetwork.Link>();
                var sinks = new List<(int Process, SupplyNetwork.Link Link, double Amount)>();
                var element = ElementLoader.FindElementByTag(new Tag(group.Key.Id));

                if (element != null && pipeRoutes != null)
                    foreach (var request in group)
                    {
                        if (request.Demand.Inlet is not { } end) continue;
                        foreach (var edge in pipeRoutes.UpstreamConnections(end, element.id))
                        {
                            var key = (edge.From, edge.To);
                            if (!connections.ContainsKey(key))
                                connections.Add(key, network.Connect(Pipe(edge.From).Output, Pipe(edge.To).Input,
                                    Math.Max(0, PlanningMath.PerCycle(edge.Rate) - usedConnections.GetValueOrDefault(key))));
                        }
                    }

                foreach (var (process, demand, amount) in group)
                {
                    int receiver = network.AddNode();
                    if (demand.Inlet is { } inlet)
                    {
                        if (!intakes.TryGetValue(inlet, out int node))
                        {
                            intakes.Add(inlet, node = network.AddNode());
                            network.Connect(Pipe(inlet).Output, node, demand.InletCapacity);
                        }
                        network.Connect(node, receiver, amount);
                    }
                    foreach (var delivery in demand.Deliveries)
                    {
                        if (!origins.TryGetValue(delivery.Origin, out int producer))
                        {
                            origins.Add(delivery.Origin, producer = network.AddNode());
                            network.Connect(SupplyNetwork.Source, producer,
                                available.GetValueOrDefault((delivery.Origin, group.Key)));
                        }
                        if (delivery.Outlets == null)
                        {
                            network.Connect(producer, receiver, Math.Min(amount, delivery.Capacity));
                            continue;
                        }
                        foreach (var (port, rate) in delivery.Outlets)
                        {
                            if (!outlets.TryGetValue(port, out var outlet))
                            {
                                int node = network.AddNode();
                                var link = network.Connect(node, Pipe(port).Input,
                                    Math.Max(0, PlanningMath.PerCycle(rate) - usedOutlets.GetValueOrDefault(port)));
                                outlets.Add(port, outlet = (node, link));
                            }
                            if (connectedOutlets.Add((delivery.Origin, port)))
                                network.Connect(producer, outlet.Node, available.GetValueOrDefault((delivery.Origin, group.Key)));
                        }
                    }
                    sinks.Add((process, network.Connect(receiver, SupplyNetwork.Sink, 0), amount));
                }

                network.Reserve(sinks.Where(sink => sink.Process < 0).Select(sink => (sink.Link, sink.Amount)));
                network.Share(sinks.Where(sink => sink.Process >= 0).Select(sink => (sink.Link, sink.Amount)));
                foreach (var sink in sinks)
                    if (sink.Process >= 0)
                        fractions[sink.Process] = Math.Min(fractions[sink.Process], sink.Link.Delivered / sink.Amount);

                foreach (var (port, pipe) in pipes)
                    usedPipes[port] = usedPipes.GetValueOrDefault(port) + pipe.Link.Delivered;
                foreach (var (port, outlet) in outlets)
                    usedOutlets[port] = usedOutlets.GetValueOrDefault(port) + outlet.Link.Delivered;
                foreach (var (edge, link) in connections)
                    usedConnections[edge] = usedConnections.GetValueOrDefault(edge) + link.Delivered;

                (int Input, int Output, SupplyNetwork.Link Link) Pipe(PipeRoutes.Port port)
                {
                    if (!pipes.TryGetValue(port, out var pipe))
                    {
                        int input = network.AddNode(), output = network.AddNode();
                        var link = network.Connect(input, output,
                            Math.Max(0, PlanningMath.PerCycle(PipeRoutes.Capacity(port.Type)) - usedPipes.GetValueOrDefault(port)));
                        pipes.Add(port, pipe = (input, output, link));
                    }
                    return pipe;
                }
            }
            return fractions;

            void AddProduction(FlowSource source, MaterialFlow[] products, double rate)
            {
                foreach (var product in products)
                {
                    var key = (source.Entity, product.Key);
                    available[key] = available.GetValueOrDefault(key) + product.Amount * rate;
                }
            }
        }
    }
}
