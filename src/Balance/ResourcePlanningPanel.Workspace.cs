using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static OniResourceBalance.GameText;
using UIEventSystem = UnityEngine.EventSystems.EventSystem;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private enum InspectorSection { Overview, Sources, Measurements }

    private RectTransform ledgerPane;
    private RectTransform inspectorPane;
    private RectTransform inspectorTabs;
    private RectTransform popup;
    private KInputTextField tableSearch;
    private readonly Dictionary<View, (KButton Button, Func<RectTransform> Root, System.Action Draw)> pages = new();
    private RectTransform activePage;
    private KButton refresher;
    private KButton previousButton;
    private KButton columnsButton;
    private KButton moreFiltersButton;
    private TextMeshProUGUI visibleCount;
    private TextMeshProUGUI ledgerNote;
    private readonly Dictionary<InspectorSection, KButton> inspectorButtons = new();
    private bool tableNarrow;
    private bool compactDetailOpen;
    private bool expandColumns;
    private InspectorSection inspectorSection;

    private void BuildShell(RectTransform body)
    {
        var bar = TopBand("TitleBar", body, TitleHeight);
        bar.gameObject.AddComponent<Image>().color = TitleColor;
        var titleArea = Rect("Title", bar, Vector2.zero, new Vector2(0.32f, 1));
        var title = FitText(Label(titleArea, Tr("资源分析", "Resource analysis"), compactUi ? 13 : 16,
            color: HeaderTextColor), MinimumTextSize);
        title.fontStyle = FontStyles.Bold;
        title.margin = new Vector4(9, 0, 3, 0);
        var controls = Rect("SnapshotControls", bar, new Vector2(0.32f, 0), Vector2.one);
        ConfigureControls(controls, 4);

        worldButton = MakeButton(controls, "", OpenWorldMenu, 140, ToolbarColor);
        worldButton.name = "ChooseWorld";
        cycleLabel = FitText(Label(controls, "", BodyTextSize - 1, TextAlignmentOptions.Right, HeaderTextColor), MinimumTextSize);
        FlexibleLabel(cycleLabel.rectTransform);
        cycleLabel.margin = new Vector4(2, 0, 5, 0);
        cycleLabel.raycastTarget = true;
        themeButton = MakeButton(controls, ThemeAction, ChangeTheme, 68, ToolbarColor);
        themeButton.name = "ChangeTheme";
        Tip(themeButton, Tr("切换浅色与深色，自动记住选择", "Switch light/dark appearance and remember it"));
        refresher = MakeButton(controls, Tr("刷新", "Refresh"), PlannerSession.Refresh, 77, ToolbarColor);
        refresher.name = "RefreshSnapshot";
        var close = MakeButton(controls, "×", Deactivate, 40, ToolbarColor);
        Tip(close, Tr("关闭收支", "Close resource analysis"));

        var nav = TopBand("Toolbar", body, ToolbarHeight, TitleHeight);
        nav.gameObject.AddComponent<Image>().color = ToolbarColor;
        ConfigureControls(nav, 6);
        var backToQuick = MakeButton(nav, Tr("‹ 收支", "‹ Quick"), () => NavigateTo(View.Quick), 72, ButtonColor);
        backToQuick.name = "BackToQuick";
        AddPage(View.Table, Tr("明细表", "Ledger"), 83, EnsureLedger, () => RenderTable(LedgerResources()));
        AddPage(View.Operations, Tr("诊断", "Diagnose"), 87, OperationsPage, RenderOperations, () => OpenOperations(3)).name = "Operations";
        AddPage(View.Lab, Tr("设备实测", "Trials"), 93, OperationsPage, RenderOperations).name = "Lab";
        AddPage(View.Graph, Tr("流向图", "Flow"), 79, () => EnsurePage(ref graphView, BuildGraph), () => DrawGraph(LedgerResources()));
        AddPage(View.Ranch, Tr("畜舍", "Ranch"), 68, () => EnsurePage(ref ranchView, BuildRanchView), RenderRanches);
        AddPage(View.Guide, Tr("指南", "Guide"), 68, () => EnsurePage(ref guideView, BuildGuide), UpdateGuide);
        AddPage(View.Calculator, Tr("计算器", "Calculator"), 98, () => EnsurePage(ref calculatorView, BuildCalculator), RenderCalculator);
        Rect("NavigationGap", nav, Vector2.zero, Vector2.one).gameObject.AddComponent<LayoutElement>().flexibleWidth = 1;
        pickerButton = AddPage(View.Picker, "", 125, () => EnsurePage(ref pickerView, BuildPicker),
            () => RenderPicker(preservePosition: true), OpenPicker);
        pickerButtonLabel = Caption(pickerButton);
        Tip(pickerButton, Tr(
            "管理当前星球的追踪资源。使用「应用」保存本次勾选。",
            "Manage tracked resources for this world. Apply to save the selection."));

        views.SetAsLastSibling();

        RectTransform OperationsPage() => EnsurePage(ref operationsView, BuildOperations);
        KButton AddPage(View id, string label, int width, Func<RectTransform> root, System.Action draw, System.Action open = null)
        {
            var button = MakeButton(nav, label, open ?? (() => NavigateTo(id)), width, id == View.Picker ? null : ToolbarColor);
            pages.Add(id, (button, root, draw));
            return button;
        }
    }

    private RectTransform EnsurePage(ref RectTransform root, System.Action<RectTransform> build)
    {
        if (root == null) build(views);
        return root;
    }

    private RectTransform EnsureLedger()
    {
        if (tableView != null) return tableView;
        tableView = Rect("TableView", views, Vector2.zero, Vector2.one);
        ledgerPane = Rect("LedgerPane", tableView, Vector2.zero, new Vector2(TableWidthShare, 1));
        inspectorPane = Rect("InspectorPane", tableView, new Vector2(SourcesStart, 0), Vector2.one);
        inspectorPane.gameObject.AddComponent<Image>().color = ListSurfaceColor;

        var period = TopBand("BalancePeriod", ledgerPane, FilterHeight);
        ConfigureControls(period, 0);
        previousButton = MakeButton(period, Tr("上周期", "Last cycle"), () => SetTablePeriod(false), 89);
        previousButton.name = "PreviousCycle";
        averageButton = MakeButton(period, Tr("24 周期均值", "24-cycle mean"), () => SetTablePeriod(true), 118);
        averageButton.name = "AverageCycles";
        if (compactUi)
            averageButton.GetComponent<LayoutElement>().preferredWidth = 91;
        markButton = MakeButton(period, Tr("记下此刻", "Mark now"), MarkStocks, compactUi ? 78 : 94);
        markButton.name = "MarkStock";
        Tip(markButton, Tr("记下库存，改造后刷新比较。", "Mark stock, then refresh to compare."));
        actualPeriodLabel = FitText(Label(period, "", BodyTextSize - 1, TextAlignmentOptions.Right, SecondaryColor), MinimumTextSize);
        actualPeriodLabel.margin = new Vector4(3, 0, 4, 0);
        FlexibleLabel(actualPeriodLabel.rectTransform);

        var search = TopBand("BalanceControls", ledgerPane, FilterHeight, FilterHeight);
        ConfigureControls(search, 0);
        var inputArea = Rect("SearchTrackedResources", search, Vector2.zero, Vector2.one);
        inputArea.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1;
        inputArea.GetComponent<LayoutElement>().minHeight = ButtonHeight;
        tableSearch = MakeTextInput(inputArea, Tr("搜索已追踪资源", "Search tracked resources"), 96);
        tableSearch.onValueChanged.AddListener(_ => FilterTrackedResources());
        columnsButton = MakeButton(search, Tr("展开产耗", "Show flows"), ToggleColumns, 114);
        columnsButton.name = "ToggleBalanceColumns";

        var filters = TopBand("BalanceFilters", ledgerPane, FilterHeight, FilterHeight * 2);
        ConfigureControls(filters, 0);
        AddFilter(filters, BalanceFilter.All);
        AddFilter(filters, BalanceFilter.StockDeficit);
        AddFilter(filters, BalanceFilter.TheoryDeficit);
        AddFilter(filters, BalanceFilter.ActualDeficit);
        foreach (var filter in extraFilters)
            AddFilter(filters, filter);
        moreFiltersButton = MakeButton(filters, "", OpenFilterMenu, 102);
        moreFiltersButton.name = "MoreBalanceFilters";
        if (compactUi)
            moreFiltersButton.GetComponent<LayoutElement>().preferredWidth = 84;

        float headerHeight = ButtonHeight + 2;
        tableHeader = TopBand("Columns", ledgerPane, headerHeight, FilterHeight * 3);
        tableHeader.offsetMax = new Vector2(-ScrollbarGutter, -FilterHeight * 3);
        tableHeader.gameObject.AddComponent<Image>().color = ListSurfaceColor;
        table = MakeScrollArea(ledgerPane, "Resources", Vector2.zero, Vector2.one, FilterHeight * 3 + headerHeight);
        var footer = Rect("LedgerFooter", ledgerPane, Vector2.zero, Vector2.right);
        footer.offsetMax = new Vector2(0, ButtonHeight);
        ((RectTransform)table.parent.parent).offsetMin = new Vector2(0, ButtonHeight + 1);
        visibleCount = FitText(Label(footer, "", BodyTextSize - 2, color: SecondaryColor), MinimumTextSize);
        Place(visibleCount.rectTransform, Vector2.zero, new Vector2(0.30f, 1));
        var find = MakeButton(footer, Tr("搜索全部资源  ›", "Search all  ›"), () =>
        {
            quickSearch.SetTextWithoutNotify(tableSearch.text);
            quickExpanded = null;
            NavigateTo(View.Quick);
        }, 0);
        find.name = "SearchAll";
        Place((RectTransform)find.transform, new Vector2(0.31f, 0), new Vector2(0.58f, 1));
        visibleCount.margin = new Vector4(3, 0, 0, 0);
        ledgerNote = FitText(Label(footer, "", BodyTextSize - 2, TextAlignmentOptions.Right, SecondaryColor), MinimumTextSize);
        Place(ledgerNote.rectTransform, new Vector2(0.59f, 0), Vector2.one);
        ledgerNote.margin = new Vector4(0, 0, 4, 0);

        var heading = TopBand("DetailHeading", inspectorPane, FilterHeight);
        detailTitle = FitText(Label(heading, Tr("资源详情", "Resource details"), BodyTextSize + 1), MinimumTextSize);
        detailTitle.fontStyle = FontStyles.Bold;
        detailBack = MakeButton(heading, Tr("‹ 返回", "‹ Back"), BackFromInspector, 0);
        var back = (RectTransform)detailBack.transform;
        Place(back, Vector2.zero, Vector2.up);
        back.offsetMin = new Vector2(2, 2);
        back.offsetMax = new Vector2(InspectorBackWidth, -2);
        detailBack.gameObject.SetActive(false);

        detailLocate = MakeButton(heading, Tr("定位", "Locate") + " ›", () => LocateEntity(sourceInstance), 0);
        detailLocate.name = "LocateSourceInstance";
        var locate = (RectTransform)detailLocate.transform;
        Place(locate, Vector2.right, Vector2.one);
        locate.offsetMin = new Vector2(-LocateButtonWidth, 2);
        locate.offsetMax = new Vector2(-2, -2);
        detailLocate.gameObject.SetActive(false);

        inspectorTabs = TopBand("InspectorSections", inspectorPane, FilterHeight, FilterHeight);
        ConfigureControls(inspectorTabs, 3);
        AddInspectorTab(InspectorSection.Overview, Tr("概况", "Overview"), 83);
        AddInspectorTab(InspectorSection.Sources, Tr("来源与设备", "Sources"), 105);
        AddInspectorTab(InspectorSection.Measurements, Tr("收支明细", "Measurements"), 116);
        details = MakeScrollArea(inspectorPane, "Sources", Vector2.zero, Vector2.one, FilterHeight * 2);
        UpdateLedgerPanes();
        return tableView;
    }

    private void AddInspectorTab(InspectorSection section, string title, float width)
    {
        var button = MakeButton(inspectorTabs, title, () => SelectInspector(section), width);
        button.name = "Inspector" + section;
        button.GetComponent<LayoutElement>().flexibleWidth = 1;
        inspectorButtons.Add(section, button);
    }

    private void SelectInspector(InspectorSection section)
    {
        if (inspectorSection == section && openedSource == null)
            return;
        inspectorSection = section;
        ResetSourceSelection();
        ShowSourceLevel(Vector2.zero);
    }

    private float InspectorBackWidth => compactUi ? 53 : 66;

    private void UpdateLedgerPanes()
    {
        Place(ledgerPane, Vector2.zero, new Vector2(tableNarrow ? 1 : TableWidthShare, 1));
        Place(inspectorPane, new Vector2(tableNarrow ? 0 : SourcesStart, 0), Vector2.one);
        ledgerPane.gameObject.SetActive(!tableNarrow || !compactDetailOpen);
        inspectorPane.gameObject.SetActive(!tableNarrow || compactDetailOpen);
    }

    private void InspectResource(ResourceKey key, InspectorSection section = InspectorSection.Overview)
    {
        EnsureLedger();
        temporaryKey = IsTracked(key) ? null : key;
        bool focus = view == View.Quick || temporaryKey.HasValue;
        tableSearch.SetTextWithoutNotify(focus ? GameText.Label(key.Id) : "");
        balanceFilter = BalanceFilter.All;
        table.anchoredPosition = details.anchoredPosition = Vector2.zero;
        ResetSourceSelection();
        showDailyHistory = false;
        selected = key;
        inspectorSection = section;
        compactDetailOpen = tableNarrow;
        UpdateLedgerPanes();
        // RenderTable selects the requested resource and builds the inspector once.
        Render(View.Table);
        if (tableNarrow) UIEventSystem.current?.SetSelectedGameObject(detailBack.gameObject);
    }

    private void PickResource(ResourceKey key)
    {
        if (tableNarrow)
        {
            tableSearch.DeactivateInputField();
            table.GetComponentInParent<KScrollRect>(true).StopMovement();
            compactDetailOpen = true;
            UpdateLedgerPanes();
        }
        ShowDetails(key);
        if (tableNarrow)
            UIEventSystem.current?.SetSelectedGameObject(detailBack.gameObject);
    }

    private void BackFromInspector()
    {
        if (openedSource != null)
            CloseSource();
        else
            ReturnToLedger();
    }

    private void ReturnToLedger()
    {
        compactDetailOpen = false;
        UpdateLedgerPanes();
        if (selected is ResourceKey key && rowImages.TryGetValue(key, out var row))
            UIEventSystem.current?.SetSelectedGameObject(row.Image.gameObject);
    }

    private void SetBalanceFilter(BalanceFilter filter)
    {
        if (balanceFilter == filter)
            return;
        balanceFilter = filter;
        if (filter != BalanceFilter.All)
        {
            expandColumns = filter != BalanceFilter.StockDeficit;
        }
        FilterTrackedResources();
    }

    private ResourceKey[] LedgerResources() =>
        resources.Where(k => IsTracked(k) || temporaryKey == k).ToArray();

    private void FilterTrackedResources()
    {
        if (tableSearch.text.Length == 0) temporaryKey = null;
        table.GetComponentInParent<KScrollRect>(true).StopMovement();
        table.anchoredPosition = Vector2.zero;
        RenderTable(LedgerResources());
    }

    private void ToggleColumns()
    {
        var position = table.anchoredPosition;
        float previousHeight = LedgerNetHeight + (expandColumns ? LedgerFlowHeight : 0);
        expandColumns = !expandColumns;
        RememberView();
        RenderTable(LedgerResources());
        table.GetComponentInParent<KScrollRect>(true).StopMovement();
        position.y *= (LedgerNetHeight + (expandColumns ? LedgerFlowHeight : 0)) / previousHeight;
        table.anchoredPosition = position;
    }

    private void RenderSnapshot(ResourceReport report)
    {
        bool quick = view == View.Quick;
        var worldControl = quick ? quickWorld : worldButton;
        var time = quick ? quickStamp : cycleLabel;
        EnableButton(worldControl, view != View.Picker && report?.Worlds.Count > 1);
        Caption(worldControl).text = world == null ? "—" : world.Name + (worldControl.isInteractable ? "  ›" : "");
        string cycle = report == null ? "—" : (report.Cycle + 1).ToString();
        string failure = PlannerSession.Failure;
        string stamp = report == null ? Tr("等待统计", "Awaiting data") :
            Tr($"周期 {cycle} · {report.ElapsedSeconds:0} 秒", $"Cycle {cycle} · {report.ElapsedSeconds:0}s");
        time.text = failure == null ? stamp : report == null
            ? Tr("刷新失败", "Refresh failed")
            : Tr($"刷新失败 · 快照 {cycle}/{report.ElapsedSeconds:0} 秒", $"Failed · snapshot {cycle}/{report.ElapsedSeconds:0}s");
        time.color = failure == null ? HeaderTextColor : new Color(1f, 0.84f, 0.64f);
        Caption(quick ? quickRefresh : refresher).text = failure == null ? Tr("刷新", "Refresh") : Tr("重试", "Retry");
        Tip(time, failure);
    }

    private void OpenWorldMenu()
    {
        var worlds = PlannerSession.Current?.Worlds;
        if (worlds == null || worlds.Count < 2)
            return;

        OpenPopup(view == View.Quick ? quickWorld : worldButton, worlds.Select(item =>
            (item.Name, (System.Action)(() => ChangeWorld(item.Id)), item.Id == worldId)));
    }

    private static readonly BalanceFilter[] extraFilters =
        { BalanceFilter.FeedDeficit, BalanceFilter.TheoryRemainder, BalanceFilter.ActualRemainder };

    private void OpenFilterMenu() =>
        OpenPopup(moreFiltersButton, extraFilters.Select(filter =>
            (Caption(filterButtons[filter]).text, (System.Action)(() => SetBalanceFilter(filter)), filter == balanceFilter)));

    private void OpenPopup(KButton button, IEnumerable<(string Label, System.Action Select, bool Active)> choices)
    {
        var entries = choices.ToArray();
        if (entries.Length == 0)
            return;
        ClosePopup();
        var frame = view == View.Quick ? quickBody : panelBody;
        popup.SetParent(frame, false);
        Place(popup, Vector2.zero, Vector2.one);
        popup.SetAsLastSibling();
        popup.gameObject.SetActive(true);

        float width = Mathf.Min(compactUi ? 148 : 183, frame.rect.width);
        float height = Mathf.Min(entries.Length, 6) * ButtonHeight + 4;
        var anchor = (RectTransform)button.transform;
        var corner = (Vector2)frame.InverseTransformPoint(anchor.TransformPoint(anchor.rect.min));
        float left = Mathf.Clamp(corner.x, frame.rect.xMin, frame.rect.xMax - width);
        float top = Mathf.Clamp(corner.y, frame.rect.yMin + height, frame.rect.yMax);
        var box = Rect("PopupMenu", popup, Vector2.up, Vector2.up);
        box.pivot = Vector2.up;
        box.anchoredPosition = new Vector2(left - frame.rect.xMin, top - frame.rect.yMax);
        box.sizeDelta = new Vector2(width, height);
        var list = MakeScrollArea(box, "PopupOptions", Vector2.zero, Vector2.one, 2);
        ((RectTransform)list.parent.parent).offsetMin = new Vector2(2, 2);
        foreach (var entry in entries)
        {
            var item = MakeButton(list, entry.Label, () =>
            {
                ClosePopup();
                entry.Select();
            }, 0);
            SelectTab(item, entry.Active);
            item.name = "PopupOption";
            Caption(item).alignment = TextAlignmentOptions.MidlineLeft;
            Caption(item).margin = new Vector4(7, 0, 3, 0);
        }
    }

    private void ClosePopup()
    {
        if (popup == null || !popup.gameObject.activeSelf) return;
        popup.gameObject.SetActive(false);
        // Release option callbacks and the old report as soon as the menu closes.
        Clear(popup);
    }

    private static TextMeshProUGUI Caption(KButton button) => button.GetComponentInChildren<TextMeshProUGUI>(true);
}
