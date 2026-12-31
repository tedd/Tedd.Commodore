using System.Text;

namespace Tedd.Commodore.DevTools;

/// <summary>Names of the I/O registers of the C64 and C128, for register dumps and the I/O write log.</summary>
public static class ChipInfo
{
    private static readonly string[] VicNames =
    {
        "SPR0 X", "SPR0 Y", "SPR1 X", "SPR1 Y", "SPR2 X", "SPR2 Y", "SPR3 X", "SPR3 Y",
        "SPR4 X", "SPR4 Y", "SPR5 X", "SPR5 Y", "SPR6 X", "SPR6 Y", "SPR7 X", "SPR7 Y",
        "SPR X MSB", "CTRL1 (RST8 ECM BMM DEN RSEL YSCROLL)", "RASTER", "LIGHT PEN X", "LIGHT PEN Y", "SPR ENABLE",
        "CTRL2 (RES MCM CSEL XSCROLL)", "SPR Y EXPAND", "MEMORY POINTERS (VM13-10 CB13-11)", "IRQ STATUS", "IRQ ENABLE",
        "SPR PRIORITY", "SPR MULTICOLOR", "SPR X EXPAND", "SPR-SPR COLLISION", "SPR-DATA COLLISION",
        "BORDER COLOR", "BACKGROUND 0", "BACKGROUND 1", "BACKGROUND 2", "BACKGROUND 3", "SPR MULTICOLOR 0", "SPR MULTICOLOR 1",
        "SPR0 COLOR", "SPR1 COLOR", "SPR2 COLOR", "SPR3 COLOR", "SPR4 COLOR", "SPR5 COLOR", "SPR6 COLOR", "SPR7 COLOR",
        "KEYBOARD K0-K2 (C128)", "CLOCK 2MHZ/TEST (C128)",
    };

    private static readonly string[] SidVoiceNames = { "FREQ LO", "FREQ HI", "PULSE LO", "PULSE HI", "CONTROL", "ATTACK/DECAY", "SUSTAIN/RELEASE" };

    private static readonly string[] SidGlobalNames = { "FILTER CUTOFF LO", "FILTER CUTOFF HI", "RESONANCE/ROUTING", "MODE/VOLUME", "POT X", "POT Y", "OSC3", "ENV3" };

    private static readonly string[] CiaNames =
    {
        "PORT A", "PORT B", "DDR A", "DDR B", "TIMER A LO", "TIMER A HI", "TIMER B LO", "TIMER B HI",
        "TOD 1/10 S", "TOD SEC", "TOD MIN", "TOD HOUR", "SERIAL DATA", "INTERRUPT CONTROL", "CONTROL A", "CONTROL B",
    };

    private static readonly string[] MmuNames =
    {
        "CR (CONFIGURATION)", "PCR A", "PCR B", "PCR C", "PCR D", "MCR (MODE)", "RCR (RAM CONFIGURATION)",
        "P0L (PAGE 0 LOW)", "P0H (PAGE 0 HIGH)", "P1L (PAGE 1 LOW)", "P1H (PAGE 1 HIGH)", "VERSION",
    };

    /// <summary>Names of the 16 VIC-II colours.</summary>
    public static readonly string[] ColorNames =
    {
        "black", "white", "red", "cyan", "purple", "green", "blue", "yellow",
        "orange", "brown", "light red", "dark grey", "grey", "light green", "light blue", "light grey",
    };

    /// <summary>Name of VIC-II register <paramref name="reg"/> (0-63).</summary>
    public static string Vic(int reg) => (reg & 0x3F) < VicNames.Length ? VicNames[reg & 0x3F] : "unused";

    /// <summary>Name of SID register <paramref name="reg"/> (0-31).</summary>
    public static string Sid(int reg)
    {
        reg &= 0x1F;
        if (reg < 21) return $"V{reg / 7 + 1} {SidVoiceNames[reg % 7]}";
        return reg < 29 ? SidGlobalNames[reg - 21] : "unused";
    }

    /// <summary>Name of CIA register <paramref name="reg"/> (0-15).</summary>
    public static string Cia(int reg) => CiaNames[reg & 0x0F];

    /// <summary>Name of MMU register <paramref name="reg"/> (0-11).</summary>
    public static string Mmu(int reg) => reg < MmuNames.Length ? MmuNames[reg] : "unused";

    /// <summary>Chip and register behind an address of the I/O area ("SID V1 CONTROL").</summary>
    public static string IoName(int address, bool c128)
    {
        int page = (address >> 8) & 0xFF;
        if (address is >= 0xFF00 and <= 0xFF04 && c128) return "MMU " + (address == 0xFF00 ? "CR" : "LCR " + (char)('A' + address - 0xFF01));
        switch (page)
        {
            case 0xD0: case 0xD1: case 0xD2: case 0xD3: return "VIC " + Vic(address);
            case 0xD4: return "SID " + Sid(address);
            case 0xD5: return c128 ? "MMU " + Mmu(address & 0x0F) : "SID " + Sid(address);
            case 0xD6: return c128 ? (address & 1) == 0 ? "VDC REGISTER SELECT" : "VDC DATA" : "SID " + Sid(address);
            case 0xD7: return c128 ? "unused" : "SID " + Sid(address);
            case 0xD8: case 0xD9: case 0xDA: case 0xDB: return $"COLOR RAM +{address & 0x3FF}";
            case 0xDC: return "CIA1 " + Cia(address);
            case 0xDD: return "CIA2 " + Cia(address);
            case 0xDE: return "I/O 1";
            case 0xDF: return "I/O 2";
            default: return "";
        }
    }

    /// <summary>What a value written to a SID control register switches on ("GATE PULSE").</summary>
    public static string SidControl(byte value)
    {
        if (value == 0) return "off";
        var sb = new StringBuilder();
        string[] bits = { "GATE", "SYNC", "RING", "TEST", "TRIANGLE", "SAW", "PULSE", "NOISE" };
        for (int i = 0; i < 8; i++)
        {
            if ((value & (1 << i)) == 0) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(bits[i]);
        }
        return sb.ToString();
    }

    /// <summary>A short reading of a value written to an I/O register, or an empty string.</summary>
    public static string Describe(int address, byte value, bool c128)
    {
        int page = (address >> 8) & 0xFF;
        if (page == 0xD4 || (!c128 && page is 0xD5 or 0xD6 or 0xD7))
        {
            int reg = address & 0x1F;
            if (reg < 21)
            {
                return (reg % 7) switch
                {
                    4 => SidControl(value),
                    5 => $"attack {value >> 4} decay {value & 15}",
                    6 => $"sustain {value >> 4} release {value & 15}",
                    _ => "",
                };
            }
            return reg switch
            {
                23 => $"resonance {value >> 4} filter voices {((value & 1) != 0 ? "1" : "")}{((value & 2) != 0 ? "2" : "")}{((value & 4) != 0 ? "3" : "")}{((value & 8) != 0 ? " ext" : "")}",
                24 => $"volume {value & 15}{((value & 0x10) != 0 ? " LP" : "")}{((value & 0x20) != 0 ? " BP" : "")}{((value & 0x40) != 0 ? " HP" : "")}{((value & 0x80) != 0 ? " 3OFF" : "")}",
                _ => "",
            };
        }
        if (page is >= 0xD0 and <= 0xD3)
        {
            int reg = address & 0x3F;
            if (reg is >= 0x20 and <= 0x2E) return ColorNames[value & 15];
            if (reg == 0x11) return $"{((value & 0x40) != 0 ? "ECM " : "")}{((value & 0x20) != 0 ? "BMM " : "")}{((value & 0x10) != 0 ? "DEN " : "blank ")}{((value & 8) != 0 ? "25 rows" : "24 rows")} yscroll {value & 7}";
            if (reg == 0x16) return $"{((value & 0x10) != 0 ? "MCM " : "")}{((value & 8) != 0 ? "40 cols" : "38 cols")} xscroll {value & 7}";
            if (reg == 0x18) return $"screen +${(value & 0xF0) << 6:X4} charset/bitmap +${(value & 0x0E) << 10:X4}";
        }
        if (page is >= 0xD8 and <= 0xDB) return ColorNames[value & 15];
        return "";
    }
}
