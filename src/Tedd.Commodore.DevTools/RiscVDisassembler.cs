using System.Linq;

namespace Tedd.Commodore.DevTools;

/// <summary>Turns an RV32IMA instruction word into text, in the syntax <see cref="RiscVAssembler"/> reads.</summary>
public static class RiscVDisassembler
{
    private static string R(uint n) => RiscVAssembler.RegisterName((int)n);

    private static string CsrName(uint csr)
    {
        foreach (var pair in RiscVAssembler.Csrs)
            if (pair.Value == csr) return pair.Key;
        return $"0x{csr:x}";
    }

    public static string Disassemble(uint ins, uint pc)
    {
        uint rd = ins >> 7 & 31, rs1 = ins >> 15 & 31, rs2 = ins >> 20 & 31, f3 = ins >> 12 & 7, f7 = ins >> 25;
        int immI = (int)ins >> 20;
        switch (ins & 0x7F)
        {
            case 0x37: return $"lui {R(rd)}, 0x{ins >> 12:x}";
            case 0x17: return $"auipc {R(rd)}, 0x{ins >> 12:x}";
            case 0x6F:
            {
                uint imm = (uint)((int)ins >> 31 << 20) | (ins & 0x000FF000) | ((ins >> 9) & 0x800) | ((ins >> 20) & 0x7FE);
                return rd == 0 ? $"j 0x{pc + imm:x}" : rd == 1 ? $"jal 0x{pc + imm:x}" : $"jal {R(rd)}, 0x{pc + imm:x}";
            }
            case 0x67:
                if (f3 != 0) break;
                if (ins == 0x00008067) return "ret";
                return rd == 0 && immI == 0 ? $"jr {R(rs1)}" : $"jalr {R(rd)}, {immI}({R(rs1)})";
            case 0x63:
            {
                string? name = f3 switch { 0 => "beq", 1 => "bne", 4 => "blt", 5 => "bge", 6 => "bltu", 7 => "bgeu", _ => null };
                if (name is null) break;
                uint imm = (uint)((int)ins >> 31 << 12) | ((ins << 4) & 0x800) | ((ins >> 20) & 0x7E0) | ((ins >> 7) & 0x1E);
                return $"{name} {R(rs1)}, {R(rs2)}, 0x{pc + imm:x}";
            }
            case 0x03:
            {
                string? name = f3 switch { 0 => "lb", 1 => "lh", 2 => "lw", 4 => "lbu", 5 => "lhu", _ => null };
                if (name is null) break;
                return $"{name} {R(rd)}, {immI}({R(rs1)})";
            }
            case 0x23:
            {
                string? name = f3 switch { 0 => "sb", 1 => "sh", 2 => "sw", _ => null };
                if (name is null) break;
                int imm = ((int)ins >> 25 << 5) | (int)rd;
                return $"{name} {R(rs2)}, {imm}({R(rs1)})";
            }
            case 0x13:
                if (ins == 0x00000013) return "nop";
                switch (f3)
                {
                    case 0: return rs1 == 0 ? $"li {R(rd)}, {immI}" : immI == 0 ? $"mv {R(rd)}, {R(rs1)}" : $"addi {R(rd)}, {R(rs1)}, {immI}";
                    case 1: if (f7 != 0) break; return $"slli {R(rd)}, {R(rs1)}, {rs2}";
                    case 2: return $"slti {R(rd)}, {R(rs1)}, {immI}";
                    case 3: return $"sltiu {R(rd)}, {R(rs1)}, {immI}";
                    case 4: return $"xori {R(rd)}, {R(rs1)}, {immI}";
                    case 5: if (f7 != 0 && f7 != 0x20) break; return $"{(f7 == 0 ? "srli" : "srai")} {R(rd)}, {R(rs1)}, {rs2}";
                    case 6: return $"ori {R(rd)}, {R(rs1)}, {immI}";
                    default: return $"andi {R(rd)}, {R(rs1)}, {immI}";
                }
                break;
            case 0x33:
            {
                string[]? names = f7 switch
                {
                    0 => new[] { "add", "sll", "slt", "sltu", "xor", "srl", "or", "and" },
                    1 => new[] { "mul", "mulh", "mulhsu", "mulhu", "div", "divu", "rem", "remu" },
                    0x20 when f3 is 0 or 5 => new[] { "sub", "", "", "", "", "sra", "", "" },
                    _ => null,
                };
                if (names is null) break;
                return $"{names[f3]} {R(rd)}, {R(rs1)}, {R(rs2)}";
            }
            case 0x0F: return "fence";
            case 0x2F:
            {
                if (f3 != 2) break;
                string? name = (ins >> 27) switch
                {
                    2 => "lr.w", 3 => "sc.w", 1 => "amoswap.w", 0 => "amoadd.w", 4 => "amoxor.w", 12 => "amoand.w", 8 => "amoor.w",
                    16 => "amomin.w", 20 => "amomax.w", 24 => "amominu.w", 28 => "amomaxu.w", _ => null,
                };
                if (name is null) break;
                return name == "lr.w" ? $"lr.w {R(rd)}, ({R(rs1)})" : $"{name} {R(rd)}, {R(rs2)}, ({R(rs1)})";
            }
            case 0x73:
            {
                if (ins == 0x00000073) return "ecall";
                if (ins == 0x00100073) return "ebreak";
                if (ins == 0x30200073) return "mret";
                if (ins == 0x10500073) return "wfi";
                if (f3 == 0 || f3 == 4) break;
                string name = new[] { "", "csrrw", "csrrs", "csrrc", "", "csrrwi", "csrrsi", "csrrci" }[f3];
                string source = f3 >= 5 ? rs1.ToString() : R(rs1);
                return $"{name} {R(rd)}, {CsrName(ins >> 20)}, {source}";
            }
        }
        return $".word 0x{ins:x8}";
    }
}
