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
    private long _cpuOffset;        // Cycles = Cpu.Cycles + Cpu.StallCycles + _cpuOffset while the CPU leads
    private long _scaledAt;         // the current cycle while the CPU has a clock of its own
    private bool _cpuLeads;
    private bool _allowBurst;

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

    /// <summary>One system cycle of a CPU with a clock of its own (<see cref="IsCpuFrequencyScaled"/>).</summary>
    private protected virtual void ClockScaledCpu() { }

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
        _cpuOffset = start - (Cpu.Cycles + Cpu.StallCycles);
        _scaledAt = start;
        _cpuLeads = !IsCpuFrequencyScaled;
        // The RAM can be changed between two frames without the CPU.
        Cpu.InvalidateCode();
        Drive?.Cpu.InvalidateCode();
        Cpu.Lagging = _cpuLeads;
        SetLagging(true);
        UpdateWriteGuard(start);
        long at = start;
        try
        {
            if (_cpuLeads)
            {
                while (at < stop)
                {
                    if (at + 1 >= _horizon) UpdateLines(at + 1);
                    at += Cpu.RunSteady(Math.Min(_horizon - 1, stop) - at, _allowBurst);
                }
            }
            else
            {
                while (at < stop)
                {
                    if (at + 1 >= _horizon) UpdateLines(at + 1);
                    _scaledAt = at + 1;
                    ClockScaledCpu();
                    at++;
                }
            }
        }
        finally
        {
            CatchUpAll(at, at);
            SetWriteGuard(0);
            SetLagging(false);
            Cpu.Lagging = false;
        }
    }

    /// <summary>Brings the lines to the CPU to their level in cycle <paramref name="cycle"/> and finds the next horizon.</summary>
    private void UpdateLines(long cycle)
    {
        if (cycle >= _vicHorizon)
        {
            CatchUpVic(cycle);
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
        Cpu.Rdy = !Vic.Ba;
        Cpu.Irq = Vic.Irq || Cia1.IrqLine;
        Cpu.Nmi = Cia2.IrqLine || Keyboard.RestorePressed;
    }

    #region Catching up

    /// <summary>The cycle of the current access of the CPU.</summary>
    private long AccessCycle => _cpuLeads ? Cpu.Cycles + Cpu.StallCycles + _cpuOffset : _scaledAt;

    private void CatchUpVic(long cycle)
    {
        int n = (int)(cycle - _vicAt);
        if (n <= 0) return;
        _vicAt = cycle;
        byte bus = BusValue;
        Vic.Run(n);
        BusValue = bus;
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
        if (reg is 0x11 or 0x18) UpdateWriteGuard(_vicAt);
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

    private static bool VicRegisterMovesLine(int reg) => Video.VicII.IsLineRegister(reg);

    private void MoveVicHorizon()
    {
        _vicHorizon = _horizon = _vicAt + 1;
        if (_cpuLeads) Cpu.RequestBurstExit();
    }

    private void MoveCiaHorizon()
    {
        _ciaHorizon = _horizon = _ciaAt + 1;
        if (_cpuLeads) Cpu.RequestBurstExit();
    }

    private void UpdateWriteGuard(long cycle) => _allowBurst = SetWriteGuard(Vic.GraphicsPages(cycle > _lastLineAt));

    #endregion
}
