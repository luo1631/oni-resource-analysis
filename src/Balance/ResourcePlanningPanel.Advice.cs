using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    // Short, actionable observations. Historical rates never establish a local outage.
    private enum Issue { Dry, Filter, Feed, Power, Food, Air, Pressure, Material, Survey, Rations, Machine }
    private sealed class Advice(Issue issue, string title, string step, string reason,
        BuildingComplete site = null, ResourceKey? resource = null, StopGroup group = null)
    {
        internal readonly StopGroup Group = group;
        internal readonly Issue Kind = issue;
        internal readonly string Title = title, Step = step, Reason = reason;
        internal readonly BuildingComplete Site = site;
        internal readonly ResourceKey? Resource = resource;
    }

    private Advice NextStep(OxygenCheck air, StopGroup[] stops = null)
    {
        var primary = ResourceAdvice(air);
        if (air == null || PlannerSession.Failure != null || primary?.Kind is Issue.Food or Issue.Rations ||
            air.Urgent || primary?.Kind == Issue.Pressure) return primary;
        var first = (stops ?? CurrentStops).FirstOrDefault();
        if (first == null) return primary;
        if (primary?.Kind == Issue.Material && first.Score < 3) return primary;
        if (primary != null && primary.Kind is not (Issue.Material or Issue.Survey or Issue.Air) && first.Score < 4)
            return primary;
        if (primary?.Kind == Issue.Air && first.Score < 3) return primary;
        return MachineAdvice(first);
    }

    private Advice ResourceAdvice(OxygenCheck air)
    {
        if (air == null || PlannerSession.Failure != null) return null;
        var focus = air.focus;
        bool Dry(BuildingComplete cell) => air.readings[cell]?.Last == DeviceState.Dry;
        bool Wet(BuildingComplete cell) => air.readings[cell] is { LastWater: >= 0, Last: DeviceState.Idle or DeviceState.Active } &&
            cell.GetComponents<ConduitConsumer>().Any(c => c.conduitType == ConduitType.Liquid &&
                c.Storage != null && c.Storage.GetMassAvailable(SimHashes.Water) > 0);
        var food = ResourceKey.FoodEnergy;
        var diet = world.Stocks.Read(food);
        bool lowFood = diet.Now is >= 0 && diet.Cycles >= 3 && diet.Mean < 0 && diet.Change < 0 &&
            diet.Now <= -diet.Mean * 2 && world.Trend(food) is { Reversal: false, Conflict: false };
        Advice Food() => new(Issue.Food, Tr("食物储备在减少", "Food stocks are falling"),
            Tr("先看还有哪些食物可吃，再查下一批收成。", "Check available meals and the next harvest."),
            Tr("按近期库存降速，余量可能不足两周期。还要核对进食许可。", "At this pace stocks may last under two cycles. Check food permissions."), resource: food);

        if (focus != null)
        {
            var reading = air.readings[focus];
            bool sieve = waterLinks.TryGetValue(focus, out var linked);
            var cells = sieve ? linked : new[] { focus };
            int dry = cells.Count(Dry);
            bool supplied = sieve && cells.Length > 0 && cells.All(Wet);
            bool confirmed = reading.Streak >= 3 && !air.live.Contains(focus);
            if (lowFood && dry == 0 && (supplied || !confirmed)) return Food();
            string dryTitle = Tr($"{dry} 台电解器没有进水", $"{dry} electrolyzer(s) without water");
            string name = PrefabName(focus.PrefabID());
            if (reading.Last == DeviceState.Power)
                return new(Issue.Power, name + Tr("没有供电", " has no power"),
                    Tr("先沿电线查电源，再看这条电路有没有过载。", "Follow the wire to the source and check for overload."),
                    Tr("设备的供电检查未通过。全星有余电也可能送不到这里。", "This device has no power. Other circuits may still have a surplus."), focus);
            if (reading.Last == DeviceState.Filter)
            {
                var available = world.FilterMedia.Select(id => new ResourceKey(id, FlowUnit.Kilograms))
                    .Where(k => world.Stocks.Read(k).Available > 0).OrderByDescending(k => world.Stocks.Read(k).Available).ToArray();
                string step = available.Length > 0
                    ? Tr($"本星有{GameText.Label(available[0].Id)}，看看能不能送到净水器。", $"Check delivery of {GameText.Label(available[0].Id)} to the sieve.")
                    : Tr("上游净水器缺滤料，先查库存和配送。", "Upstream sieve needs media. Check deliveries.");
                return new(Issue.Filter, dry > 0 ? dryTitle : supplied ?
                    Tr("净水器缺滤料，电解器里还有水", "Sieve needs media. Electrolyzers still have water.") :
                    Tr("净水器在等滤料", "Water sieve needs filter media"), step, dry > 0 ?
                    Tr("相连的净水器有污染水却缺滤料。也要检查其他水源和支路。", "A connected sieve has feed but no media. Check other sources too.") :
                    Tr("净水器有污染水却缺滤料。补料后再看下游是否运行。", "The sieve has feed but no media. Check downstream after delivery."), focus);
            }
            if (reading.Last == DeviceState.Dry && sieve)
                return new(Issue.Feed, dry > 0 ? dryTitle : Tr("净水器没有进水", "No feed at the sieve"),
                    Tr("沿净水器的进水管找污染水，检查液泵和流向。", "Trace the polluted water inlet to the pump."),
                    Tr("相连的净水器没有收到污染水。其他水源仍可能供水。", "A connected sieve has no feed. Other supplies may still work."), focus);
            if (reading.Last == DeviceState.Dry)
                return new(Issue.Dry, dryTitle,
                    Tr("沿进水管往回看，水在哪一段停了？", "Trace the inlet back to where the water stops."),
                    Tr("机内和进水口都没看到清水。检查管道方向和液泵供电。", "No water inside or at the inlet. Check pipe direction and pump power."), focus);
        }
        if (world.Meals is { Ready: true, Cover: < 1 } urgent)
            return new(Issue.Rations, urgent.WithoutFood > 0 ? Tr("有人没有获准食用的现货", "No permitted meal for some crew") :
                Tr("现有口粮可能不够一周期", "Stock may not cover a cycle"),
                Tr("先查进食许可和现货，再看下一批收成。", "Check diets, stock and the next harvest."),
                Tr("按当前耗量和许可分配库存，未计未来烹饪、收获和配送。", "Based on diets and burn. Future supply and delivery excluded."),
                resource: ResourceKey.FoodEnergy);
        if (world.Meals.Window is { CheckSoon: true, Cover: < 6 } timing)
            return new(Issue.Rations, timing.Late ? Tr("口粮可能撑不到收成", "Meals may run out before harvest") :
                Tr("口粮衔接时间紧", "Little time to harvest"), timing.Timing(),
                Tr("按当前进食许可和最早可食收成估算。另查收成数量、腐坏和配送。",
                    "Current diets and earliest edible harvest. Check yield, spoilage and delivery."), resource: food);
        if (lowFood) return Food();
        var oxygen = ResourceKey.Defaults[2];
        if (world.Trend(oxygen) is { Reliable: true, Reversal: false, State: TrendState.Declining } &&
            world.Stocks.Read(oxygen) is { Cycles: >= 3, Mean: < 0, Change: < 0 })
        {
            var pressure = air.cells.FirstOrDefault(c => air.readings[c] is { Last: DeviceState.Pressure, Streak: >= 3 });
            if (pressure != null)
                return new(Issue.Pressure, Tr("电解器周围气压高", "High pressure near the electrolyzer"),
                    Tr("打开氧气概览，看看氧气能不能散到生活区。", "Check oxygen distribution near living areas."),
                    Tr("高气压会让电解器暂停。先看空气流通，再考虑增产。", "High pressure pauses production. Check airflow before expanding."), pressure);
            return new(Issue.Air, Tr("已探索区域的氧气在减少", "Oxygen is falling in explored areas"),
                Tr("先用氧气概览看看床铺和工作区。", "Check beds and work areas in the oxygen overlay."),
                Tr("近期产氧少于消耗。全星总量不能说明床边是否有氧气。", "Production trails use. Totals do not show air quality by the beds."), resource: oxygen);
        }
        return MaterialAdvice(resources.Where(IsTracked), world.Stocks.Read, world.Trend, world) ?? OpeningStep(world);
    }

    private static Advice OpeningStep(WorldReport snapshot)
    {
        // Only surface starter guidance before the first records. Never require a
        // particular planet, crop, gas producer or standard duplicant burn rate.
        if (snapshot.Records.Days.Length >= 3) return null;
        if (snapshot.Meals is { Ready: true, Cover: < 3 } m && (!m.Next.HasValue || m.Next > m.Cover))
            return new(Issue.Rations, Tr("先确认下一批口粮", "Check the next meal"), MealSpan(m),
                Tr("现货只按进食许可分配。接不上时先查可吃的食物和即将成熟的作物。", "Check permitted meals and crops due soon."),
                resource: ResourceKey.FoodEnergy);
        if (snapshot.BreathingDemand > 0)
            return new(Issue.Survey, Tr("先看看常待的地方能否呼吸", "Check occupied areas"),
                Tr("框住床铺或工作区，再看氧气概览。", "Drag around beds or work areas."),
                Tr("历史数据还少。先看当地的气体和气压，暂时不用判断全星供氧。", "Limited history. Check local gas and pressure first."),
                resource: ResourceKey.Defaults[2]);
        if (snapshot.Meals.Ready)
            return new(Issue.Rations, Tr("看看口粮能撑多久", "Check your meals"), MealSpan(snapshot.Meals),
                Tr("按本星实际耗量和进食许可估算，未计未来补给。", "Based on current burn and permissions."), resource: ResourceKey.FoodEnergy);
        return null;
    }

    // Compare time remaining across units, never raw amounts. A recipe alone
    // is insufficient evidence that a stock is currently being consumed.
    private static double? DecliningCover(ResourceKey key, StockBook.Fact f, System.Func<ResourceKey, SupplyTrend> trends, WorldReport report)
    {
        if (key.Unit is not (FlowUnit.Kilograms or FlowUnit.Units) || f.InCells || f.Battery ||
            f.Cycles < 3 || !f.Falling || f.Now is not double amount || amount <= 0 ||
            f.Mean is not double mean || mean >= -ResourceRow.NetTolerance) return null;
        double span = amount / -mean;
        if (span > 2 || trends(key) is not { Reliable: true, Reversal: false, State: TrendState.Declining, ShortNet: < 0 })
            return null;
        var equipment = report.Equipment;
        return equipment.Related(key).Any(site => (equipment.For(key, site) & EquipmentIndex.Role.Used) != 0) ? span : null;
    }

    private static Advice MaterialAdvice(IEnumerable<ResourceKey> keys,
        System.Func<ResourceKey, StockBook.Fact> stock, System.Func<ResourceKey, SupplyTrend> trend, WorldReport report)
    {
        ResourceKey? choice = null;
        double shortest = double.PositiveInfinity;
        foreach (var key in keys)
        {
            if (DecliningCover(key, stock(key), trend, report) is not double span || span >= shortest) continue;
            choice = key;
            shortest = span;
        }
        if (choice is not { } material) return null;
        string label = GameText.Label(material.Id);
        return new(Issue.Material, Tr($"{label}的可用库存正在减少", $"Falling stock · {label}"),
            Tr($"按近期降速约剩 {SupplyWindow.Time(shortest)} 期，查用料设备和补给。", $"~{SupplyWindow.Time(shortest)} cycles at recent decline. Check users and supply."),
            Tr("上周期有设备消耗。按近期降速，现货可能撑不过两周期，机内余量另计。",
                "Used last cycle. Free stock may last under two cycles. Check local buffers."), resource: material);
    }

    private RectTransform adviceBand, quickColumns;
    private TMPro.TextMeshProUGUI watchStatus;
    private bool watchFinished;

    internal static void ReviewWatch(EquipmentWatch watch)
    {
        var match = Meter.Watches.FirstOrDefault(x => x.Value == watch);
        if (match.Value == null) return;
        var panel = UnityEngine.Object.FindFirstObjectByType<ResourcePlanningPanel>();
        if (panel == null)
        {
            var hud = UnityEngine.Object.FindFirstObjectByType<PinnedResourcesPanel>();
            if (hud == null) return;
            Open(hud.GetComponentInChildren<TMPro.TMP_Text>()?.font);
            panel = UnityEngine.Object.FindFirstObjectByType<ResourcePlanningPanel>();
        }
        if (panel == null || panel.view == View.Picker) return;
        panel.ChangeWorld(match.Key);
        panel.quickSearch.SetTextWithoutNotify("");
        panel.Render(View.Quick);
    }

    private void OfferWatch(RectTransform side, OxygenCheck air)
    {
        if (Meter.Watches.TryGetValue(worldId, out var watch))
        {
            AddMessage(side, Tr("已留意 · ", "Watching · ") + watch.Status + "\n" + watch.Targets, TextColor);
            MakeButton(side, watch.Result == null ? Tr("停止留意", "Stop watching") : Tr("知道了", "Dismiss"),
                StopWatching, 0).name = "StopWatching";
            return;
        }
        if (air.focus == null) return;
        var targets = waterLinks.TryGetValue(air.focus, out var group) ? group : new[] { air.focus };
        if (targets.Length == 0 || targets[0] == null) return;
        var label = targets.All(t => t != null && t.PrefabID() == targets[0].PrefabID()) ?
            PrefabName(targets[0].PrefabID()) : Tr("设备", "machines");
        var start = MakeButton(side, Tr($"帮我留意这 {targets.Length} 台{label}", $"Watch {targets.Length} · {label}"), () =>
        {
            if (targets.Any(t => t == null)) { PlannerSession.Refresh(); return; }
            if (!Meter.TryWatch(world, targets)) { PlannerSession.Refresh(); return; }
            RenderOperations();
        }, 0);
        start.name = "WatchAir";
        Tip(start, Tr("最多观察一周期。每台都连续运行三次采样或到期时，发一次无声通知。读档后结束。",
            "Watch for up to a cycle. One silent notification after three active samples per machine or at timeout. Ends on reload."));
    }

    private void StopWatching()
    {
        if (Meter.Watches.TryGetValue(worldId, out var watch)) watch.Clear();
        Meter.Watches.Remove(worldId);
        Render();
    }
    private float adviceHeight;
    private bool showReason, mediaReturn;
    private int mediaTopic;
    private string previousQuery;
    private ResourceKey? previousExpansion;
    private (Issue Kind, BuildingComplete Site, string Title, string Step, ResourceKey? Resource, bool Deferred)? adviceStamp;
    private static string MediaQuery => Tr("滤料", "filter media");
    private bool Deferred => savedView?.AdviceDeferredUntil?.GetValueOrDefault(worldId) > GameClock.Instance.GetCycle();

    private void ReturnFromMedia()
    {
        mediaReturn = false;
        quickSearch.SetTextWithoutNotify(previousQuery ?? "");
        quickExpanded = previousExpansion;
        if (mediaTopic >= 0) OpenOperations(mediaTopic);
        else RenderQuick();
    }

    private void CheckMedia()
    {
        mediaReturn = true;
        mediaTopic = view == View.Operations ? topic : -1;
        previousQuery = quickSearch.text;
        previousExpansion = quickExpanded;
        quickExpanded = null;
        quickSearch.SetTextWithoutNotify(MediaQuery);
        quickRows.anchoredPosition = Vector2.zero;
        if (view == View.Quick) RenderQuick();
        else NavigateTo(View.Quick);
    }

    private void Follow(Advice a)
    {
        if (a.Group != null && (a.Site == null || !world.Equipment.Available(a.Site))) { PlannerSession.Refresh(); return; }
        if (a.Kind == Issue.Survey) StartSurvey(MapMode.Area);
        else if (a.Kind == Issue.Rations) OpenOperations(3, meals: true);
        else if (a.Kind == Issue.Material) StartSurvey(MapMode.Devices, resource: a.Resource);
        else if (a.Resource is { } key) InspectResource(key, InspectorSection.Sources);
        else if (a.Site != null) LocateEntity(a.Site.gameObject);
        else PlannerSession.Refresh();
    }

    private static string ActionTitle(Advice a) => a.Kind == Issue.Survey ? Tr("查区域","Area") :
        a.Group != null ? Tr("定位设备","Locate") :
        a.Kind == Issue.Rations ? Tr("查看口粮", "Meals") :
        a.Kind == Issue.Material ? Tr("查相关设备", "Machines") :
        a.Resource.HasValue ? Tr("查看来源", "Sources") :
        Tr("定位", "Locate ") + PrefabName(a.Site.PrefabID());

    private StopGroup displayedGroup;
    private bool ShowAdvice(Advice a, bool force)
    {
        bool back = mediaReturn && quickSearch.text == MediaQuery;
        var watch = string.IsNullOrWhiteSpace(quickSearch.text) ? Meter.Watches.GetValueOrDefault(worldId) : null;
        if (watchStatus != null && watch != null) watchStatus.text = watch.Status;
        if (!string.IsNullOrWhiteSpace(quickSearch.text)) a = null;
        (Issue Kind, BuildingComplete Site, string Title, string Step, ResourceKey? Resource, bool Deferred)? stamp =
            a == null ? null : (a.Kind, a.Site, a.Title, a.Step, a.Resource, Deferred);
        bool finished = watch?.Result != null;
        if (!force && stamp == adviceStamp && watchFinished == finished &&
            (a?.Group == null || displayedGroup != null && a.Group.Sites.SequenceEqual(displayedGroup.Sites))) return false;
        displayedGroup = a?.Group;
        watchFinished = finished;
        if (!back)
        {
            if (stamp?.Kind != adviceStamp?.Kind || stamp?.Site != adviceStamp?.Site || stamp?.Resource != adviceStamp?.Resource) showReason = false;
            adviceStamp = stamp;
        }
        else if (!force) return false;
        Clear(adviceBand, true);
        bool hidden = savedView?.HideAdvice == true || Deferred;
        adviceHeight = back ? 34 : a == null ? 0 : hidden ? 30 : showReason ? 134 : 75;
        float watchTop = adviceHeight;
        if (watch != null) adviceHeight += 34;
        adviceBand.gameObject.SetActive(adviceHeight > 0);
        if (watch != null)
        {
            var line = TopBand("Watch", adviceBand, 34, watchTop);
            watchStatus = QuickText(line, watch.Status, 0.01f, 0.72f, TextColor, size: 14);
            watchStatus.raycastTarget = true;
            Tip(watchStatus, watch.Targets + Tr("\n每台分别观察。运行过不代表持续产出或供应充足。", "\nActivity alone does not confirm sufficient output."));
            QuickButton(line, "StopWatching", watch.Result == null ? Tr("停止留意", "Stop") : Tr("知道了", "Dismiss"),
                0.72f, 0.99f, StopWatching);
        }
        const float top = QuickHeader + QuickBar;
        adviceBand.offsetMin = new Vector2(0, -top - adviceHeight);
        quickColumns.offsetMin = new Vector2(0, -QuickTop - adviceHeight);
        quickColumns.offsetMax = new Vector2(0, -top - adviceHeight);
        ((RectTransform)quickRows.parent.parent).offsetMax = new Vector2(0, -QuickTop - adviceHeight);
        if (back)
        {
            QuickButton(adviceBand, "ReturnWater", Tr("‹  返回供水排查", "‹  Back to water supply"), 0.01f, 0.42f, ReturnFromMedia);
            QuickText(adviceBand, Tr("本星库存 · 机内余量另计", "World stock · excludes device readings"), 0.44f, 0.99f, SecondaryColor, true, 13);
        }
        else if (a != null)
        {
            void Toggle(bool hide)
            {
                if (savedView == null) return;
                savedView.HideAdvice = hide;
                savedView.AdviceDeferredUntil?.Remove(worldId);
                showReason = false;
                RenderQuick();
            }
            if (hidden)
            {
                QuickButton(TopBand("Collapsed", adviceBand, 30), "ExpandAdvice", Deferred ? Tr("›  本周期稍后再看", "›  Deferred this cycle") :
                    Tr("›  展开建议", "›  Show suggestion"), 0.01f, 0.32f, () => Toggle(false), ButtonColor);
                return true;
            }
            var title = TopBand("Situation", adviceBand, 34);
            PutIcon(title, a.Resource?.Id ?? a.Site.PrefabID().ToString(), 23, 9);
            QuickText(title, a.Title, 0.067f, 0.74f, FeedColor, size: 16, bold: true);
            var later = QuickButton(title, "Later", Tr("下期", "Later"), 0.74f, 0.865f, () =>
            {
                if (savedView == null) return;
                (savedView.AdviceDeferredUntil ??= new())[worldId] = GameClock.Instance.GetCycle() + 1;
                RenderQuick();
            }, ButtonColor);
            Tip(later, Tr("本星下周期再评估。不会发送通知。", "Recheck next cycle on this world. No notifications."));
            var collapse = QuickButton(title, "HideAdvice", Tr("收起", "Hide"), 0.865f, 0.99f, () => Toggle(true));
            Tip(collapse, Tr("记住这个存档的选择，仍可从诊断主动排查。", "Remember for this save. Diagnosis stays available."));
            var row = TopBand("Step", adviceBand, 36, 34);
            QuickText(row, a.Step, 0.01f, 0.59f, TextColor, size: 14);
            var action = QuickButton(row, "FollowAdvice", ActionTitle(a), 0.59f, 0.835f, () => Follow(a), HeaderColor);
            if (a.Kind is Issue.Material or Issue.Survey) OfferMap(action);
            QuickButton(row, "Why", showReason ? Tr("收起说明", "Less") : Tr("为什么", "Why"), 0.835f, 0.99f,
                () => { showReason = !showReason; RenderQuick(); });
            if (showReason)
            {
                QuickText(TopBand("Reason", adviceBand, 26, 69), a.Reason, 0.01f, 0.99f, SecondaryColor, size: 14);
                var links = TopBand("Links", adviceBand, 35, 95);
                if (a.Group != null)
                {
                    OfferMap(QuickButton(links, "InspectStops", Tr("检查这组设备", "Inspect group"), 0.01f, 0.39f, () => InspectStops(a.Group)));
                    if (a.Group.Cause is StopReason.Power or StopReason.Hot)
                    {
                        var overlay = a.Group.Cause == StopReason.Power ? MapMode.Power : MapMode.Heat;
                        OfferMap(QuickButton(links, "AdviceMap", MapLabel(overlay), 0.39f, 0.69f, () => StartSurvey(overlay, group:a.Group.Sites)));
                    }
                    QuickButton(links, "AdviceDetails", Tr("诊断概况  ›","Diagnosis  ›"), 0.69f, 0.99f, () => OpenOperations(3));
                    return true;
                }
                if (a.Kind == Issue.Filter) QuickButton(links, "CheckMedia", Tr("查可用滤料", "Check media"), 0.01f, 0.31f, CheckMedia);
                if (a.Kind == Issue.Material)
                    QuickButton(links, "AdvicePlan", Tr("试算供给", "Plan supply"), 0.01f, 0.38f, () => OpenCurrent(a.Resource.Value));
                else
                {
                    var mode = RelevantView(a);
                    OfferMap(QuickButton(links, "AdviceMap", MapLabel(mode), 0.32f, 0.68f, () => StartSurvey(mode, a.Site)));
                }
                QuickButton(links, "AdviceDetails", Tr("详细数据  ›", "Details  ›"), 0.69f, 0.99f,
                    () => { if (a.Resource is { } resource) InspectResource(resource, InspectorSection.Sources); else OpenOperations(0); });
            }
        }
        return true;
    }
}
