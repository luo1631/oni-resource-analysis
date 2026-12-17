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
    private float CardWidth => compactUi ? 122 : 140;
    private float CardHeight => compactUi ? 40 : 48;
    private const float GraphInset = 9;
    private const int LinksPerLayer = 192;
    private static readonly float[] QuantityPositions = { 0.50f, 0.42f, 0.58f, 0.34f, 0.66f, 0.27f, 0.73f };
    private RectTransform graphQuantities;
    private FlowDiagramConnections[] graphConnections = Array.Empty<FlowDiagramConnections>();
    private List<ChainLink> graphLinks;
    private ChainNode graphFocus;
    private readonly Dictionary<ChainNode, (Image Frame, Image Face, CanvasGroup Opacity)> graphCards = new();

    private sealed class ChainNode
    {
        internal readonly string Id;
        internal readonly string Name;
        internal readonly string Icon;
        internal readonly bool IsMaterial;
        internal readonly List<ResourceKey> Resources = new();
        internal readonly List<ChainLink> Links = new();
        internal Vector2 Position;

        internal ChainNode(string id, string name, string icon, bool isMaterial = false)
        {
            Id = id;
            Name = name;
            Icon = icon;
            IsMaterial = isMaterial;
        }
    }

    private readonly struct GraphFlow
    {
        internal readonly ResourceKey Resource;
        internal readonly string ProcessId;
        internal readonly string ProcessName;
        internal readonly string Icon;
        internal readonly bool Output;
        internal readonly double? Estimate;
        internal readonly bool HasOptions;
        internal readonly bool Pending;
        internal readonly MeasuredQuantity Actual;
        internal readonly string Context;
        internal readonly SourceReading History;

        internal GraphFlow(ResourceKey resource, string processId, string processName, string icon, bool output,
            double? estimate, bool hasOptions, bool pending, MeasuredQuantity actual, string context = null, SourceReading history = default)
        {
            Resource = resource;
            ProcessId = processId;
            ProcessName = processName;
            Icon = icon;
            Output = output;
            Estimate = estimate;
            HasOptions = hasOptions;
            Pending = pending;
            Actual = actual;
            Context = context;
            History = history;
        }

        internal bool HasTheory => Estimate.HasValue || HasOptions || Pending;
        internal bool IsActualOnly => !HasTheory && (Actual.Amount.HasValue || History.HasEvidence);
    }

    private sealed class ChainLink
    {
        internal readonly ChainNode From;
        internal readonly ChainNode To;
        internal readonly GraphFlow Flow;
        internal Vector2 Start;
        internal Vector2 End;
        internal Vector2 StartNormal;
        internal Vector2 EndNormal;
        internal FlowCurve Curve => new(Start, End, StartNormal, EndNormal);

        internal ChainLink(ChainNode material, ChainNode process, GraphFlow flow)
        {
            From = flow.Output ? process : material;
            To = flow.Output ? material : process;
            Flow = flow;
        }

        internal ChainNode Other(ChainNode node) => From == node ? To : From;
    }

    private void DrawGraph(ResourceKey[] tracked)
    {
        Vector2 origin = GraphPointAt(Vector2.zero);
        var previousFocus = graphFocus;
        Clear(graphContent, preservePosition: true);
        graphCards.Clear();
        bool hasUtilities = tracked.Any(IsGraphUtility);
        graphUtilitiesButton.gameObject.SetActive(hasUtilities && !ledgerGraphResource.HasValue);
        SelectTab(graphUtilitiesButton, includeGraphUtilities);
        var plotted = hasUtilities && !includeGraphUtilities
            ? tracked.Where(key => !IsGraphUtility(key) || key == ledgerGraphResource).ToArray()
            : tracked;
        if (ledgerGraphResource is ResourceKey focus && world?.Resources.ContainsKey(focus) == true)
            plotted = new[] { focus };
        var (nodes, links) = BuildChain(plotted);
        graphEmpty.gameObject.SetActive(nodes.Count == 0);
        graphEmpty.text = tracked.Length > 0
            ? Tr("当前所选资源已隐藏，点「氧气/电力」显示。", "Tracked utilities are hidden. Select Oxygen/Power to show them.")
            : Tr("勾选资源后显示流向。", "Choose resources to show flows.");
        graphContent.sizeDelta = LayOutNetwork(nodes);
        graphLinks = links;
        graphFocus = previousFocus == null ? null : nodes.Find(node =>
            node.Id == previousFocus.Id && node.IsMaterial == previousFocus.IsMaterial);
        graphConnections = new FlowDiagramConnections[(links.Count + LinksPerLayer - 1) / LinksPerLayer];
        for (int index = 0; index < graphConnections.Length; index++)
        {
            var layer = Rect("FlowConnections", graphContent, Vector2.zero, Vector2.one);
            graphConnections[index] = layer.gameObject.AddComponent<FlowDiagramConnections>();
            graphConnections[index].raycastTarget = false;
        }
        graphQuantities = Rect("FlowAmounts", graphContent, Vector2.zero, Vector2.one);
        foreach (var node in nodes)
        {
            AssignPorts(node);
            DrawChainNode(node, () => SelectGraphNode(graphFocus == node ? null : node));
        }
        RenderGraphSelection(preservePosition: graphFocus != null);
        if (!hasGraphLayout)
        {
            float fit = GraphFitZoom();
            graphZoom = Mathf.Max(fit, 0.72f);
            hasGraphLayout = true;
            if (fit < graphZoom)
            {
                // Center a well-connected card when a readable fit cannot show the entire network.
                var anchor = graphFocus ?? graphLayoutAnchor;
                if (anchor != null)
                {
                    var middle = anchor.Position + new Vector2(CardWidth, CardHeight) / 2;
                    LayoutGraphAt(graphZoom, new Vector2(middle.x, -middle.y), ViewportMiddle());
                    return;
                }
            }
        }
        LayoutGraphAt(graphZoom, origin, Vector2.zero);
    }

    private static bool IsGraphUtility(ResourceKey key) => key == ResourceKey.Electricity || key.Id == "Oxygen";

    private (List<ChainNode> Nodes, List<ChainLink> Links) BuildChain(ResourceKey[] tracked)
    {
        var materials = new Dictionary<string, ChainNode>(StringComparer.Ordinal);
        var processes = new Dictionary<string, ChainNode>(StringComparer.Ordinal);
        var links = new List<ChainLink>();
        foreach (var key in tracked)
        {
            if (!materials.TryGetValue(key.Id, out var material))
            {
                material = new ChainNode(key.Id, GameText.Label(key.Id), key.Id, isMaterial: true);
                materials.Add(key.Id, material);
            }

            material.Resources.Add(key);
            foreach (var flow in ReadGraphFlows(key))
            {
                if (!processes.TryGetValue(flow.ProcessId, out var process))
                {
                    process = new ChainNode(flow.ProcessId, flow.ProcessName, flow.Icon);
                    processes.Add(flow.ProcessId, process);
                }
                AddLink(links, new ChainLink(material, process, flow));
            }
        }

        return (materials.Values.Concat(processes.Values).ToList(), links);
    }

    private IEnumerable<GraphFlow> ReadGraphFlows(ResourceKey key, string processId = null)
    {
        if (!world.Resources.TryGetValue(key, out var row))
            yield break;
        var groups = GroupSources(key, row, processId, includeHistory: true);
        var history = world.SourceHistory?.Value;
        foreach (var group in groups.Values)
        {
            for (int direction = 0; direction < 2; direction++)
            {
                bool output = direction == 0;
                double amount = output ? group.Theory.Produced : group.Theory.Consumed;
                bool pending = group.Entries.Any(entry => entry.Value.NeedsFormula(output));
                var measured = group.Comparison?.Measured(output) ?? default;
                var related = group.Entries.Where(entry => (output ? entry.Value.Produced : entry.Value.Consumed) > 0 ||
                    entry.Value.NeedsFormula(output)).ToArray();
                bool options = related.Any(entry => entry.Key.Option.Length > 0);
                var observed = history?.Read(new SourceHistoryKey(key, group.Id, output)) ?? default;
                if (amount > 0 || options || pending || measured.Amount > 0 || observed.Rate > 0 || observed.Last.HasValue)
                {
                    var conditions = related.Select(entry =>
                    {
                        var source = entry.Key;
                        string description = FlowContext(source.Recipe, source.Basis, source.Option);
                        double alternative = output ? entry.Value.Produced : entry.Value.Consumed;
                        return source.Option.Length > 0 && alternative > 0
                            ? description + " · " + DescribeQuantity(key, alternative, source.Basis) : description;
                    })
                        .Where(note => note.Length > 0).Distinct(StringComparer.Ordinal).Take(5);
                    string audit = output ? "" : InputAuditEvidence(key, group.Id);
                    string context = string.Join("\n", conditions.Append(audit).Where(note => note.Length > 0));
                    yield return new GraphFlow(key, group.Id, group.Name, group.Icon, output, amount > 0 ? amount : null,
                        options, pending, measured, context, observed);
                }
            }
        }
    }
    private static void AddLink(List<ChainLink> links, ChainLink link)
    {
        links.Add(link);
        link.From.Links.Add(link);
        link.To.Links.Add(link);
    }

    private void DrawChainNode(ChainNode node, System.Action focus)
    {
        var category = node.IsMaterial ? UtilitySectionColor : HeaderColor;
        var button = MakeNativeButton(graphContent, category,
            focus, node.IsMaterial ? "MaterialNode" : "ProcessNode");
        var card = (RectTransform)button.transform;
        PlaceCard(card, node.Position, new Vector2(CardWidth, CardHeight));
        var frame = Rect("NodeFrame", card, Vector2.zero, Vector2.one).gameObject.AddComponent<Image>();
        frame.raycastTarget = false;
        var inner = Rect("NodeFace", frame.transform, Vector2.zero, Vector2.one);
        inner.offsetMin = new Vector2(2, 2);
        inner.offsetMax = new Vector2(-2, -2);
        var face = inner.gameObject.AddComponent<Image>();
        face.raycastTarget = false;
        graphCards.Add(node, (frame, face, card.gameObject.AddComponent<CanvasGroup>()));
        var text = WithIcon(inner, node.Icon, compactUi ? 16 : 22);
        var title = FitText(Label(text, node.Name, BodyTextSize), MinimumTextSize);
        title.fontStyle = FontStyles.Bold;
        Place(title.rectTransform, new Vector2(0, 0.48f), Vector2.one);

        string note = "";
        if (node.Resources.Count == 1)
        {
            var key = node.Resources[0];
            var row = world.Resources[key];
            string net = WithUnit(TheoryNetCell(row), key);
            note = net;
        }
        if (!node.IsMaterial && node.Links.Count > 0 && node.Links.All(l => LinkColor(l.Flow) == GraphOptionColor))
            note = Tr("备选配方", "Alternative");
        if (note.Length > 0)
        {
            var subtitle = FitText(Label(text, note, BodyTextSize - 2, color: SecondaryColor), MinimumTextSize - 1);
            Place(subtitle.rectTransform, Vector2.zero, new Vector2(1, 0.48f));
        }
        else
        {
            Place(title.rectTransform, Vector2.zero, Vector2.one);
        }

        Tip(button, node.Name, title);
    }

    private void DrawChainLinks(FlowDiagramConnections[] connections, RectTransform quantities, List<ChainLink> links, ChainNode focused)
    {
        foreach (var layer in connections)
            layer.Clear();
        Clear(quantities);
        var used = graphCards.Keys.Select(node => new Rect(node.Position - Vector2.one * 2,
            new Vector2(CardWidth + 4, CardHeight + 4))).ToList();
        var theoryLabels = new List<(ChainLink Link, Rect Bounds)>();
        var measuredOnly = new List<ChainLink>();
        bool TouchesFocus(ChainLink link) => link.From == focused || link.To == focused;
        var drawOrder = focused == null ? links : links.OrderBy(TouchesFocus).ToList();
        var legend = new List<string> { Tr("配方流向 · 每周期 · 非运输路径", "Recipe flows per cycle") };
        var visible = focused == null ? links : links.Where(TouchesFocus);
        var tones = visible.Select(l => LinkColor(l.Flow)).ToHashSet();
        if (tones.Contains(InputSectionColor)) legend.Add(Tr("橙投入", "Orange inputs"));
        if (tones.Contains(OutputSectionColor)) legend.Add(Tr("绿产出", "Green outputs"));
        if (tones.Contains(GraphOptionColor)) legend.Add(Tr("紫备选", "Purple options"));
        if (tones.Contains(GraphMeasuredColor)) legend.Add(Tr("蓝实测", "Blue actuals"));
        if (tones.Contains(GraphPendingColor)) legend.Add(Tr("金缺公式", "Gold unknown"));
        if (visible.Any(l => !(l.Flow.Actual.Amount > 0)))
            legend.Add(Tr("虚线未见当期产耗", "Dashed unobserved"));
        graphLegend.text = string.Join("  ·  ", legend);
        for (int index = 0; index < drawOrder.Count; index++)
        {
            var link = drawOrder[index];
            bool selected = TouchesFocus(link);
            bool emphasized = focused == null || selected;
            var color = LinkColor(link.Flow);
            color.a = emphasized ? 1f : 0.25f;
            connections[index / LinksPerLayer].Add(link.Curve, color, selected ? 3.3f : emphasized ? 2.4f : 1.6f,
                !(link.Flow.Actual.Amount > 0));
            if (!emphasized || (focused == null && links.Count > 24))
                continue;

            if (link.Flow.IsActualOnly && showGraphActual)
                measuredOnly.Add(link);
            else if (!link.Flow.IsActualOnly && FindQuantityBox(link, TheoryQuantity(link.Flow), used, out var bounds))
                theoryLabels.Add((link, bounds));
        }
        foreach (var layer in connections)
            layer.SetVerticesDirty();

        // Reserve space for theoretical labels first. An actual label can use the space below it.
        foreach (var (link, reserved) in theoryLabels)
        {
            var primary = reserved;
            string actual = showGraphActual ? ActualQuantity(link.Flow) : "";
            Rect secondary = default;
            bool paired = actual.Length > 0 && TryPlaceActualBelow(link, actual, used, ref primary, out secondary);
            DrawQuantity(quantities, primary, TheoryQuantity(link.Flow), LinkColor(link.Flow));
            if (paired)
                DrawQuantity(quantities, secondary, actual, SecondaryColor);
        }
        foreach (var link in measuredOnly)
        {
            string actual = ActualQuantity(link.Flow);
            if (actual.Length == 0)
                actual = link.Flow.History.Rate is double rate
                    ? Tr("长期 ", "Long-run ") + WithUnit(CompactNumber(rate), link.Flow.Resource)
                    : CompactSettlement(link.Flow.History.Last);
            if (FindQuantityBox(link, actual, used, out var bounds))
                DrawQuantity(quantities, bounds, actual, GraphMeasuredColor);
        }
    }

    private static Color LinkColor(GraphFlow flow)
    {
        if (flow.Estimate.HasValue)
            return flow.Output ? OutputSectionColor : InputSectionColor;
        if (flow.IsActualOnly)
            return GraphMeasuredColor;
        return flow.Pending ? GraphPendingColor : GraphOptionColor;
    }

    private float QuantityWidth(string value) =>
        Mathf.Min(CardWidth - 18, Mathf.Max(36, graphLegend.GetPreferredValues(value).x + 9));

    private bool TryPlaceActualBelow(ChainLink link, string actual, List<Rect> used, ref Rect primary, out Rect secondary)
    {
        Rect reserved = primary;
        used.Remove(reserved);
        float width = QuantityWidth(actual);
        var curve = link.Curve;
        var centers = new List<Vector2> { reserved.center };
        centers.AddRange(QuantityPositions.Select(curve.PointAt));
        foreach (var center in centers)
        {
            var theory = new Rect(center - reserved.size / 2, reserved.size);
            var measured = new Rect(center.x - width / 2, theory.yMax, width, reserved.height);
            if (used.Any(box => box.Overlaps(theory) || box.Overlaps(measured)))
                continue;
            primary = theory;
            secondary = measured;
            used.Add(theory);
            used.Add(measured);
            return true;
        }
        used.Add(reserved);
        secondary = default;
        return false;
    }

    private bool FindQuantityBox(ChainLink link, string value, List<Rect> used, out Rect bounds)
    {
        float width = QuantityWidth(value);
        float height = compactUi ? 17 : 21;
        var curve = link.Curve;
        foreach (float position in QuantityPositions)
        {
            Vector2 center = curve.PointAt(position);
            var candidate = new Rect(center.x - width / 2, center.y - height / 2, width, height);
            if (used.Any(existing => existing.Overlaps(candidate)))
                continue;
            bounds = candidate;
            used.Add(candidate);
            return true;
        }
        bounds = default;
        return false;
    }

    private void DrawQuantity(RectTransform parent, Rect bounds, string value, Color color)
    {
        var chip = Rect("FlowAmount", parent, Vector2.up, Vector2.up);
        PlaceCard(chip, bounds.position, bounds.size);
        var background = chip.gameObject.AddComponent<Image>();
        background.color = PanelColor;
        background.raycastTarget = false;
        FitText(Label(chip, value, BodyTextSize - 1.5f, TextAlignmentOptions.Center, color), MinimumTextSize - 1);
    }

    private static string TheoryQuantity(GraphFlow flow)
    {
        if (flow.Estimate is double amount)
            return CompactNumber(amount) + "\u00a0" + UnitSymbol(flow.Resource.Unit) + (flow.Pending ? "*" : "");
        if (flow.Pending)
            return Tr("缺计算公式", "Formula missing");
        return flow.HasOptions ? Tr("备选工况", "Conditional") : "—";
    }

    private static string ActualQuantity(GraphFlow flow) => flow.Actual.Amount.HasValue
        ? Tr("实测 ", "Actual ") + MeasuredValue(flow.Actual) + "\u00a0" + UnitSymbol(flow.Resource.Unit) : "";

    private static void PlaceCard(RectTransform rect, Vector2 topLeft, Vector2 size)
    {
        Place(rect, Vector2.up, Vector2.up);
        rect.pivot = Vector2.up;
        rect.anchoredPosition = new Vector2(topLeft.x, -topLeft.y);
        rect.sizeDelta = size;
    }
}

internal readonly struct FlowCurve
{
    internal readonly Vector2 Start;
    internal readonly Vector2 End;
    private readonly Vector2 first;
    private readonly Vector2 second;

    internal FlowCurve(Vector2 start, Vector2 end, Vector2 startNormal, Vector2 endNormal)
    {
        Start = start;
        End = end;
        float length = Mathf.Clamp((end - start).magnitude * 0.38f, 8, 70);
        first = start + startNormal * length;
        second = end + endNormal * length;
    }

    internal Vector2 PointAt(float t)
    {
        float u = 1 - t;
        return u * u * u * Start + 3 * u * u * t * first + 3 * u * t * t * second + t * t * t * End;
    }
}

internal sealed class FlowDiagramConnections : MaskableGraphic
{
    private readonly List<(FlowCurve Curve, Color Color, float Width, bool Dashed)> paths = new();

    internal void Add(FlowCurve curve, Color color, float width, bool dashed) => paths.Add((curve, color, width, dashed));

    internal void Recolor(System.Func<Color, Color> flip)
    {
        for (int i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            float alpha = path.Color.a;
            path.Color.a = 1;
            path.Color = flip(path.Color);
            path.Color.a = alpha;
            paths[i] = path;
        }
        SetVerticesDirty();
    }

    internal void Clear() => paths.Clear();

    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        Rect bounds = rectTransform.rect;
        foreach (var path in paths)
        {
            var curve = path.Curve;
            Vector2 end = ToMeshPoint(curve.End, bounds);
            var direction = (end - ToMeshPoint(curve.PointAt(0.99f), bounds)).normalized;
            Vector2 tip = end - direction * 2;
            Vector2 arrowBase = tip - direction * (5 + 1.6f * path.Width);
            int segments = Mathf.Clamp(12 + Mathf.CeilToInt((curve.End - curve.Start).magnitude / 36), 12, 24);
            Vector2 previous = ToMeshPoint(curve.Start, bounds);
            for (int index = 1; index <= segments; index++)
            {
                Vector2 point = index == segments ? arrowBase : ToMeshPoint(curve.PointAt((float)index / segments), bounds);
                if (!path.Dashed || index % 2 != 0)
                    AddSpan(mesh, previous, point, path.Color, path.Width / 2);
                previous = point;
            }
            var normal = new Vector2(-direction.y, direction.x) * (2.2f + path.Width);
            int offset = mesh.currentVertCount;
            mesh.AddVert(tip, path.Color, Vector2.zero);
            mesh.AddVert(arrowBase + normal, path.Color, Vector2.zero);
            mesh.AddVert(arrowBase - normal, path.Color, Vector2.zero);
            mesh.AddTriangle(offset, offset + 1, offset + 2);
        }
    }

    private static Vector2 ToMeshPoint(Vector2 point, Rect bounds) => new(bounds.xMin + point.x, bounds.yMax - point.y);

    private static void AddSpan(VertexHelper mesh, Vector2 start, Vector2 end, Color color, float halfWidth)
    {
        Vector2 delta = end - start;
        if (delta.sqrMagnitude < 0.0001f)
            return;
        Vector2 direction = delta.normalized;
        Vector2 normal = new(-direction.y * halfWidth, direction.x * halfWidth);
        int offset = mesh.currentVertCount;
        mesh.AddVert(start + normal, color, Vector2.zero);
        mesh.AddVert(start - normal, color, Vector2.zero);
        mesh.AddVert(end - normal, color, Vector2.zero);
        mesh.AddVert(end + normal, color, Vector2.zero);
        mesh.AddTriangle(offset, offset + 1, offset + 2);
        mesh.AddTriangle(offset, offset + 2, offset + 3);
    }
}
