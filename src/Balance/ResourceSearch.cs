using System;
using System.Collections.Generic;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

// A report owns the ordered choices and their source names. The game catalog is shared across reports.
internal sealed class ResourceSearch(WorldReport world)
{
    internal readonly ResourceKey[] Keys = world.Resources.Keys.OrderBy(ResourceOrder).ThenBy(UnitName).ToArray();
    private Dictionary<ResourceKey, string> index;
    internal IReadOnlyDictionary<ResourceKey, string> Index => index ??= BuildSearchIndex();

    internal IOrderedEnumerable<ResourceKey> Find(string query)
    {
        string alias = query.Replace("海胆", "针胆");
        return Index.Where(p => p.Value.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            alias != query && p.Value.Contains(alias, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Key).OrderBy(key => SearchRank(key, query));
    }

    internal static int ResourceOrder(ResourceKey key)
    {
        int index = Array.IndexOf(ResourceKey.Defaults, key);
        return index >= 0 ? index : key == ResourceKey.FoodEnergy ? ResourceKey.Defaults.Length : ResourceKey.Defaults.Length + 1;
    }

    private static int SearchRank(ResourceKey key, string query)
    {
        var name = GameText.Label(key.Id);
        if (name.Equals(query, StringComparison.OrdinalIgnoreCase) || key.Id.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
        return name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 :
            name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ? 2 : 3;
    }

    private Dictionary<ResourceKey, string> BuildSearchIndex()
    {
        var index = new Dictionary<ResourceKey, string>(PlannerSession.Catalog.Names);
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefabs = new Dictionary<Tag, string>();
        void AddPrefab(Tag tag)
        {
            if (!prefabs.TryGetValue(tag, out string label))
                prefabs[tag] = label = PrefabName(tag);
            terms.Add(tag.ToString());
            terms.Add(label);
        }

        foreach (var key in Keys)
        {
            terms.Clear();
            terms.Add(index.GetValueOrDefault(key));
            terms.Add(key.Id);
            terms.Add(UnitName(key));
            foreach (var source in world.Resources[key].Sources.Keys)
            {
                terms.Add(source.Name);
                terms.Add(source.Recipe);
                if (!string.IsNullOrEmpty(source.PrefabId)) AddPrefab(new Tag(source.PrefabId));
            }
            if (world.Comparisons.TryGetValue(key, out var comparisons))
                foreach (var pair in comparisons)
                    if (pair.Value.HasMeasurements) AddPrefab(pair.Key);
            if (world.FabricatorSources.TryGetValue(key, out var fabricators))
                foreach (string id in fabricators) AddPrefab(new Tag(id));
            index[key] = string.Join("\n", terms);
        }
        foreach (var id in world.FilterMedia)
        {
            var k = new ResourceKey(id, FlowUnit.Kilograms);
            if (index.ContainsKey(k))
                index[k] += "\n滤料\n过滤材料\n过滤介质\n过滤介质材料\nfilter media\nfiltration medium\nfiltration media";
        }
        return index;
    }
}
