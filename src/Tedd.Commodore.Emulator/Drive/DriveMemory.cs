using System;
using Tedd.Commodore.Emulator.Bus;
using Tedd.Commodore.Emulator.IO;

namespace Tedd.Commodore.Emulator.Drive;

/// <summary>
/// Address space of the 1541: 2K RAM at $0000-$07FF, VIA1 at $1800-$180F, VIA2 at $1C00-$1C0F (both mirrored
/// through their $400 window), 16K DOS ROM at $C000-$FFFF. Address lines A13/A14 are not decoded for the RAM/VIA
/// area (mirrors at $2000, $4000, $6000) and A15 selects the ROM (mirror at $8000-$BFFF). Unused areas return the
/// last value seen on the bus.
/// </summary>
public sealed class DriveMemory : IPagedBus
{
    public readonly byte[] Ram = new byte[2048];
    private readonly byte[] _rom;
    private readonly Via6522 _via1;
    private readonly Via6522 _via2;

    // The page tables have the RAM at $0000 and the ROM. The mirrors of the RAM are not in them: code compiled from a
    // page would not see a write through a mirror of it.
    private readonly byte[]?[] _readPages = new byte[256][];
    private readonly int[] _readBiases = new int[256];
    private readonly byte[]?[] _writePages = new byte[256][];
    private readonly int[] _writeBiases = new int[256];
    private int _mapVersion;

    /// <summary>Last value on the data bus (returned for open addresses).</summary>
    public byte LastBusValue;

    /// <summary>The drive, while its chips lag behind the CPU: called before and after an access to a VIA.</summary>
    internal Drive1541? Lagging;

    public DriveMemory(byte[] rom, Via6522 via1, Via6522 via2)
    {
        _rom = rom;
        _via1 = via1;
        _via2 = via2;
        for (int page = 0; page < Ram.Length >> 8; page++)
            _readPages[page] = _writePages[page] = Ram;
        for (int page = 0x80; page < 0x100; page++)
        {
            _readPages[page] = rom;
            _readBiases[page] = ((page & 0x3F) - page) << 8;
        }
    }

    public byte[] Rom => _rom;

    byte[]?[] IPagedBus.ReadPages => _readPages;
    int[] IPagedBus.ReadBiases => _readBiases;
    byte[]?[] IPagedBus.WritePages => _writePages;
    int[] IPagedBus.WriteBiases => _writeBiases;
    byte[] IPagedBus.ZeroPageRam => Ram;
    int IPagedBus.ZeroPageOffset => 0;
    int IPagedBus.MapVersion => _mapVersion;
    byte IPagedBus.LastBusValue { get => LastBusValue; set => LastBusValue = value; }
    Action? IPagedBus.IoAccessed { get; set; }
    byte IPagedBus.ReadSpecial(ushort address) => Read(address);
    void IPagedBus.WriteSpecial(ushort address, byte value) => Write(address, value);

    public byte Read(ushort address)
    {
        byte v = ReadInternal(address, peek: false);
        LastBusValue = v;
        return v;
    }

    /// <summary>Read without side effects (VIA registers are peeked).</summary>
    public byte Peek(ushort address) => ReadInternal(address, peek: true);

    private byte ReadInternal(ushort address, bool peek)
    {
        if ((address & 0x8000) != 0)
            return _rom[address & 0x3FFF];
        int a = address & 0x1FFF;
        if (a < 0x0800)
            return Ram[a];
        if (a < 0x1800)
            return LastBusValue;
        bool second = (a & 0x0400) != 0;
        var via = second ? _via2 : _via1;
        int reg = a & 0x0F;
        if (peek)
            return via.Peek(reg);
        if (Lagging is not { } drive)
            return via.Read(reg);
        drive.BeforeViaAccess();
        byte v = via.Read(reg);
        drive.AfterViaAccess(second, reg, write: false);
        return v;
    }

    public void Write(ushort address, byte value)
    {
        LastBusValue = value;
        if ((address & 0x8000) != 0)
            return;
        int a = address & 0x1FFF;
        if (a < 0x0800)
        {
            Ram[a] = value;
            if (address >= 0x2000) _mapVersion++;       // compiled code of the page is not valid any more
            return;
        }
        if (a < 0x1800)
            return;
        bool second = (a & 0x0400) != 0;
        var via = second ? _via2 : _via1;
        int reg = a & 0x0F;
        if (Lagging is not { } drive)
        {
            via.Write(reg, value);
            return;
        }
        drive.BeforeViaAccess();
        via.Write(reg, value);
        drive.AfterViaAccess(second, reg, write: true);
    }
}
