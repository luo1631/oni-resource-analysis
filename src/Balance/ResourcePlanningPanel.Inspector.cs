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

    private static int SummaryResourceOrder(ResourceKey key)
    {
        if (key == ResourceKey.Electricity)
            return 1;
        if (key == ResourceKey.FoodEnergy)
            return 3;
        return key.Id switch { "Water" => 2, "Oxygen" => 4, _ => 0 };
    }

    private RectTransform DetailBand(RectTransform parent, string name, Color accent)
    {
        var band = DetailRow(parent, name, ButtonHeight + 7, ListSurfaceColor);
        var rule = Rect("SectionRule", band, Vector2.zero, Vector2.right);
        rule.sizeDelta = new Vector2(0, 1);
        rule.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        SetInspectorImage(rule, RuleColor);
        return band;
    }

    private void DetailSection(RectTransform parent, string title, Color accent, string icon = null)
    {
        var band = DetailBand(parent, "DetailSection", accent);
        var text = FitText(Label(WithIcon(band, icon, compactUi ? 13 : 17), title, BodyTextSize + 1,
            color: accent == HeaderColor ? TextColor : accent), MinimumTextSize);
        text.fontStyle = FontStyles.Bold;
    }

    private static RectTransform DetailRow(RectTransform parent, string name, float height, Color surface)
    {
        var row = Rect(name, parent, Vector2.zero, Vector2.one);
        var layout = row.gameObject.AddComponent<LayoutElement>();
        layout.minHeight = layout.preferredHeight = height;
        SetInspectorImage(row, surface);
        return row;
    }

    private static void SetInspectorImage(RectTransform rect, Color color)
    {
        var image = rect.gameObject.AddComponent<Image>();
        image.color = color;
        image.raycastTarget = false;
    }

    private RectTransform DetailValueRow(RectTransform parent, string icon, string title, string primary,
        Color accent, int index = 0, string secondary = null)
    {
        bool twoLines = !string.IsNullOrEmpty(secondary);
        var color = index % 2 == 0 ? RowColor : AlternateRowColor;
        var row = DetailRow(parent, "DetailValue", SourceRowHeight + (twoLines ? 16 : 2), color);
        var rail = Rect("Direction", row, Vector2.zero, Vector2.up);
        rail.offsetMin = new Vector2(0, 1);
        rail.offsetMax = new Vector2(2, -1);
        SetInspectorImage(rail, accent == HeaderColor ? RuleColor : accent);
        const float split = 0.50f;
        float baseline = twoLines ? 0.46f : 0;
        var name = Rect("Item", row, new Vector2(0, baseline), new Vector2(split, 1));
        FitText(Label(WithIcon(name, icon, compactUi ? 12 : 16), title, BodyTextSize), MinimumTextSize);
        var main = Rect("Estimate", row, new Vector2(split, baseline), Vector2.one);
        AddValue(main, 0, 1, primary, TextColor);
        if (twoLines)
        {
            var actual = Rect("Measurement", row, new Vector2(0.05f, 0), new Vector2(1, baseline));
            var label = FitText(Label(actual, secondary, BodyTextSize - 1, TextAlignmentOptions.Right, SecondaryColor),
                MinimumTextSize - 1);
            label.margin = new Vector4(2, 0, 5, 0);
        }
        return row;
    }

    private void AddInstanceRow(RectTransform parent, string fallback, string icon, GameObject entity, int index, System.Action open)
    {
        var button = MakeButton(parent, null, open, 0, index % 2 == 0 ? RowColor : AlternateRowColor);
        button.name = "SourceInstance";
        var layout = button.GetComponent<LayoutElement>();
        layout.minHeight = layout.preferredHeight = SourceRowHeight - (compactUi ? 1 : 3);
        var row = (RectTransform)button.transform;
        var name = Rect("Instance", row, Vector2.zero, new Vector2(0.65f, 1));
        name.offsetMin = new Vector2(compactUi ? 7 : 11, 0);
        string label = InstanceName(entity, fallback);
        string location = InstanceCell(entity);
        var title = FitText(Label(WithIcon(name, icon, compactUi ? 12 : 16), label, BodyTextSize), MinimumTextSize);
        AddValue(row, 0.65f, 1, location + "  ›", SecondaryColor);
        Tip(button, label, title);
    }

    private void AddInstanceStatus(RectTransform parent, GameObject entity)
    {
        var row = DetailBand(parent, "InstanceStatus", TableSectionColor);
        string status = entity.GetComponent<BuildingEnabledButton>()?.IsEnabled == false
            ? Tr("手动停用", "Manually disabled")
            : entity.GetComponent<Operational>()?.IsOperational is bool operational
                ? operational ? Tr("可运行", "Operational") : Tr("当前不可运行", "Not operational") : "";
        string name = string.Join(" · ", new[] { InstanceCell(entity), status }.Where(part => part.Length > 0));
        FitText(Label(WithIcon(row, entity.PrefabID().ToString(), compactUi ? 12 : 16), name, BodyTextSize), MinimumTextSize);
    }

    private RectTransform AddLabeledValue(RectTransform parent, string name, string value)
    {
        var row = Rect("Metric", parent, Vector2.zero, Vector2.one);
        row.gameObject.AddComponent<LayoutElement>().minHeight = ButtonHeight + 1;
        var caption = FitText(Label(row, name, BodyTextSize, color: SecondaryColor), MinimumTextSize);
        Place(caption.rectTransform, Vector2.zero, new Vector2(0.60f, 1));
        caption.margin = new Vector4(8, 0, 3, 0);
        var text = FitText(Label(row, value, BodyTextSize, TextAlignmentOptions.Right), MinimumTextSize);
        Place(text.rectTransform, new Vector2(0.60f, 0), new Vector2(0.98f, 1));
        return row;
    }

    private IEnumerable<GraphFlow> ReadInstanceFlows(GameObject entity)
    {
        var prefab = entity.GetComponent<KPrefabID>();
        var history = (prefab == null || prefab.InstanceID == KPrefabID.InvalidInstanceID
                ? Enumerable.Empty<KeyValuePair<SourceHistoryKey, SourceReading>>()
                : world.SourceHistory?.Value.ForInstance(prefab.InstanceID) ?? Enumerable.Empty<KeyValuePair<SourceHistoryKey, SourceReading>>())
            .ToLookup(item => (item.Key.Resource, item.Key.Output));
        foreach (var key in world.Resources.Keys.Concat(history.Select(item => item.Key.Resource)).Distinct())
        {
            var entries = world.Resources.TryGetValue(key, out var row)
                ? row.Sources.Where(entry => entry.Key.Entity == entity).ToArray()
                : Array.Empty<KeyValuePair<FlowSource, FlowAmounts>>();
            foreach (bool output in new[] { true, false })
            {
                var recordings = history[(key, output)];
                var observed = recordings.Where(item => item.Key.Recipe.Length == 0)
                    .OrderByDescending(item => item.Value.Last?.GameSeconds ?? -1).FirstOrDefault().Value;
                var directed = entries.Where(entry => (output ? entry.Value.Produced : entry.Value.Consumed) > 0 ||
                    entry.Value.NeedsFormula(output)).ToArray();
                if (directed.Length == 0 && !observed.HasEvidence)
                    continue;
                double total = directed.Where(entry => entry.Key.Option.Length == 0)
                    .Sum(entry => output ? entry.Value.Produced : entry.Value.Consumed);
                bool conditional = directed.Any(entry => entry.Key.Option.Length > 0);
                bool pending = directed.Any(entry => entry.Value.NeedsFormula(output));
                var observations = directed.Select(entry =>
                {
                    string flow = DescribeAmounts(key, output ? entry.Value.Produced : 0, output ? 0 : entry.Value.Consumed, entry.Key.Basis,
                        output && entry.Value.NeedsFormula(true), !output && entry.Value.NeedsFormula(false));
                    return string.Join(" · ", new[] { flow, FlowContext(entry.Key.Recipe, entry.Key.Basis, entry.Key.Option),
                        entry.Key.Room, entry.Key.Detail }.Where(part => part.Length > 0));
                }).Distinct(StringComparer.Ordinal).ToArray();
                string context = string.Join("\n", observations.Take(5));
                if (observations.Length > 5)
                    context += "\n" + Tr($"另有 {observations.Length - 5} 项工况", $"{observations.Length - 5} more conditions");
                var byRecipe = recordings.Where(item => item.Key.Recipe.Length > 0)
                    .OrderByDescending(item => item.Value.Last?.GameSeconds ?? -1).Select(item =>
                        SourceEvidence(key, item.Value, MeasuredRecipeName(item.Key.Recipe))).ToArray();
                if (byRecipe.Length > 0)
                    context = string.Join("\n", new[] { context }.Concat(byRecipe).Where(value => value.Length > 0));
                string audit = output || prefab == null ? "" : InputAuditEvidence(key, prefab.PrefabTag.ToString(), prefab.InstanceID);
                if (audit.Length > 0)
                    context = context.Length > 0 ? context + "\n" + audit : audit;
                yield return new GraphFlow(key, null, null, null, output, total > 0 ? total : null,
                    conditional, pending, default, context, observed);
            }
        }
    }

    private static string MeasuredRecipeName(string id)
    {
        var recipe = ComplexRecipeManager.Get().GetRecipe(id);
        return recipe == null ? id : Plain(recipe.GetUIName(false)) + " · " + BatchIngredientNames(recipe);
    }

    private void AddInspectorFlows(RectTransform parent, GraphFlow[] flows, bool material)
    {
        if (flows.Length == 0)
        {
            AddMessage(parent, Tr("当前快照暂无可列出的流量。", "No flows in this snapshot."), SecondaryColor);
            return;
        }
        var ordinary = material ? flows : flows.Where(flow => SummaryResourceOrder(flow.Resource) == 0);
        if (material)
        {
            ShowDirection(ordinary, true, Tr("产自哪里", "Produced by"));
            ShowDirection(ordinary, false, Tr("用到哪里", "Used by"));
            return;
        }

        ShowDirection(ordinary, false, Tr("投入", "Inputs"));
        ShowDirection(ordinary, true, Tr("产出", "Outputs"));
        var summaries = flows.Where(flow => SummaryResourceOrder(flow.Resource) > 0)
            .OrderBy(flow => SummaryResourceOrder(flow.Resource)).ThenBy(flow => flow.Output).ToArray();
        if (summaries.Length > 0)
        {
            DetailSection(parent, Tr("公用资源与热量", "Utilities and calories"), UtilitySectionColor);
            for (int index = 0; index < summaries.Length; index++)
                AddInspectorFlowRow(parent, summaries[index], material, index, summary: true);
        }

        void ShowDirection(IEnumerable<GraphFlow> rows, bool output, string heading)
        {
            var lines = rows.Where(flow => flow.Output == output).OrderBy(flow => flow.IsActualOnly)
                .ThenBy(flow => !flow.Estimate.HasValue)
                .ThenBy(flow => material ? flow.ProcessName : GameText.Label(flow.Resource.Id)).ToArray();
            if (lines.Length == 0)
                return;
            DetailSection(parent, heading, output ? OutputSectionColor : InputSectionColor);
            for (int index = 0; index < lines.Length; index++)
                AddInspectorFlowRow(parent, lines[index], material, index);
        }
    }

    private void AddInspectorFlowRow(RectTransform parent, GraphFlow flow, bool material, int index, bool summary = false)
    {
        string name = material ? flow.ProcessName : GameText.Label(flow.Resource.Id);
        if (summary)
            name += flow.Output ? Tr(" · 产出", " · out") : Tr(" · 消耗", " · in");
        string theory = flow.HasTheory ? TheoryQuantity(flow) : "";
        string actual = ActualQuantity(flow);
        string history = flow.History.Rate is double rate
            ? Tr("长期 ", "Long-run ") + (flow.History.Estimated ? "≈" : "") + CompactNumber(rate) + " " + UnitSymbol(flow.Resource.Unit)
            : CompactSettlement(flow.History.Last);
        var readouts = new[] { theory, history, actual }.Where(value => value.Length > 0).ToArray();
        var accent = summary ? UtilitySectionColor : flow.Output ? OutputSectionColor : InputSectionColor;
        var row = DetailValueRow(parent, material ? flow.Icon : flow.Resource.Id, "› " + name,
            readouts.FirstOrDefault() ?? "—", accent, index, string.Join(" · ", readouts.Skip(1)));
        MakeNativeButton(row, Color.clear, () =>
        {
            var tip = new List<string> { name };
            if (theory.Length > 0)
                tip.Add(Tr("理论 ", "Theory ") + theory);
            if (actual.Length > 0)
                tip.Add(actual);
            if (flow.Actual.Partial)
                tip.Add(PartialCycleNote);
            string evidence = SourceEvidence(flow.Resource, flow.History, flow.Output ? Tr("产出", "Output") : Tr("消耗", "Input"));
            if (evidence.Length > 0)
                tip.Add(evidence);
            if (!string.IsNullOrEmpty(flow.Context))
                tip.Add(flow.Context);
            else if (flow.HasOptions && flow.Estimate.HasValue)
                tip.Add(Tr("另有备选工况，见收支表的来源明细。", "See this source in Balance for conditional flows."));
            Explain(name, string.Join("\n", tip));
        }, "ExplainFlow");
    }
}
