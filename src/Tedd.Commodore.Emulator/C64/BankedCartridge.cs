using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Tedd.Commodore.Emulator.C64;

/// <summary>The .CRT hardware types that <see cref="BankedCartridge"/> emulates (the numbers of the VICE format).</summary>
public enum CartridgeHardware
{
    SimonsBasic = 4,
    Ocean = 5,
    FunPlay = 7,
    SuperGames = 8,
    EpyxFastLoad = 10,
    RexUtility = 12,
    FinalCartridge1 = 13,
    C64GameSystem = 15,
    WarpSpeed = 16,
    Dinamic = 17,
    Zaxxon = 18,
    MagicDesk = 19,
    Comal80 = 21,
    EasyFlash = 32,
    Rgcd = 57,
    GMod2 = 60,
    MagicDesk16 = 85,
}

/// <summary>
/// A cartridge with logic between the ROM and the expansion port: bank switching through a register in I/O 1 or
/// I/O 2, ROM that the program can switch off, and for some types RAM. It is made from a .CRT file
/// (<see cref="CrtFile.CreateDevice(byte[], string)"/>); the hardware type of the file selects the logic. The
/// register rules are those of the VICE documentation of the .CRT format.
/// <para>
/// Not emulated: writes to flash memory (EasyFlash, GMod2: the ROM is read-only), the serial EEPROM of GMod2, and
/// cartridges with a freeze button (Action Replay, Final Cartridge III and similar types are refused).
/// </para>
/// <para>
/// The device keeps state (the selected bank), thus one instance belongs in one machine. A reset of the machine
/// restores the state of power-on.
/// </para>
/// </summary>
public sealed class BankedCartridge : ExpansionDevice
{
    private const int BankSize = WindowSize;
    private const int EpyxCycles = 512;

    private readonly CartridgeHardware _type;
    private readonly int _subtype;
    private readonly byte[] _lo;            // the ROML banks, 8 KiB each
    private readonly byte[] _hi;            // the ROMH banks, 8 KiB each (the same array as _lo for Ocean)
    private readonly int _bankMask;
    private readonly bool _exromStart, _gameStart;
    private readonly byte[]? _ram;          // EasyFlash: 256 bytes in I/O 2

    private int _bank;                      // the selected bank (for Zaxxon: the ROMH bank)
    private byte _control;                  // the last value of the control register
    private bool _off;                      // the ROM is switched off (both lines high)
    private bool _locked;                   // no more changes until reset
    private int _idle;                      // Epyx: cycles since the last read of ROML or I/O 1
    private int _mappedLo = -1, _mappedHi = -1;

    /// <summary>The names of the hardware types, for messages.</summary>
    public static IReadOnlyList<(int Type, string Name)> SupportedTypes { get; } = new (int, string)[]
    {
        (0, "normal cartridge"), (4, "Simons' BASIC"), (5, "Ocean"), (7, "Fun Play / Power Play"), (8, "Super Games"),
        (10, "Epyx FastLoad"), (12, "Rex Utility"), (13, "Final Cartridge I"), (15, "C64 Game System / System 3"),
        (16, "Warp Speed"), (17, "Dinamic"), (18, "Zaxxon / Super Zaxxon"), (19, "Magic Desk / Domark / HES Australia"),
        (21, "Comal-80"), (32, "EasyFlash"), (57, "RGCD"), (60, "GMod2"), (85, "Magic Desk 16K"),
    };

    /// <summary>True when this class (or <see cref="Cartridge"/> for type 0) emulates the .CRT hardware type.</summary>
    public static bool IsSupported(int hardwareType) => SupportedTypes.Any(t => t.Type == hardwareType);

    /// <summary>Makes the cartridge from a parsed .CRT file. Throws <see cref="NotSupportedException"/> for other hardware types.</summary>
    public BankedCartridge(CrtFile file, string fallbackName = "cartridge")
        : base(file is null ? throw new ArgumentNullException(nameof(file)) : file.Name.Length > 0 ? file.Name : fallbackName)
    {
        if (file.HardwareType == 0 || !IsSupported(file.HardwareType))
            throw new NotSupportedException(
                $"CRT hardware type {file.HardwareType} is not supported. Supported types: " +
                string.Join(", ", SupportedTypes.Select(t => $"{t.Type} ({t.Name})")) + ".");
        _type = (CartridgeHardware)file.HardwareType;
        _subtype = file.Subtype;

        var chips = file.Chips.Where(c => c.ChipType != 1 && c.Data.Length > 0).ToList();
        if (chips.Count == 0) throw new InvalidDataException("The CRT file contains no ROM data");
        int banks = 1;
        while (banks <= chips.Max(c => c.Bank)) banks <<= 1;
        if (banks > 256) throw new InvalidDataException("The CRT file has a bank number above 255");
        _bankMask = banks - 1;
        _lo = new byte[banks * BankSize];
        _lo.AsSpan().Fill(0xFF);
        bool ocean = _type == CartridgeHardware.Ocean;
        _hi = ocean ? _lo : new byte[banks * BankSize];
        if (!ocean) _hi.AsSpan().Fill(0xFF);
        foreach (var chip in chips)
        {
            int at = chip.Bank * BankSize;
            bool high = chip.LoadAddress >= 0xA000 && !ocean;      // Ocean: banks 16-31 of a 256 KiB file load at $A000
            if (chip.Data.Length > BankSize)
            {
                if (high || chip.Data.Length > 2 * BankSize)
                    throw new InvalidDataException($"CHIP packet for bank {chip.Bank} has {chip.Data.Length} bytes at ${chip.LoadAddress:X4}");
                Array.Copy(chip.Data, 0, _lo, at, BankSize);
                Array.Copy(chip.Data, BankSize, _hi, at, chip.Data.Length - BankSize);
            }
            else
            {
                // A chip smaller than the window repeats in it (the 4 KiB ROM of Zaxxon).
                byte[] target = high ? _hi : _lo;
                for (int i = 0; i < BankSize; i++) target[at + i] = chip.Data[i % chip.Data.Length];
            }
        }

        // The lines at power-on follow from the hardware type; the header is not reliable for these types.
        switch (_type)
        {
            case CartridgeHardware.Ocean:
                _exromStart = false;
                _gameStart = banks > 32;            // the 512 KiB cartridge uses the 8K configuration
                break;
            case CartridgeHardware.SuperGames:
            case CartridgeHardware.FinalCartridge1:
            case CartridgeHardware.WarpSpeed:
            case CartridgeHardware.Zaxxon:
            case CartridgeHardware.Comal80:
            case CartridgeHardware.MagicDesk16:
                _exromStart = false;
                _gameStart = false;
                break;
            case CartridgeHardware.EasyFlash:
                _exromStart = true;                 // Ultimax: bank 0 of ROMH has the reset vector
                _gameStart = false;
                _ram = new byte[256];
                break;
            default:
                _exromStart = false;
                _gameStart = true;
                break;
        }
        Reset(hard: true);
    }

    /// <summary>The hardware type.</summary>
    public CartridgeHardware Hardware => _type;

    /// <summary>The number of 8 KiB banks of ROML.</summary>
    public int Banks => _bankMask + 1;

    /// <summary>The selected bank.</summary>
    public int Bank => _bank;

    /// <summary>True when the program switched the ROM off.</summary>
    public bool IsOff => _off;

    /// <inheritdoc />
    public override bool IsClocked => _type == CartridgeHardware.EpyxFastLoad;

    /// <inheritdoc />
    public override bool WatchesRomL => _type is CartridgeHardware.EpyxFastLoad or CartridgeHardware.Zaxxon;

    /// <inheritdoc />
    public override void Reset(bool hard)
    {
        _bank = 0;
        _control = 0;
        _off = false;
        _locked = false;
        _idle = 0;
        if (hard && _ram is not null) Array.Clear(_ram, 0, _ram.Length);
        Apply();
    }

    // The lines and the windows from the state.
    private void Apply()
    {
        bool exrom = _exromStart, game = _gameStart;
        int lo = _bank, hi = _bank;
        switch (_type)
        {
            case CartridgeHardware.SimonsBasic:
                lo = hi = 0;
                game = (_control & 1) == 0;         // 1: the second ROM is at $A000
                break;
            case CartridgeHardware.Zaxxon:
                lo = 0;
                break;
            case CartridgeHardware.Comal80:
                if (_subtype == 1)
                {
                    game = (_control & 0x40) != 0;
                    exrom = (_control & 0x20) != 0;
                }
                else
                {
                    game = exrom = (_control & 0x40) != 0;
                }
                break;
            case CartridgeHardware.EasyFlash:
                exrom = (_control & 2) == 0;
                game = (_control & 4) != 0 && (_control & 1) == 0;
                break;
            case CartridgeHardware.EpyxFastLoad:
            case CartridgeHardware.RexUtility:
            case CartridgeHardware.FinalCartridge1:
            case CartridgeHardware.WarpSpeed:
                lo = hi = 0;
                break;
        }
        if (_off) exrom = game = true;
        lo &= _bankMask;
        hi &= _bankMask;
        if (lo != _mappedLo)
        {
            _mappedLo = lo;
            MapRomL(_lo, lo * BankSize);
        }
        if (hi != _mappedHi)
        {
            _mappedHi = hi;
            MapRomH(_hi, hi * BankSize);
        }
        SetLines(exrom, game);
    }

    /// <inheritdoc />
    public override void WriteIo(ushort address, byte value)
    {
        bool io1 = address < 0xDF00;
        switch (_type)
        {
            case CartridgeHardware.SimonsBasic:
                if (io1) _control = (byte)(value & 1);
                break;
            case CartridgeHardware.Ocean:
                if (io1) _bank = value & 0x3F;
                break;
            case CartridgeHardware.FunPlay:
                if (!io1) return;
                if (value == 0x86) _off = true;
                else
                {
                    _off = false;
                    _bank = ((value >> 3) & 7) | ((value & 1) << 3);
                }
                break;
            case CartridgeHardware.SuperGames:
                if (io1 || _locked) return;
                _bank = value & 3;
                _off = (value & 4) != 0;
                _locked = (value & 8) != 0;
                break;
            case CartridgeHardware.FinalCartridge1:
                _off = io1;
                break;
            case CartridgeHardware.C64GameSystem:
                if (io1) _bank = address & 0x3F;
                break;
            case CartridgeHardware.WarpSpeed:
                _off = !io1;
                break;
            case CartridgeHardware.MagicDesk:
            case CartridgeHardware.MagicDesk16:
                if (!io1) return;
                _bank = value & 0x7F;
                _off = (value & 0x80) != 0;
                break;
            case CartridgeHardware.Comal80:
                if (!io1) return;
                _control = value;
                _bank = value & 3;
                break;
            case CartridgeHardware.EasyFlash:
                if (!io1)
                {
                    _ram![address & 0xFF] = value;
                    return;
                }
                if ((address & 2) == 0) _bank = value & 0x3F;
                else _control = (byte)(value & 0x87);
                break;
            case CartridgeHardware.Rgcd:
                if (!io1 || _locked) return;
                _bank = _subtype == 1 ? ~value & 7 : value & 7;
                if ((value & 8) != 0) _off = _locked = true;
                break;
            case CartridgeHardware.GMod2:
                if (!io1) return;
                _bank = value & 0x3F;
                _off = (value & 0x40) != 0;
                break;
            default:
                return;
        }
        Apply();
    }

    /// <inheritdoc />
    public override byte? ReadIo(ushort address)
    {
        bool io1 = address < 0xDF00;
        switch (_type)
        {
            case CartridgeHardware.SimonsBasic:
                if (!io1) return null;
                _control = 0;
                break;
            case CartridgeHardware.EpyxFastLoad:
                if (!io1) return _lo[0x1F00 + (address & 0xFF)];
                _idle = 0;
                _off = false;
                break;
            case CartridgeHardware.RexUtility:
                if (io1) return null;
                _off = (address & 0xFF) < 0xC0;
                break;
            case CartridgeHardware.FinalCartridge1:
                _off = io1;
                Apply();
                return PeekIo(address);
            case CartridgeHardware.C64GameSystem:
                if (!io1) return null;
                _bank = 0;
                break;
            case CartridgeHardware.Dinamic:
                if (!io1) return null;
                _bank = address & 0x0F;
                break;
            default:
                return PeekIo(address);
        }
        Apply();
        return null;
    }

    /// <inheritdoc />
    public override byte? PeekIo(ushort address)
    {
        switch (_type)
        {
            case CartridgeHardware.EpyxFastLoad:
                return address < 0xDF00 ? null : _lo[0x1F00 + (address & 0xFF)];
            case CartridgeHardware.FinalCartridge1:
            case CartridgeHardware.WarpSpeed:
                return _lo[0x1E00 + (address & 0x1FF)];
            case CartridgeHardware.EasyFlash:
                return address < 0xDF00 ? null : _ram![address & 0xFF];
            default:
                return null;
        }
    }

    /// <inheritdoc />
    public override void RomLRead(ushort address)
    {
        if (_type == CartridgeHardware.EpyxFastLoad)
        {
            _idle = 0;
        }
        else if (_type == CartridgeHardware.Zaxxon)
        {
            int bank = (address >> 12) & 1;
            if (bank == _bank) return;
            _bank = bank;
            Apply();
        }
    }

    /// <inheritdoc />
    public override void Clock(int systemClockHz)
    {
        // Epyx FastLoad: a capacitor holds the ROM on; each read of ROML or I/O 1 discharges it.
        if (_off || ++_idle <= EpyxCycles) return;
        _off = true;
        Apply();
    }
}
