using System;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using static OniResourceBalance.GameText;
using Role = OniResourceBalance.EquipmentIndex.Role;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private sealed partial class SurveyTool
    {
        private bool bounded;
        private BuildingComplete[] machines = Array.Empty<BuildingComplete>();
        private EquipmentIndex Equipment => report.Equipment;

        private static string Relationship(Role role)
        {
            bool actual = (role & (Role.Used | Role.Made)) != 0;
            bool input = role.HasFlag(actual ? Role.Used : Role.Input);
            bool output = role.HasFlag(actual ? Role.Made : Role.Output);
            if (actual)
                return input && output ? Tr("上期有进有出", "Used and made last cycle") :
                    input ? Tr("上期有消耗", "Used last cycle") : Tr("上期有产出", "Made last cycle");
            return input && output ? Tr("配方可进可出", "Recipe input and output") :
                input ? Tr("配方用料", "Recipe input") : Tr("配方产物", "Recipe output");
        }

        private static bool Running(BuildingComplete site) => site.GetComponent<Operational>()?.IsActive == true;

        private static string CurrentState(BuildingComplete site)
        {
            if (!Meter.HasSample) return Tr("继续游戏后更新状态", "Resume to confirm status");
            var flags = site.GetComponent<KSelectable>();
            var op = site.GetComponent<Operational>();
            if (Meter.Machines.TryGetValue(site, out var probe) && probe.Read() is var reason && reason != StopReason.None)
                return MachineProbe.Description(reason);
            // Only surface an actual status from this building. A missing item in the
            // colony inventory, idle time or a recipe alone cannot identify a fault.
            var group = flags?.GetStatusItemGroup();
            if (group != null)
            {
                foreach (var entry in group)
                {
                    if (entry.item == null || entry.item.notificationType is not
                        (NotificationType.Bad or NotificationType.BadMinor or NotificationType.DuplicantThreatening)) continue;
                    var name = Plain(entry.GetName()).Replace('\n', ' ').Trim();
                    if (name.Length > 0) return name;
                }
            }
            if (op == null) return Tr("可查收支", "Inspect flows");
            return op.IsOperational ? Tr("待机", "Idle") : Tr("未运行，查看建筑状态", "Stopped. Check status.");
        }

        private void ReadEquipment(bool reset)
        {
            if (chain != null)
            {
                if (Equipment.Available(chain.Origin) && Equipment.Available(chain.Current))
                {
                    next = Time.unscaledTime + 3;
                    DrawControls();
                    return;
                }
                chain = null;
            }
            var previous = reset ? null : machines.ElementAtOrDefault(index);
            machines = sites.Length > 0 ? sites.Where(Equipment.Available).ToArray() :
                Equipment.Select(bounded ? Area : null, filter, room);
            index = Math.Max(0, Array.IndexOf(machines, previous));
            next = Time.unscaledTime + 3;
            DrawControls();
        }

        private void DrawEquipment(RectTransform header)
        {
            string scope = filter is { } k ? GameText.Label(k.Id) : Tr("可计量设备", "Metered machines");
            if (!hasArea)
            {
                Text(header, Tr($"拖框检查{scope} · 右键或 Esc 退出", $"Drag to inspect {scope} · Esc to exit"), 0.83f);
                return;
            }
            string where = sites.Length > 0 ? Tr("本组", "Group") : bounded ? Scope : Tr("本星", "World");
            var active = machines.Count(Running);
            string activity = Meter.HasSample ? Tr($"运行中 {active} 台", $"{active} running") : Tr("等首次采样", "Awaiting sample");
            Text(header, Tr($"{where} · {scope}  {machines.Length} 台  ·  {activity}",
                $"{where} · {scope} · {machines.Length} machines · {activity}"), 0.82f);
            if (machines.Length == 0)
            {
                Text(TopBand("Empty", bar, 32, 35), Tr("这里没有匹配的可计量设备。试着扩大范围。", "No match. Try a larger area."), 1);
                Text(TopBand("Scope", bar, 30, 68), Tr("仅检查已探索的建筑，改建后请重新打开收支。", "Explored buildings only. Reopen Flow after construction."), 1);
                return;
            }

            var current = machines[index];
            string relation = filter.HasValue ? Relationship(Equipment.For(filter.Value, current)) + " · " : "";
            Text(TopBand("Current", bar, 29, 35), SiteName(current) + " · " + relation + CurrentState(current), 1);
            bar.sizeDelta += new Vector2(0, 26);
            var scopeRow = TopBand("Scope", bar, 28, 62);
            Text(scopeRow, sites.Length > 0 ? Tr("选中提示时的设备，显示当前状态。","Selected group · live status.") :
                filter.HasValue && !bounded ? Tr("拖框缩小范围，配方仅说明用途。","Drag to narrow · recipes show possible use.") :
                Tr("留意和实验包含整组选中设备。","Watch and trial apply to this group."), 0.72f);
            Button(scopeRow, "Trace", Tr("查产耗链","Trace"),0.72f,0.995f,()=>Trace(current));

            var row = TopBand("Actions", bar, 36, 92);
            if (machines.Length > 1)
                Button(row, "NextMachine", Tr($"换一台 {index+1}/{machines.Length}", $"Next {index+1}/{machines.Length}"),
                    0.005f, 0.275f, () =>
                    {
                        index = (index + 1) % machines.Length;
                        ReadEquipment(false);
                        FocusMachine();
                    });
            Button(row, "LocateMachine", Tr("定位", "Locate"), machines.Length > 1 ? 0.275f : 0.005f, 0.45f, FocusMachine);
            var watch = Meter.Watches.GetValueOrDefault(world);
            bool observable = machines.All(site => site.TryGetComponent<Operational>(out _));
            var track = Button(row, "WatchMachines", watch != null ? Tr("查看留意", "Review") : Tr("帮我留意", "Watch"),
                0.45f, 0.7f, () =>
                {
                    if (watch != null) { ReviewWatch(watch); return; }
                    if (Meter.TryWatch(report, machines)) Exit();
                    else ReadEquipment(false);
                });
            track.isInteractable = watch != null || observable;
            Tip(track, watch != null ? Tr("本星已有留意任务，点开查看或停止。", "Review or stop the existing watch.") :
                !observable ? Tr("部分设备不提供运行状态，可改用实测记录收支。", "Some devices lack activity readings. Use a trial.") :
                Tr($"分别检查这 {machines.Length} 台是否连续运行三次采样，最多一周期。结果只通知一次。", $"Watch these {machines.Length} machines for one cycle. One notification."));
            var trial = Button(row, "TrialMachines", Tr("带入实测", "Trial"), 0.7f, 0.995f, () =>
            {
                if (Meter.Running || !machines.All(Equipment.Available)) { ReadEquipment(false); return; }
                var selection = machines;
                Open(font, panel =>
                {
                    panel.ChangeWorld(world);
                    if (panel.worldId == world && !Meter.Running) panel.TrialGroup(selection);
                });
            });
            trial.isInteractable = !Meter.Running;
            Tip(trial, Meter.Running ? Tr("已有设备正在记录。", "Trial in progress.") :
                Tr("仅带入勾选范围。点开始记录后才会收集数据。", "Select only. Press Start to record."));
        }

        private void FocusMachine()
        {
            var current = machines.ElementAtOrDefault(index);
            if (!Equipment.Available(current)) { ReadEquipment(false); return; }
            CameraController.Instance.CameraGoTo(current.transform.position, 10f, true);
        }
    }
}
