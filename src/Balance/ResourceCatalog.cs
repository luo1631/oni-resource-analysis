using System;
using System.Collections.Generic;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

// Both search and old measurement scopes depend on the same native prefabs.
internal sealed class ResourceCatalog
{
    internal readonly Dictionary<ResourceKey, string> Names = new();
    internal readonly HashSet<(ResourceKey Resource, bool Output)> FoodTransformations = new();

    internal static string[] FindFilterMedia(IEnumerable<BuildingComplete> purifiers)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in purifiers)
        {
            if (b == null) continue;
            var converter = b.GetComponent<ElementConverter>();
            if (converter == null) continue;
            foreach (var item in converter.consumedElements)
            {
                if (item.Tag == SimHashes.DirtyWater.CreateTag()) continue;
                foreach (var candidate in Assets.GetPrefabsWithTag(item.Tag))
                    if (candidate != null && candidate.GetComponent<Pickupable>() != null) found.Add(candidate.PrefabID().ToString());
                if (Assets.TryGetPrefab(item.Tag)?.GetComponent<Pickupable>() != null) found.Add(item.Tag.ToString());
            }
        }
        if (found.Count == 0)
            foreach (var item in Assets.GetPrefabsWithTag(GameTags.Filter))
                if (item != null && item.GetComponent<Pickupable>() != null) found.Add(item.PrefabID().ToString());
        return found.OrderBy(id => id).ToArray();
    }
}

internal static partial class GameRecipes
{
    internal static ResourceCatalog ReadCatalog() => new RecipeReader().ReadCatalog();

    private sealed partial class RecipeReader
    {
        internal ResourceCatalog ReadCatalog()
        {
            var catalog = new ResourceCatalog();
            foreach (var element in ElementLoader.elements)
            {
                if (element != null && element.tag.IsValid && (element.IsGas || element.IsLiquid || element.IsSolid))
                    AddKey(Mass(element.tag));
            }
            foreach (var prefab in Assets.Prefabs)
            {
                if (prefab == null) continue;
                // A single indexed pass avoids per-type miss caches and per-prefab arrays.
                var obj = prefab.gameObject;
                int count = obj.GetComponentCount();
                bool pickup = false, mass = false, edible = false;
                Crop crop = null;
                TemperatureCookable cooking = null;
                for (int i = 0; i < count; i++)
                {
                    switch (obj.GetComponentAtIndex(i))
                    {
                        case Pickupable: pickup = true; break;
                        case PrimaryElement: mass = true; break;
                        case DirectlyEdiblePlant_Growth or DirectlyEdiblePlant_TreeBranches: edible = true; break;
                        case TemperatureCookable cookable: cooking ??= cookable; break;
                        case Crop plant: crop ??= plant; break;
                    }
                }
                if (cooking != null &&
                    FoodTransformation.CookedPrefab?.GetValue(cooking) is string cooked && cooked.Length > 0)
                {
                    AddFood(prefab.PrefabID(), false);
                    AddFood(new Tag(cooked), true);
                }
                if (prefab.HasTag(GameTags.Egg) && prefab.GetDef<IncubationMonitor.Def>() is { } egg)
                {
                    AddFood(prefab.PrefabID(), false);
                    if (!egg.preventEggDrops && egg.eggShellRatio < 1)
                        AddFood(FoodTransformation.RawEgg, true);
                    if (!egg.preventEggDrops && egg.eggShellRatio > 0)
                        AddFood(FoodTransformation.Shell, true);
                }
                if (pickup && mass) AddKey(GetMaterial(prefab.PrefabID()).Key);
                if (edible) AddKey(PlantGrowth(prefab.PrefabID()));
                if (crop?.cropVal?.products is not { } harvest)
                    continue;
                var tag = prefab.PrefabID();
                string name = GameText.PrefabName(tag);
                foreach (var product in harvest)
                    AddKey(GetMaterial(new Tag(product.cropId)).Key, name, tag.ToString());
            }

            var kelp = new Tag(SeaTreeRootConfig.ID);
            if (Assets.TryGetPrefab(kelp) != null)
            {
                AddKey(PlantGrowth(kelp), "塔藻", "Tower Kelp");
                var seed = new Tag("SeaTreeSeed");
                if (Assets.TryGetPrefab(seed) != null)
                    AddKey(GetMaterial(seed).Key, "塔藻种子", "Tower Kelp Seed");
                var branch = Assets.TryGetPrefab(new Tag(SeaTreeBranchConfig.ID));
                var products = branch == null ? null : branch.GetComponent<Crop>()?.cropVal?.products;
                if (products != null)
                    foreach (var product in products)
                        AddKey(GetMaterial(new Tag(product.cropId)).Key, "塔藻", "Tower Kelp");
                var nori = new Tag("Nori");
                if (Assets.TryGetPrefab(nori) != null)
                    AddKey(GetMaterial(nori).Key, "塔藻", "Tower Kelp", "藻蝌蚪", "Kelpole");
            }
            return catalog;

            void AddFood(Tag material, bool output)
            {
                var key = GetMaterial(material).Key;
                catalog.FoodTransformations.Add((key, output));
                if (key.Unit == FlowUnit.Kilocalories) catalog.FoodTransformations.Add((ResourceKey.FoodEnergy, output));
            }

            void AddKey(ResourceKey key, params string[] aliases)
            {
                if (string.IsNullOrEmpty(key.Id))
                    return;
                if (!catalog.Names.TryGetValue(key, out var text))
                    catalog.Names.Add(key, text = key.Id + "\n" + UnitName(key));
                if (aliases.Length == 0) return;
                var terms = new HashSet<string>(text.Split('\n'), StringComparer.OrdinalIgnoreCase);
                terms.UnionWith(aliases);
                catalog.Names[key] = string.Join("\n", terms);
            }
        }
    }
}
