using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private void BuildHeatInputs()
    {
        CalculatorChoices("heat.solve", ("energy", Tr("求热量", "Heat")), ("temperature", Tr("求目标温度", "Target temp.")),
            ("mass", Tr("求质量", "Mass")), ("specific", Tr("求比热容", "Specific heat")));
        string solve = CalcText("heat.solve");
        if (solve != "specific")
        {
            calculatorInputs.TryAdd("heat.material", "Water");
            AddCalculatorPresets("heat.material", Tr("选材料", "Choose material"),
                Tr("选材后填入比热容，可手动调整。", "Selecting a material fills in its specific heat. You can edit it."), ElementLoader.elements
                .Where(element => element != null && element.tag.IsValid && element.specificHeatCapacity > 0)
                .Select(element => new CalculatorPreset(element.tag.ToString(), Plain(element.name),
                    () => SetCalc("heat.specific", element.specificHeatCapacity))));
            CalculatorField("heat.specific", Tr("比热容 (DTU/g·℃)", "Specific heat (DTU/g·°C)"), "4.179");
        }
        if (solve != "mass")
            CalculatorField("heat.mass", Tr("质量 (kg)", "Mass (kg)"), "1000");
        CalculatorField("heat.start", Tr("初温 (℃)", "Initial temperature (°C)"), "20");
        if (solve != "temperature")
            CalculatorField("heat.end", Tr("目标温度 (℃)", "Target temperature (°C)"), "30");
        if (solve != "energy")
            CalculatorField("heat.energy", Tr("热量变化 (kDTU)", "Heat change (kDTU)"), "41790");
    }

    private void ShowHeatCalculation()
    {
        string solve = CalcText("heat.solve");
        double start = ReadCalcValue("heat.start", -273.15);
        double end = solve == "temperature" ? double.NaN : ReadCalcValue("heat.end", -273.15);
        double energy = solve == "energy" ? double.NaN : ReadCalcValue("heat.energy", double.NegativeInfinity);
        double mass = solve == "mass" ? double.NaN : ReadCalcValue("heat.mass", aboveMin: solve != "energy");
        double specific = solve == "specific" ? double.NaN : ReadCalcValue("heat.specific", aboveMin: true);
        double delta = end - start;
        switch (solve)
        {
            case "temperature":
                double target = start + energy / (mass * specific);
                if (target < -273.15)
                {
                    calculatorIssues.Add(Tr("算出的温度低于绝对零度。", "The calculated temperature is below absolute zero."));
                    target = double.NaN;
                }
                Result(Tr("目标温度", "Target temperature"), target, " ℃");
                Formula(Tr("目标温度 = 初温 + 热量变化 ÷（质量 × 比热容）。", "Target = initial temperature + heat change ÷ (mass × specific heat)."));
                break;
            case "mass":
            case "specific":
                bool massTarget = solve == "mass";
                double answer = energy / (delta * (massTarget ? specific : mass));
                if (delta == 0)
                    calculatorIssues.Add(Tr("初温和目标温度相同，无法反推质量或比热容。", "A zero temperature change cannot determine mass or specific heat."));
                else if (answer < 0 || (!massTarget && answer == 0))
                    calculatorIssues.Add(Tr("检查热量正负和温度变化方向。", "Check the signs of heat and temperature change."));
                Result(massTarget ? Tr("质量", "Mass") : Tr("比热容", "Specific heat"),
                    delta != 0 && (massTarget ? answer >= 0 : answer > 0) ? answer : double.NaN,
                    massTarget ? " kg" : Tr(" DTU/g·℃", " DTU/g·°C"));
                Formula(massTarget ? Tr("质量 = 热量变化 ÷（比热容 × 温差）。", "Mass = heat change ÷ (specific heat × temperature change).") :
                    Tr("比热容 = 热量变化 ÷（质量 × 温差）。", "Specific heat = heat change ÷ (mass × temperature change)."));
                break;
            default:
                Result(Tr("热量变化", "Heat change"), mass * specific * delta, " kDTU");
                Formula(Tr("热量变化 = 质量 × 比热容 ×（目标温度 − 初温）。", "Heat change = mass × specific heat × (target − initial temperature)."));
                break;
        }
        Formula(Tr("适用于比热容不变的同相升降温。升温用正热量，降温用负热量。",
            "Use within one phase at constant specific heat. Heating is positive and cooling is negative."));
    }

    private static readonly string[] FoodEntryFields = { "item", "portions", "kcal" };
    private int FoodRows => int.TryParse(CalcText("food.rows"), out int count) && count > 0 ? count : 1;
    private static string FoodKey(int index, string field) => index == 0 ? "food." + field : $"food.{index}.{field}";

    private void BuildFoodInputs()
    {
        var foods = Assets.GetPrefabsWithComponent<Edible>().Where(item => item != null).Select(item =>
            (Tag: item.PrefabID(), Energy: GameRecipes.RecipeQuantity(item.PrefabID(), 1)))
            .Where(food => food.Energy.Unit == FlowUnit.Kilocalories).ToArray();
        int count = FoodRows;
        for (int index = 0; index < count; index++)
        {
            int line = index;
            string item = FoodKey(line, "item"), heat = FoodKey(line, "kcal");
            DetailSection(calculatorSetup, Tr($"食物 {line + 1}", $"Food {line + 1}"), TableSectionColor);
            AddCalculatorPresets(item, Tr("选食物", "Choose food"),
                Tr("选择食物后填入每份热量。", "Selecting a food fills in its calories per portion."), foods.Select(food => new CalculatorPreset(
                food.Tag.ToString(), GameText.Label(food.Tag.ToString()), () => SetCalc(heat, food.Energy.Amount))));
            CalculatorField(FoodKey(line, "portions"), Tr($"第 {line + 1} 项份数", $"Portions for food {line + 1}"), "1");
            CalculatorField(heat, Tr($"第 {line + 1} 项每份热量 (kcal)", $"kcal per portion for food {line + 1}"));
            if (count > 1)
                MakeButton(calculatorSetup, Tr($"移除食物 {line + 1}", $"Remove food {line + 1}"), () => RemoveFood(line), 0).name = "RemoveCalculatorFood";
        }
        MakeButton(calculatorSetup, Tr("＋ 添加食物", "+ Add food"), () =>
        {
            calculatorInputs["food.rows"] = (FoodRows + 1).ToString(CultureInfo.InvariantCulture);
            RefreshCalculatorSetup();
        }, 0).name = "AddCalculatorFood";
        DetailSection(calculatorSetup, Tr("供餐需求", "Food demand"), TableSectionColor);
        CalculatorField("food.people", Tr("复制人人数", "Duplicants"), "1");
        CalculatorField("food.need", Tr("每人每周期需量 (kcal)", "Per duplicant per cycle (kcal)"), "1000");
    }

    private void RemoveFood(int index)
    {
        int count = FoodRows;
        for (int row = index; row < count - 1; row++)
            foreach (string field in FoodEntryFields)
                calculatorInputs[FoodKey(row, field)] = CalcText(FoodKey(row + 1, field));
        foreach (string field in FoodEntryFields)
            calculatorInputs.Remove(FoodKey(count - 1, field));
        calculatorInputs["food.rows"] = (count - 1).ToString(CultureInfo.InvariantCulture);
        RefreshCalculatorSetup();
    }

    private void ShowFoodCalculation()
    {
        double total = 0;
        for (int line = 0; line < FoodRows; line++)
        {
            double count = ReadCalcValue(FoodKey(line, "portions"));
            double density = ReadCalcValue(FoodKey(line, "kcal"), optional: count == 0);
            total += count == 0 ? 0 : count * density;
        }
        double people = ReadCalcValue("food.people");
        double need = ReadCalcValue("food.need", optional: people == 0, aboveMin: people > 0);
        Result(Tr("总热量", "Total food energy"), total, " kcal");
        Result(Tr("每周期需求", "Demand per cycle"), people == 0 ? 0 : people * need, Tr(" kcal/周期", " kcal/cycle"));
        Result(Tr("可供", "Food lasts"), people > 0 && need > 0 ? total / (people * need) : double.NaN, Tr(" 周期", " cycles"));
        Formula(Tr("总热量 = 各项份数 × 每份热量之和。可供周期 = 总热量 ÷ 每周期需求。",
            "Total = sum of portions × calories per portion. Cycles of food = total ÷ demand per cycle."));
    }

    private void BuildBreedingInputs()
    {
        var colony = world?.Ranches.SelectMany(ranch => ranch.Animals).Where(animal => !animal.AfterMaturity && animal.EggsPerCycle.HasValue)
            .GroupBy(animal => animal.AdultTag).ToDictionary(group => group.Key) ?? new Dictionary<Tag, IGrouping<Tag, AnimalForecast>>();
        var live = colony.Values.Select(group => new CalculatorPreset(group.Key.ToString(), PrefabName(group.Key), () =>
        {
            SetCalc("breed.animals", group.Count());
            SetCalc("breed.rate", group.Average(animal => animal.EggsPerCycle.Value));
            SetCalc("breed.baseRate", GameRecipes.BaseEggRate(group.Key));
            SetCalc("breed.cracking", ColonyKcalPerEgg(group, animal => animal.CrackedEggKcal));
            SetCalc("breed.offspring", ColonyKcalPerEgg(group, animal => animal.RaisedOffspringKcal));
            var scores = group.Select(animal => animal.Entity.GetSMI<HappinessMonitor.Instance>()?.happiness?.GetTotalValue()).ToArray();
            var known = scores.Where(score => score.HasValue).Select(score => score.Value).ToArray();
            bool uniform = known.Length == scores.Length && known.Min() == known.Max();
            SetCalc("breed.happiness", uniform ? (double?)known[0] : null);
            calculatorInputs["breed.tameness"] = group.All(animal => animal.Entity.HasTag(GameTags.Creatures.Wild)) ? "wild" : "tame";
            string basis = Tr("当前速率取本星成年个体估算。", "The current rate uses the colony's adults.");
            if (known.Length > 0)
            {
                string range = Number(known.Min()) + (known.Max() == known.Min() ? "" : "–" + Number(known.Max()));
                basis += Tr($"\n已读到的幸福度 {range}。", $"\nObserved happiness {range}.");
            }
            calculatorInputs["breed.basis"] = basis;
        }));
        var native = Assets.GetPrefabsWithComponent<CreatureBrain>().Where(item => item != null &&
            item.GetDef<FertilityMonitor.Def>()?.eggPrefab.IsValid == true && !colony.ContainsKey(item.PrefabID()))
            .Select(item => new CalculatorPreset(item.PrefabID().ToString(), PrefabName(item.PrefabID()) + Tr(" · 基础", " · Base"), () =>
            {
                var plan = GameRecipes.BaseEggPlan(item.PrefabID());
                SetCalc("breed.rate", plan.Rate);
                SetCalc("breed.baseRate", plan.Rate);
                SetCalc("breed.happiness", 0d);
                calculatorInputs["breed.tameness"] = "tame";
                SetCalc("breed.cracking", plan.Cracked);
                SetCalc("breed.offspring", plan.Raised);
                calculatorInputs["breed.basis"] = Tr("取物种基础繁殖率。可按实际饲养条件修改。", "Uses the species' base breeding rate. Edit it for your ranch conditions.");
            }));
        AddCalculatorPresets("breed.species", Tr("选物种", "Choose species"),
            Tr("带入繁殖和热量数据。同种个体幸福度一致时也会填入。", "Loads breeding and food data. Also fills happiness when the animals share one score."), live.Concat(native));
        if (!string.IsNullOrEmpty(CalcText("breed.basis")))
            AddMessage(calculatorSetup, CalcText("breed.basis"), SecondaryColor);
        CalculatorChoices("breed.mode", ("rate", Tr("按已知速率", "Use a known rate")), ("happiness", Tr("按幸福度", "Use happiness")));
        CalculatorField("breed.animals", Tr("成年数量", "Adult population"), "1");
        if (CalcText("breed.mode") == "happiness")
        {
            if (!calculatorInputs.ContainsKey("breed.baseRate") && CalcText("breed.species").Length > 0)
                SetCalc("breed.baseRate", GameRecipes.BaseEggRate(new Tag(CalcText("breed.species"))));
            CalculatorField("breed.baseRate", Tr("基础产蛋（枚/只/周期）", "Base eggs per adult per cycle"), hint: Tr("选择物种带入", "From the species preset"));
            CalculatorField("breed.happiness", Tr("幸福度", "Happiness"), "0", Tr("填小动物面板中的幸福度", "Score from the critter's Conditions"));
            CalculatorChoices("breed.tameness", ("tame", Tr("驯化", "Tame")), ("wild", Tr("野生", "Wild")));
            CalculatorChoices("breed.activity", ("normal", Tr("可繁殖", "Can breed")), ("paused", Tr("繁殖暂停", "Breeding paused")));
        }
        else
            CalculatorField("breed.rate", Tr("每只每周期产蛋", "Eggs per adult per cycle"));
        CalculatorField("breed.duration", Tr("计算周期数", "Number of cycles"), "1");
        CalculatorField("breed.reserve", Tr("留种比例 (%)", "Eggs kept for breeding (%)"), "0");
        CalculatorField("breed.cracking", Tr("每枚打蛋热量 (kcal)", "Cracking yield per egg (kcal)"));
        CalculatorField("breed.offspring", Tr("每枚孵化养成热量 (kcal)", "Raised offspring yield (kcal/egg)"));
    }

    private void BuildStockInputs()
    {
        AddCalculatorPresets("stock.resource", Tr("带入理论收支", "Use estimated balance"),
            Tr("选择资源后填入库存、理论产耗与单位。", "Selecting a resource fills in its stock, estimated flows, and unit."), resources
            .Select(key => new CalculatorPreset(TrackId(key), UnitName(key), () =>
            {
                var row = world.Resources[key];
                SetCalc("stock.inventory", row.AvailableStock);
                SetCalc("stock.produced", row.Totals.Produced);
                SetCalc("stock.consumed", row.Totals.Consumed);
                calculatorInputs["stock.unit"] = UnitSymbol(key.Unit);
            })));
        CalculatorField("stock.inventory", Tr("现有库存", "Current stock"));
        CalculatorField("stock.produced", Tr("每周期产出", "Output per cycle"), "0");
        CalculatorField("stock.consumed", Tr("每周期消耗", "Consumption per cycle"));
        CalculatorField("stock.duration", Tr("计划周期数", "Planning cycles"), "", Tr("可留空", "Optional"));
    }

    private void BuildArithmeticInputs()
    {
        var input = CalculatorField("arithmetic", Tr("算式", "Expression"), "", "(120 + 30) × 2", wide: true);
        input.selectionStringAnchorPosition = input.selectionStringFocusPosition = input.text.Length;
        input.onSubmit.AddListener(_ => ArithmeticKey(input, "="));
        string[][] rows = {
            new[] { "C", "⌫", "%", "÷" }, new[] { "7", "8", "9", "×" }, new[] { "4", "5", "6", "−" },
            new[] { "1", "2", "3", "+" }, new[] { "(", "0", ")", "." }
        };
        foreach (var keys in rows)
        {
            var row = CalculatorRow(calculatorSetup);
            ConfigureControls(row);
            foreach (string key in keys)
            {
                string name = key == "⌫" ? Tr("退格", "Backspace") : key == "C" ? Tr("清空", "Clear") : key;
                var button = MakeButton(row, name, () => ArithmeticKey(input, key), 1);
                button.name = "CalculatorKey";
                button.GetComponent<UnityEngine.UI.LayoutElement>().flexibleWidth = 1;
            }
        }
        MakeButton(calculatorSetup, "=", () => ArithmeticKey(input, "="), 0, HeaderColor).name = "CalculatorEquals";
    }

    private void ArithmeticKey(KInputTextField input, string key)
    {
        string value = input.text;
        int start = Math.Min(input.selectionStringAnchorPosition, input.selectionStringFocusPosition);
        int end = Math.Max(input.selectionStringAnchorPosition, input.selectionStringFocusPosition);
        start = Math.Max(0, Math.Min(start, value.Length));
        end = Math.Max(start, Math.Min(end, value.Length));
        switch (key)
        {
            case "C":
                value = "";
                start = 0;
                break;
            case "=":
                if (CalculatorExpression.TryEvaluate(value, out double result, out _))
                {
                    value = result.ToString("G15", CultureInfo.InvariantCulture);
                    start = value.Length;
                }
                else
                    UpdateCalculatorResults();
                break;
            case "⌫":
                if (start == end && start > 0)
                    start--;
                value = value.Remove(start, end - start);
                break;
            default:
                if (value.Length - (end - start) >= input.characterLimit)
                    return;
                value = value.Remove(start, end - start).Insert(start, key);
                start += key.Length;
                break;
        }
        input.text = value;
        input.selectionStringAnchorPosition = input.selectionStringFocusPosition = start;
    }

    private void ShowArithmeticCalculation()
    {
        string expression = CalcText("arithmetic");
        bool valid = CalculatorExpression.TryEvaluate(expression, out var result, out bool divisionByZero);
        Result(Tr("结果", "Result"), valid ? result : double.NaN, "");
        if (!valid && expression.Length > 0)
            calculatorIssues.Add(divisionByZero ? Tr("除数不能为 0。", "The divisor must be nonzero.") :
                Tr("检查算式中的括号、运算符和数值范围。", "Check parentheses, operators and the number range."));
        Formula(Tr("先乘除，后加减。百分号把数值除以 100。", "Multiplication and division come first. A percent sign divides its operand by 100."));
    }
}
