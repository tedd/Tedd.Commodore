using System;
using System.IO;
using System.Text;
using Tedd.Commodore.Emulator.C64;

namespace Tedd.Commodore.Emulator.Coprocessor;

/// <summary>
/// The .CRT file of a co-processor cartridge. It is a normal CRT container (header "C64 CARTRIDGE", big-endian
/// fields) with the private hardware type <see cref="CoprocessorCartridge.CrtHardwareType"/>: CHIP packets hold
/// the ROM for the C64 (one packet of 8,192 bytes for each unit, the bank number is the unit), and one packet
/// "RV32" holds the processor configuration and its firmware:
/// <code>
///  0  "RV32"            4  packet length         8  version (1)       10 flags (bit 0: start at reset)
/// 12  frequency in Hz  16  RAM in bytes         20  cores (16 bit)    22 reserved
/// 24  load address     28  entry address        32  firmware length   36 firmware
/// </code>
/// An optional packet "BTNS" names the buttons on the board:
/// <code>
///  0  "BTNS"            4  packet length         8  version (1)       10 number of buttons
/// 12  for each button 20 bytes: the action (0 input, 1 RESET of the computer, 2 NMI of the computer),
///     3 reserved bytes, the label (16 bytes ASCII, filled with zero)
/// </code>
/// A reader skips a packet with a tag that it does not know. Other emulators refuse the file because they do not know the hardware type.
/// </summary>
public static class CoprocessorCrt
{
    /// <summary>True for a CRT file with the co-processor hardware type.</summary>
    public static bool IsCoprocessorCrt(ReadOnlySpan<byte> data) =>
        Cartridge.IsCrt(data) && data.Length >= 0x40 && ((data[0x16] << 8) | data[0x17]) == CoprocessorCartridge.CrtHardwareType;

    /// <summary>Writes the CRT file for a configuration.</summary>
    public static byte[] Build(string name, CoprocessorSpec spec, CoprocessorLimits? limits = null)
    {
        if (spec is null) throw new ArgumentNullException(nameof(spec));
        spec.Validate(limits);
        using var stream = new MemoryStream();
        var header = new byte[0x40];
        Encoding.ASCII.GetBytes("C64 CARTRIDGE   ").CopyTo(header, 0);
        BE32(header, 0x10, 0x40);
        header[0x14] = 1;
        header[0x16] = CoprocessorCartridge.CrtHardwareType >> 8;
        header[0x17] = CoprocessorCartridge.CrtHardwareType & 0xFF;
        header[0x18] = (byte)(spec.Exrom ? 1 : 0);
        header[0x19] = (byte)(spec.Game ? 1 : 0);
        string upper = (name ?? "").ToUpperInvariant();
        for (int i = 0; i < upper.Length && i < 32; i++) header[0x20 + i] = upper[i] < 0x80 ? (byte)upper[i] : (byte)'?';
        stream.Write(header, 0, header.Length);

        for (int unit = 0; unit * 8192 < spec.C64Rom.Length; unit++)
        {
            var packet = new byte[0x10];
            Encoding.ASCII.GetBytes("CHIP").CopyTo(packet, 0);
            BE32(packet, 4, 0x10 + 8192);
            packet[0xA] = (byte)(unit >> 8);
            packet[0xB] = (byte)unit;
            packet[0xC] = 0x80;
            packet[0xE] = 0x20;
            stream.Write(packet, 0, packet.Length);
            stream.Write(spec.C64Rom, unit * 8192, 8192);
        }

        var rv = new byte[36];
        Encoding.ASCII.GetBytes("RV32").CopyTo(rv, 0);
        BE32(rv, 4, (uint)(36 + spec.Firmware.Length));
        rv[9] = 1;
        rv[11] = (byte)(spec.AutoStart ? 1 : 0);
        BE32(rv, 12, (uint)spec.FrequencyHz);
        BE32(rv, 16, (uint)spec.RamBytes);
        rv[20] = (byte)(spec.Cores >> 8);
        rv[21] = (byte)spec.Cores;
        BE32(rv, 24, spec.LoadAddress);
        BE32(rv, 28, spec.EntryAddress);
        BE32(rv, 32, (uint)spec.Firmware.Length);
        stream.Write(rv, 0, rv.Length);
        stream.Write(spec.Firmware, 0, spec.Firmware.Length);
        if (spec.Buttons.Count > 0)
        {
            var b = new byte[12 + 20 * spec.Buttons.Count];
            Encoding.ASCII.GetBytes("BTNS").CopyTo(b, 0);
            BE32(b, 4, (uint)b.Length);
            b[9] = 1;
            b[11] = (byte)spec.Buttons.Count;
            for (int i = 0; i < spec.Buttons.Count; i++)
            {
                b[12 + 20 * i] = (byte)spec.Buttons[i].Action;
                Encoding.ASCII.GetBytes(spec.Buttons[i].Label).CopyTo(b, 16 + 20 * i);
            }
            stream.Write(b, 0, b.Length);
        }
        return stream.ToArray();
    }

    /// <summary>Reads the configuration from a CRT file.</summary>
    public static CoprocessorSpec ReadSpec(byte[] data, out string name)
    {
        if (!IsCoprocessorCrt(data)) throw new InvalidDataException("Not a co-processor CRT file.");
        name = Encoding.ASCII.GetString(data, 0x20, 32).TrimEnd('\0', ' ');
        var spec = new CoprocessorSpec { Exrom = data[0x18] != 0, Game = data[0x19] != 0 };
        var rom = new MemoryStream();
        bool found = false;
        long pos = RBE32(data, 0x10);
        while (pos + 8 <= data.Length)
        {
            string tag = Encoding.ASCII.GetString(data, (int)pos, 4);
            long length = RBE32(data, (int)pos + 4);
            if (length < 8 || pos + length > data.Length) throw new InvalidDataException("The CRT file is damaged (a packet is longer than the file).");
            int p = (int)pos;
            if (tag == "CHIP")
            {
                int unit = (data[p + 0xA] << 8) | data[p + 0xB];
                int size = (data[p + 0xE] << 8) | data[p + 0xF];
                if (size != 8192 || length < 0x10 + 8192 || unit > 63) throw new InvalidDataException("A CHIP packet of a co-processor cartridge must hold 8,192 bytes with a bank number from 0 to 63.");
                if (rom.Length < (unit + 1) * 8192) rom.SetLength((unit + 1) * 8192);
                rom.Position = unit * 8192;
                rom.Write(data, p + 0x10, 8192);
            }
            else if (tag == "RV32")
            {
                if (length < 36) throw new InvalidDataException("The RV32 packet is too short.");
                int version = (data[p + 8] << 8) | data[p + 9];
                if (version != 1) throw new NotSupportedException($"Co-processor cartridge format {version} is not supported.");
                spec.AutoStart = (data[p + 11] & 1) != 0;
                spec.FrequencyHz = RBE32(data, p + 12);
                spec.RamBytes = RBE32(data, p + 16);
                spec.Cores = (data[p + 20] << 8) | data[p + 21];
                spec.LoadAddress = (uint)RBE32(data, p + 24);
                spec.EntryAddress = (uint)RBE32(data, p + 28);
                long firmware = RBE32(data, p + 32);
                if (36 + firmware > length) throw new InvalidDataException("The firmware is longer than its packet.");
                spec.Firmware = new byte[firmware];
                Array.Copy(data, p + 36, spec.Firmware, 0, (int)firmware);
                found = true;
            }
            else if (tag == "BTNS")
            {
                if (length < 12) throw new InvalidDataException("The BTNS packet is too short.");
                int version = (data[p + 8] << 8) | data[p + 9];
                if (version != 1) throw new NotSupportedException($"Button packet format {version} is not supported.");
                int count = (data[p + 10] << 8) | data[p + 11];
                if (count > CoprocessorSpec.MaxButtons || 12 + 20 * count > length) throw new InvalidDataException("The BTNS packet is damaged.");
                spec.Buttons.Clear();
                for (int i = 0; i < count; i++)
                {
                    int action = data[p + 12 + 20 * i];
                    if (action > 2) throw new NotSupportedException($"Button action {action} is not supported.");
                    string label = Encoding.ASCII.GetString(data, p + 16 + 20 * i, 16).TrimEnd('\0', ' ');
                    spec.Buttons.Add(new CoprocessorButton(label, (CoprocessorButtonAction)action));
                }
            }
            pos += length;
        }
        if (!found) throw new InvalidDataException("The CRT file has no RV32 packet.");
        spec.C64Rom = rom.ToArray();
        return spec;
    }

    /// <summary>Makes the cartridge from a CRT file. Throws <see cref="ArgumentException"/> when it exceeds <paramref name="limits"/>.</summary>
    public static CoprocessorCartridge Load(byte[] data, string fallbackName = "co-processor", CoprocessorLimits? limits = null)
    {
        var spec = ReadSpec(data, out string name);
        return new CoprocessorCartridge(spec, name.Length > 0 ? name : fallbackName, limits);
    }

    private static void BE32(byte[] d, int o, uint v)
    {
        d[o] = (byte)(v >> 24); d[o + 1] = (byte)(v >> 16); d[o + 2] = (byte)(v >> 8); d[o + 3] = (byte)v;
    }

    private static long RBE32(byte[] d, int o) => (uint)(d[o] << 24 | d[o + 1] << 16 | d[o + 2] << 8 | d[o + 3]);
}
