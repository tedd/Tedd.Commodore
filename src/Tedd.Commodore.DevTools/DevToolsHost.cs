using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Tedd.Commodore.Emulator.C128;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.Machines;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.DevTools;

/// <summary>
/// The development tools of one emulated machine, as a set of named tools an agent (or a program) can call:
/// run control, breakpoints, memory and register access, assembly injection, the instruction trace, the cycle
/// profile, the SID/VIC/CIA write log, screenshots, sprites, character sets and input.
/// <para>
/// Two ways to host it. Without a runner the machine is <em>headless</em>: it stands still and advances only when
/// a tool runs it, which makes every result reproducible. With an <see cref="EmulatorRunner"/> the tools work on a
/// machine that a front-end is running live; they then execute between its frames.
/// </para>
/// </summary>
public sealed partial class DevToolsHost : IDisposable
{
    private readonly Dictionary<string, ToolDefinition> _tools = new(StringComparer.Ordinal);
    private readonly List<ToolDefinition> _toolList = new();
    private readonly object _gate = new();
    private readonly Func<bool> _freeFrame;

    /// <summary>Creates the tools for a session. <paramref name="runner"/> is the thread that runs it live, or null for a headless machine.</summary>
    public DevToolsHost(EmulatorSession session, EmulatorRunner? runner = null)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Runner = runner;
        Debugger = new MachineDebugger(session.Machine);
        _freeFrame = Debugger.RunFreeFrame;
        RegisterRunTools();
        RegisterMemoryTools();
        RegisterDebugTools();
        RegisterVideoTools();
        RegisterStateTools();
        RegisterMediaTools();
        RegisterCoprocessorTools();
    }

    /// <summary>The session the tools work on.</summary>
    public EmulatorSession Session { get; }

    /// <summary>The thread that runs the session live, or null for a headless machine.</summary>
    public EmulatorRunner? Runner { get; }

    /// <summary>The debugger engine behind the tools.</summary>
    public MachineDebugger Debugger { get; }

    /// <summary>The machine.</summary>
    public CommodoreMachine Machine => Session.Machine;

    /// <summary>True when no front-end runs the machine: it advances only through the run and step tools.</summary>
    public bool Headless => Runner is null;

    /// <summary>True while the machine stands still (always, for a headless machine).</summary>
    public bool Stopped => Runner is null || Runner.Paused || Session.Paused;

    /// <summary>The tools, in the order they are listed to an agent.</summary>
    public IReadOnlyList<ToolDefinition> Tools => _toolList;

    private C128? C128 => Session.C128;
    private Cpu6502 Cpu => Machine.Cpu;
    private bool IsC128 => Machine is C128;

    /// <inheritdoc />
    public void Dispose()
    {
        Exclusive(() =>
        {
            if (ReferenceEquals(Session.FrameStep, _freeFrame)) Session.FrameStep = null;
            Debugger.Dispose();
        });
    }

    private void Add(string name, string description, SchemaBuilder schema, Func<ToolArgs, ToolResult> handler, bool exclusive = true)
    {
        var tool = new ToolDefinition(name, description, schema.Build(), handler, exclusive);
        _tools.Add(name, tool);
        _toolList.Add(tool);
    }

    private static SchemaBuilder Schema() => new();

    /// <summary>Calls a tool with its arguments as JSON text ("{}" or empty for none).</summary>
    public ToolResult Call(string name, string argumentsJson = "{}")
    {
        JsonElement element;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            element = doc.RootElement.Clone();
        }
        catch (JsonException e)
        {
            return ToolResult.Error($"Arguments are not valid JSON: {e.Message}");
        }
        return Call(name, element);
    }

    /// <summary>Calls a tool. Failures the caller can act on come back as an error result, not as an exception.</summary>
    public ToolResult Call(string name, JsonElement arguments)
    {
        if (!_tools.TryGetValue(name, out var tool))
            return ToolResult.Error($"Unknown tool '{name}'. Call tools/list for the tools that exist.");
        var args = new ToolArgs(arguments, ResolveSymbol);
        try
        {
            if (!tool.Exclusive)
                return tool.Handler(args);
            ToolResult result = null!;
            Exclusive(() =>
            {
                result = tool.Handler(args);
                SyncFrameControl();
            });
            return result;
        }
        catch (ToolException e)
        {
            return ToolResult.Error(e.Message);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or NotSupportedException
                                      or System.IO.IOException or UnauthorizedAccessException or OverflowException or KeyNotFoundException)
        {
            return ToolResult.Error($"{e.GetType().Name}: {e.Message}");
        }
    }

    // Runs with exclusive access to the machine: between the frames of a live machine, or under the host's own
    // lock for a headless one (several MCP clients may call at once).
    private void Exclusive(Action action)
    {
        if (Runner is { } runner)
            runner.Invoke(action);
        else
            lock (_gate) action();
    }

    // A live machine has to run its frames through the debugger while breakpoints, the trace or the profile are on.
    private void SyncFrameControl()
    {
        if (Runner is null) return;
        bool need = Debugger.NeedsFrameControl;
        if (need && !ReferenceEquals(Session.FrameStep, _freeFrame)) Session.FrameStep = _freeFrame;
        else if (!need && ReferenceEquals(Session.FrameStep, _freeFrame)) Session.FrameStep = null;
    }

    private void Present()
    {
        if (Runner is not null) Session.Video.PresentFrame(Session.CurrentFrame);
    }

    #region Symbols

    private readonly Dictionary<string, int> _symbols = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> _symbolNames = new();

    /// <summary>Defines a symbol that tools accept in place of an address and show next to addresses.</summary>
    public void DefineSymbol(string name, int address)
    {
        _symbols[name] = address;
        _symbolNames[address] = name;
    }

    private int? ResolveSymbol(string name)
    {
        if (_symbols.TryGetValue(name, out int address)) return address;
        return name.ToLowerInvariant() switch
        {
            "pc" => Cpu.PC,
            "sp" => 0x100 | Cpu.S,
            _ => null,
        };
    }

    private string? SymbolAt(int address) => _symbolNames.TryGetValue(address, out var name) ? name : null;

    private string AddressText(int address)
    {
        string? name = SymbolAt(address);
        return name is null ? $"${address:X4}" : $"${address:X4} ({name})";
    }

    #endregion

    #region Shared helpers

    private Func<ushort, byte> CpuReader => Machine.PeekMemory;

    private static int Address16(ToolArgs args, string name)
    {
        int value = args.RequiredInt(name);
        if (value is < 0 or > 0xFFFF) throw new ToolException($"'{name}' must be within $0000-$FFFF (got {value})");
        return value;
    }

    private static int? OptAddress16(ToolArgs args, string name)
    {
        if (!args.Has(name)) return null;
        return Address16(args, name);
    }

    private static byte Byte(ToolArgs args, string name)
    {
        int value = args.RequiredInt(name);
        if (value is < -128 or > 255) throw new ToolException($"'{name}' must be a byte (got {value})");
        return (byte)value;
    }

    private void RequireStopped(string what)
    {
        if (!Stopped)
            throw new ToolException($"The machine is running. Call 'pause' first: {what} needs a machine that stands still.");
    }

    // Stops a live machine so that a tool can drive it. A headless machine always stands still.
    private void TakeControl()
    {
        if (Runner is null) return;
        Session.Paused = true;
    }

    private const string NoBoundaryMessage =
        "The CPU did not reach an instruction boundary at the start of a system cycle. This can happen while the CPU runs faster than the system clock (C128 2 MHz mode, a custom frequency) in a loop whose boundaries all fall inside system cycles. Run to another place (run until_pc) or switch the fast mode off.";

    private void RequireNoZ80(string what)
    {
        if (Debugger.Z80Active)
            throw new ToolException($"The Z80 of the C128 is running (CP/M or the boot sequence); {what} works on the 8502 only.");
    }

    private string RasterText()
    {
        var vic = Machine.Vic;
        return $"line {vic.RasterLine} cycle {vic.RasterCycle}";
    }

    private string CpuLine()
    {
        var cpu = Cpu;
        if (Debugger.Z80Active)
        {
            var z = C128!.Z80;
            return $"Z80 PC=${z.PC:X4} SP=${z.SP:X4} AF=${z.AF:X4} BC=${z.BC:X4} DE=${z.DE:X4} HL=${z.HL:X4} IX=${z.IX:X4} IY=${z.IY:X4}";
        }
        string regs = AsmText.Registers(cpu.A, cpu.X, cpu.Y, cpu.S, cpu.P);
        if (cpu.Jammed)
            return $"PC=${cpu.PC:X4} {regs}  CPU JAMMED (opcode ${cpu.CurrentOpcode:X2})";
        if (!cpu.AtInstructionBoundary)
            return $"PC=${cpu.PC:X4} {regs}  (inside an instruction, opcode ${cpu.CurrentOpcode:X2})";
        string next = cpu.InterruptPending
            ? (cpu.NmiPending ? "<NMI sequence>" : "<IRQ sequence>")
            : AsmText.ListingLine(CpuReader, cpu.PC, out _);
        string? symbol = SymbolAt(cpu.PC);
        return $"PC=${cpu.PC:X4} {regs}  next: {next}{(symbol is null ? "" : "  <" + symbol + ">")}";
    }

    private string MemoryConfigText()
    {
        if (Machine is C64 c64)
        {
            int pla = c64.Memory.PlaLines;
            return $"$01 lines LORAM={pla & 1} HIRAM={(pla >> 1) & 1} CHAREN={(pla >> 2) & 1} (DDR ${c64.Memory.PortDdr:X2} data ${c64.Memory.PortData:X2}), VIC bank {c64.VicBank} (${c64.VicBank << 14:X4})";
        }
        var c128 = C128!;
        var mmu = c128.Mmu;
        return $"MMU CR=${mmu.Cr:X2} (RAM bank {mmu.RamBank}, I/O {(mmu.IoEnabled ? "on" : "off")}, low ROM {(mmu.BasicLowRom ? "BASIC" : "RAM")}, mid {mmu.MidRomSelect}, high {mmu.HighRomSelect}) " +
               $"MCR=${mmu.Mcr:X2} RCR=${mmu.Rcr:X2} mode {(c128.C64Mode ? "C64" : "C128")}, {(c128.Vic.FastMode ? "2 MHz" : "1 MHz")}, VIC bank {c128.VicBank} in RAM bank {mmu.VicRamBank}";
    }

    private static string Num(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string Truncate(StringBuilder sb, int maxChars = 200_000)
    {
        if (sb.Length <= maxChars) return sb.ToString();
        return sb.ToString(0, maxChars) + $"\n... output cut at {maxChars} characters; ask for less, or use the 'path' argument to write it to a file.";
    }

    #endregion
}
