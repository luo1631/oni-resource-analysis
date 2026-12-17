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
    private RectTransform ranchView;
    private RectTransform ranchAnimals;
    private RectTransform ranchDetails;
    private KButton animalModeButton;
    private KButton plantModeButton;
    private TextMeshProUGUI ranchListTitle;
    private TextMeshProUGUI ranchMetricTitle;
    private TextMeshProUGUI ranchDetailTitle;
    private bool showPlants;
    private int? selectedAnimal;
    private int? selectedPlant;
    private readonly Dictionary<int, (KImage Image, Color Background)> ranchRows = new();
    private readonly HashSet<(int World, int Site, Tag Species)> collapsedRanchGroups = new();

    private void BuildRanchView(RectTransform parent)
    {
        ranchView = Rect("RanchView", parent, Vector2.zero, Vector2.one);
        float modeHeight = ButtonHeight + 4;
        var modes = TopBand("RanchModes", ranchView, modeHeight);
        ConfigureControls(modes);
        animalModeButton = MakeButton(modes, Tr("动物", "Animals"), () => SetPlantMode(false), 85);
        plantModeButton = MakeButton(modes, Tr("植物", "Plants"), () => SetPlantMode(true), 85);
        var animalHeading = TopBand("RanchHeading", ranchView, ColumnHeight, modeHeight, right: 0.46f);
        ranchListTitle = Label(animalHeading, "", BodyTextSize);
        ranchListTitle.margin = new Vector4(8, 0, 4, 0);
        Place(ranchListTitle.rectTransform, Vector2.zero, new Vector2(0.65f, 1));
        ranchMetricTitle = FitText(Label(animalHeading, "", BodyTextSize - 1, TextAlignmentOptions.Right, SecondaryColor), MinimumTextSize);
        Place(ranchMetricTitle.rectTransform, new Vector2(0.65f, 0), new Vector2(0.98f, 1));
        var detailHeading = TopBand("ForecastHeading", ranchView, ColumnHeight, modeHeight, left: 0.48f);
        ranchDetailTitle = FitText(Label(detailHeading, Tr("繁殖和补给", "Breeding and feed"), BodyTextSize), MinimumTextSize);
        ranchDetailTitle.margin = new Vector4(8, 0, 4, 0);
        ranchAnimals = MakeScrollArea(ranchView, "RanchList", Vector2.zero, new Vector2(0.46f, 1), modeHeight + ColumnHeight);
        ranchDetails = MakeScrollArea(ranchView, "RanchDetails", new Vector2(0.48f, 0), Vector2.one, modeHeight + ColumnHeight);
        ranchView.gameObject.SetActive(false);
    }

    private void SetPlantMode(bool enabled)
    {
        if (showPlants == enabled)
            return;
        showPlants = enabled;
        ranchAnimals.anchoredPosition = ranchDetails.anchoredPosition = Vector2.zero;
        RememberView();
        RenderRanches();
    }

    private void RenderRanches()
    {
        Clear(ranchAnimals, preservePosition: true);
        ranchRows.Clear();
        SelectTab(animalModeButton, !showPlants);
        SelectTab(plantModeButton, showPlants);
        ranchListTitle.text = showPlants ? Tr("栽培植物", "Farmed plants") : Tr("养殖动物", "Ranched critters");
        ranchMetricTitle.text = showPlants ? Tr("距成熟", "Until ripe") : Tr("产蛋 / 周期", "Eggs / cycle");
        if (showPlants)
        {
            RenderPlants();
            return;
        }
        var ranches = world?.Ranches;
        if (ranches == null || ranches.Count == 0)
        {
            selectedAnimal = null;
            Clear(ranchDetails);
            ranchDetailTitle.text = Tr("繁殖和补给", "Breeding and feed");
            AddMessage(ranchAnimals, Tr("当前星球没有可统计的畜舍或水池动物。", "No critters in tracked stables or ponds."), SecondaryColor);
            return;
        }

        var orderedRanches = ranches.OrderByDescending(item => item.ConfirmedStable).ThenBy(item => item.Name).ToArray();
        ranchListTitle.text += $" ({orderedRanches.Sum(ranch => ranch.Animals.Count)})";
        var selectedRanch = orderedRanches.FirstOrDefault(ranch => ranch.Animals.Any(animal => animal.Id == selectedAnimal))
            ?? orderedRanches[0];
        var selected = selectedRanch.Animals.FirstOrDefault(animal => animal.Id == selectedAnimal)
            ?? selectedRanch.Animals.FirstOrDefault(animal => !animal.AfterMaturity && animal.LifetimeEggs.HasValue)
            ?? selectedRanch.Animals[0];

        foreach (var ranch in orderedRanches)
        {
            DetailSection(ranchAnimals, ranch.Name + $" · {ranch.Animals.Count}", TableSectionColor);
            int index = 0;
            foreach (var species in ranch.Animals.GroupBy(item => item.AdultTag).OrderBy(group => PrefabName(group.Key)))
            {
                var animals = species.OrderBy(item => item.Name).ThenBy(item => item.Id).ToArray();
                var key = (world.Id, ranch.Site, species.Key);
                bool collapsed = collapsedRanchGroups.Contains(key);
                var toggle = MakeButton(ranchAnimals, null, () =>
                {
                    if (!collapsedRanchGroups.Remove(key))
                        collapsedRanchGroups.Add(key);
                    RememberFolds();
                    RenderRanches();
                }, 0, Blend(ListSurfaceColor, TableSectionColor, 0.08f));
                toggle.name = "ToggleRanchInstances";
                string name = (collapsed ? "+ " : "− ") + PrefabName(species.Key) + $" ({animals.Length})";
                FitText(Label(WithIcon((RectTransform)toggle.transform, species.Key.ToString(), compactUi ? 12 : 16),
                    name, BodyTextSize, color: TableSectionColor), MinimumTextSize);
                if (collapsed)
                    continue;
                foreach (var animal in animals)
                    AddAnimalRow(ranch, animal, index++);
            }
        }
        ShowAnimal(selectedRanch, selected);
    }

    private void AddAnimalRow(RanchReport ranch, AnimalForecast animal, int index)
    {
        AddRanchRow("RanchAnimal", animal.Id, animal.PrefabId, animal.Name, EggRate(animal.EggsPerCycle), index,
            () => ShowAnimal(ranch, animal));
    }

    private void AddRanchRow(string rowName, int id, string icon, string title, string metric,
        int index, System.Action open, Color? metricColor = null)
    {
        Color background = index % 2 == 0 ? RowColor : AlternateRowColor;
        var button = MakeButton(ranchAnimals, null, open, 0, background);
        button.name = rowName;
        var row = (RectTransform)button.transform;
        var name = Rect("Resident", row, Vector2.zero, new Vector2(0.70f, 1));
        var caption = FitText(Label(WithIcon(name, icon, compactUi ? 12 : 18), title, BodyTextSize), MinimumTextSize);
        AddValue(row, 0.70f, 1, metric, metricColor ?? SecondaryColor);
        Tip(button, title, caption);
        ranchRows[id] = (button.bgImage, background);
    }

    private void HighlightRanchRow(int id)
    {
        foreach (var row in ranchRows)
            row.Value.Image.color = row.Key == id ? SelectedColor : row.Value.Background;
    }

    private void RenderPlants()
    {
        var plants = world?.Plants.Where(plant => plant != null).OrderBy(plant => PrefabName(plant.PrefabID()))
            .ThenBy(plant => Grid.PosToCell(plant)).ToArray() ?? Array.Empty<GameObject>();
        if (plants.Length == 0)
        {
            selectedPlant = null;
            Clear(ranchDetails);
            ranchDetailTitle.text = Tr("生长与收获", "Growth and harvest");
            AddMessage(ranchAnimals, Tr("当前星球没有可统计的栽培植物。", "No farmed plants to report on this world."), SecondaryColor);
            return;
        }
        ranchListTitle.text += $" ({plants.Length})";

        foreach (var species in plants.GroupBy(plant => plant.PrefabID()))
        {
            string name = PrefabName(species.Key);
            string icon = species.Key.ToString();
            DetailSection(ranchAnimals, name + $" ({species.Count()})", TableSectionColor, icon);
            int index = 0;
            foreach (var plant in species)
            {
                double? ripe = world.HarvestTimings.TryGetValue(plant, out var harvests) ? harvests.Min(timing => timing.RipeIn) : null;
                string metric = ripe == 0 ? Tr("已成熟", "Ready") : Cycles(ripe);
                string label = InstanceName(plant, name) + " " + InstanceCell(plant);
                AddRanchRow("RanchPlant", plant.GetInstanceID(), icon, label, metric, index++,
                    () => ShowPlant(plant), ripe == 0 ? SurplusColor : SecondaryColor);
            }
        }
        ShowPlant(plants.FirstOrDefault(plant => plant.GetInstanceID() == selectedPlant) ?? plants[0]);
    }

    private void ShowPlant(GameObject plant)
    {
        if (plant == null)
            return;
        int id = plant.GetInstanceID();
        Clear(ranchDetails, preservePosition: selectedPlant == id);
        selectedPlant = id;
        HighlightRanchRow(id);
        ranchDetailTitle.text = InstanceName(plant, PrefabName(plant.PrefabID())) + Tr(" · 产耗 / 周期", " · Flows / cycle");
        AddInstanceStatus(ranchDetails, plant);
        MakeButton(ranchDetails, Tr("在殖民地定位", "Locate in colony"), () => LocateEntity(plant), 0);
        ShowHarvestTiming(ranchDetails, plant);
        AddInspectorFlows(ranchDetails, ReadInstanceFlows(plant).ToArray(), material: false);
    }

    private void ShowAnimal(RanchReport ranch, AnimalForecast animal)
    {
        Clear(ranchDetails, preservePosition: selectedAnimal == animal.Id);
        selectedAnimal = animal.Id;
        HighlightRanchRow(animal.Id);

        ranchDetailTitle.text = animal.Name;
        DetailSection(ranchDetails, Tr("状态", "Status"), TableSectionColor, animal.PrefabId);
        AddMessage(ranchDetails, animal.Status, TextColor);
        if (animal.Entity != null)
        {
            AddRanchMetric(Tr("所在位置", "Location"), InstanceCell(animal.Entity));
            MakeButton(ranchDetails, Tr("在殖民地定位", "Locate in colony"), () => LocateEntity(animal.Entity), 0);
        }
        if (animal.WaterCells is int waterCells)
            AddRanchMetric(Tr("连通水域", "Connected pond"), Tr($"{waterCells} 格", $"{waterCells} cells"));
        AddRanchMetric(Tr("年龄 / 自然寿命", "Age / Natural lifespan"),
            Cycles(animal.Age) + " / " + Cycles(animal.NaturalLife));
        if (animal.DeathIn.HasValue)
            AddRanchMetric(Tr("距自然死亡", "Time to natural death"), Cycles(animal.DeathIn));
        if (animal.MaturesIn.HasValue)
            AddRanchMetric(Tr("距成年", "Time to adulthood"), Cycles(animal.MaturesIn));
        DetailSection(ranchDetails, Tr("繁殖", "Breeding"), TableSectionColor);
        AddRanchMetric(Tr("预计终生产蛋", "Estimated lifetime eggs"), Eggs(animal.LifetimeEggs));
        AddRanchMetric(animal.AfterMaturity ? Tr("成年后每周期产蛋", "Adult eggs per cycle") : Tr("每周期产蛋", "Eggs per cycle"),
            EggRate(animal.EggsPerCycle));
        if (animal.NextEggIn.HasValue)
            AddRanchMetric(Tr("距下次产蛋", "Time to next egg"), Cycles(animal.NextEggIn));
        AddEggHeat(animal, Tr("打蛋热量", "Cracking yield"), animal.CrackedEggKcal);
        AddEggHeat(animal, Tr("孵化养成后掉落热量", "Raised offspring yield"), animal.RaisedOffspringKcal);
        if (animal.Drops.Count > 0)
        {
            DetailSection(ranchDetails, Tr("死亡掉落 · 单次", "Death drops per critter"), OutputSectionColor);
            foreach (var drop in animal.Drops)
                AddRanchMetric(GameText.Label(drop.Product.ToString()), Number(drop.Kg) + " kg");
        }
        ShowAnimalDiet(ranch, animal);
    }

    private void ShowAnimalDiet(RanchReport ranch, AnimalForecast animal)
    {
        if (animal.Diets.Count == 0 && !animal.HasUnquantifiedDiet)
            return;
        DetailSection(ranchDetails, Tr("食谱与产物", "Diet and products"), OutputSectionColor);
        if (!string.IsNullOrEmpty(animal.DietBasis))
            AddMessage(ranchDetails, animal.DietBasis, SecondaryColor);
        var plan = animal.Entity == null ? null : animal.Entity.GetComponent<CritterDietPlan>();
        if (plan != null)
            AddMessage(ranchDetails, Tr("勾选用于理论统计，清空后跟随上周期进食。", "Choose foods to plan. Clear all to use last cycle’s meals."), SecondaryColor);
        if (plan != null && ranch.ConfirmedStable)
        {
            var peers = ranch.Animals.Where(peer => peer.Id != animal.Id && peer.AdultTag == animal.AdultTag && peer.Entity != null)
                .Select(peer => peer.Entity.GetComponent<CritterDietPlan>()).Where(peer => peer != null).ToArray();
            if (peers.Length > 0)
            {
                var checkedFoods = animal.Diets.Where(food => food.Checked).Select(food => food.Food).ToArray();
                var apply = MakeButton(ranchDetails, Tr($"应用到同舍同种 ({peers.Length})", $"Apply to same species in stable ({peers.Length})"), () =>
                {
                    foreach (var peer in peers)
                        peer.ApplyFoods(checkedFoods);
                    PlannerSession.Refresh();
                }, 0);
                apply.name = "ApplyRanchDietToPeers";
                EnableButton(apply, checkedFoods.Length > 0);
                Tip(apply, checkedFoods.Length == 0 ? Tr("先勾选食物", "Choose foods first") : Tr("替换同舍同种的分析食谱", "Replace diet plans for this species here"));
            }
        }
        int index = 0;
        foreach (var diet in animal.Diets.OrderByDescending(diet => diet.Checked).ThenByDescending(diet => diet.Share)
                     .ThenBy(diet => GameText.Label(diet.Food.ToString())))
        {
            string food = diet.Food.ToString();
            var unit = diet.Type == Diet.Info.FoodType.EatPlantDirectly ? FlowUnit.PlantGrowth : FlowUnit.Kilograms;
            string name = GameText.Label(food);
            string amount = diet.Consumed is double consumed
                ? CompactNumber(consumed) + " " + UnitSymbol(unit) + Tr("/周期", "/cycle") : Tr("用量待确认", "Rate pending");
            string usage = diet.Share is double share ? Tr($"占 {share:P0}", $"{share:P0} of diet") : Tr("单独供给时", "If fed alone");
            string production = diet.Product.IsValid && diet.Produced > 0
                ? Tr("产出 ", "Produces ") + GameText.Label(diet.Product.ToString()) + " " + Number(diet.Produced) + Tr(" kg/周期", " kg/cycle")
                : "";
            var button = MakeButton(ranchDetails, null, () =>
            {
                if (plan == null)
                    return;
                plan.Toggle(diet.Food);
                PlannerSession.Refresh();
            }, 0, index++ % 2 == 0 ? RowColor : AlternateRowColor);
            button.name = "RanchDietChoice";
            EnableButton(button, plan != null);
            var row = (RectTransform)button.transform;
            float height = ButtonHeight + (compactUi ? 12 : 16);
            var layout = row.GetComponent<LayoutElement>();
            layout.minHeight = layout.preferredHeight = height;
            AddCheckMark(row).SetActive(diet.Checked);
            var title = Rect("DietChoiceName", row, new Vector2(0, 0.45f), new Vector2(0.54f, 1));
            title.offsetMin = new Vector2(compactUi ? 15 : 24, 0);
            var foodName = FitText(Label(WithIcon(title, food, compactUi ? 12 : 16), name, BodyTextSize), MinimumTextSize);
            var values = Rect("DietConsumption", row, new Vector2(0.54f, 0.45f), Vector2.one);
            AddValue(values, 0, 1, amount, TextColor);
            var description = Rect("DietProduction", row, Vector2.zero, new Vector2(1, 0.45f));
            var info = FitText(Label(description, usage + (production.Length > 0 ? " · " + production : ""),
                BodyTextSize - 1, color: SecondaryColor), MinimumTextSize - 1);
            info.margin = new Vector4(compactUi ? 24 : 35, 0, 5, 0);
            Tip(button, name, foodName);
        }
        if (animal.HasUnquantifiedDiet)
            AddMessage(ranchDetails, Tr("部分觅食行为的用量待确认。", "Some feeding behaviors are unquantified."), SecondaryColor);
        foreach (var feed in animal.Feeds.Where(item => animal.Diets.Any(diet => diet.Food.ToString() == item.Id)))
        {
            string stock = Tr("同区喂食器现有 ", "Feeder stock in this area ") + Number(feed.StockKg) + " kg";
            string runway = feed.KgPerCycle > 0
                ? "\n" + Tr("按区内需求约可供 ", "At local demand, roughly ") + Cycles(feed.StockKg / feed.KgPerCycle) : "";
            AddMessage(ranchDetails, stock + runway, SecondaryColor, feed.Id);
        }
    }

    private void AddEggHeat(AnimalForecast animal, string name, double? heat)
    {
        if (heat is not double perEgg)
            return;
        string egg = Number(perEgg) + Tr(" kcal/枚", " kcal/egg");
        string value = animal.EggsPerCycle is double rate ? Number(rate * perEgg) + Tr(" kcal/周期", " kcal/cycle") : egg;
        AddRanchMetric(name, value);
        string lifetime = animal.LifetimeEggs is double count
            ? "\n" + Tr("预计终生换算 ", "Estimated lifetime equivalent ") + Number(count * perEgg) + " kcal" : "";
        Help(ranchDetails, name + Tr("换算依据", " calculation"), egg + lifetime + "\n" +
            Tr("按蛋种概率加权。两种用途分别按同一批蛋估算。", "Weighted by egg odds. Each use is calculated for the same eggs."));
    }

    private RectTransform AddRanchMetric(string name, string value) => AddLabeledValue(ranchDetails, name, value);

    private void ShowHarvestTiming(RectTransform parent, GameObject plant)
    {
        if (!world.HarvestTimings.TryGetValue(plant, out var harvests))
            return;
        DetailSection(parent, Tr("收获时间", "Harvest timing"), OutputSectionColor);
        ShowRange(Tr("收获节拍 ", "Harvest interval "), harvests.Select(time => time.Interval));
        ShowRange(Tr("距成熟 ", "Until ripe "), harvests.Select(time => time.RipeIn), Tr("已成熟", "Ready"));
        ShowRange(Tr("距自然掉落（未人工收获） ", "Until natural drop without manual harvest "), harvests.Select(time => time.NaturalHarvestIn));
        if (harvests.Any(time => time.Stalled))
            AddMessage(parent, Tr("部分生长暂停，恢复后重算。", "Some growth is paused. Refresh after recovery."), SecondaryColor);

        void ShowRange(string label, IEnumerable<double?> estimates, string whenZero = null)
        {
            var known = estimates.Where(value => value.HasValue).Select(value => value.Value).ToArray();
            if (known.Length == 0)
                return;
            double low = known.Min(), high = known.Max();
            if (low == 0 && high == 0 && whenZero != null)
            {
                AddMessage(parent, whenZero, SecondaryColor);
                return;
            }
            string value = PlanningMath.NearlyEqual(low, high) ? Cycles(low) :
                Number(low) + "–" + Cycles(high);
            AddMessage(parent, label + value, SecondaryColor);
        }
    }

    private static string Cycles(double? value) => value.HasValue ? SupplyWindow.Time(value.Value) + Tr(" 周期", " cycles") : "—";
    private static string Eggs(double? value) => value.HasValue ? Number(value.Value) + Tr(" 枚", " eggs") : "—";
    private static string EggRate(double? value) => value.HasValue ? CompactNumber(value.Value) + Tr(" 枚/周期", " eggs/cycle") : "—";

}
