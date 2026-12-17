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
    private const float MinimumGraphZoom = 0.04f;
    private const float MaximumGraphZoom = 2f;
    private float InspectorHeaderHeight => compactUi ? 20 : 30;

    private KScrollRect graphScroll;
    private RectTransform graphSurface;
    private RectTransform graphContent;
    private RectTransform graphDock;
    private RectTransform graphFlowList;
    private TextMeshProUGUI graphEmpty;
    private TextMeshProUGUI graphLegend;
    private ResourceKey? ledgerGraphResource;
    private TextMeshProUGUI graphZoomLabel;
    private TextMeshProUGUI graphNodeLabel;
    private KButton graphCenterButton;
    private KButton graphClearButton;
    private KButton graphUtilitiesButton;
    private KButton zoomInButton;
    private KButton zoomOutButton;
    private float graphZoom = 1;
    private Vector2 graphViewportSize;
    private bool hasGraphLayout;
    private bool includeGraphUtilities;

    private static string GraphLegend => Tr("每周期 · 橙投入 · 绿产出 · 紫备选 · 金缺公式 · 蓝仅实测 · 虚线未见产耗 · 非运输路径",
        "Per cycle · Orange in · Green out · Purple options · Gold unknown · Blue actual · Dashed if unobserved · Not routes");

    private void BuildGraph(RectTransform parent)
    {
        graphView = Rect("GraphView", parent, Vector2.zero, Vector2.one);
        graphView.gameObject.SetActive(false);
        var controls = TopBand("GraphTools", graphView, FilterHeight);
        ConfigureControls(controls);
        Rect("GraphControlGap", controls, Vector2.zero, Vector2.one).gameObject.AddComponent<LayoutElement>().flexibleWidth = 1;
        float legendHeight = Mathf.Max(15, FilterHeight * 0.67f);
        var legend = TopBand("GraphLegend", graphView, legendHeight, FilterHeight);
        graphLegend = FitText(Label(legend, GraphLegend, BodyTextSize - 1, color: SecondaryColor), MinimumTextSize);
        graphLegend.margin = new Vector4(5, 0, 4, 0);
        graphLegend.raycastTarget = true;
        Tip(graphLegend, Tr(
            "箭头指示物质流动方向，紫线也标记可替换的原料。\n" + GraphLegend,
            "Arrows show flow direction. Purple also marks compatible input alternatives.\n" + GraphLegend));
        graphUtilitiesButton = MakeButton(controls, Tr("氧气/电力", "Oxygen/Power"), () =>
        {
            includeGraphUtilities = !includeGraphUtilities;
            hasGraphLayout = false;
            Render();
        }, 118);
        Tip(graphUtilitiesButton, Tr(
            "在图中显示或隐藏已勾选的氧气、电力和对应连线。",
            "Show or hide tracked oxygen, electricity, and their links in the graph."));
        zoomOutButton = MakeButton(controls, "−", () => ZoomGraphBy(1 / 1.25f), 28);
        graphZoomLabel = FitText(Label(controls, "", BodyTextSize - 1, TextAlignmentOptions.Center, SecondaryColor), MinimumTextSize);
        graphZoomLabel.gameObject.AddComponent<LayoutElement>().preferredWidth = compactUi ? 32 : 47;
        zoomInButton = MakeButton(controls, "+", () => ZoomGraphBy(1.25f), 28);
        var fit = MakeButton(controls, Tr("适合视窗", "Fit view"), FitGraph, 89);
        Tip(fit, Tr("显示整张图。也可用滚轮缩放，按住空白处拖动。",
            "Show the whole graph. Use the wheel to zoom and drag the canvas to pan."));

        float graphTop = FilterHeight + legendHeight;
        graphSurface = MakeScrollArea(graphView, "FlowDiagram", Vector2.zero, new Vector2(0.65f, 1), graphTop,
            fitRows: false, horizontal: true, onWheel: ZoomGraphWithWheel);
        graphScroll = graphSurface.GetComponentInParent<KScrollRect>(true);
        graphContent = Rect("Network", graphSurface, Vector2.up, Vector2.up);
        graphContent.pivot = Vector2.up;
        graphEmpty = Label(graphScroll.viewport, Tr("选择资源后显示流向。", "Choose resources to show flows."),
            12, TextAlignmentOptions.Center, SecondaryColor);
        graphEmpty.gameObject.SetActive(false);

        graphDock = Rect("GraphInspector", graphView, new Vector2(0.665f, 0), Vector2.one);
        graphDock.offsetMax = new Vector2(0, -graphTop);
        graphDock.gameObject.AddComponent<Image>().color = RowColor;
        var actions = TopBand("InspectorActions", graphDock, InspectorHeaderHeight);
        ConfigureControls(actions, 5);
        graphNodeLabel = FitText(Label(actions, "", BodyTextSize), MinimumTextSize);
        FlexibleLabel(graphNodeLabel.rectTransform);
        graphCenterButton = MakeButton(actions, Tr("居中", "Center"), () => CenterGraphOn(graphFocus), 60);
        graphClearButton = MakeButton(actions, Tr("清除", "Clear"), () =>
        {
            if (ledgerGraphResource == null) SelectGraphNode(null);
            else { ResetGraphViewport(); Render(); FitGraph(); }
        }, 55);
        graphFlowList = MakeScrollArea(graphDock, "GraphFlows", Vector2.zero, Vector2.one, InspectorHeaderHeight);
    }

    private void ResetGraphViewport()
    {
        graphFocus = null;
        hasGraphLayout = false;
        ledgerGraphResource = null;
    }

    private void OpenResourceGraph(ResourceKey key)
    {
        ledgerGraphResource = key;
        hasGraphLayout = false;
        graphFocus = null;
        Render(View.Graph);
        var node = graphCards.Keys.FirstOrDefault(candidate => candidate.IsMaterial && candidate.Resources.Contains(key));
        SelectGraphNode(node);
        FitGraph();
    }

    private void LateUpdate()
    {
        if (UpdatePanelLayout())
            Render();
        if (view == View.Quick) RefreshQuick();
        if (view == View.Table)
            RefreshSourceReadings();
        if (view == View.Lab)
            RefreshExperiment();
        if (view == View.Operations)
            RefreshDiagnosis();
        if (view == View.Graph && hasGraphLayout && graphScroll.viewport.rect.size != graphViewportSize)
            LayoutGraphAt(graphZoom, GraphPointAt(Vector2.zero), Vector2.zero);
    }

    private Vector2 GraphPointAt(Vector2 viewportPoint) => hasGraphLayout
        ? (viewportPoint - graphSurface.anchoredPosition - graphContent.anchoredPosition) / graphZoom
        : Vector2.zero;

    private float GraphFitZoom()
    {
        Vector2 size = graphScroll.viewport.rect.size;
        Vector2 drawing = graphContent.sizeDelta;
        return Mathf.Clamp(Mathf.Min(size.x / Mathf.Max(1, drawing.x), size.y / Mathf.Max(1, drawing.y)), MinimumGraphZoom, 1);
    }

    private void FitGraph()
    {
        LayoutGraphAt(GraphFitZoom(), Vector2.zero, Vector2.zero);
    }

    private void ZoomGraphBy(float multiplier)
    {
        Vector2 middle = ViewportMiddle();
        LayoutGraphAt(graphZoom * multiplier, GraphPointAt(middle), middle);
    }

    private void ZoomGraphWithWheel(PointerEventData input)
    {
        if (Mathf.Approximately(input.scrollDelta.y, 0))
            return;
        var viewport = graphScroll.viewport;
        var canvas = viewport.GetComponentInParent<Canvas>()?.rootCanvas;
        var camera = canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay
            ? null : input.enterEventCamera ?? canvas.worldCamera;
        if (RectTransformUtility.ScreenPointToLocalPointInRectangle(viewport, input.position, camera, out var pivot))
        {
            pivot -= new Vector2(viewport.rect.xMin, viewport.rect.yMax);
            float steps = Mathf.Clamp(input.scrollDelta.y, -3, 3);
            LayoutGraphAt(graphZoom * Mathf.Pow(1.22f, steps), GraphPointAt(pivot), pivot);
            input.Use();
        }
    }

    private Vector2 ViewportMiddle()
    {
        Vector2 size = graphScroll.viewport.rect.size;
        return new Vector2(size.x, -size.y) / 2;
    }

    private void LayoutGraphAt(float zoom, Vector2 graphPoint, Vector2 viewportPoint)
    {
        graphViewportSize = graphScroll.viewport.rect.size;
        if (graphViewportSize.x <= 0 || graphViewportSize.y <= 0)
            return;

        graphZoom = Mathf.Clamp(zoom, MinimumGraphZoom, MaximumGraphZoom);
        Vector2 drawing = graphContent.sizeDelta * graphZoom;
        Vector2 surface = Vector2.Max(drawing, graphViewportSize);
        graphSurface.sizeDelta = surface;
        graphContent.localScale = new Vector3(graphZoom, graphZoom, 1);
        Vector2 padding = (surface - drawing) / 2;
        graphContent.anchoredPosition = new Vector2(padding.x, -padding.y);

        Vector2 target = viewportPoint - graphPoint * graphZoom - graphContent.anchoredPosition;
        Vector2 travel = surface - graphViewportSize;
        graphScroll.StopMovement();
        graphSurface.anchoredPosition = new Vector2(Mathf.Clamp(target.x, -travel.x, 0), Mathf.Clamp(target.y, 0, travel.y));
        graphZoomLabel.text = Mathf.RoundToInt(graphZoom * 100) + "%";
        EnableButton(zoomOutButton, graphZoom > MinimumGraphZoom);
        EnableButton(zoomInButton, graphZoom < MaximumGraphZoom);
        graphQuantities.gameObject.SetActive(graphZoom >= 0.57f);
    }

    private void SelectGraphNode(ChainNode node)
    {
        Vector2 origin = GraphPointAt(Vector2.zero);
        graphFocus = node;
        RenderGraphSelection();
        LayoutGraphAt(graphZoom, origin, Vector2.zero);
    }

    private void RenderGraphSelection(bool preservePosition = false)
    {
        foreach (var entry in graphCards)
        {
            bool focused = entry.Key == graphFocus;
            var category = entry.Key.IsMaterial ? UtilitySectionColor : HeaderColor;
            entry.Value.Frame.color = focused ? TextColor : category;
            entry.Value.Face.color = Blend(RowColor, category, focused ? 0.35f : 0.17f);
            entry.Value.Opacity.alpha = graphFocus == null || focused ||
                entry.Key.Links.Any(link => link.Other(entry.Key) == graphFocus) ? 1f : 0.55f;
        }
        DrawChainLinks(graphConnections, graphQuantities, graphLinks, graphFocus);
        RenderGraphInspector(preservePosition);
    }

    private void CenterGraphOn(ChainNode node)
    {
        if (node == null)
            return;
        Vector2 point = node.Position + new Vector2(CardWidth, CardHeight) / 2;
        LayoutGraphAt(Mathf.Max(graphZoom, 0.85f), new Vector2(point.x, -point.y), ViewportMiddle());
    }

    private void RenderGraphInspector(bool preservePosition)
    {
        Clear(graphFlowList, preservePosition);
        var node = graphFocus;
        graphCenterButton.gameObject.SetActive(node != null);
        graphClearButton.gameObject.SetActive(node != null || ledgerGraphResource.HasValue);
        Caption(graphClearButton).text = ledgerGraphResource.HasValue ? Tr("全图", "All") : Tr("清除", "Clear");
        graphNodeLabel.text = node?.Name ?? "";
        if (node == null)
        {
            AddMessage(graphFlowList, Tr("点资源或建筑查看明细。", "Select a resource or building to inspect its flows."), SecondaryColor);
            return;
        }
        var keys = node.IsMaterial ? world.Resources.Keys.Where(key => key.Id == node.Id) : world.Resources.Keys;
        var flows = keys.SelectMany(key => ReadGraphFlows(key, node.IsMaterial ? null : node.Id)).ToArray();
        if (node.IsMaterial)
        {
            foreach (var key in node.Resources)
                ShowInventory(key, world.Resources[key], graphFlowList);
        }
        if (world.Records.ActualCycle is { } cycle && flows.Any(flow => flow.Actual.Amount.HasValue))
            AddMessage(graphFlowList, MeasurementCaption(cycle), SecondaryColor);
        AddInspectorFlows(graphFlowList, flows, node.IsMaterial);
    }

    private static string InstanceName(GameObject entity, string fallback)
    {
        string custom = Plain(entity.GetComponent<UserNameable>()?.savedName).Trim();
        return custom.Length > 0 ? custom : fallback;
    }

    private static string InstanceCell(GameObject entity)
    {
        int cell = Grid.PosToCell(entity);
        if (!Grid.IsValidCell(cell))
            return "";
        var xy = Grid.CellToXY(cell);
        return $"({xy.x}, {xy.y})";
    }

    private void LocateEntity(GameObject entity)
    {
        if (entity == null || SelectTool.Instance == null || entity.GetComponent<KSelectable>() is not KSelectable target)
            return;
        var key = view == View.Quick ? quickExpanded : view == View.Operations && topic == 2 ? planKey : selected;
        location = (entity, worldId, key, view, topic, quickSearch.text);
        Deactivate();
        SelectTool.Instance.SelectAndFocus(entity.transform.position, target);
    }
}

internal sealed class FlowDiagramScroll : KScrollRect
{
    internal System.Action<PointerEventData> OnWheel;

    public override void OnScroll(PointerEventData eventData)
    {
        OnWheel?.Invoke(eventData);
    }
}
