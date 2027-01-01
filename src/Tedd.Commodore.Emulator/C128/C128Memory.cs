using System;
using System.Runtime.CompilerServices;
using Tedd.Commodore.Emulator.Audio;
using Tedd.Commodore.Emulator.Bus;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.IO;
using Tedd.Commodore.Emulator.Video;

namespace Tedd.Commodore.Emulator.C128;

/// <summary>
/// The Commodore 128 address space: 128K of RAM in two banks, the C128 and C64 ROMs, the I/O chips, and the
/// <see cref="Mmu8722"/> that decides what the 8502 or the Z80 sees where. The decoding is kept as two 256-entry
/// page tables (read source / write target per 256-byte page) that are rebuilt whenever the MMU, the 8502 port
/// or the cartridge lines change, so a memory access is one table lookup.
/// <para>
/// C128 mode (C128 Programmer's Reference Guide, chapter 13): RAM bank from CR bits 6-7 with the common area
/// (RCR) always taken from bank 0; page 0 and page 1 relocated through the P0/P1 pointers (the target page and
/// the original page exchange places); BASIC low ROM at $4000 (CR bit 1), BASIC high / function ROM / RAM at
/// $8000 (bits 2-3), editor + KERNAL / function ROM / RAM at $C000-$FFFF (bits 4-5), I/O or the character ROM at
/// $D000 (bit 0); the MMU registers at $FF00-$FF04 are visible in every configuration and the 8502 port always
/// at $0000/$0001. Colour RAM has two 1K banks, chosen for the CPU by port bit 0 and for the VIC by bit 1.
/// </para>
/// <para>
/// C64 mode (MCR bit 6): the C64 PLA from the 6510 port lines and the cartridge, using the C64 ROMs and the C64
/// half of the character generator; the MMU registers disappear. The VDC and the VIC-IIe registers stay reachable.
/// </para>
/// <para>
/// Z80 view (VICE's model of the 8722): the Z80 reads its BIOS (the $D000 quarter of the KERNAL ROM) at
/// $0000-$0FFF as long as RAM bank 0 is selected (in bank 1 it sees RAM there), everything else is the 8502 map
/// without the processor port. IN/OUT with an address of $0000-$0FFF reach the RAM under the I/O area ($D000-$DFFF, bank 0),
/// with $D000-$DFFF they reach the I/O chips, other ports read/write memory.
/// </para>
/// </summary>
public sealed class C128Memory : IPagedBus, IVicMemory, IVicSpans
{
    private enum Kind : byte { Ram, Rom, Io, Port, Mmu, Open, RomL }

    /// <summary>128K RAM: bank 0 at 0..$FFFF, bank 1 at $10000..$1FFFF.</summary>
    public readonly byte[] Ram = new byte[0x20000];
    /// <summary>Two 1K colour RAM banks (nibbles).</summary>
    public readonly byte[] ColorRam = new byte[0x800];

    private readonly byte[] _basicLo, _basicHi, _kernal, _char, _c64Basic, _c64Kernal;

    /// <summary>The MMU. Its registers are reached through the I/O area and the $FF00 window.</summary>
    public Mmu8722 Mmu { get; } = new();

    // Chips (attached by the machine after construction)
    public VicII? Vic;
    public Sid6581? Sid;
    public Cia6526? Cia1;
    public Cia6526? Cia2;
    public Vdc8563? Vdc;


    /// <summary>Last value seen on the data bus; returned for open/unmapped reads.</summary>
    public byte LastBusValue;
    /// <summary>Last value written to any SID register (write-only SID registers read this back).</summary>
    public byte LastSidWrite;
    /// <summary>VIC bank (0..3) selected through CIA2 port A (inverted bits 0-1).</summary>
    public int VicBank;
    /// <summary>Cassette sense input (port bit 4): true = no key pressed on the datasette.</summary>
    public bool CassetteSense = true;
    /// <summary>The CAPS LOCK key (port bit 6 reads 0 while it is down).</summary>
    public bool CapsLock;

    /// <summary>Optional hook invoked after non-peek hardware I/O or MMU register reads or writes.</summary>
    internal Action? IoAccessed;

    /// <summary>
    /// The machine, while it lets its chips lag behind the CPU: called before an access that can see or change the
    /// state of a chip.
    /// </summary>
    internal C128? Lagging;

    /// <summary>Optional observer of every CPU write into the I/O area (address, value), called before the chip sees it.</summary>
    public Action<ushort, byte>? IoWriteObserver;

    private ExpansionDevice? _expansion;
    private readonly Action _expansionChanged;
    // The expansion device's ROM windows, taken when the map is rebuilt
    private byte[]? _romL, _romH;
    private int _romLOffset, _romHOffset;

    // 8502 on-chip port ($0000 = DDR, $0001 = data)
    private byte _portDdr, _portData, _portFloating;

    /// <summary>
    /// The page tables for one value of the configuration register (C128 mode) or of the port lines (C64 mode). The
    /// KERNAL and BASIC change that value all the time, so the tables stay until the rest of the layout changes.
    /// </summary>
    private sealed class Map
    {
        // Read source (null = special, see Kinds) and write target (null = special). Biases store
        // targetOffset - (page << 8) so arr[bias + address] needs no low-byte mask.
        public readonly byte[]?[] Read = new byte[256][];
        public readonly int[] ReadBias = new int[256];
        public readonly byte[]?[] Write = new byte[256][];
        public readonly int[] WriteBias = new int[256];
        // The same write targets with the pages that the VIC reads (see SetWriteGuard).
        public readonly byte[]?[] WriteAll = new byte[256][];
        public readonly Kind[] Kinds = new Kind[256];
        // What is behind the special pages 0 and $FF.
        public int Ram0Offset, RamFFBias, RomFFBias;
        public byte[]? RomFF;
        public int Layout = -1;             // _layout at the time when the tables were made
        public int Version;                 // IPagedBus.MapVersion
        public ulong Guard;                 // the guard that is in Write
        public int GuardBase;
    }

    private readonly Map?[] _maps = new Map?[256];
    private Map _map = null!;
    private int _layout;                    // counts the changes that make all maps invalid
    private long _layoutKey = -1;
    private int _mapVersion;

    // The members of _map.
    private byte[]?[] _rd = null!, _wr = null!, _wrAll = null!;
    private int[] _rdBias = null!, _wrBias = null!;
    private Kind[] _kind = null!;
    private int _ram0Off;

    private ulong _guard;
    private int _guardBase;                 // the first page of the VIC bank in the RAM

    byte[]?[] IPagedBus.ReadPages => _rd;
    int[] IPagedBus.ReadBiases => _rdBias;
    byte[]?[] IPagedBus.WritePages => _wr;
    int[] IPagedBus.WriteBiases => _wrBias;
    byte[] IPagedBus.ZeroPageRam => Ram;
    int IPagedBus.ZeroPageOffset => _ram0Off;
    int IPagedBus.MapVersion => _map.Version;
    byte IPagedBus.LastBusValue { get => LastBusValue; set => LastBusValue = value; }
    Action? IPagedBus.IoAccessed { get => IoAccessed; set => IoAccessed = value; }
    private bool _z80Bios;
    private bool _ultimax;
    private int _colorCpu, _colorVic;   // 0 or $400
    private int _charOffset;            // 0 = C64 set, $1000 = C128 set

    public C128Memory(C128RomSet roms)
    {
        _basicLo = roms.BasicLow;
        _basicHi = roms.BasicHigh;
        _kernal = roms.Kernal;
        _char = roms.Char;
        _c64Basic = roms.C64Basic;
        _c64Kernal = roms.C64Kernal;
        Z80View = new Z80Bus(this);
        _expansionChanged = OnExpansionChanged;
        Mmu.Changed += UpdateMap;
        Reset(hard: true);
    }

    /// <summary>The Z80's view of this memory (BIOS at $0000, port I/O).</summary>
    public Z80Bus Z80View { get; }

    internal void ReconnectExpansion()
    {
        _expansion?.Disconnect(_expansionChanged);
        _expansion?.Connect(_expansionChanged);
    }

    /// <summary>
    /// The device in the expansion port (a <see cref="Cartridge"/> or any other <see cref="ExpansionDevice"/>),
    /// null = nothing. The map follows the device's lines and ROM windows from then on.
    /// </summary>
    public ExpansionDevice? Expansion
    {
        get => _expansion;
        set
        {
            if (!ReferenceEquals(value, _expansion))
            {
                _expansion?.Disconnect(_expansionChanged);
                _expansion = value;
                value?.Connect(_expansionChanged);
            }
            OnExpansionChanged();
        }
    }

    /// <summary>The MMU's MCR reads the EXROM and GAME lines, and the C64 mode PLA maps from them.</summary>
    private void OnExpansionChanged()
    {
        Mmu.ExromAsserted = !(_expansion?.Exrom ?? true);
        Mmu.GameAsserted = !(_expansion?.Game ?? true);
        _layout++;
        UpdateMap();
    }

    /// <summary>8502 port data direction register ($0000).</summary>
    public byte PortDdr => _portDdr;
    /// <summary>8502 port data register as written ($0001).</summary>
    public byte PortData => _portData;
    /// <summary>Datasette motor control (bit 5 of $01, active low): true = motor on.</summary>
    public bool CassetteMotor => (PortLevels() & 0x20) == 0;
    /// <summary>True while the Z80 sees its BIOS ROM at $0000-$0FFF.</summary>
    public bool Z80BiosVisible => _z80Bios;

    /// <summary>
    /// Resets the memory subsystem (and the MMU). A hard reset also re-initialises RAM with the power-on pattern
    /// (64 bytes $00 / 64 bytes $FF alternating).
    /// </summary>
    public void Reset(bool hard)
    {
        if (hard)
        {
            for (int i = 0; i < Ram.Length; i++)
                Ram[i] = ((i >> 6) & 1) != 0 ? (byte)0xFF : (byte)0x00;
            for (int i = 0; i < ColorRam.Length; i++)
                ColorRam[i] = (byte)(((i >> 6) & 1) != 0 ? 0x0F : 0x00);
        }
        _portDdr = 0x2F;
        _portData = 0x37;
        _portFloating = 0;
        UpdateFloating();
        VicBank = 0;
        LastBusValue = 0;
        Mmu.Reset();   // raises Changed -> UpdateMap
    }

    #region 8502 port

    private byte PortLevels()
    {
        // Bits 0-2 have pull-ups, bit 4 is the cassette sense, bit 5 (motor) reads 0 as input, bit 6 is the CAPS
        // LOCK key (low while pressed), bits 3 and 7 keep the level last driven on the pin.
        int inputs = 0x07 | (CassetteSense ? 0x10 : 0) | (CapsLock ? 0 : 0x40) | (_portFloating & 0x88);
        return (byte)((_portData & _portDdr) | (inputs & ~_portDdr));
    }

    private void UpdateFloating()
    {
        _portFloating = (byte)(((_portFloating & ~_portDdr) | (_portData & _portDdr)) & 0x88);
    }

    #endregion

    #region Map

    /// <summary>Selects the page tables for the MMU and the 8502 port, and makes them if necessary.</summary>
    private void UpdateMap()
    {
        bool c64 = Mmu.C64Mode;
        byte port = PortLevels();
        _colorCpu = (port & 1) != 0 ? 0 : 0x400;
        int colorVic = (port & 2) != 0 ? 0 : 0x400;
        if (colorVic != _colorVic)
        {
            Lagging?.BeforeVicAccess();
            _colorVic = colorVic;
        }
        _charOffset = c64 ? 0 : C128RomSet.C128CharOffset;

        // Everything that the tables depend on but the index and the expansion port.
        var mmu = Mmu.Registers;
        long layoutKey = mmu[Mmu8722.RegRcr] | (long)mmu[Mmu8722.RegP0L] << 8 | (long)mmu[Mmu8722.RegP0H] << 16
            | (long)mmu[Mmu8722.RegP1L] << 24 | (long)mmu[Mmu8722.RegP1H] << 32 | (c64 ? 0x100L | Mmu.Cr : 0) << 40;
        if (layoutKey != _layoutKey)
        {
            _layoutKey = layoutKey;
            _layout++;
        }

        int index = c64 ? port & 7 : Mmu.Cr;
        Map map = _maps[index] ??= new Map();
        if (ReferenceEquals(map, _map) && map.Layout == _layout) return;
        _map = map;
        _rd = map.Read;
        _rdBias = map.ReadBias;
        _wr = map.Write;
        _wrBias = map.WriteBias;
        _wrAll = map.WriteAll;
        _kind = map.Kinds;
        if (map.Layout != _layout) BuildMap(map, c64, port);
        _ram0Off = map.Ram0Offset;

        // The Z80 BIOS (ROM at $D000) is mapped to $0000-$0FFF while RAM bank 0 is selected, whatever the other
        // configuration bits say (the boot BIOS switches to an all-RAM configuration in its second instruction and
        // keeps executing from ROM); with bank 1 selected the Z80 sees bank 1 RAM there, which is where CP/M
        // keeps its page zero and TPA.
        _z80Bios = !c64 && Mmu.RamBank == 0;
        ApplyGuard();
        Lagging?.AfterMapChange();
    }

    /// <summary>Makes the page tables from the MMU, the 8502 port and the cartridge lines.</summary>
    private void BuildMap(Map map, bool c64, byte port)
    {
        map.Layout = _layout;
        map.Version = ++_mapVersion;
        _romL = _expansion?.RomL;
        _romLOffset = _expansion?.RomLOffset ?? 0;
        _romH = _expansion?.RomH;
        _romHOffset = _expansion?.RomHOffset ?? 0;
        int bank = Mmu.RamBank;

        // RAM everywhere first, honouring the common area (always bank 0).
        for (int p = 0; p < 256; p++)
        {
            int a = p << 8;
            int b = bank == 1 && !Mmu.IsCommon(a) ? 1 : 0;
            SetRam(p, (b << 16) | a);
        }
        // Page 0 / page 1 relocation: the CPU's page 0 goes to the target page and the target page comes back at
        // page 0 (the two exchange places); likewise for page 1.
        Relocate(0, Mmu.Page0, Mmu.Page0Bank);
        Relocate(1, Mmu.Page1, Mmu.Page1Bank);

        if (c64) BuildC64Overlay(port);
        else BuildC128Overlay();

        // The processor port is always at $0000/$0001 (page 0 becomes special, its RAM is kept aside).
        map.Ram0Offset = _rdBias[0];
        _rd[0] = null;
        _wr[0] = null;
        _kind[0] = Kind.Port;

        // The MMU window at $FF00-$FF04 is always visible in C128 mode.
        if (!c64)
        {
            map.RomFF = _kind[0xFF] == Kind.Rom ? _rd[0xFF] : null;
            map.RomFFBias = _rdBias[0xFF];
            map.RamFFBias = _wrBias[0xFF];
            _rd[0xFF] = null;
            _wr[0xFF] = null;
            _kind[0xFF] = Kind.Mmu;
        }

        Array.Copy(_wr, _wrAll, 256);
        map.Guard = 0;
    }

    /// <summary>
    /// Takes pages of the current VIC bank out of the write table (bit 0 = the first page of the bank), so that the
    /// CPU reports a write to them to <see cref="Lagging"/>; 0 puts all pages back. Returns false when the zero page
    /// or the stack is among them: the CPU writes those without the table.
    /// </summary>
    internal bool SetWriteGuard(ulong bankPages)
    {
        int first = (Mmu.VicRamBank << 8) | (VicBank << 6);
        // The VIC sees the character ROM here, which no write changes.
        if ((VicBank & 1) == 0 && !_ultimax) bankPages &= ~0x00000000FFFF0000UL;
        _guard = bankPages;
        _guardBase = first;
        ApplyGuard();
        return !IsGuarded(_ram0Off) && !(_wrAll[1] is not null && IsGuarded(_wrBias[1] + 0x100));
    }

    /// <summary>Brings the write table of the current map in line with the guard.</summary>
    private void ApplyGuard()
    {
        Map map = _map;
        if (_guard == map.Guard && (_guardBase == map.GuardBase || _guard == 0)) return;
        if (map.Guard != 0) Array.Copy(_wrAll, _wr, 256);
        map.Guard = _guard;
        map.GuardBase = _guardBase;
        if (_guard == 0) return;
        for (int page = 1; page < 256; page++)
            if (_wrAll[page] is not null && IsGuarded(_wrBias[page] + (page << 8))) _wr[page] = null;
    }

    /// <summary>True when the VIC can read this byte of <see cref="Ram"/> while the CPU runs.</summary>
    private bool IsGuarded(int offset)
    {
        int page = (offset >> 8) - _guardBase;
        return (uint)page < 64 && (_guard >> page & 1) != 0;
    }

    /// <summary>A write to the RAM that does not go through the page table.</summary>
    private void Store(int offset, byte value)
    {
        if (_guard != 0 && IsGuarded(offset)) Lagging?.BeforeGuardedWrite(offset);
        Ram[offset] = value;
    }

    /// <summary>True when the last value on the data bus decides what a read of this address returns.</summary>
    internal bool IsOpenBus(ushort address) => _kind[address >> 8] is Kind.Open or Kind.Io;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetRam(int page, int ramOffset)
    {
        int bias = ramOffset - (page << 8);
        _rd[page] = Ram;
        _rdBias[page] = bias;
        _wr[page] = Ram;
        _wrBias[page] = bias;
        _kind[page] = Kind.Ram;
    }

    private void Relocate(int cpuPage, int targetPage, int targetBank)
    {
        if (targetPage == cpuPage) return;
        int original = _rdBias[cpuPage] + (cpuPage << 8);  // where the CPU page lived
        SetRam(cpuPage, (targetBank << 16) | (targetPage << 8));
        SetRam(targetPage, original);
    }

    private void SetRom(int firstPage, int pageCount, byte[] rom, int romOffset)
    {
        if ((uint)romOffset > (uint)(rom.Length - (pageCount << 8)))
            throw new ArgumentOutOfRangeException(nameof(romOffset));
        int bias = romOffset - (firstPage << 8);
        for (int i = 0; i < pageCount; i++)
        {
            _rd[firstPage + i] = rom;
            _rdBias[firstPage + i] = bias;
            _kind[firstPage + i] = Kind.Rom;
        }
    }

    /// <summary>An 8K expansion port ROM window, or open bus (writes reach the RAM underneath) when the device has none.</summary>
    private void SetWindow(int firstPage, byte[]? rom, int romOffset)
    {
        if (rom is null) SetSpecial(firstPage, 0x20, Kind.Open, true);
        // A device that watches ROML gets each read of it: no direct pages.
        else if (firstPage == 0x80 && ReferenceEquals(rom, _romL) && _expansion is { WatchesRomL: true })
            SetSpecial(firstPage, 0x20, Kind.RomL, false);
        else SetRom(firstPage, 0x20, rom, romOffset);
    }

    private void SetSpecial(int firstPage, int pageCount, Kind kind, bool writable)
    {
        for (int i = 0; i < pageCount; i++)
        {
            _rd[firstPage + i] = null;
            _kind[firstPage + i] = kind;
            if (!writable) _wr[firstPage + i] = null;
        }
    }

    private void BuildC128Overlay()
    {
        _ultimax = false;
        if (Mmu.BasicLowRom)
            SetRom(0x40, 0x40, _basicLo, 0);
        switch (Mmu.MidRomSelect)
        {
            case 0: SetRom(0x80, 0x40, _basicHi, 0); break;
            case 1: SetSpecial(0x80, 0x40, Kind.Open, true); break;                          // internal function ROM: none fitted
            case 2:   // external function ROM: ROML, then ROMH (ROML again without one)
                SetWindow(0x80, _romL, _romLOffset);
                if (_romH is null) SetWindow(0xA0, _romL, _romLOffset);
                else SetWindow(0xA0, _romH, _romHOffset);
                break;
        }
        switch (Mmu.HighRomSelect)
        {
            case 0:
                SetRom(0xC0, 0x10, _kernal, 0x0000);                                          // editor
                SetRom(0xD0, 0x10, _char, C128RomSet.C128CharOffset);                         // character ROM under I/O
                SetRom(0xE0, 0x20, _kernal, 0x2000);                                          // KERNAL
                break;
            case 1:
                SetSpecial(0xC0, 0x40, Kind.Open, true);
                break;
            case 2:
                SetWindow(0xC0, _romH, _romHOffset);
                SetWindow(0xE0, _romH, _romHOffset);
                break;
        }
        if (Mmu.IoEnabled)
            SetSpecial(0xD0, 0x10, Kind.Io, false);
    }

    private void BuildC64Overlay(byte port)
    {
        bool loram = (port & 1) != 0, hiram = (port & 2) != 0, charen = (port & 4) != 0;
        bool exrom = _expansion?.Exrom ?? true;
        bool game = _expansion?.Game ?? true;
        _ultimax = exrom && !game;

        if (_ultimax)
        {
            SetSpecial(0x10, 0x70, Kind.Open, false);
            SetWindow(0x80, _romL, _romLOffset);
            SetSpecial(0xA0, 0x30, Kind.Open, false);
            SetSpecial(0xD0, 0x10, Kind.Io, false);
            if (_romH is not null) SetRom(0xE0, 0x20, _romH, _romHOffset);
            else SetSpecial(0xE0, 0x20, Kind.Open, false);
            return;
        }

        if (!exrom && loram && hiram)
            SetWindow(0x80, _romL, _romLOffset);
        if (!game && !exrom && hiram)
            SetWindow(0xA0, _romH, _romHOffset);
        else if (loram && hiram && game)
        {
            SetRom(0xA0, 0x20, _c64Basic, 0);
        }
        if (loram || hiram)
        {
            if (charen) SetSpecial(0xD0, 0x10, Kind.Io, false);
            else SetRom(0xD0, 0x10, _char, 0);
        }
        if (hiram)
            SetRom(0xE0, 0x20, _c64Kernal, 0);
    }

    #endregion

    #region CPU bus (8502)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Read(ushort address)
    {
        byte v = ReadInternal(address, peek: false);
        LastBusValue = v;
        return v;
    }

    /// <summary>
    /// The byte that a write to this address would replace: the RAM under a ROM (a write goes to the RAM), the
    /// last value written to a write-only SID register, else what <see cref="Peek"/> returns. For debuggers that
    /// show memory before and after an instruction.
    /// </summary>
    public byte PeekWriteTarget(ushort address)
    {
        int page = address >> 8;
        byte[]? arr = _wrAll[page];
        if (arr is not null) return arr[_wrBias[page] + address];
        if (Sid is not null && page == 0xD4 && (address & 0x1F) < 0x19) return Sid.Peek(address & 0x1F);
        return Peek(address);
    }

    /// <summary>Reads without side effects (chip registers use Peek). For debuggers.</summary>
    public byte Peek(ushort address) => ReadInternal(address, peek: true);

    byte IPagedBus.ReadSpecial(ushort address)
    {
        byte v = ReadSpecial(address, peek: false);
        LastBusValue = v;
        return v;
    }

    void IPagedBus.WriteSpecial(ushort address, byte value)
    {
        LastBusValue = value;
        WriteSpecial(address, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ReadInternal(ushort address, bool peek)
    {
        int page = address >> 8;
        var arr = _rd[page];
        if (arr is not null)
            return arr[_rdBias[page] + address];
        return ReadSpecial(address, peek);
    }

    private byte ReadSpecial(ushort address, bool peek)
    {
        switch (_kind[address >> 8])
        {
            case Kind.Port:
                if (address == 0) return _portDdr;
                if (address == 1) return PortLevels();
                return Ram[_ram0Off + address];
            case Kind.Io:
                return ReadIo(address, peek);
            case Kind.Mmu:
                if ((address & 0xFF) < 5) return Mmu.ReadWindow(address & 0xFF);
                return _map.RomFF is { } rom ? rom[_map.RomFFBias + address] : Ram[_map.RamFFBias + address];
            case Kind.RomL:
            {
                byte v = _romL![_romLOffset + (address & 0x1FFF)];
                if (!peek)
                {
                    Lagging?.BeforeForeignAccess();
                    _expansion!.RomLRead(address);
                }
                return v;
            }
            default:
                if (!peek) Lagging?.BeforeOpenBusRead();
                return LastBusValue;
        }
    }

    private byte ReadIo(ushort address, bool peek)
    {
        byte v;
        var machine = peek ? null : Lagging;
        switch (address >> 8)
        {
            case 0xD0: case 0xD1: case 0xD2: case 0xD3:
            {
                int reg = address & 0x3F;
                if (machine is not null)
                {
                    if (reg is 0x11 or 0x12) return machine.ReadRaster(reg);
                    if (VicII.IsVolatileRegister(reg)) machine.BeforeVicAccess();
                }
                v = Vic is null ? LastBusValue : (peek ? Vic.Peek(reg) : Vic.Read(reg));
                if (!peek) IoAccessed?.Invoke();
                return v;
            }
            case 0xD4:
            {
                int reg = address & 0x1F;
                if (Sid is null) return LastBusValue;
                if (reg < 0x19) return LastSidWrite;
                machine?.BeforeSidAccess();
                v = peek ? Sid.Peek(reg) : Sid.Read(reg);
                if (!peek) IoAccessed?.Invoke();
                return v;
            }
            case 0xD5:
                if (!Mmu.C64Mode) return Mmu.Peek(address & 0x0F);
                machine?.BeforeOpenBusRead();
                return LastBusValue;
            case 0xD6:
                machine?.BeforeVdcAccess();
                v = Vdc is null ? LastBusValue : (peek ? Vdc.Peek(address & 1) : Vdc.Read(address & 1));
                if (!peek) IoAccessed?.Invoke();
                return v;
            case 0xD8: case 0xD9: case 0xDA: case 0xDB:
                machine?.BeforeOpenBusRead();
                return (byte)((LastBusValue & 0xF0) | (ColorRam[_colorCpu + (address & 0x3FF)] & 0x0F));
            case 0xDC:
                machine?.BeforeCiaAccess(false, address & 0x0F, false);
                v = Cia1 is null ? LastBusValue : (peek ? Cia1.Peek(address & 0x0F) : Cia1.Read(address & 0x0F));
                machine?.AfterCiaRead(address & 0x0F);
                if (!peek) IoAccessed?.Invoke();
                return v;
            case 0xDD:
                machine?.BeforeCiaAccess(true, address & 0x0F, false);
                v = Cia2 is null ? LastBusValue : (peek ? Cia2.Peek(address & 0x0F) : Cia2.Read(address & 0x0F));
                machine?.AfterCiaRead(address & 0x0F);
                if (!peek) IoAccessed?.Invoke();
                return v;
            case 0xDE: case 0xDF:   // I/O 1 and I/O 2 on the expansion port
                machine?.BeforeOpenBusRead();
                if (_expansion is { } x)
                {
                    machine?.BeforeForeignAccess();
                    v = (peek ? x.PeekIo(address) : x.ReadIo(address)) ?? LastBusValue;
                    if (!peek) IoAccessed?.Invoke();
                    return v;
                }
                return LastBusValue;
            default: // $D700-$D7FF is not decoded
                machine?.BeforeOpenBusRead();
                return LastBusValue;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ushort address, byte value)
    {
        LastBusValue = value;
        int page = address >> 8;
        var arr = _wr[page];
        if (arr is not null)
        {
            arr[_wrBias[page] + address] = value;
            return;
        }
        WriteSpecial(address, value);
    }

    private void WriteSpecial(ushort address, byte value)
    {
        if (_wrAll[address >> 8] is not null)
        {
            Store(_wrBias[address >> 8] + address, value);      // a page that SetWriteGuard took out
            return;
        }
        switch (_kind[address >> 8])
        {
            case Kind.Port:
                if (address == 0)
                {
                    _portDdr = value;
                    UpdateFloating();
                    UpdateMap();
                }
                else if (address == 1)
                {
                    _portData = value;
                    UpdateFloating();
                    UpdateMap();
                }
                else
                {
                    Store(_ram0Off + address, value);
                }
                return;
            case Kind.Io:
                WriteIo(address, value);
                return;
            case Kind.Mmu:
                if ((address & 0xFF) < 5)
                {
                    if (IoWriteObserver is { } observer)
                    {
                        Lagging?.BeforeForeignAccess();
                        observer(address, value);
                    }
                    Mmu.WriteWindow(address & 0xFF, value);
                    IoAccessed?.Invoke();
                }
                else
                {
                    Store(_map.RamFFBias + address, value);
                }
                return;
            case Kind.RomL:
                // The RAM under ROML gets the value, and the device that watches the window.
                Store(_wrBias[address >> 8] + address, value);
                Lagging?.BeforeForeignAccess();
                _expansion!.RomLWrite(address, value);
                return;
            default:
                return;   // open (Ultimax): nothing listens
        }
    }

    private void WriteIo(ushort address, byte value)
    {
        var machine = Lagging;
        if (IoWriteObserver is { } observer)
        {
            machine?.BeforeForeignAccess();
            observer(address, value);
        }
        switch (address >> 8)
        {
            case 0xD0: case 0xD1: case 0xD2: case 0xD3:
                machine?.BeforeVicAccess();
                Vic?.Write(address & 0x3F, value);
                machine?.AfterVicWrite(address & 0x3F);
                IoAccessed?.Invoke();
                return;
            case 0xD4:
                LastSidWrite = value;
                machine?.BeforeSidAccess();
                Sid?.Write(address & 0x1F, value);
                IoAccessed?.Invoke();
                return;
            case 0xD5:
                if (!Mmu.C64Mode)
                {
                    int reg = address & 0x0F;
                    // The RAM bank and the character set of the VIC.
                    if (reg is Mmu8722.RegRcr or Mmu8722.RegMcr) machine?.BeforeVicAccess();
                    Mmu.Write(reg, value);
                    if (reg == Mmu8722.RegMcr) machine?.AfterMmuModeWrite();
                    IoAccessed?.Invoke();
                }
                return;
            case 0xD6:
                machine?.BeforeVdcAccess();
                Vdc?.Write(address & 1, value);
                IoAccessed?.Invoke();
                return;
            case 0xD8: case 0xD9: case 0xDA: case 0xDB:
                ColorRam[_colorCpu + (address & 0x3FF)] = (byte)(value & 0x0F);
                return;
            case 0xDC:
                machine?.BeforeCiaAccess(false, address & 0x0F, true);
                Cia1?.Write(address & 0x0F, value);
                machine?.AfterCiaWrite(false, address & 0x0F);
                IoAccessed?.Invoke();
                return;
            case 0xDD:
                machine?.BeforeCiaAccess(true, address & 0x0F, true);
                Cia2?.Write(address & 0x0F, value);
                machine?.AfterCiaWrite(true, address & 0x0F);
                IoAccessed?.Invoke();
                return;
            case 0xDE: case 0xDF:   // I/O 1 and I/O 2 on the expansion port
                machine?.BeforeForeignAccess();
                _expansion?.WriteIo(address, value);
                IoAccessed?.Invoke();
                return;
        }
    }

    /// <summary>Writes bank 0 RAM directly, bypassing the MMU (for program injection and the memory editor).</summary>
    public void PokeRam(int address, byte value) => Ram[address & 0x1FFFF] = value;

    #endregion

    #region Z80 bus

    /// <summary>The Z80's memory read: BIOS at $0000-$0FFF when selected, otherwise the 8502 map without the port.</summary>
    public byte ReadZ80(ushort address)
    {
        byte v;
        if (address < 0x1000)
        {
            if (_z80Bios) v = _kernal[C128RomSet.Z80BiosOffset + address];
            else if (address < 0x100) v = Ram[_ram0Off + address];
            else v = ReadInternal(address, peek: false);
        }
        else
        {
            v = ReadInternal(address, peek: false);
        }
        LastBusValue = v;
        return v;
    }

    /// <summary>The Z80's memory write: like the 8502's, except that $0000/$0001 are plain RAM.</summary>
    public void WriteZ80(ushort address, byte value)
    {
        if (address < 2)
        {
            LastBusValue = value;
            Store(_ram0Off + address, value);
            return;
        }
        Write(address, value);
    }

    /// <summary>Z80 IN: ports $0000-$0FFF read the RAM under the I/O area (bank 0), $D000-$DFFF the I/O chips, others memory.</summary>
    public byte InZ80(ushort port)
    {
        byte v;
        if (port < 0x1000)
            v = Mmu.RamBank == 0 ? Ram[0xD000 | (port & 0x0FFF)] : ReadZ80(port);
        else if ((port & 0xF000) == 0xD000)
            v = ReadIo(port, peek: false);
        else
            v = ReadZ80(port);
        LastBusValue = v;
        return v;
    }

    /// <summary>Z80 OUT, the counterpart of <see cref="InZ80"/>.</summary>
    public void OutZ80(ushort port, byte value)
    {
        if (port < 0x1000)
        {
            LastBusValue = value;
            if (Mmu.RamBank == 0) Store(0xD000 | (port & 0x0FFF), value);
            else WriteZ80(port, value);
        }
        else if ((port & 0xF000) == 0xD000)
        {
            LastBusValue = value;
            WriteIo(port, value);
        }
        else
        {
            WriteZ80(port, value);
        }
    }

    /// <summary>Adapter that presents <see cref="C128Memory"/> to the <see cref="Z80"/>.</summary>
    public sealed class Z80Bus : IZ80Bus
    {
        private readonly C128Memory _memory;
        internal Z80Bus(C128Memory memory) => _memory = memory;
        public byte Read(ushort address) => _memory.ReadZ80(address);
        public void Write(ushort address, byte value) => _memory.WriteZ80(address, value);
        public byte In(ushort port) => _memory.InZ80(port);
        public void Out(ushort port, byte value) => _memory.OutZ80(port, value);
    }

    #endregion

    #region VIC bus

    /// <summary>
    /// VIC read of a 14-bit address in the current bank of the 64K block selected by RCR bits 6-7. The character
    /// ROM (C128 or C64 half) is visible at $1000-$1FFF of VIC banks 0 and 2; in Ultimax mode (C64 mode with such
    /// a cartridge) ROMH appears at $3000-$3FFF of every bank.
    /// </summary>
    public byte ReadVic(int address14)
    {
        byte v = PeekVic(address14);
        LastBusValue = v;
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte PeekVic(int address14)
    {
        int a = address14 & 0x3FFF;
        if (_ultimax && a >= 0x3000 && _romH is { } h)
            return h[_romHOffset + ((a & 0x0FFF) | 0x1000)];
        if ((a & 0x3000) == 0x1000 && (VicBank & 1) == 0 && !_ultimax)
            return _char[_charOffset + (a & 0x0FFF)];
        return Ram[(Mmu.VicRamBank << 16) | (VicBank << 14) | a];
    }

    public byte ReadColor(int address10) => (byte)(ColorRam[_colorVic + (address10 & 0x3FF)] & 0x0F);

    ReadOnlySpan<byte> IVicSpans.VicBlock(int address14)
    {
        int block = address14 & 0x3000;
        if (_ultimax && block == 0x3000 && _romH is { } h) return h.AsSpan(_romHOffset + 0x1000, 0x1000);
        if (block == 0x1000 && (VicBank & 1) == 0 && !_ultimax) return _char.AsSpan(_charOffset, 0x1000);
        return Ram.AsSpan((Mmu.VicRamBank << 16) | (VicBank << 14) | block, 0x1000);
    }

    ReadOnlySpan<byte> IVicSpans.VicColorRam => ColorRam.AsSpan(_colorVic, 0x400);

    /// <summary>Offset (0 or $400) of the colour RAM bank the CPU currently sees.</summary>
    public int CpuColorBank => _colorCpu;
    /// <summary>Offset (0 or $400) of the colour RAM bank the VIC currently sees.</summary>
    public int VicColorBank => _colorVic;

    #endregion
}
