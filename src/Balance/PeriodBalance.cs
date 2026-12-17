using System;
using System.Linq;
using static OniResourceBalance.GameText;

namespace OniResourceBalance;

internal struct PeriodBalance
{
    internal ResourceAverage Output;
    internal ResourceAverage Input;
    internal int Recorded;
    internal double Subtotal;
    internal bool Incomplete => Output.Samples < CycleMeasurements.AverageCycles;
    internal bool Conflict => Output.Samples > 0 && Recorded > Output.Samples &&
        PlanningMath.NetFlow(Output.Amount.Value, Input.Amount.Value) * Subtotal < 0;

    internal void Include(ResourceReading day)
    {
        if (day.Produced.Amount is not double made || day.Consumed.Amount is not double used)
            return;
        Recorded++;
        Subtotal += PlanningMath.NetFlow(made, used);
        if (!day.Net.Amount.HasValue || day.Net.Partial || day.Net.Estimated)
            return;
        Output = Output.Add(made, false);
        Input = Input.Add(used, false);
    }
}

internal sealed partial class ResourcePlanningPanel
{
    private string CoverageNote(ResourceKey key)
    {
        var period = world.Records.Period(key);
        int pairs = period.Output.Samples;
        string note = pairs == 0
            ? Tr("没有完整的周期收支。", "No complete cycles yet.")
            : Tr($"均值按 {pairs} 个完整周期计算。", $"Based on {pairs} complete cycles.");
        if (period.Conflict)
            note += Tr(" 其余记录的变化方向不同，暂不预测趋势。", " Other readings differ in direction.");
        if (world.Records.WeakChannels.TryGetValue(key, out var sources))
            note += Tr("\n曾有观测缺口 · ", "\nCoverage gaps · ") + string.Join(" / ", sources.OrderBy(s => s).Take(4).Select(id => GameText.PrefabName(new Tag(id))));
        return note;
    }
}
