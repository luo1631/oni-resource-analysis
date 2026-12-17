using System;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private const string ThemeKey = "OniResourceBalance.Dark";
    private static bool dark;
    private KButton themeButton;

    private static Color Rgb(int hex) => new Color32((byte)(hex >> 16), (byte)(hex >> 8), (byte)hex, 255);
    private static Color ToolbarColor => Rgb(0x2f3447);
    private static Color TitleColor => Rgb(0x684258);
    private static Color HeaderTextColor => Rgb(0xfbf9fc);
    private static Color PrimaryColor => Rgb(0x893958);
    private static Color TableSectionColor => HeaderColor;
    private static Color OutputSectionColor => SurplusColor;

    // Each role has a distinct pair. Retint existing controls without rebuilding
    // the active view (unapplied picks, keyboard focus and scroll position survive).
    private static readonly Dictionary<Color, Color> opposite = new();
    private readonly struct Tone
    {
        private readonly Color day, night;
        internal Tone(int light, int dim)
        {
            day = Rgb(light);
            night = Rgb(dim);
            opposite[day] = night;
            opposite[night] = day;
        }
        internal Color Value => dark ? night : day;
    }

    private static readonly Tone PanelColorPair = new(0xdedfe6, 0x272b39);
    private static Color PanelColor => PanelColorPair.Value;
    private static readonly Tone ListSurfaceColorPair = new(0xf3f3f6, 0x303545);
    private static Color ListSurfaceColor => ListSurfaceColorPair.Value;
    private static readonly Tone RowColorPair = new(0xfcfcfd, 0x383e50);
    private static Color RowColor => RowColorPair.Value;
    private static readonly Tone AlternateRowColorPair = new(0xedeff3, 0x343a4a);
    private static Color AlternateRowColor => AlternateRowColorPair.Value;
    private static readonly Tone SelectedColorPair = new(0xf3e3eb, 0x593c53);
    private static Color SelectedColor => SelectedColorPair.Value;
    private static readonly Tone TextColorPair = new(0x2b3041, 0xf1f2f9);
    private static Color TextColor => TextColorPair.Value;
    private static readonly Tone SecondaryColorPair = new(0x545e73, 0xc2c8d6);
    private static Color SecondaryColor => SecondaryColorPair.Value;
    private static readonly Tone HeaderColorPair = new(0x87385b, 0xffb6d2);
    private static Color HeaderColor => HeaderColorPair.Value;
    private static readonly Tone SurplusColorPair = new(0x22685c, 0x8cdfc7);
    private static Color SurplusColor => SurplusColorPair.Value;
    private static readonly Tone DeficitColorPair = new(0x953433, 0xffaca4);
    private static Color DeficitColor => DeficitColorPair.Value;
    private static readonly Tone FeedColorPair = new(0x88500b, 0xffcd84);
    private static Color FeedColor => FeedColorPair.Value;
    private static readonly Tone InputSectionColorPair = new(0x974632, 0xffa896);
    private static Color InputSectionColor => InputSectionColorPair.Value;
    private static readonly Tone UtilitySectionColorPair = new(0x435a7e, 0xb0cdef);
    private static Color UtilitySectionColor => UtilitySectionColorPair.Value;
    private static readonly Tone PartialCoverageColorPair = new(0x946010, 0xffce85);
    private static Color PartialCoverageColor => PartialCoverageColorPair.Value;
    private static readonly Tone GraphOptionColorPair = new(0x70449e, 0xd4a1ff);
    private static Color GraphOptionColor => GraphOptionColorPair.Value;
    private static readonly Tone GraphPendingColorPair = new(0x876008, 0xfbd564);
    private static Color GraphPendingColor => GraphPendingColorPair.Value;
    private static readonly Tone GraphMeasuredColorPair = new(0x24599b, 0x84c7ff);
    private static Color GraphMeasuredColor => GraphMeasuredColorPair.Value;
    private static readonly Tone ButtonColorPair = new(0xe2e6ee, 0x41495e);
    private static Color ButtonColor => ButtonColorPair.Value;
    private static readonly Tone EdgeColorPair = new(0x939eb4, 0x79879f);
    private static Color EdgeColor => EdgeColorPair.Value;
    private static readonly Tone RuleColorPair = new(0xc7ccd7, 0x515b72);
    private static Color RuleColor => RuleColorPair.Value;
    private static readonly Tone WarningColorPair = new(0xf9efda, 0x483d33);
    private static Color WarningColor => WarningColorPair.Value;
    private static readonly Tone GroupGrayPair = new(0xd5d9e3, 0x454f65);
    private static Color GroupGray => GroupGrayPair.Value;
    private static readonly Tone InputBorderPair = new(0x8591aa, 0x8894ad);
    private static Color InputBorder => InputBorderPair.Value;

    private static Color Flip(Color c) => opposite.TryGetValue(c, out var other) ? other : c;

    private static Color Blend(Color background, Color tint, float strength)
    {
        var value = Color.Lerp(background, tint, strength);
        var inverse = Color.Lerp(Flip(background), Flip(tint), strength);
        opposite[value] = inverse;
        opposite[inverse] = value;
        return value;
    }

    private static string ThemeAction => dark ? Tr("浅色", "Light") : Tr("深色", "Dark");

    private void ChangeTheme()
    {
        dark = !dark;
        KPlayerPrefs.SetInt(ThemeKey, dark ? 1 : 0);
        KPlayerPrefs.Save();
        foreach (var g in GetComponentsInChildren<Graphic>(true))
        {
            if (g is FlowDiagramConnections graph) graph.Recolor(Flip);
            else if (g is Image && g.name == "IconPlate") g.enabled = dark;
            else if (g is Image || g is TextMeshProUGUI) g.color = Flip(g.color);
        }
        foreach (var border in GetComponentsInChildren<Outline>(true))
            border.effectColor = Flip(border.effectColor);
        icons.Clear();
        foreach (var key in rowImages.Keys.ToArray())
        {
            var row = rowImages[key];
            rowImages[key] = (row.Image, Flip(row.Background), row.Selection);
        }
        foreach (var key in ranchRows.Keys.ToArray())
        {
            var row = ranchRows[key];
            ranchRows[key] = (row.Image, Flip(row.Background));
        }
        foreach (var key in quickItems.Keys.ToArray())
        {
            var item = quickItems[key];
            item.Normal = Flip(item.Normal);
            quickItems[key] = item;
        }
        Caption(themeButton).text = ThemeAction;
    }

    private static void EnableButton(KButton button, bool enabled)
    {
        button.isInteractable = enabled;
        var caption = Caption(button);
        if (caption == null) return;
        var fill = button.bgImage.color;
        if (fill == ToolbarColor || fill == TitleColor || fill == PrimaryColor)
            caption.color = enabled ? HeaderTextColor : Rgb(0xceccd7);
        else caption.color = enabled ? TextColor : SecondaryColor;
        if (!enabled) button.GetComponent<PointerFeedback>()?.Hide();
    }

    private static void SelectTab(KButton tab, bool selected, bool navigation = false)
    {
        tab.bgImage.color = navigation ? selected ? Rgb(0x49465c) : ToolbarColor :
            selected ? SelectedColor : ButtonColor;
        var caption = Caption(tab);
        caption.color = navigation ? HeaderTextColor : selected ? HeaderColor : TextColor;
        caption.fontStyle = selected ? FontStyles.Bold : FontStyles.Normal;
        var mark = tab.transform.Find("ActiveRule");
        if (selected && mark == null)
        {
            var line = Rect("ActiveRule", tab.transform, Vector2.zero, Vector2.right);
            line.sizeDelta = new Vector2(0, 2);
            SetInspectorImage(line, navigation ? Rgb(0xffadce) : HeaderColor);
            mark = line;
        }
        if (mark != null) mark.gameObject.SetActive(selected);
    }

    // A non-raycasting wash keeps the real KButton as the pointer and sound owner.
    // Only create graphics on actual pointer entry. No per-row Update.
    private sealed class PointerFeedback : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler,
        IPointerDownHandler, IPointerUpHandler
    {
        private Image wash;
        private bool inside;
        public void OnPointerEnter(PointerEventData e) { inside = true; Paint(false); }
        public void OnPointerExit(PointerEventData e) { inside = false; Hide(); }
        public void OnPointerDown(PointerEventData e) => Paint(true);
        public void OnPointerUp(PointerEventData e) { if (inside) Paint(false); else Hide(); }
        private void OnDisable() { inside = false; Hide(); }
        internal void Hide() { if (wash != null) wash.enabled = false; }
        private void Paint(bool pressed)
        {
            var button = GetComponent<KButton>();
            if (!button.isInteractable || !isActiveAndEnabled) { Hide(); return; }
            if (wash == null)
            {
                var layer = Rect("PointerWash", transform, Vector2.zero, Vector2.one);
                layer.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
                wash = layer.gameObject.AddComponent<Image>();
                wash.raycastTarget = false;
            }
            wash.enabled = true;
            var c = button.bgImage.color.grayscale < 0.5f && !pressed ? Rgb(0xb0d6ff) : Rgb(0x214e90);
            c.a = pressed ? 0.24f : 0.13f;
            wash.color = c;
            wash.canvasRenderer.SetAlpha(pressed ? 1 : 0.45f);
            wash.CrossFadeAlpha(1, pressed ? 0 : 0.09f, true);
        }
    }
}
