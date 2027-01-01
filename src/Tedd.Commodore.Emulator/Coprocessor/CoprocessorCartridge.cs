using System;
using System.Collections.Generic;
using System.Text;
using Tedd.Commodore.Emulator.C64;

namespace Tedd.Commodore.Emulator.Coprocessor;

/// <summary>
/// A cartridge with its own processor: a RISC-V microcontroller (RV32IMA, see <see cref="RiscVCore"/>) with up to
/// 240 MHz, 64 MiB of RAM and two cores in the default limits, which is what an ESP32 class module on a cartridge
/// board gives. The C64 sees only what such a board can put on the expansion port: registers in I/O 1
/// ($DE00-$DE3F), a 256 byte window into the co-processor RAM in I/O 2 ($DF00-$DFFF), the ROML and ROMH windows
/// (cartridge ROM or co-processor RAM, read only), the EXROM and GAME lines, IRQ and NMI. The co-processor cannot
/// write the RAM of the C64. docs/COPROCESSOR.md has the register maps of both sides.
/// <para>
/// Time: the co-processor runs on the emulation thread, locked to the system clock of the computer. Each system
/// cycle gives it frequency / system clock instructions for each core (about 244 at 240 MHz on a PAL machine);
/// the cores take turns in slices of <see cref="Slice"/> instructions. The same program gives the same result and
/// the same cycle counts in every run. A core that waits for an interrupt (WFI) costs no host time; two cores in
/// busy loops at 240 MHz need more host time than real time gives.
/// </para>
/// </summary>
public sealed class CoprocessorCartridge : ExpansionDevice
{
    /// <summary>CRT hardware type of this cartridge ("RV"). The number is private: other emulators do not know it.</summary>
    public const int CrtHardwareType = 0x5256;

    /// <summary>Start of the registers in the address space of the co-processor.</summary>
    public const uint MmioBase = 0xF0000000;

    /// <summary>The cores take turns after this many instructions.</summary>
    public const int Slice = 32;

    /// <summary>Bit in a window register: the window shows co-processor RAM (else cartridge ROM).</summary>
    public const int WindowRam = 0x8000;
    /// <summary>Bit in a window register: nothing is on the bus.</summary>
    public const int WindowOff = 0x4000;

    private const int ConsoleLimit = 65536;

    private readonly CoprocessorSpec _spec;
    private readonly CoprocessorMemory _memory;
    private readonly RiscVCore[] _cores;
    private readonly ulong[] _timeCompare;
    private readonly byte[] _toProcessor = new byte[16];
    private readonly byte[] _toComputer = new byte[16];
    private readonly List<byte> _console = new();

    private bool _run, _irqEnable, _nmiEnable;
    private bool _requestPending;      // the C64 signalled the co-processor
    private bool _responsePending;     // the co-processor signalled the C64
    private uint _pointer;
    private int _windowL, _windowH;
    private uint _io2Address;
    private bool _io2Enable;
    private bool _exrom, _game;
    private long _accumulator;
    private long _time;
    private long _idleTicks;
    private int _systemClockHz = 985248;
    private uint _softwarePending;
    private readonly ExpansionButton[] _buttons;
    private byte _buttonLevel;         // bit n: button n is down
    private byte _buttonLatch;         // bit n: button n went down and the firmware did not acknowledge

    public CoprocessorCartridge(CoprocessorSpec spec, string name = "co-processor", CoprocessorLimits? limits = null)
        : base(name)
    {
        if (spec is null) throw new ArgumentNullException(nameof(spec));
        spec.Validate(limits);
        _spec = spec.Clone();
        _memory = new CoprocessorMemory((uint)_spec.RamBytes);
        _cores = new RiscVCore[_spec.Cores];
        for (int i = 0; i < _cores.Length; i++) _cores[i] = new RiscVCore(this, _memory, i);
        _timeCompare = new ulong[_cores.Length];
        _buttons = new ExpansionButton[_spec.Buttons.Count];
        for (int i = 0; i < _buttons.Length; i++)
        {
            var b = _spec.Buttons[i];
            _buttons[i] = new ExpansionButton(b.Id, b.Label, b.Action switch
            {
                CoprocessorButtonAction.Reset => ExpansionButtonKind.Reset,
                CoprocessorButtonAction.Nmi => ExpansionButtonKind.Freeze,
                _ => ExpansionButtonKind.Input,
            });
        }
        Reset(hard: true);
    }

    /// <summary>The configuration (do not change it).</summary>
    public CoprocessorSpec Spec => _spec;

    /// <summary>The RAM of the co-processor.</summary>
    public CoprocessorMemory Memory => _memory;

    public IReadOnlyList<RiscVCore> Cores => _cores;

    /// <summary>True when the processor is not held in reset (RUN bit).</summary>
    public bool Running => _run;

    /// <summary>Clock periods of the co-processor since it started.</summary>
    public long Time => _time;

    /// <summary>Clock periods, summed over the cores, in which a core executed nothing (stopped, waiting or faulted).</summary>
    public long IdleTicks => _idleTicks;

    /// <summary>True: the C64 signalled the co-processor and the co-processor has not acknowledged.</summary>
    public bool RequestPending => _requestPending;

    /// <summary>True: the co-processor signalled the C64 and the C64 has not acknowledged.</summary>
    public bool ResponsePending => _responsePending;

    /// <summary>The 16 bytes the C64 writes at $DE00-$DE0F.</summary>
    public ReadOnlySpan<byte> ToProcessor => _toProcessor;

    /// <summary>The 16 bytes the C64 reads at $DE10-$DE1F.</summary>
    public ReadOnlySpan<byte> ToComputer => _toComputer;

    public override bool IsClocked => true;

    /// <inheritdoc />
    public override IReadOnlyList<ExpansionButton> Buttons => _buttons;

    /// <summary>Bit n: button n is down.</summary>
    public byte ButtonLevels => _buttonLevel;

    /// <summary>Bit n: button n went down and the firmware did not acknowledge it.</summary>
    public byte ButtonLatch => _buttonLatch;

    /// <inheritdoc />
    public override void SetButton(string id, bool pressed)
    {
        int n = Array.FindIndex(_buttons, b => b.Id == id);
        if (n < 0) base.SetButton(id, pressed);
        byte bit = (byte)(1 << n);
        bool was = (_buttonLevel & bit) != 0;
        if (was == pressed) return;
        if (pressed)
        {
            _buttonLevel |= bit;
            _buttonLatch |= bit;
            if (_spec.Buttons[n].Action == CoprocessorButtonAction.Reset) PulseReset();
        }
        else
        {
            _buttonLevel &= (byte)~bit;
        }
        UpdateExternal();
        UpdateLines();
    }

    private bool NmiButtonDown
    {
        get
        {
            for (int i = 0; i < _buttons.Length; i++)
                if ((_buttonLevel >> i & 1) != 0 && _spec.Buttons[i].Action == CoprocessorButtonAction.Nmi) return true;
            return false;
        }
    }

    // The external interrupt of the cores: a signal from the C64 or a button that went down.
    private bool ExternalPending => _requestPending || _buttonLatch != 0;

    private void UpdateExternal()
    {
        bool on = ExternalPending;
        foreach (var core in _cores) core.SetPending(RiscVCore.InterruptExternal, on);
    }

    #region Start and stop

    public override void Reset(bool hard)
    {
        if (hard) _memory.Clear();
        Array.Clear(_toProcessor, 0, 16);
        Array.Clear(_toComputer, 0, 16);
        _irqEnable = _nmiEnable = false;
        _requestPending = _responsePending = false;
        _buttonLatch = 0;
        _pointer = 0;
        _io2Address = 0;
        _io2Enable = false;
        _exrom = _spec.Exrom;
        _game = _spec.Game;
        _windowL = _spec.C64Rom.Length >= 8192 ? 0 : WindowOff;
        _windowH = _spec.C64Rom.Length >= 16384 ? 1 : WindowOff;
        ApplyMap();
        UpdateLines();
        _run = false;
        foreach (var core in _cores) core.Reset();
        if (_spec.AutoStart) Start();
    }

    /// <summary>
    /// Starts the processor as after its reset: the firmware is copied into RAM (other RAM keeps its content),
    /// core 0 starts at the entry address with the stack pointer at the top of RAM, the other cores are stopped.
    /// </summary>
    public void Start()
    {
        _memory.Write(_spec.LoadAddress, _spec.Firmware);
        _time = 0;
        _accumulator = 0;
        _idleTicks = 0;
        _softwarePending = 0;
        for (int i = 0; i < _cores.Length; i++)
        {
            _cores[i].Reset();
            _timeCompare[i] = ulong.MaxValue;
        }
        _cores[0].Start(_spec.EntryAddress, (uint)_spec.RamBytes);
        _cores[0].SetPending(RiscVCore.InterruptExternal, ExternalPending);
        _run = true;
    }

    /// <summary>Holds the processor in reset.</summary>
    public void Stop()
    {
        _run = false;
        foreach (var core in _cores) core.State = RiscVCoreState.Stopped;
    }

    #endregion

    #region Time

    public override void Clock(int systemClockHz)
    {
        _systemClockHz = systemClockHz;
        if (_run)
        {
            _accumulator += _spec.FrequencyHz;
            if (_accumulator >= systemClockHz)
            {
                int ticks = (int)(_accumulator / systemClockHz);
                _accumulator -= (long)ticks * systemClockHz;
                Advance(ticks);
            }
        }
        // RAM that the C64 sees through a window changed (a store of a core, the data port, the I/O 2 window, a
        // tool): tell the computer that the map changed, so that the 6510 core drops code it compiled from it.
        if (_memory.WatchHit) ApplyMap();
    }

    /// <summary>Advances the co-processor by a number of clock periods (all cores).</summary>
    public void Advance(int ticks)
    {
        long t = _time, end = t + ticks;
        var cores = _cores;
        bool idle = true;
        for (int i = 0; i < cores.Length; i++)
        {
            var core = cores[i];
            if (core.State == RiscVCoreState.Running ||
                (core.State == RiscVCoreState.Waiting && (core.WakePending || _timeCompare[i] < (ulong)end)))
            {
                idle = false;
                break;
            }
        }
        if (idle)
        {
            _time = end;
            _idleTicks += (long)ticks * cores.Length;
            return;
        }

        while (t < end)
        {
            int slice = (int)Math.Min(Slice, end - t);
            for (int i = 0; i < cores.Length; i++)
            {
                var core = cores[i];
                if (core.State == RiscVCoreState.Stopped || core.State == RiscVCoreState.Fault)
                {
                    _idleTicks += slice;
                    continue;
                }
                ulong compare = _timeCompare[i];
                int first = 0;
                if ((core.Mip & RiscVCore.InterruptTimer) == 0)
                {
                    if (compare <= (ulong)t) core.SetPending(RiscVCore.InterruptTimer, true);
                    else if (compare < (ulong)(t + slice))
                    {
                        // The timer expires inside this slice: run up to that moment, then set the interrupt.
                        first = (int)((long)compare - t);
                        _time = t;
                        core.TimeBase = t;
                        _idleTicks += first - core.Run(first);
                        core.SetPending(RiscVCore.InterruptTimer, true);
                    }
                }
                _time = t + first;
                core.TimeBase = t + first;
                _idleTicks += slice - first - core.Run(slice - first);
            }
            t += slice;
        }
        _time = end;
    }

    /// <summary>
    /// For a debugger: executes up to <paramref name="instructions"/> instructions on one core only and returns how
    /// many were executed. The co-processor time and the other cores do not advance, thus the timing of the run
    /// that follows differs from a run without this step.
    /// </summary>
    public int Step(int core, int instructions)
    {
        var c = _cores[core];
        c.TimeBase = _time;
        return c.Run(instructions);
    }

    #endregion

    #region The C64 side

    private void UpdateLines()
    {
        SetLines(_exrom, _game);
        Irq = _responsePending && _irqEnable;
        Nmi = (_responsePending && _nmiEnable) || NmiButtonDown;
    }

    private void ApplyMap()
    {
        Map(_windowL, out var l, out int lo);
        Map(_windowH, out var h, out int ho);
        MapRomL(l, lo);
        MapRomH(h, ho);
        _memory.Watch(RamUnit(_windowL), RamUnit(_windowH));
        _memory.WatchHit = false;
    }

    private static int RamUnit(int window) => (window & (WindowRam | WindowOff)) == WindowRam ? window & 0x1FFF : -1;

    private void Map(int window, out byte[]? data, out int offset)
    {
        data = null;
        offset = 0;
        if ((window & WindowOff) != 0) return;
        long address = (long)(window & 0x1FFF) * 8192;
        if ((window & WindowRam) != 0)
        {
            if (address + 8192 > _memory.Size) return;
            data = _memory.Page((int)(address >> 16));
            offset = (int)(address & 0xFFFF);
        }
        else if (address + 8192 <= _spec.C64Rom.Length)
        {
            data = _spec.C64Rom;
            offset = (int)address;
        }
    }

    private void SetRequest(bool on)
    {
        _requestPending = on;
        UpdateExternal();
    }

    private byte Register(int r, bool sideEffects)
    {
        if (r < 0x10) return _toProcessor[r];
        if (r < 0x20) return _toComputer[r - 0x10];
        switch (r)
        {
            case 0x20: return (byte)((_run ? 1 : 0) | (_irqEnable ? 2 : 0) | (_nmiEnable ? 4 : 0));
            case 0x21:
            {
                bool idle = true, fault = false;
                foreach (var core in _cores)
                {
                    if (core.State == RiscVCoreState.Running) idle = false;
                    if (core.State == RiscVCoreState.Fault) fault = true;
                }
                return (byte)((_responsePending ? 1 : 0) | (_requestPending ? 2 : 0) | (idle ? 0x40 : 0) | (fault ? 0x80 : 0));
            }
            case 0x22:
            {
                byte value = _pointer < _memory.Size ? _memory.Read8(_pointer) : (byte)0xFF;
                if (sideEffects) _pointer++;
                return value;
            }
            case 0x24: case 0x25: case 0x26: case 0x27: return (byte)(_pointer >> (8 * (r - 0x24)));
            case 0x28: return (byte)_windowL;
            case 0x29: return (byte)(_windowL >> 8);
            case 0x2A: return (byte)_windowH;
            case 0x2B: return (byte)(_windowH >> 8);
            case 0x2C: return (byte)(_io2Address >> 8);
            case 0x2D: return (byte)(_io2Address >> 16);
            case 0x2E: return (byte)(_io2Address >> 24);
            case 0x2F: return (byte)(_io2Enable ? 1 : 0);
            case 0x30: return (byte)((_exrom ? 1 : 0) | (_game ? 2 : 0));
            case 0x31: return _buttonLevel;
            case 0x32: return (byte)_buttons.Length;
            case 0x34: case 0x35: case 0x36: case 0x37: return (byte)(_spec.FrequencyHz >> (8 * (r - 0x34)));
            case 0x38: return (byte)'R';
            case 0x39: return (byte)'V';
            case 0x3A: return (byte)'3';
            case 0x3B: return (byte)'2';
            case 0x3C: return 1;                                   // version of the interface
            case 0x3D: return (byte)_cores.Length;
            case 0x3E: return (byte)(_memory.Size >> 16);          // RAM in 64 KiB units
            case 0x3F: return (byte)(_memory.Size >> 24);
            default: return 0;
        }
    }

    public override byte? ReadIo(ushort address) => Io(address, true);

    public override byte? PeekIo(ushort address) => Io(address, false);

    private byte? Io(ushort address, bool sideEffects)
    {
        if (address >= 0xDF00)
        {
            if (!_io2Enable) return null;
            uint a = _io2Address + (uint)(address & 0xFF);
            return a < _memory.Size ? _memory.Read8(a) : (byte)0xFF;
        }
        int r = address & 0xFF;
        return r < 0x40 ? Register(r, sideEffects) : (byte?)null;
    }

    public override void WriteIo(ushort address, byte value)
    {
        if (address >= 0xDF00)
        {
            if (!_io2Enable) return;
            uint a = _io2Address + (uint)(address & 0xFF);
            if (a < _memory.Size) _memory.Write8(a, value);
            return;
        }
        int r = address & 0xFF;
        if (r < 0x10) { _toProcessor[r] = value; return; }
        switch (r)
        {
            case 0x20:
                _irqEnable = (value & 2) != 0;
                _nmiEnable = (value & 4) != 0;
                if ((value & 1) != 0 && !_run) Start();
                else if ((value & 1) == 0 && _run) Stop();
                UpdateLines();
                break;
            case 0x21:
                if ((value & 1) != 0) _responsePending = false;
                if ((value & 2) != 0) SetRequest(true);
                UpdateLines();
                break;
            case 0x22:
                if (_pointer < _memory.Size) _memory.Write8(_pointer, value);
                _pointer++;
                break;
            case 0x24: case 0x25: case 0x26: case 0x27:
            {
                int shift = 8 * (r - 0x24);
                _pointer = (_pointer & ~(0xFFu << shift)) | ((uint)value << shift);
                break;
            }
            case 0x28: _windowL = (_windowL & 0xFF00) | value; ApplyMap(); break;
            case 0x29: _windowL = (_windowL & 0x00FF) | value << 8; ApplyMap(); break;
            case 0x2A: _windowH = (_windowH & 0xFF00) | value; ApplyMap(); break;
            case 0x2B: _windowH = (_windowH & 0x00FF) | value << 8; ApplyMap(); break;
            case 0x2C: _io2Address = (_io2Address & 0xFFFF0000) | (uint)value << 8; break;
            case 0x2D: _io2Address = (_io2Address & 0xFF00FF00) | (uint)value << 16; break;
            case 0x2E: _io2Address = (_io2Address & 0x00FFFF00) | (uint)value << 24; break;
            case 0x2F: _io2Enable = (value & 1) != 0; break;
            case 0x30:
                _exrom = (value & 1) != 0;
                _game = (value & 2) != 0;
                UpdateLines();
                break;
        }
    }

    #endregion

    #region The co-processor side

    internal void ClearReservations(uint address)
    {
        foreach (var core in _cores) core.ClearReservation(address);
    }

    private uint MmioWord(RiscVCore core, uint offset)
    {
        if (offset < 0x20)
        {
            var source = offset < 0x10 ? _toProcessor : _toComputer;
            int o = (int)(offset & 0x0C);
            return (uint)(source[o] | source[o + 1] << 8 | source[o + 2] << 16 | source[o + 3] << 24);
        }
        if (offset >= 0x80 && offset < 0x80 + 4 * (uint)_cores.Length)
            return (uint)_cores[(offset - 0x80) / 4].State;
        switch (offset)
        {
            case 0x20: return (_requestPending ? 1u : 0) | (_responsePending ? 2u : 0);
            case 0x24: return (_exrom ? 1u : 0) | (_game ? 2u : 0);
            case 0x28: return (uint)_windowL;
            case 0x2C: return (uint)_windowH;
            case 0x30: return _io2Address | (_io2Enable ? 1u : 0);
            case 0x40: return (uint)core.Now;
            case 0x44: return (uint)(core.Now >> 32);
            case 0x48: return (uint)_timeCompare[core.Index];
            case 0x4C: return (uint)(_timeCompare[core.Index] >> 32);
            case 0x50: return _softwarePending;
            case 0x60: return (uint)_spec.FrequencyHz;
            case 0x64: return _memory.Size;
            case 0x68: return (uint)_cores.Length;
            case 0x6C: return (uint)_systemClockHz;
            case 0x70: return (uint)(_buttonLevel | _buttonLatch << 8 | _buttons.Length << 16);
            default: return 0;
        }
    }

    internal bool MmioRead(RiscVCore core, uint address, int size, out uint value)
    {
        value = 0;
        uint offset = address - MmioBase;
        if (address < MmioBase || offset > 0x100 - (uint)size) return false;
        value = MmioWord(core, offset & ~3u) >> (int)(8 * (offset & 3));
        if (size == 1) value &= 0xFF;
        else if (size == 2) value &= 0xFFFF;
        return true;
    }

    internal bool MmioWrite(RiscVCore core, uint address, int size, uint value)
    {
        uint offset = address - MmioBase;
        if (address < MmioBase || offset > 0x100 - (uint)size) return false;
        if (offset < 0x10) return true;                         // the bytes from the C64 are read only
        if (offset < 0x20)
        {
            for (int i = 0; i < size && offset + i < 0x20; i++) _toComputer[offset - 0x10 + i] = (byte)(value >> (8 * i));
            return true;
        }
        if (offset >= 0x80 && offset < 0x80 + 4 * (uint)_cores.Length)
        {
            var target = _cores[(offset - 0x80) / 4];
            if (target != core && target.State != RiscVCoreState.Running && target.State != RiscVCoreState.Waiting && (value & 3) == 0 && value < _memory.Size)
            {
                target.Start(value, 0);
                target.SetPending(RiscVCore.InterruptExternal, ExternalPending);
                _timeCompare[target.Index] = ulong.MaxValue;
            }
            return true;
        }
        switch (offset & ~3u)
        {
            case 0x20:
                if ((value & 1) != 0) SetRequest(false);
                if ((value & 2) != 0) _responsePending = true;
                UpdateLines();
                break;
            case 0x24:
                _exrom = (value & 1) != 0;
                _game = (value & 2) != 0;
                UpdateLines();
                break;
            case 0x28: _windowL = (int)(value & 0xFFFF); ApplyMap(); break;
            case 0x2C: _windowH = (int)(value & 0xFFFF); ApplyMap(); break;
            case 0x30: _io2Address = value & 0xFFFFFF00; _io2Enable = (value & 1) != 0; break;
            case 0x48: SetCompare(core, (_timeCompare[core.Index] & 0xFFFFFFFF00000000) | value); break;
            case 0x4C: SetCompare(core, (_timeCompare[core.Index] & 0x00000000FFFFFFFF) | (ulong)value << 32); break;
            case 0x50: SetSoftware(_softwarePending | value); break;
            case 0x54: SetSoftware(_softwarePending & ~value); break;
            case 0x70:
                _buttonLatch &= (byte)~value;
                UpdateExternal();
                break;
            case 0x74:
                if ((value & 1) != 0) PulseReset();
                break;
            case 0x58:
                if (_console.Count >= ConsoleLimit) _console.RemoveRange(0, ConsoleLimit / 4);
                _console.Add((byte)value);
                break;
        }
        return true;
    }

    private void SetCompare(RiscVCore core, ulong value)
    {
        _timeCompare[core.Index] = value;
        core.SetPending(RiscVCore.InterruptTimer, value <= (ulong)core.Now);
    }

    private void SetSoftware(uint mask)
    {
        _softwarePending = _cores.Length >= 32 ? mask : mask & ((1u << _cores.Length) - 1);
        for (int i = 0; i < _cores.Length; i++)
            _cores[i].SetPending(RiscVCore.InterruptSoftware, (_softwarePending >> i & 1) != 0);
    }

    /// <summary>The text the firmware wrote to the console register (ISO 8859-1), optionally removed from the buffer.</summary>
    public string ReadConsole(bool clear = true)
    {
        var sb = new StringBuilder(_console.Count);
        foreach (byte b in _console) sb.Append((char)b);
        if (clear) _console.Clear();
        return sb.ToString();
    }

    #endregion
}
