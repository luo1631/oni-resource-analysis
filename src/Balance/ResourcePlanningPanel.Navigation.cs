using System;
using System.Linq;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private void NavigateTo(View destination)
    {
        if (view == destination)
            return;
        if (view == View.Picker)
        {
            FinishPicker(apply: false, destination);
            return;
        }
        if (destination == View.Table && view == View.Graph && ledgerGraphResource == null && graphFocus?.IsMaterial == true)
        {
            var key = graphFocus.Resources[0];
            if (selected != key)
                ResetSourceSelection();
            selected = key;
            if (!MatchesFilter(balanceFilter, StateFor(key, balanceFilter)))
                balanceFilter = BalanceFilter.All;
        }
        Render(destination);
    }

    private bool ReleaseInputFocus(bool leavingPage)
    {
        static bool Release(KInputTextField field)
        {
            if (field == null || !field.isFocused) return false;
            field.DeactivateInputField();
            return true;
        }

        switch (view)
        {
            case View.Quick: return Release(quickSearch);
            case View.Lab: return Release(trialSearch);
            case View.Picker: return Release(pickerSearch);
            case View.Calculator: return ClearCalculatorFocus();
            case View.Table:
                // Escape closes one editor. A page change must release both.
                if (!leavingPage) return Release(batchInput) || Release(tableSearch);
                return Release(tableSearch) | Release(batchInput);
            default: return false;
        }
    }

    private void HandleEscape()
    {
        if (popup != null && popup.gameObject.activeSelf)
        {
            ClosePopup();
            return;
        }
        if (ReleaseInputFocus(leavingPage: false)) return;
        switch (view)
        {
            case View.Quick:
                if (mediaReturn && quickSearch.text == MediaQuery) ReturnFromMedia();
                else if (quickExpanded.HasValue) ToggleQuick(quickExpanded.Value);
                else if (showReason) { showReason = false; RenderQuick(); }
                else Deactivate();
                break;
            case View.Picker: FinishPicker(apply: false); break;
            case View.Table when openedSource != null: CloseSource(); break;
            case View.Table when tableNarrow && compactDetailOpen: ReturnToLedger(); break;
            case View.Graph when graphFocus != null: SelectGraphNode(null); break;
            case View.Graph when !ledgerGraphResource.HasValue:
            case View.Table: NavigateTo(View.Quick); break;
            default: NavigateTo(View.Table); break;
        }
    }

    private void SetView(View next)
    {
        if (view != next)
        {
            ClosePopup();
            if (view == View.Graph && next != View.Picker && ledgerGraphResource.HasValue)
                ResetGraphViewport();
            ReleaseInputFocus(leavingPage: true);
        }
        bool quick = next == View.Quick;
        if (!quick && pages.Count == 0) BuildShell(panelBody);
        var page = quick ? null : pages[next].Root();
        if (activePage != page)
        {
            activePage?.gameObject.SetActive(false);
            activePage = page;
            activePage?.gameObject.SetActive(true);
        }
        view = next;
        quickBody.gameObject.SetActive(quick);
        panelBody.gameObject.SetActive(!quick);
        backdrop.color = quick ? Color.clear : new Color(0.05f, 0.04f, 0.09f, 0.46f);
        if (quick) temporaryKey = null;
        else
        {
            pickerButtonLabel.text = Tr("管理追踪", "Tracking") + $" ({resources.Count(IsTracked)})";
            pickerButton.gameObject.SetActive(view is View.Table or View.Graph or View.Picker);
            EnableButton(pickerButton, view != View.Picker && resources.Length > 0);
            foreach (var (tab, entry) in pages)
                SelectTab(entry.Button, tab == view, tab != View.Picker);
        }
        RenderSnapshot(PlannerSession.Current);
        RememberView();
    }

    private void ChangeWorld(int target)
    {
        var worlds = PlannerSession.Current?.Worlds;
        if (worlds == null || target == worldId || view == View.Picker || worlds.All(item => item.Id != target))
            return;
        worldId = target;
        mediaReturn = showReason = false;
        quickExpanded = null;
        quickSearch.SetTextWithoutNotify("");
        quickRows.anchoredPosition = Vector2.zero;
        showDailyHistory = false;
        selected = null;
        inspectorSection = InspectorSection.Overview;
        compactDetailOpen = false;
        if (tableView != null)
        {
            tableSearch.SetTextWithoutNotify("");
            table.anchoredPosition = details.anchoredPosition = Vector2.zero;
            UpdateLedgerPanes();
        }
        if (pickerList != null) pickerList.anchoredPosition = Vector2.zero;
        ResetGraphViewport();
        ResetSourceSelection();
        if (ranchAnimals != null) ranchAnimals.anchoredPosition = Vector2.zero;
        Render();
    }

    private void Render() => Render(view);

    private void Render(View destination)
    {
        var report = PlannerSession.Current;
        var nextWorld = report?.Worlds.Find(candidate => candidate.Id == worldId) ?? report?.Worlds.FirstOrDefault();
        bool changed = world != nextWorld;
        world = nextWorld;
        if (changed)
        {
            ClosePopup();
            waterLinks = null;
            waterRoutes = null;
            sampledStops = null;
            tracePath.Clear();
        }
        if (world != null)
            worldId = world.Id;
        if (worldId != trackedWorld)
        {
            temporaryKey = null;
            LoadTrackedResources();
        }
        IncludeTrackedCatalogResources();
        if (world != null && temporaryKey is { } preview && !world.Resources.ContainsKey(preview))
            world.IncludeTrackedResource(preview);

        if (markOnRefresh && world != null && PlannerSession.Failure == null)
        {
            PlannerSession.Baseline = new StockBaseline(world, report);
            showAverages = expandColumns = false;
            balanceFilter = BalanceFilter.All;
        }
        SetView(destination);
        if (HasBaseline && StockBaseline.Seconds(report) < PlannerSession.Baseline.Start) PlannerSession.Baseline = null;
        if (view == View.Quick) RenderQuick();
        else pages[view].Draw();
    }
}
