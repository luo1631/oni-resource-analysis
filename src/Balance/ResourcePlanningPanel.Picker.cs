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
    private const string TrackedPreference = "OniResourceBalance.TrackedResources";
    private readonly HashSet<ResourceKey> trackedResources = new();
    private readonly HashSet<ResourceKey> pendingResources = new();
    private int trackedWorld = int.MinValue;
    private ResourceKey[] visibleChoices = Array.Empty<ResourceKey>();
    private View beforePicker;
    private bool onlyChecked;
    private int choicePage;
    private RectTransform pickerView;
    private RectTransform pickerList;
    private KInputTextField pickerSearch;
    private KButton pickerButton;
    private TextMeshProUGUI pickerButtonLabel;
    private TextMeshProUGUI pickerStatus;
    private TextMeshProUGUI onlyCheckedLabel;
    private KButton checkResultsButton;
    private KButton clearChoicesButton;

    private void LoadTrackedResources()
    {
        trackedWorld = worldId;
        trackedResources.Clear();
        string saved = savedView?.TrackedByWorld?.GetValueOrDefault(worldId);
        if (saved == null && KPlayerPrefs.HasKey(TrackedPreference))
            saved = KPlayerPrefs.GetString(TrackedPreference, "");
        if (saved != null)
        {
            foreach (string entry in saved.Split('\n'))
                if (ReadTrackedResource(entry) is { } key)
                    trackedResources.Add(key);
        }
        else
            trackedResources.UnionWith(ResourceKey.Defaults.Append(ResourceKey.FoodEnergy));
    }

    private static string TrackId(ResourceKey key) => (int)key.Unit + ":" + key.Id;

    private bool IsTracked(ResourceKey key) => trackedResources.Contains(key);

    private void SaveTrackedResources()
    {
        if (savedView == null) return;
        savedView.TrackedByWorld ??= new();
        savedView.TrackedByWorld[trackedWorld] = string.Join("\n",
            trackedResources.Select(TrackId).OrderBy(id => id, StringComparer.Ordinal));
    }

    private void BuildPicker(RectTransform parent)
    {
        pickerView = Rect("ResourcePicker", parent, Vector2.zero, Vector2.one);
        pickerView.gameObject.SetActive(false);
        var search = TopBand("Search", pickerView, ColumnHeight, right: 0.74f);
        pickerSearch = MakeTextInput(search, Tr("搜索资源或来源", "Search resources or sources"), 96);
        pickerSearch.onValueChanged.AddListener(_ => RenderPicker());
        var filter = TopBand("ChoiceFilter", pickerView, ColumnHeight, left: 0.75f);
        var only = MakeButton(filter, "", () =>
        {
            onlyChecked = !onlyChecked;
            RenderPicker();
        }, 0);
        onlyCheckedLabel = only.GetComponentInChildren<TextMeshProUGUI>(true);
        var footer = Rect("ChoiceActions", pickerView, Vector2.zero, Vector2.right);
        footer.offsetMax = new Vector2(0, ToolbarHeight);
        ConfigureControls(footer);
        pickerStatus = FitText(Label(footer, "", BodyTextSize - 1, color: SecondaryColor), MinimumTextSize);
        FlexibleLabel(pickerStatus.rectTransform);
        checkResultsButton = MakeButton(footer, Tr("全选", "Select all"), () =>
        {
            pendingResources.UnionWith(visibleChoices);
            RenderPicker(preservePosition: true);
        }, 88);
        Tip(checkResultsButton, Tr(
            "勾选匹配的全部资源，包含其他页。", "Select all matching results across pages."));
        clearChoicesButton = MakeButton(footer, Tr("清空本星", "Clear world"), () =>
        {
            pendingResources.Clear();
            RenderPicker(preservePosition: true);
        }, 116);
        MakeButton(footer, Tr("取消", "Cancel"), () => FinishPicker(apply: false), 62).name = "CancelTracking";
        MakeButton(footer, Tr("应用", "Apply"), () => FinishPicker(apply: true), 70, HeaderColor).name = "ApplyTracking";
        pickerList = MakeScrollArea(pickerView, "Choices", Vector2.zero, Vector2.one, ColumnHeight + 3);
        ((RectTransform)pickerList.parent.parent).offsetMin = new Vector2(0, ToolbarHeight + 2);
    }

    private KInputTextField MakeTextInput(RectTransform area, string hint, int characterLimit)
    {
        var background = area.gameObject.AddComponent<Image>();
        background.color = RowColor;
        var input = area.gameObject.AddComponent<KInputTextField>();
        input.targetGraphic = background;
        var viewport = Rect("TextArea", area, Vector2.zero, Vector2.one);
        viewport.offsetMin = new Vector2(8, 0);
        viewport.offsetMax = new Vector2(-8, 0);
        viewport.gameObject.AddComponent<RectMask2D>();
        input.textViewport = viewport;
        input.textComponent = Label(viewport, "", BodyTextSize);
        input.placeholder = Label(viewport, hint, BodyTextSize, color: SecondaryColor);
        input.characterLimit = characterLimit;
        var border = area.gameObject.AddComponent<Outline>();
        border.effectDistance = new Vector2(1, -1);
        border.effectColor = InputBorder;
        input.onSelect.AddListener(_ => { if (border.effectColor != DeficitColor) border.effectColor = HeaderColor; });
        input.onDeselect.AddListener(_ => { if (border.effectColor != DeficitColor) border.effectColor = InputBorder; });
        return input;
    }


    private void OpenPicker()
    {
        if (view == View.Picker)
            return;

        beforePicker = view;
        pendingResources.Clear();
        pendingResources.UnionWith(trackedResources);
        onlyChecked = false;
        SetView(View.Picker);
        pickerSearch.SetTextWithoutNotify(beforePicker == View.Quick ? quickSearch.text : "");
        RenderPicker();
    }

    private void FinishPicker(bool apply, View? destination = null)
    {
        if (apply && !trackedResources.SetEquals(pendingResources))
        {
            trackedResources.Clear();
            trackedResources.UnionWith(pendingResources);
            SaveTrackedResources();
        }
        Render(destination ?? beforePicker);
    }

    private void RenderPicker(bool preservePosition = false)
    {
        Clear(pickerList, preservePosition);
        string query = pickerSearch.text?.Trim() ?? "";
        visibleChoices = PickerChoices(query).Where(key => !onlyChecked || pendingResources.Contains(key)).ToArray();
        var names = DisambiguatedResourceNames(visibleChoices);
        int start = 0, end = visibleChoices.Length;
        if (!preservePosition) choicePage = 0;
        if (query.Length != 0 && end > SearchPageSize)
        {
            int pages = (end - 1) / SearchPageSize + 1;
            choicePage = Math.Min(choicePage, pages - 1);
            start = choicePage * SearchPageSize;
            end = Math.Min(end, start + SearchPageSize);
            void Turn(int offset)
            {
                choicePage += offset;
                pickerList.anchoredPosition = Vector2.zero;
                RenderPicker(preservePosition: true);
            }
            var bar = DetailRow(pickerList, "ChoicePage", QuickRow, ListSurfaceColor);
            EnableButton(QuickButton(bar, "PreviousPage", Tr("‹ 上一页", "‹ Prev"), 0, .25f, () => Turn(-1), ButtonColor), choicePage > 0);
            QuickText(bar, Tr($"第 {choicePage+1}/{pages} 页 · 全选含所有页", $"{choicePage+1}/{pages} · Select all includes all pages"), .3f,.72f, TextColor);
            EnableButton(QuickButton(bar, "NextPage", Tr("下一页 ›", "Next ›"), .75f,1, () => Turn(1),ButtonColor), choicePage + 1 < pages);
        }
        for (int index = start; index < end; index++)
        {
            ResourceKey key = visibleChoices[index];
            bool even = index % 2 == 0;
            Color Stripe() => even ? RowColor : AlternateRowColor;
            bool wasChecked = pendingResources.Contains(key);
            KButton choice = null;
            GameObject mark = null;
            choice = MakeButton(pickerList, null, () =>
            {
                bool tracked = pendingResources.Add(key);
                if (!tracked)
                    pendingResources.Remove(key);
                if (onlyChecked)
                {
                    RenderPicker(preservePosition: true);
                    return;
                }
                mark.SetActive(tracked);
                choice.bgImage.color = tracked ? SelectedColor : Stripe();
                UpdatePickerStatus();
            }, 0, wasChecked ? SelectedColor : Stripe());
            var rect = (RectTransform)choice.transform;
            mark = AddCheckMark(rect);
            mark.SetActive(wasChecked);
            var nameCell = Rect("Name", rect, Vector2.zero, Vector2.one);
            nameCell.offsetMin = new Vector2(compactUi ? 15 : 24, 0);
            string name = names[key] + " (" + UnitSymbol(key.Unit) + ")";
            FitText(Label(WithIcon(nameCell, key.Id, compactUi ? 12 : 18), name, BodyTextSize), MinimumTextSize);
        }
        if (visibleChoices.Length == 0)
            AddMessage(pickerList, Tr("没有匹配的资源。", "No matching resources."), SecondaryColor);
        UpdatePickerStatus();
    }

    private IEnumerable<ResourceKey> PickerChoices(string query)
    {
        if (world == null) return Array.Empty<ResourceKey>();
        if (query.Length > 0)
            return world.Search.Find(query).ThenBy(ResourceSearch.ResourceOrder).ThenBy(UnitName);
        if (pendingResources.All(world.Resources.ContainsKey)) return resources;
        return resources.Concat(pendingResources.Where(key => !world.Resources.ContainsKey(key) &&
            PlannerSession.Catalog.Names.ContainsKey(key))).OrderBy(ResourceSearch.ResourceOrder).ThenBy(UnitName);
    }

    private void UpdatePickerStatus()
    {
        int checkedCount = pendingResources.Count;
        pickerStatus.text = Tr($"已选 {checkedCount} · 显示 {visibleChoices.Length}", $"{checkedCount} checked · {visibleChoices.Length} shown") +
            (pendingResources.SetEquals(trackedResources) ? "" : Tr(" · 切页前请应用", " · Apply before switching tabs"));
        onlyCheckedLabel.text = onlyChecked ? Tr("显示全部", "Show all") : Tr("仅已选", "Checked only");
        EnableButton(checkResultsButton, visibleChoices.Any(key => !pendingResources.Contains(key)));
        EnableButton(clearChoicesButton, pendingResources.Count > 0);
    }

    private static Dictionary<ResourceKey, string> DisambiguatedResourceNames(IEnumerable<ResourceKey> keys)
    {
        var names = keys.ToDictionary(key => key, key => GameText.Label(key.Id));
        var collisions = names.ToArray().GroupBy(pair => (pair.Value, pair.Key.Unit))
            .Where(group => group.Count() > 1);
        foreach (var group in collisions)
            foreach (var pair in group)
                names[pair.Key] = pair.Value + " · " + pair.Key.Id;
        return names;
    }

    private void IncludeTrackedCatalogResources()
    {
        if (world == null)
            return;
        foreach (var key in trackedResources)
        {
            if (!world.Resources.ContainsKey(key) && GameRecipes.IsNativeResource(key))
                world.IncludeTrackedResource(key);
        }
    }

    private static ResourceKey? ReadTrackedResource(string entry)
    {
        int separator = entry.IndexOf(':');
        if (separator <= 0 || separator == entry.Length - 1 || !int.TryParse(entry.Substring(0, separator), out int unit) ||
            !Enum.IsDefined(typeof(FlowUnit), unit))
            return null;
        return GameRecipes.CanonicalResource(new ResourceKey(entry.Substring(separator + 1), (FlowUnit)unit));
    }

    private GameObject AddCheckMark(RectTransform row)
    {
        var box = Rect("Checkbox", row, new Vector2(0, 0.5f), new Vector2(0, 0.5f));
        box.sizeDelta = Vector2.one * (compactUi ? 10 : 16);
        box.anchoredPosition = new Vector2(compactUi ? 9 : 16, 0);
        var outline = box.gameObject.AddComponent<Image>();
        outline.color = SecondaryColor;
        outline.raycastTarget = false;
        var inner = Rect("Interior", box, Vector2.zero, Vector2.one);
        inner.offsetMin = Vector2.one;
        inner.offsetMax = -Vector2.one;
        var white = inner.gameObject.AddComponent<Image>();
        white.color = RowColor;
        white.raycastTarget = false;
        var mark = Rect("Checked", inner, Vector2.zero, Vector2.one);
        var fill = mark.gameObject.AddComponent<Image>();
        fill.color = PrimaryColor;
        fill.raycastTarget = false;
        AddTickStroke(mark, new Vector2(-2.6f, -1.4f), 4.3f, -45);
        AddTickStroke(mark, new Vector2(1.3f, 0.1f), 7.2f, 45);
        return mark.gameObject;
    }

    private void AddTickStroke(RectTransform parent, Vector2 position, float width, float angle)
    {
        var center = new Vector2(0.5f, 0.5f);
        var stroke = Rect("Tick", parent, center, center);
        float scale = compactUi ? 0.58f : 1;
        stroke.sizeDelta = new Vector2(width, 1.7f) * scale;
        stroke.anchoredPosition = position * scale;
        stroke.localEulerAngles = new Vector3(0, 0, angle);
        var image = stroke.gameObject.AddComponent<Image>();
        image.color = HeaderTextColor;
        image.raycastTarget = false;
    }
}
