using System;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal enum StopReason { None, Active, Disabled, Automation, NoOrder, Broken, Hot, Flooded, Power, EmptyPipe, NoIntake, Materials, Fuel, Blocked }

// References are bound once at registration. Read only game flags during sampling.
// Never count repeated panel refreshes or paused frames as additional observations.
internal sealed class MachineProbe
{
    internal readonly BuildingComplete Site;
    private readonly Operational operation;
    private readonly KSelectable status;
    private readonly ComplexFabricator fabricator;
    private readonly BuildingEnabledButton enable;
    private readonly EnergyGenerator generator;
    private readonly Storage[] stores;
    private int previous = -2, lastActive = -1;
    internal StopReason Last { get; private set; }
    internal int Streak { get; private set; }
    internal bool Ordered => fabricator != null && (fabricator.HasAnyOrder || fabricator.CurrentWorkingOrder != null);
    internal bool RecentlyActive => lastActive >= 0 && previous - lastActive <= CycleMeasurements.SamplesPerCycle;
    internal bool Sustained => Last >= StopReason.Broken &&
        Streak >= (Last is StopReason.Materials or StopReason.Fuel or StopReason.EmptyPipe or StopReason.NoIntake ? 5 : 3);
    internal bool Failure => Last is StopReason.Broken or StopReason.Hot or StopReason.Flooded;

    internal MachineProbe(BuildingComplete site, Operational op)
    {
        Site = site;
        operation = op;
        status = site.GetComponent<KSelectable>();
        enable = site.GetComponent<BuildingEnabledButton>();
        fabricator = site.GetComponent<ComplexFabricator>();
        generator = site.GetComponent<EnergyGenerator>();
        stores = site.GetComponents<Storage>();
    }

    internal static bool AutomationOff(Operational op) => op != null &&
        op.Flags.TryGetValue(LogicOperationalController.LogicOperationalFlag, out bool allowed) && !allowed;

    internal bool Empty(Tag tag)
    {
        if (stores.Length == 0) return false;
        foreach (var store in stores)
            if (store == null || store.GetMassAvailable(tag) > 0) return false;
        return true;
    }

    internal Tag MissingFuel()
    {
        if (generator != null && generator.CircuitID != CircuitManager.INVALID_ID)
            foreach (var input in generator.formula.inputs ?? Array.Empty<EnergyGenerator.InputItem>())
                if (input.tag.IsValid && input.consumptionRate > 0 && Empty(input.tag)) return input.tag;
        return default;
    }

    internal StopReason Read()
    {
        if (Site == null || !Site.isActiveAndEnabled || operation == null || status == null) return StopReason.None;
        var flags = Db.Get().BuildingStatusItems;
        if (enable != null && !enable.IsEnabled || status.HasStatusItem(flags.BuildingDisabled) ||
            status.HasStatusItem(flags.PowerButtonOff)) return StopReason.Disabled;
        if (AutomationOff(operation)) return StopReason.Automation;
        if (operation.IsActive) return StopReason.Active;
        if (fabricator != null && !Ordered) return StopReason.NoOrder;
        if (status.HasStatusItem(flags.Broken)) return StopReason.Broken;
        if (status.HasStatusItem(flags.Overheated)) return StopReason.Hot;
        if (status.HasStatusItem(flags.Flooded)) return StopReason.Flooded;
        if (status.HasStatusItem(flags.NeedPower) || status.HasStatusItem(flags.NotEnoughPower)) return StopReason.Power;
        if (status.HasStatusItem(flags.OutputPipeFull) || status.HasStatusItem(flags.ConduitBlocked) ||
            status.HasStatusItem(flags.OutputTileBlocked) || status.HasStatusItem(flags.EmittingBlockedHighPressure) ||
            status.HasStatusItem(flags.ConduitBlockedMultiples)) return StopReason.Blocked;
        if (status.HasStatusItem(flags.LiquidPipeEmpty) || status.HasStatusItem(flags.GasPipeEmpty) ||
            status.HasStatusItem(flags.NeedLiquidIn) || status.HasStatusItem(flags.NeedGasIn)) return StopReason.EmptyPipe;
        if (status.HasStatusItem(flags.NoLiquidElementToPump) || status.HasStatusItem(flags.NoGasElementToPump)) return StopReason.NoIntake;
        if (MissingFuel().IsValid) return StopReason.Fuel;
        if (status.HasStatusItem(flags.WaitingForMaterials) || status.HasStatusItem(flags.NeedResourceMass) ||
            status.HasStatusItem(flags.MaterialsUnavailable)) return StopReason.Materials;
        return StopReason.None;
    }

    internal void Observe(int slot, StopReason reason)
    {
        if (slot == previous && Last == reason) return;
        if (slot < previous) lastActive = -1;
        if (reason == StopReason.Active) lastActive = slot;
        Streak = previous + 1 == slot && Last == reason ? Streak + 1 : 1;
        Last = reason;
        previous = slot;
    }

    internal static string Description(StopReason state) => state switch
    {
        StopReason.Disabled => Tr("手动停用","Disabled"),
        StopReason.Automation => Tr("自动化关闭","Automation off"),
        StopReason.NoOrder => Tr("没有生产订单","No orders"),
        StopReason.Active => Tr("正在运行","Running"),
        StopReason.Broken => Tr("损坏停机","Broken"),
        StopReason.Hot => Tr("过热停机","Overheated"),
        StopReason.Flooded => Tr("被淹停机","Flooded"),
        StopReason.Power => Tr("供电不足","Lacking power"),
        StopReason.Blocked => Tr("出口受阻","Blocked output"),
        StopReason.EmptyPipe => Tr("管道未供料","No pipe feed"),
        StopReason.NoIntake => Tr("入口没有可抽取的物质","Nothing to pump"),
        StopReason.Fuel => Tr("机内缺燃料","Out of fuel"),
        StopReason.Materials => Tr("等待原料","Waiting for inputs"),
        _ => ""
    };
}
