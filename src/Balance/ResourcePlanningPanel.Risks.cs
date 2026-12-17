using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private bool showAllRisks, showEvidence;
    private BuildingComplete inspectionSite;

    private void SelectStop(BuildingComplete site)
    {
        inspectionSite = site == inspectionSite ? null : site;
        opRight.anchoredPosition = Vector2.zero;
        RenderOperations();
    }

    private void Priority(Advice advice)
    {
        var band = Rect("Priority", opLeft, Vector2.zero, Vector2.one);
        SetInspectorImage(band, WarningColor);
        var stack = band.gameObject.AddComponent<VerticalLayoutGroup>();
        stack.padding = new RectOffset(12, compactUi ? 104 : 150, 6, 6);
        stack.childControlWidth = stack.childControlHeight = true;
        stack.childForceExpandWidth = true;
        stack.childForceExpandHeight = false;
        var stripe = Rect("Warning", band, Vector2.zero, Vector2.up);
        stripe.sizeDelta = new Vector2(4, 0);
        stripe.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
        SetInspectorImage(stripe, FeedColor);
        var title = AddMessage(band, advice.Title, FeedColor);
        title.fontSize = BodyTextSize + (compactUi ? 2 : 4);
        title.fontStyle = FontStyles.Bold;
        AddMessage(band, advice.Step);
        var action = MakeButton(band, advice.Kind == Issue.Rations ? Tr("查食物来源","Food sources") : ActionTitle(advice), () =>
        {
            if (advice.Kind == Issue.Rations) InspectResource(ResourceKey.FoodEnergy,InspectorSection.Sources);
            else Follow(advice);
        }, 0, HeaderColor);
        action.name = "FollowStatus";
        action.GetComponent<LayoutElement>().ignoreLayout = true;
        var rect = (RectTransform)action.transform;
        rect.anchorMin = rect.anchorMax = new Vector2(1, 0.5f);
        rect.pivot = new Vector2(1, 0.5f);
        rect.anchoredPosition = new Vector2(-8, 0);
        rect.sizeDelta = new Vector2(stack.padding.right - 12, ButtonHeight + 6);
        if (advice.Kind is Issue.Material or Issue.Survey) OfferMap(action);
    }

    private SupplyWindow? MaterialWindow(ResourceKey key, StockBook.Fact stock, SupplyTrend trend) =>
        key == ResourceKey.FoodEnergy ? null : SupplyWindow.Material(stock, trend,
            world.NextHarvest.TryGetValue(key, out var batch) ? batch : null);

    private static string SupplyBasis(SupplyWindow window)
    {
        var span = SupplyWindow.Time(window.Cover);
        var when = SupplyWindow.Time(window.Next.Value);
        var basis = Tr($"按平均用量，不补给约撑 {span} 期。", $"No deliveries: ~{span} cycles at mean use.");
        return basis + (window.Historical ?
            Tr($"按历史最长间隔推算还差 {when} 期，下一批时间未知。", $"Longest past interval has {when} cycles left. No ETA.") :
            Tr($"预计约 {when} 期后可收获。", $"Harvest in ~{when} cycles.") + window.BatchNote());
    }
    private string TrendAmount(ResourceKey k, SupplyTrend t) =>
        t.RecentOnly ? Tr($"近 {t.Span} 期均值 ", $"Last {t.Span} cycles ") + Brief(k, t.Net, true) :
        t.Reliable ? Tr($"{t.Samples} 期均值 ", $"{t.Samples} cycles ") + Brief(k, t.Net, true) :
        t.StockDays >= 3 ? Tr($"{t.StockDays} 期库存平均变化 ", $"{t.StockDays} mean Δ ") + Brief(k, t.InventoryMean, true) :
        Tr("等待连续记录", "Waiting for data");

    private string TrendNote(ResourceKey k, SupplyTrend t)
    {
        var parts = new List<string>();
        if (t.RecentOnly)
            parts.Add(Tr($"长窗口仅 {t.HistorySamples}/{t.HistorySpan} 期完整，改看近 {t.Span} 期。",
                $"Only {t.HistorySamples}/{t.HistorySpan} complete. Using the last {t.Span} cycles."));
        if (t.Samples > 0)
            parts.Add(Tr($"产耗完整 {t.Samples}/{t.Span} 期", $"{t.Samples}/{t.Span} complete"));
        if (t.Reliable && t.ShortSamples < t.Samples)
        {
            int window = Math.Min(CycleMeasurements.AverageCycles, t.Span);
            string period = t.ShortSamples == window
                ? Tr($"近 {window} 期均值 ", $"Last {window} cycles ")
                : Tr($"近 {window} 期中 {t.ShortSamples} 期均值 ", $"{t.ShortSamples}/{window} recent cycles ");
            parts.Add(period + Brief(k, t.ShortNet, true));
        }
        if (t.StockDays >= 3)
            parts.Add(Tr($"{t.StockDays} 期库存平均变化 ", $"{t.StockDays} cycles · stock ") + Brief(k, t.InventoryMean, true));
        if (t.Intermittent)
            parts.Add(Tr($"上次记录产出在第 {t.LastOutput+1} 期，间隔中位 {t.Median}，最长 {t.Longest} 期。下一批未确认。",
                $"Last recorded output in cycle {t.LastOutput+1}. Median gap {t.Median}, longest {t.Longest}. Next delivery unknown."));
        if (t.Conflict) parts.Add(Tr("部分记录与完整记录方向相反。", "Incomplete days reverse the trend."));
        if (t.Reversal) parts.Add(Tr("短期和长期方向相反。", "Short and long windows disagree."));
        return string.Join("\n", parts);
    }

    private void ShowPriorities()
    {
        sampledStops = null;
        var oxygen = ResourceKey.Defaults[2];
        var check = CheckOxygen(false);
        bool equipment = check.cells.Length != 0;
        var stops = CurrentStops;
        var advice = NextStep(check, stops);
        if (mealFirst) ShowSurvival();
        DetailSection(opLeft, Tr("优先检查", "Check first"), HeaderColor);
        if (advice != null) Priority(advice);
        else AddMessage(opLeft, Tr("暂时没有明确的下一步。可以从下面的资源查起。", "No clear next step yet. Inspect resources below."), SecondaryColor);

        var focused = inspectionSite == null ? null : stops.FirstOrDefault(g => g.Sites.Contains(inspectionSite));
        if (focused == null) inspectionSite = null;
        if (focused != null)
        {
            var note = MachineAdvice(focused);
            DetailSection(opRight, focused.Title, TextColor, focused.Sites[0].PrefabID().ToString());
            AddMessage(opRight, note.Step);
            AddMessage(opRight, focused.Why, SecondaryColor);
            var buttons = DetailRow(opRight, "InspectActions", ButtonHeight + 8, ListSurfaceColor);
            OfferMap(QuickButton(buttons, "InspectStopGroup", Tr("定位设备", "Locate"), 0, 0.49f, () => InspectStops(focused)));
            QuickButton(buttons, "ResetStop", Tr("返回概况", "Overview"), 0.5f, 1, () => SelectStop(null));
        }
        else if (advice != null)
        {
            DetailSection(opRight, Tr("现场检查", "Inspect on map"), HeaderColor, advice.Resource?.Id ?? advice.Site.PrefabID().ToString());
            if (advice.Kind == Issue.Filter && !showEvidence)
                AddMessage(opRight, Tr("有污染水，缺滤料。管路相通，其他水源和支路仍需核实。", "Feed present, filter missing. Check other supplies and branches."));
            else AddMessage(opRight, advice.Reason, TextColor);
            if (advice.Group != null)
                AddMessage(opRight, SiteName(advice.Site), SecondaryColor);
            else if (advice.Site != null)
                AddMessage(opRight, SiteName(advice.Site) + (check.live.Contains(advice.Site) ?
                    Tr(" · 读档现场，等待运行采样", " · Current inputs, awaiting simulation") :
                    showEvidence ? Tr($" · 连续 {check.readings[advice.Site].Streak} 次", $" · {check.readings[advice.Site].Streak} consecutive checks") : ""), SecondaryColor);
            if (advice.Kind == Issue.Filter) MediaButton(opRight);
        }
        else
        {
            DetailSection(opRight, Tr("主动检查", "Inspect"), HeaderColor);
            AddMessage(opRight, check.Restored ? Tr("电解器已恢复运行。看看氧气有没有到生活区。", "Electrolysis resumed. Check living areas.") :
                Tr("用氧气概览看看床边和工作区，再查制氧来源。", "Check oxygen near beds and work areas, then inspect sources."), TextColor);
        }
        bool airIssue = advice?.Kind is Issue.Filter or Issue.Dry or Issue.Power or Issue.Feed or Issue.Pressure or Issue.Air;
        if ((focused == null && airIssue) || Meter.Watches.ContainsKey(worldId)) OfferWatch(opRight, check);
        var tools = DetailRow(opRight, "MapTools", ButtonHeight + 10, ListSurfaceColor);
        var primary = focused != null ? MapMode.Area : mealFirst ? MapMode.Farm : advice?.Kind == Issue.Machine ?
            advice.Group.Cause switch
            {
                StopReason.Power => MapMode.Power, StopReason.Hot => MapMode.Heat,
                _ => MapMode.Area
            } : advice == null ? MapMode.Area : RelevantView(advice);
        var modes = new[] { MapMode.Air, MapMode.Pipes, MapMode.Power, MapMode.Farm, MapMode.Area, MapMode.Heat, MapMode.Gas };
        OfferMap(QuickButton(tools, "Map" + primary, MapLabel(primary), 0, 0.33f, () => StartSurvey(primary)));
        OfferMap(QuickButton(tools, "MapDevices", MapLabel(MapMode.Devices), 0.335f, 0.665f, () => StartSurvey(MapMode.Devices)));
        var other = QuickButton(tools, "MapMenu", Tr("切换视图 ▼", "Map tools ▼"), 0.67f, 1, () => { });
        other.onClick += () => OpenPopup(other, modes.Where(m => m != primary).Select(m =>
            (MapLabel(m), (System.Action)(() => StartSurvey(m)), false)));
        OfferMap(other);

        if (!mealFirst) ShowSurvival();
        if (stops.Length > 0)
        {
            DetailSection(opLeft, Tr($"持续停机   ·   {stops.Length} 组，{stops.Sum(g => g.Sites.Length)} 台",
                $"Persistent stops   ·   {stops.Length} groups, {stops.Sum(g => g.Sites.Length)} devices"), TableSectionColor);
            foreach (var section in stops.GroupBy(g => g.Basis))
            {
                if (!showEvidence) AddMessage(opLeft, section.Key, SecondaryColor);
                foreach (var group in section)
                {
                    bool active = focused == group;
                    var bg = active ? SelectedColor : opLeft.childCount % 2 == 0 ? RowColor : AlternateRowColor;
                    var line = DetailRow(opLeft, "StoppedDevice", ButtonHeight + 6, bg);
                    var inspect = QuickButton(line, "PreviewStop", group.Title + (active ? "  ✓" : "  ›"),
                        0, 0.79f, () => SelectStop(group.Sites[0]), bg, 1);
                    IconButton(inspect, group.Sites[0].PrefabID().ToString());
                    var label = Caption(inspect);
                    label.color = active ? HeaderColor : group.Cause == StopReason.Broken ? FeedColor : TextColor;
                    if (active) label.fontStyle = FontStyles.Bold;
                    Tip(inspect, group.Title, label);
                    var locate = QuickButton(line, "LocateStop", Tr("定位", "Locate"), 0.80f, 1, () => InspectStops(group), bg, 1);
                    Caption(locate).color = UtilitySectionColor;
                    Tip(locate, group.Title);
                    if (active)
                    {
                        var bar = Rect("Focus", line, Vector2.zero, Vector2.up);
                        bar.sizeDelta = new Vector2(3, 0);
                        SetInspectorImage(bar, HeaderColor);
                    }
                    OfferMap(locate);
                    if (showEvidence) AddMessage(opLeft, group.Why, SecondaryColor);
                }
            }
        }
        var tracked = resources.Where(IsTracked).Select(k => (key: k, t: world.Trend(k), stock: world.Stocks.Read(k))).ToList();
        var diet = world.Trend(ResourceKey.FoodEnergy);
        bool MealComponent(ResourceKey k) => k.Unit == FlowUnit.Kilocalories && k != ResourceKey.FoodEnergy &&
            (diet.State == TrendState.Growing || diet.State == TrendState.Balanced);
        bool Linked(ResourceKey k) => equipment && check.focus != null &&
            (k == oxygen || k.Id == "Water" && check.readings[check.focus].Last == DeviceState.Dry ||
            check.readings[check.focus].Last == DeviceState.Filter && world.FilterMedia.Contains(k.Id));
        var linked = tracked.Where(p => Linked(p.key)).Select(p => p.key).ToHashSet();
        var risks = tracked.Where(p => !linked.Contains(p.key) &&
            (WaitingFor(p.key) != null || p.t.NeedsAttention && !MealComponent(p.key)))
            .OrderBy(p => p.t.State).ThenBy(p => ResourceSearch.ResourceOrder(p.key))
            .ThenBy(p => p.t.Cover ?? double.MaxValue).ToArray();
        var riskSide = stops.Length > 0 && !mealFirst ? opRight : opLeft;
        DetailSection(riskSide, Tr("值得留意的资源", "Resources to watch"), TableSectionColor);
        if (equipment && check.focus != null)
            RiskRow(riskSide, oxygen, world.Trend(oxygen), world.Stocks.Read(oxygen),
                check.Urgent ? Tr("检查设备", "Check equipment") : Tr("查看氧气来源", "Check sources"));
        if (risks.Length == 0 && check.focus == null)
            AddMessage(riskSide, Tr("暂无其他持续下降证据。", "No further persistent losses observed."), SecondaryColor);
        foreach (var (key, t, stock) in risks)
        {
            RiskRow(riskSide, key, t, stock);
            if (WaitingFor(key) is { } stalled)
                MakeButton(riskSide, Tr("查待料设备 · ", "Check inputs · ") + SiteName(stalled) + "  ›",
                    () => { if (stalled != null) LocateEntity(stalled.gameObject); }, 0);
            if (!showEvidence) continue;
            if (t.Intermittent || t.Reversal || t.RecentOnly)
                AddMessage(riskSide, TrendNote(key, t), SecondaryColor);
            if (MaterialWindow(key, stock, t) is { } window)
                AddMessage(riskSide, window.Timing() + "\n" + SupplyBasis(window), window.CheckSoon ? FeedColor : SecondaryColor);
            if (WaitingFor(key) == null && stock.Cycles >= 3 && stock.Mean < -ResourceRow.NetTolerance && !stock.InCells && !stock.Battery &&
                stock.Now is double now && now / -stock.Mean.Value < 24)
            {
                double span = now / -stock.Mean.Value;
                var caption = t.Intermittent ? Tr("核对下一批与机内余量  ›", "Check next batch & local stock  ›") :
                    now == 0 ? Tr("可用库存已空 · 查供给  ›", "No free stock · check supply  ›") :
                    Tr($"若维持降速约 {span:0.#} 期 · 试算  ›", $"~{span:0.#} cycles if unchanged  ›");
                MakeButton(riskSide, caption, () => OpenCurrent(key), 0, FeedColor).name = "RiskPlan";
            }
        }
        MakeButton(opRight, (showEvidence ? "▼ " : "› ") + (showEvidence ? Tr("收起依据与趋势", "Hide evidence") : Tr("查看依据与资源趋势", "Evidence and trends")),
            () => { showEvidence = !showEvidence; RenderOperations(); }, 0).name = "EvidenceToggle";
        if (showEvidence)
        {
            if (equipment && check.focus != null)
            {
                AddMessage(opRight, TrendNote(oxygen, world.Trend(oxygen)), SecondaryColor);
                MakeButton(opRight, Tr("试算供氧和上游用量  ›", "Plan oxygen and inputs  ›"), () => OpenCurrent(oxygen), 0).name = "CurrentAir";
            }
            var main = risks.Select(p => p.key).ToHashSet();
            var review = tracked.Where(p => !main.Contains(p.key) && !linked.Contains(p.key) &&
                (p.stock.Falling || world.Resources[p.key].TheoryNet < 0 || world.Records.Reading(p.key).Net.Amount < 0))
                .OrderBy(p => p.t.State).ThenBy(p => ResourceSearch.ResourceOrder(p.key)).ToArray();
            DetailSection(opRight, Tr("单期波动与模型差异", "Fluctuations & estimates"), TableSectionColor);
            foreach (var (key, t, stock) in review)
                RiskRow(opRight, key, t, stock, MealComponent(key) ? Tr("单品 · 另查口粮", "Individual food") : null);
            if (review.Length == 0) AddMessage(opRight, Tr("无其他异常记录", "No other discrepancies"), SecondaryColor);
            int missing = tracked.Count(p => !p.t.Reliable && p.stock.Cycles < 3);
            if (missing > 0) AddMessage(opRight, Tr($"{missing} 项缺少足够的历史记录。", $"{missing} items lack history."), SecondaryColor);
        }
        MakeButton(opLeft, (showAllRisks ? "▼ " : "› ") + Tr("上期库存变少与产耗缺口", "Last cycle · losses and deficits"),
            () => { showAllRisks = !showAllRisks; RenderOperations(); }, 0).name = "RawRisks";
        if (showAllRisks)
            foreach (var (key, _, stock) in tracked.Where(p => p.stock.Falling || world.Records.Reading(p.key).Net.Amount < 0))
            {
                var title = GameText.Label(key.Id) + "  ›";
                MakeButton(opLeft, title, () => InspectResource(key), 0);
                Fact(opLeft, Tr("库存 / 净额", "Stock Δ / net"), Brief(key, stock.Change, true) + " / " +
                    Brief(key, world.Records.Reading(key).Net.Amount, true), key.Id);
            }
        Help(opLeft, Tr("如何判断", "How to read"), Tr(
            "按本星最近 64 期完整产耗与连续库存变化排序。净消耗不等于断供。补给间隔只比较连续观测。未验证配送、未来订单和所有生产条件。",
            "Uses complete balances over up to 64 cycles and consecutive stock changes. A loss is not a stoppage. Gaps use contiguous observations. Future orders and delivery are unverified."));
    }

    private void RiskRow(RectTransform side, ResourceKey key, SupplyTrend t, StockBook.Fact stock, string label = null)
    {
        bool declining = label == null && t.State == TrendState.Declining;
        var b = MakeButton(side, GameText.Label(key.Id) + "   ·   " + (label ?? t.Label) + "   ›", () => InspectResource(key), 0,
            declining ? WarningColor : side.childCount % 2 == 0 ? RowColor : AlternateRowColor);
        Caption(b).color = declining ? FeedColor : TextColor;
        b.name = "RiskResource";
        IconButton(b, key.Id);
        if (!showEvidence) return;
        AddMessage(side, StockLabel(stock) + " " + Brief(key, stock.Now) + "   ·   " + TrendAmount(key, t), SecondaryColor);
    }

    // Highlight a material only when an actionable group has one unambiguous missing input.
    private BuildingComplete WaitingFor(ResourceKey k)
    {
        if (k.Unit != FlowUnit.Kilograms || world.Stocks.Read(k).Now != 0) return null;
        return CurrentStops.FirstOrDefault(g => g.Material == k)?.Sites.FirstOrDefault();
    }

    private void MediaButton(RectTransform side)
    {
        MakeButton(side, Tr("查滤料 · 库存与用途  ›", "Filter stock & uses  ›"), CheckMedia, 0).name = "InspectMedia";
    }
}
