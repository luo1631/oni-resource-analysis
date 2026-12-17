using System;
using System.Linq;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private readonly HashSet<int> trialMembers = new();
    private int trialWorld = -1, runMode, warmup, scopePage;
    private bool renderedRunning;
    private double nextTrialUpdate;
    private TextMeshProUGUI trialClock;
    private KInputTextField trialSearch;

    private void TrialGroup(IEnumerable<BuildingComplete> sites)
    {
        trialMembers.Clear();
        trialWorld = worldId;
        foreach (var site in sites.Where(Meter.Accepts)) trialMembers.Add(OperationsMeter.Id(site));
        ResetTrialPage(true);
        if (view != View.Lab) NavigateTo(View.Lab);
        else RenderOperations();
    }

    private bool choosingTrial, trialDetails, comparePerCycle, trialPreview;
    private int lastTrialSamples;
    private bool lastPending, trialPaused;
    private readonly List<(BuildingComplete Site, TextMeshProUGUI Caption)> trialSites = new();

    private void ResetTrialPage(bool choose)
    {
        choosingTrial = choose;
        trialDetails = trialPreview = comparePerCycle = false;
        scopePage = 0;
        if (opLeft != null) opLeft.anchoredPosition = opRight.anchoredPosition = Vector2.zero;
        trialSearch?.SetTextWithoutNotify("");
    }

    private void RefreshExperiment()
    {
        if (Meter.Log == null || world == null) return;
        if (renderedRunning != Meter.Running)
        {
            ResetTrialPage(false);
            RenderOperations();
            return;
        }
        if (!renderedRunning || trialClock == null) return;
        var t = Meter.Log.Current;
        bool paused = SpeedControlScreen.Instance.IsPaused;
        if (Meter.Now < nextTrialUpdate && paused == trialPaused && lastPending == t.Pending && lastTrialSamples == t.Samples) return;
        nextTrialUpdate = Meter.Now + 1;
        trialPaused = paused;
        trialClock.text = TrialStatus(t);
        if (t.World != worldId || lastTrialSamples == t.Samples && lastPending == t.Pending) return;
        // Keep the stop button and device links stable while only the readout changes.
        foreach (var (site, label) in trialSites)
            label.text = LiveSite(site);
        Clear(opRight, true);
        RenderLiveReadings(t);
    }

    private static string TrialStatus(Trial t)
    {
        if (t.Interrupted) return Tr("记录中断，无法对比", "Interrupted · excluded");
        if (!t.Running) return Tr($"已测 {t.Duration:0.##} 游戏秒", $"Measured {t.Duration:0.##} game seconds") +
            (t.Limit > 0 || t.Batches > 0 ? Tr($" · 完成 {t.Batches} 批", $" · {t.Batches} batches") : "");
        var prefix = SpeedControlScreen.Instance.IsPaused ? Tr("游戏暂停 · ", "Paused · ") : "";
        if (t.Pending) return prefix + Tr($"还有 {Math.Max(0, t.Started - Meter.Now):0.#} 游戏秒开始",
            $"Starts in {Math.Max(0, t.Started - Meter.Now):0.#} game seconds");
        double span = Math.Max(0, Meter.Now - t.Started);
        if (t.Limit > 0) return prefix + Tr($"已完成 {t.Batches} / {t.Limit} 批 · {span:0} 秒",
            $"{t.Batches} / {t.Limit} batches · {span:0} s");
        string elapsed = t.Deadline > 0 ? $"{span:0.#} / {t.Deadline - t.Started:0.##}" : $"{span:0.#}";
        return prefix + Tr($"已记录 {elapsed} 游戏秒", $"Recorded {elapsed} game seconds");
    }

    private static string LiveSite(BuildingComplete b)
    {
        if (b == null) return Tr("设备已拆除", "Removed");
        string state = Meter.Machines.TryGetValue(b, out var machine) ? MachineProbe.Description(machine.Read()) : "";
        // The inlet flag alone misses filter starvation when the sieve still holds water.
        if (b.PrefabID() == "WaterPurifier" || b.PrefabID() == "Electrolyzer")
        {
            int day = GameClock.Instance.GetCycle();
            var reading = Meter.Read(b, day);
            if (reading == null || reading.Count == 0)
            {
                var probe = new WaterProbe(b, b.PrefabID() == "WaterPurifier");
                probe.Observe(day, GameClock.Instance.GetTimeSinceStartOfCycle(), inspectInputs: true);
                reading = probe.For(day);
            }
            state = reading?.Last switch
            {
                DeviceState.Filter => Tr("缺滤料", "No filter"),
                DeviceState.Dry => b.PrefabID() == "WaterPurifier" ? Tr("缺污染水", "No polluted water") : Tr("缺水", "No water"),
                DeviceState.Pressure => Tr("气压过高", "Overpressure"),
                DeviceState.Power => Tr("断电", "No power"),
                DeviceState.Active => Tr("正在运行", "Running"),
                _ => state
            };
        }
        return SiteName(b) + (state.Length == 0 ? "" : " · " + state) + "  ›";
    }

    private void RenderLiveReadings(Trial t)
    {
        lastPending = t.Pending;
        lastTrialSamples = t.Samples;
        DetailSection(opRight, Tr("本次累计", "Recorded so far"), HeaderColor);
        if (t.Pending) AddMessage(opRight, Tr("等待预热或周期起点，尚未计入产耗。", "Waiting for warmup or the next cycle."));
        else ShowTrialResults(t, null, null);
    }

    private void RenderExperiment()
    {
        var log = Meter.Log;
        if (log == null) return;
        var trial = log.Current;
        var basis = log.Baseline;
        renderedRunning = Meter.Running;
        trialSites.Clear();
        trialClock = null;
        bool local = trial?.World == worldId;
        if (trialWorld != worldId || renderedRunning || !choosingTrial && local && !trialMembers.SetEquals(trial.Members.Keys))
        {
            trialWorld = worldId;
            ResetTrialPage(!local && !renderedRunning);
            trialMembers.Clear();
            if (local) trialMembers.UnionWith(trial.Members.Keys);
        }
        if (!local && !renderedRunning) choosingTrial = true;
        trialSearch.gameObject.SetActive(choosingTrial);
        if (renderedRunning)
        {
            MakeButton(opTabs, Tr("提前结束", "End now"), () =>
            {
                Meter.Stop();
                ResetTrialPage(false);
                RenderOperations();
            }, 125, HeaderColor).name = "StopTrial";
            DetailSection(opLeft, local ? Tr("正在测量", "Recording") : Tr("其他星球正在测量", "Recording on another world"), HeaderColor);
            trialClock = AddMessage(opLeft, TrialStatus(trial), UtilitySectionColor);
            trialClock.fontSize = BodyTextSize + 3;
            trialClock.fontStyle = FontStyles.Bold;
            AddMessage(opLeft, Tr("关窗后继续记录，暂停时不计时。", "Continues with the window closed. Pausing stops the clock."), SecondaryColor);
            if (!local)
            {
                AddMessage(opRight, DeviceSummary(trial.Members.Values));
                AddMessage(opRight, Tr("切回测量所在星球查看设备。提前结束会停止该次测量。", "Switch worlds to inspect. Ending stops that recording."), FeedColor);
                return;
            }
        }
        var choices = world.Sites.Where(Meter.Accepts).Where(b => choosingTrial || trialMembers.Contains(OperationsMeter.Id(b)))
            .OrderBy(b => GameText.PrefabName(b.PrefabID())).ThenBy(OperationsMeter.Id).ToArray();
        var members = choices.Where(b => trialMembers.Contains(OperationsMeter.Id(b))).ToArray();
        var selected = members.ToDictionary(OperationsMeter.Id, b => b.PrefabID().ToString());
        if (renderedRunning)
        {
            foreach (var b in members)
            {
                var locate = MakeButton(opLeft, LiveSite(b), () => { if (b != null) LocateEntity(b.gameObject); }, 0, RowColor);
                IconButton(locate, b.PrefabID().ToString());
                Caption(locate).color = TextColor;
                trialSites.Add((b, Caption(locate)));
            }
            RenderLiveReadings(trial);
            return;
        }

        bool saved = trial != null && trial.SameWindow(basis);
        bool matched = basis is { Complete: true } && basis.SameGroup(worldId, selected);
        void Begin(double seconds, int batches, bool align)
        {
            if (Meter.Running || members.Any(b => !Meter.Accepts(b) || b.GetMyWorldId() != worldId))
            {
                RenderOperations();
                return;
            }
            Meter.Start(worldId, members, seconds, batches, warmup, align);
            nextTrialUpdate = 0;
            ResetTrialPage(false);
            RenderOperations();
        }
        void SaveResult()
        {
            log.Baseline = trial;
            opRight.anchoredPosition = Vector2.zero;
            RenderOperations();
        }
        void Repeat(Trial reference, bool units = false)
        {
            var actions = DetailRow(opLeft, "RepeatActions", ButtonHeight + 12, ListSurfaceColor);
            QuickButton(actions, "RepeatTrial", Tr($"按原时长复测  ·  {reference.Duration:0.##} 秒", $"Repeat · {reference.Duration:0.##} s"),
                0, 0.60f, () => Begin(reference.Duration, 0, false), HeaderColor);
            if (units)
                QuickButton(actions, "CompareUnits", comparePerCycle ? Tr("看实测总量", "Show totals") : Tr("折算每周期", "Per cycle"),
                    0.61f, 1, () => { comparePerCycle = !comparePerCycle; RenderOperations(); });
            string note = warmup == 0 ? Tr("立即计时，替换最近记录。", "Starts now and replaces latest result.") :
                Tr($"预热 {warmup} 秒后计时，替换最近记录。", $"Timed after {warmup} s warmup. Replaces latest result.");
            AddMessage(opLeft, note, SecondaryColor);
        }
        if (!choosingTrial)
        {
            MakeButton(opTabs, Tr("选择设备与时长", "New setup"), () =>
            {
                ResetTrialPage(true);
                RenderOperations();
            }, 166).name = "ChangeTrial";
            if (trial.Complete && !saved)
            {
                var keep = MakeButton(opTabs, basis == null ? Tr("保存用于对比", "Save for comparison") :
                    Tr("替换对比记录", "Replace reference"), () => { }, 165);
                keep.name = "SetBaseline";
                keep.onClick += () =>
                {
                    if (basis == null) SaveResult();
                    else OpenPopup(keep, new[] { (Tr("确认替换", "Confirm replace"), (System.Action)SaveResult, false) });
                };
            }
            var comparison = TrialComparison.Create(basis, trial);
            DetailSection(opLeft, saved ? Tr("已保存用于对比", "Saved reference") : Tr("本次设备", "Measured devices"), HeaderColor);
            var elapsed = AddMessage(opLeft, TrialStatus(trial), trial.Interrupted ? FeedColor : TextColor);
            elapsed.fontSize = BodyTextSize + 3;
            elapsed.fontStyle = FontStyles.Bold;
            AddMessage(opLeft, DeviceSummary(trial.Members.Values));
            if (trial.Changed || trial.Gaps > 0 || !trial.SameGroup(worldId, selected))
                AddMessage(opLeft, Tr("设备变动或采样中断。请核对范围后重新测量。", "Equipment or sampling changed. Check scope before measuring."), FeedColor);
            bool units = comparison != null && Math.Abs(basis.Duration - trial.Duration) <= 0.001;
            if (trial.Complete && trial.SameGroup(worldId, selected))
            {
                if (matched || basis == null || basis.World != worldId)
                {
                    Repeat(matched ? basis : trial, units);
                    units = false;
                }
                else AddMessage(opLeft, Tr("与保存的设备不同，可在选择设备时恢复对比范围。", "Restore saved devices in setup to compare."), SecondaryColor);
            }
            if (!trial.Interrupted)
            {
                MakeButton(opLeft, trialDetails ? Tr("收起详细记录", "Hide details") : Tr("查看详细记录  ›", "Details  ›"), () =>
                {
                    trialDetails = !trialDetails;
                    opRight.anchoredPosition = Vector2.zero;
                    RenderOperations();
                }, 0).name = "TrialDetails";
                if (units)
                    MakeButton(opLeft, comparePerCycle ? Tr("看实测总量", "Show totals") : Tr("折算每周期", "Per cycle"),
                        () => { comparePerCycle = !comparePerCycle; RenderOperations(); }, 0).name = "CompareUnits";
                var heading = Tr("改造前后对比", "Before and after");
                if (comparison != null && comparison.Rates.Count > 0 &&
                    comparison.Rates.All(p => p.A.Net.HasValue && p.A.Net == p.B.Net))
                    heading += Tr($"   ·   {comparison.Rates.Count} 项净额均无变化", $"   ·   {comparison.Rates.Count} net rates unchanged");
                DetailSection(opRight, comparison != null ? heading :
                    trialDetails ? Tr("详细记录", "Details") : Tr("实际消耗与产出", "Measured inputs and outputs"), HeaderColor);
                ShowTrialResults(trial, basis, comparison);
                if (trialDetails) TrialHelp();
                if (trialDetails)
                    foreach (var site in members)
                    {
                        var locate = MakeButton(opLeft, SiteName(site) + "  ›", () => { if (site != null) LocateEntity(site.gameObject); }, 0, RowColor);
                        IconButton(locate, site.PrefabID().ToString());
                        Caption(locate).color = TextColor;
                    }
            }
            else AddMessage(opRight, Tr("本次未完成，无法用于对比。请重新选择设备和时长。", "Incomplete recording. Start a new measurement."));
            return;
        }
        var modes = new (string Text, int Seconds, int Batches, bool Align)[]
        {
            (Tr("60 秒", "60 s"), 60, 0, false), (Tr("300 秒", "300 s"), 300, 0, false),
            (Tr("整 1 周期", "1 full cycle"), 600, 0, true), (Tr("整 5 周期", "5 cycles"), 3000, 0, true),
            (Tr("1 批", "1 batch"), 0, 1, false), (Tr("5 批", "5 batches"), 0, 5, false),
            (Tr("10 批", "10 batches"), 0, 10, false), (Tr("手动结束", "Manual"), 0, 0, false)
        };
        var mode = modes[runMode];
        var duration = MakeButton(opTabs, mode.Text + "  ▼", () => { }, 120);
        duration.name = "TrialLength";
        duration.onClick += () => OpenPopup(duration, modes.Select((item, i) =>
            (item.Text, (System.Action)(() => { runMode = i; RenderOperations(); }), i == runMode)));
        var heat = MakeButton(opTabs, Tr($"预热 {warmup} 秒  ▼", $"Warmup {warmup} s  ▼"), () => { }, 128);
        heat.onClick += () => OpenPopup(heat, new[] { 0, 30, 120 }.Select(seconds =>
            (Tr($"{seconds} 秒", $"{seconds} s"), (System.Action)(() => { warmup = seconds; RenderOperations(); }), seconds == warmup)));
        bool canStart = members.Length > 0 && (mode.Batches == 0 || members.Any(b => b.GetComponent<ComplexFabricator>() != null));
        var go = MakeButton(opTabs, Tr("开始记录", "Start trial"),
            () => Begin(mode.Seconds, mode.Batches, mode.Align), 112, HeaderColor);
        go.name = "StartTrial";
        EnableButton(go, canStart);
        if (!canStart)
        {
            go.bgImage.color = ButtonColor;
            Caption(go).color = SecondaryColor;
            Tip(go, members.Length == 0 ? Tr("先选择设备", "Select a device first") :
                Tr("计批需要加工站", "Batch runs need a fabricator"));
        }
        if (local)
            MakeButton(opTabs, Tr("上次结果", "Last result"), () =>
            {
                ResetTrialPage(false);
                trialMembers.Clear();
                trialMembers.UnionWith(trial.Members.Keys);
                RenderOperations();
            }, 120).name = "LastTrial";
        DetailSection(opLeft, Tr($"将测量 {members.Length} 台设备", $"{members.Length} selected"), HeaderColor);
        if (trial != null && !saved)
            AddMessage(opLeft, local ? trial.Complete ? Tr("开始会替换上次结果，可先保存对比。", "Replaces last result. Save it first to compare.") : Tr("开始会替换上次结果。", "Replaces last result.") :
                Tr("开始会替换其他星球的最近记录。", "Replaces the latest result on another world."), FeedColor);
        if (members.Length == 0) AddMessage(opLeft, Tr("从右边勾选，或在地图上框选。", "Select on the right or drag a box on the map."));
        if (mode.Batches > 0) AddMessage(opLeft, Tr("按所选加工站合计完成批数结束，至少选一台加工站。", "Counts batches across selected fabricators. Select at least one."), FeedColor);
        if (mode.Align) AddMessage(opLeft, Tr("预热后从周期起点开始。", "Starts at a cycle boundary after warmup."), SecondaryColor);
        var buttons = DetailRow(opLeft, "TrialTools", ButtonHeight + 9, ListSurfaceColor);
        OfferMap(QuickButton(buttons, "SelectArea", Tr("地图框选", "On map"), 0, 0.33f, () => StartSurvey(MapMode.Devices)));
        var preset = QuickButton(buttons, "TrialGroups", Tr("常用设备组 ▼", "Presets ▼"), 0.33f, 0.72f, () => { });
        preset.onClick += () => OpenPopup(preset, new (string, System.Action, bool)[] {
            (Tr("供水制氧组", "Water and oxygen"), () => TrialGroup(Sites("WaterPurifier", "Electrolyzer")), false),
            (Tr("加工设备组", "Fabricators"), () => TrialGroup(choices.Where(b => b.GetComponent<ComplexFabricator>() != null)), false)
        });
        if (members.Length > 0)
            QuickButton(buttons, "ClearTrial", Tr("清空", "Clear"), 0.72f, 1, () => TrialGroup(Array.Empty<BuildingComplete>()));
        if (matched) Repeat(basis);
        else if (basis?.World == worldId)
        {
            var original = choices.Where(b => basis.Members.GetValueOrDefault(OperationsMeter.Id(b)) == b.PrefabID().ToString()).ToArray();
            if (original.Length == basis.Members.Count && basis.Complete)
                MakeButton(opLeft, Tr($"恢复对比设备 · {original.Length} 台", $"Use saved devices · {original.Length}"), () => TrialGroup(original), 0).name = "RestoreScope";
            else AddMessage(opLeft, Tr("对比记录或设备不全，请重新测量。", "Saved devices or record incomplete."), FeedColor);
        }
        if (members.Length > 0)
        {
            MakeButton(opLeft, trialPreview ? Tr("收起上期产耗与配方", "Hide preview") : Tr("上期产耗与配方  ›", "Last cycle & recipes  ›"),
                () => { trialPreview = !trialPreview; RenderOperations(); }, 0).name = "TrialPreview";
            if (trialPreview) ShowGroupFlows(members);
        }
        string query = trialSearch.text?.Trim() ?? "";
        var list = query.Length == 0 ? choices :
            choices.Where(b => SiteName(b).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        int hidden = members.Except(list).Count();
        if (hidden > 0)
            AddMessage(opLeft, Tr($"另有 {hidden} 台不在搜索结果中，仍会记录。", $"{hidden} selected outside search will also be measured."), FeedColor);
        if (members.Length > 0)
        {
            DetailSection(opLeft, Tr("已选设备", "Selected devices"), TableSectionColor);
            foreach (var b in members)
            {
                var row = DetailRow(opLeft, "SelectedSite", ButtonHeight + 5,
                    opLeft.childCount % 2 == 0 ? RowColor : AlternateRowColor);
                var area = Rect("Site", row, Vector2.zero, new Vector2(0.87f, 1));
                var siteName = SiteName(b);
                FitText(Label(WithIcon(area, b.PrefabID().ToString(), compactUi ? 16 : 21), siteName, BodyTextSize), MinimumTextSize);
                var item = QuickButton(row, "RemoveTrialSite", "×", 0.88f, 1, () =>
                {
                    if (b != null) trialMembers.Remove(OperationsMeter.Id(b));
                    RenderOperations();
                }, inset: 1);
                Tip(item, Tr("移除 ", "Remove ") + siteName);
            }
        }
        TrialHelp();
        const int size = 18;
        int pages = Math.Max(1, (list.Length + size - 1) / size);
        scopePage = Math.Min(scopePage, pages - 1);
        if (pages > 1)
        {
            var pager = DetailRow(opRight, "Pages", ButtonHeight + 8, ListSurfaceColor);
            void Page(int i) { scopePage = i; opRight.anchoredPosition = Vector2.zero; RenderOperations(); }
            QuickButton(pager, "PrevTrialPage", "‹", 0, 0.18f, () => Page((scopePage + pages - 1) % pages));
            QuickText(pager, Tr($"可选设备  ·  第 {scopePage + 1} / {pages} 页", $"Devices · page {scopePage + 1} / {pages}"), 0.23f, 0.82f, TextColor);
            QuickButton(pager, "NextTrialPage", "›", 0.82f, 1, () => Page((scopePage + 1) % pages));
        }
        if (list.Length == 0) AddMessage(opRight, Tr("没有匹配的设备", "No matching devices"), SecondaryColor);
        foreach (var site in list.Skip(scopePage * size).Take(size))
        {
            int id = OperationsMeter.Id(site);
            bool chosen = trialMembers.Contains(id);
            var choice = MakeButton(opRight, SiteName(site), () =>
            {
                if (Meter.Running || site == null) return;
                if (!trialMembers.Add(id)) trialMembers.Remove(id);
                RenderOperations();
            }, 0, chosen ? SelectedColor : RowColor);
            var rect = (RectTransform)choice.transform;
            AddCheckMark(rect).SetActive(chosen);
            PutIcon(rect, site.PrefabID().ToString(), compactUi ? 16 : 22, compactUi ? 22 : 33);
            var label = Caption(choice);
            label.color = TextColor;
            label.alignment = TextAlignmentOptions.MidlineLeft;
            label.margin = new Vector4(compactUi ? 43 : 63, 0, 4, 0);
        }
    }

    private void TrialHelp()
    {
        Help(opLeft, Tr("测量范围与对比", "Scope and comparison"), Tr("事件只统计所选设备的原生结算。未见事件不能证明为零。库存只含设备内部，不含管网、地面和仓库。按游戏时间计时，暂停不累积。新记录替换上次结果，基线另存。",
            "Native events on selected devices only. No event does not prove zero. Stocks exclude pipes, floor and external storage. Game time pauses with play. A new trial replaces the last result, keeping the baseline."));
    }

    private static string DeviceSummary(IEnumerable<string> ids)
    {
        var groups = ids.GroupBy(id => id).Select(g => PrefabName(new Tag(g.Key)) + " ×" + g.Count()).ToArray();
        return string.Join("  ·  ", groups.Take(5)) + (groups.Length > 5 ? Tr($" 等 {groups.Length} 种", $" ({groups.Length} types)") : "");
    }

    private void ShowTrialResults(Trial t, Trial a, TrialComparison comparison)
    {
        double duration = (t.Running ? Meter.Now : t.Ended) - t.Started;
        if (a != null && !t.Running && a.World == t.World && !a.SameWindow(t))
        {
            if (comparison != null) ShowComparison(comparison);
            else AddMessage(opRight, Tr("设备不同、记录不全或时间重叠，未计算差值。", "Different devices, incomplete or overlapping records. No delta."), SecondaryColor);
        }
        if (t.Running && (t.Changed || t.Gaps > 0))
            AddMessage(opRight, Tr("设备变动或采样中断，无法可靠对比。", "Equipment or sampling changed."), FeedColor);
        if (t.DeviceSamples > 0)
        {
            string activity = t.Active == t.DeviceSamples && t.DeviceSamples == t.Members.Count * t.Samples ?
                Tr($"{t.Samples} 次检查时，所选设备都在运行。", $"All devices active in {t.Samples} checks.") :
                Tr($"可观察设备运行占比约 {100.0 * t.Active / t.DeviceSamples:0.#}%（{t.Samples} 次检查）",
                    $"Observed activity ~{100.0 * t.Active / t.DeviceSamples:0.#}% ({t.Samples} checks)");
            AddMessage(opRight, activity, SecondaryColor);
        }
        if (t.HasDebug || t.Loss > 0)
        {
            if (t.HasDebug) Fact(opRight, Tr("调试发电", "Debug generation"), LongValue(t.External) + " kJ");
            if (t.Loss > 0) Fact(opRight, Tr("电力损失", "Power loss"), LongValue(t.Loss) + " kJ");
            AddMessage(opRight, Tr("外部供电未知，无法判断能否自给。", "External supply unknown. Self-sufficiency unverified."), FeedColor);
        }
        if (!t.Running && t.Flows.Count > 0 && !t.Flows.Any(f => f.Output > 0))
            AddMessage(opRight, Tr("这段时间只记录到消耗，未见产出。", "Only consumption was recorded."), SecondaryColor);
        if (t.Flows.Count == 0)
            AddMessage(opRight, duration <= 0 && !t.Running ? Tr("游戏时间未推进，请恢复游戏后再测。", "No elapsed game time. Resume and retry.") :
                Tr("暂未记录到产耗，不能判定为零。", "No flow recorded yet. This does not establish zero."), SecondaryColor);
        foreach (bool output in new[] { false, true })
        {
            double Amount(TrialFlow line) => output ? line.Output : line.Input;
            var lines = t.Flows.Where(f => Amount(f) > 0).OrderBy(f => GameText.Label(f.Id)).ToArray();
            if (lines.Length == 0) continue;
            var accent = output ? OutputSectionColor : InputSectionColor;
            DetailSection(opRight, output ? Tr("产出", "Produced") : Tr("消耗", "Consumed"), accent);
            foreach (var line in lines)
            {
                var unit = (FlowUnit)line.Unit;
                double amount = Amount(line);
                string rate = null;
                if (duration > 0 && !t.Running && !t.Changed && t.Gaps == 0)
                {
                    string mean = unit switch
                    {
                        FlowUnit.Kilojoules => LongValue(amount * 1000 / duration) + " W",
                        FlowUnit.Kilograms when amount < duration => LongValue(amount * 1000 / duration) + " g/s",
                        _ => LongValue(amount / duration) + " " + UnitSymbol(unit) + "/s"
                    };
                    rate = Tr("本次平均 ", "Mean ") + mean;
                }
                if (trialDetails && output && line.Events >= 2)
                    rate += Tr($" · 最长产出间隔 {line.LongestGap:0.#} 秒", $" · Longest gap {line.LongestGap:0.#} s");
                string value = LongValue(amount) + " " + UnitSymbol(unit);
                if (rate == null || trialDetails || compactUi)
                    DetailValueRow(opRight, line.Id, GameText.Label(line.Id), value, accent, opRight.childCount, rate);
                else
                {
                    var row = DetailRow(opRight, "MeasuredFlow", ButtonHeight + 6,
                        opRight.childCount % 2 == 0 ? RowColor : AlternateRowColor);
                    var rule = Rect("Direction", row, Vector2.zero, Vector2.up);
                    rule.sizeDelta = new Vector2(3, 0);
                    SetInspectorImage(rule, accent);
                    var area = Rect("Resource", row, Vector2.zero, new Vector2(0.34f, 1));
                    var title = FitText(Label(WithIcon(area, line.Id, 17), GameText.Label(line.Id), BodyTextSize), MinimumTextSize);
                    title.raycastTarget = true;
                    Tip(title, title.text, title);
                    QuickText(row, value, 0.34f, 0.62f, TextColor, true, BodyTextSize + 1, true);
                    QuickText(row, rate, 0.62f, 1, SecondaryColor, true, BodyTextSize - 1);
                }
            }
        }
        if (t.Running || !trialDetails) return;
        if (t.DeviceSamples > 0)
            Fact(opRight, Tr("运行读数 / 设备读数", "Active / device readings"), $"{t.Active} / {t.DeviceSamples}", null,
                Tr($"平均每台估计停机 {duration * (1 - (double)t.Active / t.DeviceSamples):0.#} 秒", $"Estimated idle per device {duration * (1 - (double)t.Active / t.DeviceSamples):0.#} s"));
        DetailSection(opRight, Tr("机内库存 · 初 / 末", "Internal stock · start / end"), TableSectionColor);
        AddMessage(opRight, Tr($"相对起点取样 {t.FirstStockTime - t.Started:0.##} 秒 / {t.LastStockTime - t.Started:0.##} 秒，边界附近的装卸可能跨样本。",
            $"Stock sampled at +{t.FirstStockTime - t.Started:0.##} / +{t.LastStockTime - t.Started:0.##} s. Transfers near endpoints may straddle the samples."), SecondaryColor);
        foreach (var id in t.Opening.Keys.Union(t.Closing.Keys))
        {
            double start = t.Opening.GetValueOrDefault(id), end = t.Closing.GetValueOrDefault(id);
            string low = t.Minimum == null ? "" : Tr($"采样最低 {t.Minimum.GetValueOrDefault(id):0.##} kg",
                $"Sample minimum {t.Minimum.GetValueOrDefault(id):0.##} kg");
            if (end + 0.001 < start)
                low += Tr(" · 预装库存有净消耗", " · net stock drawdown");
            Fact(opRight, GameText.Label(id), $"{start:0.##} / {end:0.##} kg", id,
                low);
            if (t.UnassignedMass(id) is double residual && Math.Abs(residual) >= 0.005)
                Fact(opRight, residual > 0 ? Tr("额外流入", "Other inflow") : Tr("额外流出", "Other outflow"),
                    $"{Math.Abs(residual):0.##} kg");
        }
        Help(opRight, Tr("额外流量估算", "Other flow estimates"), Tr("额外流量按机内存量和生产记录推算。搬运、管道和排放都会影响它。",
            "Unassigned inflow = stock change + logged use − output. Hauling, pipes, emissions or missing events can contribute."));
    }
}
