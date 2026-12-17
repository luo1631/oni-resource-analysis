using System;
using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    // Use the existing dismissible popup, so explanations never change the scroll position.
    private void Explain(string title, string body)
    {
        ClosePopup();
        var frame = view == View.Quick ? quickBody : panelBody;
        popup.SetParent(frame, false);
        Place(popup, Vector2.zero, Vector2.one);
        popup.SetAsLastSibling();
        popup.gameObject.SetActive(true);
        var box = Rect("Explanation", popup, Vector2.one * 0.5f, Vector2.one * 0.5f);
        box.sizeDelta = new Vector2(Mathf.Min(frame.rect.width - 12, 460), Mathf.Min(frame.rect.height - 8, 280));
        box.gameObject.AddComponent<Image>().color = ListSurfaceColor;
        var close = MakeNativeButton(TopBand("Heading", box, ButtonHeight + 4), PrimaryColor, ClosePopup, "DismissExplanation");
        var caption = FitText(Label(close.transform, title + "    ×", BodyTextSize, TextAlignmentOptions.Center, HeaderTextColor));
        caption.margin = new Vector4(6,0,6,0);
        var list = MakeScrollArea(box, "ExplanationText", Vector2.zero, Vector2.one, ButtonHeight + 6);
        var message = AddMessage(list, body, TextColor);
        float height = message.GetPreferredValues(body, box.sizeDelta.x - ScrollbarGutter - 24, Mathf.Infinity).y;
        box.sizeDelta = new Vector2(box.sizeDelta.x, Mathf.Min(box.sizeDelta.y, height + ButtonHeight + 28));
    }

    private void ExplainTable()
    {
        string rules = expandColumns
            ? Tr("预计按当前配置计算。实际只计产出和消耗都完整的周期。满载缺口还包括空闲产能需要的用料。",
                "Plan uses current settings. Actual net needs complete inputs and outputs. The feed gap includes idle capacity.")
            : Tr("可用按本星库存统计。环境只计已探索的格子，电池只计储电。搬运、探索和相变也会改变数量。右列优先列上期最大用途，没有消耗时列最大产出。",
                "Stock, explored cells and batteries are separate. Transfers, exploration and phase changes affect totals. Last flow shows the largest use or, if none, output.");
        Explain(Tr("怎样读表", "Reading the table"), rules + "\n\n" +
            Tr("0 是已知的零。— 表示没有可靠读数。库存变化要有两个相邻周期起点的记录。",
                "0 is a measured zero. — means unavailable. Stock change needs two consecutive cycle boundaries.") +
            "\n\n" + FilterName(balanceFilter) + " · " + FilterTip(balanceFilter));
    }

    private static void Tip(Component control, string text, TextMeshProUGUI clipped = null, bool beside = false)
    {
        var hint = control.GetComponent<ReadingHint>();
        if (hint == null && string.IsNullOrEmpty(text)) return;
        (hint ?? control.gameObject.AddComponent<ReadingHint>()).Set(text, clipped, beside);
    }

    // Keep the native tooltip off the raycast path. Delay only this mod's hints.
    internal sealed class ReadingHint : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        private string body;
        private TextMeshProUGUI label;
        private ToolTip tip;
        private PointerEventData pointer;
        private bool shown, beside;
        internal void Set(string text, TextMeshProUGUI clipped, bool outside)
        {
            if (body != text || label != clipped) Cancel();
            beside = outside;
            body = text;
            label = clipped;
        }
        public void OnPointerEnter(PointerEventData e)
        {
            if (string.IsNullOrEmpty(body) || label != null && !label.isTextTruncated && !label.isTextOverflowing) return;
            Cancel();
            pointer = e;
            StartCoroutine(Observe(e));
        }
        private IEnumerator Observe(PointerEventData e)
        {
            float start = Time.unscaledTime;
            Vector2 anchor = e.position;
            while (pointer == e)
            {
                if (e.dragging || e.scrollDelta.sqrMagnitude > 0 || e.pointerPress != null ||
                    (e.position - anchor).sqrMagnitude > 16)
                {
                    Hide();
                    start = Time.unscaledTime;
                    anchor = e.position;
                }
                else if (Time.unscaledTime - start >= 0.6f && !shown)
                {
                    tip ??= Rect("Hint", transform, Vector2.zero, Vector2.one).gameObject.AddComponent<ToolTip>();
                    if (beside)
                    {
                        tip.toolTipPosition = ToolTip.TooltipPosition.Custom;
                        tip.tooltipPivot = new Vector2(0, 0.5f);
                        tip.parentPositionAnchor = new Vector2(1, 0.5f);
                        tip.tooltipPositionOffset = new Vector2(8, 0);
                    }
                    tip.SetSimpleTooltip(body);
                    tip.OnPointerEnter(e);
                    shown = true;
                }
                yield return null;
            }
        }
        private void Hide()
        {
            if (tip != null && shown) tip.OnPointerExit(pointer);
            shown = false;
        }
        public void OnPointerExit(PointerEventData e) => Cancel();
        private void OnDisable() => Cancel();
        private void Cancel()
        {
            Hide();
            pointer = null;
            StopAllCoroutines();
        }
    }
}
