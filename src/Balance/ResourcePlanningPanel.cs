using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel : KScreen
{
    public override bool IsModal() => true;
    public override float GetSortKey() => MODAL_SCREEN_SORT_KEY;

    private const float ScrollbarGutter = 7;
    private const float WindowWidthShare = 0.572f;
    private const float WindowHeightShare = 0.546f;
    private const float WindowScale = 1.5f;
    private const float TableWidthShare = 0.655f;
    private const float SourcesStart = 0.668f;

    private enum View { Table, Graph, Picker, Ranch, Guide, Calculator, Operations, Lab, Quick }
    // Keep the numeric IDs in existing saves.
    private enum BalanceFilter { All = 0, TheoryDeficit = 1, TheoryRemainder = 2, ActualDeficit = 3, ActualRemainder = 4, FeedDeficit = 5, StockDeficit = 6 }
    private enum BalanceState { Deficit, Surplus, Balanced, Unknown }

    private readonly Dictionary<ResourceKey, (Image Image, Color Background, Image Selection)> rowImages = new();
    private readonly Dictionary<string, (Sprite Sprite, Color Tint)> icons = new(StringComparer.Ordinal);
    private TMP_FontAsset font;
    private RectTransform panelBody, views;
    private Vector2 lastScreenSize;
    private Vector2 lastCanvasSize;
    private RectTransform tableView;
    private RectTransform graphView;
    private RectTransform table;
    private RectTransform tableHeader;
    private RectTransform details;
    private TextMeshProUGUI actualPeriodLabel;
    private TextMeshProUGUI cycleLabel;
    private TextMeshProUGUI detailTitle;
    private KButton worldButton;
    private KButton detailBack;
    private KButton detailLocate;
    private KButton averageButton, markButton;
    private bool HasBaseline => PlannerSession.Baseline?.World == worldId;
    private bool Comparing => HasBaseline && !showAverages && (view == View.Quick || !expandColumns);

    private bool markOnRefresh;

    private void MarkStocks()
    {
        if (world == null) return;
        if (HasBaseline)
        {
            PlannerSession.Baseline = null;
        }
        else
        {
            // Refresh publishes synchronously. Apply the mark before that redraw.
            markOnRefresh = true;
            try { PlannerSession.Refresh(); }
            finally { markOnRefresh = false; }
            return;
        }
        if (view == View.Quick) RenderQuick();
        else FilterTrackedResources();
    }
    private bool showGraphActual;
    private bool showAverages;
    private bool showDailyHistory;
    private bool compactUi;
    private float TitleHeight => compactUi ? 22 : 28;
    private float ToolbarHeight => compactUi ? 24 : 35;
    private float ColumnHeight => compactUi ? 36 : 44;
    private float FilterHeight => compactUi ? 23 : 30;
    private float ButtonHeight => compactUi ? 19 : 27;
    private float BodyTextSize => compactUi ? 12 : 14;
    private float MinimumTextSize => compactUi ? 9 : 11;
    private View view;
    private BalanceFilter balanceFilter;
    private readonly Dictionary<BalanceFilter, KButton> filterButtons = new();
    private int worldId;
    private ResourceKey? selected;
    private WorldReport world;
    private ResourceKey[] resources => world?.Search.Keys ?? Array.Empty<ResourceKey>();

    internal static void Attach(PinnedResourcesPanel screen)
    {
        if (screen.headerButton == null || screen.headerButton.transform is not RectTransform header)
            throw new InvalidOperationException("The pinned resources header is missing.");
        if (header.GetComponent<ResourceBalanceEntryAnchor>() != null)
            return;

        if (screen.transform is not RectTransform hud)
            throw new InvalidOperationException("The pinned resources layout is missing.");
        var nativeFont = screen.GetComponentsInChildren<TMP_Text>(true).FirstOrDefault(label => label.font != null)?.font;
        var entry = MakeNativeButton(hud, ToolbarColor, () => Open(nativeFont), "ResourceBalanceEntry");
        entry.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        var entryRect = (RectTransform)entry.transform;
        entryRect.anchorMin = entryRect.anchorMax = hud.pivot;
        entryRect.pivot = new Vector2(1, 0.5f);
        const float entryScale = 1.5f;
        entryRect.sizeDelta = new Vector2(42, 25) * entryScale;
        CreateLabel(entryRect, Tr("收支", "Flow"), 13 * entryScale, TextAlignmentOptions.Center, HeaderTextColor, nativeFont);
        Tip(entry, Tr("查库存和收支，看看供氧、用水或食物哪里值得留意。", "Check stocks, flows and possible oxygen, water or food issues."));
        header.gameObject.AddComponent<ResourceBalanceEntryAnchor>().Initialize(header, hud, entryRect);
    }

    private static void Open(TMP_FontAsset nativeFont, System.Action<ResourcePlanningPanel> ready = null)
    {
        RectTransform root = null;
        ResourcePlanningPanel panel = null;
        try
        {
            if (PlayerController.Instance?.ActiveTool is SurveyTool)
                PlayerController.Instance.ActivateTool(SelectTool.Instance);
            var ui = GameScreenManager.Instance;
            if (ui == null || ui.ssOverlayCanvas == null)
                throw new InvalidOperationException("The game overlay canvas is missing.");

            var native = AllResourcesScreen.Instance;
            if (native != null && native.IsScreenActive())
                native.Show(false);
            root = Rect("ResourceBalanceScreen", ui.ssOverlayCanvas.transform, Vector2.zero, Vector2.one);
            root.SetAsLastSibling();
            root.gameObject.SetActive(false);
            panel = root.gameObject.AddComponent<ResourcePlanningPanel>();
            dark = KPlayerPrefs.GetInt(ThemeKey, 0) != 0;
            panel.font = nativeFont;
            panel.Build(root);
            panel.Activate();
            ready?.Invoke(panel);
        }
        catch (Exception error)
        {
            if (panel != null && root.gameObject.activeSelf)
                panel.Deactivate();
            else if (root != null)
                Destroy(root.gameObject);
            UnityEngine.Debug.LogError("[OniResourceBalance] Could not open the resources panel. " + error);
        }
    }

    protected override void OnActivate()
    {
        base.OnActivate();
        ConsumeMouseScroll = true;
        worldId = ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : -1;
        RestoreViewState();
        view = View.Quick;
        RestoreLocation();
        LoadTrackedResources();
        Canvas.ForceUpdateCanvases();
        UpdatePanelLayout();
        PlannerSession.Refresh();
        Render();
        PlannerSession.ReportChanged += Render;
    }

    protected override void OnDeactivate()
    {
        RememberView();
        PlannerSession.ReportChanged -= Render;
        base.OnDeactivate();
    }

    public override void OnKeyDown(KButtonEvent input)
    {
        if (!input.Consumed && input.IsAction(Action.Escape))
        {
            input.Consumed = true;
            HandleEscape();
            return;
        }
        if (!input.Consumed && input.IsAction(Action.MouseRight))
        {
            input.Consumed = true;
            if (popup.gameObject.activeSelf) ClosePopup();
            else Deactivate();
            return;
        }
        base.OnKeyDown(input);
    }

    private void Build(RectTransform overlay)
    {
        compactUi = Screen.width < 1120 || Screen.height < 690 || overlay.rect.width * WindowWidthShare < 660;
        backdrop = MakeNativeButton(overlay, Color.clear, Deactivate, "DismissBackdrop").bgImage;
        BuildQuick(overlay);

        var center = Vector2.one * 0.5f;
        var halfSize = new Vector2(WindowWidthShare, WindowHeightShare) / 2;
        var body = panelBody = Rect("Panel", overlay, center - halfSize, center + halfSize);
        body.localScale = Vector3.one * WindowScale;
        body.gameObject.AddComponent<Image>().color = PanelColor;

        views = Rect("Views", body, Vector2.zero, Vector2.one);
        views.offsetMin = new Vector2(7, 7);
        views.offsetMax = new Vector2(-7, -TitleHeight - ToolbarHeight - 6);
        popup = (RectTransform)MakeNativeButton(overlay, Color.clear, ClosePopup, "Popup").transform;
        popup.gameObject.SetActive(false);
    }

    private bool UpdatePanelLayout()
    {
        var pixels = new Vector2(Screen.width, Screen.height);
        var canvasSize = ((RectTransform)transform).rect.size;
        if (pixels == lastScreenSize && canvasSize == lastCanvasSize || pixels.x <= 0 || pixels.y <= 0 ||
            canvasSize.x <= 0 || canvasSize.y <= 0)
            return false;
        lastScreenSize = pixels;
        lastCanvasSize = canvasSize;

        ClosePopup();
        float contentWidth = panelBody.rect.width - 8;
        tableNarrow = contentWidth < 706 || pixels.y < 590;
        showGraphActual = pixels.x * WindowWidthShare >= 540 && contentWidth >= 520;
        if (tableView != null) UpdateLedgerPanes();
        SizeQuick();
        return true;
    }

    private void AddFilter(RectTransform bar, BalanceFilter filter)
    {
        var button = MakeButton(bar, "", () => SetBalanceFilter(filter), 0);
        button.GetComponent<LayoutElement>().flexibleWidth = 1;
        filterButtons.Add(filter, button);
    }

    private string FilterTip(BalanceFilter filter) => filter switch
    {
        BalanceFilter.StockDeficit => Tr("按本列数量的实际变化筛选。搬运、探索和相变也会改变读数。", "Based on the displayed stock. Transfers and exploration also affect it."),
        BalanceFilter.All => Tr("显示已勾选的全部资源。", "Show all checked resources."),
        BalanceFilter.TheoryDeficit => Tr(
            "预计消耗多于产出。按可用库存预计耗尽的先后排序。无法估算的资源列在后面。",
            "Sorted by estimated time to deplete available stock. Resources with no estimate follow."),
        BalanceFilter.TheoryRemainder => Tr("依次显示理论盈余、平衡和缺计算公式的资源。", "Shows estimated surplus, balanced rows, then rows missing a formula."),
        BalanceFilter.ActualDeficit => showAverages
            ? Tr("平均消耗多于产出。只纳入产耗都完整的周期。", "Negative mean over cycles with complete paired input and output.")
            : Tr("上周期记录完整且消耗多于产出。", "Negative net for a completely measured previous cycle."),
        BalanceFilter.FeedDeficit => Tr("显示供料缺口大于零的资源，同一单位内按缺口从大到小排序。",
            "Shows resources with a positive feed gap, largest first within each unit."),
        _ => Tr("依次列出盈余、平衡和缺测。", "Lists surplus, balanced and missing readings.")
    };

    private string FilterName(BalanceFilter filter) => filter switch
    {
        BalanceFilter.StockDeficit => Tr("库存下降", "Declining"),
        BalanceFilter.TheoryDeficit => Tr("预计净耗", "Est. deficit"),
        BalanceFilter.TheoryRemainder => Tr("理论盈余等", "Est. other"),
        BalanceFilter.ActualDeficit => Tr("实测净耗", "Net usage"),
        BalanceFilter.ActualRemainder => showAverages ? Tr("均值盈余等", "Mean other") : Tr("实测盈余等", "Actual other"),
        BalanceFilter.FeedDeficit => Tr("满载缺口", "Feed gap"),
        _ => Tr("全部", "All")
    };

    private static bool IsActualFilter(BalanceFilter filter) => filter is BalanceFilter.ActualDeficit or BalanceFilter.ActualRemainder;

    private void SetTablePeriod(bool averages)
    {
        if (showAverages == averages)
            return;
        showAverages = averages;
        RenderTable(LedgerResources());
    }

    private double? DisplayedActualNet(ResourceKey key) =>
        showAverages ? (world.Records.Period(key).Conflict ? null : world.Records.AverageNet(key).Amount) : world.Records.Reading(key).Net.Amount;

    private double? StockChange(ResourceKey key)
    {
        var stock = world.Stocks.Read(key);
        double? change = Comparing ? PlannerSession.Baseline.Change(world, key) : showAverages ? stock.Mean : stock.Change;
        return change;
    }

    private BalanceState StateFor(ResourceKey key, BalanceFilter filter) => ClassifyBalance(filter switch
    {
        BalanceFilter.StockDeficit => StockChange(key),
        BalanceFilter.FeedDeficit => -world.Resources[key].SupplyGap,
        _ => IsActualFilter(filter) ? DisplayedActualNet(key) : world.Resources[key].TheoryNet
    });

    private static bool MatchesFilter(BalanceFilter filter, BalanceState state) => filter switch
    {
        BalanceFilter.TheoryDeficit or BalanceFilter.ActualDeficit or BalanceFilter.FeedDeficit or BalanceFilter.StockDeficit => state == BalanceState.Deficit,
        BalanceFilter.TheoryRemainder or BalanceFilter.ActualRemainder => state != BalanceState.Deficit,
        _ => true
    };

    private static BalanceState ClassifyBalance(double? net) => net switch
    {
        < 0 => BalanceState.Deficit,
        > 0 => BalanceState.Surplus,
        null => BalanceState.Unknown,
        _ => BalanceState.Balanced
    };

    private void RenderTable(ResourceKey[] tracked)
    {
        Clear(tableHeader, preservePosition: true);
        DrawBalanceHeader();
        SelectTab(markButton, HasBaseline);
        Caption(markButton).text = HasBaseline ? Tr("结束对比", "End") : Tr("记下此刻", "Mark now");
        SelectTab(previousButton, !showAverages && !Comparing);
        SelectTab(averageButton, showAverages);
        SelectTab(columnsButton, expandColumns);
        Caption(columnsButton).text = expandColumns ? Tr("看库存", "Stocks") : Tr("比产耗", "Flows");
        Clear(table, preservePosition: true);
        rowImages.Clear();
        var names = DisambiguatedResourceNames(tracked);
        var matches = MatchingTrackedResources(tracked, names);
        UpdateFilterButtons(matches);
        IEnumerable<ResourceKey> visible = matches;
        if (balanceFilter != BalanceFilter.All)
            visible = visible.Where(key => MatchesFilter(balanceFilter, StateFor(key, balanceFilter)));
        visible = balanceFilter switch
        {
            BalanceFilter.TheoryDeficit => visible.OrderBy(key => world.Resources[key].DeficitRunway ?? double.PositiveInfinity),
            BalanceFilter.FeedDeficit => visible.OrderBy(key => key.Unit).ThenByDescending(key => world.Resources[key].SupplyGap),
            BalanceFilter.TheoryRemainder or BalanceFilter.ActualRemainder => visible.OrderBy(key => StateFor(key, balanceFilter)),
            _ => visible
        };
        var rows = visible.ToArray();
        visibleCount.text = Tr($"{rows.Length} / {tracked.Length} 项追踪", $"{rows.Length} / {tracked.Length} tracked");
        ledgerNote.text = HasBaseline && !Comparing ? Tr("对比已保留", "Mark retained") :
            expandColumns ? Tr("— 记录不全", "— incomplete") : "";
        if (rows.Length == 0 && (world != null || PlannerSession.Failure == null))
        {
            string message = world == null
                ? Tr("等待本星球的统计快照。", "Awaiting a world snapshot.")
                : tracked.Length > 0
                    ? Tr("没有符合搜索和筛选条件的资源。", "No tracked resources match the search and filter.")
                    : resources.Length == 0
                        ? Tr("此星球暂未找到可统计的配方。", "No supported recipes on this world.")
                        : Tr("本星球尚未追踪资源。", "No tracked resources on this world.");
            AddMessage(table, message, SecondaryColor);
            if (tracked.Length > 0)
                MakeButton(table, Tr("清除筛选", "Clear filters"), () =>
                {
                    tableSearch.SetTextWithoutNotify("");
                    balanceFilter = BalanceFilter.All;
                    FilterTrackedResources();
                }, 0);
            else if (resources.Length > 0)
                MakeButton(table, Tr("管理追踪", "Manage tracking"), OpenPicker, 0);
        }
        for (int index = 0; index < rows.Length; index++)
        {
            ResourceKey key = rows[index];
            ResourceRow data = world.Resources[key];
            Color background = index % 2 == 0 ? RowColor : AlternateRowColor;
            var button = MakeButton(table, null, () => PickResource(key), 0, background);
            button.name = "ResourceRow";
            var measured = world.Records.Reading(key);
            var rect = (RectTransform)button.transform;
            var rail = Rect("Selection", rect, Vector2.zero, Vector2.up);
            rail.offsetMin = new Vector2(0, 2);
            rail.offsetMax = new Vector2(3, -2);
            var highlight = rail.gameObject.AddComponent<Image>();
            highlight.color = HeaderColor;
            highlight.raycastTarget = false;
            rowImages.Add(key, (button.bgImage, background, highlight));
            float height = LedgerNetHeight + (expandColumns ? LedgerFlowHeight : 0);
            var layout = button.GetComponent<LayoutElement>();
            layout.minHeight = layout.preferredHeight = height;
            AddColumns(rect, key, names[key],
                TheoryCell(data, true), TheoryCell(data, false),
                TheoryNetCell(data), MeasuredNetColor(data.TheoryNet),
                showAverages ? MeanCell(world.Records.Period(key).Output) : Complete(measured.Produced),
                showAverages ? MeanCell(world.Records.Period(key).Input) : Complete(measured.Consumed),
                TableValue(DisplayedActualNet(key), true), MeasuredNetColor(DisplayedActualNet(key)),
                TableValue(data.SupplyGap), data.SupplyGap > 0 ? FeedColor : SecondaryColor, UnitSymbol(key.Unit));
        }
        bool keepSelection = selected is ResourceKey current &&
            (rows.Contains(current) || sourceInstance != null && tracked.Contains(current));
        ShowDetails(keepSelection ? selected : rows.Length > 0 ? rows[0] : null);

        string MeanCell(ResourceAverage mean) => TableValue(mean.Amount);
        string Complete(MeasuredQuantity q) => q.Estimated || q.Partial ? "—" : TableValue(q.Amount);
    }

    private static string ActualCell(MeasuredQuantity value, bool signed = false) => value.Amount is double amount
        ? LongValue(amount, signed) + (value.Partial ? "*" : "") : "—";

    private void UpdateFilterButtons(ResourceKey[] tracked)
    {
        int theoryDeficit = 0, actualDeficit = 0, feedDeficit = 0;
        foreach (var key in tracked)
        {
            if (StateFor(key, BalanceFilter.TheoryDeficit) == BalanceState.Deficit)
                theoryDeficit++;
            if (StateFor(key, BalanceFilter.ActualDeficit) == BalanceState.Deficit)
                actualDeficit++;
            if (StateFor(key, BalanceFilter.FeedDeficit) == BalanceState.Deficit)
                feedDeficit++;
        }
        var bar = moreFiltersButton.GetComponentInParent<HorizontalLayoutGroup>(true);
        float requiredWidth = bar.spacing * (filterButtons.Count - 1);
        foreach (var (filter, button) in filterButtons)
        {
            int count = filter switch
            {
                BalanceFilter.TheoryDeficit => theoryDeficit,
                BalanceFilter.TheoryRemainder => tracked.Length - theoryDeficit,
                BalanceFilter.ActualDeficit => actualDeficit,
                BalanceFilter.ActualRemainder => tracked.Length - actualDeficit,
                BalanceFilter.StockDeficit => tracked.Count(key => StockChange(key) < 0),
                BalanceFilter.FeedDeficit => feedDeficit,
                _ => tracked.Length
            };
            var caption = Caption(button);
            caption.text = $"{FilterName(filter)} ({count})";
            // TMP measures auto-sized text at the maximum size. Reserve the minimum readable
            // width plus both margins, then let the layout share any remaining space.
            float width = Mathf.Ceil(caption.preferredWidth * caption.fontSizeMin / caption.fontSizeMax)
                + caption.margin.x + caption.margin.z + 1;
            button.GetComponent<LayoutElement>().preferredWidth = width;
            requiredWidth += width;
            SelectTab(button, filter == balanceFilter);
        }

        bool fits = requiredWidth <= ledgerPane.rect.width;
        foreach (var filter in extraFilters)
            filterButtons[filter].gameObject.SetActive(fits);
        moreFiltersButton.gameObject.SetActive(!fits);
        bool more = extraFilters.Contains(balanceFilter);
        SelectTab(moreFiltersButton, more);
        Caption(moreFiltersButton).text = more ? FilterName(balanceFilter) + " ›" : Tr("更多 ›", "More ›");
        int last = PlannerSession.Current?.Cycle ?? 0;
        actualPeriodLabel.text = Comparing ? ComparisonTime() : showAverages ? TablePeriodCaption() :
            last > 0 ? Tr($"第 {last} 周期", $"Cycle {last}") : Tr("等待首次结算", "First cycle");
    }

    private static string ComparisonTime()
    {
        double seconds = StockBaseline.Seconds(PlannerSession.Current) - PlannerSession.Baseline.Start;
        return Tr($"已过 {seconds:0.#} 秒 · 刷新看变化", $"{seconds:0.#} s · refresh to compare");
    }

    private string TablePeriodCaption()
    {
        if (!showAverages)
            return MeasurementCaption();
        int last = PlannerSession.Current?.Cycle ?? 0;
        if (last <= 0)
            return Tr("近 24 周期均值 · 暂无样本", "24-cycle mean · no samples");
        int first = Math.Max(1, last - CycleMeasurements.AverageCycles + 1);
        return Tr($"第 {first}–{last} 周期", $"Cycles {first}–{last}");
    }

    private ResourceKey[] MatchingTrackedResources(ResourceKey[] tracked, Dictionary<ResourceKey, string> names)
    {
        string query = tableSearch.text?.Trim() ?? "";
        return query.Length == 0 ? tracked : tracked.Where(key =>
            names[key].Contains(query, StringComparison.OrdinalIgnoreCase) ||
            key.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private static Color MeasuredNetColor(double? net) =>
        net > 0 ? SurplusColor : net < 0 ? InputSectionColor : SecondaryColor;

    private void ShowDetails(ResourceKey? key)
    {
        bool restoreBatchFocus = selected == key && batchInput != null && batchInput.isFocused;
        batchInput = null;
        Clear(details, preservePosition: selected == key);
        sourceReadings.Clear();
        if (selected != key)
        {
            showDailyHistory = false;
            inspectorSection = InspectorSection.Overview;
            ResetSourceSelection();
        }
        selected = key;
        RememberView();
        foreach (var pair in rowImages)
        {
            pair.Value.Image.color = pair.Key == key ? SelectedColor : pair.Value.Background;
            pair.Value.Selection.enabled = pair.Key == key;
        }

        if (!key.HasValue || world == null || !world.Resources.TryGetValue(key.Value, out var row))
        {
            SetSourceHeading(Tr("资源详情", "Resource details"), false);
            AddMessage(details, Tr("选择一项资源查看详情。", "Select a resource to inspect."), SecondaryColor);
            if (tableNarrow && compactDetailOpen)
                ReturnToLedger();
            return;
        }
        ShowSourcePane(key.Value, row, restoreBatchFocus);
    }

    private void ShowInventory(ResourceKey key, ResourceRow row, RectTransform parent = null)
    {
        var target = parent ?? details;
        if (row.AvailableStock is double stock)
        {
            string summary = Tr("可达库存 ", "Reachable stock ") + WithUnit(Number(stock), key);
            if (row.DeficitRunway is double cycles)
            {
                string runway = cycles is > 0 and < 0.01
                    ? Tr("不足 0.01 周期", "under 0.01 cycles")
                    : SupplyWindow.Time(cycles) + Tr("\u00a0周期", "\u00a0cycles");
                summary += Tr(" · 若当前产耗不变可撑 ", " · At unchanged production and use, covers ") + runway;
            }
            AddMessage(target, summary);
        }
        if (world.AmbientGasStock != null && key.Unit == FlowUnit.Kilograms &&
            ElementLoader.FindElementByTag(new Tag(key.Id)) is { IsGas: true })
            AddMessage(target, Tr("环境气体（已探索格子） ", "Ambient gas (explored tiles) ") +
                WithUnit(Number(world.AmbientGasStock.GetValueOrDefault(key)), key), SecondaryColor);
    }

    private static string RepeatDemand(ResourceKey key, ResourceRow row)
    {
        if (row.RepeatCapacityInput <= ResourceRow.NetTolerance)
            return "";

        string used = WithUnit(LongValue(row.RepeatPlannedInput), key);
        string capacity = WithUnit(LongValue(row.RepeatCapacityInput), key);
        return Tr($"持续订单用料 · 供料支持 {used}/周期 · 满载需要 {capacity}/周期",
            $"Repeating order inputs · supplied {used}/cycle · capacity requires {capacity}/cycle");
    }

    private static string ComparisonAmount(FlowUnit unit, double amount) => unit switch
    {
        FlowUnit.Kilojoules => FlowDetail(unit, amount),
        FlowUnit.Kilograms => Number(amount) + "\u00a0kg (" + Number(amount / PlanningMath.SecondsPerCycle) + "\u00a0kg/s)",
        _ => Number(amount) + "\u00a0" + UnitSymbol(unit)
    };

    private const float ResourceEnd = 0.31f;
    private const float TheoryEnd = 0.535f;
    private const float FeedStart = 0.78f;
    private float LedgerNetHeight => compactUi ? 36 : Mathf.Max(ButtonHeight + 7, BodyTextSize * 2.4f + 4);
    private float LedgerFlowHeight => (BodyTextSize + 7) * 2;

    private void DrawBalanceHeader()
    {
        Header(0, ResourceEnd, expandColumns ? Tr("资源 · 每周期", "Per cycle") : Tr("资源", "Resource"));
        Header(ResourceEnd, TheoryEnd, expandColumns ? Tr("预计结余", "Plan net") : Tr("现有数量", "Now"));
        Header(TheoryEnd, FeedStart, expandColumns ? Tr("实际结余", "Actual net") :
            Comparing ? Tr("对比变化", "Since mark") : showAverages ? Tr("平均变化", "Mean change") : Tr("上期变化", "Change"));
        Header(FeedStart, 1, expandColumns ? Tr("满载缺口", "Feed gap") : Tr("上期主要流向", "Last flow"));

        void Header(float left, float right, string title)
        {
            var band = Rect("ColumnHeader", tableHeader, new Vector2(left, 0), new Vector2(right, 1));
            if (left == 0)
            {
                MakeNativeButton(band, Color.clear, ExplainTable, "ReadTable");
                title += "  ?";
            }
            var alignment = left == 0 ? TextAlignmentOptions.MidlineLeft : TextAlignmentOptions.Right;
            var label = FitText(Label(band, title, BodyTextSize - 1, alignment, SecondaryColor), MinimumTextSize);
            label.margin = new Vector4(7, 0, 6, 0);
        }
    }

    private void AddColumns(
        RectTransform row, ResourceKey key, string name, string produced, string consumed, string net,
        Color netColor, string actualProduced, string actualConsumed, string actualNet, Color actualNetColor,
        string gap, Color gapColor, string unit)
    {
        var identity = Rect("Name", row, Vector2.zero, new Vector2(ResourceEnd, 1));
        var labels = WithIcon(identity, key.Id, compactUi ? 13 : 18);
        var nameLabel = FitText(Label(labels, name, BodyTextSize), MinimumTextSize);
        nameLabel.fontStyle = FontStyles.Bold;
        nameLabel.raycastTarget = true;
        Tip(nameLabel, name, nameLabel);
        Place(nameLabel.rectTransform, new Vector2(0, 0.38f), Vector2.one);
        if (!expandColumns) unit = StockLabel(world.Stocks.Read(key)) + " · " + unit;
        var unitLabel = FitText(Label(labels, unit, BodyTextSize - 2, color: SecondaryColor), compactUi ? 10 : MinimumTextSize);
        Place(unitLabel.rectTransform, Vector2.zero, new Vector2(1, compactUi ? 0.48f : 0.44f));
        unitLabel.name = "ResourceUnit";
        if (!expandColumns)
        {
            var stock = world.Stocks.Read(key);
            double? change = StockChange(key);
            AddLedgerValue(row, "StockNow", ResourceEnd, TheoryEnd, 0, 1, TableValue(stock.Now), TextColor, true);
            string delta = TableValue(change, true);
            if (showAverages && stock.Cycles > 0) delta += Tr($"\n{stock.Cycles} 期", $"\n{stock.Cycles} cycles");
            AddLedgerValue(row, "StockChange", TheoryEnd, FeedStart, 0, 1, delta, MeasuredNetColor(change), true);
            var flow = MainFlow(key, false) ?? MainFlow(key, true);
            AddLedgerValue(row, "LeadingFlow", FeedStart, 1, 0, 1, flow is { } m ?
                m.Name + "\n" + TableValue(m.Amount, true) : "—", SecondaryColor, false);
            return;
        }
        Group(ResourceEnd, TheoryEnd, "Theory", net, netColor, produced, consumed);
        Group(TheoryEnd, FeedStart, "Actual", actualNet, actualNetColor, actualProduced, actualConsumed);
        AddLedgerValue(row, "FeedGap", FeedStart, 1, 0, 1, gap, gapColor, emphasized: true);

        void Group(float left, float right, string id, string total, Color color, string output, string input)
        {
            float split = expandColumns ? LedgerFlowHeight / (LedgerNetHeight + LedgerFlowHeight) : 0;
            AddLedgerValue(row, id + "Net", left, right, split, 1, total, color, emphasized: true);
            if (!expandColumns)
                return;
            AddLedgerValue(row, id + "Output", left, right, split / 2, split,
                Tr("产 ", "Out ") + output.Replace('\n', ' '), SecondaryColor, emphasized: false);
            AddLedgerValue(row, id + "Input", left, right, 0, split / 2,
                Tr("耗 ", "In ") + input.Replace('\n', ' '), SecondaryColor, emphasized: false);
        }
    }

    private void AddLedgerValue(RectTransform row, string id, float left, float right, float bottom, float top,
        string value, Color color, bool emphasized)
    {
        var label = FitText(Label(row, value, BodyTextSize - (emphasized ? 0 : 1), TextAlignmentOptions.Right, color), MinimumTextSize);
        label.fontStyle = emphasized ? FontStyles.Bold : FontStyles.Normal;
        label.name = id;
        Place(label.rectTransform, new Vector2(left, bottom), new Vector2(right, top));
        label.margin = new Vector4(2, 0, 6, 0);
    }

    private TextMeshProUGUI AddValue(RectTransform row, float left, float right, string value, Color color)
    {
        var label = FitText(Label(row, value, BodyTextSize, TextAlignmentOptions.Right, color), MinimumTextSize);
        Place(label.rectTransform, new Vector2(left, 0), new Vector2(right, 1));
        label.margin = new Vector4(1, 0, 1, 0);
        return label;
    }

    private static string StockLabel(StockBook.Fact stock) => stock.InCells ? Tr("环境", "Tiles") :
        stock.Battery ? Tr("电池", "Battery") : Tr("可用", "Stock");

    private (string Name, double Amount)? MainFlow(ResourceKey key, bool output)
    {
        if (key == ResourceKey.Electricity && world.Records.ActualCycle is { } day)
        {
            var main = day.Observations.Where(p => p.Key.WorldId == worldId && !p.Value.Estimated && p.Value.Amount > 0 &&
                (output ? p.Key.Flow == MeasuredFlow.Generated : p.Key.Flow is MeasuredFlow.GridDelivery or MeasuredFlow.Consumed))
                .GroupBy(p => p.Key.Building).Select(g => (Source: g.Key, Amount: g.Sum(p => p.Value.Amount)))
                .OrderByDescending(x => x.Amount).FirstOrDefault();
            return main.Amount > 0 ? (PrefabName(main.Source), output ? main.Amount : -main.Amount) : null;
        }
        if (!world.Comparisons.TryGetValue(key, out var flows)) return null;
        double best = 0;
        Tag source = default;
        foreach (var (tag, comparison) in flows)
        {
            var flow = comparison.Measured(output);
            if (!flow.Estimated && flow.Amount is double qty && qty > best)
                (source, best) = (tag, qty);
        }
        return best > 0 ? (PrefabName(source), output ? best : -best) : null;
    }

    private string AverageSummary(ResourceKey key)
    {
        var produced = world.Records.Average(key, true);
        var consumed = world.Records.Average(key, false);
        var net = world.Records.AverageNet(key);
        var period = world.Records.Period(key);
        string text = Tr("每周期平均 · ", "Per cycle · ") +
            DirectionalText(AverageValue(key, period.Output), AverageValue(key, period.Input)) +
            Tr("\n平均结余 ", "\nAverage net ") + (period.Conflict ? "—" : AverageValue(key, net, signed: true));
        if (period.Output.Samples == 0 && (produced.Samples > 0 || consumed.Samples > 0))
            text += Tr("\n分别记录的产耗 · ", "\nSeparate flows · ") +
                DirectionalText(AverageValue(key, produced), AverageValue(key, consumed));
        if (period.Incomplete)
            text += "\n" + CoverageNote(key);
        int end = PlannerSession.Current?.Cycle ?? 0;
        int start = Math.Max(0, end - CycleMeasurements.AverageCycles);
        var evidence = Enumerable.Range(start, end - start).Select(cycle => world.Records.Evidence(key, cycle)).ToArray();
        int olderOut = evidence.Count(day => day.OlderOutputScope);
        int olderIn = evidence.Count(day => day.OlderInputScope);
        if (olderOut > 0 || olderIn > 0)
        {
            text += Tr($"\n旧版计量范围不足 · 产出 {olderOut} 周期 · 消耗 {olderIn} 周期。已记录的小计见逐周期记录。",
                $"\nOlder measurement scope · output {olderOut} cycles · input {olderIn} cycles. See the recorded subtotals in the daily records.");
            if (key == ResourceKey.FoodEnergy)
                text += Tr("旧记录缺少一部分原生食物转化路径。", " Older records omit some native food transformations.");
        }
        var estimateOut = EstimateMean(true);
        var estimateIn = EstimateMean(false);
        if (estimateOut != "" || estimateIn != "")
            text += Tr("\n独立估算均值 · ", "\nEstimated mean · ") + string.Join(" · ",
                new[] { estimateOut, estimateIn }.Where(value => value.Length > 0));
        if (net.Samples < CycleMeasurements.AverageCycles && world.Records.NativeInventory?.Value.LatestTrend(key) is { } trend)
        {
            string rate = WithUnit(LongValue(trend.PerCycle, true), key);
            text += Tr($"\n可达库存趋势 {rate}/周期 · 第 {trend.FirstCycle + 1}–{trend.LastCycle + 1} 周期（连续 {trend.Cycles} 周期）。运输和可达性变化也会影响库存。",
                $"\nAccessible stock trend {rate}/cycle · cycles {trend.FirstCycle + 1}–{trend.LastCycle + 1} ({trend.Cycles} consecutive). Transport and accessibility also affect stock.");
        }
        if ((produced.Samples == 0 || consumed.Samples == 0) && world.Records.CycleReadings(key) is { } readings)
        {
            foreach (bool output in new[] { true, false })
            {
                var last = readings.Where(day => (output ? day.Value.Produced : day.Value.Consumed).Amount > 0)
                    .OrderByDescending(day => day.Key).FirstOrDefault();
                var reading = output ? last.Value.Produced : last.Value.Consumed;
                if (reading.Amount is double amount)
                    text += "\n" + (output ? Tr("最近产出", "Last output") : Tr("最近消耗", "Last input")) +
                        Tr($" · 第 {last.Key + 1} 周期 · ", $" · cycle {last.Key + 1} · ") +
                        WithUnit((reading.Estimated ? "≈" : "") + TableValue(amount, false) + (reading.Partial ? "*" : ""), key);
            }
        }
        string harvest = HarvestIntervalSummary(key);
        if (harvest.Length > 0)
            text += "\n" + harvest + Tr("。逐株用后一次收获量除以两次收获的间隔，多个间隔按时长加权。窗口产出包含窗口内的全部收获。",
                ". Each plant uses harvest yield over the preceding observed interval, weighted by duration. Window output counts all harvests within the window.");
        return text + (produced.Estimated || consumed.Estimated ? "\n" + EstimatedMeasurementNote(key) : "");

        string EstimateMean(bool output)
        {
            var amounts = evidence.Select(day => output ? day.EstimatedOutput : day.EstimatedInput)
                .Where(reading => !reading.Partial && reading.Amount.HasValue).Select(reading => reading.Amount.Value).ToArray();
            if (amounts.Length == 0)
                return "";
            return (output ? Tr("产出 ", "Output ") : Tr("消耗 ", "Input ")) +
                EstimateValue(key, new MeasuredQuantity(amounts.Average(), false)) +
                $" ({amounts.Length}/{CycleMeasurements.AverageCycles})";
        }
    }

    private string HarvestIntervalSummary(ResourceKey key)
    {
        if (world.HarvestTimings.Count == 0 || world.SourceHistory?.Value.LivingHarvests.TryGetValue(key, out var crop) != true)
            return "";
        if (crop.Rate is not double rate)
            return Tr("采收间隔产率 · 等待同株两次收获间的完整观测", "Harvest rate · waiting for a fully observed interval on one plant");
        string quantity = WithUnit(FormatNumber(rate, "#,##0.####", false), key);
        return Tr($"采收间隔产率 {quantity}/周期 · {crop.Harvesters}/{crop.ExpectedHarvesters} 株 · {crop.Intervals} 个完整间隔",
            $"Harvest rate {quantity}/cycle · {crop.Harvesters}/{crop.ExpectedHarvesters} plants · {crop.Intervals} complete intervals");
    }

    private string CycleTotalsSummary(ResourceKey key)
    {
        var readings = world.Records.CycleReadings(key);
        var inventory = world.Records.NativeInventory?.Value;
        if (PlannerSession.Current is not { } snapshot)
            return "";
        var lines = new List<string> { Tr("逐周期实测 · 产出 / 消耗", "Daily actuals · output / input") };
        bool incomplete = false, hasEvidence = false;
        for (int cycle = Math.Max(0, snapshot.Cycle - CycleMeasurements.AverageCycles); cycle < snapshot.Cycle; cycle++)
        {
            var day = readings?.GetValueOrDefault(cycle) ?? default;
            var stock = inventory?.Read(key, cycle) ?? default;
            var evidence = world.Records.Evidence(key, cycle);
            hasEvidence |= HasSourceReading(day) || stock.Change.HasValue || stock.PipeChange.HasValue ||
                evidence.HasEstimates || evidence.HasOlderScope;
            incomplete |= evidence.EstimatedOutput.Partial || evidence.EstimatedInput.Partial;
            string native = stock.Change is double change
                ? Tr(" · 库存变化 ", " · stock change ") + WithUnit(Number(change, withSign: true), key) : "";
            if (world.Stocks.SpecialChange(key, cycle) is double special)
            {
                hasEvidence = true;
                native += " · " + StockLabel(world.Stocks.Read(key)) + " " + WithUnit(Number(special, withSign: true), key);
            }
            if (stock.PipeChange is double pipe)
                native += Tr(" · 管内变化 ", " · pipe change ") + WithUnit(Number(pipe, withSign: true), key);
            if (evidence.EstimatedOutput.Amount.HasValue)
                native += Tr(" · 产出估算 ", " · estimated output ") + EstimateValue(key, evidence.EstimatedOutput);
            if (evidence.EstimatedInput.Amount.HasValue)
                native += Tr(" · 消耗估算 ", " · estimated input ") + EstimateValue(key, evidence.EstimatedInput);
            if (key == SteamBalance.Resource && world.Records.SteamEstimates.TryGetValue(cycle, out double environment))
            {
                hasEvidence = true;
                native += Tr(" · 环境蒸汽净变动估算 ", " · estimated environmental steam change ") +
                    EstimateValue(key, new MeasuredQuantity(environment, false), signed: true);
            }
            if (evidence.HasOlderScope)
                native += Tr(" · 旧版计量范围", " · older measurement scope");
            lines.Add(Tr($"第 {cycle + 1} 周期  ", $"Cycle {cycle + 1}  ") +
                Format(day.Produced) + " / " + Format(day.Consumed) + native);
        }
        if (incomplete)
            lines.Add(Tr("* 部分观测，未计入均值。", "* Partial coverage, excluded from the mean."));
        return hasEvidence ? string.Join("\n", lines) : "";

        string Format(MeasuredQuantity reading)
        {
            incomplete |= reading.Partial;
            return WithUnit(MeasuredValue(reading), key) + (reading.Partial ? "*" : "");
        }
    }

    private static string EstimateValue(ResourceKey key, MeasuredQuantity estimate, bool signed = false) =>
        WithUnit("≈" + LongValue(estimate.Amount.GetValueOrDefault(), signed), key) + (estimate.Partial ? "*" : "");

    private string NativeStockEvidence(ResourceKey key, ResourceReading source)
    {
        if (PlannerSession.Current is not { Cycle: > 0 } snapshot)
            return "";
        if (key == SteamBalance.Resource && SteamBalance.Inventory(world.Records, snapshot.Cycle - 1) is { } steam)
        {
            string total = Tr("蒸汽总存量（环境、管内和物料堆）· 期初 ", "Total steam in the world, pipes and items · opening ") +
                Format(steam.Opening) + Tr(" · 期末 ", " · closing ") + Format(steam.Closing);
            if (world.Records.SteamEstimates.TryGetValue(snapshot.Cycle - 1, out double environment))
                total += Tr("\n环境蒸汽净变动估算 ", "\nEstimated environmental steam change ") +
                    EstimateValue(key, new MeasuredQuantity(environment, false), signed: true);
            return total;
        }
        var stock = world.Records.NativeInventory?.Value.Read(key, snapshot.Cycle - 1) ?? default;
        if (!stock.Opening.HasValue && !stock.Closing.HasValue && !stock.PipeOpening.HasValue && !stock.PipeClosing.HasValue &&
            !world.Records.PumpedIntoPipes.ContainsKey(key))
            return HasSourceReading(source) ? Tr("暂无独立的原生库存读数。", "No independent native stock reading.") : "";
        string line = Tr("原生可达库存 · 期初 ", "Native reachable stock · opening ") + Format(stock.Opening) +
            Tr(" · 期末 ", " · closing ") + Format(stock.Closing);
        if (stock.Change is double accessibleChange)
            line += Tr(" · 变动 ", " · change ") + Format(accessibleChange, signed: true);
        if (stock.PipeOpening.HasValue || stock.PipeClosing.HasValue)
        {
            line += Tr("\n气液管内库存 · 期初 ", "\nGas/liquid pipe stock · opening ") + Format(stock.PipeOpening) +
                Tr(" · 期末 ", " · closing ") + Format(stock.PipeClosing);
            if (stock.PipeChange is double pipe)
                line += Tr(" · 变动 ", " · change ") + Format(pipe, signed: true);
        }
        if (world.Records.PumpedIntoPipes.GetValueOrDefault(key) is double pumped && pumped > 0)
            line += Tr("\n环境经泵进管 ", "\nPumped from environment into pipes ") + Format(pumped);
        if (stock.HasLegacyCache)
            return line + Tr("\n旧档库存来自分批缓存，边界读数时间未知。",
                "\nOlder stock readings came from a rolling cache. Their boundary times are unknown.");
        if (stock.Change is not double change)
            return line;
        line += Tr($"\n边界清点时间 · 周期开始后 {stock.OpeningSecond:0.###} 秒 / {stock.ClosingSecond:0.###} 秒",
               $"Stock counted {stock.OpeningSecond:0.###} s / {stock.ClosingSecond:0.###} s after the cycle boundaries");
        if (!HasSourceReading(source))
            return line + (Math.Abs(change) > ResourceRow.NetTolerance
                ? Tr("\n库存变化尚无来源归属。", "\nThe stock change has no recorded source.")
                : Tr("\n该周期暂无来源结算。", "\nNo source settlements recorded for this cycle."));
        if (source.Net.Amount is not double loggedNet || source.Net.Partial)
            return line + Tr("\n该周期产耗未完整配对，无法用同期净额核对库存。", "\nIncomplete paired flows for this cycle; stock reconciliation is unavailable.");
        return line + Tr("\n来源已入账净额 ", "\nRecorded source net ") + Format(loggedNet, signed: true) +
            (stock.PipeChange.HasValue
                ? Tr("\n可达库存与气液管合计差额 ", "\nReachable stock plus pipe difference ")
                : Tr("\n可达库存差额 ", "\nReachable stock difference ")) +
            Format(change + stock.PipeChange.GetValueOrDefault() - loggedNet, signed: true) +
            Tr("\n环境、私有储存和跨星球运输也会影响对账。", "\nEnvironment, private storage and interworld transfers also affect reconciliation.");

        string Format(double? amount, bool signed = false) =>
            amount is double known ? WithUnit(Number(known, signed), key) : "—";
    }

    private static bool HasSourceReading(ResourceReading reading) =>
        reading.Produced.Amount.HasValue || reading.Consumed.Amount.HasValue;

    private static string TheoryCell(ResourceRow row, bool output)
    {
        double? amount = output ? row.TheoryProduced : row.TheoryConsumed;
        if (amount == 0 && row.HasAlternative(output)) return "—";
        bool note = row.LacksModel || row.Totals.NeedsFormula(output);
        return amount is double known ? LongValue(known) + (note ? "*" : "") : "—";
    }

    private static string TheoryNetCell(ResourceRow row) => row.TheoryNet switch
    {
        null => "—",
        0 when row.HasOptions && row.Totals.Produced == 0 => "—",
        double amount => LongValue(amount, true)
    };

    private static string TableValue(double? amount, bool signed = false)
    {
        if (amount is not double value)
            return "—";
        string format = Math.Abs(value) < 1 ? "#,##0.###" : "#,##0.#";
        return FormatNumber(value, format, signed);
    }

    private static string AverageValue(ResourceKey key, ResourceAverage mean, bool signed = false) =>
        (mean.Amount is double amount ? WithUnit((mean.Estimated ? "≈" : "") + LongValue(amount, signed), key)
            : "—") + $" ({mean.Samples}/{CycleMeasurements.AverageCycles})";

    private static string LongValue(double amount, bool signed = false) =>
        FormatNumber(amount, Math.Abs(amount) < 1 ? "#,##0.####" : "#,##0.##", signed);


    private static string FlowDetail(FlowUnit unit, double amount) => unit == FlowUnit.Kilojoules
        ? Number(amount) + "\u00a0kJ (" + Number(PlanningMath.AverageWatts(amount)) + "\u00a0W)"
        : Number(amount);

    private static string Number(double value, bool withSign = false) => FormatNumber(value, "#,##0.###", withSign);

    private static string FormatNumber(double value, string format, bool withSign)
    {
        double magnitude = Math.Abs(value);
        if (magnitude is > 0 and < 0.001)
            format = magnitude >= 0.000001 ? "0.######" : "0.###E+0";
        string number = value.ToString(format);
        return withSign && value > 0 ? "+" + number : number;
    }
}

internal sealed class ResourceBalanceEntryAnchor : MonoBehaviour
{
    private RectTransform header;
    private RectTransform hud;
    private RectTransform button;
    private Canvas headerCanvas;
    private Canvas hudCanvas;
    private CanvasGroup headerVisibility;

    internal void Initialize(RectTransform header, RectTransform hud, RectTransform button)
    {
        this.header = header;
        this.hud = hud;
        this.button = button;
        headerCanvas = header.GetComponentInParent<Canvas>();
        hudCanvas = hud.GetComponentInParent<Canvas>();
        headerVisibility = header.GetComponentInParent<CanvasGroup>();
        LateUpdate();
    }

    private void LateUpdate()
    {
        if (button == null || hud == null || headerCanvas == null)
            return;

        bool returning = ResourcePlanningPanel.CanReturnToAnalysis(DetailsScreen.Instance?.target);
        bool visible = headerCanvas.isActiveAndEnabled && (returning || !BuildingDetailsVisible()) &&
            (headerVisibility == null || (headerVisibility.alpha > 0 && headerVisibility.blocksRaycasts));
        if (button.gameObject.activeSelf != visible)
            button.gameObject.SetActive(visible);
        if (!visible)
            return;

        Vector3 edge = header.TransformPoint(new Vector2(header.rect.xMin, header.rect.center.y));
        Vector2 screenPoint = RectTransformUtility.WorldToScreenPoint(UiCamera(headerCanvas), edge);
        if (RectTransformUtility.ScreenPointToLocalPointInRectangle(hud, screenPoint, UiCamera(hudCanvas), out var anchor))
        {
            Vector2 position = anchor - new Vector2(returning ? 26 : 5, 0);
            if (button.anchoredPosition != position)
                button.anchoredPosition = position;
        }
    }

    private static bool BuildingDetailsVisible()
    {
        var details = DetailsScreen.Instance;
        return details != null && details.isActiveAndEnabled && details.IsScreenActive() &&
            details.target != null && details.target.GetComponent<Building>() != null;
    }

    private void OnDisable()
    {
        if (button != null)
            button.gameObject.SetActive(false);
    }

    private void OnDestroy()
    {
        if (button != null)
            Destroy(button.gameObject);
    }

    private static Camera UiCamera(Canvas canvas) =>
        canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
}
