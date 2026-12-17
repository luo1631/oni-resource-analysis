using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using KMod;

namespace OniResourceBalance;

public sealed class Mod : UserMod2
{
    public override void OnLoad(Harmony harmony)
    {
        base.OnLoad(harmony);
        // CoreCLR (Moono) compiles cold report methods on the first click. Keep Mono's normal JIT path.
        if (typeof(object).Assembly.GetName().Name == "System.Private.CoreLib")
            ThreadPool.QueueUserWorkItem(static _ => PrepareReportCode());
        UnityEngine.Debug.Log("[OniResourceBalance] Resource planning mod loaded.");
    }

    private static void PrepareReportCode()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        try
        {
            foreach (var type in new[] { typeof(GameRecipes), typeof(WorldReport), typeof(WorldHistory),
                         typeof(StockBook), typeof(SupplyNetwork), typeof(PipeRoutes), typeof(ResourceSearch) })
                Prepare(type);
        }
        catch (Exception error)
        {
            // Optional warm-up. Normal calls still compile on demand.
            System.Diagnostics.Trace.WriteLine(error);
        }

        static void Prepare(Type type)
        {
            if (type.ContainsGenericParameters) return;
            foreach (var nested in type.GetNestedTypes(flags)) Prepare(nested);
            foreach (var method in type.GetMethods(flags | BindingFlags.Static | BindingFlags.Instance))
                if (!method.IsSpecialName && !method.ContainsGenericParameters && !method.IsAbstract)
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);
        }
    }
}

internal static class PlannerSession
{
    private static GameClock clock;
    private static int newDaySubscription;

    private static ResourceCatalog catalog;
    internal static ResourceCatalog Catalog => catalog ??= GameRecipes.ReadCatalog();

    internal static readonly CycleMeasurements Measurements = new();
    internal static ResourceReport Current { get; private set; }
    internal static StockBaseline Baseline;
    internal static string Failure { get; private set; }
    internal static event System.Action ReportChanged;

    internal static void Begin()
    {
        End();
        clock = GameClock.Instance;
        if (clock == null)
            return;

        Measurements.Begin(clock, SaveGame.Instance?.GetComponent<ResourceBalanceSaveHistory>());
        newDaySubscription = clock.Subscribe((int)GameHashes.NewDay, OnNewDay);
        // Prefabs and localization are ready here. Never read Unity objects on the worker.
        _ = Catalog;
    }

    internal static void End()
    {
        if (clock != null)
            clock.Unsubscribe(ref newDaySubscription);
        clock = null;
        Measurements.End();
        catalog = null;
        Baseline = null;
        Current = null;
        Failure = null;
        ReportChanged = null;
    }

    internal static void Refresh()
    {
        if (GameClock.Instance == null || ClusterManager.Instance == null)
            return;

        try
        {
            var snapshot = GameClock.Instance;
            Current = GameRecipes.Read(snapshot.GetCycle(), snapshot.GetTimeSinceStartOfCycle(), Measurements);
            Failure = null;
        }
        catch (Exception error)
        {
            Failure = GameText.Tr("统计失败，请查看游戏日志。", "Calculation failed. See the game log.");
            UnityEngine.Debug.LogError("[OniResourceBalance] " + error);
        }
        try
        {
            ReportChanged?.Invoke();
        }
        catch (Exception error)
        {
            UnityEngine.Debug.LogError("[OniResourceBalance] Could not refresh the panel. " + error);
        }
    }

    private static void OnNewDay(object _)
    {
        NativeObservation.Record(Measurements, static (meter, _) => meter.Advance(), requireCollection: false);
        if (ReportChanged != null)
        {
            Refresh();
            return;
        }

        Current = null;
        Failure = null;
    }
}

[HarmonyPatch(typeof(SaveGame), "OnPrefabInit")]
internal static class AttachMeasurementHistory
{
    private static void Postfix(SaveGame __instance) =>
        NativeObservation.Record(__instance, static (_, save) => save.gameObject.AddOrGet<ResourceBalanceSaveHistory>(),
            requireCollection: false);
}

[HarmonyPatch(typeof(Game), "OnSpawn")]
internal static class StartPlanner
{
    private static void Postfix() => NativeObservation.Record(true, static (_, _) => PlannerSession.Begin(), requireCollection: false);
}

[HarmonyPatch(typeof(Game), "OnCleanUp")]
internal static class StopPlanner
{
    private static void Prefix()
    {
        SceneInventoryIndex.Reset();
        NativeObservation.Record(true, static (_, _) => PlannerSession.End(), requireCollection: false);
    }
}

[HarmonyPatch(typeof(PinnedResourcesPanel), "OnSpawn")]
internal static class AddPlannerButton
{
    private static void Postfix(PinnedResourcesPanel __instance)
    {
        try
        {
            ResourcePlanningPanel.Attach(__instance);
        }
        catch (Exception error)
        {
            UnityEngine.Debug.LogError("[OniResourceBalance] Could not attach the resources panel. " + error);
        }
    }
}
