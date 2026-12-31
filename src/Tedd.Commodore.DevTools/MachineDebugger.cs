using System;
using System.Collections.Generic;
using Tedd.Commodore.Emulator.C128;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.Machines;

namespace Tedd.Commodore.DevTools;

/// <summary>Why <see cref="MachineDebugger.Run"/> returned.</summary>
public enum StopReason
{
    /// <summary>Nothing has stopped the machine yet.</summary>
    None,
    /// <summary>The requested number of frames was completed.</summary>
    Frames,
    /// <summary>The requested number of system cycles was executed.</summary>
    Cycles,
    /// <summary>The requested number of instructions was executed.</summary>
    Instructions,
    /// <summary>The program counter reached the requested address.</summary>
    UntilPc,
    /// <summary>The raster beam reached the requested position.</summary>
    UntilRaster,
    /// <summary>An execution breakpoint, watchpoint or raster breakpoint triggered.</summary>
    Breakpoint,
    /// <summary>The safety limit on system cycles ran out before anything else happened.</summary>
    MaxCycles,
    /// <summary>The CPU executed a JAM/KIL opcode and is halted until reset.</summary>
    Jammed,
    /// <summary>A pause was requested.</summary>
    Paused,
}

/// <summary>What a breakpoint watches.</summary>
public enum BreakKind
{
    /// <summary>Stops before the instruction at the address executes.</summary>
    Exec,
    /// <summary>Stops after the instruction that read the address.</summary>
    Read,
    /// <summary>Stops after the instruction that wrote the address.</summary>
    Write,
    /// <summary>Stops after the instruction that read or wrote the address.</summary>
    ReadWrite,
    /// <summary>Stops after the system cycle at a raster line (and optionally a cycle within it).</summary>
    Raster,
}

/// <summary>One breakpoint or watchpoint of a <see cref="MachineDebugger"/>.</summary>
public sealed class Breakpoint
{
    /// <summary>Identifier handed out by <see cref="MachineDebugger.AddBreakpoint"/>.</summary>
    public int Id { get; internal set; }
    /// <summary>What it watches.</summary>
    public BreakKind Kind { get; init; }
    /// <summary>First address (the raster line for <see cref="BreakKind.Raster"/>).</summary>
    public int Address { get; init; }
    /// <summary>Last address, inclusive (equal to <see cref="Address"/> for a single address).</summary>
    public int EndAddress { get; init; }
    /// <summary>For a watchpoint: only this value triggers it (-1 = any). For a raster breakpoint: the cycle in the line (-1 = any).</summary>
    public int Value { get; init; } = -1;
    /// <summary>Number of hits to let pass before it stops the machine.</summary>
    public int IgnoreCount { get; set; }
    /// <summary>Removed after it has stopped the machine once.</summary>
    public bool Temporary { get; init; }
    /// <summary>False keeps it in the list without triggering.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>How often it has triggered (ignored hits included).</summary>
    public long Hits { get; internal set; }
    internal bool Armed = true;
}

/// <summary>What <see cref="MachineDebugger.Run"/> is asked to do. Every limit that is zero or negative is off.</summary>
public struct RunRequest
{
    /// <summary>Stop after this many completed frames.</summary>
    public int Frames;
    /// <summary>Stop after this many system cycles.</summary>
    public long Cycles;
    /// <summary>Stop after this many instructions (an interrupt sequence counts as one).</summary>
    public long Instructions;
    /// <summary>Stop before the instruction at this address executes (-1 = off).</summary>
    public int UntilPc;
    /// <summary>With <see cref="UntilPc"/>: only when the stack pointer has this value (-1 = any).</summary>
    public int UntilSp;
    /// <summary>Stop when an instruction boundary is reached with the stack pointer at least this far above <see cref="UntilSp"/> (step out); 0 = off.</summary>
    public int UntilSpAbove;
    /// <summary>Stop after the system cycle at this raster line (-1 = off).</summary>
    public int UntilLine;
    /// <summary>With <see cref="UntilLine"/>: the cycle within the line (-1 = the first cycle of the line).</summary>
    public int UntilLineCycle;
    /// <summary>Safety limit in system cycles (0 = <see cref="MachineDebugger.DefaultMaxCycles"/>).</summary>
    public long MaxCycles;

    /// <summary>A request with every limit off.</summary>
    public static RunRequest Create() => new() { UntilPc = -1, UntilSp = -1, UntilLine = -1, UntilLineCycle = -1 };
}

/// <summary>What a <see cref="MachineDebugger.Run"/> call did.</summary>
public readonly record struct RunResult(StopReason Reason, string Description, long Cycles, long Instructions, int Frames, long CpuCycles, long StallCycles, long Interrupts);

/// <summary>One executed instruction (or interrupt sequence) in the trace ring of a <see cref="MachineDebugger"/>.</summary>
public struct TraceEntry
{
    /// <summary>System cycle counter when the instruction started.</summary>
    public long Cycle;
    /// <summary>Frame counter when the instruction started.</summary>
    public long Frame;
    /// <summary>Address of the opcode (for an interrupt sequence: the address execution returns to).</summary>
    public ushort Pc;
    /// <summary><see cref="CpuMonitor.Opcode"/>, <see cref="CpuMonitor.IrqEntry"/> or <see cref="CpuMonitor.NmiEntry"/>.</summary>
    public byte Kind;
    /// <summary>The opcode and its two following bytes as they were when the instruction started.</summary>
    public byte Op, B1, B2;
    /// <summary>Registers before the instruction.</summary>
    public byte A, X, Y, S, P;
    /// <summary>Registers after the instruction.</summary>
    public byte A2, X2, Y2, S2, P2;
    /// <summary>Program counter after the instruction.</summary>
    public ushort NextPc;
    /// <summary>Raster position when the instruction started.</summary>
    public ushort RasterLine;
    /// <summary>Raster cycle when the instruction started.</summary>
    public byte RasterCycle;
    /// <summary>The memory configuration: the 6510/8502 port levels ($01), and on a C128 the MMU configuration register in <see cref="Map2"/>.</summary>
    public byte Map;
    /// <summary>The C128's MMU configuration register ($FF00).</summary>
    public byte Map2;
    /// <summary>Bus cycles the CPU spent on the instruction.</summary>
    public byte CpuCycles;
    /// <summary>Cycles the CPU was halted by the VIC-II (BA low: bad lines, sprite DMA) during the instruction.</summary>
    public ushort StallCycles;
    /// <summary>Number of recorded bus accesses (at most <see cref="MachineDebugger.MaxAccesses"/>).</summary>
    public byte AccessCount;
    /// <summary>False while the instruction is still executing.</summary>
    public bool Complete;
}

/// <summary>One bus access of a traced instruction.</summary>
public readonly record struct TraceAccess(ushort Address, byte Value, byte Before, bool IsWrite);

/// <summary>One CPU write into the I/O area, from the I/O log of a <see cref="MachineDebugger"/>.</summary>
public readonly record struct IoEvent(long Cycle, long Frame, ushort RasterLine, byte RasterCycle, ushort Address, byte Value, byte Before, ushort Pc);

/// <summary>
/// Debugger engine for a <see cref="CommodoreMachine"/>: runs it with breakpoints, watchpoints, raster conditions
/// and cycle limits, and records an instruction trace, a per-address cycle profile and a log of I/O register
/// writes. Everything is measured on the cycle-exact machine, so the cycle counts are the ones a real machine
/// takes, including page-crossing penalties and the cycles the VIC-II steals.
/// <para>
/// Not thread safe: every member must be called with exclusive access to the machine (the emulation thread, or
/// inside <c>EmulatorRunner.Invoke</c>).
/// </para>
/// </summary>
public sealed class MachineDebugger : IDisposable
{
    /// <summary>Bus accesses kept per traced instruction (the longest sequences have seven cycles).</summary>
    public const int MaxAccesses = 8;
    /// <summary>System cycles a <see cref="Run"/> executes at most when the request names no limit of its own.</summary>
    public const long DefaultMaxCycles = 50_000_000;

    private const byte FlagExec = 1, FlagRead = 2, FlagWrite = 4;

    private readonly Monitor _monitor;
    private readonly Guard _guard;
    private readonly Cpu6502 _cpu;
    private readonly C128? _c128;
    private readonly C64Memory? _c64Memory;
    private readonly byte[] _flags = new byte[65536];
    private readonly List<Breakpoint> _breakpoints = new();
    private int _nextId = 1;
    private int _rasterBreakpoints;
    private bool _attached;
    private bool _ioHooked;

    // Run state
    private RunRequest _request = RunRequest.Create();
    private long _cycleEnd = long.MaxValue;
    private long _maxEnd = long.MaxValue;
    private long _instructionsLeft;
    private bool _skipBoundary;
    private long _boundaryStamp = -1;
    private bool _boundaryChecked;
    private bool _untilRasterArmed;
    private string? _pending;
    private bool _pendingImmediate;
    private StopReason _pendingReason = StopReason.Breakpoint;
    private int _pendingWriteId = -1;
    private ushort _pendingWriteAddress;
    private byte _pendingWriteWas;
    private bool _pauseRequested;
    private StopReason _reason;
    private string _description = "";

    // Counters
    private long _instructions, _interrupts;
    private ushort _currentPc;

    // Trace
    private TraceEntry[]? _trace;
    private ulong[]? _traceAccess;
    private int _traceHead, _traceCount;
    private long _traceTotal;
    private int _open = -1;
    private TraceEntry _scratch;
    private readonly ulong[] _scratchAccess = new ulong[MaxAccesses];
    private bool _scratchOpen;
    private long _openCpu, _openStall;
    private bool _haveStart;
    private long _startCycle, _startCpu, _startStall;

    // Profile
    private long[]? _profileHits, _profileCycles, _profileStalls;
    private long _profileIrqCycles, _profileIrqCount, _profileStart;

    // I/O log
    private IoEvent[]? _io;
    private int _ioHead, _ioCount;
    private long _ioTotal;

    /// <summary>Creates a debugger for <paramref name="machine"/>. Nothing is hooked until a feature needs it.</summary>
    public MachineDebugger(CommodoreMachine machine)
    {
        Machine = machine ?? throw new ArgumentNullException(nameof(machine));
        _cpu = machine.Cpu;
        _c128 = machine as C128;
        _c64Memory = (machine as C64)?.Memory;
        _monitor = new Monitor(this);
        _guard = new Guard(this);
    }

    /// <summary>The machine being debugged.</summary>
    public CommodoreMachine Machine { get; }

    /// <summary>Why the machine last stopped.</summary>
    public StopReason LastStopReason => _reason;

    /// <summary>A sentence describing the last stop ("breakpoint 2: write $D020 = $01 at $C005").</summary>
    public string LastStopDescription => _description;

    /// <summary>True while the Z80 of a C128 owns the bus; the 6502 tools (trace, exec breakpoints) do not see it.</summary>
    public bool Z80Active => _c128 is { Z80Active: true };

    /// <summary>True when the next cycle starts a new 6502 instruction (registers can be changed safely).</summary>
    public bool AtInstructionBoundary => _cpu.AtInstructionBoundary && !Z80Active;

    /// <summary>Instructions executed while the monitor was attached.</summary>
    public long InstructionCount => _instructions;

    /// <summary>
    /// True when a feature that has to watch the machine while it runs by itself is on (breakpoints, the trace,
    /// the profile or the I/O log). A host that lets the machine run freely then has to run its frames through
    /// <see cref="RunFreeFrame"/> instead of <c>Machine.RunFrame()</c>.
    /// </summary>
    public bool NeedsFrameControl => _breakpoints.Count > 0 || TraceEnabled || ProfileEnabled;

    /// <inheritdoc />
    public void Dispose()
    {
        if (ReferenceEquals(_cpu.Monitor, _monitor)) _cpu.Monitor = null;
        if (_ioHooked) Machine.IoWriteObserver = null;
        _attached = false;
        _ioHooked = false;
    }

    private void UpdateHooks(bool running = false)
    {
        bool need = running || _breakpoints.Count > 0 || TraceEnabled || ProfileEnabled || IoLogEnabled;
        if (need && !_attached)
        {
            _cpu.Monitor = _monitor;
            _attached = true;
        }
        else if (!need && _attached)
        {
            _cpu.Monitor = null;
            _attached = false;
            _open = -1;
            _scratchOpen = false;
            _haveStart = false;
        }
        if (IoLogEnabled != _ioHooked)
        {
            Machine.IoWriteObserver = IoLogEnabled ? OnIoWrite : null;
            _ioHooked = IoLogEnabled;
        }
    }

    #region Breakpoints

    /// <summary>The breakpoints, in the order they were added.</summary>
    public IReadOnlyList<Breakpoint> Breakpoints => _breakpoints;

    /// <summary>Adds a breakpoint and returns it with its <see cref="Breakpoint.Id"/> set.</summary>
    public Breakpoint AddBreakpoint(Breakpoint breakpoint)
    {
        if (breakpoint is null) throw new ArgumentNullException(nameof(breakpoint));
        if (breakpoint.Kind == BreakKind.Raster)
        {
            if (breakpoint.Address < 0 || breakpoint.Address >= Machine.Vic.CurrentLinesPerFrame)
                throw new ArgumentOutOfRangeException(nameof(breakpoint), $"Raster line must be 0..{Machine.Vic.CurrentLinesPerFrame - 1}");
        }
        else if (breakpoint.Address is < 0 or > 0xFFFF || breakpoint.EndAddress < breakpoint.Address || breakpoint.EndAddress > 0xFFFF)
        {
            throw new ArgumentOutOfRangeException(nameof(breakpoint), "Address range must lie within $0000-$FFFF");
        }
        breakpoint.Id = _nextId++;
        _breakpoints.Add(breakpoint);
        RebuildFlags();
        UpdateHooks();
        return breakpoint;
    }

    /// <summary>Removes the breakpoint with the given id. Returns false when there is none.</summary>
    public bool RemoveBreakpoint(int id)
    {
        int n = _breakpoints.RemoveAll(b => b.Id == id);
        RebuildFlags();
        UpdateHooks();
        return n > 0;
    }

    /// <summary>Removes every breakpoint.</summary>
    public void ClearBreakpoints()
    {
        _breakpoints.Clear();
        RebuildFlags();
        UpdateHooks();
    }

    private void RebuildFlags()
    {
        Array.Clear(_flags);
        _rasterBreakpoints = 0;
        foreach (var b in _breakpoints)
        {
            if (!b.Enabled) continue;
            if (b.Kind == BreakKind.Raster)
            {
                _rasterBreakpoints++;
                continue;
            }
            byte f = b.Kind switch
            {
                BreakKind.Exec => FlagExec,
                BreakKind.Read => FlagRead,
                BreakKind.Write => FlagWrite,
                _ => FlagRead | FlagWrite,
            };
            for (int a = b.Address; a <= b.EndAddress; a++)
                _flags[a] |= f;
        }
    }

    /// <summary>Call after changing <see cref="Breakpoint.Enabled"/>.</summary>
    public void RefreshBreakpoints() => RebuildFlags();

    private Breakpoint? Match(int address, byte flag, int value)
    {
        Breakpoint? hit = null;
        for (int i = 0; i < _breakpoints.Count; i++)
        {
            var b = _breakpoints[i];
            if (!b.Enabled || b.Kind == BreakKind.Raster || address < b.Address || address > b.EndAddress) continue;
            bool kind = flag switch
            {
                FlagExec => b.Kind == BreakKind.Exec,
                FlagRead => b.Kind is BreakKind.Read or BreakKind.ReadWrite,
                _ => b.Kind is BreakKind.Write or BreakKind.ReadWrite,
            };
            if (!kind) continue;
            if (flag != FlagExec && b.Value >= 0 && b.Value != value) continue;
            b.Hits++;
            if (b.IgnoreCount > 0)
            {
                b.IgnoreCount--;
                continue;
            }
            hit ??= b;
        }
        return hit;
    }

    private void Retire(Breakpoint b)
    {
        if (!b.Temporary) return;
        _breakpoints.Remove(b);
        RebuildFlags();
    }

    #endregion

    #region Running

    /// <summary>
    /// Runs the machine until one of the limits of <paramref name="request"/> is reached or a breakpoint triggers.
    /// <paramref name="frameCompleted"/> is called at the end of every completed frame (to present it).
    /// A breakpoint at the address the machine is standing on does not trigger again immediately.
    /// </summary>
    public RunResult Run(in RunRequest request, Action? frameCompleted = null)
    {
        _request = request;
        long startCycles = Machine.Cycles, startInstructions = _instructions, startInterrupts = _interrupts;
        long startCpu = _cpu.Cycles, startStall = _cpu.StallCycles;
        _cycleEnd = request.Cycles > 0 ? startCycles + request.Cycles : long.MaxValue;
        _maxEnd = startCycles + (request.MaxCycles > 0 ? request.MaxCycles : DefaultMaxCycles);
        _instructionsLeft = request.Instructions > 0 ? request.Instructions : 0;
        BeginRun();
        UpdateHooks(running: true);

        int frames = 0;
        while (true)
        {
            if (!Machine.RunFrame(_guard))
                break;
            frames++;
            frameCompleted?.Invoke();
            if (request.Frames > 0 && frames >= request.Frames)
            {
                Stop(StopReason.Frames, $"{frames} frame{(frames == 1 ? "" : "s")} completed");
                break;
            }
        }

        EndRun();
        _request = RunRequest.Create();
        UpdateHooks();
        return new RunResult(_reason, _description, Machine.Cycles - startCycles, _instructions - startInstructions, frames,
            _cpu.Cycles - startCpu, _cpu.StallCycles - startStall, _interrupts - startInterrupts);
    }

    /// <summary>Call once before a series of <see cref="RunFreeFrame"/> calls: the breakpoint under the program counter is skipped once.</summary>
    public void BeginFreeRun()
    {
        _cycleEnd = _maxEnd = long.MaxValue;
        _instructionsLeft = 0;
        _request = RunRequest.Create();
        BeginRun();
        UpdateHooks();
    }

    /// <summary>
    /// Runs to the end of the current frame with breakpoints, the trace and the profile active, for a host that lets
    /// the machine run by itself. Returns false when a breakpoint (or <see cref="RequestPause"/>) stopped it.
    /// </summary>
    public bool RunFreeFrame()
    {
        if (Machine.RunFrame(_guard))
            return true;
        EndRun();
        return false;
    }

    /// <summary>
    /// Finishes the instruction in progress so that registers can be changed. Does nothing at a boundary, while the
    /// Z80 runs or when the CPU is jammed.
    /// </summary>
    public void StepToBoundary()
    {
        if (AtInstructionBoundary || Z80Active || _cpu.Jammed) return;
        // Cycle by cycle: with more than one CPU cycle per system cycle (C128 2 MHz mode) a boundary can fall inside
        // a system cycle, where the machine cannot stop; go on to one that does not.
        var request = RunRequest.Create();
        request.Cycles = 1;
        for (int i = 0; i < 20_000 && !AtInstructionBoundary && !_cpu.Jammed && !Z80Active; i++)
            Run(request);
    }

    /// <summary>Makes a running <see cref="RunFreeFrame"/> or <see cref="Run"/> stop at the next instruction boundary.</summary>
    public void RequestPause() => _pauseRequested = true;

    private void BeginRun()
    {
        _reason = StopReason.None;
        _description = "";
        _pending = null;
        _pendingImmediate = false;
        _pendingReason = StopReason.Breakpoint;
        _pendingWriteId = -1;
        _pauseRequested = false;
        _skipBoundary = AtInstructionBoundary;
        _boundaryStamp = -1;
        _boundaryChecked = false;
        _untilRasterArmed = false;
        foreach (var b in _breakpoints)
            if (b.Kind == BreakKind.Raster) b.Armed = !RasterMatches(b.Address, b.Value);
    }

    private void EndRun()
    {
        if (AtInstructionBoundary) CloseOpen(atBoundary: true);
    }

    private void Stop(StopReason reason, string description)
    {
        _reason = reason;
        _description = description;
    }

    private bool RasterMatches(int line, int cycle)
    {
        var vic = Machine.Vic;
        return vic.RasterLine == line && (cycle < 0 || vic.RasterCycle == cycle);
    }

    private bool BeforeCycle()
    {
        long now = Machine.Cycles;
        bool boundary = _cpu.AtInstructionBoundary && !Z80Active;
        _boundaryChecked = boundary;

        if (boundary)
            CloseOpen(atBoundary: true);

        if (_pending is not null && (_pendingImmediate || boundary))
        {
            Stop(_pendingReason, _pending);
            _pending = null;
            _pendingReason = StopReason.Breakpoint;
            return true;
        }
        if (now >= _cycleEnd)
        {
            Stop(StopReason.Cycles, "cycle count reached");
            return true;
        }
        if (now >= _maxEnd)
        {
            Stop(StopReason.MaxCycles, "max_cycles reached before any other stop condition");
            return true;
        }

        if (_rasterBreakpoints > 0)
        {
            for (int i = 0; i < _breakpoints.Count; i++)
            {
                var b = _breakpoints[i];
                if (b.Kind != BreakKind.Raster || !b.Enabled) continue;
                bool match = RasterMatches(b.Address, b.Value);
                if (match && b.Armed)
                {
                    b.Armed = false;
                    b.Hits++;
                    if (b.IgnoreCount > 0)
                    {
                        b.IgnoreCount--;
                        continue;
                    }
                    Stop(StopReason.Breakpoint, $"breakpoint {b.Id}: raster line {b.Address}{(b.Value >= 0 ? $" cycle {b.Value}" : "")}");
                    Retire(b);
                    return true;
                }
                if (!match) b.Armed = true;
            }
        }
        if (_request.UntilLine >= 0)
        {
            bool match = RasterMatches(_request.UntilLine, _request.UntilLineCycle);
            if (match && _untilRasterArmed)
            {
                Stop(StopReason.UntilRaster, $"raster line {Machine.Vic.RasterLine} cycle {Machine.Vic.RasterCycle} reached");
                return true;
            }
            if (!match) _untilRasterArmed = true;
        }

        if (_cpu.Jammed)
        {
            Stop(StopReason.Jammed, $"CPU jammed (JAM/KIL opcode ${_cpu.CurrentOpcode:X2}) at ${(ushort)(_cpu.PC - 1):X4}; reset the machine or set the PC");
            return true;
        }
        if (!boundary)
            return false;

        if (_pauseRequested)
        {
            _pauseRequested = false;
            Stop(StopReason.Paused, "paused");
            return true;
        }
        // While the VIC-II holds the CPU (BA low) the same boundary is seen on every cycle: count it once.
        bool fresh = _instructions != _boundaryStamp;
        _boundaryStamp = _instructions;
        if (!fresh)
            return false;
        if (_skipBoundary)
        {
            _skipBoundary = false;
            return false;
        }
        if (_instructionsLeft > 0 && --_instructionsLeft == 0)
        {
            Stop(StopReason.Instructions, "instruction count reached");
            return true;
        }
        if (_request.UntilSpAbove > 0)
        {
            int rise = (byte)(_cpu.S - _request.UntilSp);
            if (rise >= _request.UntilSpAbove && rise < 0x80)
            {
                Stop(StopReason.UntilPc, $"returned to ${_cpu.PC:X4}");
                return true;
            }
        }
        if (_cpu.InterruptPending)
            return false;   // the instruction at PC does not run now: an interrupt sequence does

        ushort pc = _cpu.PC;
        if (_request.UntilPc == pc && _request.UntilSpAbove == 0 && (_request.UntilSp < 0 || _request.UntilSp == _cpu.S))
        {
            Stop(StopReason.UntilPc, $"reached ${pc:X4}");
            return true;
        }
        if ((_flags[pc] & FlagExec) != 0 && Match(pc, FlagExec, -1) is { } hit)
        {
            Stop(StopReason.Breakpoint, $"breakpoint {hit.Id}: execution at ${pc:X4}");
            Retire(hit);
            return true;
        }
        return false;
    }

    // The limits of a run at a boundary that fell inside a system cycle (see OnInstruction): the machine can only
    // stop between system cycles, so the stop comes one CPU cycle (the opcode fetch) into the next instruction.
    private void CheckUnseenBoundary(Cpu6502 cpu, int kind, ushort pc)
    {
        const string note = " (inside the system cycle: the next instruction has started)";
        if (_skipBoundary)
        {
            _skipBoundary = false;
            return;
        }
        if (_instructionsLeft > 0 && --_instructionsLeft == 0)
        {
            _pending = "instruction count reached" + note;
            _pendingReason = StopReason.Instructions;
            _pendingImmediate = true;
            return;
        }
        if (_request.UntilSpAbove > 0)
        {
            int rise = (byte)(cpu.S - _request.UntilSp);
            if (rise >= _request.UntilSpAbove && rise < 0x80)
            {
                _pending = $"returned to ${pc:X4}" + note;
                _pendingReason = StopReason.UntilPc;
                _pendingImmediate = true;
            }
            return;
        }
        if (kind == CpuMonitor.Opcode && _request.UntilPc == pc && (_request.UntilSp < 0 || _request.UntilSp == cpu.S))
        {
            _pending = $"reached ${pc:X4}" + note;
            _pendingReason = StopReason.UntilPc;
            _pendingImmediate = true;
        }
    }

    private sealed class Guard : ExecutionGuard
    {
        private readonly MachineDebugger _owner;
        public Guard(MachineDebugger owner) => _owner = owner;
        public override bool BeforeCycle() => _owner.BeforeCycle();
    }

    #endregion

    #region CPU monitor

    private sealed class Monitor : CpuMonitor
    {
        private readonly MachineDebugger _owner;
        public Monitor(MachineDebugger owner) => _owner = owner;
        public override void OnInstruction(Cpu6502 cpu, int kind) => _owner.OnInstruction(cpu, kind);
        public override void OnRead(ushort address, byte value) => _owner.OnRead(address, value);
        public override void OnWrite(ushort address, byte value) => _owner.OnWrite(address, value);
    }

    private void OnInstruction(Cpu6502 cpu, int kind)
    {
        // Normally the guard has closed the previous instruction at the boundary. With more than one CPU cycle per
        // system cycle (the C128's 2 MHz mode, a custom CPU frequency) a boundary can pass unseen inside a cycle.
        CloseOpen(atBoundary: false);
        bool seen = _boundaryChecked;
        _boundaryChecked = false;

        _instructions++;
        if (kind != CpuMonitor.Opcode) _interrupts++;

        ushort pc = cpu.PC;
        _currentPc = pc;
        if (_pending is null) _pendingWriteId = -1;
        if (!seen && kind == CpuMonitor.Opcode && _pending is null && (_flags[pc] & FlagExec) != 0 && Match(pc, FlagExec, -1) is { } hit)
        {
            _pending = $"breakpoint {hit.Id}: execution at ${pc:X4} (detected inside the system cycle: the instruction has started)";
            _pendingImmediate = true;
            Retire(hit);
        }
        if (!seen && _pending is null)
            CheckUnseenBoundary(cpu, kind, pc);

        bool profile = _profileHits is not null;
        bool trace = _trace is not null && (pc >= TraceFrom && pc <= TraceTo);
        if (!trace && !profile)
        {
            _scratchOpen = false;
            _open = -1;
            _haveStart = false;
            return;
        }

        ref TraceEntry e = ref _scratch;
        if (trace)
        {
            int index = _traceHead;
            _traceTotal++;
            _traceHead = (_traceHead + 1) % _trace!.Length;
            if (_traceCount < _trace.Length) _traceCount++;
            _open = index;
            e = ref _trace[index];
            _scratchOpen = false;
        }
        else
        {
            _open = -1;
            _scratchOpen = true;
        }

        var machine = Machine;
        var vic = machine.Vic;
        e.Cycle = _haveStart ? _startCycle : machine.Cycles;
        e.Frame = machine.Frames;
        e.Pc = pc;
        e.Kind = (byte)kind;
        e.Op = machine.PeekMemory(pc);
        e.B1 = machine.PeekMemory((ushort)(pc + 1));
        e.B2 = machine.PeekMemory((ushort)(pc + 2));
        e.A = cpu.A; e.X = cpu.X; e.Y = cpu.Y; e.S = cpu.S; e.P = cpu.P;
        e.RasterLine = (ushort)vic.RasterLine;
        e.RasterCycle = (byte)vic.RasterCycle;
        e.Map = machine.PeekMemory(1);
        e.Map2 = _c128 is not null ? _c128.Mmu.Cr : (byte)0;
        e.AccessCount = 0;
        e.Complete = false;
        e.CpuCycles = 0;
        e.StallCycles = 0;
        _openCpu = _haveStart ? _startCpu : cpu.Cycles - 1;
        _openStall = _haveStart ? _startStall : cpu.StallCycles;
        _haveStart = false;
    }

    private void CloseOpen(bool atBoundary)
    {
        if (_open < 0 && !_scratchOpen)
        {
            // Keep the first cycle of a boundary: cycles the CPU waits there (BA low) belong to the next instruction.
            if (atBoundary && !_haveStart) MarkStart();
            return;
        }
        ref TraceEntry e = ref _scratch;
        if (_open >= 0) e = ref _trace![_open];
        var cpu = _cpu;
        // Called from OnInstruction the cycle counter already includes the next instruction's fetch cycle.
        long cpuCycles = cpu.Cycles - _openCpu - (atBoundary ? 0 : 1);
        long stall = cpu.StallCycles - _openStall;
        e.A2 = cpu.A; e.X2 = cpu.X; e.Y2 = cpu.Y; e.S2 = cpu.S; e.P2 = cpu.P;
        e.NextPc = cpu.PC;
        e.CpuCycles = (byte)Math.Min(cpuCycles, 255);
        e.StallCycles = (ushort)Math.Min(stall, ushort.MaxValue);
        e.Complete = true;

        if (_profileHits is not null)
        {
            if (e.Kind == CpuMonitor.Opcode)
            {
                _profileHits[e.Pc]++;
                _profileCycles![e.Pc] += cpuCycles;
                _profileStalls![e.Pc] += stall;
            }
            else
            {
                _profileIrqCount++;
                _profileIrqCycles += cpuCycles + stall;
            }
        }

        _open = -1;
        _scratchOpen = false;
        if (atBoundary) MarkStart();
    }

    private void MarkStart()
    {
        _haveStart = true;
        _startCycle = Machine.Cycles;
        _startCpu = _cpu.Cycles;
        _startStall = _cpu.StallCycles;
    }

    private void Record(ushort address, byte value, bool write)
    {
        if (_open >= 0)
        {
            ref TraceEntry e = ref _trace![_open];
            if (e.AccessCount < MaxAccesses)
            {
                byte before = write ? Machine.PeekWriteTarget(address) : value;
                _traceAccess![_open * MaxAccesses + e.AccessCount] = Pack(address, value, before, write);
                e.AccessCount++;
            }
        }
    }

    private static ulong Pack(ushort address, byte value, byte before, bool write) =>
        address | ((ulong)value << 16) | ((ulong)before << 24) | (write ? 1UL << 32 : 0);

    private void OnRead(ushort address, byte value)
    {
        Record(address, value, write: false);
        if ((_flags[address] & FlagRead) != 0 && _pending is null && Match(address, FlagRead, value) is { } hit)
        {
            _pending = $"breakpoint {hit.Id}: read of ${address:X4} (value ${value:X2})";
            _pendingImmediate = false;
            Retire(hit);
        }
    }

    private void OnWrite(ushort address, byte value)
    {
        Record(address, value, write: true);
        if ((_flags[address] & FlagWrite) != 0 && _pending is null && Match(address, FlagWrite, value) is { } hit)
        {
            _pendingWriteId = hit.Id;
            _pendingWriteAddress = address;
            _pendingWriteWas = Machine.PeekWriteTarget(address);
            _pending = $"breakpoint {hit.Id}: write of ${value:X2} to ${address:X4} (was ${_pendingWriteWas:X2})";
            _pendingImmediate = false;
            Retire(hit);
        }
        else if (_pending is not null && _pendingWriteId >= 0 && _pendingWriteAddress == address)
        {
            // The second write of a read-modify-write instruction: the first one put the old value back.
            _pending = $"breakpoint {_pendingWriteId}: write of ${value:X2} to ${address:X4} (was ${_pendingWriteWas:X2})";
        }
    }

    /// <summary>Forgets the instruction in progress (call after a machine reset).</summary>
    public void NotifyReset()
    {
        _open = -1;
        _scratchOpen = false;
        _haveStart = false;
        _pending = null;
        _reason = StopReason.None;
        _description = "reset";
    }

    #endregion

    #region Trace

    /// <summary>True while executed instructions are recorded.</summary>
    public bool TraceEnabled => _trace is not null;

    /// <summary>Only instructions whose address lies in <see cref="TraceFrom"/>..<see cref="TraceTo"/> are recorded.</summary>
    public int TraceFrom { get; private set; }

    /// <summary>Upper end (inclusive) of the traced address range.</summary>
    public int TraceTo { get; private set; } = 0xFFFF;

    /// <summary>Number of instructions in the ring.</summary>
    public int TraceCount => _traceCount;

    /// <summary>Instructions recorded since the debugger was created, including those the ring has dropped.</summary>
    public long TraceTotal => _traceTotal;

    /// <summary>Capacity of the ring (the oldest instructions are overwritten).</summary>
    public int TraceCapacity => _trace?.Length ?? 0;

    /// <summary>Starts recording into a ring of <paramref name="capacity"/> instructions, limited to an address range.</summary>
    public void StartTrace(int capacity = 65536, int from = 0, int to = 0xFFFF)
    {
        capacity = Math.Clamp(capacity, 16, 4_000_000);
        if (_trace is null || _trace.Length != capacity)
        {
            _trace = new TraceEntry[capacity];
            _traceAccess = new ulong[capacity * MaxAccesses];
        }
        _traceHead = _traceCount = 0;
        _open = -1;
        TraceFrom = Math.Clamp(from, 0, 0xFFFF);
        TraceTo = Math.Clamp(to, TraceFrom, 0xFFFF);
        UpdateHooks();
    }

    /// <summary>Stops recording. The recorded instructions are discarded.</summary>
    public void StopTrace()
    {
        _trace = null;
        _traceAccess = null;
        _traceHead = _traceCount = 0;
        _open = -1;
        UpdateHooks();
    }

    /// <summary>Empties the ring and keeps recording.</summary>
    public void ClearTrace()
    {
        _traceHead = _traceCount = 0;
        _open = -1;
    }

    /// <summary>
    /// The recorded instruction <paramref name="index"/> (0 = oldest, <see cref="TraceCount"/> - 1 = newest).
    /// </summary>
    public ref readonly TraceEntry GetTrace(int index, Span<TraceAccess> accesses, out int accessCount)
    {
        if (_trace is null || (uint)index >= (uint)_traceCount) throw new ArgumentOutOfRangeException(nameof(index));
        int slot = (_traceHead - _traceCount + index + _trace.Length * 2) % _trace.Length;
        ref TraceEntry e = ref _trace[slot];
        accessCount = Math.Min(e.AccessCount, accesses.Length);
        for (int i = 0; i < accessCount; i++)
        {
            ulong p = _traceAccess![slot * MaxAccesses + i];
            accesses[i] = new TraceAccess((ushort)p, (byte)(p >> 16), (byte)(p >> 24), (p >> 32) != 0);
        }
        return ref e;
    }

    #endregion

    #region Profile

    /// <summary>True while the per-address cycle profile is collected.</summary>
    public bool ProfileEnabled => _profileHits is not null;

    /// <summary>Starts (or restarts) the profile with every counter at zero.</summary>
    public void StartProfile()
    {
        _profileHits = new long[65536];
        _profileCycles = new long[65536];
        _profileStalls = new long[65536];
        _profileIrqCycles = _profileIrqCount = 0;
        _profileStart = Machine.Cycles;
        UpdateHooks();
    }

    /// <summary>Stops the profile and discards it.</summary>
    public void StopProfile()
    {
        _profileHits = _profileCycles = _profileStalls = null;
        _scratchOpen = false;
        UpdateHooks();
    }

    /// <summary>System cycles since the profile was started.</summary>
    public long ProfileElapsedCycles => Machine.Cycles - _profileStart;

    /// <summary>Interrupt sequences taken and the cycles they took (7 each plus stalls), since the profile was started.</summary>
    public (long Count, long Cycles) ProfileInterruptEntries => (_profileIrqCount, _profileIrqCycles);

    /// <summary>Executions, CPU bus cycles and BA stall cycles of the instruction at <paramref name="address"/>.</summary>
    public (long Hits, long Cycles, long Stalls) GetProfile(int address) =>
        _profileHits is null ? default : (_profileHits[address], _profileCycles![address], _profileStalls![address]);

    #endregion

    #region I/O log

    /// <summary>True while writes into the I/O area are logged.</summary>
    public bool IoLogEnabled => _io is not null;

    /// <summary>First address (inclusive) of the logged range.</summary>
    public int IoLogFrom { get; private set; } = 0xD000;

    /// <summary>Last address (inclusive) of the logged range.</summary>
    public int IoLogTo { get; private set; } = 0xDFFF;

    /// <summary>Number of writes in the ring.</summary>
    public int IoLogCount => _ioCount;

    /// <summary>Writes seen since the log was started, including those the ring has dropped.</summary>
    public long IoLogTotal => _ioTotal;

    /// <summary>Starts logging CPU writes into the I/O area whose address lies in the given range ($D400-$D41C = the SID).</summary>
    public void StartIoLog(int from, int to, int capacity = 65536)
    {
        capacity = Math.Clamp(capacity, 16, 4_000_000);
        if (_io is null || _io.Length != capacity) _io = new IoEvent[capacity];
        _ioHead = _ioCount = 0;
        _ioTotal = 0;
        IoLogFrom = from;
        IoLogTo = to;
        UpdateHooks();
    }

    /// <summary>Stops logging and discards the log.</summary>
    public void StopIoLog()
    {
        _io = null;
        _ioHead = _ioCount = 0;
        UpdateHooks();
    }

    /// <summary>Empties the log and keeps logging.</summary>
    public void ClearIoLog()
    {
        _ioHead = _ioCount = 0;
        _ioTotal = 0;
    }

    /// <summary>The logged write <paramref name="index"/> (0 = oldest).</summary>
    public IoEvent GetIoEvent(int index)
    {
        if (_io is null || (uint)index >= (uint)_ioCount) throw new ArgumentOutOfRangeException(nameof(index));
        return _io[(_ioHead - _ioCount + index + _io.Length * 2) % _io.Length];
    }

    private void OnIoWrite(ushort address, byte value)
    {
        if (_io is null || address < IoLogFrom || address > IoLogTo) return;
        var machine = Machine;
        var vic = machine.Vic;
        ushort pc = _attached ? _currentPc : _cpu.PC;
        _io[_ioHead] = new IoEvent(machine.Cycles, machine.Frames, (ushort)vic.RasterLine, (byte)vic.RasterCycle, address, value, machine.PeekWriteTarget(address), pc);
        _ioHead = (_ioHead + 1) % _io.Length;
        if (_ioCount < _io.Length) _ioCount++;
        _ioTotal++;
    }

    #endregion
}
