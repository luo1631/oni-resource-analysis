using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

internal sealed class PipeRoutes
{
    internal readonly record struct Port
    {
        internal readonly ConduitType Type;
        internal readonly int Cell;

        internal Port(ConduitType type, int cell) => (Type, Cell) = (type, cell);
    }

    internal readonly record struct Connection
    {
        internal readonly Port From;
        internal readonly Port To;
        internal readonly double Rate;

        internal Connection(Port from, Port to, double rate) => (From, To, Rate) = (from, to, rate);
    }

    private readonly struct Link(Port input, double rate, SimHashes? filter, bool exclude)
    {
        internal readonly Port Input = input;
        internal readonly double Rate = rate;
        internal readonly SimHashes? Filter = filter;
        internal readonly bool Exclude = exclude;
    }
    private static readonly ConduitFlow.FlowDirections[] Directions = {
        ConduitFlow.FlowDirections.Down, ConduitFlow.FlowDirections.Left,
        ConduitFlow.FlowDirections.Right, ConduitFlow.FlowDirections.Up
    };
    private static readonly System.Reflection.FieldInfo InputCell = AccessTools.Field(typeof(ConduitConsumer), "utilityCell");
    private static readonly System.Reflection.FieldInfo OutputCell = AccessTools.Field(typeof(ConduitDispenser), "utilityCell");
    private static readonly System.Reflection.FieldInfo FilteredCell = AccessTools.Field(typeof(ElementFilter), "filteredCell");
    private readonly Dictionary<Port, List<Link>> links = new();
    private readonly List<(ConduitDispenser Outlet, ElementConsumer Intake)> pumps = new();
    private readonly Dictionary<(Port End, SimHashes Material), (HashSet<Port> Ports, List<Connection> Connections)> upstream = new();

    internal PipeRoutes(IEnumerable<BuildingComplete> buildings)
    {
        foreach (var building in buildings)
        {
            if (building == null || building.Def == null || !building.isActiveAndEnabled ||
                building.GetComponent<Operational>() is { IsFunctional: false })
                continue;
            int input = building.GetUtilityInputCell();
            int output = building.GetUtilityOutputCell();
            if (building.TryGetComponent<ConduitBridge>(out var bridge))
                Add(bridge.type, input, output);
            if (building.TryGetComponent<ValveBase>(out var valve) && valve.CurrentFlow > 0)
                Add(valve.conduitType, input, output, valve.CurrentFlow);
            if (building.TryGetComponent<AirConditioner>(out _) && building.TryGetComponent<ConduitConsumer>(out var thermalIntake) &&
                thermalIntake.isOn)
                Add(thermalIntake.conduitType, ReadCell(thermalIntake, InputCell), output, thermalIntake.ConsumptionRate);
            if (building.TryGetComponent<ElementFilter>(out var filter) && building.TryGetComponent<Filterable>(out var selection) &&
                selection.SelectedTag.IsValid && ElementLoader.FindElementByTag(selection.SelectedTag) is Element element)
            {
                var type = building.Def.InputConduitType;
                Add(type, input, output, filter: element.id, exclude: true);
                if (FilteredCell?.GetValue(filter) is int filtered)
                    Add(type, input, filtered, filter: element.id);
            }

            var consumer = building.GetComponent<ConduitConsumer>();
            var dispenser = building.GetComponent<ConduitDispenser>();
            if (consumer != null && dispenser != null && consumer.Storage == dispenser.Storage &&
                consumer.conduitType == dispenser.conduitType && consumer.isOn && dispenser.isOn &&
                !building.TryGetComponent<ElementConverter>(out _) && !building.TryGetComponent<EnergyGenerator>(out _) &&
                !building.TryGetComponent<ComplexFabricator>(out _))
                Add(consumer.conduitType, ReadCell(consumer, InputCell), ReadCell(dispenser, OutputCell), consumer.ConsumptionRate);
            if (dispenser != null && dispenser.isOn && building.TryGetComponent<ElementConsumer>(out var intake) &&
                intake.storeOnConsume && intake.storage == dispenser.Storage && intake.consumptionRate > 0)
                pumps.Add((dispenser, intake));
        }
    }

    internal static Port? Inlet(ConduitConsumer consumer)
    {
        int cell = ReadCell(consumer, InputCell);
        return consumer != null && consumer.isOn && InPipe(consumer.conduitType, cell) ? new Port(consumer.conduitType, cell) : null;
    }

    internal static Port? Outlet(ConduitDispenser dispenser)
    {
        int cell = ReadCell(dispenser, OutputCell);
        return dispenser != null && dispenser.isOn && InPipe(dispenser.conduitType, cell) ? new Port(dispenser.conduitType, cell) : null;
    }

    internal static ConduitFlow Flow(ConduitType type) => type switch
    {
        ConduitType.Gas => Game.Instance?.gasConduitFlow,
        ConduitType.Liquid => Game.Instance?.liquidConduitFlow,
        _ => null
    };

    internal static double Capacity(ConduitType type) => (type == ConduitType.Gas
        ? ConduitFlow.MAX_GAS_MASS : ConduitFlow.MAX_LIQUID_MASS) / ConduitFlow.TickRate;

    internal IEnumerable<(Port Port, double Rate)> SupplyOutlets(Port end, GameObject source, SimHashes material,
        Storage productStorage, int ambientCell)
    {
        if (source == null)
            yield break;
        var reach = FindUpstream(end, material).Ports;
        if (productStorage != null)
        {
            foreach (var outlet in source.GetComponents<ConduitDispenser>())
                if (outlet.Storage == productStorage && Allows(outlet, material) && Outlet(outlet) is { } port && reach.Contains(port))
                    yield return (port, Capacity(port.Type));
            yield break;
        }

        if (!Grid.IsValidCell(ambientCell) || Game.Instance?.roomProber?.GetCavityForCell(ambientCell) is not { room: not null } cavity)
            yield break;
        foreach (var (outlet, intake) in pumps)
        {
            if (!Allows(outlet, material) || !TransfersAmbient(outlet, intake, material) ||
                Outlet(outlet) is not { } port || !reach.Contains(port))
                continue;
            int cell = Grid.PosToCell(intake.transform.position + intake.sampleCellOffset);
            if (Grid.IsValidCell(cell) && ReferenceEquals(Game.Instance.roomProber.GetCavityForCell(cell), cavity))
                yield return (port, Math.Min(intake.consumptionRate, Capacity(port.Type)));
        }
    }

    internal IEnumerable<Connection> UpstreamConnections(Port end, SimHashes material) => FindUpstream(end, material).Connections;

    internal bool Reaches(Port outlet, Port end, SimHashes material) => FindUpstream(end, material).Ports.Contains(outlet);

    internal IEnumerable<(GameObject Pump, Element Element, Port Outlet, double Rate, int Cell)> EnvironmentalLiquidIntakes()
    {
        foreach (var (outlet, intake) in pumps)
        {
            if (Outlet(outlet) is not { Type: ConduitType.Liquid } port ||
                outlet.GetComponent<BuildingEnabledButton>()?.IsEnabled == false)
                continue;
            int cell = Grid.PosToCell(intake.transform.position + intake.sampleCellOffset);
            if (!Grid.IsValidCell(cell) || Grid.Solid[cell] || Grid.Element[cell] is not { IsLiquid: true } element ||
                !(Grid.Mass[cell] > 0) || Grid.Mass[cell] < intake.minimumMass ||
                !Allows(outlet, element.id) || !TransfersAmbient(outlet, intake, element.id))
                continue;
            yield return (outlet.gameObject, element, port, Math.Min(intake.consumptionRate, Capacity(port.Type)), cell);
        }
    }

    private (HashSet<Port> Ports, List<Connection> Connections) FindUpstream(Port end, SimHashes material)
    {
        if (upstream.TryGetValue((end, material), out var reached))
            return reached;
        reached = (new HashSet<Port> { end }, new List<Connection>());
        upstream.Add((end, material), reached);
        var queue = new Queue<Port>();
        queue.Enqueue(end);
        while (queue.TryDequeue(out var port))
        {
            var flow = Flow(port.Type);
            double capacity = Capacity(port.Type);
            for (int i = 0; i < Directions.Length; i++)
            {
                int neighbor = ConduitFlow.GetCellFromDirection(port.Cell, Directions[i]);
                if (!InPipe(port.Type, neighbor))
                    continue;
                var back = Directions[Directions.Length - 1 - i];
                if ((flow.GetConduit(neighbor).GetPermittedFlowDirections(flow) & back) != 0)
                    Follow(new Port(port.Type, neighbor), port, capacity);
            }
            if (links.TryGetValue(port, out var branches))
                foreach (var branch in branches)
                    if (!branch.Filter.HasValue || (branch.Filter == material) != branch.Exclude)
                        Follow(branch.Input, port, Math.Min(capacity, branch.Rate));
        }
        return reached;

        void Follow(Port from, Port to, double capacity)
        {
            reached.Connections.Add(new(from, to, capacity));
            if (reached.Ports.Add(from))
                queue.Enqueue(from);
        }
    }

    private void Add(ConduitType type, int input, int output, double rate = double.PositiveInfinity,
        SimHashes? filter = null, bool exclude = false)
    {
        if (!InPipe(type, input) || !InPipe(type, output) || input == output || !(rate > 0))
            return;
        var port = new Port(type, output);
        if (!links.TryGetValue(port, out var branches))
            links.Add(port, branches = new());
        branches.Add(new Link(new Port(type, input), rate, filter, exclude));
    }

    internal static bool Allows(ConduitDispenser dispenser, SimHashes material) =>
        dispenser.elementFilter is not { Length: > 0 } || dispenser.elementFilter.Contains(material) != dispenser.invertElementFilter;

    internal static bool TransfersAmbient(ConduitDispenser dispenser, ElementConsumer intake, SimHashes material)
    {
        if (!intake.storeOnConsume || intake.storage != dispenser.Storage ||
            (intake.elementToConsume != SimHashes.Vacuum && intake.elementToConsume != material))
            return false;

        // Devices such as the carbon skimmer also have an ambient intake, but can put recipe outputs into the same buffer.
        if (dispenser.TryGetComponent<ElementConverter>(out _) && dispenser.GetComponents<ElementConverter>().Any(converter =>
                converter.outputElements?.Any(output => output.IsActive && output.storeOutput && output.elementHash == material) == true))
            return false;
        if (dispenser.TryGetComponent<EnergyGenerator>(out var generator) &&
            generator.formula.outputs?.Any(output => output.store && output.element == material) == true)
            return false;
        return !dispenser.TryGetComponent<ComplexFabricator>(out var fabricator) || fabricator.outStorage != dispenser.Storage;
    }

    private static bool InPipe(ConduitType type, int cell) =>
        Grid.IsValidCell(cell) && Flow(type)?.HasConduit(cell) == true;

    private static int ReadCell(KMonoBehaviour component, System.Reflection.FieldInfo field) =>
        component != null && field?.GetValue(component) is int cell ? cell : Grid.InvalidCell;
}
