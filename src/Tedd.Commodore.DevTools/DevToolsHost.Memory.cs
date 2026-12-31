using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Tedd.Commodore.Assembler;
using Tedd.Commodore.Emulator.C128;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.Media;

namespace Tedd.Commodore.DevTools;

public sealed partial class DevToolsHost
{
    private static readonly string[] SpaceNames = { "cpu", "ram", "ram1", "color", "vic", "vdc", "basic", "kernal", "chargen", "drive" };

    private const string SpaceHelp =
        "Address space. 'cpu' (default): what the CPU sees with the current banking; writes go through the bus, so they reach I/O registers. " +
        "'ram': the RAM under ROM and I/O (C128: $00000-$1FFFF, bank 1 from $10000). 'ram1': C128 RAM bank 1. 'color': colour RAM ($000-$3FF). " +
        "'vic': the 16 KiB the VIC-II sees. 'vdc': the 80-column chip's RAM (C128). 'basic', 'kernal', 'chargen': the ROM images (read only). 'drive': the 1541's memory.";

    private static readonly string[] EncodingNames = { "petscii", "petscii_mixed", "screen", "ascii" };

    private const string EncodingHelp =
        "For 'text'. 'petscii' (default): letters of either case become $41-$5A, as typed on the keyboard. 'petscii_mixed': lower case $41-$5A, upper case $C1-$DA (for the lower/upper case character set). " +
        "'screen': screen codes as the power-on character set shows them (letters 1-26). 'ascii': the bytes as they are.";

    /// <summary>One addressable memory area: its size and how to read and write a byte of it.</summary>
    private sealed class Space
    {
        public string Name = "";
        public int Size;
        public Func<int, byte> Read = _ => 0;
        public Action<int, byte>? Write;
        public int Digits => Size > 0x10000 ? 5 : 4;
    }

    private Space GetSpace(ToolArgs args) => GetSpace(args.Str("space", "cpu")!);

    private Space GetSpace(string name)
    {
        var machine = Machine;
        switch (name.ToLowerInvariant())
        {
            case "cpu":
                return new Space { Name = "cpu", Size = 0x10000, Read = a => machine.PeekMemory((ushort)a), Write = (a, v) => machine.WriteMemory((ushort)a, v) };
            case "ram":
            case "ram0":
            {
                byte[] ram = machine.Ram;
                return new Space { Name = "ram", Size = ram.Length, Read = a => ram[a], Write = (a, v) => ram[a] = v };
            }
            case "ram1":
            {
                if (!IsC128) throw new ToolException("'ram1' exists on the C128 only.");
                byte[] ram = machine.Ram;
                return new Space { Name = "ram1", Size = 0x10000, Read = a => ram[0x10000 + a], Write = (a, v) => ram[0x10000 + a] = v };
            }
            case "color":
            case "colour":
            {
                byte[] color = machine.ColorRam;
                return new Space { Name = "color", Size = color.Length, Read = a => (byte)(color[a] & 0x0F), Write = (a, v) => color[a] = (byte)(v & 0x0F) };
            }
            case "vic":
            {
                var vicMemory = machine.VicMemory;
                byte[] ram = machine.Ram;
                int baseAddress = (machine.VicBank << 14) | (C128 is { } c ? c.Mmu.VicRamBank << 16 : 0);
                return new Space { Name = "vic", Size = 0x4000, Read = a => vicMemory.PeekVic(a), Write = (a, v) => ram[baseAddress + a] = v };
            }
            case "vdc":
            {
                if (C128 is not { } c128) throw new ToolException("'vdc' exists on the C128 only.");
                byte[] ram = c128.Vdc.Ram;
                return new Space { Name = "vdc", Size = ram.Length, Read = a => ram[a], Write = (a, v) => ram[a] = v };
            }
            case "basic":
                return Rom("basic", C128 is { } b ? Concat(b.Roms.BasicLow, b.Roms.BasicHigh) : Session.Roms.Basic);
            case "kernal":
                return Rom("kernal", C128 is { } k ? k.Roms.Kernal : Session.Roms.Kernal);
            case "chargen":
                return Rom("chargen", C128 is { } g ? g.Roms.Char : Session.Roms.Char);
            case "drive":
            {
                var drive = machine.Drive ?? throw new ToolException("No 1541 drive is attached.");
                var memory = drive.Memory;
                return new Space { Name = "drive", Size = 0x10000, Read = a => memory.Peek((ushort)a), Write = (a, v) => memory.Write((ushort)a, v) };
            }
            default:
                throw new ToolException($"Unknown space '{name}'. Spaces: {string.Join(", ", SpaceNames)}");
        }
    }

    private static Space Rom(string name, byte[] data) => new() { Name = name, Size = data.Length, Read = a => data[a] };

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        a.CopyTo(r, 0);
        b.CopyTo(r, a.Length);
        return r;
    }

    private static void CheckRange(Space space, int address, int length)
    {
        if (length < 0) throw new ToolException("Length must not be negative.");
        if (address < 0 || address + length > space.Size)
            throw new ToolException($"${address:X}..${address + length - 1:X} is outside space '{space.Name}' (size ${space.Size:X}).");
    }

    private void WriteBytes(Space space, int address, ReadOnlySpan<byte> data)
    {
        if (space.Write is null) throw new ToolException($"Space '{space.Name}' is read only.");
        CheckRange(space, address, data.Length);
        for (int i = 0; i < data.Length; i++)
            space.Write(address + i, data[i]);
        // Machine code may have been compiled or cached from what was there before.
        Cpu.InvalidateCode();
    }

    private void RegisterMemoryTools()
    {
        Add("cpu_get",
            "The CPU: registers, flags, the next instruction, stack top, interrupt lines, total cycle counters and the processor port. On a C128 also the Z80 registers while it is the active CPU.",
            Schema(), CpuGet);

        Add("cpu_set",
            "Sets CPU registers, flags and the program counter (the execution pointer). If the CPU is inside an instruction, that instruction is completed first. Setting pc also releases a jammed CPU.",
            Schema().Address("pc", "Program counter: where execution continues.")
                    .Int("a", "Accumulator.").Int("x", "X register.").Int("y", "Y register.")
                    .Int("sp", "Stack pointer ($00-$FF).")
                    .Int("p", "Whole status register.")
                    .Bool("carry", "C flag.").Bool("zero", "Z flag.").Bool("interrupt_disable", "I flag.")
                    .Bool("decimal", "D flag.").Bool("overflow", "V flag.").Bool("negative", "N flag."),
            CpuSet);

        Add("mem_read",
            "Reads memory. Formats: 'hex' dump with ASCII column, 'asm' (.byte lines for the assembler), 'text' (PETSCII or screen codes as readable text), 'bytes' (plain hex string), 'base64'.",
            Schema().Address("address", "First address.", required: true)
                    .Int("length", "Number of bytes. Default 256, at most 65536.")
                    .Enum("space", SpaceHelp, SpaceNames)
                    .Enum("format", "Default hex.", new[] { "hex", "asm", "text", "screen", "bytes", "base64" }),
            MemRead);

        Add("mem_write",
            "Writes bytes into memory (binary injection). Give the data as hex text, a byte array, text, or base64. In space 'cpu' a write to $D000-$DFFF goes to the I/O chip registers when I/O is banked in; use space 'ram' to reach the RAM underneath.",
            Schema().Address("address", "First address.", required: true)
                    .String("hex", "Bytes as hex text: \"A9 01 8D 20 D0\".")
                    .IntArray("bytes", "Bytes as numbers.")
                    .String("text", "Text, converted by 'encoding'.")
                    .Enum("encoding", EncodingHelp, EncodingNames)
                    .String("base64", "Bytes as base64.")
                    .Enum("space", SpaceHelp, SpaceNames),
            MemWrite);

        Add("mem_fill",
            "Fills a memory range with a byte or a repeating byte pattern.",
            Schema().Address("address", "First address.", required: true)
                    .Int("length", "Number of bytes.", required: true)
                    .Int("value", "Fill byte. Default 0.")
                    .String("pattern", "Repeating pattern as hex text, instead of value.")
                    .Enum("space", SpaceHelp, SpaceNames),
            MemFill);

        Add("mem_search",
            "Searches memory for a byte sequence (?? matches any byte) or for text.",
            Schema().String("hex", "Pattern as hex text; ?? is a wildcard: \"8D ?? D4\".")
                    .String("text", "Text to find (as PETSCII, or screen codes with encoding=screen).")
                    .Enum("encoding", EncodingHelp, EncodingNames)
                    .Address("from", "First address. Default 0.")
                    .Address("to", "Last address. Default: end of the space.")
                    .Int("max", "Most matches to return. Default 50.")
                    .Enum("space", SpaceHelp, SpaceNames),
            MemSearch);

        Add("mem_snapshot",
            "Memory before and after: 'take' stores a copy of a space, 'diff' lists every byte that changed since (old -> new, as ranges), 'list' and 'drop' manage the stored copies. Take a snapshot, run the code, then diff.",
            Schema().Enum("action", "Default take.", new[] { "take", "diff", "list", "drop" })
                    .String("name", "Name of the snapshot. Default 'default'.")
                    .Enum("space", "Space to copy (take). Default ram.", SpaceNames)
                    .Address("from", "diff: first address. Default 0.")
                    .Address("to", "diff: last address. Default: end of the space.")
                    .Int("max", "diff: most changed ranges to list. Default 200.")
                    .Enum("format", "diff output: 'text' (default) or 'asm' (.byte lines of the new content with the old content as comment).", new[] { "text", "asm" }),
            MemSnapshot);

        Add("mem_load",
            "Loads a binary file from the host into memory. Without 'address' the file is a PRG: its first two bytes are the load address.",
            Schema().String("path", "File on the computer the tool server runs on.", required: true)
                    .Address("address", "Load address for a raw binary. Omit for a .prg file.")
                    .Enum("space", "Default ram (the RAM under ROM and I/O).", SpaceNames),
            MemLoad);

        Add("mem_save",
            "Saves a memory range to a file on the host, raw or as a PRG (two byte load address first).",
            Schema().String("path", "File to write.", required: true)
                    .Address("address", "First address.", required: true)
                    .Int("length", "Number of bytes.", required: true)
                    .Bool("prg", "Write the two byte load address first. Default: true when the path ends in .prg.")
                    .Enum("space", SpaceHelp, SpaceNames),
            MemSave);

        Add("disassemble",
            "Disassembles 6502/6510/8502 code as the CPU sees it, undocumented opcodes included. Format 'listing' shows address, bytes and instruction; 'asm' is source text the assembler turns back into the same bytes.",
            Schema().Address("address", "First address. Default: the program counter.")
                    .Int("count", "Number of instructions. Default 24, at most 2000.")
                    .Address("to", "Last address, instead of count.")
                    .Enum("format", "Default listing.", new[] { "listing", "asm" })
                    .Enum("space", "Default cpu.", SpaceNames),
            Disassemble);

        Add("assemble",
            "Assembles 6502 source text (Tedd.Commodore.Assembler: labels, expressions, macros, .byte/.word/.text, illegal opcodes, '* = $C000' origins) and injects the code into RAM. Returns the listing with addresses and bytes. Labels become symbols that every tool accepts in place of an address. With write=false it only assembles.",
            Schema().String("source", "Assembly source text.")
                    .String("path", "Source file on the host, instead of source.")
                    .Address("address", "Origin when the source sets none with '* ='. Default $C000.")
                    .Bool("write", "Inject the bytes into memory. Default true.")
                    .Bool("symbols", "Add the labels to the symbol table. Default true.")
                    .Bool("listing", "Return the listing (at most 400 lines). Default true; set false for a large source.")
                    .Bool("set_pc", "Set the program counter to the first assembled address. Default false.")
                    .String("save_prg", "Also write the result as a .prg file on the host."),
            Assemble);

        Add("symbols",
            "The symbol table: names for addresses, accepted by every address argument and shown in listings. 'load' reads a VICE label file (al C:c000 .name) or lines of name = $addr.",
            Schema().Enum("action", "Default list.", new[] { "list", "add", "remove", "clear", "load" })
                    .String("name", "Symbol name (add, remove).")
                    .Address("address", "Address (add).")
                    .String("path", "Label file on the host (load)."),
            Symbols);
    }

    private ToolResult CpuGet(ToolArgs args)
    {
        var cpu = Cpu;
        var sb = new StringBuilder();
        sb.Append(CpuLine()).Append('\n');
        sb.Append("Flags: N=").Append(cpu.FlagNegative ? 1 : 0).Append(" V=").Append(cpu.FlagOverflow ? 1 : 0).Append(" D=").Append(cpu.FlagDecimal ? 1 : 0)
          .Append(" I=").Append(cpu.FlagInterrupt ? 1 : 0).Append(" Z=").Append(cpu.FlagZero ? 1 : 0).Append(" C=").Append(cpu.FlagCarry ? 1 : 0).Append('\n');
        sb.Append("Lines: IRQ ").Append(cpu.Irq ? "asserted" : "idle").Append(", NMI ").Append(cpu.Nmi ? "asserted" : "idle").Append(", RDY ").Append(cpu.Rdy ? "high" : "low (halted by the VIC-II)")
          .Append(cpu.InterruptPending ? ", an interrupt sequence starts next" : "").Append('\n');
        sb.Append("Counters: ").Append(Num(cpu.Cycles)).Append(" CPU bus cycles, ").Append(Num(cpu.StallCycles)).Append(" cycles halted (BA), machine cycle ").Append(Num(Machine.Cycles)).Append('\n');
        sb.Append("Stack (top first): ");
        for (int i = 1; i <= 8 && cpu.S + i <= 0xFF; i++)
            sb.Append('$').Append(Machine.PeekMemory((ushort)(0x100 + cpu.S + i)).ToString("X2")).Append(' ');
        sb.Append('\n');
        sb.Append("Memory: ").Append(MemoryConfigText()).Append('\n');
        sb.Append("Vectors: NMI $").Append(Word(0xFFFA).ToString("X4")).Append(" RESET $").Append(Word(0xFFFC).ToString("X4")).Append(" IRQ $").Append(Word(0xFFFE).ToString("X4"))
          .Append("; RAM vectors IRQ $").Append(Word(0x0314).ToString("X4")).Append(" BRK $").Append(Word(0x0316).ToString("X4")).Append(" NMI $").Append(Word(0x0318).ToString("X4")).Append('\n');
        if (C128 is { } c128)
        {
            var z = c128.Z80;
            sb.Append("Z80 (").Append(c128.Z80Active ? "ACTIVE" : "idle").Append("): PC=$").Append(z.PC.ToString("X4")).Append(" SP=$").Append(z.SP.ToString("X4"))
              .Append(" AF=$").Append(z.AF.ToString("X4")).Append(" BC=$").Append(z.BC.ToString("X4")).Append(" DE=$").Append(z.DE.ToString("X4")).Append(" HL=$").Append(z.HL.ToString("X4"))
              .Append(" IX=$").Append(z.IX.ToString("X4")).Append(" IY=$").Append(z.IY.ToString("X4")).Append('\n');
        }
        return ToolResult.FromText(sb.ToString());
    }

    private int Word(int address) => Machine.PeekMemory((ushort)address) | (Machine.PeekMemory((ushort)(address + 1)) << 8);

    private ToolResult CpuSet(ToolArgs args)
    {
        RequireStopped("changing registers");
        RequireNoZ80("cpu_set");
        var cpu = Cpu;
        var sb = new StringBuilder();
        if (!cpu.AtInstructionBoundary && !cpu.Jammed)
        {
            Debugger.StepToBoundary();
            sb.Append("The instruction in progress was completed first.\n");
        }
        if (args.Has("a")) cpu.A = Byte(args, "a");
        if (args.Has("x")) cpu.X = Byte(args, "x");
        if (args.Has("y")) cpu.Y = Byte(args, "y");
        if (args.Has("sp")) cpu.S = Byte(args, "sp");
        if (args.Has("p")) cpu.P = Byte(args, "p");
        if (args.OptBool("carry") is { } c) cpu.FlagCarry = c;
        if (args.OptBool("zero") is { } z) cpu.FlagZero = z;
        if (args.OptBool("interrupt_disable") is { } i) cpu.FlagInterrupt = i;
        if (args.OptBool("decimal") is { } d) cpu.FlagDecimal = d;
        if (args.OptBool("overflow") is { } v) cpu.FlagOverflow = v;
        if (args.OptBool("negative") is { } n) cpu.FlagNegative = n;
        if (OptAddress16(args, "pc") is { } pc)
        {
            if (cpu.Jammed)
            {
                // A jammed CPU only leaves that state through reset, which puts it at an opcode fetch at once.
                byte a = cpu.A, x = cpu.X, y = cpu.Y, s = cpu.S, p = cpu.P;
                cpu.Reset();
                cpu.A = a; cpu.X = x; cpu.Y = y; cpu.S = s; cpu.P = p;
                sb.Append("The CPU was jammed and has been released.\n");
            }
            cpu.PC = (ushort)pc;
        }
        sb.Append(CpuLine()).Append('\n');
        return ToolResult.FromText(sb.ToString());
    }

    private ToolResult MemRead(ToolArgs args)
    {
        var space = GetSpace(args);
        int address = args.RequiredInt("address");
        int length = Math.Clamp(args.Int("length", 256), 1, 65536);
        if (address + length > space.Size && address < space.Size) length = space.Size - address;
        CheckRange(space, address, length);
        string format = args.Str("format", "hex")!;
        switch (format)
        {
            case "asm":
                return ToolResult.FromText($"* = ${address:X4}    ; space {space.Name}\n" + AsmText.ByteDirectives(space.Read, address, length));
            case "bytes":
            {
                var sb = new StringBuilder(length * 2);
                for (int i = 0; i < length; i++) sb.Append(space.Read(address + i).ToString("X2"));
                return ToolResult.FromText(sb.ToString());
            }
            case "base64":
                return ToolResult.FromText(Convert.ToBase64String(ReadBytes(space, address, length)));
            case "text":
                return ToolResult.FromText(Petscii.PetsciiToAscii(ReadBytes(space, address, length)));
            case "screen":
                return ToolResult.FromText(Petscii.ScreenCodesToAscii(ReadBytes(space, address, length)));
            default:
                return ToolResult.FromText($"space {space.Name}\n" + AsmText.HexDump(space.Read, address, length, space.Digits));
        }
    }

    private static byte[] ReadBytes(Space space, int address, int length)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = space.Read(address + i);
        return data;
    }

    private static byte[] DataArgument(ToolArgs args)
    {
        if (args.Str("hex") is { Length: > 0 } hex) return AsmText.ParseHex(hex);
        if (args.Has("bytes")) return args.ByteArray("bytes");
        if (args.Str("base64") is { Length: > 0 } b64) return Convert.FromBase64String(b64);
        if (args.Str("text") is { } text) return EncodeText(text, args.Str("encoding", "petscii")!);
        throw new ToolException("Give the data as 'hex', 'bytes', 'text' or 'base64'.");
    }

    private static byte[] EncodeText(string text, string encoding)
    {
        switch (encoding)
        {
            case "screen":
            {
                // As the power-on character set shows it: letters are screen codes 1-26 whatever their case.
                byte[] data = Petscii.AsciiToKeyboardBuffer(text);
                for (int i = 0; i < data.Length; i++) data[i] = Petscii.PetsciiToScreenCode(data[i]);
                return data;
            }
            case "ascii":
                return Encoding.Latin1.GetBytes(text);
            case "petscii_mixed":
                return Petscii.AsciiToPetscii(text);
            default:
                return Petscii.AsciiToKeyboardBuffer(text);
        }
    }

    private ToolResult MemWrite(ToolArgs args)
    {
        var space = GetSpace(args);
        int address = args.RequiredInt("address");
        byte[] data = DataArgument(args);
        if (data.Length == 0) throw new ToolException("No bytes to write.");
        byte[] before = ReadBytes(space, Math.Clamp(address, 0, Math.Max(0, space.Size - 1)), Math.Min(data.Length, Math.Max(0, space.Size - address)));
        WriteBytes(space, address, data);
        var sb = new StringBuilder();
        sb.Append("Wrote ").Append(data.Length).Append(" byte(s) to ").Append(space.Name).Append(" $").Append(address.ToString("X" + space.Digits))
          .Append("-$").Append((address + data.Length - 1).ToString("X" + space.Digits)).Append('\n');
        int show = Math.Min(data.Length, 32);
        sb.Append("before: ");
        for (int i = 0; i < show; i++) sb.Append(before[i].ToString("X2")).Append(' ');
        sb.Append(data.Length > show ? "...\n" : "\n");
        sb.Append("after:  ");
        for (int i = 0; i < show; i++) sb.Append(space.Read(address + i).ToString("X2")).Append(' ');
        sb.Append(data.Length > show ? "...\n" : "\n");
        if (space.Name == "cpu" && address <= 0xDFFF && address + data.Length > 0xD000)
            sb.Append("Note: with I/O banked in, $D000-$DFFF are chip registers; what reads back is the register, and the RAM underneath is reached with space 'ram'.\n");
        return ToolResult.FromText(sb.ToString());
    }

    private ToolResult MemFill(ToolArgs args)
    {
        var space = GetSpace(args);
        int address = args.RequiredInt("address");
        int length = args.RequiredInt("length");
        byte[] pattern = args.Str("pattern") is { Length: > 0 } p ? AsmText.ParseHex(p) : new[] { (byte)args.Int("value", 0) };
        if (pattern.Length == 0) throw new ToolException("The pattern is empty.");
        CheckRange(space, address, length);
        var data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = pattern[i % pattern.Length];
        WriteBytes(space, address, data);
        return ToolResult.FromText($"Filled {space.Name} ${address:X4}-${address + length - 1:X4} ({length} bytes).");
    }

    private ToolResult MemSearch(ToolArgs args)
    {
        var space = GetSpace(args);
        var mask = new List<bool>();
        byte[] pattern;
        if (args.Str("hex") is { Length: > 0 } hex)
        {
            pattern = AsmText.ParseHex(hex, mask);
        }
        else if (args.Str("text") is { Length: > 0 } text)
        {
            pattern = EncodeText(text, args.Str("encoding", "petscii")!);
            for (int i = 0; i < pattern.Length; i++) mask.Add(true);
        }
        else
        {
            throw new ToolException("Give 'hex' or 'text'.");
        }
        if (pattern.Length == 0) throw new ToolException("The pattern is empty.");
        int from = Math.Clamp(args.Int("from", 0), 0, space.Size - 1);
        int to = Math.Clamp(args.Int("to", space.Size - 1), from, space.Size - 1);
        int max = Math.Clamp(args.Int("max", 50), 1, 5000);
        var sb = new StringBuilder();
        int found = 0;
        for (int a = from; a + pattern.Length - 1 <= to; a++)
        {
            bool match = true;
            for (int i = 0; i < pattern.Length && match; i++)
                if (mask[i] && space.Read(a + i) != pattern[i]) match = false;
            if (!match) continue;
            if (found++ >= max) continue;
            sb.Append('$').Append(a.ToString("X" + space.Digits)).Append(": ");
            for (int i = 0; i < Math.Min(pattern.Length + 4, 16) && a + i < space.Size; i++) sb.Append(space.Read(a + i).ToString("X2")).Append(' ');
            sb.Append('\n');
        }
        sb.Insert(0, $"{found} match(es) in {space.Name} ${from:X4}-${to:X4}{(found > max ? $", first {max} listed" : "")}\n");
        return ToolResult.FromText(sb.ToString());
    }

    private readonly Dictionary<string, (string Space, byte[] Data, long Cycle)> _snapshots = new(StringComparer.OrdinalIgnoreCase);

    private ToolResult MemSnapshot(ToolArgs args)
    {
        string action = args.Str("action", "take")!;
        string name = args.Str("name", "default")!;
        switch (action)
        {
            case "take":
            {
                var space = GetSpace(args.Str("space", "ram")!);
                _snapshots[name] = (space.Name, ReadBytes(space, 0, space.Size), Machine.Cycles);
                return ToolResult.FromText($"Snapshot '{name}' taken: space {space.Name}, {space.Size} bytes, at cycle {Num(Machine.Cycles)}. Run the code, then call mem_snapshot with action=diff.");
            }
            case "list":
            {
                if (_snapshots.Count == 0) return ToolResult.FromText("No snapshots.");
                var sb = new StringBuilder();
                foreach (var (key, value) in _snapshots)
                    sb.Append(key).Append(": space ").Append(value.Space).Append(", ").Append(value.Data.Length).Append(" bytes, taken at cycle ").Append(Num(value.Cycle)).Append('\n');
                return ToolResult.FromText(sb.ToString());
            }
            case "drop":
                return ToolResult.FromText(_snapshots.Remove(name) ? $"Snapshot '{name}' dropped." : $"No snapshot '{name}'.");
            case "diff":
            {
                if (!_snapshots.TryGetValue(name, out var snap)) throw new ToolException($"No snapshot '{name}'. Take one first (action=take).");
                var space = GetSpace(snap.Space);
                int from = Math.Clamp(args.Int("from", 0), 0, space.Size - 1);
                int to = Math.Clamp(args.Int("to", space.Size - 1), from, space.Size - 1);
                int max = Math.Clamp(args.Int("max", 200), 1, 5000);
                bool asm = args.Str("format", "text") == "asm";
                var sb = new StringBuilder();
                int ranges = 0, bytes = 0;
                int a = from;
                while (a <= to)
                {
                    if (space.Read(a) == snap.Data[a])
                    {
                        a++;
                        continue;
                    }
                    int start = a;
                    // A range ends at two unchanged bytes in a row.
                    while (a <= to && (space.Read(a) != snap.Data[a] || (a + 1 <= to && space.Read(a + 1) != snap.Data[a + 1])))
                        a++;
                    int length = a - start;
                    bytes += length;
                    if (ranges++ >= max) continue;
                    for (int offset = 0; offset < length; offset += 16)
                    {
                        int n = Math.Min(16, length - offset);
                        var oldText = new StringBuilder();
                        var newText = new StringBuilder();
                        for (int i = 0; i < n; i++)
                        {
                            oldText.Append(asm ? (i > 0 ? ",$" : "$") : (i > 0 ? " " : "")).Append(snap.Data[start + offset + i].ToString("X2"));
                            newText.Append(asm ? (i > 0 ? ",$" : "$") : (i > 0 ? " " : "")).Append(space.Read(start + offset + i).ToString("X2"));
                        }
                        string at = (start + offset).ToString("X" + space.Digits);
                        string? symbol = SymbolAt(start + offset);
                        if (asm)
                            sb.Append("        .byte ").Append(newText).Append("    ; $").Append(at).Append(" was ").Append(oldText).Append(symbol is null ? "" : "  " + symbol).Append('\n');
                        else
                            sb.Append('$').Append(at).Append(": ").Append(oldText).Append("  ->  ").Append(newText).Append(symbol is null ? "" : "  " + symbol).Append('\n');
                    }
                }
                sb.Insert(0, $"{bytes} byte(s) in {ranges} range(s) changed in {space.Name} ${from:X4}-${to:X4} since snapshot '{name}' ({Num(Machine.Cycles - snap.Cycle)} cycles ago){(ranges > max ? $"; first {max} ranges listed" : "")}\n");
                return ToolResult.FromText(Truncate(sb));
            }
            default:
                throw new ToolException($"Unknown action '{action}'");
        }
    }

    private ToolResult MemLoad(ToolArgs args)
    {
        string path = args.RequiredStr("path");
        if (!File.Exists(path)) throw new ToolException($"File not found: {path}");
        byte[] file = File.ReadAllBytes(path);
        var space = GetSpace(args.Str("space", "ram")!);
        int address;
        ReadOnlySpan<byte> data = file;
        if (args.Has("address"))
        {
            address = args.RequiredInt("address");
        }
        else
        {
            if (file.Length < 3) throw new ToolException("The file is too short to be a PRG.");
            address = file[0] | (file[1] << 8);
            data = data[2..];
        }
        WriteBytes(space, address, data);
        return ToolResult.FromText($"Loaded {data.Length} bytes from {Path.GetFileName(path)} into {space.Name} ${address:X4}-${address + data.Length - 1:X4}.");
    }

    private ToolResult MemSave(ToolArgs args)
    {
        string path = args.RequiredStr("path");
        var space = GetSpace(args);
        int address = args.RequiredInt("address");
        int length = args.RequiredInt("length");
        CheckRange(space, address, length);
        bool prg = args.OptBool("prg") ?? path.EndsWith(".prg", StringComparison.OrdinalIgnoreCase);
        byte[] data = ReadBytes(space, address, length);
        using (var stream = File.Create(path))
        {
            if (prg)
            {
                stream.WriteByte((byte)address);
                stream.WriteByte((byte)(address >> 8));
            }
            stream.Write(data);
        }
        return ToolResult.FromText($"Saved {space.Name} ${address:X4}-${address + length - 1:X4} ({length} bytes{(prg ? ", PRG" : "")}) to {Path.GetFullPath(path)}.");
    }

    private ToolResult Disassemble(ToolArgs args)
    {
        var space = GetSpace(args);
        int address = args.Has("address") ? args.RequiredInt("address") : Cpu.PC;
        int count = Math.Clamp(args.Int("count", 24), 1, 2000);
        int to = args.Has("to") ? args.RequiredInt("to") : -1;
        bool asm = args.Str("format", "listing") == "asm";
        int size = Math.Min(space.Size, 0x10000);
        if (address < 0 || address >= size) throw new ToolException($"Address ${address:X} is outside space '{space.Name}'.");
        Func<ushort, byte> read = a => a < size ? space.Read(a) : (byte)0;

        var sb = new StringBuilder();
        if (asm) sb.Append("* = $").Append(address.ToString("X4")).Append('\n');
        int pc = address;
        for (int i = 0; (to >= 0 ? pc <= to : i < count) && pc < size && i < 2000; i++)
        {
            string? symbol = SymbolAt(pc);
            if (symbol is not null) sb.Append(symbol).Append(":\n");
            int length;
            if (asm)
            {
                string text = AsmText.AssemblableInstruction(read, (ushort)pc, out length);
                sb.Append("        ").Append(text.PadRight(20)).Append("; $").Append(pc.ToString("X4"));
            }
            else
            {
                string marker = pc == Cpu.PC && space.Name == "cpu" ? "> " : "  ";
                sb.Append(marker).Append(AsmText.ListingLine(read, (ushort)pc, out length));
            }
            // Name the target of a three byte instruction, or of a branch.
            if (length == 3)
            {
                int target = read((ushort)(pc + 1)) | (read((ushort)(pc + 2)) << 8);
                string? name = SymbolAt(target) ?? (space.Name == "cpu" && target >= 0xD000 && target <= 0xDFFF ? NullIfEmpty(ChipInfo.IoName(target, IsC128)) : null);
                if (name is not null) sb.Append("  ; ").Append(name);
            }
            sb.Append('\n');
            pc += length;
        }
        return ToolResult.FromText(Truncate(sb));
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    private ToolResult Assemble(ToolArgs args)
    {
        string source;
        string sourceName = "<input>";
        if (args.Str("path") is { Length: > 0 } path)
        {
            if (!File.Exists(path)) throw new ToolException($"File not found: {path}");
            source = File.ReadAllText(path);
            sourceName = path;
        }
        else
        {
            source = args.Str("source") ?? throw new ToolException("Give 'source' or 'path'.");
        }
        var options = new AssemblerOptions
        {
            Target = IsC128 && !C128!.C64Mode ? TargetMachine.C128 : TargetMachine.C64,
            DefaultOrigin = (ushort)(OptAddress16(args, "address") ?? 0xC000),
            SourceName = sourceName,
        };
        if (sourceName != "<input>" && Path.GetDirectoryName(Path.GetFullPath(sourceName)) is { } dir)
            options.IncludePaths.Add(dir);

        AssemblerResult result;
        try
        {
            result = CommodoreAssembler.Assemble(source, options);
        }
        catch (AssemblerException e)
        {
            var err = new StringBuilder("Assembly failed:\n");
            if (e.Diagnostics.Count > 0)
                foreach (var d in e.Diagnostics) err.Append(d.ToString()).Append('\n');
            else
                err.Append(e.Message).Append('\n');
            return ToolResult.Error(err.ToString());
        }

        var sb = new StringBuilder();
        bool write = args.Bool("write", true);
        int total = 0;
        byte[] ram = Machine.Ram;
        foreach (var segment in result.Segments)
        {
            if (segment.IsVirtual || segment.Bytes.Length == 0) continue;
            total += segment.Bytes.Length;
            int bank = IsC128 ? segment.Bank & 1 : 0;
            if (write)
            {
                if (segment.End > 0x10000) throw new ToolException($"Segment at ${segment.Address:X4} runs past $FFFF.");
                Array.Copy(segment.Bytes, 0, ram, (bank << 16) + segment.Address, segment.Bytes.Length);
            }
            sb.Append(write ? "Injected " : "Assembled ").Append(segment.Bytes.Length).Append(" byte(s) at $").Append(segment.Address.ToString("X4")).Append("-$").Append((segment.End - 1).ToString("X4"));
            if (IsC128) sb.Append(" (RAM bank ").Append(bank).Append(')');
            sb.Append('\n');
        }
        if (write) Cpu.InvalidateCode();
        if (total == 0) sb.Append("The source produced no bytes.\n");

        if (args.Bool("symbols", true))
        {
            int added = 0;
            foreach (var detail in result.SymbolDetails)
            {
                if (!detail.IsLabel || detail.Value is < 0 or > 0xFFFF) continue;
                DefineSymbol(detail.Name, (int)detail.Value);
                added++;
            }
            if (added > 0) sb.Append(added).Append(" label(s) added to the symbol table.\n");
        }
        foreach (var d in result.Diagnostics) sb.Append(d.ToString()).Append('\n');
        foreach (string m in result.Messages) sb.Append(".print: ").Append(m).Append('\n');

        if (args.Bool("set_pc") && total > 0)
        {
            RequireStopped("set_pc");
            Debugger.StepToBoundary();
            Cpu.PC = result.StartAddress;
            sb.Append("PC set to $").Append(result.StartAddress.ToString("X4")).Append('\n');
        }
        if (args.Str("save_prg") is { Length: > 0 } prgPath)
        {
            File.WriteAllBytes(prgPath, OutputWriters.ToPrg(result));
            sb.Append("PRG written to ").Append(Path.GetFullPath(prgPath)).Append('\n');
        }

        if (!args.Bool("listing", true)) return ToolResult.FromText(sb.ToString());
        sb.Append("\nListing:\n");
        int lines = 0;
        foreach (var entry in result.Listing)
        {
            if (entry.Bytes.Length == 0 && string.IsNullOrWhiteSpace(entry.SourceText)) continue;
            if (lines++ >= 400)
            {
                sb.Append("... (listing cut after 400 lines)\n");
                break;
            }
            var bytes = new StringBuilder();
            for (int i = 0; i < Math.Min(entry.Bytes.Length, 8); i++) bytes.Append(entry.Bytes[i].ToString("X2")).Append(' ');
            if (entry.Bytes.Length > 8) bytes.Append("..");
            sb.Append(entry.Bytes.Length > 0 ? entry.Address.ToString("X4") : "    ").Append("  ").Append(bytes.ToString().PadRight(26)).Append(entry.SourceText.TrimEnd()).Append('\n');
        }
        return ToolResult.FromText(Truncate(sb));
    }

    private ToolResult Symbols(ToolArgs args)
    {
        string action = args.Str("action", "list")!;
        switch (action)
        {
            case "add":
            {
                string name = args.RequiredStr("name");
                int address = Address16(args, "address");
                DefineSymbol(name, address);
                return ToolResult.FromText($"{name} = ${address:X4}");
            }
            case "remove":
            {
                string name = args.RequiredStr("name");
                if (!_symbols.Remove(name, out int address)) return ToolResult.FromText($"No symbol '{name}'.");
                if (_symbolNames.TryGetValue(address, out var shown) && shown.Equals(name, StringComparison.OrdinalIgnoreCase)) _symbolNames.Remove(address);
                return ToolResult.FromText($"Removed {name}.");
            }
            case "clear":
                _symbols.Clear();
                _symbolNames.Clear();
                return ToolResult.FromText("Symbol table cleared.");
            case "load":
            {
                string path = args.RequiredStr("path");
                if (!File.Exists(path)) throw new ToolException($"File not found: {path}");
                int n = 0;
                foreach (string raw in File.ReadLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] is ';' or '#') continue;
                    string? name = null;
                    long? value = null;
                    string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && parts[0] == "al")
                    {
                        // VICE: al C:c000 .name
                        string a = parts[1];
                        int colon = a.IndexOf(':');
                        if (colon >= 0) a = a[(colon + 1)..];
                        if (long.TryParse(a, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long v)) value = v;
                        name = parts[2].TrimStart('.');
                    }
                    else
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0)
                        {
                            name = line[..eq].Trim();
                            string rhs = line[(eq + 1)..];
                            int comment = rhs.IndexOf(';');
                            if (comment >= 0) rhs = rhs[..comment];
                            value = ToolArgs.ParseNumber(rhs);
                        }
                    }
                    if (name is null || value is null or < 0 or > 0xFFFF) continue;
                    DefineSymbol(name, (int)value.Value);
                    n++;
                }
                return ToolResult.FromText($"{n} symbol(s) loaded from {Path.GetFileName(path)}.");
            }
            default:
            {
                if (_symbols.Count == 0) return ToolResult.FromText("No symbols. 'assemble' adds its labels; 'symbols' with action=add or load adds more.");
                var list = new List<KeyValuePair<string, int>>(_symbols);
                list.Sort((x, y) => x.Value != y.Value ? x.Value.CompareTo(y.Value) : string.CompareOrdinal(x.Key, y.Key));
                var sb = new StringBuilder();
                foreach (var (name, address) in list) sb.Append('$').Append(address.ToString("X4")).Append("  ").Append(name).Append('\n');
                return ToolResult.FromText(Truncate(sb));
            }
        }
    }
}
