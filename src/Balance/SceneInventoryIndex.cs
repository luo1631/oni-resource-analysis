using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

// Spawn callbacks also run while loading, before Game.OnSpawn starts measurements.
// Keep membership only. Position, visibility and amounts are read from live objects.
internal static class SceneInventoryIndex
{
    private static readonly HashSet<Sublimates> emitters = new();
    private static readonly HashSet<Growing> plants = new();

    internal static IEnumerable<Sublimates> Emitters => emitters.Where(VisibleObject);
    internal static IEnumerable<Growing> Plants => plants.Where(VisibleObject);
    internal static IEnumerable<Edible> Food => Components.Edibles.Items.Where(VisibleObject);

    private static bool VisibleObject(Component c) => c != null && c.gameObject.activeInHierarchy;

    // Growing has no cleanup override. Drop destroyed references even when the UI stays closed.
    internal static void Prune()
    {
        plants.RemoveWhere(static plant => plant == null);
        emitters.RemoveWhere(static emitter => emitter == null);
    }

    internal static void Reset()
    {
        emitters.Clear();
        plants.Clear();
    }

    [HarmonyPatch(typeof(Growing), "OnSpawn")]
    private static class ObservePlant
    {
        private static void Postfix(Growing __instance) => plants.Add(__instance);
    }

    [HarmonyPatch(typeof(Sublimates), "OnSpawn")]
    private static class ObserveEmitter
    {
        private static void Postfix(Sublimates __instance) => emitters.Add(__instance);
    }

}
