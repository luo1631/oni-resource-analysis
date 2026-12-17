using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace OniResourceBalance;

[HarmonyPatch]
internal static class MeasurePipeLosses
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(ConduitConsumer), "Consume", new[] { typeof(float), typeof(ConduitFlow) });
        yield return AccessTools.Method(typeof(EntityConduitConsumer), "Consume", new[] { typeof(float), typeof(ConduitFlow) });
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        var native = AccessTools.Method(typeof(ConduitFlow), nameof(ConduitFlow.RemoveElement), new[] { typeof(int), typeof(float) });
        var observe = AccessTools.Method(typeof(MeasurePipeLosses), original.DeclaringType == typeof(ConduitConsumer)
            ? nameof(RemoveBuildingPacket) : nameof(RemoveEntityPacket));
        if (!NativeObservation.WrapCall(code, native, new CodeInstruction(OpCodes.Ldarg_0), observe))
            Debug.LogWarning("[OniResourceBalance] Pipe loss measurement is unavailable for " + original.DeclaringType.Name);
        return code;
    }

    private static ConduitFlow.ConduitContents RemoveBuildingPacket(ConduitFlow conduit, int cell, float amount, ConduitConsumer consumer)
    {
        var packet = conduit.RemoveElement(cell, amount);
        Observe(consumer, packet, consumer.capacityTag, consumer.wrongElementResult == ConduitConsumer.WrongElementResult.Destroy);
        return packet;
    }

    private static ConduitFlow.ConduitContents RemoveEntityPacket(ConduitFlow conduit, int cell, float amount, EntityConduitConsumer consumer)
    {
        var packet = conduit.RemoveElement(cell, amount);
        Observe(consumer, packet, consumer.capacityTag, consumer.wrongElementResult == EntityConduitConsumer.WrongElementResult.Destroy);
        return packet;
    }

    private static void Observe(KMonoBehaviour consumer, ConduitFlow.ConduitContents packet, Tag accepted, bool destroys)
    {
        if (!destroys || !(packet.mass > 0) || packet.element == SimHashes.Vacuum || accepted == GameTags.Any)
            return;
        NativeObservation.Record((consumer, packet, accepted), static (meter, args) =>
        {
            var element = ElementLoader.FindElementByHash(args.packet.element);
            if (element != null && !element.HasTag(args.accepted) && args.consumer.TryGetComponent<KPrefabID>(out var source))
                meter.RecordObject(source, element.tag, args.packet.mass, MeasuredFlow.PipeDiscard);
        });
    }
}

[HarmonyPatch(typeof(ConduitDispenser), "Dispense")]
internal static class MeasurePumpedPipeInputs
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        var native = AccessTools.Method(typeof(ConduitFlow), nameof(ConduitFlow.AddElement));
        if (!NativeObservation.WrapCall(code, native, new CodeInstruction(OpCodes.Ldarg_0),
            AccessTools.Method(typeof(MeasurePumpedPipeInputs), nameof(AddPacket))))
            Debug.LogWarning("[OniResourceBalance] Pumped pipe input measurements are unavailable.");
        return code;
    }

    private static float AddPacket(ConduitFlow conduit, int cell, SimHashes hash, float mass, float temperature,
        byte disease, int germs, ConduitDispenser dispenser)
    {
        float moved = conduit.AddElement(cell, hash, mass, temperature, disease, germs);
        if (moved > 0)
            NativeObservation.Record((dispenser, hash, moved), static (meter, args) =>
            {
                if (args.dispenser.TryGetComponent<ElementConsumer>(out var intake) && PipeRoutes.TransfersAmbient(args.dispenser, intake, args.hash) &&
                    args.dispenser.TryGetComponent<KPrefabID>(out var source) &&
                    ElementLoader.FindElementByHash(args.hash) is Element element)
                    meter.RecordObject(source, element.tag, args.moved, MeasuredFlow.PumpedIntoPipe);
            });
        return moved;
    }
}
