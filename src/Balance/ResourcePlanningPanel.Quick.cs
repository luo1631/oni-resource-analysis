using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    // The small resource window and the full ledger share the same snapshot and tracked set.
    private const float QuickHeader = 32, QuickBar = 39, QuickColumns = 28, QuickFooter = 39, QuickRow = 39;
    private const float QuickTop = QuickHeader + QuickBar + QuickColumns;
    private RectTransform quickBody, quickRows;
    private Image backdrop;
    private KButton quickWorld, quickPeriod, quickMark, quickRefresh, quickFull, quickManage, quickArea;
    private TextMeshProUGUI quickStamp, quickDelta;
    private KInputTextField quickSearch;
    private ResourceKey? quickExpanded;
    private ResourceKey? temporaryKey;
    private float quickContentHeight;
    private RectTransform quickFacts;
    private record struct QuickShape(string Name, string Scope, bool Pinned, bool Urgent, bool Alarm, bool HasDelta);
    private record struct QuickItem(RectTransform Row, KButton Main, KButton Star, TextMeshProUGUI Arrow,
        Color Normal, TextMeshProUGUI Amount, TextMeshProUGUI Delta, QuickShape Shape);
    private Dictionary<ResourceKey, QuickItem> quickItems = new();
    private Transform quickExtra;
    private int quickSlot = -1;
    private const int SearchPageSize = 30;
    private int searchPage;
    private bool paged;
    private string pageQuery;
    private (BuildingComplete Device, string Hint, bool Urgent) oxygenAlert;
    private bool showsOxygen;
    private float nextCheck;
    private static (GameObject Target, int World, ResourceKey? Key, View Page, int Topic, string Query) location;

    internal static bool CanReturnToAnalysis(GameObject target) => target != null && location.Target == target;

    private void RestoreLocation()
    {
        var saved = location;
        if (saved.Target == null || ClusterManager.Instance?.activeWorldId != saved.World ||
            DetailsScreen.Instance?.target != saved.Target) return;
        worldId = saved.World;
        selected = saved.Key;
        quickExpanded = saved.Key;
        quickSearch.SetTextWithoutNotify(saved.Query ?? "");
        if (saved.Page == View.Operations)
        {
            view = View.Operations;
            topic = saved.Topic;
        }
    }

    private void IconButton(KButton button, string id)
    {
        PutIcon((RectTransform)button.transform, id, compactUi ? 16 : 21, 7);
        var text = Caption(button);
        text.alignment = TextAlignmentOptions.MidlineLeft;
        text.margin = new Vector4(compactUi ? 28 : 34, 0, 6, 0);
    }

    private KButton clearQuickQuery;
    private readonly Dictionary<ResourceKey, double?> liveAmounts = new();

    private void Help(RectTransform parent, string title, string body)
    {
        var b = MakeButton(parent, "›  " + title, () => { }, 0, ListSurfaceColor);
        b.name = "Help_" + title;
        var label = Caption(b);
        label.color = SecondaryColor;
        label.alignment = TextAlignmentOptions.MidlineLeft;
        label.margin = new Vector4(8, 0, 3, 0);
        var note = AddMessage(parent, body, SecondaryColor);
        note.gameObject.SetActive(false);
        b.onClick += () =>
        {
            bool open = !note.gameObject.activeSelf;
            note.gameObject.SetActive(open);
            label.text = (open ? "▼  " : "›  ") + title;
        };
    }

    // Layout uses the native HUD canvas, independent of the larger analysis window.
    private TextMeshProUGUI QuickText(RectTransform area, string value, float left, float right,
        Color color, bool numeric = false, float size = 15, bool bold = false)
    {
        var text = FitText(Label(area, value, size, numeric ? TextAlignmentOptions.MidlineRight :
            TextAlignmentOptions.MidlineLeft, color), 11);
        Place(text.rectTransform, new Vector2(left, 0), new Vector2(right, 1));
        text.margin = new Vector4(5, 0, 5, 0);
        if (bold) text.fontStyle = FontStyles.Bold;
        return text;
    }

    private KButton QuickButton(RectTransform area, string name, string text, float left, float right,
        System.Action action, Color? fill = null, float inset = 3)
    {
        var button = MakeButton(area, text, action, 0, fill);
        button.name = name;
        var rect = (RectTransform)button.transform;
        Place(rect, new Vector2(left, 0), new Vector2(right, 1));
        rect.offsetMin = new Vector2(2, inset);
        rect.offsetMax = new Vector2(-2, -inset);
        var label = Caption(button);
        label.fontSizeMax = 15;
        label.fontSizeMin = 11;
        return button;
    }

    private void BuildQuick(RectTransform overlay)
    {
        quickBody = Rect("QuickResources", overlay, Vector2.one, Vector2.one);
        quickBody.pivot = Vector2.one;
        quickBody.gameObject.AddComponent<Image>().color = RowColor;
        var border = quickBody.gameObject.AddComponent<Outline>();
        border.effectDistance = new Vector2(1.4f, -1.4f);
        border.effectColor = new Color(0.09f, 0.085f, 0.12f, 0.95f);
        var header = TopBand("QuickHeader", quickBody, QuickHeader);
        header.gameObject.AddComponent<Image>().color = TitleColor;
        PutIcon(header, null, 21, 8, Assets.GetSprite("OverviewUI_reports_icon"));
        QuickText(header, Tr("收支", "Flow"), 0.055f, 0.18f, HeaderTextColor, size: 16, bold: true);
        quickWorld = QuickButton(header, "QuickWorld", "", 0.18f, 0.44f, OpenWorldMenu, TitleColor);
        quickStamp = QuickText(header, "", 0.44f, 0.82f, HeaderTextColor, true, 13);
        quickStamp.raycastTarget = true;
        quickRefresh = QuickButton(header, "QuickRefresh", Tr("刷新", "Refresh"), 0.82f, 0.935f, PlannerSession.Refresh, ToolbarColor);
        QuickButton(header, "QuickClose", "×", 0.935f, 1, Deactivate, ToolbarColor);

        var search = TopBand("QuickSearch", quickBody, QuickBar, QuickHeader);
        search.gameObject.AddComponent<Image>().color = ToolbarColor;
        var field = Rect("SearchResources", search, Vector2.zero, new Vector2(0.527f, 1));
        field.offsetMin = new Vector2(8, 6);
        field.offsetMax = new Vector2(-1, -6);
        quickSearch = MakeTextInput(field, Tr("搜索全部资源", "Search resources"), 96);
        quickSearch.onValueChanged.AddListener(_ =>
        {
            quickRows.anchoredPosition = Vector2.zero;
            quickExpanded = null;
            mediaReturn = false;
            searchPage = 0;
            RenderQuick();
        });
        clearQuickQuery = QuickButton(search, "ClearQuickQuery", "×", 0.53f, 0.594f, () => quickSearch.text = "", ButtonColor, 5);
        quickPeriod = QuickButton(search, "QuickPeriod", "", 0.60f, 0.8f, () =>
        {
            OpenPopup(quickPeriod, new (string, System.Action, bool)[] {
                (Tr("上周期", "Last cycle"), () => { showAverages = false; RenderQuick(); }, !showAverages),
                (Tr("近 24 周期均值", "24-cycle mean"), () => { showAverages = true; RenderQuick(); }, showAverages)
            });
        }, ButtonColor, 5);
        quickMark = QuickButton(search, "QuickMark", "", 0.80f, 0.99f, MarkStocks, ButtonColor, 5);
        Tip(quickMark, Tr("记下本星库存，改造后刷新对比。结束对比会清除标记。", "Mark this world's stock. Refresh to compare. End clears this mark."));

        adviceBand = TopBand("Advice", quickBody, 0, QuickHeader + QuickBar);
        adviceBand.gameObject.AddComponent<Image>().color = WarningColor;
        var columns = quickColumns = TopBand("QuickColumns", quickBody, QuickColumns, QuickHeader + QuickBar);
        columns.gameObject.AddComponent<Image>().color = GroupGray;
        QuickText(columns, Tr("资源", "Resource"), 0.075f, 0.38f, TextColor, size: 13, bold: true);
        QuickText(columns, Tr("现有数量", "Current"), 0.40f, 0.65f, TextColor, true, 13, true);
        quickDelta = QuickText(columns, "", 0.65f, 0.915f, TextColor, true, 13, true);
        quickRows = MakeScrollArea(quickBody, "QuickList", Vector2.zero, Vector2.one, QuickTop);
        ((RectTransform)quickRows.parent.parent).offsetMin = new Vector2(0, QuickFooter);
        var foot = Rect("QuickFooter", quickBody, Vector2.zero, Vector2.right);
        foot.offsetMax = new Vector2(0, QuickFooter);
        foot.gameObject.AddComponent<Image>().color = ToolbarColor;
        quickManage = QuickButton(foot, "QuickManage", "", 0.01f, 0.36f, OpenPicker, ButtonColor, 5);
        quickArea = QuickButton(foot, "QuickArea", Tr("查区域", "Area"), 0.36f, 0.54f, () => StartSurvey(MapMode.Area), ButtonColor, 5);
        QuickButton(foot, "QuickDiagnosis", Tr("诊断", "Diagnose"), 0.54f, 0.70f, () => OpenOperations(3), ButtonColor, 5);
        quickFull = QuickButton(foot, "QuickFull", Tr("完整分析  ›", "Full analysis  ›"), 0.70f, 0.99f, () =>
        {
            if (quickExpanded is { } key) InspectResource(key, InspectorSection.Overview);
            else
            {
                EnsureLedger();
                tableSearch.SetTextWithoutNotify("");
                compactDetailOpen = false;
                UpdateLedgerPanes();
                NavigateTo(View.Table);
            }
        }, HeaderColor, 5);
    }

    private void SizeQuick()
    {
        var canvas = ((RectTransform)transform).rect.size;
        if (canvas.x <= 0 || canvas.y <= 0) return;
        float scale = Mathf.Min(1.13f, (canvas.x - 24) / 540, (canvas.y - 36) / 350);
        float top = Mathf.Min(110, canvas.y * 0.17f);
        float right = Mathf.Clamp(canvas.x - 540 * scale - 10, 8, 322);
        float maxHeight = (canvas.y - top - Mathf.Min(94, canvas.y * 0.16f)) / scale;
        quickBody.localScale = Vector3.one * scale;
        quickBody.anchoredPosition = new Vector2(-right, -top);
        quickBody.sizeDelta = new Vector2(540, Mathf.Min(maxHeight, QuickTop + adviceHeight + QuickFooter + Mathf.Max(QuickRow, quickContentHeight)));
    }

    private static string Brief(ResourceKey key, double? value, bool signed = false)
    {
        if (value is not double n) return "—";
        if (key.Unit == FlowUnit.Kilograms && Math.Abs(n) >= 1000)
            return FormatNumber(n / 1000, "#,##0.##", signed) + " t";
        return WithUnit(Math.Abs(n) >= 100 ? FormatNumber(n, "#,##0", signed) : TableValue(n, signed), key);
    }

    private void ToggleQuick(ResourceKey key)
    {
        if (quickExpanded is { } old) HighlightQuick(old, false);
        quickExpanded = quickExpanded == key ? null : key;
        UpdateQuickFacts(quickExpanded?.Id == "Oxygen" ? CheckOxygen(false) : null);
    }

    private void TrackQuick(ResourceKey key)
    {
        if (!trackedResources.Add(key)) trackedResources.Remove(key);
        SaveTrackedResources();
        if (!IsTracked(key) && quickSearch.text.Length == 0 && quickExpanded == key) quickExpanded = null;
        Render();
    }

    private void RenderQuick()
    {
        if (view != View.Quick) return;
        bool searching = !string.IsNullOrEmpty(quickSearch.text);
        clearQuickQuery.gameObject.SetActive(searching);
        ((RectTransform)quickSearch.transform).anchorMax = new Vector2(searching ? 0.527f : 0.59f, 1);
        sampledStops = null;
        showsOxygen = false;
        // Keep one generation only. A reused button always refers to the same resource.
        var previous = quickItems;
        quickItems = new(previous.Count);
        liveAmounts.Clear();
        if (quickExtra != null) RemoveChild(quickExtra);
        quickExtra = null;
        quickSlot = PlannerSession.Measurements.CompletedSlots;
        Caption(quickPeriod).text = showAverages ? Tr("24 期均值 ▼", "Mean ▼") : Tr("上周期 ▼", "Last ▼");
        Caption(quickMark).text = HasBaseline ? Tr("结束对比", "End mark") : Tr("记下此刻", "Mark now");
        SelectTab(quickMark, HasBaseline);
        quickDelta.text = Comparing
            ? MarkDuration(StockBaseline.Seconds(PlannerSession.Current) - PlannerSession.Baseline.Start)
            : showAverages ? Tr("平均变化", "Mean change") : Tr("库存变化", "Change");
        Caption(quickManage).text = Tr($"管理追踪  ({trackedResources.Count})", $"Tracking  ({trackedResources.Count})");
        EnableButton(quickManage, world != null);
        EnableButton(quickArea, world != null && CanSurvey);
        Tip(quickArea, quickArea.isInteractable ? null :
            Tr("请先退出当前工具，切回本星。", "Exit the current tool and return to this world."));
        EnableButton(quickMark, world != null);
        quickContentHeight = 0;
        var query = quickSearch.text?.Trim() ?? "";
        if (world == null)
        {
            ShowAdvice(null, true);
            Clear(quickRows, true);
            quickFacts = null;
            quickExtra = AddMessage(quickRows, Tr("等待库存快照", "Awaiting inventory"), SecondaryColor).transform;
            SizeQuick();
            return;
        }
        var matches = query.Length == 0 ? resources.Where(IsTracked).ToArray()
            : world.Search.Find(query).ThenByDescending(IsTracked).ThenBy(UnitName).ToArray();
        if (pageQuery != query) { searchPage = 0; pageQuery = query; }
        paged = query.Length != 0 && matches.Length > SearchPageSize;
        if (paged)
        {
            int count = matches.Length;
            int pages = (count - 1) / SearchPageSize + 1;
            int selectedIndex = quickExpanded is { } current ? Array.IndexOf(matches, current) : -1;
            searchPage = selectedIndex >= 0 ? selectedIndex / SearchPageSize : Math.Min(searchPage, pages - 1);
            matches = matches.Skip(searchPage * SearchPageSize).Take(SearchPageSize).ToArray();
            void Go(int n)
            {
                quickExpanded = null;
                searchPage = n;
                quickRows.anchoredPosition = Vector2.zero;
                RenderQuick();
            }
            var bar = DetailRow(quickRows, "ResultPage", QuickRow, ListSurfaceColor);
            bar.SetAsFirstSibling();
            quickExtra = bar;
            EnableButton(QuickButton(bar, "PreviousPage", Tr("‹ 上一页", "‹ Prev"), 0, 0.22f, () => Go(searchPage - 1), ButtonColor), searchPage > 0);
            QuickText(bar, Tr($"共 {count} 项 · 第 {searchPage+1}/{pages} 页", $"{count} items · {searchPage+1}/{pages}"), 0.28f, 0.77f, TextColor);
            EnableButton(QuickButton(bar, "NextPage", Tr("下一页 ›", "Next ›"), 0.78f, 1, () => Go(searchPage + 1), ButtonColor), searchPage+1 < pages);
        }
        if (matches.Length == 0)
            quickExtra = AddMessage(quickRows, query.Length > 0 ? Tr("没有匹配的资源", "No matches") :
                Tr("搜索资源或打开管理追踪", "Search or choose tracked resources"), SecondaryColor).transform;
        var names = DisambiguatedResourceNames(matches);
        OxygenCheck air = query.Length == 0 || matches.Any(k => k.Id == "Oxygen") ? CheckOxygen(false) : null;
        ShowAdvice(query.Length == 0 ? NextStep(air) : null, true);
        if (air != null)
        {
            showsOxygen = true;
            oxygenAlert = (air.focus, air.hint, air.Urgent);
        }
        for (int i = 0; i < matches.Length; i++)
        {
            var key = matches[i];
            var stock = world.Stocks.Read(key);
            var color = i % 2 == 0 ? RowColor : AlternateRowColor;
            double? delta = StockChange(key);
            bool oxygen = key.Id == "Oxygen";
            var stalled = !oxygen && stock.Now == 0 ? WaitingFor(key) : null;
            bool meal = key == ResourceKey.FoodEnergy && world.Meals.Ready;
            bool urgent = oxygen && air.Urgent || stalled != null || meal && world.Meals.WithoutFood > 0;
            bool caution = !urgent && (meal ? world.Meals.Window is { CheckSoon: true, Cover: < 6 } :
                DecliningCover(key, stock, world.Trend, world).HasValue);
            bool alarm = urgent || caution;
            var shape = new QuickShape(names[key], stock.InCells || stock.Battery ? StockLabel(stock) : null,
                IsTracked(key), urgent, alarm, delta.HasValue);
            if (!previous.TryGetValue(key, out var item) || item.Shape != shape)
                item = CreateQuickItem(key, shape, color);
            else
                previous.Remove(key);

            item.Normal = color;
            quickItems.Add(key, item);
            int index = paged ? i + 1 : i;
            if (item.Row.GetSiblingIndex() != index) item.Row.SetSiblingIndex(index);
            HighlightQuick(key, false);
            item.Amount.text = Brief(key, stock.Now);
            item.Delta.text = delta.HasValue ? Brief(key, delta, true) :
                stock.Now.HasValue ? Tr("待记录", "Pending") : "—";
            item.Delta.color = MeasuredNetColor(delta);
        }
        foreach (var stale in previous.Values) RemoveChild(stale.Row);
        UpdateQuickFacts(air);
        RefreshMarkedAmounts();
    }

    private QuickItem CreateQuickItem(ResourceKey key, QuickShape shape, Color color)
    {
        var line = DetailRow(quickRows, "QuickResource", QuickRow, color);
        var main = MakeNativeButton(line, color, () => ToggleQuick(key), "Inspect_" + key.Id);
        var rect = (RectTransform)main.transform;
        Place(rect, Vector2.zero, new Vector2(0.93f, 1));
        PutIcon(rect, key.Id, 25, 21);
        var arrow = QuickText(rect, "›", 0, 0.044f, SecondaryColor, size: 18);
        if (shape.Alarm)
        {
            var badge = Rect("Alert", rect, new Vector2(0.38f, 0), new Vector2(0.43f, 1));
            PutIcon(badge, null, 20, 0, Assets.GetSprite("iconWarning"));
            var marker = badge.Find("GameIcon")?.GetComponent<Image>();
            if (marker != null) marker.color = shape.Urgent ? new Color(0.875f, 0.35f, 0.06f) : new Color(0.83f, 0.62f, 0.05f);
        }
        var name = QuickText(rect, shape.Name, 0.096f, shape.Alarm ? 0.38f : 0.435f, TextColor, size: 16, bold: true);
        if (shape.Scope != null)
        {
            name.rectTransform.anchorMin = new Vector2(0.096f, 0.37f);
            var scope = QuickText(rect, shape.Scope, 0.096f, 0.38f, SecondaryColor, size: 12);
            scope.rectTransform.anchorMax = new Vector2(0.38f, 0.43f);
        }
        var amountLabel = QuickText(rect, "", 0.428f, 0.705f, TextColor, true, 16, true);
        var changeLabel = QuickText(rect, "", 0.71f, 0.993f, TextColor, true, 15, shape.HasDelta);
        Tip(name, shape.Name, name);
        name.raycastTarget = true;
        bool pinned = shape.Pinned;
        var pin = MakeNativeButton(line, color, () => TrackQuick(key), "Track_" + key.Id);
        var iconArea = (RectTransform)pin.transform;
        Place(iconArea, new Vector2(0.93f, 0), Vector2.one);
        if (pinned)
        {
            PutIcon(iconArea, null, 19, 8, Assets.GetSprite("icon_star"));
            var star = iconArea.Find("GameIcon")?.GetComponent<Image>();
            if (star != null) star.color = HeaderColor;
        }
        else
        {
            var outline = Label(iconArea, "☆", 21, TextAlignmentOptions.Center, SecondaryColor);
            outline.fontStyle = FontStyles.Bold;
        }
        Tip(pin, pinned ? Tr("取消追踪", "Untrack") : Tr("加入追踪", "Track"), beside: true);
        return new QuickItem(line, main, pin, arrow, color, amountLabel, changeLabel, shape);
    }

    private static string MarkDuration(double elapsed) =>
        Tr($"对比 {elapsed:0.#} 秒", $"Δ {elapsed:0.#}s");

    private void RefreshMarkedAmounts()
    {
        if (!Comparing || world == null || PlannerSession.Current == null || quickItems.Count == 0 ||
            Meter.Now - StockBaseline.Seconds(PlannerSession.Current) < CycleMeasurements.SampleSpacing) return;
        quickDelta.text = Tr("待刷新", "Refresh Δ");
        var container = ClusterManager.Instance.WorldContainers.FirstOrDefault(w => w != null && w.id == worldId);
        var values = GameRecipes.ReadPinnedStock(container, quickItems.Keys);
        if (values == null) return;
        double elapsed = Meter.Now - PlannerSession.Baseline.Start;
        quickDelta.text = MarkDuration(elapsed);
        quickStamp.text = Tr($"库存 · {GameClock.Instance.GetCycle()+1} 期 {GameClock.Instance.GetTimeSinceStartOfCycle():0} 秒",
            $"Stock {GameClock.Instance.GetCycle()+1} · {GameClock.Instance.GetTimeSinceStartOfCycle():0}s");
        foreach (var (key, item) in quickItems)
        {
            double? now = values[key], delta = PlannerSession.Baseline.Change(worldId, key, now);
            item.Amount.text = Brief(key, now);
            item.Delta.text = Brief(key, delta, true);
            item.Delta.color = MeasuredNetColor(delta);
            liveAmounts[key] = now;
        }
    }

    private void HighlightQuick(ResourceKey key, bool expanded)
    {
        if (!quickItems.TryGetValue(key, out var item)) return;
        var color = expanded ? SelectedColor : item.Normal;
        item.Row.GetComponent<Image>().color = item.Main.bgImage.color = item.Star.bgImage.color = color;
        item.Arrow.text = expanded ? "▼" : "›";
        item.Arrow.fontSize = item.Arrow.fontSizeMax = expanded ? 12 : 18;
    }

    // Keep the result list and pointer targets intact when only the details change.
    private void UpdateQuickFacts(OxygenCheck air)
    {
        if (quickFacts != null)
        {
            Clear(quickFacts);
            quickFacts.SetAsLastSibling();
            quickFacts.gameObject.SetActive(false);
        }
        float expandedAt = -1, expandedEnd = 0;
        quickContentHeight = (quickItems.Count + (paged ? 1 : 0)) * QuickRow;
        if (quickExpanded is { } key && quickItems.TryGetValue(key, out var item))
        {
            HighlightQuick(key, true);
            if (quickFacts == null)
            {
                quickFacts = Rect("QuickFacts", quickRows, Vector2.zero, Vector2.one);
                var layout = quickFacts.gameObject.AddComponent<VerticalLayoutGroup>();
                layout.childForceExpandHeight = false;
                layout.childControlHeight = layout.childControlWidth = true;
            }
            int index = item.Row.GetSiblingIndex();
            quickFacts.SetSiblingIndex(index + 1);
            quickFacts.gameObject.SetActive(true);
            expandedAt = index * QuickRow;
            float rowsHeight = quickContentHeight;
            ShowQuickFacts(key, key.Id == "Oxygen" ? air : null);
            expandedEnd = expandedAt + QuickRow + quickContentHeight - rowsHeight;
        }
        SizeQuick();
        var list = quickRows.GetComponentInParent<KScrollRect>();
        list.StopMovement();
        var scroll = quickRows.anchoredPosition;
        float height = quickBody.rect.height - QuickTop - adviceHeight - QuickFooter;
        if (expandedAt >= 0 && scroll.y <= expandedAt && expandedEnd > scroll.y + height)
            scroll.y = Mathf.Min(expandedAt, expandedEnd - height);
        scroll.y = Mathf.Clamp(scroll.y, 0, Mathf.Max(0, quickContentHeight - height));
        quickRows.anchoredPosition = scroll;
    }

    private string ExactStock(ResourceKey key, double? amount) =>
        GameText.Label(key.Id) + " · " + StockLabel(world.Stocks.Read(key)) + "  " +
        WithUnit(amount.HasValue ? Number(amount.Value) : "—", key);

    private void ShowQuickFacts(ResourceKey key, OxygenCheck air)
    {
        const float factHeight = 31;
        RectTransform Line()
        {
            quickContentHeight += factHeight;
            var line = DetailRow(quickFacts, "QuickFact", factHeight, ListSurfaceColor);
            var rule = Rect("Accent", line, Vector2.zero, Vector2.up);
            rule.sizeDelta = new Vector2(4, 0);
            SetInspectorImage(rule, HeaderColor);
            return line;
        }

        var stock = world.Stocks.Read(key);
        var trend = world.Trend(key);
        if (air?.focus != null)
        {
            if (adviceStamp?.Site != air.focus || savedView?.HideAdvice == true || Deferred || !string.IsNullOrWhiteSpace(quickSearch.text))
            {
                LocateAction(quickFacts, air, QuickRow);
                quickContentHeight += QuickRow;
            }
        }
        else if (WaitingFor(key) is { } stalled)
        {
            var row = Line();
            QuickButton(row, "CheckFeed", Tr("查待料设备 · ", "Check inputs · ") + SiteName(stalled) + "  ›", 0.043f, 0.977f,
                () => { if (stalled != null) LocateEntity(stalled.gameObject); }, HeaderColor);
        }
        if (key == ResourceKey.FoodEnergy && world.Meals.Ready)
        {
            var balance = Line();
            var meals = world.Meals;
            QuickText(balance, MealSpan(meals), 0.046f, 0.70f, MealColor(meals), size: 14, bold: true);
            QuickButton(balance, "MealDetails", Tr("查看口粮", "Meals"), 0.70f, 0.98f, () => OpenOperations(3, meals: true));
            if (meals.WithoutFood > 0)
                QuickText(Line(), Tr("先查进食许可与可用食物。", "Check diets and available food."), 0.046f, 0.98f, FeedColor, size: 14);
            else if (meals.Window is { Next: not null, CheckSoon: true } timing)
                QuickText(Line(), timing.Timing(), 0.046f, 0.98f, FeedColor, size: 14);
            else if (meals.Cover < 10)
                QuickText(Line(), HarvestNote(meals), 0.046f, 0.98f, TextColor, size: 14);
        }
        else if (DecliningCover(key, stock, world.Trend, world) is double days)
            QuickText(Line(), Tr($"按近期降速约剩 {SupplyWindow.Time(days)} 期，查用料设备和补给。",
                $"~{SupplyWindow.Time(days)} cycles at recent decline. Check inputs."), 0.046f, 0.98f, FeedColor, size: 14);
        if (MaterialWindow(key, stock, trend) is { } supply && (supply.CheckSoon || trend.NeedsAttention))
        {
            var evidence = Line();
            QuickText(evidence, supply.Timing() + "  ›", 0.046f, 0.98f, supply.CheckSoon ? FeedColor : SecondaryColor, size: 14);
            MakeNativeButton(evidence, Color.clear, () => Explain(GameText.Label(key.Id), SupplyBasis(supply)), "SupplyTiming");
        }
        var mode = ResourceOverlay(key);
        int devices = world.Equipment.Related(key).Count();
        if (mode.HasValue || devices > 0)
        {
            var mapRow = Line();
            QuickText(mapRow, mode switch
            {
                MapMode.Farm => Tr("检查作物生长", "Check crops"),
                MapMode.Air => Tr("检查生活区空气", "Check living areas"),
                MapMode.Pipes or MapMode.Gas => Tr("检查输送管线", "Trace supply"),
                MapMode.Power => Tr("检查电路", "Check circuits"),
                _ => Tr("哪些设备产出或使用它？", "Which machines make or use it?")
            }, 0.046f, devices > 0 && mode.HasValue ? 0.375f : 0.61f, TextColor, size: 14);
            if (mode is MapMode overlay)
                OfferMap(QuickButton(mapRow, "QuickMap", MapLabel(overlay), devices > 0 ? 0.38f : 0.62f,
                    devices > 0 ? 0.67f : 0.98f, () => StartSurvey(overlay)));
            if (devices > 0)
                OfferMap(QuickButton(mapRow, "FindMachines", Tr($"查设备 · {devices} 台", $"Machines ({devices})"),
                    0.67f, 0.98f, () => StartSurvey(MapMode.Devices, resource: key)));
        }
        if (Comparing)
            QuickText(Line(), Tr("仅库存自动更新。设备与配方变化请点刷新。", "Live stock only. Refresh to update devices."), 0.046f, 0.98f, SecondaryColor, size: 14);
        else if (stock.Now.HasValue && !StockChange(key).HasValue)
            QuickText(Line(), Tr("待记录 · 需要两个相邻周期起点的库存。", "Pending · needs two consecutive cycle starts."), 0.046f, 0.98f, SecondaryColor, size: 14);
        else if (showAverages)
            QuickText(Line(), Tr($"平均变化取连续 {stock.Cycles} 期", $"Stock changes over {stock.Cycles} cycles"), 0.046f, 0.98f, SecondaryColor, size: 14);
        var actual = world.Records.Reading(key);
        double? net = DisplayedActualNet(key);
        string caption = showAverages ? Tr("平均产耗净额", "Mean net") : Tr("上期产耗净额", "Last cycle net");
        if (!showAverages && world.Records.ActualCycle is { } cycle && (world.Records.Evidence(key, cycle.Cycle).HasOlderScope ||
            !cycle.HasCurrentScope))
            caption += Tr(" · 旧记录", " · legacy");
        var netRow = Line();
        QuickText(netRow, caption, 0.046f, 0.54f, SecondaryColor);
        var netLabel = QuickText(netRow, net.HasValue ? Brief(key, net, true) :
            !showAverages && (actual.Produced.Partial || actual.Consumed.Partial) ? Tr("部分记录", "Partial") : Tr("记录不全", "Incomplete"),
            0.54f, 0.976f, MeasuredNetColor(net), true, 16, true);
        MakeNativeButton(netRow, Color.clear, () =>
        {
            string amount = ExactStock(key, liveAmounts.TryGetValue(key, out var now) ? now : stock.Now);
            string flows = showAverages ? AverageSummary(key) : DirectionalText(
                WithUnit(ActualCell(actual.Produced), key), WithUnit(ActualCell(actual.Consumed), key));
            string history = trend.State == TrendState.Unknown ? "" : "\n\n" + trend.Label + "\n" + TrendNote(key, trend);
            Explain(caption, amount + "\n" + flows + history);
        }, "ExplainNet");
        netLabel.text += "  ›";
        if (trend.State != TrendState.Unknown)
        {
            var line = Line();
            QuickText(line, trend.Label, 0.046f, 0.40f, trend.NeedsAttention ? FeedColor : SecondaryColor, bold: true);
            QuickText(line, TrendAmount(key, trend), 0.40f, 0.976f, TextColor, true);
        }
        if (air?.focus == null && WaitingFor(key) == null && MainFlow(key, false) is { } used)
        {
            var line = Line();
            QuickText(line, Tr("上期主要用途  ", "Last use  ") + used.Name, 0.046f, 0.63f, TextColor);
            QuickText(line, Brief(key, used.Amount), 0.63f, 0.976f, SecondaryColor, true);
        }
        var actions = Line();
        QuickButton(actions, "QuickSources", Tr("来源与用途  ›", "Sources  ›"), 0.043f, 0.36f,
            () => InspectResource(key, InspectorSection.Sources));
        QuickButton(actions, "QuickHistory", Tr("收支明细  ›", "History  ›"), 0.36f, 0.68f,
            () => InspectResource(key, InspectorSection.Measurements));
        QuickButton(actions, "QuickPlan", air != null ? Tr("供氧诊断  ›", "Oxygen  ›") : Tr("生产计划  ›", "Plan  ›"), 0.68f, 0.977f,
            () => { if (air != null) OpenOperations(0); else { world.IncludeTrackedResource(key); OpenPlan(key); } });
    }

    private KButton LocateAction(RectTransform parent, OxygenCheck check, float height = 0)
    {
        var b = check.focus;
        var id = b.PrefabID().ToString();
        string scope = check.live.Contains(b) ? Tr("当前", "Now") :
            Tr($"连续 {check.hits} 次", $"Last {check.hits}");
        if (check.day != GameClock.Instance.GetCycle()) scope = Tr($"上期 {check.hits}/{check.total} 次", $"Last {check.hits}/{check.total}");
        var line = DetailRow(parent, "DeviceWarning", height > 0 ? height : ButtonHeight + 7, WarningColor);
        PutIcon(line, id, height > 0 ? 26 : ButtonHeight, height > 0 ? 18 : 5);
        QuickText(line, PrefabName(b.PrefabID()) + " · " + check.hint, 0.094f, 0.49f, FeedColor, size: height > 0 ? 15 : BodyTextSize, bold: true);
        QuickText(line, scope, 0.49f, 0.753f, SecondaryColor, true, height > 0 ? 13 : BodyTextSize - 1);
        var locate = QuickButton(line, "QuickLocate", Tr("定位  ›", "Locate  ›"), 0.765f, 0.982f, () =>
        {
            if (b != null) LocateEntity(b.gameObject);
            else PlannerSession.Refresh();
        }, HeaderColor);
        Tip(locate, SiteName(b) + (check.overlap > 0 ?
            Tr($"\n下游电解器同时缺水 {check.overlap} 次", $"\nDownstream dry in {check.overlap} samples") : ""));
        return locate;
    }

    private void RefreshQuick()
    {
        if (world == null || Time.unscaledTime < nextCheck ||
            quickSlot == PlannerSession.Measurements.CompletedSlots || UnityEngine.EventSystems.EventSystem.current?.currentInputModule?.input?.GetMouseButton(0) == true) return;
        nextCheck = Time.unscaledTime + 1;
        RefreshMarkedAmounts();
        var previousStops = sampledStops;
        sampledStops = null;
        quickSlot = PlannerSession.Measurements.CompletedSlots;
        if (previousStops != null && !previousStops.Where(g => g.Material.HasValue).Select(g => (g.Material, g.Sites[0]))
            .SequenceEqual(CurrentStops.Where(g => g.Material.HasValue).Select(g => (g.Material, g.Sites[0]))))
        {
            RenderQuick();
            return;
        }
        if (showsOxygen)
        {
            var check = CheckOxygen(false);
            if (oxygenAlert.Device != check.focus || oxygenAlert.Hint != check.hint || oxygenAlert.Urgent != check.Urgent) RenderQuick();
            else if (ShowAdvice(string.IsNullOrWhiteSpace(quickSearch.text) ? NextStep(check) : null, false) ||
                quickExpanded?.Id == "Oxygen") UpdateQuickFacts(check);
        }
    }
}
