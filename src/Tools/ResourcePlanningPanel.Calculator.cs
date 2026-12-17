using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private enum CalculatorMode { Heat, Food, Breeding, Stock, Arithmetic }
    private readonly struct CalculatorPreset
    {
        internal readonly string Id;
        internal readonly string Name;
        internal readonly System.Action Apply;

        internal CalculatorPreset(string id, string name, System.Action apply)
        {
            Id = id;
            Name = name;
            Apply = apply;
        }
    }

    private RectTransform calculatorView;
    private RectTransform calculatorSetup;
    private RectTransform calculatorResults;
    private GameObject openCalculatorPresets;
    private readonly Dictionary<CalculatorMode, KButton> calculatorTabs = new();
    private readonly Dictionary<string, string> calculatorLabels = new();
    private readonly Dictionary<string, KInputTextField> calculatorFields = new();
    private readonly List<string> calculatorIssues = new();
    private CalculatorMode calculatorMode;
    private CalculatorMode? builtCalculatorMode;
    private int calculatorWorld = -1;
    private Dictionary<string, string> calculatorInputs = new();

    private void BuildCalculator(RectTransform parent)
    {
        calculatorView = Rect("CalculatorView", parent, Vector2.zero, Vector2.one);
        var toolbar = TopBand("CalculatorModes", calculatorView, FilterHeight);
        ConfigureControls(toolbar);
        AddCalculatorTab(toolbar, CalculatorMode.Heat, Tr("温度与热量", "Temperature & heat"));
        AddCalculatorTab(toolbar, CalculatorMode.Food, Tr("食物预算", "Food budget"));
        AddCalculatorTab(toolbar, CalculatorMode.Breeding, Tr("繁殖与生蛋", "Breeding & eggs"));
        AddCalculatorTab(toolbar, CalculatorMode.Stock, Tr("库存续航", "Stock runway"));
        AddCalculatorTab(toolbar, CalculatorMode.Arithmetic, Tr("四则运算", "Arithmetic"));
        calculatorSetup = MakeScrollArea(calculatorView, "CalculatorSetup", Vector2.zero, new Vector2(0.46f, 1), FilterHeight + 2);
        calculatorResults = MakeScrollArea(calculatorView, "CalculatorResults", new Vector2(0.48f, 0), Vector2.one, FilterHeight + 2);
        calculatorView.gameObject.SetActive(false);
    }

    private void AddCalculatorTab(RectTransform parent, CalculatorMode mode, string label)
    {
        var button = MakeButton(parent, label, () =>
        {
            if (calculatorMode == mode)
                return;
            ClearCalculatorFocus();
            calculatorMode = mode;
            RememberView();
            RenderCalculator();
        }, 99);
        button.GetComponent<LayoutElement>().flexibleWidth = 1;
        calculatorTabs.Add(mode, button);
    }

    private bool ClearCalculatorFocus()
    {
        var active = calculatorSetup?.GetComponentsInChildren<KInputTextField>().FirstOrDefault(input => input.isFocused);
        if (active == null)
            return false;
        active.DeactivateInputField();
        return true;
    }

    private void RenderCalculator()
    {
        if (builtCalculatorMode != calculatorMode || calculatorWorld != worldId)
        {
            builtCalculatorMode = calculatorMode;
            calculatorWorld = worldId;
            BuildCalculatorSetup(preservePosition: false);
        }
        foreach (var tab in calculatorTabs)
            SelectTab(tab.Value, tab.Key == calculatorMode);
        UpdateCalculatorResults();
    }

    private void BuildCalculatorSetup(bool preservePosition = true)
    {
        ClearCalculatorFocus();
        Clear(calculatorSetup, preservePosition);
        openCalculatorPresets = null;
        calculatorLabels.Clear();
        calculatorFields.Clear();
        DetailSection(calculatorSetup, Tr("参数", "Parameters"), TableSectionColor);
        BuildCalculatorInputs();
    }

    private void RefreshCalculatorSetup()
    {
        BuildCalculatorSetup();
        UpdateCalculatorResults();
    }

    private void BuildCalculatorInputs()
    {
        switch (calculatorMode)
        {
            case CalculatorMode.Heat:
                BuildHeatInputs();
                break;
            case CalculatorMode.Food:
                BuildFoodInputs();
                break;
            case CalculatorMode.Breeding:
                BuildBreedingInputs();
                break;
            case CalculatorMode.Stock:
                BuildStockInputs();
                break;
            case CalculatorMode.Arithmetic:
                BuildArithmeticInputs();
                break;
        }
    }

    private static double? ColonyKcalPerEgg(IEnumerable<AnimalForecast> group, Func<AnimalForecast, double?> heat)
    {
        var laying = group.Where(animal => animal.EggsPerCycle > 0).ToArray();
        if (laying.Length == 0)
            return group.All(animal => heat(animal).HasValue) ? group.Average(animal => heat(animal).Value) : null;
        return laying.All(animal => heat(animal).HasValue) ?
            laying.Sum(animal => heat(animal).Value * animal.EggsPerCycle.Value) / laying.Sum(animal => animal.EggsPerCycle.Value) : null;
    }

    private void AddCalculatorPresets(string key, string title, string hint, IEnumerable<CalculatorPreset> choices)
    {
        var options = choices.Where(option => !string.IsNullOrEmpty(option.Name)).GroupBy(option => option.Id)
            .Select(group => group.First()).OrderBy(option => option.Name).ToArray();
        if (options.Length == 0)
            return;
        var current = options.FirstOrDefault(option => option.Id == CalcText(key));
        var toggle = MakeButton(calculatorSetup, (string.IsNullOrEmpty(current.Id) ? title : title + " · " + current.Name) + " ›", null, 0);
        toggle.name = "CalculatorPresetPicker";
        Tip(toggle, hint);
        var list = Rect("PresetChoices", calculatorSetup, Vector2.zero, Vector2.one);
        var rows = list.gameObject.AddComponent<VerticalLayoutGroup>();
        rows.childControlHeight = rows.childControlWidth = rows.childForceExpandWidth = true;
        rows.childForceExpandHeight = false;
        AddMessage(list, hint + "\n" + Tr("滚轮浏览 · 点击选择 · 精确或唯一匹配可按回车",
            "Scroll to browse or click to select. Enter confirms an exact or unique match."), SecondaryColor);
        var searchRow = CalculatorRow(list);
        var input = MakeTextInput(searchRow, Tr("搜索名称或编号", "Search by name or ID"), 72);
        input.gameObject.name = "CalculatorPresetSearch";
        var content = MakeScrollArea(list, "CalculatorPresetResults", Vector2.zero, Vector2.one, fitRows: false);
        var scroll = content.GetComponentInParent<KScrollRect>();
        var resultHeight = scroll.gameObject.AddComponent<LayoutElement>();
        var empty = AddMessage(list, Tr("没有匹配项", "No matches"), SecondaryColor).gameObject;
        int visibleCount = Math.Min(6, options.Length);
        float rowHeight = ButtonHeight;
        float rowPitch = rowHeight + 2;
        int firstIndex = -1;
        var matches = options;
        var slots = new (KButton Button, TextMeshProUGUI Caption, GameObject Check)[Math.Min(visibleCount + 1, options.Length)];

        void Choose(CalculatorPreset preset)
        {
            ClearCalculatorFocus();
            calculatorInputs[key] = preset.Id;
            preset.Apply();
            RefreshCalculatorSetup();
        }
        CalculatorPreset[] Find(string query) => options.Where(option => option.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                option.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            .OrderByDescending(option => option.Id.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                option.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        // Rebind the visible rows as the viewport moves so search and scrolling reuse the same controls.
        void UpdateVisible()
        {
            int first = Mathf.Clamp(Mathf.FloorToInt(content.anchoredPosition.y / rowPitch), 0, Math.Max(0, matches.Length - visibleCount));
            if (first == firstIndex)
                return;
            firstIndex = first;
            for (int slot = 0; slot < slots.Length; slot++)
            {
                var (button, caption, check) = slots[slot];
                int index = first + slot;
                button.gameObject.SetActive(index < matches.Length);
                if (index >= matches.Length)
                    continue;
                bool selected = matches[index].Id == current.Id;
                caption.text = matches[index].Name;
                check.SetActive(selected);
                button.bgImage.color = selected ? SelectedColor : index % 2 == 0 ? RowColor : AlternateRowColor;
                var row = (RectTransform)button.transform;
                row.offsetMin = new Vector2(0, -index * rowPitch - rowHeight);
                row.offsetMax = new Vector2(0, -index * rowPitch);
            }
        }

        void Populate(bool revealSelection)
        {
            matches = Find(input.text.Trim());
            int count = matches.Length;
            empty.SetActive(count == 0);
            scroll.gameObject.SetActive(count > 0);
            scroll.enabled = count > visibleCount;
            scroll.verticalScrollbar.gameObject.SetActive(scroll.enabled);
            resultHeight.minHeight = resultHeight.preferredHeight = Math.Min(count, visibleCount) * rowPitch;
            content.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, count * rowPitch);
            int selected = revealSelection ? Array.FindIndex(matches, option => option.Id == current.Id) : 0;
            scroll.StopMovement();
            content.anchoredPosition = new Vector2(0, Mathf.Clamp(selected, 0, Math.Max(0, count - visibleCount)) * rowPitch);
            firstIndex = -1;
            UpdateVisible();
        }

        for (int slot = 0; slot < slots.Length; slot++)
        {
            int offset = slot;
            var button = MakeNativeButton(content, RowColor, () =>
            {
                int index = firstIndex + offset;
                if (index >= 0 && index < matches.Length)
                    Choose(matches[index]);
            }, "CalculatorPreset");
            var row = (RectTransform)button.transform;
            Place(row, Vector2.up, Vector2.one);
            var caption = FitText(Label(row, "", BodyTextSize), MinimumTextSize);
            caption.margin = new Vector4(compactUi ? 18 : 29, 0, 5, 0);
            AddCheckMark(row);
            slots[slot] = (button, caption, row.Find("Checkbox").gameObject);
        }
        scroll.onValueChanged.AddListener(_ => UpdateVisible());
        input.onValueChanged.AddListener(_ => Populate(revealSelection: false));
        input.onSubmit.AddListener(query =>
        {
            string term = query.Trim();
            var exactId = matches.FirstOrDefault(option => option.Id.Equals(term, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(exactId.Id))
                Choose(exactId);
            else if (matches.Length == 1)
                Choose(matches[0]);
            else
            {
                var exactNames = matches.Where(option => option.Name.Equals(term, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (exactNames.Length == 1)
                    Choose(exactNames[0]);
            }
        });
        list.gameObject.SetActive(false);
        toggle.onClick += () =>
        {
            bool open = !list.gameObject.activeSelf;
            ClearCalculatorFocus();
            if (open && openCalculatorPresets != null)
                openCalculatorPresets.SetActive(false);
            list.gameObject.SetActive(open);
            openCalculatorPresets = open ? list.gameObject : null;
            if (open)
            {
                input.SetTextWithoutNotify("");
                Populate(revealSelection: true);
                input.ActivateInputField();
            }
        };
    }

    private KInputTextField CalculatorField(string key, string label, string initial = "", string hint = "", bool wide = false)
    {
        var row = CalculatorRow(calculatorSetup);
        float split = wide ? 0.21f : 0.56f;
        var caption = FitText(Label(Rect("Parameter", row, Vector2.zero, new Vector2(split, 1)), label, BodyTextSize), MinimumTextSize);
        caption.margin = new Vector4(8, 0, 3, 0);
        var area = Rect("Value", row, new Vector2(split, 0), new Vector2(0.98f, 1));
        area.offsetMin = new Vector2(2, 2);
        area.offsetMax = new Vector2(0, -2);
        var input = MakeTextInput(area, hint, key == "arithmetic" ? 96 : 25);
        calculatorLabels[key] = label;
        calculatorFields[key] = input;
        if (!calculatorInputs.ContainsKey(key))
            calculatorInputs.Add(key, initial);
        input.SetTextWithoutNotify(CalcText(key));
        input.onValueChanged.AddListener(value =>
        {
            calculatorInputs[key] = value;
            UpdateCalculatorResults();
        });
        row.name = key;
        return input;
    }

    private RectTransform CalculatorRow(Transform parent)
    {
        var row = Rect("CalculatorParameter", parent, Vector2.zero, Vector2.one);
        var layout = row.gameObject.AddComponent<LayoutElement>();
        layout.minHeight = layout.preferredHeight = ButtonHeight + 6;
        return row;
    }

    private string CalcText(string key) => calculatorInputs.TryGetValue(key, out var value) ? value ?? "" : "";

    private void SetCalc(string key, double? value) => calculatorInputs[key] =
        value?.ToString("0.##########", CultureInfo.InvariantCulture) ?? "";

    private void SetCalc(string key, float value) => calculatorInputs[key] = value.ToString("G7", CultureInfo.InvariantCulture);

    private static bool TryCalcValue(string raw, out double value) =>
        (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
         double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out value)) &&
        !double.IsNaN(value) && !double.IsInfinity(value);

    private double ReadCalcValue(string key, double min = 0, double max = double.PositiveInfinity,
        bool optional = false, bool aboveMin = false)
    {
        string raw = CalcText(key);
        string label = calculatorLabels.TryGetValue(key, out var name) ? name : key;
        string issue;
        if (string.IsNullOrWhiteSpace(raw))
            issue = optional ? null : Tr($"填写「{label}」。", $"Enter {label}.");
        else if (!TryCalcValue(raw, out double value))
            issue = Tr($"「{label}」需要有效数字。", $"Enter a valid number for {label}.");
        else if (value < min || value > max || (aboveMin && value == min))
        {
            string range = double.IsInfinity(max) ? (aboveMin ? "> " : "≥ ") + Number(min) : Number(min) + "–" + Number(max);
            issue = Tr($"「{label}」的范围是 {range}。", $"{label} must be {range}.");
        }
        else
            return value;
        if (issue != null)
        {
            calculatorIssues.Add(issue);
            if (calculatorFields.TryGetValue(key, out var field))
                field.GetComponent<Outline>().effectColor = DeficitColor;
        }
        return double.NaN;
    }

    private void UpdateCalculatorResults()
    {
        Clear(calculatorResults);
        calculatorIssues.Clear();
        foreach (var field in calculatorFields.Values)
            field.GetComponent<Outline>().effectColor = field.isFocused ? HeaderColor : InputBorder;
        DetailSection(calculatorResults, Tr("计算结果", "Results"), OutputSectionColor);
        switch (calculatorMode)
        {
            case CalculatorMode.Heat:
                ShowHeatCalculation();
                break;
            case CalculatorMode.Food:
                ShowFoodCalculation();
                break;
            case CalculatorMode.Breeding:
                ShowBreedingCalculation();
                break;
            case CalculatorMode.Stock:
                ShowStockCalculation();
                break;
            case CalculatorMode.Arithmetic:
                ShowArithmeticCalculation();
                break;
        }
        if (calculatorIssues.Count > 0)
            AddMessage(calculatorResults, string.Join("\n", calculatorIssues.Distinct()), DeficitColor).transform.SetSiblingIndex(1);
    }

    private void ShowBreedingCalculation()
    {
        double adults = ReadCalcValue("breed.animals");
        bool useHappiness = CalcText("breed.mode") == "happiness";
        double rate = useHappiness ? ShowHappinessCalculation() : ReadCalcValue("breed.rate");
        double duration = ReadCalcValue("breed.duration"), reserve = ReadCalcValue("breed.reserve", max: 100);
        double eggs = adults * rate;
        double total = eggs * duration;
        double foodEggs = total * (1 - reserve / 100);
        Result(Tr("每周期产蛋", "Eggs per cycle"), eggs, Tr(" 枚/周期", " eggs/cycle"));
        Result(Tr("指定周期内总产蛋", "Eggs laid in the selected period"), total, Tr(" 枚", " eggs"), inline: true);
        Result(Tr("指定周期内可取用的蛋", "Eggs available in the selected period"), foodEggs, Tr(" 枚", " eggs"), inline: true);
        if (!string.IsNullOrWhiteSpace(CalcText("breed.cracking")))
            Result(Tr("打蛋热量", "Cracking yield"), foodEggs * ReadCalcValue("breed.cracking"), " kcal", inline: true);
        if (!string.IsNullOrWhiteSpace(CalcText("breed.offspring")))
            Result(Tr("孵化养成后掉落热量", "Raised offspring yield"), foodEggs * ReadCalcValue("breed.offspring"), " kcal", inline: true);
        if (useHappiness)
            Formula(Tr("驯化个体每点正幸福度增加 2.25 倍基础速率。痛苦时产蛋为零。狭窄、封闭或热量耗尽可选「繁殖暂停」。",
                "Each positive happiness point adds 2.25 times the base rate when tame. Miserable critters lay no eggs. Choose Breeding paused for cramped, confined, or starved critters."));
        Formula(Tr("可取用的蛋 = 成体数 × 每只每周期产蛋 × 周期数 ×（1 − 留种比例）。两种热量分别按同一批蛋估算。",
            "Available eggs = adults × eggs per adult per cycle × cycles × (1 − share kept). Both food uses are calculated for the same eggs."));
    }

    private double ShowHappinessCalculation()
    {
        double baseRate = ReadCalcValue("breed.baseRate");
        double happiness = ReadCalcValue("breed.happiness", min: double.NegativeInfinity);
        if (double.IsNaN(happiness))
            return double.NaN;

        string species = CalcText("breed.species");
        var native = species.Length > 0 ? Assets.TryGetPrefab(new Tag(species))?.GetDef<HappinessMonitor.Def>() : null;
        bool miserable = happiness <= (native?.miserableThreshold ?? -10);
        string mood = miserable ? Tr("痛苦", "Miserable") :
            happiness <= (native?.glumThreshold ?? -1) ? Tr("郁闷", "Glum") :
            happiness >= (native?.happyThreshold ?? 1) ? Tr("快乐", "Happy") : Tr("满足", "Satisfied");
        bool tame = CalcText("breed.tameness") == "tame";
        bool canBreed = CalcText("breed.activity") != "paused" && !miserable;
        // U60 HappinessMonitor adds a positive multiplier of 2.25 per point for tame critters.
        double multiplier = canBreed ? 1 + (tame ? 2.25 * Math.Max(0, happiness) : 0) : 0;
        double rate = baseRate * multiplier;
        string status = canBreed ? "" : Tr(" · 繁殖暂停", " · Breeding paused");
        AddMessage(calculatorResults, Tr($"幸福度 {Number(happiness, withSign: true)} · {mood}",
            $"Happiness {Number(happiness, withSign: true)} · {mood}") + status, canBreed ? SecondaryColor : DeficitColor);
        Result(Tr("繁殖倍率", "Breeding multiplier"), multiplier, "×", inline: true);
        Result(Tr("每只每周期繁殖度", "Reproduction progress per adult per cycle"), rate * 100, Tr("%/周期", "%/cycle"), inline: true);
        return rate;
    }

    private void ShowStockCalculation()
    {
        double stock = ReadCalcValue("stock.inventory"), produced = ReadCalcValue("stock.produced");
        double consumed = ReadCalcValue("stock.consumed"), duration = ReadCalcValue("stock.duration", optional: true);
        double net = produced - consumed;
        string unit = CalcText("stock.unit");
        if (unit.Length == 0)
            unit = Tr("单位", "units");
        Result(Tr("每周期净值", "Net per cycle"), net, " " + unit + Tr("/周期", "/cycle"));
        if (net >= 0 && !double.IsInfinity(net))
            AddMessage(calculatorResults, Tr("按所设产耗，库存持平或增长。", "Stock stays level or grows at the given rates."), SecondaryColor);
        else
            Result(Tr("库存可支撑", "Stock lasts"), stock >= 0 && net < 0 ? stock / -net : double.NaN, Tr(" 周期", " cycles"));
        if (duration >= 0)
        {
            double projection = stock + net * duration;
            Result(Tr("计划期末库存", "Stock at end of plan"), Math.Max(0, projection), " " + unit);
            if (projection < 0)
                Result(Tr("计划期内尚缺", "Shortfall over the plan"), -projection, " " + unit);
        }
        Formula(Tr("净值 = 产出 − 消耗。每周期有缺口时，续航 = 库存 ÷ 每周期缺口。",
            "Net = output − consumption. With a deficit, runway = stock ÷ deficit per cycle."));
    }

    private void Result(string title, double amount, string unit, bool inline = false)
    {
        string display = Math.Abs(amount) is >= 1e9 or > 0 and < 0.0005 ? amount.ToString("G10") : Number(amount);
        string result = double.IsNaN(amount) || double.IsInfinity(amount) ? "—" : display + unit;
        if (inline)
        {
            AddLabeledValue(calculatorResults, title, result);
            return;
        }
        AddMessage(calculatorResults, title, SecondaryColor);
        var value = AddMessage(calculatorResults, result);
        value.fontSize = BodyTextSize + 7;
        value.GetComponent<LayoutElement>().minHeight = ButtonHeight + 10;
    }

    private void Formula(string text) => AddMessage(calculatorResults, text, SecondaryColor);

    private void CalculatorChoices(string key, params (string Value, string Title)[] choices)
    {
        calculatorInputs.TryAdd(key, choices[0].Value);
        var row = CalculatorRow(calculatorSetup);
        ConfigureControls(row);
        foreach (var choice in choices)
        {
            var button = MakeButton(row, choice.Title, () =>
            {
                calculatorInputs[key] = choice.Value;
                RefreshCalculatorSetup();
            }, 1, CalcText(key) == choice.Value ? HeaderColor : ButtonColor);
            button.GetComponent<LayoutElement>().flexibleWidth = 1;
        }
    }
}
