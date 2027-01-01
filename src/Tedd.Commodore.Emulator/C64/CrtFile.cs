using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Tedd.Commodore.Emulator.Media;

namespace Tedd.Commodore.Emulator.C64;

/// <summary>
/// A .CRT cartridge file (the container format of VICE) in parsed form: the header and the CHIP packets.
/// <see cref="CreateDevice(byte[], string)"/> makes the device for the expansion port: a <see cref="Cartridge"/>
/// for hardware type 0, a <see cref="BankedCartridge"/> for the types with bank switching.
/// </summary>
public sealed class CrtFile
{
    private CrtFile(int hardwareType, int subtype, bool exrom, bool game, string name, IReadOnlyList<CrtChip> chips)
    {
        HardwareType = hardwareType;
        Subtype = subtype;
        Exrom = exrom;
        Game = game;
        Name = name;
        Chips = chips;
    }

    /// <summary>The hardware type of the header (0 = normal cartridge).</summary>
    public int HardwareType { get; }

    /// <summary>The hardware revision or subtype of the header (byte $1A), usually 0.</summary>
    public int Subtype { get; }

    /// <summary>The EXROM line level of the header: true = high. Only reliable for hardware type 0.</summary>
    public bool Exrom { get; }

    /// <summary>The GAME line level of the header: true = high. Only reliable for hardware type 0.</summary>
    public bool Game { get; }

    /// <summary>The cartridge name of the header, or an empty string.</summary>
    public string Name { get; }

    /// <summary>The CHIP packets in file order.</summary>
    public IReadOnlyList<CrtChip> Chips { get; }

    /// <summary>True when the data begins with the signature of a C64 cartridge file.</summary>
    public static bool IsCrt(ReadOnlySpan<byte> data) => Cartridge.IsCrt(data);

    /// <summary>Reads the header and all CHIP packets. Throws <see cref="InvalidDataException"/> for a damaged file.</summary>
    public static CrtFile Parse(byte[] data)
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        if (!IsCrt(data)) throw new InvalidDataException("Not a CRT file");
        long headerLength = ReadBE32(data, 0x10);
        // Some files give $20 as the header length; the CHIP packets begin at $40 in those files too.
        if (headerLength < 0x40) headerLength = 0x40;
        if (headerLength > data.Length) throw new InvalidDataException("The header of the CRT file is longer than the file");
        int type = (data[0x16] << 8) | data[0x17];
        string name = Encoding.ASCII.GetString(data, 0x20, 32).TrimEnd('\0', ' ');

        var chips = new List<CrtChip>();
        long pos = headerLength;
        while (pos + 0x10 <= data.Length)
        {
            int p = (int)pos;
            if (data[p] != 'C' || data[p + 1] != 'H' || data[p + 2] != 'I' || data[p + 3] != 'P') break;
            long packetLength = ReadBE32(data, p + 4);
            int chipType = (data[p + 8] << 8) | data[p + 9];
            int bank = (data[p + 0xA] << 8) | data[p + 0xB];
            int loadAddress = (data[p + 0xC] << 8) | data[p + 0xD];
            int size = (data[p + 0xE] << 8) | data[p + 0xF];
            if (packetLength < 0x10) throw new InvalidDataException($"CHIP packet at offset {p} has the length {packetLength}");
            if (pos + 0x10 + size > data.Length) throw new InvalidDataException($"CHIP packet at offset {p} is longer than the file");
            var chip = new byte[size];
            Array.Copy(data, p + 0x10, chip, 0, size);
            chips.Add(new CrtChip((ushort)loadAddress, chip, bank, chipType));
            // A RAM packet can have no data; the packet length is then only the header.
            pos += Math.Max(packetLength, 0x10L + size);
        }
        return new CrtFile(type, data[0x1A], data[0x18] != 0, data[0x19] != 0, name, chips);
    }

    /// <summary>
    /// Makes the expansion port device for a .CRT file. Throws <see cref="NotSupportedException"/> for a hardware
    /// type that is not emulated and <see cref="InvalidDataException"/> for a damaged file.
    /// </summary>
    public static ExpansionDevice CreateDevice(byte[] data, string fallbackName = "cartridge")
    {
        if (data is null) throw new ArgumentNullException(nameof(data));
        if (!IsCrt(data)) throw new InvalidDataException("Not a CRT file");
        // A normal cartridge goes to its own loader, which also accepts a file whose last packet is cut short.
        if (((data[0x16] << 8) | data[0x17]) == 0) return Cartridge.FromCrt(data, fallbackName);
        return new BankedCartridge(Parse(data), fallbackName);
    }

    /// <summary>Loads a .CRT file or a raw ROM image (4K/8K/16K) from disk.</summary>
    public static ExpansionDevice Load(string path)
    {
        var data = File.ReadAllBytes(path);
        string name = Path.GetFileNameWithoutExtension(path);
        return IsCrt(data) ? CreateDevice(data, name) : Cartridge.FromRaw(data, name);
    }

    private static long ReadBE32(byte[] d, int o) => ((long)d[o] << 24) | ((long)d[o + 1] << 16) | ((long)d[o + 2] << 8) | d[o + 3];
}
