using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Tedd.Commodore.DevTools;

/// <summary>An error in RISC-V assembly source, with the file and line.</summary>
public sealed class RiscVAssemblyException : Exception
{
    public RiscVAssemblyException(string message) : base(message) { }
}

/// <summary>The output of <see cref="RiscVAssembler"/>.</summary>
public sealed class RiscVAssembly
{
    /// <summary>Address of the first byte of <see cref="Data"/>.</summary>
    public uint Origin { get; init; }
    /// <summary>The bytes from the lowest to the highest address that the source wrote; gaps are zero.</summary>
    public byte[] Data { get; init; } = Array.Empty<byte>();
    /// <summary>The label _start, or <see cref="Origin"/> when the source has none.</summary>
    public uint Entry { get; init; }
    /// <summary>Labels and constants.</summary>
    public IReadOnlyDictionary<string, long> Symbols { get; init; } = new Dictionary<string, long>();
    /// <summary>Address, bytes and source text of each line that made output.</summary>
    public IReadOnlyList<string> Listing { get; init; } = Array.Empty<string>();
}

/// <summary>
/// A small assembler for the cartridge co-processor: RV32I, M, A, Zicsr and the usual pseudo-instructions, in the
/// syntax of the GNU assembler. It makes a flat image, no object files.
/// <para>
/// Labels end with a colon. Constants: <c>name = expression</c> or <c>.equ name, expression</c>. Comments start
/// with <c>#</c>, <c>//</c> or <c>;</c>. Numbers: decimal, 0x hex, 0b binary, 'c' character. Operators:
/// <c>+ - * / % &amp; | ^ ~ &lt;&lt; &gt;&gt;</c>, parentheses, <c>.</c> (the current address), <c>%hi(x)</c> and <c>%lo(x)</c>.
/// Directives: .org .word .half .byte .ascii .asciz .string .zero .space .align .balign .equ .set .include .incbin;
/// .text .data .section .globl .global .option and similar are ignored.
/// </para>
/// </summary>
public static class RiscVAssembler
{
    private static readonly string[] AbiNames =
    {
        "zero", "ra", "sp", "gp", "tp", "t0", "t1", "t2", "s0", "s1", "a0", "a1", "a2", "a3", "a4", "a5",
        "a6", "a7", "s2", "s3", "s4", "s5", "s6", "s7", "s8", "s9", "s10", "s11", "t3", "t4", "t5", "t6",
    };

    /// <summary>The ABI name of a register (x10 is "a0").</summary>
    public static string RegisterName(int index) => AbiNames[index & 31];

    private static readonly Dictionary<string, int> Registers = MakeRegisters();

    private static Dictionary<string, int> MakeRegisters()
    {
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 32; i++) { d["x" + i] = i; d[AbiNames[i]] = i; }
        d["fp"] = 8;
        return d;
    }

    /// <summary>Names of the control and status registers.</summary>
    public static readonly IReadOnlyDictionary<string, int> Csrs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["mstatus"] = 0x300, ["misa"] = 0x301, ["mie"] = 0x304, ["mtvec"] = 0x305, ["mscratch"] = 0x340, ["mepc"] = 0x341,
        ["mcause"] = 0x342, ["mtval"] = 0x343, ["mip"] = 0x344, ["mcycle"] = 0xB00, ["mcycleh"] = 0xB80, ["minstret"] = 0xB02,
        ["minstreth"] = 0xB82, ["cycle"] = 0xC00, ["time"] = 0xC01, ["instret"] = 0xC02, ["cycleh"] = 0xC80, ["timeh"] = 0xC81,
        ["instreth"] = 0xC82, ["mvendorid"] = 0xF11, ["marchid"] = 0xF12, ["mimpid"] = 0xF13, ["mhartid"] = 0xF14,
    };

    // name -> (funct7, funct3)
    private static readonly Dictionary<string, (uint F7, uint F3)> RegOps = new()
    {
        ["add"] = (0, 0), ["sub"] = (0x20, 0), ["sll"] = (0, 1), ["slt"] = (0, 2), ["sltu"] = (0, 3), ["xor"] = (0, 4),
        ["srl"] = (0, 5), ["sra"] = (0x20, 5), ["or"] = (0, 6), ["and"] = (0, 7),
        ["mul"] = (1, 0), ["mulh"] = (1, 1), ["mulhsu"] = (1, 2), ["mulhu"] = (1, 3), ["div"] = (1, 4), ["divu"] = (1, 5),
        ["rem"] = (1, 6), ["remu"] = (1, 7),
    };
    private static readonly Dictionary<string, uint> ImmOps = new() { ["addi"] = 0, ["slti"] = 2, ["sltiu"] = 3, ["xori"] = 4, ["ori"] = 6, ["andi"] = 7 };
    private static readonly Dictionary<string, (uint F7, uint F3)> ShiftOps = new() { ["slli"] = (0, 1), ["srli"] = (0, 5), ["srai"] = (0x20, 5) };
    private static readonly Dictionary<string, uint> Loads = new() { ["lb"] = 0, ["lh"] = 1, ["lw"] = 2, ["lbu"] = 4, ["lhu"] = 5 };
    private static readonly Dictionary<string, uint> Stores = new() { ["sb"] = 0, ["sh"] = 1, ["sw"] = 2 };
    private static readonly Dictionary<string, uint> Branches = new() { ["beq"] = 0, ["bne"] = 1, ["blt"] = 4, ["bge"] = 5, ["bltu"] = 6, ["bgeu"] = 7 };
    private static readonly Dictionary<string, string> SwappedBranches = new() { ["bgt"] = "blt", ["ble"] = "bge", ["bgtu"] = "bltu", ["bleu"] = "bgeu" };
    private static readonly Dictionary<string, uint> CsrOps = new() { ["csrrw"] = 1, ["csrrs"] = 2, ["csrrc"] = 3, ["csrrwi"] = 5, ["csrrsi"] = 6, ["csrrci"] = 7 };
    private static readonly Dictionary<string, uint> Atomics = new()
    {
        ["lr.w"] = 2, ["sc.w"] = 3, ["amoswap.w"] = 1, ["amoadd.w"] = 0, ["amoxor.w"] = 4, ["amoand.w"] = 12, ["amoor.w"] = 8,
        ["amomin.w"] = 16, ["amomax.w"] = 20, ["amominu.w"] = 24, ["amomaxu.w"] = 28,
    };

    private sealed class State
    {
        public readonly Dictionary<string, long> Symbols = new(StringComparer.Ordinal);
        public readonly SortedDictionary<uint, byte> Output = new();
        public readonly List<int> Sizes = new();
        public readonly List<string> Listing = new();
        public Func<string, byte[]>? ReadFile;
        public int Pass, Statement, Depth;
        public uint Pc;
        public bool Unresolved;
        public string Where = "";
    }

    /// <summary>
    /// Assembles <paramref name="source"/>. <paramref name="origin"/> is the address of the first statement (.org
    /// changes it). <paramref name="readFile"/> gives the content of a file for .include and .incbin.
    /// </summary>
    public static RiscVAssembly Assemble(string source, uint origin = 0, Func<string, byte[]>? readFile = null, string name = "<input>")
    {
        var st = new State { ReadFile = readFile };
        for (st.Pass = 1; st.Pass <= 2; st.Pass++)
        {
            st.Pc = origin;
            st.Statement = 0;
            Run(st, source, name);
        }
        uint low = origin, high = origin;
        if (st.Output.Count > 0)
        {
            low = st.Output.Keys.First();
            high = st.Output.Keys.Last() + 1;
        }
        if ((long)high - low > 64L << 20) throw new RiscVAssemblyException($"The image is from ${low:X8} to ${high:X8}: more than 64 MiB.");
        var data = new byte[high - low];
        foreach (var (address, value) in st.Output) data[address - low] = value;
        return new RiscVAssembly
        {
            Origin = low,
            Data = data,
            Entry = st.Symbols.TryGetValue("_start", out long start) ? (uint)start : low,
            Symbols = st.Symbols,
            Listing = st.Listing,
        };
    }

    private static void Run(State st, string source, string name)
    {
        if (++st.Depth > 16) throw new RiscVAssemblyException(".include is nested more than 16 levels.");
        string[] lines = source.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            st.Where = $"{name}:{i + 1}";
            try
            {
                Line(st, lines[i]);
            }
            catch (RiscVAssemblyException) { throw; }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException or KeyNotFoundException or InvalidOperationException)
            {
                throw new RiscVAssemblyException($"{st.Where}: {e.Message}\n    {lines[i].Trim()}");
            }
        }
        st.Depth--;
    }

    private static string StripComment(string line)
    {
        bool quote = false;
        char q = '"';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote)
            {
                if (c == '\\') i++;
                else if (c == q) quote = false;
            }
            else if (c == '"' || (c == '\'' && i + 2 < line.Length && (line[i + 2] == '\'' || line[i + 1] == '\\'))) { quote = true; q = c; }
            else if (c == '#' || c == ';' || (c == '/' && i + 1 < line.Length && line[i + 1] == '/')) return line[..i];
        }
        return line;
    }

    private static bool IsNameStart(char c) => char.IsLetter(c) || c == '_' || c == '.' || c == '$';
    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '$';

    private static void Line(State st, string raw)
    {
        string line = StripComment(raw).Trim();
        // labels
        while (line.Length > 0 && IsNameStart(line[0]))
        {
            int j = 1;
            while (j < line.Length && IsNameChar(line[j])) j++;
            if (j < line.Length && line[j] == ':')
            {
                Define(st, line[..j], st.Pc);
                line = line[(j + 1)..].TrimStart();
            }
            else break;
        }
        if (line.Length == 0) return;

        // name = expression
        int eq = line.IndexOf('=');
        if (eq > 0 && IsNameStart(line[0]) && line[..eq].Trim().All(IsNameChar) && (eq + 1 >= line.Length || line[eq + 1] != '='))
        {
            string constant = line[..eq].Trim();
            long value = Eval(st, line[(eq + 1)..]);
            if (constant == ".") st.Pc = (uint)value;
            else Define(st, constant, value, constant: true);
            return;
        }

        int sp = 0;
        while (sp < line.Length && !char.IsWhiteSpace(line[sp])) sp++;
        string op = line[..sp].ToLowerInvariant();
        string rest = line[sp..].Trim();
        uint start = st.Pc;
        int outputBefore = st.Listing.Count;
        if (op[0] == '.') Directive(st, op, rest);
        else Instruction(st, op, SplitOperands(rest));
        if (st.Pass == 2 && st.Pc != start && st.Depth == 1)
        {
            var sb = new StringBuilder($"{start:X8}  ");
            uint n = Math.Min(st.Pc - start, 8);
            if (st.Pc - start == 4 || st.Pc - start == 8)
                for (uint a = start; a < st.Pc; a += 4)
                    sb.Append($"{(uint)(Byte(st, a) | Byte(st, a + 1) << 8 | Byte(st, a + 2) << 16 | Byte(st, a + 3) << 24):X8} ");
            else
                for (uint a = start; a < start + n; a++) sb.Append($"{Byte(st, a):X2}");
            st.Listing.Add(sb.ToString().PadRight(30) + raw.Trim());
        }
        _ = outputBefore;
    }

    private static byte Byte(State st, uint address) => st.Output.TryGetValue(address, out byte b) ? b : (byte)0;

    private static void Define(State st, string name, long value, bool constant = false)
    {
        if (Registers.ContainsKey(name)) throw new RiscVAssemblyException($"{st.Where}: '{name}' is a register name.");
        if (st.Pass == 1 && !constant && st.Symbols.ContainsKey(name))
            throw new RiscVAssemblyException($"{st.Where}: the label '{name}' is defined two times.");
        if (st.Pass == 2 && !constant && st.Symbols[name] != value)
            throw new RiscVAssemblyException($"{st.Where}: the label '{name}' moved between the passes (${st.Symbols[name]:X} to ${value:X}).");
        st.Symbols[name] = value;
    }

    private static List<string> SplitOperands(string text)
    {
        var list = new List<string>();
        int depth = 0, start = 0;
        bool quote = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote) { if (c == '\\') i++; else if (c == '"') quote = false; }
            else if (c == '"') quote = true;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ',' && depth == 0) { list.Add(text[start..i].Trim()); start = i + 1; }
        }
        if (text.Trim().Length > 0) list.Add(text[start..].Trim());
        return list;
    }

    #region Output

    private static void Emit8(State st, uint value)
    {
        if (st.Pass == 2) st.Output[st.Pc] = (byte)value;
        st.Pc++;
    }

    private static void Emit32(State st, uint value)
    {
        for (int i = 0; i < 4; i++) Emit8(st, value >> (8 * i));
    }

    private static string Unquote(State st, string text)
    {
        text = text.Trim();
        if (text.Length < 2 || text[0] != '"' || text[^1] != '"') throw new RiscVAssemblyException($"{st.Where}: a string in double quotes is necessary.");
        var sb = new StringBuilder();
        for (int i = 1; i < text.Length - 1; i++)
        {
            char c = text[i];
            if (c != '\\') { sb.Append(c); continue; }
            c = text[++i];
            switch (c)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case '0': sb.Append('\0'); break;
                case 'x': sb.Append((char)Convert.ToInt32(text.Substring(i + 1, 2), 16)); i += 2; break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static void Directive(State st, string op, string rest)
    {
        var args = SplitOperands(rest);
        switch (op)
        {
            case ".org":
                st.Pc = (uint)Eval(st, rest);
                break;
            case ".word": case ".long": case ".4byte": case ".int":
                foreach (var a in args) Emit32(st, (uint)Eval(st, a));
                break;
            case ".half": case ".short": case ".2byte":
                foreach (var a in args) { uint v = (uint)Eval(st, a); Emit8(st, v); Emit8(st, v >> 8); }
                break;
            case ".byte":
                foreach (var a in args) Emit8(st, (uint)Eval(st, a));
                break;
            case ".ascii": case ".asciz": case ".string":
                foreach (var a in args)
                {
                    foreach (char c in Unquote(st, a)) Emit8(st, c);
                    if (op != ".ascii") Emit8(st, 0);
                }
                break;
            case ".zero": case ".space": case ".skip":
            {
                long n = Eval(st, args[0]);
                uint fill = args.Count > 1 ? (uint)Eval(st, args[1]) : 0;
                if (n < 0 || n > 64L << 20) throw new RiscVAssemblyException($"{st.Where}: {op} {n} is not possible.");
                for (long i = 0; i < n; i++) Emit8(st, fill);
                break;
            }
            case ".align": case ".p2align": case ".balign":
            {
                long n = Eval(st, args[0]);
                long size = op == ".balign" ? n : 1L << (int)n;
                if (size < 1 || size > 65536 || (size & (size - 1)) != 0) throw new RiscVAssemblyException($"{st.Where}: the alignment must be a power of two up to 65536.");
                while (st.Pc % size != 0) Emit8(st, 0);
                break;
            }
            case ".equ": case ".set":
                if (args.Count != 2) throw new RiscVAssemblyException($"{st.Where}: {op} name, value");
                Define(st, args[0], Eval(st, args[1]), constant: true);
                break;
            case ".include":
            {
                string file = Unquote(st, rest);
                if (st.ReadFile is null) throw new RiscVAssemblyException($"{st.Where}: .include is not possible here (the source has no directory).");
                string where = st.Where;
                Run(st, Encoding.UTF8.GetString(st.ReadFile(file)), file);
                st.Where = where;
                break;
            }
            case ".incbin":
            {
                if (st.ReadFile is null) throw new RiscVAssemblyException($"{st.Where}: .incbin is not possible here (the source has no directory).");
                foreach (byte b in st.ReadFile(Unquote(st, rest))) Emit8(st, b);
                break;
            }
            case ".text": case ".data": case ".bss": case ".rodata": case ".section": case ".globl": case ".global": case ".local":
            case ".option": case ".type": case ".size": case ".file": case ".attribute": case ".ident": case ".weak":
                break;
            default:
                throw new RiscVAssemblyException($"{st.Where}: unknown directive '{op}'.");
        }
    }

    #endregion

    #region Expressions

    private ref struct Cursor
    {
        public ReadOnlySpan<char> Text;
        public int Pos;
        public void Skip() { while (Pos < Text.Length && char.IsWhiteSpace(Text[Pos])) Pos++; }
        public char Peek() { Skip(); return Pos < Text.Length ? Text[Pos] : '\0'; }
        public bool Take(string s)
        {
            Skip();
            if (Text[Pos..].StartsWith(s)) { Pos += s.Length; return true; }
            return false;
        }
    }

    private static long Eval(State st, string text)
    {
        var c = new Cursor { Text = text.AsSpan() };
        long value = Or(st, ref c);
        c.Skip();
        if (c.Pos != text.Length) throw new RiscVAssemblyException($"{st.Where}: cannot read '{text.Trim()}' (problem at '{text[c.Pos..]}').");
        return value;
    }

    private static long Or(State st, ref Cursor c)
    {
        long v = Xor(st, ref c);
        while (c.Peek() == '|') { c.Pos++; v |= Xor(st, ref c); }
        return v;
    }

    private static long Xor(State st, ref Cursor c)
    {
        long v = And(st, ref c);
        while (c.Peek() == '^') { c.Pos++; v ^= And(st, ref c); }
        return v;
    }

    private static long And(State st, ref Cursor c)
    {
        long v = Shift(st, ref c);
        while (c.Peek() == '&') { c.Pos++; v &= Shift(st, ref c); }
        return v;
    }

    private static long Shift(State st, ref Cursor c)
    {
        long v = Sum(st, ref c);
        while (true)
        {
            if (c.Take("<<")) v <<= (int)Sum(st, ref c);
            else if (c.Take(">>")) v >>= (int)Sum(st, ref c);
            else return v;
        }
    }

    private static long Sum(State st, ref Cursor c)
    {
        long v = Product(st, ref c);
        while (true)
        {
            char p = c.Peek();
            if (p == '+') { c.Pos++; v += Product(st, ref c); }
            else if (p == '-') { c.Pos++; v -= Product(st, ref c); }
            else return v;
        }
    }

    private static long Product(State st, ref Cursor c)
    {
        long v = Unary(st, ref c);
        while (true)
        {
            char p = c.Peek();
            if (p == '*') { c.Pos++; v *= Unary(st, ref c); }
            else if (p == '/' || p == '%')
            {
                // %hi( and %lo( are not operators
                if (p == '%' && (c.Text[c.Pos..].StartsWith("%hi(") || c.Text[c.Pos..].StartsWith("%lo("))) return v;
                c.Pos++;
                long d = Unary(st, ref c);
                if (d == 0) { if (st.Unresolved || st.Pass == 1) d = 1; else throw new RiscVAssemblyException($"{st.Where}: division by zero."); }
                v = p == '/' ? v / d : v % d;
            }
            else return v;
        }
    }

    private static long Unary(State st, ref Cursor c)
    {
        char p = c.Peek();
        if (p == '-') { c.Pos++; return -Unary(st, ref c); }
        if (p == '+') { c.Pos++; return Unary(st, ref c); }
        if (p == '~') { c.Pos++; return ~Unary(st, ref c); }
        if (p == '(')
        {
            c.Pos++;
            long v = Or(st, ref c);
            if (!c.Take(")")) throw new RiscVAssemblyException($"{st.Where}: ')' is missing.");
            return v;
        }
        if (c.Take("%hi(") || c.Take("%lo("))
        {
            bool hi = c.Text[c.Pos - 3] == 'h';
            long v = Or(st, ref c);
            if (!c.Take(")")) throw new RiscVAssemblyException($"{st.Where}: ')' is missing.");
            uint u = (uint)v;
            return hi ? ((u + 0x800) >> 12) & 0xFFFFF : (long)(int)(u << 20) >> 20;
        }
        if (p == '\'')
        {
            int i = c.Pos + 1;
            char ch = c.Text[i];
            if (ch == '\\') { ch = c.Text[++i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0', var o => o }; }
            if (i + 1 >= c.Text.Length || c.Text[i + 1] != '\'') throw new RiscVAssemblyException($"{st.Where}: a character constant is 'c'.");
            c.Pos = i + 2;
            return ch;
        }
        if (char.IsDigit(p))
        {
            int s = c.Pos;
            while (c.Pos < c.Text.Length && char.IsLetterOrDigit(c.Text[c.Pos])) c.Pos++;
            string t = c.Text[s..c.Pos].ToString();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return long.Parse(t[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (t.StartsWith("0b", StringComparison.OrdinalIgnoreCase)) return Convert.ToInt64(t[2..], 2);
            return long.Parse(t, CultureInfo.InvariantCulture);
        }
        if (IsNameStart(p))
        {
            int s = c.Pos;
            while (c.Pos < c.Text.Length && IsNameChar(c.Text[c.Pos])) c.Pos++;
            string name = c.Text[s..c.Pos].ToString();
            if (name == ".") return st.Pc;
            if (st.Symbols.TryGetValue(name, out long v)) return v;
            if (st.Pass == 1) { st.Unresolved = true; return 0; }
            throw new RiscVAssemblyException($"{st.Where}: the symbol '{name}' is not defined.");
        }
        throw new RiscVAssemblyException($"{st.Where}: a value is missing at '{c.Text[c.Pos..].ToString()}'.");
    }

    #endregion

    #region Instructions

    private static int Reg(State st, string text)
    {
        if (Registers.TryGetValue(text.Trim(), out int r)) return r;
        throw new RiscVAssemblyException($"{st.Where}: '{text}' is not a register (x0-x31, zero ra sp gp tp t0-t6 s0-s11 a0-a7).");
    }

    // "offset(register)"
    private static (int Reg, long Offset) Mem(State st, string text)
    {
        text = text.Trim();
        int open = text.LastIndexOf('(');
        if (open < 0 || text[^1] != ')') throw new RiscVAssemblyException($"{st.Where}: '{text}' is not offset(register).");
        int reg = Reg(st, text[(open + 1)..^1]);
        string offset = text[..open].Trim();
        return (reg, offset.Length == 0 ? 0 : Eval(st, offset));
    }

    private static uint Imm12(State st, long value, string what)
    {
        if (value >= 0xFFFFF800 && value <= 0xFFFFFFFF) value -= 0x100000000;
        if (value < -2048 || value > 2047)
        {
            if (st.Pass == 1) return 0;
            throw new RiscVAssemblyException($"{st.Where}: the {what} {value} does not fit in 12 bits (-2048 to 2047). Use li, or lui with %hi and %lo.");
        }
        return (uint)value & 0xFFF;
    }

    private static uint RType(uint f7, int rs2, int rs1, uint f3, int rd, uint op) =>
        f7 << 25 | (uint)rs2 << 20 | (uint)rs1 << 15 | f3 << 12 | (uint)rd << 7 | op;

    private static uint IType(uint imm, int rs1, uint f3, int rd, uint op) => imm << 20 | (uint)rs1 << 15 | f3 << 12 | (uint)rd << 7 | op;

    private static uint Branch(State st, uint f3, int rs1, int rs2, string target)
    {
        long offset = Eval(st, target) - st.Pc;
        if (st.Pass == 2 && (offset < -4096 || offset > 4094 || (offset & 1) != 0))
            throw new RiscVAssemblyException($"{st.Where}: the branch target is {offset} bytes away (-4096 to 4094 is possible). Use the opposite branch over a 'j'.");
        uint o = (uint)offset;
        return (o >> 12 & 1) << 31 | (o >> 5 & 0x3F) << 25 | (uint)rs2 << 20 | (uint)rs1 << 15 | f3 << 12 | (o >> 1 & 0xF) << 8 | (o >> 11 & 1) << 7 | 0x63;
    }

    private static uint Jal(State st, int rd, string target)
    {
        long offset = Eval(st, target) - st.Pc;
        if (st.Pass == 2 && (offset < -(1 << 20) || offset >= 1 << 20 || (offset & 1) != 0))
            throw new RiscVAssemblyException($"{st.Where}: the jump target is {offset} bytes away (1 MiB is possible). Use 'la' and 'jalr'.");
        uint o = (uint)offset;
        return (o >> 20 & 1) << 31 | (o >> 1 & 0x3FF) << 21 | (o >> 11 & 1) << 20 | (o >> 12 & 0xFF) << 12 | (uint)rd << 7 | 0x6F;
    }

    private static int Csr(State st, string text)
    {
        if (Csrs.TryGetValue(text.Trim(), out int csr)) return csr;
        long v = Eval(st, text);
        if (v < 0 || v > 0xFFF) throw new RiscVAssemblyException($"{st.Where}: '{text}' is not a CSR.");
        return (int)v;
    }

    private static void Need(State st, string op, List<string> a, int count, string form)
    {
        if (a.Count != count) throw new RiscVAssemblyException($"{st.Where}: {op} {form}");
    }

    // li and la: one or two instructions; the size is decided in pass 1 and kept in pass 2.
    private static void LoadImmediate(State st, int rd, string expression, bool always8)
    {
        st.Unresolved = false;
        long value = Eval(st, expression);
        if (value < int.MinValue || value > uint.MaxValue) throw new RiscVAssemblyException($"{st.Where}: {value} does not fit in 32 bits.");
        uint v = (uint)value;
        int size;
        if (st.Pass == 1)
        {
            bool small = (int)v >= -2048 && (int)v <= 2047;
            size = always8 || st.Unresolved || !(small || (v & 0xFFF) == 0) ? 8 : 4;
            st.Sizes.Add(size);
        }
        else size = st.Sizes[st.Statement];
        st.Statement++;
        if (size == 4)
        {
            if ((v & 0xFFF) == 0 && v != 0) Emit32(st, v | (uint)rd << 7 | 0x37);
            else Emit32(st, IType(v & 0xFFF, 0, 0, rd, 0x13));
            return;
        }
        uint hi = (v + 0x800) & 0xFFFFF000;
        Emit32(st, hi | (uint)rd << 7 | 0x37);
        Emit32(st, IType((v - hi) & 0xFFF, rd, 0, rd, 0x13));
    }

    private static void Instruction(State st, string op, List<string> a)
    {
        if (RegOps.TryGetValue(op, out var r))
        {
            Need(st, op, a, 3, "rd, rs1, rs2");
            Emit32(st, RType(r.F7, Reg(st, a[2]), Reg(st, a[1]), r.F3, Reg(st, a[0]), 0x33));
        }
        else if (ImmOps.TryGetValue(op, out uint f3))
        {
            Need(st, op, a, 3, "rd, rs1, immediate");
            Emit32(st, IType(Imm12(st, Eval(st, a[2]), "immediate"), Reg(st, a[1]), f3, Reg(st, a[0]), 0x13));
        }
        else if (ShiftOps.TryGetValue(op, out var s))
        {
            Need(st, op, a, 3, "rd, rs1, amount");
            long amount = Eval(st, a[2]);
            if (amount < 0 || amount > 31) throw new RiscVAssemblyException($"{st.Where}: the shift amount is 0 to 31.");
            Emit32(st, RType(s.F7, (int)amount, Reg(st, a[1]), s.F3, Reg(st, a[0]), 0x13));
        }
        else if (Loads.TryGetValue(op, out f3))
        {
            Need(st, op, a, 2, "rd, offset(rs1)");
            var m = Mem(st, a[1]);
            Emit32(st, IType(Imm12(st, m.Offset, "offset"), m.Reg, f3, Reg(st, a[0]), 0x03));
        }
        else if (Stores.TryGetValue(op, out f3))
        {
            Need(st, op, a, 2, "rs2, offset(rs1)");
            var m = Mem(st, a[1]);
            uint imm = Imm12(st, m.Offset, "offset");
            Emit32(st, (imm >> 5) << 25 | (uint)Reg(st, a[0]) << 20 | (uint)m.Reg << 15 | f3 << 12 | (imm & 31) << 7 | 0x23);
        }
        else if (Branches.TryGetValue(op, out f3))
        {
            Need(st, op, a, 3, "rs1, rs2, target");
            Emit32(st, Branch(st, f3, Reg(st, a[0]), Reg(st, a[1]), a[2]));
        }
        else if (SwappedBranches.TryGetValue(op, out string? swapped))
        {
            Need(st, op, a, 3, "rs1, rs2, target");
            Emit32(st, Branch(st, Branches[swapped], Reg(st, a[1]), Reg(st, a[0]), a[2]));
        }
        else if (CsrOps.TryGetValue(op, out f3))
        {
            Need(st, op, a, 3, "rd, csr, source");
            long source = f3 >= 5 ? Eval(st, a[2]) : Reg(st, a[2]);
            if (source < 0 || source > 31) throw new RiscVAssemblyException($"{st.Where}: the immediate of {op} is 0 to 31.");
            Emit32(st, IType((uint)Csr(st, a[1]), (int)source, f3, Reg(st, a[0]), 0x73));
        }
        else if (Atomics.TryGetValue(op, out uint f5))
        {
            bool lr = op == "lr.w";
            Need(st, op, a, lr ? 2 : 3, lr ? "rd, (rs1)" : "rd, rs2, (rs1)");
            var m = Mem(st, a[^1]);
            if (m.Offset != 0) throw new RiscVAssemblyException($"{st.Where}: {op} takes (register) without an offset.");
            Emit32(st, RType(f5 << 2, lr ? 0 : Reg(st, a[1]), m.Reg, 2, Reg(st, a[0]), 0x2F));
        }
        else switch (op)
        {
            case "lui": case "auipc":
            {
                Need(st, op, a, 2, "rd, immediate (20 bits)");
                long v = Eval(st, a[1]);
                if (v < 0 || v > 0xFFFFF) { if (st.Pass == 2) throw new RiscVAssemblyException($"{st.Where}: the immediate of {op} is 0 to 0xFFFFF (use %hi)."); v = 0; }
                Emit32(st, (uint)v << 12 | (uint)Reg(st, a[0]) << 7 | (op == "lui" ? 0x37u : 0x17u));
                break;
            }
            case "jal":
                if (a.Count == 1) Emit32(st, Jal(st, 1, a[0]));
                else { Need(st, op, a, 2, "rd, target"); Emit32(st, Jal(st, Reg(st, a[0]), a[1])); }
                break;
            case "jalr":
                if (a.Count == 1) Emit32(st, IType(0, Reg(st, a[0]), 0, 1, 0x67));
                else if (a.Count == 2) { var m = Mem(st, a[1]); Emit32(st, IType(Imm12(st, m.Offset, "offset"), m.Reg, 0, Reg(st, a[0]), 0x67)); }
                else { Need(st, op, a, 3, "rd, rs1, offset"); Emit32(st, IType(Imm12(st, Eval(st, a[2]), "offset"), Reg(st, a[1]), 0, Reg(st, a[0]), 0x67)); }
                break;
            case "ecall": Emit32(st, 0x00000073); break;
            case "ebreak": Emit32(st, 0x00100073); break;
            case "mret": Emit32(st, 0x30200073); break;
            case "wfi": Emit32(st, 0x10500073); break;
            case "fence": Emit32(st, 0x0FF0000F); break;
            case "nop": Emit32(st, 0x00000013); break;
            case "li": Need(st, op, a, 2, "rd, value"); LoadImmediate(st, Reg(st, a[0]), a[1], false); break;
            case "la": Need(st, op, a, 2, "rd, symbol"); LoadImmediate(st, Reg(st, a[0]), a[1], true); break;
            case "mv": Need(st, op, a, 2, "rd, rs"); Emit32(st, IType(0, Reg(st, a[1]), 0, Reg(st, a[0]), 0x13)); break;
            case "not": Need(st, op, a, 2, "rd, rs"); Emit32(st, IType(0xFFF, Reg(st, a[1]), 4, Reg(st, a[0]), 0x13)); break;
            case "neg": Need(st, op, a, 2, "rd, rs"); Emit32(st, RType(0x20, Reg(st, a[1]), 0, 0, Reg(st, a[0]), 0x33)); break;
            case "seqz": Need(st, op, a, 2, "rd, rs"); Emit32(st, IType(1, Reg(st, a[1]), 3, Reg(st, a[0]), 0x13)); break;
            case "snez": Need(st, op, a, 2, "rd, rs"); Emit32(st, RType(0, Reg(st, a[1]), 0, 3, Reg(st, a[0]), 0x33)); break;
            case "sltz": Need(st, op, a, 2, "rd, rs"); Emit32(st, RType(0, 0, Reg(st, a[1]), 2, Reg(st, a[0]), 0x33)); break;
            case "sgtz": Need(st, op, a, 2, "rd, rs"); Emit32(st, RType(0, Reg(st, a[1]), 0, 2, Reg(st, a[0]), 0x33)); break;
            case "beqz": Need(st, op, a, 2, "rs, target"); Emit32(st, Branch(st, 0, Reg(st, a[0]), 0, a[1])); break;
            case "bnez": Need(st, op, a, 2, "rs, target"); Emit32(st, Branch(st, 1, Reg(st, a[0]), 0, a[1])); break;
            case "bgez": Need(st, op, a, 2, "rs, target"); Emit32(st, Branch(st, 5, Reg(st, a[0]), 0, a[1])); break;
            case "bltz": Need(st, op, a, 2, "rs, target"); Emit32(st, Branch(st, 4, Reg(st, a[0]), 0, a[1])); break;
            case "blez": Need(st, op, a, 2, "rs, target"); Emit32(st, Branch(st, 5, 0, Reg(st, a[0]), a[1])); break;
            case "bgtz": Need(st, op, a, 2, "rs, target"); Emit32(st, Branch(st, 4, 0, Reg(st, a[0]), a[1])); break;
            case "j": Need(st, op, a, 1, "target"); Emit32(st, Jal(st, 0, a[0])); break;
            case "call": Need(st, op, a, 1, "target"); Emit32(st, Jal(st, 1, a[0])); break;
            case "tail": Need(st, op, a, 1, "target"); Emit32(st, Jal(st, 0, a[0])); break;
            case "jr": Need(st, op, a, 1, "rs"); Emit32(st, IType(0, Reg(st, a[0]), 0, 0, 0x67)); break;
            case "ret": Need(st, op, a, 0, "(no operands)"); Emit32(st, 0x00008067); break;
            case "csrr": Need(st, op, a, 2, "rd, csr"); Emit32(st, IType((uint)Csr(st, a[1]), 0, 2, Reg(st, a[0]), 0x73)); break;
            case "csrw": Need(st, op, a, 2, "csr, rs"); Emit32(st, IType((uint)Csr(st, a[0]), Reg(st, a[1]), 1, 0, 0x73)); break;
            case "csrs": Need(st, op, a, 2, "csr, rs"); Emit32(st, IType((uint)Csr(st, a[0]), Reg(st, a[1]), 2, 0, 0x73)); break;
            case "csrc": Need(st, op, a, 2, "csr, rs"); Emit32(st, IType((uint)Csr(st, a[0]), Reg(st, a[1]), 3, 0, 0x73)); break;
            case "csrwi": case "csrsi": case "csrci":
            {
                Need(st, op, a, 2, "csr, immediate");
                long v = Eval(st, a[1]);
                if (v < 0 || v > 31) throw new RiscVAssemblyException($"{st.Where}: the immediate of {op} is 0 to 31.");
                Emit32(st, IType((uint)Csr(st, a[0]), (int)v, op == "csrwi" ? 5u : op == "csrsi" ? 6u : 7u, 0, 0x73));
                break;
            }
            default:
                throw new RiscVAssemblyException($"{st.Where}: unknown instruction '{op}'.");
        }
    }

    #endregion
}
