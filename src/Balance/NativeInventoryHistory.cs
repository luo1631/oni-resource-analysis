using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

internal sealed class NativeInventoryBoundary(int cycle, Dictionary<int, Dictionary<Tag, float>> worlds, float? seconds,
    Dictionary<int, Dictionary<Tag, float>> pipes = null, Dictionary<int, double> steam = null,
    Dictionary<int, Dictionary<Tag, double>> field = null, Dictionary<int, double> storedPower = null)
{
    private static readonly System.Reflection.FieldInfo PickupGroups = AccessTools.Field(typeof(WorldInventory), "Inventory");

    internal readonly int Cycle = cycle;
    internal readonly Dictionary<int, Dictionary<Tag, float>> Worlds = worlds;
    internal readonly Dictionary<int, Dictionary<Tag, float>> Pipes = pipes;
    internal readonly Dictionary<int, double> Steam = steam;
    internal readonly Dictionary<int, Dictionary<Tag, double>> Field = field;
    internal readonly Dictionary<int, double> StoredPower = storedPower;
    internal readonly float? Seconds = seconds;

    internal static NativeInventoryBoundary Capture(int cycle, float seconds)
    {
        var worlds = new Dictionary<int, Dictionary<Tag, float>>();
        var pipes = new Dictionary<int, Dictionary<Tag, float>>();
        var steam = new Dictionary<int, double>();
        var environment = new Dictionary<int, Dictionary<Tag, double>>();
        var batteries = new Dictionary<int, double>();
        if (ClusterManager.Instance != null)
            foreach (var world in ClusterManager.Instance.WorldContainers)
            {
                if (world == null || (!world.IsDiscovered && world.id != ClusterManager.Instance.activeWorldId) ||
                    ReadAvailable(world.id, world.worldInventory) is not { } amounts)
                    continue;
                worlds[world.id] = amounts;
                batteries[world.id] = StoredEnergy(Components.BuildingCompletes.WorldItemsEnumerate(world.id, false));
                if (Game.Instance is { } game && game.gasConduitFlow != null && game.liquidConduitFlow != null)
                {
                    var outdoor = new Dictionary<Tag, double>();
                    var pipeStock = PipeStock(world, game.gasConduitFlow, game.liquidConduitFlow, out double atmosphereSteam, outdoor);
                    environment[world.id] = outdoor;
                    pipes[world.id] = pipeStock;
                    steam[world.id] = atmosphereSteam + pipeStock.GetValueOrDefault(SteamBalance.Material);
                }
            }
        if (steam.Count > 0)
            foreach (var pickup in Components.Pickupables.Items)
            {
                if (pickup == null || !pickup.TryGetComponent<PrimaryElement>(out var item) ||
                    !item.isSpawned || item.ElementID != SimHashes.Steam ||
                    !(item.Mass > 0) || !float.IsFinite(item.Mass))
                    continue;
                int cell = Grid.PosToCell(item);
                if (Grid.IsValidCell(cell) && steam.TryGetValue(Grid.WorldIdx[cell], out double amount))
                    steam[Grid.WorldIdx[cell]] = amount + item.Mass;
            }
        return new NativeInventoryBoundary(cycle, worlds, seconds, pipes, steam, environment, batteries);
    }

    internal static Dictionary<Tag, float> ReadAvailable(int world, WorldInventory inventory)
    {
        if (inventory?.HasValidCount != true ||
            PickupGroups?.GetValue(inventory) is not Dictionary<Tag, HashSet<Pickupable>> groups)
            return null;
        // WorldInventory.Update refreshes one tag at a time. Read all entries at this instant.
        var amounts = new Dictionary<Tag, float>(groups.Count);
        foreach (var (tag, pickups) in groups)
        {
            float total = 0;
            foreach (var pickup in pickups)
                if (pickup != null && Grid.IsValidCell(pickup.cachedCell) && Grid.WorldIdx[pickup.cachedCell] == world &&
                    !pickup.HasTag(GameTags.StoredPrivate))
                    total += pickup.TotalAmount;
            if (tag.IsValid && total > 0 && float.IsFinite(total))
                amounts.Add(tag, total);
        }
        return amounts;
    }

    internal static double StoredEnergy(IEnumerable<BuildingComplete> facilities) =>
        facilities.Where(s => s != null).Select(s => s.GetComponent<Battery>())
            .Where(b => b != null && b.isSpawned && float.IsFinite(b.JoulesAvailable) && b.JoulesAvailable > 0)
            .Sum(b => (double)b.JoulesAvailable / 1000);

    internal static Dictionary<Tag, float> PipeStock(WorldContainer world, ConduitFlow gas, ConduitFlow liquid) =>
        PipeStock(world, gas, liquid, out _);

    private static Dictionary<Tag, float> PipeStock(WorldContainer world, ConduitFlow gas, ConduitFlow liquid, out double steam,
        Dictionary<Tag, double> outdoor = null)
    {
        steam = 0;
        var amounts = new Dictionary<Tag, float>();
        var origin = world.WorldOffset;
        var size = world.WorldSize;
        for (int y = origin.y; y < origin.y + size.y; y++)
        for (int x = origin.x; x < origin.x + size.x; x++)
        {
            int cell = Grid.XYToCell(x, y);
            if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] != world.id)
                continue;
            var element = Grid.Element[cell];
            float mass = Grid.Mass[cell];
            if (element != null && mass > 0 && float.IsFinite(mass))
            {
                if (outdoor != null && (element.IsGas || element.IsLiquid) && Grid.IsVisible(cell))
                    outdoor[element.tag] = outdoor.GetValueOrDefault(element.tag) + mass;
                if (element.id == SimHashes.Steam) steam += mass;
            }
            if (gas.HasConduit(cell))
                Add(gas.GetContents(cell));
            if (liquid.HasConduit(cell))
                Add(liquid.GetContents(cell));
        }
        return amounts;

        void Add(ConduitFlow.ConduitContents contents)
        {
            float mass = contents.mass;
            if (mass > 0 && float.IsFinite(mass) && ElementLoader.FindElementByHash(contents.element) is Element element)
                amounts[element.tag] = amounts.GetValueOrDefault(element.tag) + mass;
        }
    }
}

internal readonly struct NativeInventoryReading(double? opening, double? closing, float? openingSecond, float? closingSecond,
    double? pipeOpening, double? pipeClosing)
{
    internal readonly double? Opening = opening;
    internal readonly double? Closing = closing;
    internal readonly float? OpeningSecond = openingSecond;
    internal readonly float? ClosingSecond = closingSecond;
    internal readonly double? PipeOpening = pipeOpening;
    internal readonly double? PipeClosing = pipeClosing;
    internal bool HasLegacyCache => Opening.HasValue && !OpeningSecond.HasValue || Closing.HasValue && !ClosingSecond.HasValue;
    internal double? Change => HasLegacyCache ? null : Closing - Opening;
    internal double? PipeChange => ClosingSecond.HasValue && OpeningSecond.HasValue ? PipeClosing - PipeOpening : null;
}

internal sealed class NativeInventoryHistory(Dictionary<int, (Dictionary<ResourceKey, double> Amounts,
    Dictionary<Tag, float> Pipes, float? Seconds)> boundaries)
{
    internal readonly struct Trend(int firstCycle, int lastCycle, double opening, double closing)
    {
        internal readonly int FirstCycle = firstCycle;
        internal readonly int LastCycle = lastCycle;
        internal readonly double Opening = opening;
        internal readonly double Closing = closing;
        internal int Cycles => LastCycle - FirstCycle + 1;
        internal double PerCycle => (Closing - Opening) / Cycles;
    }

    private readonly Dictionary<ResourceKey, Trend?> trends = new();
    private readonly int[] closingBoundaries = boundaries.Keys.OrderByDescending(cycle => cycle).ToArray();

    internal Trend? LatestTrend(ResourceKey resource)
    {
        if (trends.TryGetValue(resource, out var trend))
            return trend;
        foreach (int end in closingBoundaries)
        {
            int cycle = end - 1;
            if (trend.HasValue && end != trend.Value.FirstCycle)
                break;
            var stock = Read(resource, cycle);
            if (!stock.Change.HasValue)
            {
                if (trend.HasValue)
                    break;
                continue;
            }
            trend = new Trend(cycle, trend?.LastCycle ?? cycle, stock.Opening.Value, trend?.Closing ?? stock.Closing.Value);
        }
        trends.Add(resource, trend);
        return trend;
    }

    internal NativeInventoryReading Read(ResourceKey resource, int cycle)
    {
        if (resource.Unit is FlowUnit.Kilojoules or FlowUnit.PlantGrowth || resource == ResourceKey.GearOil)
            return default;
        boundaries.TryGetValue(cycle, out var opening);
        boundaries.TryGetValue(cycle + 1, out var closing);
        if (opening.Amounts == null && closing.Amounts == null && opening.Pipes == null && closing.Pipes == null)
            return default;
        var element = resource.Unit == FlowUnit.Kilograms ? ElementLoader.FindElementByTag(new Tag(resource.Id)) : null;
        var pipeTag = element != null && (element.IsGas || element.IsLiquid) ? element.tag : default;
        bool known = opening.Amounts?.ContainsKey(resource) == true || closing.Amounts?.ContainsKey(resource) == true ||
            resource == ResourceKey.FoodEnergy || Assets.TryGetPrefab(new Tag(resource.Id))?.GetComponent<Pickupable>() != null;
        return new NativeInventoryReading(known ? opening.Amounts?.GetValueOrDefault(resource) : null,
            known ? closing.Amounts?.GetValueOrDefault(resource) : null, opening.Seconds, closing.Seconds,
            pipeTag.IsValid ? opening.Pipes?.GetValueOrDefault(pipeTag) : null,
            pipeTag.IsValid ? closing.Pipes?.GetValueOrDefault(pipeTag) : null);
    }
}

internal static partial class GameRecipes
{
    private sealed partial class RecipeReader
    {
        internal NativeInventoryHistory ReadNativeInventory(int world, IEnumerable<NativeInventoryBoundary> history)
        {
            var boundaries = new Dictionary<int, (Dictionary<ResourceKey, double>, Dictionary<Tag, float>, float?)>();
            foreach (var boundary in history)
            {
                if (!boundary.Worlds.TryGetValue(world, out var measured))
                    continue;
                var stock = new Dictionary<ResourceKey, double>();
                foreach (var (tag, quantity) in measured)
                {
                    if (!GameRecipes.IsNativeMaterial(tag))
                        continue;
                    var material = GetMaterial(tag);
                    double amount = material.Amount(quantity, byMass: false);
                    if (!(amount > 0 && double.IsFinite(amount)))
                        continue;
                    stock[material.Key] = stock.GetValueOrDefault(material.Key) + amount;
                    if (material.Key.Unit == FlowUnit.Kilocalories)
                        stock[ResourceKey.FoodEnergy] = stock.GetValueOrDefault(ResourceKey.FoodEnergy) + amount;
                }
                Dictionary<Tag, float> pipes = null;
                boundary.Pipes?.TryGetValue(world, out pipes);
                boundaries[boundary.Cycle] = (stock, pipes, boundary.Seconds);
            }
            return new NativeInventoryHistory(boundaries);
        }
    }
}
