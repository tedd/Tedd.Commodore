using System;
using System.Collections.Generic;
using System.Text;
using Tedd.Commodore.Emulator.Audio;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.Drive;
using Tedd.Commodore.Emulator.IO;
using Tedd.Commodore.Emulator.Media;
using Tedd.Commodore.Emulator.Video;

namespace Tedd.Commodore.Emulator.Machines;

/// <summary>The computers this emulator can be.</summary>
public enum MachineModel
{
    /// <summary>Commodore 64 (PAL).</summary>
    C64,
    /// <summary>Commodore 128 (PAL): 8502 + Z80, MMU, VIC-IIe and the 8563 VDC.</summary>
    C128,
}

/// <summary>
/// Decides, before every system cycle of <see cref="CommodoreMachine.RunFrame(ExecutionGuard)"/>, whether the
/// machine stops there: a debugger's breakpoints, cycle limits and raster conditions.
/// </summary>
public abstract class ExecutionGuard
{
    /// <summary>Called before each system cycle. Returning true stops the machine before that cycle runs.</summary>
    public abstract bool BeforeCycle();
}

/// <summary>
/// What the Commodore 64 and 128 have in common, as seen by the hosting layer and the tools: the 6502-family
/// CPU, VIC-II, two CIAs, the SID, keyboard, joysticks, the IEC bus with an optional 1541, the one-cycle
/// <see cref="Clock"/> / <see cref="RunFrame()"/> stepping, typing through the KERNAL keyboard buffer, disk
/// autostart and program injection. Everything machine specific (the memory map, the boot ROMs, the C128's
/// second CPU and second video chip) lives in <see cref="C64.C64"/> and <see cref="C128.C128"/>.
/// </summary>
public abstract partial class CommodoreMachine
{
    /// <summary>PAL system clock in Hz (the same for both machines).</summary>
    public const double ClockFrequency = 985248.0;
    /// <summary>Cycles per PAL frame (63 cycles x 312 lines).</summary>
    public const int CyclesPerFrame = VicII.CyclesPerLine * VicII.LinesPerFrame;
    /// <summary>PAL frame rate.</summary>
    public const double FrameRate = ClockFrequency / CyclesPerFrame;
    /// <summary>The 1541's own clock in Hz.</summary>
    public const double DriveClockFrequency = 1_000_000.0;

    /// <summary>PAL system clock in Hz (0.985248 MHz).</summary>
    public const double PalClockFrequency = 985248.0;
    /// <summary>NTSC system clock in Hz (1.022727 MHz).</summary>
    public const double NtscClockFrequency = 1022727.0;
    /// <summary>PAL default clock in MHz (0.985248).</summary>
    public const double PalClockFrequencyMhz = PalClockFrequency / 1_000_000.0;
    /// <summary>NTSC default clock in MHz (1.022727).</summary>
    public const double NtscClockFrequencyMhz = NtscClockFrequency / 1_000_000.0;
    /// <summary>Cycles per PAL frame (63 x 312 = 19,656).</summary>
    public const int PalCyclesPerFrame = VicII.PalCyclesPerLine * VicII.PalLinesPerFrame;
    /// <summary>Cycles per NTSC frame (65 x 263 = 17,095).</summary>
    public const int NtscCyclesPerFrame = VicII.NtscCyclesPerLine * VicII.NtscLinesPerFrame;
    /// <summary>PAL frame rate in Hz (~50.125 Hz).</summary>
    public const double PalFrameRate = PalClockFrequency / PalCyclesPerFrame;
    /// <summary>NTSC frame rate in Hz (~59.826 Hz).</summary>
    public const double NtscFrameRate = NtscClockFrequency / NtscCyclesPerFrame;
    /// <summary>PAL CIA Time-of-Day reference in Hz.</summary>
    public const int PalTodHz = 50;
    /// <summary>NTSC CIA Time-of-Day reference in Hz.</summary>
    public const int NtscTodHz = 60;

    /// <summary>Returns the default system clock frequency in Hz for <paramref name="standard"/>.</summary>
    public static double GetClockFrequency(VideoStandard standard) =>
        standard == VideoStandard.Ntsc ? NtscClockFrequency : PalClockFrequency;

    /// <summary>Returns the default system clock frequency in MHz for <paramref name="standard"/>.</summary>
    public static double GetDefaultFrequencyMhz(VideoStandard standard) =>
        standard == VideoStandard.Ntsc ? NtscClockFrequencyMhz : PalClockFrequencyMhz;

    protected const int ClockInt = 985248;
    protected const int NtscClockInt = 1022727;
    protected const int DriveClockInt = 1_000_000;
    protected const int TodHz = 50;

    private VideoStandard _videoStandard = VideoStandard.Pal;
    private bool _useCustomFrequency;
    private double _customFrequencyMhz = PalClockFrequencyMhz;
    private ClockScalingMode _clockScalingMode = ClockScalingMode.CpuOnly;
    private int _currentClockInt = ClockInt;
    private int _currentTodHz = PalTodHz;
    private int _todAccumulator;
    private int _driveAccumulator;
    private ExpansionDevice? _clockedExpansion;
    private bool _expansionReset;
    private string? _heldButton;
    private long _heldUntil;
    private readonly Queue<byte> _typeAhead = new();
    private Action? _injectWhenReady;

    /// <summary>Fractional CPU cycle accumulator used when <see cref="IsCpuFrequencyScaled"/> is active.</summary>
    protected double CpuCycleAccumulator;

    /// <summary>
    /// CPU cycles per system cycle when <see cref="IsCpuFrequencyScaled"/>. From 16 on it is a multiple of 2^-20, so that
    /// sums of it are exact and the CPU can run ahead for many system cycles.
    /// </summary>
    private protected double CpuRatio { get; private set; } = 1.0;

    /// <summary>True when <see cref="ClockScalingMode.CpuOnly"/> custom frequency scaling differs from 1x.</summary>
    protected bool IsCpuFrequencyScaled { get; private set; }

    /// <summary>Set by the VIC at the end of its last cycle; <see cref="RunFrame()"/> runs until it is.</summary>
    protected bool FrameDone;

    public abstract MachineModel Model { get; }

    public Cpu6502 Cpu { get; protected set; } = null!;
    public VicII Vic { get; protected set; } = null!;
    public Cia6526 Cia1 { get; protected set; } = null!;
    public Cia6526 Cia2 { get; protected set; } = null!;
    public Sid6581 Sid { get; protected set; } = null!;
    public SidResampler Audio { get; protected set; } = null!;
    public Keyboard Keyboard { get; } = new();
    public Joystick Joystick1 { get; } = new();
    public Joystick Joystick2 { get; } = new();
    public IecBus Iec { get; } = new();
    public IecPort IecPort { get; protected set; } = null!;
    public Drive1541? Drive { get; private set; }

    /// <summary>System cycles executed since power-on.</summary>
    public long Cycles { get; protected set; }
    /// <summary>Frames completed since power-on.</summary>
    public long Frames { get; protected set; }

    /// <summary>
    /// Active video standard (PAL 0.985248 MHz / 50 Hz or NTSC 1.022727 MHz / 60 Hz).
    /// When <see cref="UseCustomFrequency"/> is false, changing the standard also updates <see cref="FrequencyMhz"/>
    /// (and syncs <see cref="CustomFrequencyMhz"/>) to the standard's default MHz.
    /// </summary>
    public VideoStandard VideoStandard
    {
        get => _videoStandard;
        set
        {
            if (value is not (VideoStandard.Pal or VideoStandard.Ntsc))
                throw new ArgumentOutOfRangeException(nameof(value));
            if (_videoStandard == value)
                return;
            _videoStandard = value;
            _currentClockInt = value == VideoStandard.Ntsc ? NtscClockInt : ClockInt;
            _currentTodHz = value == VideoStandard.Ntsc ? NtscTodHz : PalTodHz;
            _todAccumulator = 0;
            _driveAccumulator = 0;
            if (!_useCustomFrequency)
                _customFrequencyMhz = GetDefaultFrequencyMhz(value);
            Vic.Standard = value;
            RefreshClockScalingState();
        }
    }

    /// <summary>Default clock frequency in MHz for the active <see cref="VideoStandard"/> (0.985248 PAL, 1.022727 NTSC).</summary>
    public double DefaultFrequencyMhz => GetDefaultFrequencyMhz(_videoStandard);

    /// <summary>
    /// False (default) locks <see cref="FrequencyMhz"/> to <see cref="DefaultFrequencyMhz"/> for the active PAL/NTSC standard;
    /// true overrides <see cref="FrequencyMhz"/> with <see cref="CustomFrequencyMhz"/>.
    /// </summary>
    public bool UseCustomFrequency
    {
        get => _useCustomFrequency;
        set
        {
            if (_useCustomFrequency == value)
                return;
            _useCustomFrequency = value;
            if (!value)
                _customFrequencyMhz = DefaultFrequencyMhz;
            RefreshClockScalingState();
        }
    }

    /// <summary>User-specified frequency in MHz (any finite positive <see cref="double"/>, e.g. 0.1, 1.0, 1000, 10000).</summary>
    public double CustomFrequencyMhz
    {
        get => _customFrequencyMhz;
        set
        {
            if (!(value > 0.0) || double.IsNaN(value) || double.IsInfinity(value))
                throw new ArgumentOutOfRangeException(nameof(value), "Frequency in MHz must be a finite positive number.");
            if (Math.Abs(_customFrequencyMhz - value) < 1e-12)
                return;
            _customFrequencyMhz = value;
            RefreshClockScalingState();
        }
    }

    /// <summary>Effective target clock frequency in MHz (<see cref="CustomFrequencyMhz"/> when <see cref="UseCustomFrequency"/> is true, otherwise <see cref="DefaultFrequencyMhz"/>).</summary>
    public double FrequencyMhz => _useCustomFrequency ? _customFrequencyMhz : DefaultFrequencyMhz;

    /// <summary>Controls whether custom MHz scales only the active CPU or the entire machine in lockstep.</summary>
    public ClockScalingMode ClockScalingMode
    {
        get => _clockScalingMode;
        set
        {
            if (value is not (ClockScalingMode.CpuOnly or ClockScalingMode.WholeMachine))
                throw new ArgumentOutOfRangeException(nameof(value));
            if (_clockScalingMode == value)
                return;
            _clockScalingMode = value;
            RefreshClockScalingState();
        }
    }

    /// <summary>Ratio of <see cref="FrequencyMhz"/> to <see cref="DefaultFrequencyMhz"/> (1.0 at standard PAL/NTSC speed).</summary>
    public double SpeedMultiplier => FrequencyMhz / DefaultFrequencyMhz;

    /// <summary>Base system clock in Hz for the active <see cref="VideoStandard"/> (985,248 PAL or 1,022,727 NTSC).</summary>
    public double CurrentClockFrequency => GetClockFrequency(_videoStandard);

    /// <summary>System cycles per VIC-II frame for the active <see cref="VideoStandard"/> (19,656 PAL or 17,095 NTSC).</summary>
    public int CurrentCyclesPerFrame => _videoStandard == VideoStandard.Ntsc ? NtscCyclesPerFrame : PalCyclesPerFrame;

    /// <summary>Base video refresh rate in Hz for the active <see cref="VideoStandard"/> (~50.125 PAL or ~59.826 NTSC).</summary>
    public double CurrentFrameRate => CurrentClockFrequency / CurrentCyclesPerFrame;

    /// <summary>
    /// Host target frame rate in Hz: equals <see cref="CurrentFrameRate"/> in <see cref="ClockScalingMode.CpuOnly"/>
    /// mode, and scales by <see cref="SpeedMultiplier"/> in <see cref="ClockScalingMode.WholeMachine"/> mode.
    /// </summary>
    public double TargetFrameRate =>
        _clockScalingMode == ClockScalingMode.WholeMachine
            ? CurrentFrameRate * SpeedMultiplier
            : CurrentFrameRate;

    private void RefreshClockScalingState()
    {
        CpuCycleAccumulator = 0.0;
        double mult = SpeedMultiplier;
        IsCpuFrequencyScaled = _useCustomFrequency
            && _clockScalingMode == ClockScalingMode.CpuOnly
            && Math.Abs(mult - 1.0) > 1e-9;
        CpuRatio = mult >= MinimumLeadRatio ? Math.Round(mult * (1 << 20)) / (1 << 20) : mult;

        if (Audio is not null)
        {
            double audioClock = _clockScalingMode == ClockScalingMode.WholeMachine
                ? FrequencyMhz * 1_000_000.0
                : CurrentClockFrequency;
            Audio.SetClockFrequency(audioClock);
        }
        OnClockSettingsChanged();
    }

    /// <summary>Hook for derived machines when clock/scaling parameters change.</summary>
    protected virtual void OnClockSettingsChanged() { }

    /// <summary>The 1541 DOS ROM of the machine's ROM set, or null when there is none.</summary>
    protected abstract byte[]? DriveRom { get; }

    #region Clocking

    /// <summary>Advances the whole machine by one system cycle.</summary>
    public abstract void Clock();

    /// <summary>One system cycle of a CPU that does <paramref name="ratio"/> cycles in it.</summary>
    private protected void ClockScaledCpu(double ratio)
    {
        CpuCycleAccumulator += ratio;
        double maxCap = Math.Max(16.0, ratio * MaxDueCycles);
        if (CpuCycleAccumulator > maxCap)
            CpuCycleAccumulator = maxCap;

        long due = (long)CpuCycleAccumulator;
        if (due <= 0)
            return;

        if (due == 1 || !Cpu.Rdy)
        {
            CpuCycleAccumulator -= 1.0;
            Cpu.Clock();
            return;
        }

        long ran = Cpu.RunCyclesAtLeast(due);
        CpuCycleAccumulator -= ran > 0 ? ran : 1.0;
    }

    /// <summary>While the VIC holds the CPU, its cycles collect up to those of this number of system cycles.</summary>
    private const double MaxDueCycles = 64.0;

    /// <summary>The parts of a cycle both machines share: CIA TOD ticks, the 1541 at its own clock, the cycle counter.</summary>
    protected void ClockPeripherals()
    {
        int clockInt = _currentClockInt;
        _todAccumulator += _currentTodHz;
        if (_todAccumulator >= clockInt)
        {
            _todAccumulator -= clockInt;
            Cia1.TodTick();
            Cia2.TodTick();
        }

        if (Drive is { } drive)
        {
            _driveAccumulator += DriveClockInt;
            while (_driveAccumulator >= clockInt)
            {
                _driveAccumulator -= clockInt;
                drive.Clock();
            }
        }

        if (_heldButton is not null && Cycles >= _heldUntil) ReleaseHeldButton();
        if (_clockedExpansion is { } device)
        {
            device.Clock(clockInt);
            if (device.TakeResetRequest()) _expansionReset = true;
        }

        Cycles++;
    }

    /// <summary>Tells the shared clock code which device is in the expansion port (only a clocked device costs time).</summary>
    protected void ExpansionAttached(ExpansionDevice? device)
    {
        _clockedExpansion = device is { IsClocked: true } ? device : null;
        Cpu.NmiWatcher = device is { WatchesNmi: true } ? device : null;
        _expansionReset = false;
        _heldButton = null;
    }

    /// <summary>Does the reset that a clocked expansion port device asked for. Call it at the start of <see cref="Clock"/>.</summary>
    protected void ExpansionResetIfAsked()
    {
        if (!_expansionReset) return;
        _expansionReset = false;
        Reset(hard: false);
    }

    /// <summary>
    /// Presses or releases a button of the device in the expansion port (<see cref="ExpansionDevice.Buttons"/>).
    /// A reset button resets the machine at once. Call it on the emulation thread. Throws
    /// <see cref="InvalidOperationException"/> with an empty port and <see cref="ArgumentException"/> for an
    /// unknown button.
    /// </summary>
    public void SetExpansionButton(string id, bool pressed)
    {
        var device = Expansion ?? throw new InvalidOperationException("There is nothing in the expansion port.");
        device.SetButton(id, pressed);
        if (device.TakeResetRequest()) Reset(hard: false);
    }

    /// <summary>
    /// Presses a button of the device in the expansion port and releases it after <paramref name="holdCycles"/>
    /// system cycles (default: about one frame), as a finger does. A button that is held from an earlier call is
    /// released first.
    /// </summary>
    public void PressExpansionButton(string id, int holdCycles = 20000)
    {
        ReleaseHeldButton();
        SetExpansionButton(id, true);
        _heldButton = id;
        _heldUntil = Cycles + Math.Max(1, holdCycles);
    }

    private void ReleaseHeldButton()
    {
        string? id = _heldButton;
        _heldButton = null;
        if (id is not null && Expansion is { } device && ButtonExists(device, id)) SetExpansionButton(id, false);
    }

    private static bool ButtonExists(ExpansionDevice device, string id)
    {
        foreach (var button in device.Buttons)
            if (button.Id == id) return true;
        return false;
    }

    /// <summary>Runs until the VIC completes the current frame. Returns the number of cycles executed.</summary>
    public int RunFrame()
    {
        FrameDone = false;
        int n = RunFrameCycles();
        FrameDone = false;
        Frames++;
        ServiceTypeAhead();
        ServiceAutostart();
        return n;
    }

    /// <summary>
    /// <see cref="RunFrame()"/> for debuggers: runs towards the end of the current frame and asks
    /// <paramref name="guard"/> before every cycle whether to stop. Returns true when the frame was completed (the
    /// frame counter, the type-ahead and the autostart helper are serviced exactly as <see cref="RunFrame()"/> does)
    /// and false when the guard stopped the machine first; the next call then carries on inside the same frame, so
    /// nothing is counted twice. A frame that single <see cref="Clock"/> calls completed is closed by the next call.
    /// </summary>
    public bool RunFrame(ExecutionGuard guard)
    {
        if (guard is null) throw new ArgumentNullException(nameof(guard));
        while (!FrameDone)
        {
            if (guard.BeforeCycle())
                return false;
            Clock();
        }
        FrameDone = false;
        Frames++;
        ServiceTypeAhead();
        ServiceAutostart();
        return true;
    }

    /// <summary>Runs the rest of the frame for <see cref="RunFrame()"/> and returns the number of cycles.</summary>
    protected virtual int RunFrameCycles() => RunFrameLagging();

    /// <summary>Runs the given number of cycles.</summary>
    public void RunCycles(long cycles)
    {
        for (long i = 0; i < cycles; i++)
            Clock();
    }

    /// <summary>True when the next cycle starts a new instruction on the active CPU.</summary>
    public virtual bool AtInstructionBoundary => Cpu.AtInstructionBoundary;

    /// <summary>Runs whole instructions until the active CPU is at an instruction boundary again (at least one cycle).</summary>
    public int StepInstruction()
    {
        int n = 0;
        do
        {
            Clock();
            n++;
        } while (!AtInstructionBoundary && n < 100_000);
        return n;
    }

    /// <summary>Resets the machine. A hard reset (power cycle) also clears RAM to the power-on pattern.</summary>
    public abstract void Reset(bool hard = false);

    /// <summary>Called by the machine's own reset after the chips were reset.</summary>
    protected void ResetCommon()
    {
        CpuCycleAccumulator = 0.0;
        Drive?.Reset();
        Keyboard.ReleaseAll();
        _typeAhead.Clear();
        _injectWhenReady = null;
        Autostart = AutostartState.Idle;
    }

    #endregion

    #region Peripherals

    /// <summary>The device in the expansion port: a <see cref="Cartridge"/>, a device of your own, or null.</summary>
    public abstract ExpansionDevice? Expansion { get; }

    /// <summary>
    /// Plugs a device into the expansion port, replacing whatever is there (null leaves the port empty). The memory
    /// map follows its lines at once and it takes part from the next cycle; nothing is reset, so a device with a ROM
    /// that should start needs a <see cref="Reset"/> as well (as when it is plugged in with the power off). See
    /// docs/ARCHITECTURE.md, "Expansion port".
    /// </summary>
    public abstract void AttachExpansion(ExpansionDevice? device);

    /// <summary>
    /// For code that restores the fields of the machine from outside (a machine state): connects the device that
    /// is now in the expansion port to the memory map again. Nothing else changes.
    /// </summary>
    public abstract void ReconnectExpansion();

    /// <summary>Plugs a cartridge into the expansion port (null removes it). A reset is needed to start it.</summary>
    public void AttachCartridge(Cartridge? cartridge) => AttachExpansion(cartridge);

    /// <summary>
    /// Connects a 1541 drive (device 8 by default) using the ROM from the ROM set. Returns the drive.
    /// Throws if the ROM set has no 1541 ROM.
    /// </summary>
    public Drive1541 AttachDrive(int deviceNumber = 8)
    {
        var rom = DriveRom ?? throw new InvalidOperationException("No 1541 ROM available in the ROM set");
        Drive?.Detach();
        Drive = new Drive1541(rom, Iec, deviceNumber);
        Drive.Reset();
        return Drive;
    }

    public void DetachDrive()
    {
        Drive?.Detach();
        Drive = null;
    }

    #endregion

    #region Memory access for tools

    /// <summary>
    /// Called for every CPU write that reaches the I/O area (the VIC-II, SID, colour RAM, the CIAs, the expansion
    /// port and on a C128 the MMU and VDC), with the full address and the value, before the chip sees it. For
    /// debuggers: a trace of SID or VIC register writes. Null costs one branch per I/O write.
    /// </summary>
    public abstract Action<ushort, byte>? IoWriteObserver { get; set; }

    /// <summary>Reads the CPU address space without side effects (for debuggers).</summary>
    public abstract byte PeekMemory(ushort address);

    /// <summary>
    /// The byte that a CPU write to this address would replace (for debuggers that show memory before and after):
    /// the RAM under a ROM, the last value written to a write-only SID register, else <see cref="PeekMemory"/>.
    /// </summary>
    public abstract byte PeekWriteTarget(ushort address);

    /// <summary>Writes through the CPU address space, with the side effects a CPU write has (memory editors).</summary>
    public abstract void WriteMemory(ushort address, byte value);

    /// <summary>The main RAM (bank 0 on the C128), for viewers and program injection.</summary>
    public abstract byte[] Ram { get; }

    /// <summary>The color RAM nibbles (1K on the C64, 2 x 1K on the C128).</summary>
    public abstract byte[] ColorRam { get; }

    /// <summary>The VIC's view of memory (the current 16K bank).</summary>
    public abstract IVicMemory VicMemory { get; }

    /// <summary>VIC bank (0..3) selected through CIA 2.</summary>
    public abstract int VicBank { get; }

    /// <summary>Address of the video matrix (screen RAM) in CPU address space, from the VIC bank and $D018.</summary>
    public int ScreenAddress => (VicBank << 14) | ((Vic.Peek(0x18) & 0xF0) << 6);

    #endregion

    #region Screen helpers

    /// <summary>Returns the 25 lines of 40 characters currently in the VIC's screen memory, converted from screen codes to ASCII.</summary>
    public virtual string GetScreenText()
    {
        int matrix = (Vic.Peek(0x18) & 0xF0) << 6;
        var memory = VicMemory;
        var sb = new StringBuilder(25 * 41);
        var line = new char[40];
        for (int row = 0; row < 25; row++)
        {
            int len = 0;
            for (int col = 0; col < 40; col++)
            {
                // Reverse-video bit ignored; trailing spaces trimmed so callers can match line by line.
                char c = Petscii.ScreenCodeToAscii((byte)(memory.PeekVic((matrix + row * 40 + col) & 0x3FFF) & 0x7F));
                line[col] = c;
                if (c != ' ') len = col + 1;
            }
            sb.Append(line, 0, len).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>True when the BASIC "READY." prompt is on screen and the KERNAL is waiting for input.</summary>
    public virtual bool IsBasicReady()
    {
        return GetScreenText().Contains("READY.", StringComparison.Ordinal) && ReadRam(KeyboardCountAddress) == 0;
    }

    /// <summary>Runs frames until BASIC is ready or the frame budget is exhausted. Returns true when ready.</summary>
    public bool WaitForBasicReady(int maxFrames = 300)
    {
        for (int i = 0; i < maxFrames; i++)
        {
            RunFrame();
            if (IsBasicReady()) return true;
        }
        return IsBasicReady();
    }

    #endregion

    #region Typing and program injection

    /// <summary>Address of the KERNAL keyboard buffer (C64: $0277; C128: $034A).</summary>
    protected abstract int KeyboardBufferAddress { get; }
    /// <summary>Address of the keyboard buffer count (C64: $C6; C128: $D0).</summary>
    protected abstract int KeyboardCountAddress { get; }
    /// <summary>Address of the keyboard buffer size (C64: $0289; C128: $0A20).</summary>
    protected abstract int KeyboardMaxAddress { get; }

    /// <summary>Reads a byte of the KERNAL's RAM (bank 0) directly.</summary>
    protected abstract byte ReadRam(int address);
    /// <summary>Writes a byte of the KERNAL's RAM (bank 0) directly.</summary>
    protected abstract void WriteRam(int address, byte value);

    /// <summary>
    /// Types text as if entered on the keyboard, using the KERNAL keyboard buffer. The text is queued and fed a
    /// few characters per frame; '\n' produces RETURN. Uppercase/lowercase are mapped to PETSCII so that BASIC
    /// commands can be typed in either case.
    /// </summary>
    public void TypeText(string text)
    {
        foreach (var b in Petscii.AsciiToKeyboardBuffer(text))
            _typeAhead.Enqueue(b);
        ServiceTypeAhead();
    }

    /// <summary>Number of characters still waiting to be typed.</summary>
    public int PendingTypeAhead => _typeAhead.Count;

    private void ServiceTypeAhead()
    {
        if (_injectWhenReady is not null && IsBasicReady())
        {
            var inject = _injectWhenReady;
            _injectWhenReady = null;
            inject();
        }
        if (_typeAhead.Count == 0) return;
        int count = ReadRam(KeyboardCountAddress);
        int max = Math.Min((int)ReadRam(KeyboardMaxAddress), 10);
        if (max == 0) max = 10;
        int buffer = KeyboardBufferAddress;
        while (count < max && _typeAhead.Count > 0)
        {
            WriteRam(buffer + count, _typeAhead.Dequeue());
            count++;
        }
        WriteRam(KeyboardCountAddress, (byte)count);
    }

    /// <summary>State of the disk autostart helper.</summary>
    public enum AutostartState { Idle, WaitingForBasic, Loading, WaitingForRun, Done, Failed }

    /// <summary>Progress of <see cref="AutostartFromDisk"/>.</summary>
    public AutostartState Autostart { get; private set; } = AutostartState.Idle;
    private string _autostartFile = "*";
    private int _autostartFrames;

    /// <summary>
    /// Types LOAD"file",8,1 as soon as BASIC is ready, waits for the load to finish (READY. after LOADING)
    /// and then types RUN. Progress can be observed through <see cref="Autostart"/>; the helper is serviced at the
    /// end of every frame.
    /// </summary>
    public void AutostartFromDisk(string file = "*")
    {
        _autostartFile = file;
        _autostartFrames = 0;
        Autostart = AutostartState.WaitingForBasic;
    }

    public void CancelAutostart() => Autostart = AutostartState.Idle;

    private void ServiceAutostart()
    {
        switch (Autostart)
        {
            case AutostartState.WaitingForBasic:
                if (IsBasicReady())
                {
                    TypeText($"LOAD\"{_autostartFile}\",8,1\n");
                    Autostart = AutostartState.Loading;
                    _autostartFrames = 0;
                }
                break;
            case AutostartState.Loading:
            {
                _autostartFrames++;
                var screen = GetScreenText();
                int loading = screen.IndexOf("LOADING", StringComparison.Ordinal);
                if (screen.Contains("?FILE NOT FOUND", StringComparison.Ordinal) || screen.Contains("DEVICE NOT PRESENT", StringComparison.Ordinal))
                {
                    Autostart = AutostartState.Failed;
                }
                else if (loading >= 0 && screen.IndexOf("READY.", loading, StringComparison.Ordinal) >= 0 && ReadRam(KeyboardCountAddress) == 0)
                {
                    Autostart = AutostartState.WaitingForRun;
                    _autostartFrames = 0;
                }
                else if (_autostartFrames > 50 * 120) // two minutes: give up
                {
                    Autostart = AutostartState.Failed;
                }
                break;
            }
            case AutostartState.WaitingForRun:
                // A few frames of grace so the KERNAL has returned to the input loop.
                if (++_autostartFrames >= 5)
                {
                    TypeText("RUN\n");
                    Autostart = AutostartState.Done;
                }
                break;
        }
    }

    /// <summary>
    /// Loads a program into RAM the way LOAD"...",8 would (BASIC pointers updated) and optionally starts it
    /// with RUN (BASIC programs) or SYS (machine code). If BASIC is not ready yet, the injection is deferred
    /// until the READY prompt appears.
    /// </summary>
    public void InjectProgram(PrgFile program, bool run = true)
    {
        void DoInject()
        {
            int load = program.LoadAddress;
            for (int i = 0; i < program.Data.Length; i++)
                WriteRam((load + i) & 0xFFFF, program.Data[i]);
            SetBasicPointers(load, load + program.Data.Length);
            if (run)
                TypeText(load == BasicStart ? "RUN\n" : $"SYS{load}\n");
        }

        if (IsBasicReady())
            DoInject();
        else
            _injectWhenReady = DoInject;
    }

    /// <summary>Start of BASIC program text (C64: $0801; C128: $1C01).</summary>
    public abstract int BasicStart { get; }

    /// <summary>Updates the BASIC pointers after a program was placed at <paramref name="start"/>..<paramref name="end"/> (exclusive).</summary>
    protected abstract void SetBasicPointers(int start, int end);

    #endregion
}
