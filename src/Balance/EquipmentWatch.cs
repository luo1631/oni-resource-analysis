using System;
using System.Collections.Generic;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

// An explicit one-shot request. Keep the original machines even if the plumbing changes.
// Do not serialize live Unity references or replay a notification after loading.
internal sealed class EquipmentWatch
{
    private readonly BuildingComplete[] devices;
    private readonly string world, label;
    private readonly double start;
    private readonly int[] runs;
    private readonly HashSet<int> seen = new();
    private double last = double.NegativeInfinity;
    internal string Result { get; private set; }
    internal Notification Notice { get; private set; }
    internal int Count => devices.Length;
    internal string Status => Result ?? (SpeedControlScreen.Instance.IsPaused ?
        Tr($"已暂停，继续后观察{label}", "Paused. Resume to observe.") :
        Tr($"{label} · 已见 {seen.Count}/{Count} 台连续运行", $"{label} · {seen.Count}/{Count} ran"));
    internal string Targets => string.Join("  ", devices.Where(c => c != null).Take(8).Select(c =>
    {
        var pos = Grid.CellToXY(Grid.PosToCell(c));
        return $"{PrefabName(c.PrefabID())} ({pos.x}, {pos.y})";
    })) + (Count > 8 ? " …" : "");

    internal EquipmentWatch(string name, BuildingComplete[] targets, double now)
    {
        world = name;
        devices = targets;
        var type = devices[0].PrefabID();
        label = devices.All(b => b.PrefabID() == type) ? PrefabName(type) : Tr("设备", "machines");
        runs = new int[devices.Length];
        start = now;
    }

    internal void Sample(double now, Func<BuildingComplete, bool> isActive)
    {
        if (Result != null || now <= last || now <= start) return;
        if (devices.Any(c => c == null))
        {
            Result = Tr("目标已拆除，观察结束", "A target was removed. Watch ended.");
            return;
        }
        if (now - last > CycleMeasurements.SampleSpacing * 1.5) Array.Clear(runs, 0, runs.Length);
        last = now;
        for (int i = 0; i < devices.Length; i++)
        {
            runs[i] = isActive(devices[i]) ? runs[i] + 1 : 0;
            if (runs[i] >= 3) seen.Add(i);
        }
        if (seen.Count == Count)
            Result = Tr($"{Count} 台{label}均连续运行过", $"All {Count} machines ran");
        else if (now - start >= PlanningMath.SecondsPerCycle)
            Result = Tr($"一周期内见 {seen.Count}/{Count} 台连续运行", $"In one cycle {seen.Count}/{Count} ran");
        if (Result == null || NotificationManager.Instance == null) return;
        Notice = new Notification(world + " · " + Result, NotificationType.Neutral,
            tooltip: (_, _) => Targets + Tr("\n每台分别连续运行至少三次采样。点开收支查看。", "\nThree consecutive active samples per unit. Open Flow to review."),
            expires: true, delay: 0, custom_click_callback: _ => ResourcePlanningPanel.ReviewWatch(this),
            clear_on_click: true, show_dismiss_button: true)
        {
            // A group has no single Notifier. Match Notifier.Add's ready and expiry clocks.
            GameTime = UnityEngine.Time.time,
            Time = KTime.Instance.UnscaledGameTime,
            playSound = false
        };
        NotificationManager.Instance.AddNotification(Notice);
    }

    internal void Clear()
    {
        if (Notice != null && NotificationManager.Instance != null) Notice.Clear();
        Notice = null;
    }
}
