using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Tedd.Commodore.Assembler;
using Tedd.Commodore.Emulator.Cpu;
using AddressingMode = Tedd.Commodore.Emulator.Cpu.AddressingMode;

namespace Tedd.Commodore.DevTools;

/// <summary>
/// Text forms of machine code and of the debugger's records: disassembly that the assembler takes back, trace lines
/// with the instruction in assembly syntax and everything else in the comment, register and flag strings.
/// </summary>
public static class AsmText
{
    /// <summary>The processor status as eight letters, upper case = set: <c>nv-bdIzC</c>.</summary>
    public static string Flags(byte p)
    {
        Span<char> c = stackalloc char[8];
        const string names = "NV-BDIZC";
        for (int i = 0; i < 8; i++)
        {
            bool set = (p & (0x80 >> i)) != 0;
            char n = names[i];
            c[i] = n == '-' ? '-' : set ? n : char.ToLowerInvariant(n);
        }
        return new string(c);
    }

    /// <summary>Registers on one line: <c>A=$01 X=$00 Y=$0A SP=$F6 P=$24 [nv-bdIzc]</c>.</summary>
    public static string Registers(byte a, byte x, byte y, byte s, byte p) =>
        $"A=${a:X2} X=${x:X2} Y=${y:X2} SP=${s:X2} P=${p:X2} [{Flags(p)}]";

    /// <summary>A debugger listing line: address, raw bytes, mnemonic and operand.</summary>
    public static string ListingLine(Func<ushort, byte> read, ushort address, out int length)
    {
        var (line, len) = Disassembler.FormatLine(read, address);
        length = len;
        return line;
    }

    /// <summary>
    /// One instruction as source text the assembler turns back into the same bytes. Opcodes whose usual spelling
    /// would assemble differently (undocumented duplicates, an absolute operand below $100) come out as
    /// <c>.byte</c> with the instruction in the comment.
    /// </summary>
    public static string AssemblableInstruction(Func<ushort, byte> read, ushort address, out int length)
    {
        byte opcode = read(address);
        var info = Cpu6502.GetOpcodeInfo(opcode);
        var (text, len) = Disassembler.Disassemble(read, address);
        length = len;
        bool absolute = info.Mode is AddressingMode.Absolute or AddressingMode.AbsoluteX or AddressingMode.AbsoluteY;
        bool risky = info.Illegal || info.Mnemonic == "JAM" || (absolute && read((ushort)(address + 2)) == 0);
        if (risky && !RoundTrips(text, address, read, len))
        {
            var sb = new StringBuilder(".byte ");
            for (int i = 0; i < len; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append('$').Append(read((ushort)(address + i)).ToString("X2"));
            }
            sb.Append("    ; ").Append(text);
            return sb.ToString();
        }
        return text;
    }

    private static bool RoundTrips(string text, ushort address, Func<ushort, byte> read, int length)
    {
        try
        {
            var options = new AssemblerOptions { Target = TargetMachine.Generic6502, DefaultOrigin = address };
            var result = CommodoreAssembler.Assemble($"* = ${address:X4}\n {text}\n", options);
            if (result.Bytes.Length != length || result.Origin != address) return false;
            for (int i = 0; i < length; i++)
                if (result.Bytes[i] != read((ushort)(address + i))) return false;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// One traced instruction as a line of assembly: the instruction itself, then in the comment its address and
    /// bytes, the cycles it took (CPU bus cycles and cycles stolen by the VIC-II), every memory location it wrote
    /// with the content before and after, what it read, and the registers after it.
    /// </summary>
    public static string TraceLine(in TraceEntry e, ReadOnlySpan<TraceAccess> accesses, Func<int, string?>? symbol = null, bool raster = true)
    {
        var sb = new StringBuilder(160);
        TraceEntry entry = e;
        Func<ushort, byte> read = a =>
        {
            int d = (ushort)(a - entry.Pc);
            return d switch { 0 => entry.Op, 1 => entry.B1, 2 => entry.B2, _ => (byte)0 };
        };

        int length = 0;
        string bytes;
        if (e.Kind == CpuMonitor.Opcode)
        {
            var (text, len) = Disassembler.Disassemble(read, e.Pc);
            length = len;
            sb.Append("        ").Append(text.PadRight(18));
            bytes = len switch
            {
                1 => $"{e.Op:X2}      ",
                2 => $"{e.Op:X2} {e.B1:X2}   ",
                _ => $"{e.Op:X2} {e.B1:X2} {e.B2:X2}",
            };
        }
        else
        {
            sb.Append("        ").Append((e.Kind == CpuMonitor.NmiEntry ? "; <NMI>" : "; <IRQ>").PadRight(18));
            bytes = "        ";
        }

        sb.Append("; ").Append(e.Pc.ToString("X4")).Append("  ").Append(bytes).Append("  ");
        if (!e.Complete)
        {
            sb.Append("(in progress)");
        }
        else
        {
            sb.Append(e.CpuCycles).Append("cy");
            if (e.StallCycles > 0) sb.Append('+').Append(e.StallCycles).Append("ba");
        }

        // Data accesses: skip the instruction's own bytes (opcode and operand fetches).
        for (int i = 0; i < accesses.Length; i++)
        {
            var a = accesses[i];
            if (!a.IsWrite) continue;
            // The first of the two writes of a read-modify-write instruction puts the old value back: skip it.
            if (i + 1 < accesses.Length && accesses[i + 1].IsWrite && accesses[i + 1].Address == a.Address && a.Value == a.Before && e.Kind == CpuMonitor.Opcode)
                continue;
            sb.Append(" | W $").Append(a.Address.ToString("X4")).Append(": $").Append(a.Before.ToString("X2")).Append(" -> $").Append(a.Value.ToString("X2"));
        }
        if (e.Kind == CpuMonitor.Opcode)
            AppendReads(sb, e, accesses, length);

        if (e.Complete)
        {
            sb.Append(" | A=").Append(e.A2.ToString("X2")).Append(" X=").Append(e.X2.ToString("X2")).Append(" Y=").Append(e.Y2.ToString("X2"))
              .Append(" SP=").Append(e.S2.ToString("X2")).Append(' ').Append(Flags(e.P2));
        }
        if (raster)
            sb.Append(" | L").Append(e.RasterLine.ToString(CultureInfo.InvariantCulture)).Append(" C").Append(e.RasterCycle.ToString(CultureInfo.InvariantCulture));
        if (symbol is not null && e.Kind == CpuMonitor.Opcode && length == 3)
        {
            string? name = symbol(e.B1 | (e.B2 << 8));
            if (name is not null) sb.Append(" | ").Append(name);
        }
        return sb.ToString();
    }

    // Shows the reads that carry data and leaves out the bus cycles that do not: opcode and operand fetches, the
    // dummy reads of indexed addressing, branches and stack operations, and the reads a store makes on its way.
    private static void AppendReads(StringBuilder sb, in TraceEntry e, ReadOnlySpan<TraceAccess> accesses, int length)
    {
        var mode = Cpu6502.GetOpcodeInfo(e.Op).Mode;
        if (mode is AddressingMode.Immediate or AddressingMode.Relative or AddressingMode.Accumulator) return;
        if (mode == AddressingMode.Implied)
        {
            // PLA, PLP, RTS, RTI: the stack reads after the first one (which reads the byte below the data).
            bool first = true;
            for (int i = 0; i < accesses.Length; i++)
            {
                var a = accesses[i];
                if (a.IsWrite || (a.Address & 0xFF00) != 0x0100) continue;
                if (first)
                {
                    first = false;
                    continue;
                }
                sb.Append(" | R $").Append(a.Address.ToString("X4")).Append(" = $").Append(a.Value.ToString("X2"));
            }
            return;
        }

        int writes = 0;
        bool sameAddress = true;
        ushort written = 0;
        for (int i = 0; i < accesses.Length; i++)
        {
            if (!accesses[i].IsWrite) continue;
            if (writes > 0 && accesses[i].Address != written) sameAddress = false;
            written = accesses[i].Address;
            writes++;
        }
        // A store (and JSR, BRK) reads nothing worth showing; a read-modify-write reads what it then writes.
        bool readModifyWrite = writes == 2 && sameAddress;
        if (writes > 0 && !readModifyWrite) return;
        for (int i = accesses.Length - 1; i >= 0; i--)
        {
            var a = accesses[i];
            if (a.IsWrite) continue;
            int offset = (ushort)(a.Address - e.Pc);
            if (offset < length) return;   // only code bytes were read (JMP)
            sb.Append(" | R $").Append(a.Address.ToString("X4")).Append(" = $").Append(a.Value.ToString("X2"));
            return;
        }
    }

    /// <summary>A hex dump: 16 bytes per line with an ASCII column.</summary>
    public static string HexDump(Func<int, byte> read, int address, int length, int addressDigits = 4)
    {
        var sb = new StringBuilder(length * 4 + 64);
        var ascii = new StringBuilder(16);
        for (int offset = 0; offset < length; offset += 16)
        {
            sb.Append((address + offset).ToString("X" + addressDigits)).Append(": ");
            ascii.Clear();
            for (int i = 0; i < 16; i++)
            {
                if (offset + i < length)
                {
                    byte b = read(address + offset + i);
                    sb.Append(b.ToString("X2")).Append(' ');
                    ascii.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
                }
                else
                {
                    sb.Append("   ");
                }
                if (i == 7) sb.Append(' ');
            }
            sb.Append(" |").Append(ascii).Append("|\n");
        }
        return sb.ToString();
    }

    /// <summary>Bytes as <c>.byte</c> lines the assembler accepts, 16 per line.</summary>
    public static string ByteDirectives(Func<int, byte> read, int address, int length)
    {
        var sb = new StringBuilder(length * 5 + 32);
        for (int offset = 0; offset < length; offset += 16)
        {
            sb.Append("        .byte ");
            int n = Math.Min(16, length - offset);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('$').Append(read(address + offset + i).ToString("X2"));
            }
            sb.Append("    ; $").Append((address + offset).ToString("X4")).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Parses hex text ("A9 01 8D", "$A9,$01", "a9018d"); <c>??</c> is a wildcard when <paramref name="mask"/> is given.</summary>
    public static byte[] ParseHex(string text, List<bool>? mask = null)
    {
        var bytes = new List<byte>(text.Length / 2);
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c) || c is ',' or '$' or ';' or ':' or '-')
            {
                i++;
                continue;
            }
            if (c == '0' && i + 1 < text.Length && text[i + 1] is 'x' or 'X' && i + 2 < text.Length)
            {
                i += 2;
                continue;
            }
            if (i + 1 >= text.Length) throw new FormatException("Hex text has an odd number of digits");
            if (c == '?' && text[i + 1] == '?')
            {
                if (mask is null) throw new FormatException("Wildcards (??) are not allowed here");
                bytes.Add(0);
                mask.Add(false);
            }
            else
            {
                if (!Uri.IsHexDigit(c) || !Uri.IsHexDigit(text[i + 1])) throw new FormatException($"Not a hex byte: '{text.Substring(i, 2)}'");
                bytes.Add(byte.Parse(text.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                mask?.Add(true);
            }
            i += 2;
        }
        return bytes.ToArray();
    }
}
