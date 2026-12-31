using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Tedd.Commodore.Emulator.Cpu;

namespace Tedd.Commodore.DevTools;

public sealed partial class DevToolsHost
{
    private void RegisterDebugTools()
    {
        Add("break_set",
            "Adds a breakpoint. kind 'exec' stops before the instruction at an address executes; 'read', 'write' and 'readwrite' are watchpoints that stop after the instruction that accessed the address (optionally only for one value); 'raster' stops at a raster line (and cycle). Breakpoints work on CPU addresses and ignore the banking.",
            Schema().Enum("kind", "Default exec.", new[] { "exec", "read", "write", "readwrite", "raster" })
                    .Address("address", "Address (first address of a range). Not for kind raster.")
                    .Address("end", "Last address of a range. Default: the address itself.")
                    .Int("value", "Watchpoint: stop only when this byte value is read or written.")
                    .Int("line", "Raster breakpoint: the raster line.")
                    .Int("cycle", "Raster breakpoint: the cycle within the line. Default: any (the start of the line).")
                    .Int("ignore", "Let this many hits pass first. Default 0.")
                    .Bool("temporary", "Remove it after it has stopped the machine once. Default false."),
            BreakSet);

        Add("break_list", "Lists the breakpoints with their hit counts.", Schema(), _ => ToolResult.FromText(BreakListText()));

        Add("break_clear",
            "Removes one breakpoint (id) or all of them, or switches one on or off.",
            Schema().Int("id", "Breakpoint id. Omit to remove all.")
                    .Bool("enabled", "Instead of removing: enable (true) or disable (false) the breakpoint."),
            BreakClear);

        Add("trace",
            "Instruction trace. 'start' records every executed instruction into a ring buffer (optionally only code in an address range); 'get' returns the newest instructions as assembly source: one instruction per line, and in the comment its address and bytes, the cycles it took (CPU cycles + cycles stolen by the VIC-II), each memory location it wrote as old -> new value, what it read, the registers after it and the raster position. 'stop' ends recording.",
            Schema().Enum("action", "Default get.", new[] { "start", "get", "stop", "clear", "status" })
                    .Int("capacity", "start: ring size in instructions. Default 65536.")
                    .Address("from", "start: record only instructions at or above this address.")
                    .Address("to", "start: record only instructions at or below this address.")
                    .Int("count", "get: how many of the newest instructions. Default 100, at most 5000 (more with 'path').")
                    .Int("skip", "get: skip this many of the newest instructions first (to page backwards).")
                    .Bool("raster", "get: include the raster position. Default true.")
                    .String("path", "get: write the lines to this file on the host instead of returning them."),
            Trace);

        Add("profile",
            "Cycle profile. 'start' begins counting, for every instruction address, how often it ran and how many CPU cycles and VIC-II stolen cycles it cost. 'report' lists the most expensive instructions and the totals (including the time spent in interrupt sequences), so you can see where the cycles of a frame go. Run the machine between start and report.",
            Schema().Enum("action", "Default report.", new[] { "start", "report", "stop" })
                    .Int("top", "report: number of instructions to list. Default 30.")
                    .Address("from", "report: only addresses from here.")
                    .Address("to", "report: only addresses up to here.")
                    .Enum("by", "report: 'instruction' (default) or 'routine' (cycles summed per symbol: an address counts for the nearest symbol below it within 1 KiB, else for its page).", new[] { "instruction", "routine" }),
            Profile);

        Add("io_trace",
            "Log of CPU writes to the I/O chips, cycle stamped: the trace of SID commands (chip=sid), of VIC-II or CIA register writes, or of any I/O address range. 'start' begins logging, 'get' returns the writes with frame, raster line and cycle, register name, old and new value, a reading of the value (waveform, gate, ADSR, colours) and the address of the instruction that wrote. format 'asm' gives them as LDA/STA source with the delay between writes as comments.",
            Schema().Enum("action", "Default get.", new[] { "start", "get", "stop", "clear", "status" })
                    .Enum("chip", "start: which registers. Default sid.", new[] { "sid", "vic", "cia1", "cia2", "color", "all" })
                    .Address("from", "start: first address of a custom range, instead of chip.")
                    .Address("to", "start: last address of a custom range.")
                    .Int("capacity", "start: ring size in writes. Default 65536.")
                    .Int("count", "get: how many of the newest writes. Default 200, at most 5000 (more with 'path').")
                    .Int("skip", "get: skip this many of the newest writes first.")
                    .Enum("format", "get: text (default), asm or csv.", new[] { "text", "asm", "csv" })
                    .String("path", "get: write to this file on the host instead of returning the lines."),
            IoTrace);
    }

    private ToolResult BreakSet(ToolArgs args)
    {
        string kindText = args.Str("kind", "exec")!;
        BreakKind kind = kindText switch
        {
            "exec" => BreakKind.Exec,
            "read" => BreakKind.Read,
            "write" => BreakKind.Write,
            "readwrite" => BreakKind.ReadWrite,
            "raster" => BreakKind.Raster,
            _ => throw new ToolException($"Unknown kind '{kindText}'"),
        };
        Breakpoint bp;
        if (kind == BreakKind.Raster)
        {
            int line = args.Has("line") ? args.RequiredInt("line") : args.RequiredInt("address");
            int lines = Machine.Vic.CurrentLinesPerFrame;
            if (line < 0 || line >= lines) throw new ToolException($"Raster line must be 0..{lines - 1}");
            int cycle = args.Int("cycle", -1);
            if (cycle >= Machine.Vic.CurrentCyclesPerLine) throw new ToolException($"Cycle must be 0..{Machine.Vic.CurrentCyclesPerLine - 1}");
            bp = new Breakpoint { Kind = kind, Address = line, EndAddress = line, Value = cycle, IgnoreCount = args.Int("ignore", 0), Temporary = args.Bool("temporary") };
        }
        else
        {
            int address = Address16(args, "address");
            int end = OptAddress16(args, "end") ?? address;
            if (end < address) throw new ToolException("'end' is below 'address'.");
            bp = new Breakpoint { Kind = kind, Address = address, EndAddress = end, Value = args.Int("value", -1), IgnoreCount = args.Int("ignore", 0), Temporary = args.Bool("temporary") };
        }
        Debugger.AddBreakpoint(bp);
        string note = Stopped ? "" : " The machine is running; 'wait_for_stop' waits for the hit.";
        return ToolResult.FromText($"Breakpoint {bp.Id} set: {Describe(bp)}.{note}");
    }

    private string Describe(Breakpoint b)
    {
        if (b.Kind == BreakKind.Raster)
            return $"raster line {b.Address}{(b.Value >= 0 ? $" cycle {b.Value}" : "")}";
        string range = b.EndAddress != b.Address ? $"{AddressText(b.Address)}-${b.EndAddress:X4}" : AddressText(b.Address);
        string value = b.Value >= 0 && b.Kind != BreakKind.Exec ? $" value ${b.Value:X2}" : "";
        return $"{b.Kind.ToString().ToLowerInvariant()} {range}{value}";
    }

    private string BreakListText()
    {
        if (Debugger.Breakpoints.Count == 0) return "No breakpoints.";
        var sb = new StringBuilder();
        foreach (var b in Debugger.Breakpoints)
        {
            sb.Append(b.Id).Append(": ").Append(Describe(b)).Append(", hits ").Append(b.Hits);
            if (!b.Enabled) sb.Append(", disabled");
            if (b.IgnoreCount > 0) sb.Append(", ignoring next ").Append(b.IgnoreCount);
            if (b.Temporary) sb.Append(", temporary");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private ToolResult BreakClear(ToolArgs args)
    {
        if (args.OptInt("id") is not { } id)
        {
            int n = Debugger.Breakpoints.Count;
            Debugger.ClearBreakpoints();
            return ToolResult.FromText($"{n} breakpoint(s) removed.");
        }
        if (args.OptBool("enabled") is { } enabled)
        {
            foreach (var b in Debugger.Breakpoints)
            {
                if (b.Id != id) continue;
                b.Enabled = enabled;
                Debugger.RefreshBreakpoints();
                return ToolResult.FromText($"Breakpoint {id} {(enabled ? "enabled" : "disabled")}.");
            }
            throw new ToolException($"No breakpoint {id}.");
        }
        if (!Debugger.RemoveBreakpoint(id)) throw new ToolException($"No breakpoint {id}.");
        return ToolResult.FromText($"Breakpoint {id} removed.");
    }

    private void AppendTrace(StringBuilder sb, int first, int count, bool raster)
    {
        Span<TraceAccess> accesses = stackalloc TraceAccess[MachineDebugger.MaxAccesses];
        Func<int, string?> symbol = SymbolAt;
        int end = Math.Min(first + count, Debugger.TraceCount);
        for (int i = Math.Max(0, first); i < end; i++)
        {
            ref readonly TraceEntry e = ref Debugger.GetTrace(i, accesses, out int n);
            string? label = e.Kind == CpuMonitor.Opcode ? SymbolAt(e.Pc) : null;
            if (label is not null) sb.Append(label).Append(":\n");
            sb.Append(AsmText.TraceLine(e, accesses[..n], symbol, raster)).Append('\n');
        }
    }

    private const string TraceLegend =
        "; instruction        ; addr  bytes     cycles(+ba = stolen by VIC-II) | W addr: old -> new | R addr = value | registers after | raster Line Cycle\n";

    private ToolResult Trace(ToolArgs args)
    {
        string action = args.Str("action", "get")!;
        switch (action)
        {
            case "start":
            {
                int from = OptAddress16(args, "from") ?? 0;
                int to = OptAddress16(args, "to") ?? 0xFFFF;
                Debugger.StartTrace(args.Int("capacity", 65536), from, to);
                return ToolResult.FromText($"Trace started: ring of {Debugger.TraceCapacity} instructions, code range ${Debugger.TraceFrom:X4}-${Debugger.TraceTo:X4}. " +
                                           "Run the machine, then call trace with action=get. Tracing slows the machine; stop it when you are done.");
            }
            case "stop":
                Debugger.StopTrace();
                return ToolResult.FromText("Trace stopped and discarded.");
            case "clear":
                Debugger.ClearTrace();
                return ToolResult.FromText("Trace emptied; recording continues.");
            case "status":
                return ToolResult.FromText(Debugger.TraceEnabled
                    ? $"Trace on: {Debugger.TraceCount} of {Debugger.TraceCapacity} instructions, code range ${Debugger.TraceFrom:X4}-${Debugger.TraceTo:X4}."
                    : "Trace off.");
            case "get":
            {
                if (!Debugger.TraceEnabled) throw new ToolException("The trace is off. Call trace with action=start, run the machine, then get.");
                string? path = args.Str("path");
                int limit = path is null ? 5000 : 4_000_000;
                int count = Math.Clamp(args.Int("count", 100), 1, limit);
                int skip = Math.Max(0, args.Int("skip", 0));
                int available = Debugger.TraceCount;
                int last = Math.Max(0, available - skip);
                int first = Math.Max(0, last - count);
                var sb = new StringBuilder((last - first) * 110 + 256);
                sb.Append("; trace: instructions ").Append(first + 1).Append("..").Append(last).Append(" of ").Append(available).Append(" recorded (oldest first)\n");
                sb.Append(TraceLegend);
                AppendTrace(sb, first, last - first, args.Bool("raster", true));
                if (path is not null)
                {
                    File.WriteAllText(path, sb.ToString());
                    return ToolResult.FromText($"{last - first} trace line(s) written to {Path.GetFullPath(path)}.");
                }
                return ToolResult.FromText(Truncate(sb, 400_000));
            }
            default:
                throw new ToolException($"Unknown action '{action}'");
        }
    }

    private ToolResult Profile(ToolArgs args)
    {
        string action = args.Str("action", "report")!;
        switch (action)
        {
            case "start":
                Debugger.StartProfile();
                return ToolResult.FromText("Profile started with all counters at zero. Run the machine (for example run frames=50), then call profile with action=report.");
            case "stop":
                Debugger.StopProfile();
                return ToolResult.FromText("Profile stopped and discarded.");
            case "report":
                break;
            default:
                throw new ToolException($"Unknown action '{action}'");
        }
        if (!Debugger.ProfileEnabled) throw new ToolException("The profile is off. Call profile with action=start, run the machine, then report.");
        int from = OptAddress16(args, "from") ?? 0;
        int to = OptAddress16(args, "to") ?? 0xFFFF;
        int top = Math.Clamp(args.Int("top", 30), 1, 1000);
        bool byRoutine = args.Str("by", "instruction") == "routine";

        long totalCpu = 0, totalStall = 0, totalHits = 0, rangeCpu = 0, rangeStall = 0;
        var rows = new List<(int Address, long Hits, long Cycles, long Stalls)>();
        for (int a = 0; a < 0x10000; a++)
        {
            var (hits, cycles, stalls) = Debugger.GetProfile(a);
            if (hits == 0) continue;
            totalCpu += cycles;
            totalStall += stalls;
            totalHits += hits;
            if (a < from || a > to) continue;
            rangeCpu += cycles;
            rangeStall += stalls;
            rows.Add((a, hits, cycles, stalls));
        }
        var (irqCount, irqCycles) = Debugger.ProfileInterruptEntries;
        long elapsed = Debugger.ProfileElapsedCycles;
        var sb = new StringBuilder();
        double frames = elapsed / (double)Machine.CurrentCyclesPerFrame;
        sb.Append(FormattableString.Invariant($"Profile over {Num(elapsed)} system cycles ({frames:0.##} frames): {Num(totalHits)} instructions, {Num(totalCpu)} CPU cycles, {Num(totalStall)} cycles stolen by the VIC-II, {Num(irqCount)} interrupt sequence(s) taking {Num(irqCycles)} cycles.\n"));
        if (from != 0 || to != 0xFFFF)
            sb.Append(FormattableString.Invariant($"Range ${from:X4}-${to:X4}: {Num(rangeCpu)} CPU cycles + {Num(rangeStall)} stolen = {Percent(rangeCpu + rangeStall, elapsed)} of the time.\n"));
        if (rows.Count == 0)
        {
            sb.Append("No instruction was executed in the range since the profile started.\n");
            return ToolResult.FromText(sb.ToString());
        }

        if (byRoutine)
        {
            var starts = new List<int>(_symbolNames.Keys);
            starts.Sort();
            var sums = new Dictionary<int, (long Hits, long Cycles, long Stalls)>();
            foreach (var row in rows)
            {
                int index = starts.BinarySearch(row.Address);
                if (index < 0) index = ~index - 1;
                // A symbol owns the code up to the next symbol, but not more than 1 KiB: code far above the last
                // symbol (the KERNAL, for a program at $C000) is listed by page instead.
                int key = index >= 0 && row.Address - starts[index] < 0x400 ? starts[index] : 0x10000 | (row.Address & 0xFF00);
                sums.TryGetValue(key, out var sum);
                sums[key] = (sum.Hits + row.Hits, sum.Cycles + row.Cycles, sum.Stalls + row.Stalls);
            }
            var list = new List<KeyValuePair<int, (long Hits, long Cycles, long Stalls)>>(sums);
            list.Sort((x, y) => (y.Value.Cycles + y.Value.Stalls).CompareTo(x.Value.Cycles + x.Value.Stalls));
            sb.Append("   cycles   stolen   share   instr.   routine (symbol, or page when no symbol lies below)\n");
            for (int i = 0; i < Math.Min(top, list.Count); i++)
            {
                var (key, v) = list[i];
                sb.Append($"{v.Cycles,9} {v.Stalls,8} {Percent(v.Cycles + v.Stalls, elapsed),7} {v.Hits,8}   ${key & 0xFFFF:X4} {(key >= 0x10000 ? "(page)" : SymbolAt(key))}\n");
            }
            return ToolResult.FromText(sb.ToString());
        }

        rows.Sort((x, y) => (y.Cycles + y.Stalls).CompareTo(x.Cycles + x.Stalls));
        sb.Append("   cycles   stolen   share     hits  avg   instruction\n");
        for (int i = 0; i < Math.Min(top, rows.Count); i++)
        {
            var row = rows[i];
            string avg = (row.Cycles / (double)row.Hits).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            string? symbol = SymbolAt(row.Address);
            sb.Append($"{row.Cycles,9} {row.Stalls,8} {Percent(row.Cycles + row.Stalls, elapsed),7} {row.Hits,8} {avg,4}   {AsmText.ListingLine(CpuReader, (ushort)row.Address, out _)}{(symbol is null ? "" : "  <" + symbol + ">")}\n");
        }
        if (rows.Count > top) sb.Append("... ").Append(rows.Count - top).Append(" more instruction addresses executed; raise 'top' or narrow from/to.\n");
        sb.Append("(avg = CPU cycles per execution; the disassembly shows the memory as it is now.)\n");
        return ToolResult.FromText(sb.ToString());
    }

    private static string Percent(long part, long whole) =>
        whole <= 0 ? "-" : (part * 100.0 / whole).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%";

    private ToolResult IoTrace(ToolArgs args)
    {
        string action = args.Str("action", "get")!;
        bool c128 = IsC128;
        switch (action)
        {
            case "start":
            {
                int from, to;
                if (args.Has("from"))
                {
                    from = Address16(args, "from");
                    to = OptAddress16(args, "to") ?? from;
                }
                else
                {
                    (from, to) = args.Str("chip", "sid")! switch
                    {
                        "sid" => (0xD400, c128 ? 0xD4FF : 0xD7FF),
                        "vic" => (0xD000, 0xD3FF),
                        "cia1" => (0xDC00, 0xDCFF),
                        "cia2" => (0xDD00, 0xDDFF),
                        "color" => (0xD800, 0xDBFF),
                        "all" => (0xD000, 0xDFFF),
                        var other => throw new ToolException($"Unknown chip '{other}'"),
                    };
                }
                if (to < from) throw new ToolException("'to' is below 'from'.");
                Debugger.StartIoLog(from, to, args.Int("capacity", 65536));
                return ToolResult.FromText($"I/O write log started for ${from:X4}-${to:X4}. Run the machine, then call io_trace with action=get.");
            }
            case "stop":
                Debugger.StopIoLog();
                return ToolResult.FromText("I/O write log stopped and discarded.");
            case "clear":
                Debugger.ClearIoLog();
                return ToolResult.FromText("I/O write log emptied; logging continues.");
            case "status":
                return ToolResult.FromText(Debugger.IoLogEnabled
                    ? $"I/O write log on: ${Debugger.IoLogFrom:X4}-${Debugger.IoLogTo:X4}, {Debugger.IoLogCount} write(s) held, {Debugger.IoLogTotal} seen."
                    : "I/O write log off.");
            case "get":
                break;
            default:
                throw new ToolException($"Unknown action '{action}'");
        }
        if (!Debugger.IoLogEnabled) throw new ToolException("The I/O write log is off. Call io_trace with action=start (chip=sid for SID commands), run the machine, then get.");
        string? path = args.Str("path");
        int count = Math.Clamp(args.Int("count", 200), 1, path is null ? 5000 : 4_000_000);
        int skip = Math.Max(0, args.Int("skip", 0));
        int available = Debugger.IoLogCount;
        int last = Math.Max(0, available - skip);
        int first = Math.Max(0, last - count);
        string format = args.Str("format", "text")!;
        var sb = new StringBuilder((last - first) * 90 + 256);
        string head = $"I/O writes {first + 1}..{last} of {available} held ({Debugger.IoLogTotal} seen since start), ${Debugger.IoLogFrom:X4}-${Debugger.IoLogTo:X4}, oldest first";
        switch (format)
        {
            case "csv":
                sb.Append("cycle,frame,line,line_cycle,address,value,before,pc,register\n");
                break;
            case "asm":
                sb.Append("; ").Append(head).Append('\n');
                break;
            default:
                sb.Append(head).Append('\n');
                sb.Append("       cycle  frame line cy  addr  = val (was)  register / meaning / writer\n");
                break;
        }
        long previous = -1;
        for (int i = first; i < last; i++)
        {
            var e = Debugger.GetIoEvent(i);
            string name = ChipInfo.IoName(e.Address, c128);
            string meaning = ChipInfo.Describe(e.Address, e.Value, c128);
            switch (format)
            {
                case "csv":
                    sb.Append(e.Cycle).Append(',').Append(e.Frame).Append(',').Append(e.RasterLine).Append(',').Append(e.RasterCycle).Append(",$").Append(e.Address.ToString("X4"))
                      .Append(",$").Append(e.Value.ToString("X2")).Append(",$").Append(e.Before.ToString("X2")).Append(",$").Append(e.Pc.ToString("X4")).Append(',').Append(name).Append('\n');
                    break;
                case "asm":
                    if (previous >= 0 && e.Cycle != previous)
                        sb.Append("        ; +").Append(e.Cycle - previous).Append(" cycles (frame ").Append(e.Frame).Append(", line ").Append(e.RasterLine).Append(")\n");
                    else if (previous < 0)
                        sb.Append("        ; cycle ").Append(e.Cycle).Append(" (frame ").Append(e.Frame).Append(", line ").Append(e.RasterLine).Append(")\n");
                    sb.Append("        LDA #$").Append(e.Value.ToString("X2")).Append('\n');
                    sb.Append("        STA $").Append(e.Address.ToString("X4")).Append("       ; ").Append(name).Append(meaning.Length > 0 ? ": " + meaning : "")
                      .Append(", was $").Append(e.Before.ToString("X2")).Append(", written by $").Append(e.Pc.ToString("X4")).Append('\n');
                    break;
                default:
                    sb.Append($"{e.Cycle,12} {e.Frame,6} {e.RasterLine,4} {e.RasterCycle,2}  ${e.Address:X4} = ${e.Value:X2} (${e.Before:X2})  {name}");
                    if (meaning.Length > 0) sb.Append(": ").Append(meaning);
                    sb.Append("  [pc $").Append(e.Pc.ToString("X4"));
                    string? symbol = SymbolAt(e.Pc);
                    if (symbol is not null) sb.Append(' ').Append(symbol);
                    sb.Append("]\n");
                    break;
            }
            previous = e.Cycle;
        }
        if (path is not null)
        {
            File.WriteAllText(path, sb.ToString());
            return ToolResult.FromText($"{last - first} write(s) written to {Path.GetFullPath(path)}.");
        }
        return ToolResult.FromText(Truncate(sb, 400_000));
    }
}
