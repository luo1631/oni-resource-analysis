using System;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private TextMeshProUGUI AddMessage(RectTransform parent, string text, Color? color = null, string icon = null)
    {
        var message = Label(parent, text, BodyTextSize, TextAlignmentOptions.MidlineLeft, color);
        message.textWrappingMode = TextWrappingModes.Normal;
        message.lineSpacing = 1;
        bool hasIcon = PutIcon(message.rectTransform, icon, compactUi ? 14 : 18, 5);
        message.margin = new Vector4(hasIcon ? (compactUi ? 24 : 28) : 5, 2, 5, 2);
        message.gameObject.AddComponent<LayoutElement>().minHeight = ButtonHeight + 3 +
            BodyTextSize * text.Count(character => character == '\n');
        return message;
    }

    private KButton MakeButton(Transform parent, string text, System.Action click, float width, Color? color = null)
    {
        var fill = color ?? ButtonColor;
        bool primary = fill == HeaderColor || fill == FeedColor;
        if (primary) fill = PrimaryColor;
        var button = MakeNativeButton(parent, fill, click, "Button");
        var rect = (RectTransform)button.transform;
        var layout = rect.gameObject.AddComponent<LayoutElement>();
        layout.minHeight = ButtonHeight;
        layout.preferredHeight = ButtonHeight;
        if (width > 0)
            layout.preferredWidth = width * (compactUi ? 0.58f : 0.94f);
        if (fill == ButtonColor && text != null)
        {
            var edge = Rect("ButtonRule", rect, Vector2.zero, Vector2.right);
            edge.sizeDelta = new Vector2(0, 1);
            SetInspectorImage(edge, EdgeColor);
        }
        if (text != null)
        {
            var caption = FitText(Label(rect, text, BodyTextSize, TextAlignmentOptions.Center,
                primary || fill == ToolbarColor || fill == TitleColor ? HeaderTextColor : TextColor), compactUi ? 10 : MinimumTextSize);
            if (primary) caption.fontStyle = FontStyles.Bold;
            caption.margin = new Vector4(2, 0, 2, 0);
        }
        return button;
    }

    private static void ConfigureControls(RectTransform parent, int padding = 2)
    {
        var layout = parent.gameObject.AddComponent<HorizontalLayoutGroup>();
        layout.padding = new RectOffset(padding, padding, 0, 0);
        layout.spacing = 3;
        layout.childAlignment = TextAnchor.MiddleLeft;
        layout.childControlWidth = true;
        layout.childControlHeight = true;
        layout.childForceExpandWidth = false;
        layout.childForceExpandHeight = false;
    }

    private void FlexibleLabel(RectTransform label)
    {
        var layout = label.gameObject.AddComponent<LayoutElement>();
        layout.minWidth = 0;
        layout.flexibleWidth = 1;
        layout.preferredHeight = ButtonHeight;
    }

    private static KButton MakeNativeButton(Transform parent, Color background, System.Action click, string name)
    {
        var root = Rect(name, parent, Vector2.zero, Vector2.one).gameObject;
        root.SetActive(false);
        var image = root.AddComponent<KImage>();
        image.color = background;
        image.raycastTarget = true;
        var button = root.AddComponent<KButton>();
        button.bgImage = image;
        button.additionalKImages = Array.Empty<KImage>();
        // Native pointer handlers require a sound player even for silent buttons.
        button.soundPlayer = new ButtonSoundPlayer { Enabled = false };
        button.onClick += click;
        if (name != "Popup" && name != "DismissBackdrop")
            root.AddComponent<PointerFeedback>();
        root.SetActive(true);
        return button;
    }

    private TextMeshProUGUI Label(Transform parent, string value, float size,
        TextAlignmentOptions align = TextAlignmentOptions.MidlineLeft, Color? color = null) =>
        CreateLabel(parent, value, size, align, color ?? TextColor, font);

    private static TextMeshProUGUI CreateLabel(Transform parent, string value, float size, TextAlignmentOptions align,
        Color color, TMP_FontAsset font)
    {
        var rect = Rect("Text", parent, Vector2.zero, Vector2.one);
        var label = rect.gameObject.AddComponent<TextMeshProUGUI>();
        if (font != null)
            label.font = font;
        label.fontSize = size;
        label.alignment = align;
        label.textWrappingMode = TextWrappingModes.NoWrap;
        label.overflowMode = TextOverflowModes.Ellipsis;
        label.color = color;
        label.richText = false;
        label.raycastTarget = false;
        label.text = value;
        return label;
    }

    private static TextMeshProUGUI FitText(TextMeshProUGUI label, float minSize = 11)
    {
        label.fontSizeMin = minSize;
        label.fontSizeMax = label.fontSize;
        label.enableAutoSizing = true;
        return label;
    }

    private RectTransform WithIcon(RectTransform row, string id, float size, Sprite native = null)
    {
        var labels = Rect("Labels", row, Vector2.zero, Vector2.one);
        bool hasIcon = PutIcon(row, id, size, 7, native);
        labels.offsetMin = new Vector2(hasIcon ? size + 13 : 8, 0);
        labels.offsetMax = new Vector2(-4, 0);
        return labels;
    }

    private bool PutIcon(RectTransform row, string id, float size, float inset, Sprite native = null)
    {
        if (string.IsNullOrEmpty(id) && native == null)
            return false;
        (Sprite Sprite, Color Tint) visual = (native, Color.white);
        if (native == null && !icons.TryGetValue(id, out visual))
        {
            visual = FindIcon(id);
            icons.Add(id, visual);
        }

        var icon = Rect("GameIcon", row, new Vector2(0, 0.5f), new Vector2(0, 0.5f));
        icon.pivot = new Vector2(0, 0.5f);
        icon.anchoredPosition = new Vector2(inset, 0);
        icon.sizeDelta = new Vector2(size, size);
        if (visual.Sprite != null)
        {
            // Several native sprites (including meals) are black silhouettes.
            // Keep the texture untinted and put the contrast behind it.
            if (native == null)
            {
                var plate = Rect("IconPlate", row, icon.anchorMin, icon.anchorMax);
                plate.pivot = icon.pivot;
                plate.anchoredPosition = icon.anchoredPosition - Vector2.right;
                plate.sizeDelta = icon.sizeDelta + Vector2.one * 2;
                plate.SetSiblingIndex(icon.GetSiblingIndex());
                SetInspectorImage(plate, Rgb(0xcbd1df));
                plate.GetComponent<Image>().enabled = dark;
            }
            var picture = icon.gameObject.AddComponent<Image>();
            picture.sprite = visual.Sprite;
            picture.color = visual.Tint;
            picture.preserveAspect = true;
            picture.raycastTarget = false;
        }
        else
        {
            var marker = Rect("FallbackIcon", icon, Vector2.one * 0.5f, Vector2.one * 0.5f);
            marker.sizeDelta = Vector2.one * (size * 0.49f);
            marker.localRotation = Quaternion.Euler(0, 0, 45);
            SetInspectorImage(marker, visual.Tint);
        }
        return true;
    }

    private static (Sprite Sprite, Color Tint) FindIcon(string id)
    {
        try
        {
            if (id == ResourceKey.Electricity.Id)
                return (Assets.GetSprite("overlay_power"), Color.white);
            if (id == ResourceKey.GearOil.Id)
                return (Assets.GetSprite("overlay_liquid"), UtilitySectionColor);
            Sprite unknown = Assets.GetSprite(Def.DEFAULT_SPRITE);
            var building = Assets.GetBuildingDef(id);
            if (building?.AnimFiles?.Length > 0)
            {
                // The construction menu requests the ui animation, not the default building animation.
                Sprite sprite = building.GetUISprite("ui", false);
                if (sprite != null && sprite != unknown)
                    return (sprite, Color.white);
            }

            if (id == CompostConfig.COMPOST_TAG.ToString())
                id = SimHashes.ToxicSand.CreateTag().ToString();
            object target = id == ResourceKey.FoodEnergy.Id ? (object)Db.Get().Amounts.Calories.Id : new Tag(id);
            if (target is Tag group && !GameRecipes.IsNativeMaterial(group)) return (null, UtilitySectionColor);
            var visual = Def.GetUISprite(target, "ui", false);
            if (visual?.first != null && visual.first != unknown && visual.second.a > 0)
                return (visual.first, visual.second);
            if (target is Tag prefabTag)
            {
                if (Assets.TryGetPrefab(prefabTag) != null)
                {
                    visual = Def.GetUISprite(target, "idle", false);
                    if (visual?.first != null && visual.first != unknown && visual.second.a > 0)
                        return (visual.first, visual.second);
                }
                if (ElementLoader.FindElementByTag(prefabTag)?.substance is Substance substance)
                    return (null, Color.Lerp(substance.uiColour, UtilitySectionColor, 0.35f));
            }
        }
        catch (Exception error)
        {
            UnityEngine.Debug.LogWarning("[OniResourceBalance] Could not resolve icon for " + id + ": " + error.Message);
        }
        return (null, UtilitySectionColor);
    }

    private static RectTransform MakeScrollArea(Transform parent, string name, Vector2 min, Vector2 max,
        float top = 0, bool fitRows = true, bool horizontal = false, System.Action<PointerEventData> onWheel = null)
    {
        var rect = Rect(name, parent, min, max);
        rect.offsetMax = new Vector2(0, -top);
        rect.gameObject.AddComponent<Image>().color = ListSurfaceColor;
        KScrollRect scroll;
        if (onWheel == null)
            scroll = rect.gameObject.AddComponent<KScrollRect>();
        else
        {
            var graph = rect.gameObject.AddComponent<FlowDiagramScroll>();
            graph.OnWheel = onWheel;
            scroll = graph;
        }
        scroll.horizontal = horizontal;
        scroll.allowHorizontalScrollWheel = false;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        var viewport = Rect("Viewport", rect, Vector2.zero, Vector2.one);
        viewport.offsetMin = new Vector2(0, horizontal ? ScrollbarGutter : 0);
        viewport.offsetMax = new Vector2(-ScrollbarGutter, 0);
        viewport.gameObject.AddComponent<RectMask2D>();
        var content = Rect("Content", viewport, Vector2.up, horizontal ? Vector2.up : Vector2.one);
        content.pivot = new Vector2(horizontal ? 0 : 0.5f, 1);
        if (fitRows)
        {
            var list = content.gameObject.AddComponent<VerticalLayoutGroup>();
            list.childControlHeight = true;
            list.childControlWidth = true;
            list.childForceExpandHeight = false;
            list.childForceExpandWidth = true;
            content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        }
        scroll.viewport = viewport;
        scroll.content = content;
        scroll.verticalScrollbar = MakeScrollbar(rect, false);
        scroll.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
        if (horizontal)
        {
            scroll.horizontalScrollbar = MakeScrollbar(rect, true);
            scroll.horizontalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
        }
        return content;
    }

    private static Scrollbar MakeScrollbar(RectTransform parent, bool horizontal)
    {
        var track = horizontal
            ? Rect("HorizontalScrollbar", parent, Vector2.zero, Vector2.right)
            : Rect("VerticalScrollbar", parent, Vector2.right, Vector2.one);
        track.offsetMin = horizontal ? new Vector2(2, 1) : new Vector2(-ScrollbarGutter + 1, 2);
        track.offsetMax = horizontal ? new Vector2(-ScrollbarGutter, ScrollbarGutter - 1) : new Vector2(-1, -2);
        track.gameObject.AddComponent<Image>().color = RuleColor;
        var slide = Rect("SlidingArea", track, Vector2.zero, Vector2.one);
        slide.offsetMin = Vector2.one;
        slide.offsetMax = -Vector2.one;
        var handle = Rect("Handle", slide, Vector2.zero, Vector2.one);
        var handleImage = handle.gameObject.AddComponent<Image>();
        handleImage.color = SecondaryColor;
        var bar = track.gameObject.AddComponent<Scrollbar>();
        bar.direction = horizontal ? Scrollbar.Direction.LeftToRight : Scrollbar.Direction.BottomToTop;
        bar.handleRect = handle;
        bar.targetGraphic = handleImage;
        return bar;
    }

    private static RectTransform TopBand(string name, Transform parent, float height, float top = 0,
        float left = 0, float right = 1)
    {
        var band = Rect(name, parent, new Vector2(left, 1), new Vector2(right, 1));
        band.offsetMin = new Vector2(0, -top - height);
        band.offsetMax = new Vector2(0, -top);
        return band;
    }

    private static RectTransform Rect(string name, Transform parent, Vector2 min, Vector2 max)
    {
        var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
        rect.gameObject.layer = parent.gameObject.layer;
        rect.SetParent(parent, false);
        Place(rect, min, max);
        return rect;
    }

    private static void Place(RectTransform rect, Vector2 min, Vector2 max)
    {
        rect.anchorMin = min;
        rect.anchorMax = max;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    private static void RemoveChild(Transform child)
    {
        child.gameObject.SetActive(false);
        child.SetParent(null, false);
        Destroy(child.gameObject);
    }

    private static void Clear(RectTransform list, bool preservePosition = false)
    {
        for (int index = list.childCount - 1; index >= 0; index--)
            RemoveChild(list.GetChild(index));
        if (!preservePosition)
            list.anchoredPosition = Vector2.zero;
    }
}
