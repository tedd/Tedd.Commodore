using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.Machines;

namespace Tedd.Commodore.SpeedLab;

/// <summary>
/// Compares two machines field by field, private fields included: the sharp version of <see cref="StateHash"/>, which
/// also names the field that is different. Fields that only the fast paths use, and the latches of the CPU between two
/// instructions, have no meaning for the emulated machine and are left out.
/// </summary>
internal sealed class StateDiff
{
    private static readonly HashSet<string> Ignored = new()
    {
        "Cpu6502._foldCyclesDelta", "Cpu6502._burstExitRequested", "Cpu6502._mapOrIoTouched", "Cpu6502._inFastBurst",
        "Cpu6502._currentIdx", "Cpu6502._opcode", "Cpu6502._step", "Cpu6502._addr", "Cpu6502._wrongAddr", "Cpu6502._base", "Cpu6502._ptr",
        "Cpu6502._tmp", "Cpu6502._pageCross", "Cpu6502._servicingNmi",
        "CommodoreMachine._vicAt", "CommodoreMachine._ciaAt", "CommodoreMachine._soundAt", "CommodoreMachine._driveAt",
        "CommodoreMachine._todAt", "CommodoreMachine._vicHorizon", "CommodoreMachine._ciaHorizon", "CommodoreMachine._horizon",
        "CommodoreMachine._todTickAt", "CommodoreMachine._lastLineAt", "CommodoreMachine._cpuOffset", "CommodoreMachine._scaledAt",
        "CommodoreMachine._scaledPosition", "CommodoreMachine._busAt", "CommodoreMachine._runsAhead", "CommodoreMachine._aheadAccumulator",
        "Cpu6502._instructionStart", "Cpu6502._stopsAtSpecialCode", "CommodoreMachine._cpuLeads", "CommodoreMachine._allowBurst",
        "VicII._cellG", "VicII._cellV", "VicII._cellC", "VicII._foreground", "VicII._foregroundColumn", "VicII._foregroundEnd",
        "VicII._runs", "VicII._runCount",
        "Drive1541._chipsAt", "Drive1541._horizon", "Drive1541._cpuOffset",
        "CommodoreMachine._cpuShift", "CommodoreMachine._aheadRatio", "C128._vdcAt", "C128._chipsLag",
        "C64Memory._mapVersion", "C64Memory._guard", "C64Memory._guardBank",
        "C128Memory._mapVersion", "C128Memory._guard", "C128Memory._guardBase", "C128Memory._maps", "C128Memory._map", "C128Memory._layout",
    };

    private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
    private readonly List<string> _found = new();

    /// <summary>The fields with different values, at most 40.</summary>
    public static List<string> Compare(CommodoreMachine expected, CommodoreMachine actual)
    {
        var diff = new StateDiff();
        diff.Visit("machine", expected, actual);
        return diff._found;
    }

    private void Report(string path, object? expected, object? actual)
    {
        if (_found.Count < 40) _found.Add($"{path}: {actual ?? "null"}, expected {expected ?? "null"}");
    }

    private void Visit(string path, object? a, object? b)
    {
        if (a is null || b is null)
        {
            if (!ReferenceEquals(a, b)) Report(path, a, b);
            return;
        }
        var type = a.GetType();
        if (type != b.GetType()) { Report(path, type, b.GetType()); return; }
        if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal))
        {
            if (!a.Equals(b)) Report(path, a, b);
            return;
        }
        if (a is Delegate || type.IsPointer || a is MemberInfo) return;
        if (!type.IsValueType && !_seen.Add(a)) return;
        if (a is Array x)
        {
            var y = (Array)b;
            if (x.Length != y.Length) { Report(path + ".Length", x.Length, y.Length); return; }
            if (x is byte[] bytes && bytes.AsSpan().SequenceEqual((byte[])y)) return;
            if (x is uint[] words && words.AsSpan().SequenceEqual((uint[])y)) return;
            int i = 0, shown = 0;
            bool simple = type.GetElementType()!.IsPrimitive;
            IEnumerator ex = x.GetEnumerator(), ey = y.GetEnumerator();
            for (; ex.MoveNext() && ey.MoveNext(); i++)
            {
                if (!simple) Visit($"{path}[{i}]", ex.Current, ey.Current);
                else if (!ex.Current!.Equals(ey.Current) && shown++ < 4) Report($"{path}[{i:X}]", ex.Current, ey.Current);
            }
            return;
        }
        for (var t = type; t is not null && t != typeof(object); t = t.BaseType)
        {
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                string name = t.Name + "." + f.Name;
                if (Ignored.Contains(name) || (t == typeof(Cpu6502) && f.Name.StartsWith("_jit", StringComparison.Ordinal))) continue;
                Visit($"{path}.{f.Name}", f.GetValue(a), f.GetValue(b));
            }
        }
    }
}
