using System;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal sealed partial class ResourcePlanningPanel
{
    private void ShowRooms()
    {
        var fixtures = Sites("FlushToilet", "WashSink").ToArray();
        var sieves = world.WaterPurifiers.Where(b => b != null).ToArray();
        DetailSection(opLeft, Tr("卫生间 · 上期结算", "Sanitation · last cycle"), HeaderColor);
        if (fixtures.Length == 0)
            AddMessage(opLeft, Tr("未发现抽水马桶或洗手池。", "No lavatories or sinks."));
        foreach (var group in fixtures.GroupBy(site => Game.Instance.roomProber?.GetRoomOfGameObject(site.gameObject)))
        {
            var members = group.ToArray();
            string name = GameText.Source(members[0].gameObject, "", room: group.Key).Room;
            DetailSection(opLeft, name.Length == 0 ? Tr("房间未识别", "Unassigned") : name, TableSectionColor);
            var clean = Observed(members, "Water", MeasuredFlow.WorkInput);
            var dirty = Observed(members, "DirtyWater", MeasuredFlow.WorkOutput);
            int toilets = members.Count(b => b.PrefabID() == "FlushToilet");
            AddMessage(opLeft, Tr($"抽水马桶 ×{toilets}    洗手池 ×{members.Length - toilets}",
                $"Lavatories ×{toilets}    Sinks ×{members.Length - toilets}"));
            Fact(opLeft, Tr("清水消耗", "Water used"), MassText(clean), "Water");
            Fact(opLeft, Tr("污水产出", "Waste water"), MassText(dirty), "DirtyWater");
            if (clean.Complete && dirty.Complete)
                Fact(opLeft, Tr("水量差", "Water difference"), LongValue(dirty.Amount - clean.Amount, true) + " kg");
            IconButton(MakeButton(opLeft, Tr("定位  ", "Locate  ") + SiteName(members[0]), () => LocateEntity(members[0].gameObject), 0), members[0].PrefabID().ToString());
            MakeButton(opLeft, Tr("实测 · 仅这些洁具", "Trial · fixtures only"), () => TrialGroup(members), 0);
        }

        DetailSection(opRight, Tr("全星球 · 共享回水", "World · shared water return"), HeaderColor);
        var input = Observed(fixtures, "Water", MeasuredFlow.WorkInput);
        var output = Observed(fixtures, "DirtyWater", MeasuredFlow.WorkOutput);
        var perVisit = fixtures.Select(f => f.GetComponent<FlushToilet>()).Where(t => t != null)
            .Select(t => (Water: t.massConsumedPerUse, Waste: t.massEmittedPerUse)).Distinct().ToArray();
        if (perVisit.Length == 1)
        {
            var single = perVisit[0];
            Fact(opRight, Tr("每次冲水", "Per flush"), $"{single.Water:0.##} kg", "Water");
            Fact(opRight, Tr("每次排水", "Waste per flush"), $"{single.Waste:0.##} kg", "DirtyWater");
            if (single.Waste > single.Water)
                Fact(opRight, Tr("每次净增", "Extra per flush"), $"+{single.Waste - single.Water:0.##} kg", "DirtyWater");
        }
        Fact(opRight, Tr("洁具总进水", "Fixture input"), MassText(input), "Water");
        Fact(opRight, Tr("洁具总排水", "Fixture output"), MassText(output), "DirtyWater");
        Fact(opRight, Tr($"净水器 ×{sieves.Length}", $"Sieves ×{sieves.Length}"),
            MassText(Observed(sieves, "Water", MeasuredFlow.ConvertedOutput)), "Water", Tr("全用途产水，只计一次", "All uses, counted once"));
        var rules = sieves.Select(b => Conversion(b, SimHashes.DirtyWater, SimHashes.Water)).Where(r => r.Input > 0)
            .Select(r => (Yield: r.Output / r.Input, Filter: r.Other / r.Input)).Distinct().ToArray();
        if (rules.Length == 1 && output.Complete && input.Complete)
        {
            double net = output.Amount * rules[0].Yield - input.Amount;
            DetailSection(opRight, Tr("假设排水全部净化回用", "If all waste is reclaimed"), HeaderColor);
            Fact(opRight, Tr("滤料需求", "Filter demand"), $"{output.Amount * rules[0].Filter:0.##} kg", "Sand");
            Fact(opRight, net >= 0 ? Tr("需分流或暂存", "Divert or buffer") : Tr("需补水", "Makeup water"), $"{Math.Abs(net):0.##} kg", "Water");
        }
        Help(opRight, Tr("回水与房间统计", "Return water and rooms"),
            Tr("按当前房间分组，改建后请重测一个周期。回水管要预留溢流出口。净水器可能供给其他设备，需另查回路和消毒。",
                "Grouped by current room. Remeasure after remodeling. Allow overflow and check shared routes and sanitation."));
    }
}
