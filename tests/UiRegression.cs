using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UIEventSystem = UnityEngine.EventSystems.EventSystem;

namespace OniResourceBalance;

// Isolate the readout from map geometry. This test-only hook runs for one
// explicit observation and never changes mass, game settings or the save.
[HarmonyPatch(typeof(Electrolyzer), "get_RoomForPressure")]
internal static class BlockedOutletFixture
{
    internal static Electrolyzer Target;
    private static void Postfix(Electrolyzer __instance, ref bool __result)
    {
        if (Target != null && __instance == Target) __result = false;
    }
}

[HarmonyPatch(typeof(GameRecipes), nameof(GameRecipes.ReadCatalog))]
internal static class CatalogTiming
{
    private static void Prefix(out (long Bytes, System.Diagnostics.Stopwatch Clock) __state) =>
        __state = (GC.GetAllocatedBytesForCurrentThread(), System.Diagnostics.Stopwatch.StartNew());

    private static void Postfix((long Bytes, System.Diagnostics.Stopwatch Clock) __state) =>
        UiRegression.Note($"PERF catalog {__state.Clock.Elapsed.TotalMilliseconds:F2} ms, {GC.GetAllocatedBytesForCurrentThread() - __state.Bytes} managed bytes");
}

[HarmonyPatch(typeof(Game), "Update")]
internal static class UiRegression
{
    internal static readonly string Directory = Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_DIRECTORY");
    internal static readonly string Phase = Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_PHASE");
    private static readonly bool Capture = Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_CAPTURE") == "1";
    private static IEnumerator work;
    private static bool done;

    private static void Postfix()
    {
        if (done || string.IsNullOrEmpty(Directory) || Phase is not ("wide" or "narrow" or "player") ||
            ClusterManager.Instance?.activeWorld?.worldInventory?.HasValidCount != true)
            return;
        try
        {
            if (work == null)
            {
                if (DismissSaveCompatibilityDialog())
                    return;
                var entry = UnityEngine.Object.FindObjectsByType<KButton>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                    .FirstOrDefault(button => button.name == "ResourceBalanceEntry" && button.isInteractable);
                if (entry == null)
                    return;
                Require(Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)).Equals(
                    Path.Combine(Directory, "profile", "Documents"), StringComparison.OrdinalIgnoreCase), "Isolated profile");
                CheckTarget(entry);
                Measure("open", () => Click(entry));
                var panel = UnityEngine.Object.FindFirstObjectByType<ResourcePlanningPanel>();
                Require(panel != null, "HUD entry opened the modal");
                work = panel.VerifyWorkspace(Phase == "narrow");
            }
            if (!work.MoveNext())
                Finish("PASS");
        }
        catch (Exception error)
        {
            Note(error.ToString());
            Finish("FAIL");
        }
    }

    private static bool DismissSaveCompatibilityDialog()
    {
        var title = UnityEngine.Object.FindObjectsByType<TextMeshProUGUI>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
            .FirstOrDefault(label => label.isActiveAndEnabled && label.text is "模组差异" or "Mod Differences");
        if (title == null)
            return false;
        var dialog = title.GetComponentInParent<KScreen>();
        var ok = dialog?.GetComponentsInChildren<KButton>().SingleOrDefault(button =>
            button.GetComponentInChildren<TextMeshProUGUI>()?.text is "好的" or "OK");
        Require(ok != null, "The save compatibility notice has an acknowledgement button");
        Click(ok);
        return true;
    }

    internal static void Require(bool condition, string action)
    {
        if (!condition)
            throw new InvalidOperationException(action);
    }

    internal static void CheckTarget(KButton button)
    {
        var rect = (RectTransform)button.transform;
        var canvas = rect.GetComponentInParent<Canvas>().rootCanvas;
        var screenPoint = RectTransformUtility.WorldToScreenPoint(canvas.renderMode == RenderMode.ScreenSpaceOverlay
            ? null : canvas.worldCamera, rect.TransformPoint(rect.rect.center));
        var hits = new List<RaycastResult>();
        UIEventSystem.current.RaycastAll(new PointerEventData(UIEventSystem.current) { position = screenPoint }, hits);
        Require(hits.Count > 0 && (hits[0].gameObject == button.gameObject ||
            hits[0].gameObject.transform.IsChildOf(button.transform)), button.name + " is the visible pointer target at " + screenPoint + ", hit: " + hits.FirstOrDefault().gameObject?.name);
    }

    internal static void Click(KButton button)
    {
        Require(button != null && button.gameObject.activeInHierarchy && button.isInteractable,
            "Inactive button: " + (button == null ? "<null>" : button.name));
        var pointer = new PointerEventData(UIEventSystem.current) { button = PointerEventData.InputButton.Left };
        ExecuteEvents.Execute(button.gameObject, pointer, ExecuteEvents.pointerClickHandler);
    }

    internal static void Note(string message) => File.AppendAllText(Path.Combine(Directory, Phase + ".txt"), message + "\n");

    internal static void Measure(string name, System.Action action)
    {
        var counter = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", Type.EmptyTypes);
        long Bytes() => (long)(counter?.Invoke(null, null) ?? 0L);
        var clock = new System.Diagnostics.Stopwatch();
        long start = Bytes();
        clock.Start();
        action();
        clock.Stop();
        long allocated = Bytes() - start;
        Note($"PERF {name} {clock.Elapsed.TotalMilliseconds:0.00} ms, {allocated} managed bytes");
    }

    internal static void Screenshot(string name)
    {
        if (!Capture)
            return;
        var type = Type.GetType("UnityEngine.ScreenCapture, UnityEngine.ScreenCaptureModule");
        type?.GetMethod("CaptureScreenshot", new[] { typeof(string), typeof(int) })
            ?.Invoke(null, new object[] { Path.Combine(Directory, Phase + "-" + name + ".png"), 1 });
    }

    private static void Finish(string result)
    {
        done = true;
        File.WriteAllText(Path.Combine(Directory, Phase + ".done"), result);
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_OPEN") != "1")
            Application.Quit(result == "PASS" ? 0 : 3);
    }
}

internal sealed partial class ResourcePlanningPanel
{
    internal IEnumerator VerifyWorkspace(bool narrow)
    {
        void Check(bool condition, string action) => UiRegression.Require(condition, action);
        void Click(KButton button) => UiRegression.Click(button);
        KButton Find(Component area, string name) => area.GetComponentsInChildren<KButton>().Single(button => button.name == name);
        string Text(Component area) => string.Join("\n", area.GetComponentsInChildren<TextMeshProUGUI>().Select(label => label.text));
        KButton Row(ResourceKey key) => rowImages[key].Image.GetComponent<KButton>();

        // Allow the canvas and the native HUD to finish their first frame after opening.
        yield return null;
        UiRegression.Note($"{Screen.width}×{Screen.height}, canvas {lastCanvasSize}, narrow {tableNarrow}");
        var expectedSize = UiRegression.Phase == "player" ? (2560, 1494) : narrow ? (1024, 576) : (1440, 900);
        Check((Screen.width, Screen.height) == expectedSize, "Requested viewport did not take effect");
        Check(tableNarrow == narrow, "Responsive layout branch");
        Check(view == View.Quick && quickBody.gameObject.activeInHierarchy && !panelBody.gameObject.activeInHierarchy, "Compact HUD entry");
        Check(tableView == null && graphView == null && guideView == null && calculatorView == null &&
            ranchView == null && pickerView == null && operationsView == null, "HUD does not build hidden pages");
        Check(pages.Count == 0 && themeButton == null, "Compact entry leaves analysis controls unbuilt");
        UiRegression.Note($"PERF panel transforms {GetComponentsInChildren<Transform>(true).Length}");
        UiRegression.Screenshot("quick");
        yield return null;
        var initial = trackedResources.ToHashSet();
        UiRegression.Note($"Opened with {initial.Count} tracked resources. Legacy preference present: {KPlayerPrefs.HasKey(TrackedPreference)}");
        Check(quickRows.GetComponentsInChildren<KButton>().Count(button => button.name.StartsWith("Track_")) == initial.Count,
            "Every tracked resource has a star on entry");
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_STOPS") == "1")
        {
            var stops = VerifyStops();
            while (stops.MoveNext()) yield return stops.Current;
            yield break;
        }
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_JOURNEY") == "1")
        {
            // Hand off the open window before the player can race an automated survey.
            if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_OPEN") == "1")
            {
                if (!SpeedControlScreen.Instance.IsPaused) SpeedControlScreen.Instance.TogglePause(false);
                UiRegression.CheckTarget(quickArea);
                UiRegression.CheckTarget(quickManage);
                UiRegression.Note($"Ready for player: focused={Application.isFocused}, mouse present={UIEventSystem.current?.currentInputModule?.input?.mousePresent}, Area and Tracking reachable.");
                UiRegression.Screenshot("ready");
                yield return null;
                yield break;
            }
            var journey = VerifyJourney();
            while (journey.MoveNext()) yield return journey.Current;
            yield break;
        }
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_COMPARE") == "1")
        {
            var comparison = VerifyComparison();
            while (comparison.MoveNext()) yield return comparison.Current;
            yield break;
        }
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_EQUIPMENT") == "1")
        {
            var equipmentTest = VerifyEquipment();
            while (equipmentTest.MoveNext()) yield return equipmentTest.Current;
            yield break;
        }
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_ADVICE") == "1")
        {
            var status = CheckOxygen(false);
            bool dry = GameClock.Instance.GetCycle() == 290;
            var plan = NextStep(status);
            Check(plan?.Kind == Issue.Filter && plan.Site == status.focus && !status.Urgent, "One paused reading is not urgent.");
            Check(dry ? plan.Title.Contains("2 台电解器没有进水") : plan.Title.Contains("还有水"), "Distinguish buffered from dry machines.");
            UiRegression.Note("ADVICE " + Text(adviceBand));
            foreach (var id in new[] { "FollowAdvice", "Why", "Later", "HideAdvice" }) UiRegression.CheckTarget(Find(adviceBand, id));
            Click(Find(adviceBand, "Why"));
            yield return null;
            UiRegression.Screenshot("why");
            CheckLabels(adviceBand.GetComponentsInChildren<TextMeshProUGUI>(), "advice");
            yield return null;
            UiRegression.CheckTarget(Find(adviceBand, "CheckMedia"));
            Click(Find(adviceBand, "CheckMedia"));
            yield return null;
            Check(quickItems.Keys.Any(k => k.Id == "Sand"), "Filter media lookup.");
            UiRegression.CheckTarget(Find(adviceBand, "ReturnWater"));
            Click(Find(adviceBand, "ReturnWater"));
            Check(showReason && Text(adviceBand).Contains(plan.Reason), "Return retains the explanation.");
            Click(Find(adviceBand, "Later"));
            Check(Deferred && !savedView.HideAdvice, "Defer separately from hide.");
            Click(Find(adviceBand, "ExpandAdvice"));
            Click(Find(adviceBand, "HideAdvice"));
            Click(quickRefresh);
            Check(savedView.HideAdvice && !Deferred, "Keep preference through refresh.");
            Click(Find(adviceBand, "ExpandAdvice"));
            Click(Find(quickBody, "QuickDiagnosis"));
            yield return null;
            UiRegression.Screenshot("status");
            Check(!Text(opRight).Contains("单期波动与模型差异") && Text(opLeft).Contains(plan.Title), "Diagnosis leads with the same decision.");
            yield return null;
            Click(Find(opRight, "EvidenceToggle"));
            Check(Text(opRight).Contains("单期波动与模型差异"), "Detailed data retained.");
            Click(Find(opTabs, "Topic0"));
            Click(Find(opLeft, "InspectMedia"));
            Click(Find(adviceBand, "ReturnWater"));
            Check(view == View.Operations && this.topic == 0 && trackedResources.SetEquals(initial), "Return to utilities, no automatic pinning.");
            Click(Find(panelBody, "BackToQuick"));
            Click(Find(adviceBand, "Why"));
            Click(Find(quickBody, "QuickDiagnosis"));
            Check(Meter.Watches.Count == 0, "No automatic observation.");
            Click(Find(opRight, "WatchAir"));
            var watch = Meter.Watches[worldId];
            Check(watch.Count == 2 && watch.Notice == null, "Explicit two-machine request.");
            Click(Find(opRight, "StopWatching"));
            Check(Meter.Watches.Count == 0, "Cancel before the first reading.");
            Click(Find(opRight, "WatchAir"));
            watch = Meter.Watches[worldId];
            Deactivate();
            yield return null;
            double originTime = Meter.Now;
            for (int i = 1; i <= 5; i++)
                watch.Sample(originTime + 3*i, b => b == status.cells[0] ? i <= 3 : i > 3);
            Check(watch.Notice == null, "Wait for three active samples from each, even if asynchronous.");
            watch.Sample(originTime + 18, b => b != status.cells[0]);
            var notice = watch.Notice;
            Check(notice != null && !notice.playSound, "One silent result.");
            watch.Sample(originTime + 21, b => true);
            Check(watch.Notice == notice, "No duplicate notifications.");
            TMP_Text nativeNotice = null;
            for (int frame = 0; frame < 360 && nativeNotice == null; frame++)
            {
                yield return null;
                nativeNotice = NotificationScreen.Instance.GetComponentsInChildren<TMP_Text>()
                    .FirstOrDefault(label => label.text.Contains(watch.Result));
            }
            for (int frame = 0; frame < 15; frame++) yield return null;
            UiRegression.Note("Native alerts: " + string.Join(" | ", NotificationScreen.Instance.GetComponentsInChildren<TMP_Text>().Select(label => label.text)));
            Check(nativeNotice != null, "Result reached the native notification list.");
            UiRegression.Screenshot("notice");
            yield return null;
            var noticeButton = nativeNotice.GetComponentInParent<HierarchyReferences>().GetReference<Button>("MainButton");
            var pointerEvent = new PointerEventData(UIEventSystem.current) { button = PointerEventData.InputButton.Left };
            var buttonRect = (RectTransform)noticeButton.transform;
            var rootCanvas = buttonRect.GetComponentInParent<Canvas>().rootCanvas;
            pointerEvent.position = RectTransformUtility.WorldToScreenPoint(rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay ?
                null : rootCanvas.worldCamera, buttonRect.TransformPoint(buttonRect.rect.center));
            var hitList = new List<RaycastResult>();
            UIEventSystem.current.RaycastAll(pointerEvent, hitList);
            Check(hitList.Count > 0 && hitList[0].gameObject.GetComponentInParent<Button>() == noticeButton, "Native notification receives the pointer.");
            ExecuteEvents.Execute(noticeButton.gameObject, pointerEvent, ExecuteEvents.pointerClickHandler);
            yield return null;
            var review = UnityEngine.Object.FindFirstObjectByType<ResourcePlanningPanel>();
            for (int frame = 0; frame < 120 && nativeNotice != null && nativeNotice.isActiveAndEnabled; frame++) yield return null;
            Check(!NotificationScreen.Instance.GetComponentsInChildren<TMP_Text>().Any(label => label.text.Contains(watch.Result)),
                "Reading a result clears the native notification.");
            Check(review != null && review.view == View.Quick && Text(review.adviceBand).Contains("连续运行过"), "Read watch result in Flow.");
            UiRegression.Screenshot("watch");
            yield return null;
            Click(Find(review.adviceBand, "StopWatching"));
            if (!review.showReason) Click(Find(review.adviceBand, "Why"));
            var overlay = OverlayScreen.Instance;
            var original = overlay.mode;
            var pc = PlayerController.Instance;
            UiRegression.Note($"Map start {pc.ActiveTool} overlay {original}");
            yield return null;
            UiRegression.CheckTarget(Find(review.adviceBand, "AdviceMap"));
            Click(Find(review.adviceBand, "AdviceMap"));
            yield return null;
            Check(pc.ActiveTool is SurveyTool && overlay.mode == OverlayModes.LiquidConduits.ID, "Explicit pipe overlay.");
            var markers = GameScreenManager.Instance.ssOverlayCanvas.transform.Find("SurveyHUD");
            Click(Find(markers, "LookAt"));
            for (int i = 0; i < 12; i++) yield return null;
            UiRegression.Screenshot("pipes");
            yield return null;
            var escape = new KButtonEvent(KInputManager.currentController, InputEventType.KeyDown, Action.Escape);
            pc.ActiveTool.OnKeyDown(escape);
            yield return null;
            Check(escape.Consumed && pc.IsUsingDefaultTool() && overlay.mode == original, "Escape restores original overlay.");
            var fromMap = ReturnFromDevice();
            yield return null;
            Click(Find(fromMap.quickBody, "QuickDiagnosis"));
            yield return null;
            Click(Find(fromMap.opRight, "MapMenu"));
            yield return null;
            var choosePower = fromMap.popup.GetComponentsInChildren<KButton>().Single(b => b.name == "PopupOption" && Caption(b).text == MapLabel(MapMode.Power));
            UiRegression.CheckTarget(choosePower);
            Click(choosePower);
            yield return null;
            Check(overlay.mode == OverlayModes.Power.ID, "Power overlay.");
            overlay.ToggleOverlay(OverlayModes.Oxygen.ID, false);
            yield return null;
            yield return null;
            Check(pc.IsUsingDefaultTool() && overlay.mode == OverlayModes.Oxygen.ID, "Manual overlay change is respected.");
            fromMap = ReturnFromDevice();
            yield return null;
            Click(Find(fromMap.quickBody, "QuickDiagnosis"));
            yield return null;
            Click(Find(fromMap.opRight, "MapMenu"));
            yield return null;
            var chooseFarm = fromMap.popup.GetComponentsInChildren<KButton>().Single(b => b.name == "PopupOption" && Caption(b).text == MapLabel(MapMode.Farm));
            UiRegression.CheckTarget(chooseFarm);
            Click(chooseFarm);
            yield return null;
            var tool = pc.ActiveTool as SurveyTool;
            Check(tool != null, "Read-only survey owns input.");
            var visible = SceneInventoryIndex.Plants.Where(p => Grid.IsVisible(Grid.PosToCell(p)) &&
                Grid.IsValidCellInWorld(Grid.PosToCell(p), fromMap.worldId)).ToArray();
            UiRegression.Note($"Visible plants {visible.Length}");
            var plant = visible.OrderByDescending(p => p.GetComponent<WiltCondition>()?.IsWilting() == true)
                .ThenByDescending(p => visible.Count(other => (other.transform.position - p.transform.position).sqrMagnitude <= 16)).First();
            var center = Grid.CellToPosCCC(Grid.PosToCell(plant), Grid.SceneLayer.Building);
            CameraController.Instance.CameraGoTo(center, 10f, true);
            for (int i = 0; i < 12; i++) yield return null;
            var startCorner = center + new Vector3(4, 1, 0);
            var endCorner = center - new Vector3(4, 1, 0);
            var count = visible.Count(p => {
                var xy = Grid.CellToXY(Grid.PosToCell(p));
                var origin = Grid.CellToXY(Grid.PosToCell(plant));
                return Math.Abs(xy.x-origin.x)<=4 && Math.Abs(xy.y-origin.y)<=1;
            });
            var orders = Grid.ObjectLayers[(int)ObjectLayer.DigPlacer].Keys.ToHashSet();
            tool.OnLeftClickDown(startCorner);
            tool.OnMouseMove(endCorner);
            yield return null;
            UiRegression.Screenshot("drag");
            yield return null;
            tool.OnLeftClickUp(endCorner);
            yield return null;
            var survey = GameScreenManager.Instance.ssOverlayCanvas.transform.Find("SurveyHUD");
            UiRegression.Note(Text(survey));
            Check(Text(survey).Contains($"框内 {count} 株") && orders.SetEquals(Grid.ObjectLayers[(int)ObjectLayer.DigPlacer].Keys),
                "Backwards drag includes visible plants only and leaves dig orders intact.");
            UiRegression.Screenshot("farm");
            yield return null;
            if (count == 1)
            {
                Click(Find(survey, "SurveyPipes"));
                Check(overlay.mode == OverlayModes.LiquidConduits.ID, "Inspect irrigation.");
            }
            tool.OnLeftClickDown(center + new Vector3(35, 24, 0));
            tool.OnLeftClickUp(center - new Vector3(35, 24, 0));
            yield return null;
            UiRegression.Note(Text(survey));
            UiRegression.CheckTarget(Find(survey, "SurveyNext"));
            Click(Find(survey, "SurveyNext"));
            Click(Find(survey, "SurveyHeat"));
            yield return null;
            Check(overlay.mode == OverlayModes.Temperature.ID, "Farm temperature overlay.");
            UiRegression.Screenshot("heat");
            yield return null;
            tool.OnRightClickDown(center, null);
            yield return null;
            Check(overlay.mode == OverlayModes.Oxygen.ID && pc.IsUsingDefaultTool() && survey == null, "Right click removes marks and restores oxygen.");
            overlay.ToggleOverlay(original, false);
            fromMap = ReturnFromDevice();
            yield return null;
            Click(Find(fromMap.quickBody, "QuickDiagnosis"));
            Click(Find(fromMap.opRight, "MapMenu"));
            yield return null;
            var farmAgain = fromMap.popup.GetComponentsInChildren<KButton>().Single(b => b.name == "PopupOption" && Caption(b).text == MapLabel(MapMode.Farm));
            UiRegression.CheckTarget(farmAgain);
            Click(farmAgain);
            yield return null;
            var replacement = pc.ActiveTool;
            replacement.OnLeftClickDown(center);
            pc.ActivateTool(DigTool.Instance);
            yield return null;
            Check(pc.ActiveTool == DigTool.Instance && GameScreenManager.Instance.ssOverlayCanvas.transform.Find("SurveyHUD") == null &&
                orders.SetEquals(Grid.ObjectLayers[(int)ObjectLayer.DigPlacer].Keys), "Tool switch cancels the drag with no lingering UI or orders.");
            pc.ActivateTool(SelectTool.Instance);
            yield return null;
            fromMap = ReturnFromDevice();
            yield return null;
            Click(Find(fromMap.quickBody, "QuickDiagnosis"));
            Click(Find(fromMap.opRight, "WatchAir"));
            var liveWatch = Meter.Watches[fromMap.worldId];
            Click(Find(fromMap.panelBody, "BackToQuick"));
            Click(Find(fromMap.adviceBand, "FollowAdvice"));
            for (int i = 0; i < 20; i++) yield return null;
            Check(DetailsScreen.Instance.target == plan.Site.gameObject, "Selected the suggested site.");
            var simulation = SpeedControlScreen.Instance;
            simulation.SetSpeed(2);
            if (simulation.IsPaused) simulation.TogglePause(false);
            double initialTime = Meter.Now;
            for (int frame = 0; frame < 1000 && Meter.Now - initialTime < 16; frame++) yield return null;
            Check(Meter.Now - initialTime >= 16, "Regular probe sampling continues with HUD closed.");
            UiRegression.Note("Real observation: " + liveWatch.Status);
            if (!simulation.IsPaused) simulation.TogglePause(false);
            fromMap = ReturnFromDevice();
            yield return null;
            var observed = fromMap.CheckOxygen(false);
            Check(observed.cells.All(b => !observed.live.Contains(b) && observed.readings[b].Count >= 3), "Real devices were measured.");
            if (dry) Check(observed.Urgent && liveWatch.Notice == null, "Confirmed ongoing shortage without an unsolicited result.");
            Click(Find(fromMap.adviceBand, "StopWatching"));
            Check(Meter.Watches.Count == 0, "Stop an explicit request after reopening.");
            UiRegression.Note("Advice, details, defer, collapse, filter return and native selection passed.");
            yield break;
        }
        // Generic smoke test for an arbitrary save, including worlds with no industry.
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_OVERVIEW") == "1")
        {
            Click(Find(quickBody, "QuickDiagnosis"));
            yield return null;
            Check(view == View.Operations && this.topic == 3, "Overview entry");
            UiRegression.Screenshot("overview");
            UiRegression.Note($"CYCLE\t{PlannerSession.Current.Cycle + 1}\t{worldId}");
            UiRegression.Note("RESOURCE\tid\tstate\tstock\tchange\tdays\tnet\tsamples\tshortNet\tshortSamples\ttheory\tinterval\tmaxInterval\thistorySamples\thistorySpan\twindow");
            foreach (var k in resources.Where(IsTracked))
            {
                var t = world.Trend(k);
                var stock = world.Stocks.Read(k);
                Check(!t.Reliable || t.ShortSamples >= 3 && t.Samples >= 6 && t.Samples <= t.Span, "Coverage");
                UiRegression.Note(string.Join("\t", "RESOURCE", k.Id, t.State, stock.Now, stock.Mean, stock.Cycles,
                    t.Reliable ? (double?)t.Net : null, t.Samples, t.ShortSamples > 0 ? (double?)t.ShortNet : null,
                    t.ShortSamples, world.Resources[k].TheoryNet, t.Median, t.Longest, t.HistorySamples, t.HistorySpan, t.Span));
            }
            UiRegression.Note("PRIORITY " + Text(opLeft).Replace("\n", " | "));
            UiRegression.Note("REVIEW " + Text(opRight).Replace("\n", " | "));
            yield return null;
            Click(Find(opTabs, "Topic0"));
            yield return null;
            UiRegression.Note("OXYGEN " + Text(opLeft).Replace("\n", " | "));
            UiRegression.Screenshot("oxygen");
            yield return null;
            yield break;
        }
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_SUPPLY") == "1")
        {
            var supply = VerifySupplyViews();
            while (supply.MoveNext()) yield return supply.Current;
            yield break;
        }
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_PERFORMANCE") == "1")
        {
            // Warm up the same stock/flow views and queries as the original player review.
            foreach (var k in resources)
            {
                world.Stocks.Read(k);
                world.Records.Reading(k);
                world.Records.Period(k);
                world.Records.AverageNet(k);
            }
            foreach (var query in new[] { "水", "氧", "氧气", "电解器", "沙", "滤料", "过滤介质", "氧石", "米虱", "a", "水", "" })
            {
                UiRegression.Measure("search=" + query, () => quickSearch.text = query);
                int count = query.Length > 0 ? world.Search.Find(query).Count() : trackedResources.Count;
                UiRegression.Note($"RESULT [{query}] rows={quickItems.Count}, nodes={quickRows.GetComponentsInChildren<Transform>().Length}, matches={count}");
                if (query == "水")
                    UiRegression.Note("Index hash " + BitConverter.ToString(System.Security.Cryptography.SHA256.Create().ComputeHash(
                        System.Text.Encoding.UTF8.GetBytes(string.Join("\n", world.Search.Index.Select(p => $"{p.Key.Id}|{p.Key.Unit}|{p.Value}"))))));
                UiRegression.Note("Order " + string.Join(",", quickItems.Keys.Select(k => k.Id + "/" + k.Unit)));
                Check(query.Length == 0 || quickItems.Count == Math.Min(count, SearchPageSize), "Visible result limit");
                yield return null;
            }
            for (int i = 0; i < 25; i++)
            {
                UiRegression.Measure("read only", () => GameRecipes.Read(GameClock.Instance.GetCycle(),
                    GameClock.Instance.GetTimeSinceStartOfCycle(), PlannerSession.Measurements));
                var previousRows = quickItems.ToDictionary(e => e.Key, e => e.Value);
                var oldReport = world;
                UiRegression.Measure("refresh " + initial.Count, () => Click(quickRefresh));
                Check(PlannerSession.Failure == null && oldReport != world && quickItems.Count == initial.Count,
                    "Refresh replaced the snapshot");
                Check(world.Electrolyzers.SequenceEqual(Sites("Electrolyzer")) &&
                    world.WaterPurifiers.SequenceEqual(Sites("WaterPurifier")), "Machine groups match full site scan");
                Check(oldReport.Records == world.Records && oldReport.Search != world.Search,
                    "Refresh keeps closed readings but replaces the source index");
                foreach (var (key, item) in quickItems)
                {
                    Check(item.Shape != previousRows[key].Shape || item.Row == previousRows[key].Row, "Reuse matching rows");
                    Check(item.Amount.text == Brief(key, world.Stocks.Read(key).Now), "Refreshed quantity " + key.Id);
                }
                yield return null;
            }
            Click(quickManage);
            Click(clearChoicesButton);
            var pickerButtons = pickerList.GetComponentsInChildren<KButton>();
            for (int i = 0; i < visibleChoices.Length; i++)
                if (ResourceKey.Defaults.Contains(visibleChoices[i]) || visibleChoices[i] == ResourceKey.FoodEnergy)
                    Click(pickerButtons[i]);
            Click(Find(pickerView, "ApplyTracking"));
            Check(trackedResources.Count == 4, "Four resources for the second pass");
            for (int i = 0; i < 25; i++)
            {
                UiRegression.Measure("refresh 4", () => Click(quickRefresh));
                yield return null;
            }
            for (int i = 0; i < 9; i++)
                UiRegression.Measure("boundary", () => NativeInventoryBoundary.Capture(GameClock.Instance.GetCycle(),
                    GameClock.Instance.GetTimeSinceStartOfCycle()));
            void CheckIndex<T>(IEnumerable<T> index) where T : Component
            {
                var live = index.ToHashSet();
                var expected = UnityEngine.Object.FindObjectsByType<T>(FindObjectsSortMode.None);
                UiRegression.Note($"{typeof(T).Name} index={live.Count}, scene={expected.Length}, missing={expected.Except(live).Count()}");
                Check(live.SetEquals(expected), "Active scene membership: " + typeof(T).Name);
            }
            CheckIndex(SceneInventoryIndex.Plants);
            CheckIndex(SceneInventoryIndex.Emitters);
            CheckIndex(SceneInventoryIndex.Food);
            var pickups = Components.Pickupables.Items.ToHashSet();
            var missing = UnityEngine.Object.FindObjectsByType<PrimaryElement>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .Where(e => e.isSpawned && e.TryGetComponent<Pickupable>(out var p) && !pickups.Contains(p)).ToArray();
            UiRegression.Note($"Pickupables={pickups.Count}, missing={missing.Length}");
            Check(missing.Length == 0, "All spawned pickupable elements are registered");
            var saved = SaveGame.Instance.GetComponent<ResourceBalanceSaveHistory>();
            var history = PlannerSession.Measurements.CompletedHistory.ToArray();
            for (int i = 0; i < 6; i++)
            {
                CycleTotals[] restored = null;
                UiRegression.Measure("restore", () => restored = saved.Read(GameClock.Instance.GetCycle()).ToArray());
                Check(restored.Length == history.Length, "Restored history length");
                for (int j = 0; j < history.Length; j++)
                    Check(restored[j].Cycle == history[j].Cycle && restored[j].Observations.Count == history[j].Observations.Count &&
                        restored[j].Sources.Count == history[j].Sources.Count, "Restored cycle and source counts");
            }
            yield break;
        }
        UiRegression.Measure("first search", () => quickSearch.text = "米虱");
        UiRegression.Note($"PERF index {world.Search.Index.Count} keys, {world.Search.Index.Sum(p => p.Value.Length)} characters, {quickRows.childCount} rows");
        UiRegression.Measure("repeat searches", () =>
        {
            for (int i = 0; i < 8; i++)
                quickSearch.text = i % 2 == 0 ? "NoResourceFound" : "米虱";
        });
        quickSearch.text = "Filtration Medium";
        var filterSand = new ResourceKey("Sand", FlowUnit.Kilograms);
        Check(quickItems.ContainsKey(filterSand) && Find(quickRows, "Inspect_Sand") != null, "Filter alias reaches the quick row");
        Click(quickManage);
        Check(visibleChoices.Contains(filterSand) && Text(pickerList).Contains(GameText.Label(filterSand.Id)), "Filter alias reaches the picker");
        pickerSearch.text = "NoResourceFound";
        Check(visibleChoices.Length == 0 && !checkResultsButton.isInteractable, "No stale picker results");
        pickerSearch.ActivateInputField();
        yield return null;
        yield return null;
        Check(pickerSearch.isFocused, "Picker search has keyboard focus");
        void Escape()
        {
            var key = new KButtonEvent(KInputManager.currentController, InputEventType.KeyDown, Action.Escape);
            OnKeyDown(key);
            Check(key.Consumed, "The panel consumed Escape");
        }
        Escape();
        Check(view == View.Picker && !pickerSearch.isFocused && pickerSearch.text == "NoResourceFound",
            "First Escape releases the editor without discarding the query");
        Escape();
        Check(view == View.Quick, "Second Escape cancels tracking");
        Check(quickSearch.text == "Filtration Medium" && trackedResources.SetEquals(initial), "Cancel retains the query and pins");
        UiRegression.Note("Filter alias matched both views. Unknown input cleared choices. Cancel preserved pins.");
        quickSearch.text = "米虱";
        Check(quickRows.GetComponentsInChildren<KButton>().First().name == "Inspect_BasicPlantFood", "Exact match first");
        var meal = Find(quickRows, "Inspect_BasicPlantFood");
        UiRegression.Measure("expand result", () => Click(Find(quickRows, "Inspect_BasicPlantFood")));
        Check(Find(quickRows, "Inspect_BasicPlantFood") == meal, "Expansion retains existing search rows");
        yield return null;
        UiRegression.CheckTarget(Find(quickRows, "Inspect_BasicPlantFood"));
        UiRegression.CheckTarget(Find(quickRows, "Track_BasicPlantFood"));
        UiRegression.Screenshot("search");
        yield return null;
        Click(Find(quickRows, "Track_BasicPlantFood"));
        Check(!trackedResources.SetEquals(initial), "Quick tracking updates the world");
        Click(Find(quickRows, "Track_BasicPlantFood"));
        Click(Find(quickRows, "QuickSources"));
        Check(view == View.Table && selected?.Id == "BasicPlantFood" && trackedResources.SetEquals(initial), "Preview and track separately");
        var preview = selected.Value;
        if (narrow) Click(detailBack);
        Click(averageButton);
        Check(selected == preview && rowImages.ContainsKey(preview), "Changing the period keeps the preview");
        Click(previousButton);
        Click(Find(panelBody, "BackToQuick"));
        bool wasPinned = IsTracked(preview);
        if (wasPinned) Click(Find(quickRows, "Track_BasicPlantFood"));
        Check(!IsTracked(preview), "Start an untracked preview");
        Click(Find(quickRows, "QuickPlan"));
        Check(planKey == preview && view == View.Operations, "Quick plan keeps its target");
        Click(Find(opLeft, "PlanSources"));
        Check(view == View.Table && selected == preview && inspectorSection == InspectorSection.Sources &&
            !IsTracked(preview) && rowImages.ContainsKey(preview), "Plan opens sources without changing tracking");
        if (narrow) Click(detailBack);
        Click(averageButton);
        Check(selected == preview && rowImages.ContainsKey(preview), "Period keeps an untracked preview");
        Click(previousButton);
        Click(Find(panelBody, "BackToQuick"));
        Check(quickSearch.text == "米虱", "Keep quick query after preview");
        if (wasPinned) Click(Find(quickRows, "Track_BasicPlantFood"));
        Check(trackedResources.SetEquals(initial), "Preview restored the original tracking list");
        quickSearch.text = "氧气";
        Click(Find(quickRows, "Inspect_Oxygen"));
        Check(Text(quickRows).Contains("-161") && Find(quickRows, "QuickLocate").isInteractable, "Oxygen can be inspected directly");
        quickSearch.text = "";
        if (IsTracked(new ResourceKey("Oxygen", FlowUnit.Kilograms)))
        {
            Click(Find(quickRows, "Inspect_Oxygen"));
            yield return null;
            UiRegression.Screenshot("quick-air");
            yield return null;
            Click(Find(quickRows, "Inspect_Oxygen"));
        }
        Click(quickManage);
        Click(clearChoicesButton);
        yield return null;
        foreach (var target in new[] { pages[View.Table].Button, pages[View.Operations].Button, pages[View.Lab].Button, pages[View.Graph].Button, pages[View.Ranch].Button, pages[View.Guide].Button, pages[View.Calculator].Button })
        {
            Check(target.isInteractable, "Picker navigation enabled: " + Caption(target).text);
            UiRegression.CheckTarget(target);
        }
        CheckLabels(new[] { pickerStatus }, "pending selection");
        UiRegression.Screenshot("picker-navigation");
        yield return null;
        UiRegression.CheckTarget(themeButton);
        var priorTheme = dark;
        var initialColor = panelBody.GetComponent<Image>().color;
        var pointer = new PointerEventData(UIEventSystem.current);
        ExecuteEvents.Execute(themeButton.gameObject, pointer, ExecuteEvents.pointerEnterHandler);
        var wash = themeButton.transform.Find("PointerWash").GetComponent<Image>();
        Check(wash.enabled && !wash.raycastTarget, "Hover paint never takes pointer input");
        ExecuteEvents.Execute(themeButton.gameObject, pointer, ExecuteEvents.pointerDownHandler);
        Check(wash.color.a > 0.20f, "Pressed state");
        ExecuteEvents.Execute(themeButton.gameObject, pointer, ExecuteEvents.pointerUpHandler);
        ExecuteEvents.Execute(themeButton.gameObject, pointer, ExecuteEvents.pointerExitHandler);
        Check(!wash.enabled, "Hover released");
        Click(themeButton);
        yield return null;
        Check(dark != priorTheme && panelBody.GetComponent<Image>().color == PanelColor && PanelColor != initialColor &&
            pendingResources.Count == 0 && KPlayerPrefs.GetInt(ThemeKey,-1) == (dark ? 1 : 0), "Theme changes without applying or losing edits");
        var plates = pickerList.GetComponentsInChildren<Image>(true).Where(i => i.name == "IconPlate").ToArray();
        Check(plates.Length > 0 && plates.All(i => i.enabled == dark && !i.raycastTarget), "Dark icon plates preserve hits");
        UiRegression.Screenshot("picker-theme");
        yield return null;
        Click(themeButton);
        Check(panelBody.GetComponent<Image>().color == initialColor && plates.All(i => i.enabled == dark),
            "Theme roundtrip restores the original surface and icons");
        Click(pages[View.Table].Button);
        Check(view == View.Table && trackedResources.SetEquals(initial), "Direct navigation cancels pending edits");
        Click(Find(panelBody, "BackToQuick"));
        Click(quickFull);
        Check(view == View.Table, "Full ledger reachable");
        yield return null;
        Canvas.ForceUpdateCanvases();
        UiRegression.Note($"Ledger width {ledgerPane.rect.width}, filters: " + string.Join(", ",
            filterButtons.Values.Select(b => $"{Caption(b).text} {b.GetComponent<LayoutElement>().preferredWidth}")));
        UiRegression.Screenshot("filters");
        yield return null;
        Check(!moreFiltersButton.gameObject.activeSelf, "Seven filters fit the ledger");
        foreach (var filter in extraFilters)
        {
            yield return null;
            UiRegression.CheckTarget(filterButtons[filter]);
            Click(filterButtons[filter]);
            Check(balanceFilter == filter && !popup.gameObject.activeSelf, "Direct filter: " + filter);
        }
        // Simulate a cramped pane and then restore this viewport without reopening the panel.
        var originalEdge = ledgerPane.offsetMax;
        ledgerPane.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, 390);
        UpdateFilterButtons(LedgerResources());
        Check(moreFiltersButton.gameObject.activeSelf && extraFilters.All(f => !filterButtons[f].gameObject.activeSelf),
            "Only a cramped ledger uses overflow");
        Click(moreFiltersButton);
        var options = popup.GetComponentsInChildren<KButton>().Where(item => item.name == "PopupOption").ToArray();
        Check(options.Length == 3, "Overflow retains all three extra filters");
        Click(options[1]);
        Check(balanceFilter == BalanceFilter.TheoryRemainder && !popup.gameObject.activeSelf, "Overflow selects the same filter");
        ledgerPane.offsetMax = originalEdge;
        ledgerPane.offsetMin = Vector2.zero;
        UpdateFilterButtons(LedgerResources());
        Check(!moreFiltersButton.gameObject.activeSelf && filterButtons[balanceFilter].gameObject.activeInHierarchy,
            "Restoring width restores the selected filter");
        Click(filterButtons[BalanceFilter.All]);

        var originals = trackedResources.ToHashSet();
        Click(pickerButton);
        Click(clearChoicesButton);
        Click(Find(pickerView, "CancelTracking"));
        Check(trackedResources.SetEquals(originals), "Cancel retained the prior tracked list");
        Click(pickerButton);
        Click(checkResultsButton);
        Click(Find(pickerView, "ApplyTracking"));
        Check(rowImages.Count >= 100, "All available saved resources can be displayed");
        Check(!moreFiltersButton.gameObject.activeSelf, "Three-digit counts fit the ledger");
        UiRegression.Note($"Picker navigation and seven direct filters passed at {ledgerPane.rect.width} units with {rowImages.Count} rows.");

        if (expandColumns)
            Click(columnsButton);
        Check(ledgerPane.gameObject.activeInHierarchy && inspectorPane.gameObject.activeInHierarchy != narrow, "Default ledger layout");
        Check(Row(new ResourceKey("Sand", FlowUnit.Kilograms)).GetComponentsInChildren<TextMeshProUGUI>()
            .All(label => label.name != "ActualOutput"), "Default ledger shows stock before flows");
        Canvas.ForceUpdateCanvases();
        CheckLabels(panelBody.Find("TitleBar").GetComponentsInChildren<TextMeshProUGUI>(), "snapshot controls");
        CheckLabels(panelBody.Find("Toolbar").GetComponentsInChildren<TextMeshProUGUI>(), "navigation");
        CheckLabels(tableHeader.GetComponentsInChildren<TextMeshProUGUI>(), "net header");
        CheckLabels(tableView.GetComponentsInChildren<TextMeshProUGUI>().Where(label =>
            label.transform.parent.GetComponent<KButton>() != null && label.GetComponentInParent<KScrollRect>() == null), "ledger controls");
        Check(Text(tableHeader).Contains("现有数量") && !Text(table).Contains("小计差") && !Text(table).Contains("待定"), "No provisional totals on ledger");
        CheckLabels(table.GetComponentsInChildren<TextMeshProUGUI>(), "stocks");
        UiRegression.Note(Text(table).Substring(0, Math.Min(360, Text(table).Length)));
        UiRegression.Screenshot("ledger");
        yield return null;

        Click(markButton);
        Check(Comparing && Text(tableHeader).Contains("对比变化") && StockChange(ResourceKey.Electricity) == 0, "Instant stock baseline");
        Click(refresher);
        Check(Comparing && StockChange(ResourceKey.Electricity) == 0 && rowImages.Count > 100, "Paused refresh preserves matching baseline");
        var preserved = PlannerSession.Baseline;
        Click(filterButtons[BalanceFilter.ActualDeficit]);
        Click(filterButtons[BalanceFilter.All]);
        Check(HasBaseline && expandColumns && !Comparing, "Flow filter retains the stock mark");
        Click(columnsButton);
        Click(averageButton);
        Click(previousButton);
        Check(Comparing && PlannerSession.Baseline == preserved, "Return from flows and means with original stock mark");
        Click(markButton);
        Check(!HasBaseline, "Explicit end clears mark");
        Click(columnsButton);
        yield return null;
        Check(rowImages.Values.All(w => w.Image.GetComponent<ToolTip>() == null && w.Image.GetComponent<ReadingHint>() == null),
            "No row-wide hints across the ledger");
        var scrollList = table.GetComponentInParent<ScrollRect>();
        float originalScroll = scrollList.verticalNormalizedPosition;
        var scanPointer = new PointerEventData(UIEventSystem.current) {scrollDelta = Vector2.down};
        foreach (var w in rowImages.Values.Take(10))
        {
            ExecuteEvents.Execute(w.Image.gameObject,scanPointer,ExecuteEvents.pointerEnterHandler);
            scrollList.verticalNormalizedPosition = Mathf.Max(0,scrollList.verticalNormalizedPosition - 0.01f);
            yield return null;
            ExecuteEvents.Execute(w.Image.gameObject,scanPointer,ExecuteEvents.pointerExitHandler);
        }
        scrollList.verticalNormalizedPosition = originalScroll;
        Check(!table.GetComponentsInChildren<ToolTip>().Any(t => t.isHovering), "Reading ten rows and scrolling produced no overlay");
        var guide = Find(tableHeader, "ReadTable");
        UiRegression.CheckTarget(guide);
        Click(guide);
        yield return null;
        Check(Text(popup).Contains("预计按当前配置") && Text(popup).Contains("已知的零"), "One opt-in table guide");
        UiRegression.Screenshot("read-table");
        yield return null;
        Click(Find(popup, "DismissExplanation"));
        Check(!popup.gameObject.activeSelf, "Reading guide dismissed");
        string outputFile = Path.Combine(UiRegression.Directory, UiRegression.Phase + "-readings.tsv");
        using (var output = new StreamWriter(outputFile))
        {
            output.WriteLine("period\tresource\tunit\tplan_out\tplan_in\tplan_net\tactual_out\tactual_in\tactual_net\tgap");
            Dump("last");
            Click(averageButton);
            Dump("average");
            Click(previousButton);

            void Dump(string period)
            {
                Canvas.ForceUpdateCanvases();
                string[] fields = { "TheoryOutput", "TheoryInput", "TheoryNet", "ActualOutput", "ActualInput", "ActualNet", "FeedGap" };
                foreach (var (key, widgets) in rowImages)
                {
                    var labels = widgets.Image.GetComponentsInChildren<TextMeshProUGUI>();
                    var values = fields.Select(field => labels.Single(label => label.name == field).text
                        .Replace('\n', ' ').Replace("产 ", "").Replace("耗 ", ""));
                    output.WriteLine($"{period}\t{key.Id}\t{key.Unit}\t{string.Join("\t", values)}");
                    CheckLabels(labels, key.Id + "/" + period);
                }
            }
        }
        UiRegression.Note($"Compared display fields for {rowImages.Count} resources in each time basis.");
        Click(columnsButton);
        if (narrow)
        {
            var key = rowImages.Keys.ElementAt(7);
            table.anchoredPosition = new Vector2(0, LedgerNetHeight * 4);
            Vector2 position = table.anchoredPosition;
            Click(Row(key));
            Click(detailBack);
            Check(Vector2.Distance(position, table.anchoredPosition) < 0.5f, "Narrow inspector preserves the ledger position");
        }

        var sand = new ResourceKey("Sand", FlowUnit.Kilograms);
        Check(world.Stocks.Read(sand).Change == 0 && !Text(Row(sand)).Contains("53.73"), "Sand unchanged despite recorded subtotal");
        Click(filterButtons[BalanceFilter.StockDeficit]);
        Check(!rowImages.ContainsKey(sand) && rowImages.Count > 0 && rowImages.Keys.All(k => world.Stocks.Read(k).Change < 0), "Falling stocks are independent of device deficits");
        Click(filterButtons[BalanceFilter.ActualDeficit]);
        Check(!rowImages.ContainsKey(sand), "Subtotal is not included in actual deficits");
        Click(averageButton);
        Check(rowImages.ContainsKey(sand) == (!world.Records.Period(sand).Conflict && world.Records.AverageNet(sand).Amount < 0), "Conflicting means do not trigger warnings");
        Click(previousButton);
        Click(filterButtons[BalanceFilter.All]);

        tableSearch.text = "不匹配的资源";
        Check(rowImages.Count == 0 && Text(table).Contains("清除筛选"), "No matches has a reset action");
        tableSearch.text = "氧气";
        var oxygenTarget = new ResourceKey("Oxygen", FlowUnit.Kilograms);
        Click(Row(oxygenTarget));
        Click(inspectorButtons[InspectorSection.Overview]);
        UiRegression.Note(Text(details));
        Check(Text(details).Contains("已探索区域") && Text(details).Contains("705"), "Oxygen in tiles and demand");
        Canvas.ForceUpdateCanvases();
        CheckLabels(details.GetComponentsInChildren<TextMeshProUGUI>(), "oxygen summary");
        UiRegression.Screenshot("oxygen");
        yield return null;
        Click(Find(details, "OpenSupplyPlan"));
        UiRegression.Note(Text(opLeft) + "\n" + Text(opRight));
        Check(Text(opRight).Contains("能供应") && Text(opRight).Contains("可供满载"), "Chain and local pipe storage");
        Check(Find(opRight, "VentShare") != null, "Relevant upstream vent has a dormancy reserve");
        Click(Find(opRight, "VentShare"));
        Check(ventPercent == 25, "Vent share can be varied independently");
        Check(!Text(opRight).Contains("二氧化碳 · 可供满载"), "Room gas is not a piped inlet");
        Canvas.ForceUpdateCanvases();
        CheckLabels(operationsView.GetComponentsInChildren<TextMeshProUGUI>(), "plan");
        UiRegression.Screenshot("inputs");
        yield return null;
        Click(Find(opLeft, "RecoverTiles"));
        Check(recoveryPercent == 25 && Text(opRight).Contains("假设取用"), "One-time recovery scenario shown separately");
        Click(Find(opLeft, "DemandPercent"));
        Click(popup.GetComponentsInChildren<KButton>().Single(b => b.name == "PopupOption" && Caption(b).text == "125%"));
        Check(planPercent == 125 && Text(opLeft).Contains("125%"), "Demand scenario updated");
        Click(Find(opLeft, "ChooseTarget"));
        Check(popup.gameObject.activeSelf, "Resource selector");
        ClosePopup();
        Click(pages[View.Table].Button);
        if (narrow && !compactDetailOpen) Click(Row(oxygenTarget));
        Click(inspectorButtons[InspectorSection.Overview]);
        if (narrow) Click(detailBack);
        tableSearch.text = "精炼碳";
        var carbon = new ResourceKey("RefinedCarbon", FlowUnit.Kilograms);
        Check(rowImages.Count == 1 && rowImages.ContainsKey(carbon), "Search is limited to the tracked list");
        Click(Row(carbon));
        Check(selected == carbon && Text(details).Contains("25"), "Refined carbon forecast");
        Click(Find(details, "OpenSupplyPlan"));
        UiRegression.Note(Text(opLeft) + "\n" + Text(opRight));
        Check(planPercent == 100 && Text(opLeft).Contains("25") && Text(opLeft).Contains("能满足目标"), "Gross chain demand is retained");
        Check(Text(opRight).Contains("其中生产自用"), "Internal demand explained in plan");
        Check(Text(opRight).Contains("（整份）") && !Text(opRight).Contains("0.0139"), "Stock advice rounds to whole items");
        Click(pages[View.Table].Button);
        if (narrow && !compactDetailOpen) Click(Row(carbon));
        Canvas.ForceUpdateCanvases();
        CheckLabels(details.GetComponentsInChildren<TextMeshProUGUI>(), "carbon summary");
        Check(ledgerPane.gameObject.activeInHierarchy != narrow && inspectorPane.gameObject.activeInHierarchy, "Resource opens the correct detail layout");
        UiRegression.Screenshot("overview");
        yield return null;

        Click(inspectorButtons[InspectorSection.Measurements]);
        Click(Find(details, "Help_查看清点与差额"));
        Check(Text(details).Contains("-37.498"), "Inventory reconciliation keeps the independent difference");
        if (narrow)
            Click(detailBack);
        Click(averageButton);
        if (narrow)
        {
            Click(Row(carbon));
            Check(inspectorSection == InspectorSection.Measurements, "Narrow selection preserves the detail tab");
        }
        Check(Text(details).Contains("逐周期记录"), "Daily history can be reached in mean mode");
        Click(Find(details, "DailyResourceHistory"));
        Check(showDailyHistory && Text(details).Contains("290"), "Daily history opened");
        Click(inspectorButtons[InspectorSection.Sources]);
        Check(Text(details).Contains("窑炉"), "Grouped sources remain available");
        Check(!Text(details).Contains("生产安排"), "Source list is separate from supply modeling");
        var kiln = details.GetComponentsInChildren<KButton>().FirstOrDefault(button => button.name == "SourceInstance" &&
            Text(button).Contains("窑炉"));
        Check(kiln != null, "Kiln instance row exists");
        var sourceInfo = details.GetComponentsInChildren<KButton>().First(b => b.name == "ExplainSource");
        Click(sourceInfo);
        yield return null;
        Check(popup.gameObject.activeSelf && Text(popup).Contains("理论"),"Source explanations available on demand");
        UiRegression.Screenshot("source-evidence");
        yield return null;
        Click(Find(popup,"DismissExplanation"));
        Click(kiln);
        Check(sourceInstance != null && detailLocate.gameObject.activeInHierarchy, "Instance inspection retains game location");
        Click(detailBack);
        Check(sourceInstance == null && inspectorSection == InspectorSection.Sources, "Instance returns to sources");

        Click(inspectorButtons[InspectorSection.Overview]);
        Click(Find(details, "GraphFromResource"));
        Check(view == View.Graph && graphFocus?.Resources.Contains(carbon) == true, "Flow graph starts focused on the resource");
        Check(graphCards.Keys.Count(n => n.IsMaterial) == 1, "Local graph hides unrelated materials");
        Canvas.ForceUpdateCanvases();
        CheckLabels(graphContent.GetComponentsInChildren<TextMeshProUGUI>(), "local flow");
        UiRegression.Screenshot("flow");
        yield return null;
        Click(pages[View.Table].Button);
        Check(view == View.Table && selected == carbon && tableSearch.text == "精炼碳", "Flow returns to the prior ledger");
        if (narrow)
        {
            Click(detailBack);
            Check(ledgerPane.gameObject.activeInHierarchy && !inspectorPane.gameObject.activeInHierarchy &&
                tableSearch.text == "精炼碳" && UIEventSystem.current.currentSelectedGameObject == Row(carbon).gameObject,
                "Narrow return restores the list, query and focus");
        }

        Click(pages[View.Operations].Button);
        Check(view == View.Operations && Text(opLeft).Contains("变少") && !Text(opLeft).Contains("待核"), "Diagnosis opens with stock losses");
        Canvas.ForceUpdateCanvases();
        CheckLabels(operationsView.GetComponentsInChildren<TextMeshProUGUI>(), "diagnosis");
        UiRegression.Screenshot("start");
        yield return null;
        Click(Find(opTabs, "Topic0"));
        Check(!Text(opLeft).Contains("若全部由电解供氧") && !Text(opRight).Contains("上期产出 · "), "Current status is separate from theory and history");
        yield return null;
        UiRegression.Screenshot("utilities-now");
        yield return null;
        Click(Find(opRight, "UtilityDetails"));
        Check(view == View.Operations && Text(opLeft).Contains("705") && Text(opRight).Contains("电解器"), "Demand and local probes");
        Check(Text(opRight).Contains("连通 2 台电解器") && !Text(opRight).Contains("WaterPurifier") &&
            Text(opLeft).Contains("158.78") && Text(opLeft).Contains("444 kg"), "Connected water supply and filter scenario");
        UiRegression.Note(Text(opLeft) + "\n" + Text(opRight));
        Canvas.ForceUpdateCanvases();
        var nav = (RectTransform)pages[View.Operations].Button.transform;
        var sub = (RectTransform)Find(opTabs,"Topic0").transform;
        float gap = nav.TransformPoint(nav.rect.min).y - sub.TransformPoint(sub.rect.max).y;
        Check(gap >= 0, "Diagnosis navigation hitboxes overlap");
        UiRegression.Note("Navigation gap " + gap);
        UiRegression.Screenshot("utilities");
        yield return null;
        Click(Find(opTabs, "Topic1"));
        UiRegression.Note(Text(opLeft) + "\n" + Text(opRight));
        Check(Text(opLeft).Contains("抽水马桶 ×3"), "Group real fixtures once");
        UiRegression.Screenshot("rooms");
        yield return null;
        Click(Find(opTabs, "Topic4"));
        UiRegression.Note(Text(opLeft) + "\n" + Text(opRight));
        Check(Text(opLeft).Contains("全殖民地") && Text(opLeft).Contains("电力结余") && Text(opRight).Contains("食物记录"), "Native report and local food ledger have separate clocks");
        Canvas.ForceUpdateCanvases();
        CheckLabels(operationsView.GetComponentsInChildren<TextMeshProUGUI>(), "journal");
        UiRegression.Screenshot("journal");
        yield return null;
        Click(Find(opLeft, "ChooseDay"));
        Click(popup.GetComponentsInChildren<KButton>().Where(b => b.name == "PopupOption").ElementAt(1));
        Check(journalDay == PlannerSession.Current.Journal.Days[1].Number, "Native report selector");
        Click(Find(opTabs, "Topic2"));
        Check(planKey == carbon && ventPercent == 100 && !Text(opLeft).Contains("专项") &&
            !Text(opRight).Contains("休眠储备"), "Plan keeps its target without unrelated controls");
        Click(Find(opRight, "ToggleDispatch"));
        UiRegression.Note(Text(opLeft) + "\n" + Text(opRight));
        Check(Text(opRight).Contains("20 次") && Text(opRight).Contains("窑炉"), "Whole kiln orders for current target");
        Canvas.ForceUpdateCanvases();
        CheckLabels(operationsView.GetComponentsInChildren<TextMeshProUGUI>(), "dispatch");
        UiRegression.Screenshot("dispatch");
        yield return null;
        Click(Find(opLeft, "BudgetHorizon"));
        Click(popup.GetComponentsInChildren<KButton>().Single(b => b.name == "PopupOption" && Caption(b).text.StartsWith("16 ")));
        Check(planDays == 16 && Text(opRight).Contains("4 次"), "Changing the horizon updates visible counts");
        Click(Find(opLeft, "ChooseTarget"));
        Click(popup.GetComponentsInChildren<KButton>().Single(b => b.name == "PopupOption" && Text(b).StartsWith("硫 (")));
        Check(planKey?.Id == "Sulfur" && !dispatchExpanded, "Sulfur is an ordinary selectable material");
        Click(Find(opRight, "ToggleDispatch"));
        UiRegression.Note(Text(opLeft) + "\n" + Text(opRight));
        Check(Text(opRight).Contains("海洋钻机") && Text(opRight).Contains("3 次"), "Whole vent clearings for 16 cycles");
        Click(Find(opTabs, "Topic3"));
        Check(Text(opLeft).Contains("变少"), "Stock loss list");
        Click(opLeft.GetComponentsInChildren<KButton>().First(b => b.name == "RiskResource"));
        Check(view == View.Table && inspectorPane.gameObject.activeInHierarchy && selected.HasValue, "Watchlist opens resource details");
        if (narrow) Click(detailBack);
        Click(pages[View.Operations].Button);
        Check(view == View.Operations && Text(opLeft).Contains("变少"), "Watchlist available on ledger");
        Click(pages[View.Lab].Button);
        Check(view == View.Lab && trialMembers.Count == 0 && !Find(opTabs,"StartTrial").isInteractable, "No implicit selection");
        void SelectAir()
        {
            Click(Find(opLeft, "TrialGroups"));
            Click(popup.GetComponentsInChildren<KButton>().Single(b => b.name == "PopupOption" && Caption(b).text == "供水制氧组"));
        }
        SelectAir();
        Check(trialMembers.Count >= 3, "Trial preset");
        Click(Find(opTabs, "TrialLength"));
        var lengths = popup.GetComponentsInChildren<KButton>().Where(b => b.name == "PopupOption").ToArray();
        Check(lengths.Length == 8, "Choose the trial length directly");
        Click(lengths[0]);
        trialSearch.text = "电解器";
        Check(Text(opRight).Contains("电解器") && !Text(opRight).Contains("人力发电机"), "Trial device search");
        yield return null;
        UiRegression.Screenshot("lab-search");
        yield return null;
        Check(Text(opLeft).Contains("不在搜索结果中"), "Hidden selected members are identified.");
        var chosenSites = trialMembers.ToHashSet();
        Click(themeButton);
        yield return null;
        Check(trialSearch.text == "电解器" && trialMembers.SetEquals(chosenSites), "Keep device filter and selection on recolor");
        UiRegression.Screenshot("lab-theme");
        yield return null;
        Click(themeButton);
        var remove = opLeft.GetComponentsInChildren<KButton>().Single(b => b.name == "RemoveTrialSite" && Text(b.transform.parent).Contains("净水器"));
        Check(((RectTransform)remove.transform).anchorMin.x > 0.8f, "Removal is confined to the row end");
        UiRegression.CheckTarget(remove);
        Click(remove);
        Check(!Text(opLeft).Contains("不在搜索结果中"), "Hidden selection can be removed");
        SelectAir();
        Check(trialSearch.text == "" && Text(opLeft).Contains("净水器"), "Changing group clears stale device search.");
        Click(Find(opTabs, "StartTrial"));
        Check(Meter.Running && Meter.Log.Current.Opening.Count > 0, "Trial starts with internal inventory");
        UiRegression.Screenshot("lab");
        yield return null;
        Click(Find(opTabs, "StopTrial"));
        Check(!Meter.Running, "Stop trial from UI");
        Check(!Text(opRight).Contains("采样最低") && !trialSearch.gameObject.activeInHierarchy, "Summary first");
        Click(Find(opLeft, "TrialDetails"));
        Check(Text(opRight).Contains("采样最低") && Text(opRight).Contains("额外流量"), "Trial minimum and boundary explanation");
        Canvas.ForceUpdateCanvases();
        opRight.GetComponentInParent<ScrollRect>().verticalNormalizedPosition = 0;
        UiRegression.Screenshot("stock");
        yield return null;
        TrialGroup(Array.Empty<BuildingComplete>());
        Check(Text(opLeft).Contains("替换上次结果") && !Text(opRight).Contains("采样最低"), "No stale result in setup");
        Click(Find(opTabs,"LastTrial"));
        Check(!choosingTrial && trialMembers.SetEquals(Meter.Log.Current.Members.Keys), "Result restores measured devices");
        Click(pages[View.Ranch].Button);
        Click(plantModeButton);
        Check(showPlants && ranchAnimals.childCount > 0 && ranchDetails.childCount > 0, "Plant list and individual details");
        Click(animalModeButton);
        Check(!showPlants && ranchAnimals.childCount > 0 && ranchDetails.childCount > 0, "Animal list and individual details");
        Click(pages[View.Guide].Button);
        Check(view == View.Guide && guideColony.text.Length > 0, "Guide remains available");
        var topic = guideView.GetComponentsInChildren<KButton>().Skip(1).First(button => button.name == "GuideTopic");
        var explanation = topic.transform.parent.GetChild(topic.transform.GetSiblingIndex() + 1);
        Check(!explanation.gameObject.activeInHierarchy, "Guide topics start condensed");
        Click(topic);
        Check(explanation.gameObject.activeInHierarchy, "Guide topic can be expanded");
        Click(pages[View.Calculator].Button);
        Check(view == View.Calculator && calculatorResults.childCount > 0, "Calculator remains available");
        Click(calculatorTabs[CalculatorMode.Heat]);
        var startTemperature = calculatorFields["heat.start"];
        string temperature = startTemperature.text;
        startTemperature.text = "invalid";
        Check(startTemperature.GetComponent<Outline>().effectColor == DeficitColor &&
            Text(calculatorResults).Contains("需要有效数字"), "Calculator marks an invalid field and explains it");
        startTemperature.text = temperature;
        Check(startTemperature.GetComponent<Outline>().effectColor != DeficitColor, "A corrected field clears its error");

        Click(pages[View.Table].Button);
        var report = PlannerSession.Current;
        int originalWorld = worldId;
        var probeWorld = new WorldReport(int.MaxValue, "验证星球");
        probeWorld.Records.NativeInventory = new Lazy<NativeInventoryHistory>(() => new NativeInventoryHistory(new()));
        probeWorld.Stocks = new StockBook(probeWorld, report.Cycle, Array.Empty<NativeInventoryBoundary>());
        probeWorld.Add(ResourceKey.Defaults[2],new FlowSource("alternate", "替代氧源"), 123, true);
        savedView.TrackedByWorld[probeWorld.Id] = "";
        report.Worlds.Add(probeWorld);
        Render();
        Click(worldButton);
        Click(popup.GetComponentsInChildren<KButton>().Last(button => button.name == "PopupOption"));
        Check(worldId == probeWorld.Id && Caption(worldButton).text.Contains(probeWorld.Name) && selected == null,
            "World chooser clears the previous resource in an empty world");
        OpenOperations(0);
        Check(Text(opRight).Contains("替代氧源") && !Text(opLeft).Contains("净化需滤料") &&
            !Text(opRight).Contains("连通 2 台"), "Alternate oxygen without any electrolyzer or inherited pipe data");
        Click(pages[View.Table].Button);
        Click(worldButton);
        Click(popup.GetComponentsInChildren<KButton>().First(button => button.name == "PopupOption"));
        Check(worldId == originalWorld && rowImages.Count >= 100, "Per-world tracked selection returns intact");
        report.Worlds.Remove(probeWorld);
        Render();
        OpenOperations(0);
        var site = Sites("Electrolyzer").First();
        var op = site.GetComponent<Operational>();
        var power = site.GetComponent<EnergyConsumer>();
        var electrolyzer = site.GetComponent<Electrolyzer>();
        var flag = AccessTools.Property(typeof(EnergyConsumer), "IsPowered");
        bool wasActive = op.IsActive, wasPowered = power.IsPowered;
        try
        {
            var test = new WaterProbe(site, false);
            op.SetActive(false);
            flag.SetValue(power, false);
            test.Observe(0, 0);
            Check(test.For(0).Power == 1, "Unpowered takes priority over missing water");
            flag.SetValue(power, true);
            BlockedOutletFixture.Target = electrolyzer;
            op.SetActive(false);
            test.Observe(0, 3);
            var sample = test.For(0);
            UiRegression.Note($"Controlled check, powered={power.IsPowered}, active={op.IsActive}, room={AccessTools.Property(typeof(Electrolyzer), "RoomForPressure").GetValue(electrolyzer)}, states={sample.Power}/{sample.Active}/{sample.Pressure}/{sample.Dry}/{sample.Disabled}/{sample.Other}");
            Check(test.For(0).Pressure == 1, "Simulated pressure rejection visible");
        }
        finally
        {
            BlockedOutletFixture.Target = null;
            flag.SetValue(power, wasPowered);
            op.SetActive(wasActive);
        }
        var sieve = Sites("WaterPurifier").Single().GetComponent<KSelectable>();
        Click(Find(opRight, "LocateWaterPurifier"));
        yield return null;
        Check(sieve.IsSelected, "Locate selected actual sieve in colony");
        ResourcePlanningPanel ReturnFromDevice()
        {
            var entry = UnityEngine.Object.FindObjectsByType<KButton>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Single(button => button.name == "ResourceBalanceEntry" && button.isInteractable);
            UiRegression.CheckTarget(entry);
            Click(entry);
            return UnityEngine.Object.FindFirstObjectByType<ResourcePlanningPanel>();
        }
        for (int i = 0; i < 18; i++) yield return null;
        var again = ReturnFromDevice();
        yield return null;
        Check(again.view == View.Operations && again.topic == 0, "Reopen from utilities at the same diagnosis");
        bool themeJourney = Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_REVIEW") == "1";
        if (themeJourney)
        {
            UiRegression.CheckTarget(again.themeButton);
            Click(again.themeButton);
        }
        Click(Find(again.panelBody, "BackToQuick"));
        again.quickSearch.text = "";
        Click(again.quickManage);
        Click(again.clearChoicesButton);
        var choices = again.pickerList.GetComponentsInChildren<KButton>();
        for (int i = 0; i < again.visibleChoices.Length; i++)
            if (ResourceKey.Defaults.Contains(again.visibleChoices[i]) || again.visibleChoices[i] == ResourceKey.FoodEnergy)
                Click(choices[i]);
        Click(Find(again.pickerView, "ApplyTracking"));
        if (again.quickExpanded?.Id != "Oxygen") Click(Find(again.quickRows, "Inspect_Oxygen"));
        if (!again.HasBaseline) Click(again.quickMark);
        var speed = SpeedControlScreen.Instance;
        speed.SetSpeed(2);
        for (int i = 0; i < 8 && speed.IsPaused; i++) speed.TogglePause(false);
        float started = GameClock.Instance.GetTimeSinceStartOfCycle();
        for (int i = 0; i < 1100 && GameClock.Instance.GetTimeSinceStartOfCycle() < started + 14; i++)
            yield return null;
        Check(GameClock.Instance.GetTimeSinceStartOfCycle() >= started + 14, "Simulation runs under the compact window");
        if (!speed.IsPaused) speed.TogglePause(false);
        again.nextCheck = 0;
        again.quickSlot = -1;
        again.RefreshQuick();
        Check(again.quickDelta.text.Contains("对比") && again.quickItems[ResourceKey.Defaults[2]].Delta.text.Contains("-"),
            "The stock comparison advances without a full refresh");
        string liveOxygen = again.quickItems[ResourceKey.Defaults[2]].Amount.text;
        Click(again.quickRefresh);
        Check(again.quickDelta.text.Contains("对比") && !again.quickDelta.text.Contains("刷新"), "Mark still auto-updates after manual refresh");
        Check(again.quickItems[ResourceKey.Defaults[2]].Amount.text == liveOxygen, "Current stock matches a full refresh");
        yield return null;
        UiRegression.Note(Text(again.quickRows));
        UiRegression.Screenshot("live");
        yield return null;
        var locate = again.quickRows.GetComponentsInChildren<KButton>().FirstOrDefault(b => b.name == "QuickLocate")
            ?? Find(again.adviceBand, "FollowAdvice");
        UiRegression.CheckTarget(locate);
        Click(locate);
        for (int i = 0; i < 22; i++) yield return null;
        UiRegression.Screenshot("located");
        yield return null;
        var returned = ReturnFromDevice();
        yield return null;
        Check(returned.view == View.Quick && returned.quickExpanded?.Id == "Oxygen", "Reopen from quick locate on oxygen");
        UiRegression.Screenshot("return");
        yield return null;
        if (themeJourney)
        {
            Check(dark != priorTheme && returned.quickBody.GetComponent<Image>().color == RowColor &&
                returned.panelBody.GetComponent<Image>().color != initialColor, "New HUD window respects stored theme");
            Click(returned.quickFull);
            yield return null;
            UiRegression.CheckTarget(returned.themeButton);
            Click(returned.themeButton);
            Click(Find(returned.panelBody, "BackToQuick"));
            yield return null;
            Check(dark == priorTheme && returned.view == View.Quick, "Restored chosen theme");
            UiRegression.Note("Remembered theme through location, closing and reopening.");
        }
        UiRegression.Note("Device probes, native power and simulated pressure flags, room grouping, budget, watchlist, trial controls and locate passed.");
        UiRegression.Note("World chooser checked with an additional in-memory report because the save has one discovered world.");
        UiRegression.Note("HUD entry, filters, search, staged tracking, detail tabs, daily history, instance, flow return, ranch and tools passed.");
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_REVIEW") == "1")
        {
            // One continuous play session. Start with cold-load assertions above, then
            // exercise read-only surveys, temporary status flags, and timed runs last.
            Check(!Meter.Running && speed.IsPaused, "Ready to continue review");
            if (returned.HasBaseline) Click(returned.quickMark);
            returned.quickExpanded = null;
            returned.RenderQuick();
            yield return null;
            UiRegression.Note("Same save: area, food and chain");
            var journey = returned.VerifyJourney();
            while (journey.MoveNext()) yield return journey.Current;
            Check(PlayerController.Instance.IsUsingDefaultTool(), "Survey closed");
            var diagnostics = ReturnFromDevice();
            yield return null;
            UiRegression.Note("Same save: machine stops");
            var stops = diagnostics.VerifyStops();
            while (stops.MoveNext()) yield return stops.Current;
            Check(PlayerController.Instance.IsUsingDefaultTool(), "Stop inspection closed");
            var experiment = ReturnFromDevice();
            yield return null;
            UiRegression.Note("Same save: compare");
            var comparison = experiment.VerifyComparison();
            while (comparison.MoveNext()) yield return comparison.Current;
            UiRegression.Note("One-load UI review passed.");
        }
    }

    private IEnumerator VerifyStops()
    {
        void Check(bool ok, string text) => UiRegression.Require(ok,text);
        string Text(Component area) => string.Join(" | ",area.GetComponentsInChildren<TextMeshProUGUI>().Select(t=>t.text));
        void Click(Component area, string name)
        {
            var b=area.GetComponentsInChildren<KButton>().First(b=>b.name==name);
            UiRegression.CheckTarget(b);
            UiRegression.Click(b);
        }
        var speed=SpeedControlScreen.Instance;
        if(!speed.IsPaused) speed.TogglePause(false);
        var sensors=Meter.Machines.Values.Where(p=>world.Equipment.Available(p.Site)).ToArray();
        Check(sensors.Length>10 && sensors.Select(p=>p.Site.PrefabID()).Distinct().Count()>5,"Multiple machine types");
        foreach(var reason in new[] { StopReason.None, StopReason.Active, StopReason.Disabled, StopReason.Automation, StopReason.NoOrder })
            Check(!ReportStop(reason,true,true,true,true),"Ignore "+reason);
        Check(!ReportStop(StopReason.Blocked,false,true,false,false) && ReportStop(StopReason.Blocked,true,false,false,false),
            "Full outlet needs current demand");
        Check(!ReportStop(StopReason.Materials,false,false,false,false) && ReportStop(StopReason.Power,false,false,false,true),
            "Unknown demand vs verified consumer");
        var probe = new MachineProbe(sensors[0].Site,sensors[0].Site.GetComponent<Operational>());
        foreach(int slot in new[]{1,1,2,4,5}) probe.Observe(slot,StopReason.Power);
        Check(!probe.Sustained,"Paused, short or discontinuous observations");
        probe.Observe(6,StopReason.Power);
        Check(probe.Sustained,"Three consecutive samples");
        probe.Observe(7,StopReason.Active);
        Check(!probe.Sustained && probe.RecentlyActive,"Recovery clears immediately");
        double start=Meter.Now;
        speed.SetSpeed(2);
        speed.TogglePause(false);
        for(int frame=0; frame<1500 && Meter.Now-start<16;frame++) yield return null;
        if(!speed.IsPaused) speed.TogglePause(false);
        Check(Meter.Now-start>=16 && sensors.Count(p=>p.Streak>=3)>5,"Native sampling");
        UiRegression.Note("Observed "+string.Join(", ",sensors.GroupBy(p=>p.Last).Select(g=>g.Key+"="+g.Count())));
        var observed = MachineStops();
        Check(!observed.Any(g=>g.Sites.Any(b=>Meter.Machines[b].Read() is StopReason.Automation or StopReason.NoOrder or StopReason.Disabled)),
            "Disabled and unrequested production never appear");
        UiRegression.Note("Native groups: "+string.Join(" | ",observed.Select(g=>g.Title+" "+g.Why)));
        Check(observed.SelectMany(g=>g.Sites).All(b=>world.Equipment.Available(b) && Meter.Machines[b].Sustained),"Observed members");
        // Exercise common native status flags on real buildings in the disposable, paused copy.
        var candidates = sensors.Where(p=>p.Read() is StopReason.None or StopReason.EmptyPipe or StopReason.Materials or StopReason.NoIntake or StopReason.Fuel)
            .Where(p=>!p.Site.TryGetComponent<ComplexFabricator>(out _) && !p.Site.TryGetComponent<Electrolyzer>(out _))
            .GroupBy(p=>p.Site.PrefabID()).Where(g=>g.Count()>=2).OrderByDescending(g=>g.Count()).First().Take(2).ToArray();
        var flags=Db.Get().BuildingStatusItems;
        var handles = new List<(KSelectable Site, Guid Handle)>();
        try
        {
            foreach(var p in candidates)
            {
                var target=p.Site.GetComponent<KSelectable>();
                handles.Add((target,target.AddStatusItem(flags.Broken)));
                Check(p.Read()==StopReason.Broken,"Reads real broken flag");
                for(int i=0;i<3;i++) p.Observe(500000+i,p.Read());
            }
            var groups=MachineStops();
            var group=groups.First(g=>g.Sites.Contains(candidates[0].Site));
            Check(group.Cause==StopReason.Broken && group.Sites.Contains(candidates[1].Site),"Merge like failures");
            var emptyAir=new OxygenCheck(Array.Empty<BuildingComplete>(),Array.Empty<BuildingComplete>(),new(),new(),
                GameClock.Instance.GetCycle(),null,"",0,0,0);
            var advice=NextStep(emptyAir,new[]{group});
            Check(advice?.Group==group,"Generic issue reaches the priority selector");
            // Suppress unrelated air advice in this isolated copy for the button walkthrough.
            var shown=MachineAdvice(group);
            ShowAdvice(shown,true);
            showReason=true;
            ShowAdvice(shown,true);
            SizeQuick();
            yield return null;
            UiRegression.Note("Controlled: "+Text(adviceBand));
            CheckLabels(adviceBand.GetComponentsInChildren<TextMeshProUGUI>(),"Stop advice");
            UiRegression.Screenshot("stops"); yield return null;
            Click(adviceBand,"AdviceDetails");yield return null;
            Check(Text(opLeft).Contains(group.Title),"All groups reachable even with a higher priority");
            UiRegression.Screenshot("stops-overview");yield return null;
            var row=opLeft.GetComponentsInChildren<KButton>().First(b=>b.name=="PreviewStop" && Text(b).Contains(group.Title));
            UiRegression.CheckTarget(row);
            UiRegression.Click(row);
            yield return null;
            Check(Text(opRight).Contains(group.Title) && Text(opRight).Contains("维修"),"Stop reason and next action beside selection");
            UiRegression.Click(themeButton);
            yield return null;
            UiRegression.Screenshot("stops-theme");
            yield return null;
            Check(Text(opRight).Contains(group.Title), "Keep stop selection on theme change");
            UiRegression.Click(themeButton);
            UiRegression.CheckTarget(opRight.GetComponentsInChildren<KButton>().Single(b=>b.name=="InspectStopGroup"));
            Click(opRight,"ResetStop");
            yield return null;
            var locate=opLeft.GetComponentsInChildren<KButton>().First(b=>b.name=="LocateStop" && Text(b.transform.parent).Contains(group.Title));
            UiRegression.CheckTarget(locate);
            UiRegression.Click(locate);
            yield return null;
            var hud=GameScreenManager.Instance.ssOverlayCanvas.transform.Find("SurveyHUD");
            Check(Text(hud).Contains("本组") && Text(hud).Contains(SiteName(group.Sites[0])),"Focused machine group");
            Click(hud,"NextMachine");yield return null;
            Check(Text(hud).Contains(SiteName(group.Sites[1])),"Next site belongs to the same group");
            UiRegression.Screenshot("stops-group");yield return null;
            Click(hud,"Trace");yield return null;
            Click(hud,"ChainBack");yield return null;
            Check(Text(hud).Contains(SiteName(group.Sites[1])),"Trace restores group and selected machine");
            Click(hud,"SurveyExit");yield return null;
        }
        finally
        {
            foreach(var entry in handles) entry.Site.RemoveStatusItem(entry.Handle);
        }
        Check(candidates.All(p=>p.Read()!=StopReason.Broken),"Native recovery");
        UiRegression.Note("Machine selection, suppression, native sampling, grouping, diagnosis and handoff passed.");
    }

    private IEnumerator VerifyJourney()
    {
        void Check(bool ok,string name) => UiRegression.Require(ok,name);
        void Click(Component c,string name)
        {
            var btn = c.GetComponentsInChildren<KButton>().Single(b => b.name == name);
            UiRegression.CheckTarget(btn);
            UiRegression.Click(btn);
        }
        string Text(Component c) => string.Join(" | ",c.GetComponentsInChildren<TextMeshProUGUI>().Select(l=>l.text));
        var snapshot = world;
        Check(quickItems.Values.All(i=>i.Main.GetComponent<ToolTip>() == null && i.Main.GetComponent<ReadingHint>() == null),
            "Quick rows clear for reading");
        var star = quickItems.Values.First().Star;
        var delayed = star.GetComponent<ReadingHint>();
        var pointer = new PointerEventData(UIEventSystem.current) {dragging = true};
        delayed.OnPointerEnter(pointer);
        for (float until = Time.unscaledTime + 0.7f; Time.unscaledTime < until;) yield return null;
        Check(star.GetComponentInChildren<ToolTip>() == null,"No popup during drag");
        pointer.dragging = false;
        for (float until = Time.unscaledTime + 0.9f; Time.unscaledTime < until;) yield return null;
        var nativeHint = star.GetComponentInChildren<ToolTip>();
        Check(nativeHint != null && nativeHint.isHovering,$"Intentional star hover (created {nativeHint != null})");
        UiRegression.Screenshot("star");yield return null;
        pointer.scrollDelta = Vector2.up;
        yield return null;
        yield return null;
        Check(!nativeHint.isHovering, "Wheel dismisses hint");
        delayed.OnPointerExit(pointer);
        var f = snapshot.Meals;
        var close = SupplyWindow.Compare(4.435, 4.172, 1600, 3000);
        Check(close is { Tight:true, Late:false, BatchCycles: >0.53 and <0.54 } && close.Value.Timing().Contains("0.26"),
            "Use raw time and report first batch separately");
        Check(SupplyWindow.Compare(0.9,1.3,null,1) is { Late:true } &&
            SupplyWindow.Compare(0.5,0,null,1) is { Tight:true } &&
            SupplyWindow.Compare(2,null,null,0) is { Margin:null, CheckSoon:false } &&
            SupplyWindow.Compare(null,2,null,1)==null && SupplyWindow.Compare(1,double.NaN,20,1)?.Next==null &&
            SupplyWindow.Time(278.17)=="278" && SupplyWindow.Time(4.44)=="4.4","Time precision, gaps and missing deliveries");
        ResourceReading Period(int day) => new(new(day%3==0?2:0,false), new(1,false), new(day%3==0?1:-1,false));
        var trend = SupplyTrend.Analyze(10,Period,1,-1,4,false);
        var inventory = new StockBook.Fact {Now=1,Change=-1,Mean=-1,Cycles=4};
        Check(SupplyWindow.Material(inventory,trend,null) is { Historical:true, Late:true, BatchCycles:null } &&
            SupplyWindow.Material(inventory,trend,(0.8,4)) is {Historical:false, Tight:true, BatchCycles:4}, "Harvest supersedes historical scenario");
        var gap = SupplyTrend.Analyze(10,day=>day==10?default:Period(day),1,-1,4,false);
        Check(SupplyWindow.Material(inventory,gap,null)==null, "Do not interpolate unobserved output");
        inventory.Field=2;
        Check(SupplyWindow.Material(inventory,trend,(1,1))==null,"Environmental total not a delivery forecast");
        var sampleReport = new WorldReport(0,"batch");
        var material = new ResourceKey("test", FlowUnit.Units);
        sampleReport.RecordHarvest(material,2,30);
        sampleReport.RecordHarvest(material,1,10);
        sampleReport.RecordHarvest(material,1,3);
        sampleReport.RecordHarvest(material,null,700);
        Check(sampleReport.NextHarvest[material] == (1d,13d),"Only simultaneous earliest batches combined");
        UiRegression.Note("Delayed hints, timing, quantity, permissions and history guards checked.");
        var sampleFood = new MealForecast {Demand = new[] {1000d,1000d,1000d}};
        sampleFood.Food.Add((2000,new[]{true,true,false}));
        sampleFood.Food.Add((8000,new[]{false,true,true}));
        sampleFood.Food.Add((1000,new[]{false,false,false}));
        sampleFood.Allocate();
        Check(sampleFood.Cover is double days && Math.Abs(days-2)<0.00001 && sampleFood.Permitted==10000,
            "Shared stock and a restricted diet constrain cover");
        sampleFood.Demand = new[]{1000d,1000d,1000d};
        sampleFood.Food.RemoveAt(0);
        sampleFood.Allocate();
        Check(sampleFood.Cover==0 && sampleFood.WithoutFood==1,"Unserved eater");
        Check(OpeningStep(new WorldReport(0,"empty"))==null,"No assumed needs");
        UiRegression.Note($"Snapshot {snapshot.Records.ReportCycle}, history {snapshot.Records.Days.Length}, demand {snapshot.CrewCalories}, permitted {f.Permitted}, span {f.Cover}, harvest {f.Next}, rot {f.AtRisk}, breathing {snapshot.BreathingDemand}");
        UiRegression.Note("Advice " + Text(adviceBand));
        if (snapshot.CrewCalories > 0)
        {
            Check(f.Ready && f.Permitted <= snapshot.Stocks.Read(ResourceKey.FoodEnergy).Now + 0.1, "Permitted meals bounded by native stock.");
            quickSearch.text = GameText.Label(ResourceKey.FoodEnergy.Id);
            yield return null;
            var chosen = quickRows.GetComponentsInChildren<KButton>().First(b=>b.name=="Inspect_"+ResourceKey.FoodEnergy.Id);
            if(quickExpanded!=ResourceKey.FoodEnergy) UiRegression.Click(chosen);
            yield return null;
            Click(quickFacts,"ExplainNet");
            Check(Text(popup).Contains(GameText.Label(ResourceKey.FoodEnergy.Id)), "Exact stock includes its own name");
            ClosePopup();
            if (f.Window is { Tight: true } shortWindow)
                Check(Text(quickFacts).Contains(shortWindow.Timing()), "Tight supply timing reaches food facts");
            UiRegression.Note("Meals "+Text(quickFacts));
            CheckLabels(quickFacts.GetComponentsInChildren<TextMeshProUGUI>(),"Food facts");
            UiRegression.Screenshot("meals");yield return null;
            Click(quickFacts,"MealDetails");
            yield return null;
            Check(Text(opRight).Contains("口粮能接上吗"),"Diagnosis from meals");
            UiRegression.Note("Survival "+Text(opRight));
            UiRegression.Screenshot("survival");yield return null;
            UiRegression.Click(panelBody.GetComponentsInChildren<KButton>().Single(b=>b.name=="BackToQuick"));
            quickSearch.text = "";
            yield return null;
        }
        if(snapshot.Records.ReportCycle <= 5)
        {
            Check(snapshot.BreathingDemand <= 0 || NextStep(CheckOxygen(false)) != null, "Early guidance without history.");
            CheckLabels(quickBody.GetComponentsInChildren<TextMeshProUGUI>(),"Opening");
            UiRegression.Screenshot("opening");yield return null;
            UiRegression.Note("Opening inventory and guidance passed.");
            yield break;
        }
        var pc = PlayerController.Instance;
        var screen = OverlayScreen.Instance;
        var original = screen.mode;
        var index = world.Equipment;
        var sample = (from device in index.Select(null,null)
                      where device.GetComponent<ConduitConsumer>() != null
                      let scan = new Chain(snapshot,device,null)
                      from step in scan.Steps
                      where step.Upstream && step.Peers.Any(p=>p.Piped)
                      select (device,step)).ToArray();
        UiRegression.Note("Verified pipe candidates: " + string.Join(" | ",sample.Take(10).Select(x=>SiteName(x.device)+"/"+x.step.Key.Id)));
        Check(sample.Length > 0,"Connected upstream candidates from the actual topology.");
        var entry = sample.First();
        var xy = Grid.CellToXY(entry.device.GetCell());
        var box = new RectInt(xy.x-12,xy.y-8,25,17);
        var stats = new AreaReading(box,snapshot.Id);
        Check(stats.Visible > 0 && stats.Gas > 0 && stats.Breathable <= stats.Gas &&
            stats.Gas+stats.Liquid+stats.Solid+stats.Vacuum == stats.Visible && stats.Low <= stats.High,"Area partitions.");
        Check(new AreaReading(box,-1).Visible == 0,"World filter");
        Click(quickBody,"QuickArea");
        yield return null;
        var hud = GameScreenManager.Instance.ssOverlayCanvas.transform.Find("SurveyHUD");
        var tool = pc.ActiveTool as SurveyTool;
        Vector3 Position(int x,int y)=>Grid.CellToPosCCC(Grid.XYToCell(x,y),Grid.SceneLayer.Building);
        var pos = Position(xy.x,xy.y);
        var cavities = new Dictionary<CavityInfo,int>();
        int openCell = -1;
        for(int cell=0;cell<Grid.CellCount;cell++)
        {
            if (!Grid.IsValidCellInWorld(cell,snapshot.Id) || !Grid.IsVisible(cell) || Grid.Solid[cell] || Grid.HasDoor[cell]) continue;
            var cavity = Game.Instance.roomProber.GetCavityForCell(cell);
            if (cavity != null) cavities.TryAdd(cavity,cell);
            else if (openCell<0) openCell=cell;
        }
        var choices = cavities.Select(p=>(Room:p.Key, Cell:p.Value, Mask:SurveyRoom.At(p.Value,snapshot.Id)))
            .Where(p=>p.Mask!=null && p.Mask.Cells.Count>1).ToArray();
        UiRegression.Note($"Found {choices.Length} visible cavities, {choices.Count(p=>p.Mask.Classified)} rooms.");
        var single = choices.Where(p=>p.Mask.Classified)
            .OrderByDescending(p=>p.Mask.Bounds.width*p.Mask.Bounds.height>p.Mask.Cells.Count)
            .ThenByDescending(p=>p.Mask.Cells.Count).First();
        var large = choices.OrderByDescending(p=>p.Mask.Cells.Count).First();
        foreach (var item in new[] {single,large})
        {
            var mask=item.Mask;
            var bounds=mask.Bounds;
            var spot=Grid.CellToPosCCC(item.Cell,Grid.SceneLayer.Building);
            CameraController.Instance.CameraGoTo(spot,14f,true);
            tool.OnLeftClickDown(spot);tool.OnLeftClickUp(spot);
            for(int i=0;i<14;i++)yield return null;
            var edges = hud.GetComponentsInChildren<RoomOutline>().SelectMany(r=>r.Edges).ToArray();
            Check(edges.Length >= 4 && Text(hud).Contains($"已探索 {mask.Cells.Count} 格"),"Single click reads cavity cells");
            Check(mask.Cells.All(c=>Grid.IsVisible(c) && ReferenceEquals(item.Room,Game.Instance.roomProber.GetCavityForCell(c))),"Only visible cells from the same cavity");
            var shape = new AreaReading(bounds,snapshot.Id,mask);
            Check(shape.Visible == mask.Cells.Count && shape.Solid+shape.Gas+shape.Liquid+shape.Vacuum==shape.Visible,"Room total");
            UiRegression.Note($"Room {mask.Classified}: {shape.Visible} of {bounds.width*bounds.height}, {edges.Length} edges. "+Text(hud));
            CheckLabels(hud.GetComponentsInChildren<TextMeshProUGUI>(),"Room");
            UiRegression.Screenshot(mask.Classified?"room":"connected");yield return null;
            var expected = index.Select(null,null).Where(b=> (b.PlacementCells is {Length:>0} cells ? cells : new[]{b.GetCell()}).Any(mask.Cells.Contains)).ToArray();
            Check(index.Select(bounds,null,mask).SequenceEqual(expected),"Buildings filtered to the footprint");
            Click(hud,"AreaDevices");yield return null;
            Check(Text(hud).Contains($"{expected.Length} 台"),"Room device count");
            Click(hud,"AreaReturn");yield return null;
            Click(hud,"AreaCrops");yield return null;
            Check(Text(hud).Contains($"{SceneInventoryIndex.Plants.Count(p=>mask.Cells.Contains(Grid.PosToCell(p)))} 株"),"Room crop count");
            Click(hud,"AreaReturn");yield return null;
            Check(Text(hud).Contains($"已探索 {mask.Cells.Count} 格"),"Room restored");
        }
        if(openCell>=0)
        {
            var outside=SurveyRoom.At(openCell,snapshot.Id);
            Check(outside is { Classified:false } && outside.Cells.Contains(openCell),"Unclassified connected space");
            UiRegression.Note("Open space cells "+outside.Cells.Count);
        }
        CameraController.Instance.CameraGoTo(pos,10f,true);
        tool.OnLeftClickDown(Position(box.xMax-1,box.yMax-1));
        tool.OnLeftClickUp(Position(box.xMin,box.yMin));
        for(int i=0;i<12;i++)yield return null;
        UiRegression.Note("Region "+Text(hud));
        Check(Text(hud).Contains($"已探索 {stats.Visible} 格"),"Reverse drag");
        CheckLabels(hud.GetComponentsInChildren<TextMeshProUGUI>(),"Region");
        UiRegression.Screenshot("area"); yield return null;
        Click(hud,"AreaAir"); yield return null;
        Check(screen.mode==OverlayModes.Oxygen.ID,"Air");
        Click(hud,"AreaHeat"); yield return null;
        Check(screen.mode==OverlayModes.Temperature.ID,"Heat");
        Click(hud,"AreaDevices"); yield return null;
        Check(Text(hud).Contains($"{index.Select(box,null).Length} 台"),"Same footprint after switching mode");
        tool.OnLeftClickDown(pos);tool.OnLeftClickUp(pos);yield return null;
        int overlap=index.Select(new RectInt(xy.x,xy.y,1,1),null).Length;
        for(int i=0;i<overlap && !Text(hud).Contains(SiteName(entry.device));i++)
        { Click(hud,"NextMachine");yield return null; }
        Click(hud,"Trace");yield return null;
        int count=new Chain(snapshot,entry.device,null).Steps.Count;
        for(int i=0;i<count && !Text(hud).Contains("管路可达");i++)
        { Click(hud,"ChainResource");yield return null; }
        Check(Text(hud).Contains("管路可达"),"Trace connected material");
        UiRegression.Note("Trace "+Text(hud));
        CheckLabels(hud.GetComponentsInChildren<TextMeshProUGUI>(),"Trace");
        UiRegression.Screenshot("trace");yield return null;
        Click(hud,"ChainLocate");yield return null;
        Click(hud,"ChainFollow");yield return null;
        Check(Text(hud).Contains("追查路径") && Text(hud).Contains("换物料"), "Trace path and material controls");
        CheckLabels(hud.GetComponentsInChildren<TextMeshProUGUI>(),"Follow");
        UiRegression.Screenshot("follow");yield return null;
        UiRegression.Note("Follow "+Text(hud));
        Click(hud,"ChainBack");yield return null;
        Check(Text(hud).Contains(SiteName(entry.device)),"Restore selection");
        Click(hud,"AreaReturn");yield return null;
        Check(Text(hud).Contains("已探索 1 格"),"Return to latest selection");
        Click(hud,"AreaCrops");yield return null;
        Click(hud,"AreaReturn");yield return null;
        tool.OnRightClickDown(pos,null);yield return null;
        Check(pc.IsUsingDefaultTool() && screen.mode == original,"Restore original overlay and tool");
    }

    private static void CheckTrialMath()
    {
        void Check(bool ok, string name) => UiRegression.Require(ok, name);
        Trial Sample(double start, double seconds, double used, double made) => new()
        {
            World = 1, Started = start, Ended = start + seconds, Members = new() { [42] = "sample" },
            Flows = new() { new() { Id = "flow", Unit = (int)FlowUnit.Kilograms, Input = used, Output = made } }
        };
        var a = Sample(0, 60, 2, 6);
        var b = Sample(60, 120, 4, 16);
        a.Flows.Add(new() { Id = "one-sided", Input = 1 });
        b.Flows.Add(new() { Id = "flow", Unit = (int)FlowUnit.Units, Output = 5 });
        var c = TrialComparison.Create(a, b);
        Check(c.Rates.Count == 3 && c.Rates.Single(r => r.A.Net != null && r.B.Net != null) is { A.Net: 40, B.Net: 60, A.Used: 20, B.Made: 80 } &&
            c.Rates.Count(r => r.A.Net == null) == 1 && c.Rates.Count(r => r.B.Net == null) == 1, "Time, direction, units, missing events");
        Check(a.SameWindow(Sample(0,60,2,6)), "Restored baseline window");
        foreach (var change in new System.Action<Trial>[] { t => t.Gaps++, t => t.Changed = true, t => t.World++,
            t => t.Running = true, t => t.Interrupted = true, t => t.Members[42] = "replacement",
            t => t.Pending = true, t => t.Ended = t.Started, t => t.Members.Clear() })
        {
            var bad = Sample(60, 120, 4, 16);
            change(bad);
            Check(TrialComparison.Create(a, bad) == null, "Suppress invalid B");
        }
        Check(TrialComparison.Create(a, Sample(30,60,2,6)) == null, "No overlapping runs");
        UiRegression.Note("Trial guards, different durations, units and missing events passed.");
    }

    private IEnumerator VerifyComparison()
    {
        CheckTrialMath();
        void Check(bool ok, string name) => UiRegression.Require(ok, name);
        KButton Find(Component part, string id) => part.GetComponentsInChildren<KButton>().Single(b => b.name == id);
        string Text(Component part) => string.Join(" | ", part.GetComponentsInChildren<TextMeshProUGUI>().Select(x => x.text));
        var speed = SpeedControlScreen.Instance;
        if (!speed.IsPaused) speed.TogglePause(false);
        var index = world.Equipment;
        var range = (from site in index.Select(null, null)
                     let pos = Grid.CellToXY(site.GetCell())
                     let box = new RectInt(pos.x - 2, pos.y, 7, 4)
                     let devices = index.Select(box, null)
                     where devices.Length is >= 2 and <= 5
                     let flows = index.FlowsOf(devices).ToArray()
                     let inputs = flows.Count(f => f.Roles.HasFlag(EquipmentIndex.Role.Used))
                     let outputs = flows.Count(f => f.Roles.HasFlag(EquipmentIndex.Role.Made))
                     where inputs > 0 && outputs > 0
                     orderby Math.Min(inputs, outputs) descending, devices.Count(b => b.GetComponent<Operational>()?.IsActive == true) descending,
                         inputs + outputs descending, devices.Length
                     select (box, devices)).First();
        UiRegression.Click(Find(quickBody, "QuickDiagnosis"));
        yield return null;
        UiRegression.Click(Find(opRight, "MapDevices"));
        yield return null;
        var tool = PlayerController.Instance.ActiveTool as SurveyTool;
        Vector3 Position(int x, int y) => Grid.CellToPosCCC(Grid.XYToCell(x, y), Grid.SceneLayer.Building);
        var from = Position(range.box.xMin, range.box.yMin);
        var to = Position(range.box.xMax - 1, range.box.yMax - 1);
        CameraController.Instance.CameraGoTo((from+to)/2, 10f, true);
        tool.OnLeftClickDown(from);
        tool.OnLeftClickUp(to);
        for (int frame = 0; frame < 10; frame++) yield return null;
        UiRegression.Screenshot("group");
        yield return null;
        var hud = GameScreenManager.Instance.ssOverlayCanvas.transform.Find("SurveyHUD");
        UiRegression.Click(Find(hud, "TrialMachines"));
        yield return null;
        var panel = UnityEngine.Object.FindFirstObjectByType<ResourcePlanningPanel>();
        UiRegression.Click(Find(panel.opLeft, "TrialPreview"));
        yield return null;
        UiRegression.Screenshot("trial-ready");
        yield return null;
        Check(panel.trialMembers.SetEquals(range.devices.Select(OperationsMeter.Id)) &&
            Text(panel.opLeft).Contains("上期消耗") && Text(panel.opLeft).Contains("上期产出"), "Measured selection preview");
        UiRegression.Note("Scope " + string.Join(" | ", range.devices.Select(SiteName)));
        var log = Meter.Log;
        var previousSpeed = speed.GetSpeed();
        speed.SetSpeed(2);
        for (int round = 0; round < 2; round++)
        {
            var go = round == 0 ? Find(panel.opTabs, "StartTrial") : Find(panel.opLeft, "RepeatTrial");
            UiRegression.CheckTarget(go);
            UiRegression.Click(go);
            Check(Meter.Running && log.Current.Members.Count == range.devices.Length, "Started exact devices");
            Check(panel.trialClock.text.Contains("60") && !panel.trialSearch.gameObject.activeInHierarchy, "Show duration, hide setup while running");
            if (speed.IsPaused) speed.TogglePause(false);
            for (int i = 0; i < 16000 && Meter.Running; i++) yield return null;
            if (!speed.IsPaused) speed.TogglePause(false);
            yield return null;
            Check(log.Current.Complete && log.Current.Duration == 60, "Complete 60s trial");
            panel.RenderOperations();
            yield return null;
            UiRegression.Note("Measured " + TrialStatus(log.Current) + " · " + log.Current.Flows.Count + " flows");
            if (round > 0) break;
            UiRegression.Click(Find(panel.opTabs, "SetBaseline"));
            yield return null;
            Check(log.Current == log.Baseline, "Kept A");
            UiRegression.Screenshot("baseline");
            yield return null;
            panel.TrialGroup(range.devices.Skip(1));
            Check(!panel.opLeft.GetComponentsInChildren<KButton>().Any(b => b.name == "RepeatTrial"), "No repeat after partial selection");
            UiRegression.Click(Find(panel.opLeft, "RestoreScope"));
            yield return null;
        }
        speed.SetSpeed(previousSpeed);
        var result = TrialComparison.Create(log.Baseline, log.Current);
        Check(result != null && result.Rates.Any(p => p.A.Net.HasValue && p.B.Net.HasValue), "Comparable real events");
        var right = panel.opRight;
        Check(Text(right).Contains("实测净额") && Text(right).Contains("变化") && !Meter.Running && speed.IsPaused, "Stopped on comparison");
        Canvas.ForceUpdateCanvases();
        CheckLabels(panel.operationsView.GetComponentsInChildren<TextMeshProUGUI>(), "A/B");
        UiRegression.Note("Result " + Text(right));
        UiRegression.CheckTarget(Find(panel.opLeft, "RepeatTrial"));
        UiRegression.CheckTarget(Find(panel.opTabs, "ChangeTrial"));
        UiRegression.Click(Find(panel.opLeft, "CompareUnits"));
        Check(Text(right).Contains("净额 / 周期"), "Cycle normalization is explicit");
        UiRegression.Click(Find(panel.opLeft, "CompareUnits"));
        Check(Text(right).Contains("实测净额"), "Back to observed totals");
        yield return null;
        if (Environment.GetEnvironmentVariable("ONI_RESOURCE_TEST_OPEN") == "1")
            UiRegression.Note($"Interactive review: focused={Application.isFocused}, mouse present={UIEventSystem.current?.currentInputModule?.input?.mousePresent}, comparison targets reachable.");
        UiRegression.Screenshot("compare");
        yield return null;
        UiRegression.Click(panel.themeButton);
        yield return null;
        UiRegression.Screenshot("compare-theme");
        yield return null;
        UiRegression.Click(panel.themeButton);
        UiRegression.Note("Theme preview and restoration passed.");
    }

    // Pick materials by evidence, never by a prefab ID or a saved coordinate.
    private IEnumerator VerifyEquipment()
    {
        void Check(bool value, string name) => UiRegression.Require(value, name);
        void Click(KButton b) => UiRegression.Click(b);
        T Find<T>() where T : UnityEngine.Object => UnityEngine.Object.FindFirstObjectByType<T>();
        KButton ButtonIn(Component area, string name) => area.GetComponentsInChildren<KButton>().Single(b => b.name == name);
        string Read(Component area) => string.Join(" | ", area.GetComponentsInChildren<TextMeshProUGUI>().Select(t => t.text));
        var snapshot = world;
        var pc = PlayerController.Instance;
        var index = snapshot.Equipment;
        var candidates = index.Select(null, null);
        var keys = resources.Select(k => (Key:k, Sites:index.Related(k).ToArray())).Where(p => p.Sites.Length > 0).ToArray();
        var measured = keys.Where(p => p.Sites.Any(s => (index.For(p.Key, s) & (EquipmentIndex.Role.Used | EquipmentIndex.Role.Made)) != 0)).ToArray();
        UiRegression.Note($"Index: {candidates.Length} machines, {candidates.Select(s => s.PrefabID()).Distinct().Count()} types, {keys.Length} resources, {measured.Length} with events");
        Check(measured.Length > 2 && keys.Length > 3, "Diverse material evidence.");
        var eligible = keys.Where(p => p.Key.Unit == FlowUnit.Kilograms && p.Sites.Length >= 2 &&
            p.Sites.Select(b => b.PrefabID()).Distinct().Count() > 1 && p.Sites.Any(b => b.PlacementCells.Length > 1))
            .OrderByDescending(p => p.Sites.Length).ToArray();
        Check(eligible.Length > 1, "More than one multi-machine resource.");
        // Derive both positive and negative cases from actual device relationships.
        var inputs = measured.Where(p => p.Key.Unit is FlowUnit.Kilograms or FlowUnit.Units &&
            p.Sites.Any(b => index.For(p.Key, b).HasFlag(EquipmentIndex.Role.Used))).Select(p => p.Key).ToArray();
        Check(inputs.Length >= 2, "Two independently measured inputs.");
        var fact = new StockBook.Fact { Change = -1, Mean = -1, Cycles = 3, Now = 1 };
        var loss = new SupplyTrend { Samples = 7, ShortSamples = 4, Span = 7, ShortNet = -1, Net = -1, State = TrendState.Declining };
        Advice Suggest(IEnumerable<ResourceKey> list) => MaterialAdvice(list, _ => fact, _ => loss, snapshot);
        foreach (var input in inputs)
            Check(Suggest(new[] {input})?.Resource == input, "Material advice follows observed inputs.");
        var unused = keys.Where(p => !inputs.Contains(p.Key)).Select(p => p.Key);
        Check(Suggest(unused) == null, "Outputs and recipes alone cannot suggest consumption.");
        loss.Conflict = true;
        Check(Suggest(inputs) == null, "Conflicting readings suppressed.");
        loss.Conflict = false;
        fact.Field = 0;
        Check(Suggest(inputs) == null, "No local outage inferred from environmental totals.");
        fact.Field = null;
        fact.Now = 0;
        Check(Suggest(inputs)==null,"Empty stock alone is not an actionable shortage.");
        fact.Now = 10;
        Check(Suggest(inputs) == null, "Ample reserves do not prompt.");
        fact.Now = 1;
        UiRegression.Note($"Stock tests: {inputs.Length} measured inputs, synthetic shortfall and exclusions passed.");
        var selectedScope = UiRegression.Phase == "player" ?
            eligible.OrderByDescending(p => ResourceOverlay(p.Key) == MapMode.Gas).First() :
            eligible.OrderBy(p => snapshot.Stocks.Read(p.Key).InCells).First();
        var key = selectedScope.Key;
        UiRegression.Note("Mixed scopes: " + string.Join(" | ", eligible.Take(10).Select(p => p.Key.Id + " " + p.Sites.Length)));
        var sites = selectedScope.Sites;
        var target = sites.First(b => b.PlacementCells.Length > 1 && b.PlacementCells.Any(c => Grid.IsVisible(c) && c != b.GetCell()));
        var cell = target.PlacementCells.First(c => c != target.GetCell() && Grid.IsVisible(c));
        var pos = Grid.CellToPosCCC(cell, Grid.SceneLayer.Building);
        var xy = Grid.CellToXY(cell);
        var expected = sites.Where(s => s.PlacementCells.Contains(cell)).ToArray();
        Check(index.Select(new RectInt(xy.x, xy.y, 1, 1), key).ToHashSet().SetEquals(expected), "Partial footprint and resource scope.");
        var previous = trackedResources.ToHashSet();
        quickSearch.text = GameText.Label(key.Id);
        Click(ButtonIn(quickRows, "Inspect_" + key.Id));
        yield return null;
        UiRegression.Note(Read(quickFacts));
        UiRegression.Screenshot("resource");
        yield return null;
        var machinesButton = ButtonIn(quickFacts, "FindMachines");
        UiRegression.CheckTarget(machinesButton);
        Click(machinesButton);
        yield return null;
        var tool = pc.ActiveTool as SurveyTool;
        Check(tool != null, "Resource opens the survey.");
        var hud = GameScreenManager.Instance.ssOverlayCanvas.transform.Find("SurveyHUD");
        UiRegression.Note(Read(hud));
        Check(Read(hud).Contains($"{sites.Length} 台"), "All related devices in the initial scope.");
        Click(ButtonIn(hud, "NextMachine"));
        CameraController.Instance.CameraGoTo(pos, 10f, true);
        for (int frame = 0; frame < 10; frame++) yield return null;
        tool.OnLeftClickDown(pos);
        tool.OnLeftClickUp(pos);
        yield return null;
        UiRegression.Note("Edge selection " + Read(hud));
        Check(Read(hud).Contains($"{expected.Length} 台"), "Filter stays active during drag.");
        UiRegression.Screenshot("edge");
        yield return null;
        var handoff = ButtonIn(hud, "TrialMachines");
        UiRegression.CheckTarget(handoff);
        Click(handoff);
        yield return null;
        var panel = Find<ResourcePlanningPanel>();
        Check(panel != null && panel.view == View.Lab && !Meter.Running &&
            panel.trialMembers.SetEquals(expected.Select(OperationsMeter.Id)), "Hand off exact IDs without starting.");
        Check(previous.SetEquals(panel.trackedResources), "No new pins.");
        UiRegression.Screenshot("selection");
        yield return null;
        Click(ButtonIn(panel.opLeft, "SelectArea"));
        yield return null;
        tool = pc.ActiveTool as SurveyTool;
        hud = GameScreenManager.Instance.ssOverlayCanvas.transform.Find("SurveyHUD");
        var pair = (from a in candidates where a.GetComponent<Operational>() != null
                    from b in candidates where b.PrefabID() != a.PrefabID() && b.GetComponent<Operational>() != null
                    let dist = (a.transform.position - b.transform.position).sqrMagnitude
                    where dist > 1 && dist < 144
                    orderby a.GetComponent<Operational>().IsActive descending, b.GetComponent<Operational>().IsActive descending, dist
                    select (a,b)).First();
        var first = Grid.CellToPosCCC(pair.a.GetCell(), Grid.SceneLayer.Building);
        var last = Grid.CellToPosCCC(pair.b.GetCell(), Grid.SceneLayer.Building);
        var min = Vector3.Min(first,last);
        var max = Vector3.Max(first,last);
        var group = candidates.Where(b => b.PlacementCells.Any(c =>
        {
            var p = Grid.CellToPosCCC(c, Grid.SceneLayer.Building);
            return Grid.IsVisible(c) && p.x >= min.x && p.x <= max.x && p.y >= min.y && p.y <= max.y;
        })).ToArray();
        Check(group.Length > 1 && group.All(b => b.GetComponent<Operational>() != null), "Observable mixed group.");
        CameraController.Instance.CameraGoTo(first, 10f, true);
        tool.OnLeftClickDown(last);
        tool.OnLeftClickUp(first);
        for (int frame = 0; frame < 12; frame++) yield return null;
        Check(Read(hud).Contains($"{group.Length} 台"), "No duplicates for multi-cell buildings.");
        UiRegression.Note("Mixed group " + Read(hud));
        UiRegression.Screenshot("machines");
        yield return null;
        Click(ButtonIn(hud,"WatchMachines"));
        yield return null;
        var watch = Meter.Watches[snapshot.Id];
        Check(pc.IsUsingDefaultTool() && watch.Count == group.Length && watch.Notice == null, "Watch deferred and toolbar removed.");
        Check(!Meter.TryWatch(snapshot, new[]{target}), "Never replace an existing watch.");
        var started = Meter.Now;
        watch.Sample(started+3, _ => true);
        watch.Sample(started+6, _ => true);
        watch.Sample(started+15, _ => true);
        Check(watch.Notice == null, "Missing readings break a streak.");
        watch.Sample(started+18, _ => true);
        watch.Sample(started+21, _ => true);
        Check(watch.Notice != null && watch.Result.Contains("设备") && watch.Notice.Time == KTime.Instance.UnscaledGameTime,
            "Mixed group reports its own label and expires relative to creation.");
        UiRegression.Note("Mixed watch " + watch.Result + " / " + watch.Targets);
        watch.Notice.customClickCallback(null);
        yield return null;
        panel = Find<ResourcePlanningPanel>();
        Click(ButtonIn(panel.adviceBand, "StopWatching"));
        Click(ButtonIn(panel.quickBody, "QuickDiagnosis"));
        yield return null;
        var map = ButtonIn(panel.opRight, "MapDevices");
        UiRegression.CheckTarget(map);
        Click(map);
        yield return null;
        tool = pc.ActiveTool as SurveyTool;
        tool.OnLeftClickDown(first);
        tool.OnLeftClickUp(last);
        yield return null;
        hud = GameScreenManager.Instance.ssOverlayCanvas.transform.Find("SurveyHUD");
        Click(ButtonIn(hud, "TrialMachines"));
        yield return null;
        panel = Find<ResourcePlanningPanel>();
        Check(panel.trialMembers.SetEquals(group.Select(OperationsMeter.Id)), "Forward and reverse select the same distinct devices.");
        Click(ButtonIn(panel.opTabs, "StartTrial"));
        Check(Meter.Running && Meter.Log.Current.Members.Keys.ToHashSet().SetEquals(panel.trialMembers), "Trial uses only selected IDs.");
        Check(Meter.TryWatch(panel.world, group), "Watch the trial group with native sampling.");
        var live = Meter.Watches[panel.worldId];
        var speed = SpeedControlScreen.Instance;
        speed.SetSpeed(2);
        if (speed.IsPaused) speed.TogglePause(false);
        for (int frame = 0; frame < 1200 && Meter.Now-started < 12; frame++) yield return null;
        if (!speed.IsPaused) speed.TogglePause(false);
        yield return null;
        Check(Read(panel.opLeft).Contains("游戏暂停"), "Pause status refreshes without advancing game time");
        Check(panel.lastTrialSamples == Meter.Log.Current.Samples && panel.lastTrialSamples > 0, "Readings refreshed while recording");
        UiRegression.Screenshot("recording");
        yield return null;
        Click(ButtonIn(panel.opTabs, "StopTrial"));
        yield return null;
        Check(!Meter.Running && Meter.Log.Current.Samples > 0, "Real device samples reached the trial.");
        var trial = Meter.Log.Current;
        if (trial.Samples >= 3 && trial.Gaps == 0 && trial.DeviceSamples == trial.Samples * group.Length && trial.Active == trial.DeviceSamples)
            Check(live.Notice != null, "All machines active in the trial must complete the watch.");
        if (trial.Active == 0) Check(live.Notice == null, "Idle machines do not complete the watch.");
        UiRegression.Note("Live group watch: " + (live.Result ?? "pending"));
        Check(Read(panel.opRight).Contains("本次平均") && !Read(panel.opRight).Contains("机内库存"), "Observed rates precede internal stock");
        UiRegression.Note("Trial " + Read(panel.opRight));
        UiRegression.Screenshot("result");
        yield return null;
        UiRegression.Note("Equipment scope, partial footprints, watch and measured trial passed.");
    }

    // Fixture checks live only in the validation assembly, never in the mod.
    private IEnumerator VerifySupplyViews()
    {
        void Check(bool v, string label) => UiRegression.Require(v,label);
        void Click(KButton b) => UiRegression.Click(b);
        KButton Find(Component c, string name) => c.GetComponentsInChildren<KButton>().First(b => b.name == name);
        string Read(Component c) => string.Join(" | ", c.GetComponentsInChildren<TextMeshProUGUI>().Select(t => t.text));
        void Capture(string label)
        {
            Canvas.ForceUpdateCanvases();
            CheckLabels(operationsView.GetComponentsInChildren<TextMeshProUGUI>(), label);
            UiRegression.Note(label + " " + Read(opLeft) + " || " + Read(opRight));
            UiRegression.Screenshot(label);
        }
        void Index<T>(IEnumerable<T> entries) where T : Component
        {
            var scan = UnityEngine.Object.FindObjectsByType<T>(FindObjectsSortMode.None);
            Check(entries.ToHashSet().SetEquals(scan), "Live membership " + typeof(T).Name);
        }
        Index(SceneInventoryIndex.Emitters);
        Index(SceneInventoryIndex.Plants);
        Index(SceneInventoryIndex.Food);
        var oxy = ResourceKey.Defaults[2];
        var trend = world.Trend(oxy);
        UiRegression.Note($"Oxygen {trend.Net:0.000} short {trend.ShortNet:0.000} samples {trend.Samples} {trend.State}");
        Check(trend.Net < 0 && trend.ShortNet > 0 && trend.Reversal && trend.NeedsAttention, "Long loss despite short recovery");
        foreach (var k in world.Resources.Keys.Where(k => k.Id is "Dirt" or "RefinedCarbon" or "Sulfur" || k == ResourceKey.FoodEnergy))
        {
            var t = world.Trend(k);
            UiRegression.Note($"{k.Id} {t.State} {t.Net} {t.Samples} stock {t.InventoryMean} median {t.Median}");
            Check(!t.NeedsAttention && t.InventoryMean > 0, "No emergency for growing stock " + k.Id);
        }
        foreach (string word in new[] { "滤料", "过滤材料", "过滤介质", "filter media" })
        {
            quickSearch.text = word;
            Check(quickItems.Keys.Any(k => k.Id=="Sand") && quickItems.Keys.Any(k => k.Id=="Regolith"), "Native media for " + word);
        }
        UiRegression.Measure("search=a", () => quickSearch.text = "a");
        Check(paged && quickItems.Count <= SearchPageSize, "Bounded broad result list");
        var first = quickItems.Keys.ToHashSet();
        Click(quickManage);
        Click(Find(pickerList, "NextPage"));
        Click(checkResultsButton);
        Check(visibleChoices.Length > SearchPageSize && visibleChoices.All(pendingResources.Contains), "Select across all search pages");
        Click(Find(pickerView,"CancelTracking"));
        Click(Find(quickRows, "NextPage"));
        Check(!first.Overlaps(quickItems.Keys), "Next page progresses");
        Click(Find(quickRows, "PreviousPage"));
        Check(first.SetEquals(quickItems.Keys), "Previous page restores matches");
        quickSearch.text = "氧气";
        Click(Find(quickRows, "Inspect_Oxygen"));
        yield return null;
        UiRegression.Note(Read(quickRows));
        UiRegression.Screenshot("air");
        yield return null;
        Click(Find(quickBody, "QuickDiagnosis"));
        Capture("priorities"); yield return null;
        Click(Find(opLeft,"RawRisks"));
        Check(Read(opLeft).Contains("库存 / 净额"), "Original ledger retained");
        Click(Find(opTabs,"Topic0"));
        var status = CheckOxygen(false);
        var branch = WaterLine(status);
        Check(branch.Others.Count > 0 && branch.Inlets.Any(b => b.PrefabID()=="WaterPurifier") &&
            !branch.Inlets.Any(b => b.PrefabID()=="SteamTurbine2"), "Direction and shared consumers");
        double water = branch.PipeCells.Select(c=>Game.Instance.liquidConduitFlow.GetContents(c))
            .Where(p=>p.element==SimHashes.Water).Sum(p=>p.mass);
        Check(water>110 && water<120, "Shared water counted once");
        double margin = (branch.Supply - branch.ToCells - branch.OtherUse) / branch.MatchedDays;
        Check(branch.MatchedDays == 64 && Math.Abs(margin-1.607)<0.05, "Matched equipment subtotal excludes disconnected turbines");
        Capture("network"); yield return null;
        Click(Find(opLeft,"InspectMedia"));
        Check(view==View.Quick && quickItems.Keys.Any(k=>k.Id=="Sand"),"Navigate to filter materials");
        OpenPlan(oxy);
        Click(Find(opLeft, "ModeCurrent"));
        Capture("current"); yield return null;
        Click(Find(opRight, "Trace_Water"));
        Check(tracePath.Count==2 && tracePath.Last().Id=="Water", "Follow feed");
        Capture("upstream"); yield return null;
        Click(Find(opLeft,"TraceBack"));
        Click(Find(opLeft,"ModeStock"));
        Click(Find(opLeft,"RecoverTiles"));
        Check(!Read(opRight).Contains("补料后") && Read(opRight).Contains("假设取用"),"Finite plan is separate");
        Capture("reserves"); yield return null;
        Click(Find(opLeft,"ModeSustain"));
        Check(!Read(opRight).Contains("假设取用"), "No tiles in continuous solve");
        Capture("sustain"); yield return null;
        OpenPlan(ResourceKey.FoodEnergy);
        Click(Find(opLeft,"DemandPercent"));
        Click(popup.GetComponentsInChildren<KButton>().Single(b => b.name == "PopupOption" && Caption(b).text == "150%"));
        var high = Read(opRight);
        Capture("food-high"); yield return null;
        Click(Find(opLeft,"DemandPercent"));
        Click(popup.GetComponentsInChildren<KButton>().Single(b => b.name == "PopupOption" && Caption(b).text == "50%"));
        Check(planPercent==50 && Read(opRight)!=high, "Fallback changes when crew diet changes");
        Capture("food-low"); yield return null;
        OpenPlan(ResourceKey.Electricity);
        Capture("power"); yield return null;
        Click(Find(opTabs,"Topic4"));
        Click(Find(opLeft,"ChooseDay"));
        Click(popup.GetComponentsInChildren<KButton>().Where(b => b.name=="PopupOption").ElementAt(2));
        Check(Read(opRight).Contains(journalDay.ToString()),"Local food follows report day");
        Click(Find(panelBody, "BackToQuick"));
        quickSearch.text="";
        for (int i=0;i<5;i++) UiRegression.Measure("refresh",() => Click(quickRefresh));
        Index(SceneInventoryIndex.Food);
        UiRegression.Note("Supply views, packet deduplication, coverage, material aliases, scenarios, time alignment and index passed.");
    }

    private static void CheckLabels(IEnumerable<TextMeshProUGUI> labels, string section)
    {
        foreach (var label in labels)
        {
            if (string.IsNullOrWhiteSpace(label.text))
                continue;
            label.ForceMeshUpdate();
            UiRegression.Require(!label.isTextTruncated, $"{section} truncated {label.text.Replace('\n', ' ')} at {label.rectTransform.rect.size}");
        }
    }
}
