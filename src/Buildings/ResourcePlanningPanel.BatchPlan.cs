using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private GameObject batchPlanEntity;
    private string batchRecipeId;
    private string batchDraft;
    private KInputTextField batchInput;

    private void ResetBatchEditor()
    {
        batchPlanEntity = null;
        batchRecipeId = batchDraft = null;
    }

    private void ShowBatchPlans(GameObject entity, bool restoreFocus)
    {
        if (!entity.TryGetComponent<ComplexFabricator>(out var fabricator) ||
            !entity.TryGetComponent<FabricatorCyclePlan>(out var plan))
            return;

        var current = fabricator.CurrentWorkingOrder;
        var recipes = GameRecipes.PlannableFabricatorRecipes(fabricator)
            .Select(recipe => (Recipe: recipe, Name: Plain(recipe.GetUIName(false))))
            .OrderBy(item => item.Recipe != current).ThenBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
        if (recipes.Length == 0)
            return;
        world.FabricatorWork.TryGetValue(entity, out var work);
        if (batchPlanEntity != entity)
        {
            ResetBatchEditor();
            batchPlanEntity = entity;
            if (current != null && recipes.Any(item => item.Recipe == current))
            {
                batchRecipeId = current.id;
                batchDraft = DraftText(plan.TryGetBatches(current.id, out double batches) ? batches : work.LimitFor(current, 0));
            }
        }
        var sharedNames = recipes.GroupBy(item => item.Name, StringComparer.Ordinal)
            .Where(items => items.Count() > 1).Select(items => items.Key).ToHashSet(StringComparer.Ordinal);
        var recorded = entity.GetComponent<KPrefabID>() is { } identity && world.SourceHistory?.Value is { } history
            ? history.ForInstance(identity.InstanceID).Where(entry => entry.Key.Recipe.Length > 0 &&
                entry.Key.Resource != ResourceKey.FoodEnergy).ToLookup(entry => entry.Key.Recipe)
            : null;

        var heading = DetailBand(details, "BatchPlans", TableSectionColor);
        AddSourceColumns(heading, null, Tr("理论配方", "Planned recipes"), Tr("批次 / 周期", "Batches / cycle"));
        double cycle = PlanningMath.SecondsPerCycle;
        double reserved = work.ReservedSeconds;
        AddMessage(details, Tr($"已设工时 {reserved:0.#}/{cycle:0} 秒 · 余 {cycle - reserved:0.#} 秒",
            $"Planned {reserved:0.#}/{cycle:0} s · {cycle - reserved:0.#} s free"), SecondaryColor);
        if (work.Scale < 1)
            AddMessage(details, Tr($"按当前工速，批次折算为设定量的 {work.Scale:P1}。",
                $"Current work speed limits batches to {work.Scale:P1} of the plan."), SecondaryColor);

        for (int index = 0; index < recipes.Length; index++)
        {
            var (recipe, name) = recipes[index];
            bool configured = plan.TryGetBatches(recipe.id, out double batches);
            double? limit = work.LimitFor(recipe, configured ? batches : 0);
            bool selectedRecipe = batchRecipeId == recipe.id;
            Color background = index % 2 == 0 ? RowColor : AlternateRowColor;
            var row = MakeButton(details, null, () =>
            {
                batchRecipeId = selectedRecipe ? null : recipe.id;
                batchDraft = selectedRecipe ? null : DraftText(configured ? batches : limit);
                ShowDetails(selected);
                if (batchInput != null)
                    RevealBatchInput(batchInput);
            }, 0, selectedRecipe ? SelectedColor : background);
            row.name = "BatchRecipe";
            var rect = (RectTransform)row.transform;
            string variant = sharedNames.Contains(name) ? BatchIngredientNames(recipe) : "";
            if (variant.Length > 0)
            {
                var layout = row.GetComponent<LayoutElement>();
                layout.minHeight = layout.preferredHeight = ButtonHeight * 1.55f;
            }
            var left = Rect("RecipeName", rect, Vector2.zero, new Vector2(0.68f, 1));
            string icon = recipe.results.SelectMany(GameRecipes.RecipeMaterials).Select(item => item.Tag)
                .FirstOrDefault(tag => tag.IsValid).ToString();
            Sprite recipeIcon = recipe.GetUIIcon();
            if (recipeIcon == Assets.GetSprite(Def.DEFAULT_SPRITE))
                recipeIcon = null;
            var captions = WithIcon(left, icon, compactUi ? 13 : 17, recipeIcon);
            var title = FitText(Label(captions, name, BodyTextSize), MinimumTextSize);
            if (variant.Length > 0)
            {
                Place(title.rectTransform, new Vector2(0, 0.43f), Vector2.one);
                var info = FitText(Label(captions, variant, BodyTextSize - 2, color: SecondaryColor), MinimumTextSize - 1);
                Place(info.rectTransform, Vector2.zero, new Vector2(1, 0.43f));
            }
            bool active = recipe == current;
            FiniteOrderWork order = default;
            bool queued = work.FiniteOrders?.TryGetValue(recipe, out order) == true;
            string status = active ? Tr("当前配方", "Current") :
                queued ? Tr($"{order.Outstanding} 批待做", $"{order.Outstanding} queued") : "—";
            AddValue(rect, 0.68f, 1, configured ? BatchText(batches) : status,
                configured || active ? HeaderColor : SecondaryColor);
            Tip(row, name, title);
            if (selectedRecipe)
            {
                var tip = new List<string> { name };
                if (queued)
                    tip.Add(order.Description);
                if (variant.Length > 0)
                    tip.Add(variant);
                if (recorded != null)
                    foreach (var entry in recorded[recipe.id])
                        tip.Add(SourceEvidence(entry.Key.Resource, entry.Value,
                            (entry.Key.Output ? Tr("产出 ", "Output ") : Tr("消耗 ", "Input ")) + GameText.Label(entry.Key.Resource.Id)));
                if (tip.Count > 1) Help(details, Tr("订单和历史记录", "Order and history"), string.Join("\n", tip));
                AddBatchEditor(entity, plan, recipe, configured, limit, work.SecondsFor(recipe), restoreFocus);
                AddBatchMaterials(recipe.ingredients, false);
                AddBatchMaterials(recipe.results, true);
            }
        }
    }

    private static string BatchIngredientNames(ComplexRecipe recipe) =>
        string.Join(" + ", recipe.ingredients.Select(element =>
            string.Join(" / ", GameRecipes.RecipeMaterials(element).Select(item => GameText.Label(item.Tag.ToString())))));

    private void AddBatchMaterials(ComplexRecipe.RecipeElement[] elements, bool output)
    {
        if (elements.Length == 0)
            return;
        Color accent = output ? OutputSectionColor : InputSectionColor;
        DetailSection(details, output ? Tr("每批产物", "Products per batch") : Tr("每批原料", "Ingredients per batch"), accent);
        int index = 0;
        foreach (var element in elements)
        {
            var choices = GameRecipes.RecipeMaterials(element).ToArray();
            foreach (var (tag, quantity) in choices)
            {
                var (unit, amount) = GameRecipes.RecipeQuantity(tag, quantity);
                string id = tag.ToString();
                string name = GameText.Label(id);
                if (choices.Length > 1)
                    name = Tr("任选 · ", "Choice · ") + name;
                if (!output && element.doNotConsume)
                    name += Tr(" · 保留", " · retained");
                DetailValueRow(details, id, name, TableValue(amount) + "\u00a0" + UnitSymbol(unit), accent, index++);
            }
        }
    }

    private void AddBatchEditor(GameObject entity, FabricatorCyclePlan plan, ComplexRecipe recipe, bool configured,
        double? limit, double seconds, bool restoreFocus)
    {
        var row = DetailRow(details, "BatchEditor", ButtonHeight + 4, SelectedColor);
        ConfigureControls(row);

        var field = Rect("BatchInput", row, Vector2.zero, Vector2.one);
        FlexibleLabel(field);
        var input = batchInput = MakeTextInput(field, Tr("批/周期", "Batches/cycle"), 32);
        input.SetTextWithoutNotify(batchDraft ?? "");

        AddMessage(details, limit is double available ? Tr($"每批 {seconds:0.#} 秒 · 上限 {BatchText(available)} 批/周期",
            $"{seconds:0.#} s per batch · limit {BatchText(available)} batches/cycle") :
            Tr("当前无法估算每批工时。", "Time per batch is unavailable."), SecondaryColor);
        var error = AddMessage(details, "", DeficitColor);
        error.gameObject.SetActive(false);
        var max = MakeButton(row, Tr("最大", "Max"), () => input.text = DraftText(limit), 44);
        max.name = "BatchMax";
        EnableButton(max, limit.HasValue);
        var apply = MakeButton(row, Tr("应用", "Apply"), Apply, 55);
        apply.name = "BatchApply";
        EnableButton(apply, limit.HasValue);
        var reset = MakeButton(row, Tr("按当前", "Use current"), () => Save(null), 81);
        reset.name = "BatchReset";
        EnableButton(reset, configured);
        Tip(reset, Tr("清除此配方的手动配额，理论值跟随游戏当前订单。",
            "Clear this quota and estimate from the current game order."));

        input.onValueChanged.AddListener(value =>
        {
            batchDraft = value;
            error.gameObject.SetActive(false);
        });
        input.onSubmit.AddListener(_ => Apply());
        if (restoreFocus)
            input.ActivateInputField();

        void Apply()
        {
            if (!limit.HasValue)
                return;
            if (!TryParseBatches(input.text, out double batches))
                ShowError(Tr("请输入非负数，例如 0.5。", "Enter a non-negative number, such as 0.5."));
            else if (!FabricatorWorkEstimate.TryFitBatches(batches, limit.Value, out double accepted))
                ShowError(Tr("超出剩余工时，请减少本项或其他配方的批次。", "Not enough time. Reduce this recipe or another batch count."));
            else
                Save(accepted);
        }

        void ShowError(string message)
        {
            error.text = message;
            error.gameObject.SetActive(true);
        }

        void Save(double? batches)
        {
            if (entity == null || plan == null || sourceInstance != entity || view != View.Table)
                return;
            plan.SetBatches(recipe.id, batches);
            batchDraft = DraftText(batches ?? limit);
            input.DeactivateInputField();
            PlannerSession.Refresh();
        }
    }

    private void RevealBatchInput(KInputTextField input)
    {
        Canvas.ForceUpdateCanvases();
        var scroll = details.GetComponentInParent<KScrollRect>(true);
        var field = (RectTransform)input.transform;
        float bottom = scroll.viewport.InverseTransformPoint(field.TransformPoint(new Vector3(0, field.rect.yMin, 0))).y;
        float extra = scroll.viewport.rect.yMin + 4 - bottom;
        if (extra > 0)
        {
            scroll.StopMovement();
            details.anchoredPosition += new Vector2(0, extra);
        }
    }

    private static bool TryParseBatches(string text, out double batches)
    {
        const NumberStyles style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign | NumberStyles.AllowExponent;
        string value = text?.Trim();
        return (double.TryParse(value, style, CultureInfo.CurrentCulture, out batches) ||
                double.TryParse(value, style, CultureInfo.InvariantCulture, out batches)) &&
            FabricatorCyclePlan.IsValidQuota(batches);
    }

    private static string BatchText(double value) => value.ToString("G9", CultureInfo.CurrentCulture);

    private static string DraftText(double? value) => value?.ToString("R", CultureInfo.CurrentCulture) ?? "";
}
