using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace OniResourceBalance;

internal static class NativeObservation
{
    internal static bool WrapCall(List<CodeInstruction> code, MethodInfo original, CodeInstruction source, MethodInfo wrapper)
    {
        if (original == null)
            return false;
        int index = code.FindIndex(instruction => instruction.Calls(original));
        if (index < 0 || code.FindLastIndex(instruction => instruction.Calls(original)) != index ||
            code[index].labels.Count > 0 || code[index].blocks.Count > 0)
            return false;

        code[index] = new CodeInstruction(OpCodes.Call, wrapper);
        code.Insert(index, source);
        return true;
    }

    internal static TReading Capture<TState, TReading>(TState state, Func<TState, TReading> read,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        var measurements = PlannerSession.Measurements;
        try
        {
            if (measurements.IsCollecting)
                return read(state);
        }
        catch (Exception error)
        {
            measurements.ReportObservationFailure(file, line, error);
        }
        return default;
    }

    internal static void Record<TState>(TState state, Action<CycleMeasurements, TState> record, bool requireCollection = true,
        [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        var measurements = PlannerSession.Measurements;
        try
        {
            if (!requireCollection || measurements.IsCollecting)
                record(measurements, state);
        }
        catch (Exception error)
        {
            measurements.ReportObservationFailure(file, line, error);
        }
    }
}
