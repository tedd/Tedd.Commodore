using System;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.IO;

namespace Tedd.Commodore.Emulator.Machines;

/// <summary>
/// The fast way through a frame. <see cref="Clock"/> runs every chip in every cycle and is the reference; here the
/// CPU runs ahead and the other chips follow in blocks, with the same result in every bit.
///
/// The CPU sees a chip in two ways only: through the lines RDY, IRQ and NMI, and through an access. For the lines
/// each chip tells the first cycle in which its line can change (its horizon). Up to there the lines keep their
/// level and the CPU runs alone. Before an access the memory map calls back, and the chip first runs up to the cycle
/// of the access: the VIC and the CIAs including that cycle, because they come before the CPU in a cycle, the SID, the
/// drive and the time-of-day clock up to the cycle before it. An access that can change a line moves the horizon to
/// the next cycle.
///
/// The VIC also reads memory that the CPU writes. Video matrix, colour RAM and sprites are read while BA stops the
/// CPU, and the end of that stop is a horizon; the character generator and the bitmap are read while the CPU runs:
/// their pages are taken out of the write table of the CPU (<see cref="SetWriteGuard"/>), so that a write to them
/// calls back too.
/// </summary>
public abstract partial class CommodoreMachine
{
    /// <summary>The last cycles of a frame run with <see cref="Clock"/>: they leave the exact value on the data bus.</summary>
    private const int ExactTail = 3;

    // All positions are in the unit of Cycles: number of the last cycle that is done.
    private long _vicAt, _ciaAt, _soundAt, _driveAt, _todAt;
    private long _vicHorizon, _ciaHorizon, _horizon;
    private long _todTickAt;        // the cycle with the next pulse of the time-of-day clock
    private long _lastLineAt;       // the last line of the frame starts after this cycle
    // While the CPU leads: Cycles = (Cpu.Cycles + Cpu.StallCycles + _cpuOffset) >> _cpuShift, rounded up.
    private long _cpuOffset;
    private int _cpuShift;
    private bool _cpuLeads;
    private bool _allowBurst;

    // The same for a CPU with a clock of its own, which does many cycles in a system cycle.
    private long _scaledAt;             // the system cycle of the CPU, or the last one before RunAhead
    private long _scaledPosition;       // Cpu.Cycles + Cpu.StallCycles at the start of it
    private long _busAt;                // the last system cycle in which the CPU left its value on the data bus
    private bool _runsAhead;
    private double _aheadAccumulator;   // CpuCycleAccumulator at the start of RunAhead
    private double _aheadRatio;         // CpuCyclesPerCycle at the start of RunAhead

    /// <summary>
    /// The smallest number of CPU cycles per system cycle for <see cref="RunAhead"/>: then a system cycle has more
    /// cycles than an instruction (or one turn of a loop that the CPU folds) can go over the end of it.
    /// </summary>
    private const double MinimumLeadRatio = 16.0;

    /// <summary>True when the machine has the members below.</summary>
    private protected virtual bool SupportsLagging => false;

    /// <summary>The value on the data bus, for the memory map of the machine.</summary>
    private protected virtual byte BusValue { get => 0xFF; set { } }

    /// <summary>Connects (true) or disconnects the callbacks of the memory map to the methods below.</summary>
    private protected virtual void SetLagging(bool lagging) { }

    /// <summary>
    /// Takes the given pages of the 16K bank of the VIC (bit 0 = the first) out of the write table of the CPU.
    /// Returns false when a page is among them that the CPU writes without that table (zero page and stack).
    /// </summary>
    private protected virtual bool SetWriteGuard(ulong bankPages) => false;

    /// <summary>Runs up to cycle <paramref name="done"/> what only one of the machines has.</summary>
    private protected virtual void CatchUpOthers(long done) { }

    /// <summary>The same when <see cref="CatchUpOthers"/> starts to count.</summary>
    private protected virtual void StartOthers(long start) { }

    /// <summary>True when the 6502 runs, and with a fixed number of cycles in each system cycle.</summary>
    private protected virtual bool CpuCanLead => !IsCpuFrequencyScaled;

    /// <summary>The number of CPU cycles in a system cycle for a CPU with a clock of its own.</summary>
    private protected virtual double CpuCyclesPerCycle => CpuRatio;

    /// <summary>True when the 6502 stops after the current instruction because another CPU takes over.</summary>
    private protected virtual bool CpuHandsOver => false;

    /// <summary>The part of the CPU in <see cref="Clock"/>.</summary>
    private protected virtual void ClockCpu() => ClockScaledCpu(CpuRatio);

    /// <summary>Gives the lines their level at the CPU that runs.</summary>
    private protected virtual void SetCpuLines(bool ready, bool irq, bool nmi)
    {
        Cpu.Rdy = ready;
        Cpu.Irq = irq;
        Cpu.Nmi = nmi;
    }

    /// <summary>
    /// True when nothing looks into the machine during the frame: no debugger on the CPU and no device in the
    /// expansion port with a life of its own.
    /// </summary>
    private bool CanLag =>
        SupportsLagging && Cpu.Monitor is null && Cpu.AccessTracker is null && _clockedExpansion is null && Expansion is null or Cartridge;

    /// <summary>Runs the rest of the frame and returns the number of cycles.</summary>
    private protected int RunFrameLagging()
    {
        long start = Cycles;
        if (CanLag)
        {
            long end = start + Vic.CyclesToFrameEnd;
            if (end - start > ExactTail) RunLagging(start, end - ExactTail, end);
        }
        while (!FrameDone) Clock();
        return (int)(Cycles - start);
    }

    private void RunLagging(long start, long stop, long end)
    {
        _vicAt = _ciaAt = _soundAt = _driveAt = _todAt = start;
        _vicHorizon = _ciaHorizon = _horizon = start;
        _todTickAt = start + CyclesToTodTick();
        _lastLineAt = end - Vic.CurrentCyclesPerLine;
        StartOthers(start);
        // The RAM can be changed between two frames without the CPU.
        Cpu.InvalidateCode();
        Drive?.Cpu.InvalidateCode();
        SetLead(start);
        SetLagging(true);
        UpdateWriteGuard(start);
        long at = start;
        try
        {
            while (at < stop)
            {
                if (at + 1 >= _horizon) UpdateLines(at + 1);
                long last = Math.Min(_horizon - 1, stop);
                at = _cpuLeads ? Lead(at, last) : Follow(at, last);
            }
        }
        finally
        {
            if (!_cpuLeads) CatchUpVicAndBus(at);
            CatchUpAll(at, at);
            SetWriteGuard(0);
            SetLagging(false);
            Cpu.Lagging = false;
        }
    }

    /// <summary>After cycle <paramref name="at"/> another CPU runs, or the same with another clock.</summary>
    private protected void SetLead(long at)
    {
        _cpuLeads = CpuCanLead;
        Cpu.Lagging = _cpuLeads;
        SetCpuClock(at, 0);
        _busAt = at;
        _horizon = at + 1;
    }

    /// <summary>
    /// The CPU has done <paramref name="position"/> of its cycles, of which there are 1 &lt;&lt; <paramref name="shift"/>
    /// in a system cycle.
    /// </summary>
    private protected void SetCpuClock(long position, int shift)
    {
        _cpuOffset = position - (Cpu.Cycles + Cpu.StallCycles);
        _cpuShift = shift;
    }

    private protected bool AllowBurst => _allowBurst;
    private protected long Horizon => _horizon;

    /// <summary>A CPU that does not lead starts with system cycle <paramref name="cycle"/>.</summary>
    private protected void BeginCycle(long cycle)
    {
        _scaledAt = cycle;
        _scaledPosition = -1;
    }

    /// <summary>True after <see cref="TakeBus"/>: in this system cycle the last value on the data bus is from the CPU.</summary>
    private protected bool BusTaken => _busAt == _scaledAt;
    private protected void TakeBus() => _busAt = _scaledAt;

    /// <summary>
    /// The CPU that leads runs from the end of cycle <paramref name="at"/> up to the end of <paramref name="last"/>,
    /// or less. Returns the last cycle that is done.
    /// </summary>
    private protected virtual long Lead(long at, long last) => at + Cpu.RunSteady(last - at, _allowBurst);

    /// <summary>The same for a CPU with a clock of its own.</summary>
    private protected virtual long Follow(long at, long last)
    {
        int ahead = RunAhead(at, (int)(last - at));
        if (ahead > 0) return _busAt = at + ahead;
        at++;
        // The CPU writes the zero page and the stack without a callback.
        if (!_allowBurst) CatchUpVicAndBus(at);
        _scaledAt = at;
        _scaledPosition = Cpu.Cycles + Cpu.StallCycles;
        long before = Cpu.Cycles;
        ClockCpu();
        if (Cpu.Cycles != before) _busAt = at;
        return at;
    }

    /// <summary>
    /// A CPU with a clock of its own runs whole instructions for up to <paramref name="cycles"/> system cycles in which
    /// its lines keep their level. An instruction belongs to the system cycle in which it starts. Returns the number of
    /// system cycles that are done.
    /// </summary>
    private int RunAhead(long at, int cycles)
    {
        double ratio = CpuCyclesPerCycle, accumulator = CpuCycleAccumulator;
        if (cycles < 2 || CpuHandsOver || CpuRatio < MinimumLeadRatio || !Cpu.Rdy || !_allowBurst || accumulator + ratio is < 2.0 || accumulator + ratio > ratio * MaxDueCycles)
            return 0;
        long start = Cpu.Cycles;
        _scaledAt = at;
        _scaledPosition = start;
        _aheadAccumulator = accumulator;
        _aheadRatio = ratio;
        _runsAhead = true;
        long ran = Cpu.RunInstructions((long)(accumulator + cycles * ratio));
        _runsAhead = false;
        if (ran == 0) return 0;
        if (ran < (long)(accumulator + cycles * ratio))
        {
            // An access changed a line or an interrupt comes: the system cycle of the last instruction is the last one,
            // and the CPU does the rest of it.
            cycles = SystemCycle(Cpu.InstructionStart - start);
            long rest = (long)(accumulator + cycles * ratio) - ran;
            if (rest > 0 && !CpuHandsOver)
            {
                _scaledAt = at + cycles;
                _scaledPosition = -1;
                ran += Cpu.RunCyclesAtLeast(rest);
            }
        }
        CpuCycleAccumulator = accumulator + cycles * ratio - ran;
        return cycles;
    }

    /// <summary>
    /// The system cycle (1 = the first) of <see cref="RunAhead"/> in which the instruction starts that has
    /// <paramref name="position"/> CPU cycles before it.
    /// </summary>
    private int SystemCycle(long position)
    {
        double ratio = _aheadRatio, due = position + 1 - _aheadAccumulator;
        int cycle = Math.Max((int)(due / ratio), 1);
        while (cycle * ratio < due) cycle++;
        return cycle;
    }

    /// <summary>Brings the lines to the CPU to their level in cycle <paramref name="cycle"/> and finds the next horizon.</summary>
    private void UpdateLines(long cycle)
    {
        if (cycle >= _vicHorizon)
        {
            if (_cpuLeads) CatchUpVic(cycle);
            else CatchUpVicAndBus(cycle);
            _vicHorizon = cycle + Vic.CyclesToLineChange();
            if (cycle <= _lastLineAt) _vicHorizon = Math.Min(_vicHorizon, _lastLineAt + 1);
            else UpdateWriteGuard(cycle);
        }
        if (cycle >= _ciaHorizon)
        {
            CatchUpCias(cycle);
            _ciaHorizon = cycle + 1 + Math.Min(Cia1.QuietCycles(), Cia2.QuietCycles());
            if (Cia1.AlarmInterruptEnabled || Cia2.AlarmInterruptEnabled)
                _ciaHorizon = Math.Min(_ciaHorizon, _todTickAt + 1);
        }
        _horizon = Math.Min(_vicHorizon, _ciaHorizon);
        SetCpuLines(!Vic.Ba, Vic.Irq || Cia1.IrqLine, Cia2.IrqLine || Keyboard.RestorePressed);
    }

    #region Catching up

    /// <summary>The cycle of the current access of the CPU.</summary>
    private protected long AccessCycle =>
        _cpuLeads ? (Cpu.Cycles + Cpu.StallCycles + _cpuOffset + _cpuShift) >> _cpuShift :
        _runsAhead ? _scaledAt + SystemCycle(Cpu.InstructionStart - _scaledPosition) : _scaledAt;

    private void CatchUpVic(long cycle)
    {
        int n = (int)(cycle - _vicAt);
        if (n <= 0) return;
        _vicAt = cycle;
        byte bus = BusValue;
        Vic.Run(n);
        BusValue = bus;
    }

    /// <summary>
    /// The same before the first access of a CPU with a clock of its own in <paramref name="cycle"/>: the bus keeps
    /// the last value that the VIC put on it after the last access of the CPU.
    /// </summary>
    private protected void CatchUpVicAndBus(long cycle)
    {
        CatchUpVic(Math.Max(Math.Min(_busAt, cycle), cycle - 8));    // the VIC does an access in every few cycles
        for (; _vicAt < cycle; _vicAt++) Vic.Clock();
    }

    /// <summary>Runs the CIAs up to <paramref name="cycle"/>; pulses of the time-of-day clock come at the end of a cycle.</summary>
    private void CatchUpCias(long cycle)
    {
        while (_todTickAt < cycle) TickTod();
        int n = (int)(cycle - _ciaAt);
        if (n <= 0) return;
        _ciaAt = cycle;
        Cia1.Run(n);
        Cia2.Run(n);
    }

    private void TickTod()
    {
        int n = (int)(_todTickAt - _ciaAt);
        if (n > 0)
        {
            _ciaAt = _todTickAt;
            Cia1.Run(n);
            Cia2.Run(n);
        }
        Cia1.TodTick();
        Cia2.TodTick();
        _todAccumulator += (int)(_todTickAt - _todAt) * _currentTodHz - _currentClockInt;
        _todAt = _todTickAt;
        _todTickAt += CyclesToTodTick();
    }

    private int CyclesToTodTick() => (_currentClockInt - _todAccumulator + _currentTodHz - 1) / _currentTodHz;

    private void CatchUpSound(long cycle)
    {
        int n = (int)(cycle - _soundAt);
        if (n <= 0) return;
        _soundAt = cycle;
        Audio.Run(n);
    }

    private void CatchUpDrive(long cycle)
    {
        long n = cycle - _driveAt;
        if (n <= 0) return;
        _driveAt = cycle;
        if (Drive is not { } drive) return;
        long total = _driveAccumulator + n * DriveClockInt;
        long clocks = total / _currentClockInt;
        _driveAccumulator = (int)(total - clocks * _currentClockInt);
        drive.Run(clocks);
    }

    /// <summary>
    /// Runs every chip up to the access in <paramref name="cycle"/>; <paramref name="done"/> is the last complete cycle.
    /// </summary>
    private void CatchUpAll(long cycle, long done)
    {
        CatchUpVic(cycle);
        CatchUpCias(cycle);
        while (_todTickAt <= done) TickTod();
        CatchUpSound(done);
        CatchUpOthers(done);
        CatchUpDrive(done);
        _todAccumulator += (int)(done - _todAt) * _currentTodHz;
        _todAt = done;
        Cycles = done;
    }

    #endregion

    #region Callbacks of the memory map, before and after an access of the CPU

    /// <summary>Before the SID is read or written.</summary>
    internal void BeforeSidAccess() => CatchUpSound(AccessCycle - 1);

    /// <summary>Before a VIC register is written, or read when its value can change by itself.</summary>
    internal void BeforeVicAccess() => CatchUpVic(AccessCycle);

    /// <summary>$D011 or $D012: they follow from the position of the VIC.</summary>
    internal byte ReadRaster(int reg) => Vic.ReadRaster(reg, (int)Math.Max(AccessCycle - _vicAt, 0));

    internal void AfterVicWrite(int reg)
    {
        if (reg is 0x11 or 0x18 or 0x30) UpdateWriteGuard(_vicAt);
        if (VicRegisterMovesLine(reg)) MoveVicHorizon();
    }

    /// <summary>Before a CIA register is read or written.</summary>
    internal void BeforeCiaAccess(bool second, int reg, bool write)
    {
        long cycle = AccessCycle;
        CatchUpCias(cycle);
        if (!second || (reg != Cia6526.RegPra && (!write || reg != Cia6526.RegDdra))) return;
        CatchUpDrive(cycle - 1);                // the serial bus
        if (write) CatchUpVic(cycle);           // the bank of the VIC
    }

    internal void AfterCiaRead(int reg)
    {
        if (reg == Cia6526.RegIcr) MoveCiaHorizon();
    }

    internal void AfterCiaWrite(bool second, int reg)
    {
        if (reg >= Cia6526.RegTaLo) MoveCiaHorizon();
        else if (second) UpdateWriteGuard(_vicAt);
    }

    /// <summary>Before the CPU reads an address at which nothing drives the bus: the last value stays on it.</summary>
    internal void BeforeOpenBusRead()
    {
        long cycle = AccessCycle;
        if (!_cpuLeads)
        {
            // Only before the first CPU cycle in a system cycle the value is from the VIC.
            if (!_runsAhead && Cpu.Cycles + Cpu.StallCycles - 1 == _scaledPosition) CatchUpVicAndBus(cycle);
            return;
        }
        int found = Vic.PredictBusValue((int)Math.Max(cycle - _vicAt, 0), out byte value);
        if (found < 0)
        {
            CatchUpVic(cycle);
            found = Vic.PredictBusValue(0, out value);
        }
        if (found > 0) BusValue = value;
    }

    /// <summary>Before the CPU writes to a page that the VIC can read while the CPU runs.</summary>
    internal void BeforeGuardedWrite(int address)
    {
        long cycle = AccessCycle;
        if (Vic.ReadsWithin(address & 0x3FFF, (int)(cycle - _vicAt))) CatchUpVic(cycle);
    }

    /// <summary>Before something outside the emulator looks at the machine or a device changes the memory map.</summary>
    internal void BeforeForeignAccess()
    {
        long cycle = AccessCycle;
        CatchUpAll(cycle, cycle - 1);
    }

    /// <summary>After the memory map of the CPU is different.</summary>
    internal void AfterMapChange() => UpdateWriteGuard(_vicAt);

    private static bool VicRegisterMovesLine(int reg) => Video.VicII.IsLineRegister(reg);

    private void MoveVicHorizon()
    {
        _vicHorizon = _horizon = _vicAt + 1;
        if (_cpuLeads || _runsAhead) Cpu.RequestBurstExit();
    }

    private void MoveCiaHorizon()
    {
        _ciaHorizon = _horizon = _ciaAt + 1;
        if (_cpuLeads || _runsAhead) Cpu.RequestBurstExit();
    }

    private void UpdateWriteGuard(long cycle)
    {
        bool allowed = _allowBurst;
        _allowBurst = SetWriteGuard(Vic.GraphicsPages(cycle > _lastLineAt));
        if (!allowed || _allowBurst) return;
        // The CPU is about to write such a page without a callback: stop it, or do the reads of this cycle first.
        if (_cpuLeads || _runsAhead) Cpu.RequestBurstExit();
        CatchUpVic(AccessCycle);
    }

    #endregion
}
