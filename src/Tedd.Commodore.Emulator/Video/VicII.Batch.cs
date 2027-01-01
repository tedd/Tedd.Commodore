using System;
using Tedd.Commodore.Emulator.Machines;

namespace Tedd.Commodore.Emulator.Video;

/// <summary>
/// What a machine needs to let the VIC lag behind the CPU: the cycle in which a line to the CPU can change next, the
/// registers and bus values that follow from the position alone, and the memory the VIC reads while the CPU runs.
/// </summary>
public sealed partial class VicII
{
    /// <summary>Cycles until the last cycle of the frame is done (a whole frame when it is done now).</summary>
    internal int CyclesToFrameEnd
    {
        get
        {
            int n = (_linesPerFrame - 1 - _line) * _cyclesPerLine + _cyclesPerLine - _cycle;
            return n > 0 ? n : n + _linesPerFrame * _cyclesPerLine;
        }
    }

    /// <summary>The same as <paramref name="cycles"/> calls of <see cref="Clock"/>.</summary>
    internal void Run(int cycles)
    {
        for (; cycles > 0; cycles--) Clock();
    }

    /// <summary>The RASTER register after <paramref name="cycles"/> more cycles.</summary>
    private int RasterAfter(int cycles)
    {
        if (cycles == 0) return _raster;
        int position = _line * _cyclesPerLine + _cycle - 1 + cycles;
        int line = position / _cyclesPerLine;
        bool firstCycle = position - line * _cyclesPerLine == 0;
        if (line >= _linesPerFrame) line -= _linesPerFrame;
        if (line == 0 && firstCycle) return cycles >= _cyclesPerLine ? _linesPerFrame - 1 : _raster;
        return line;
    }

    /// <summary>$D011 or $D012 as the CPU reads them after <paramref name="cycles"/> more cycles.</summary>
    internal byte ReadRaster(int reg, int cycles)
    {
        int raster = RasterAfter(cycles);
        return reg == 0x12 ? (byte)raster : (byte)((_regs[0x11] & 0x7F) | ((raster & 0x100) >> 1));
    }

    /// <summary>True for a register whose value can change without a write of the CPU, apart from $D011 and $D012.</summary>
    internal static bool IsVolatileRegister(int reg) => reg is 0x19 or 0x1E or 0x1F;

    /// <summary>True for a register that takes part in BA or in the interrupt output.</summary>
    internal static bool IsLineRegister(int reg) =>
        reg < 0x10 ? (reg & 1) != 0 : reg is 0x11 or 0x12 or 0x15 or 0x17 or 0x19 or 0x1A or 0x30;

    /// <summary>
    /// Number of cycles (1 or more) to the first cycle in which <see cref="Ba"/> or <see cref="Irq"/> can change if
    /// the CPU writes no register. The result may be too small but never too large.
    /// </summary>
    internal int CyclesToLineChange()
    {
        int perLine = _cyclesPerLine, lines = _linesPerFrame;
        int cycle = _cycle, line = _line;
        int best = perLine * lines;
        byte r11 = _regs[0x11];
        byte enable = _regs[0x15];
        int dma = 0;
        for (int n = 0; n < 8; n++)
            if (_sprDma[n]) dma |= 1 << n;

        if (!Irq)
        {
            byte mask = _regs[0x1A];
            // A collision can come with any pixel of a sprite.
            if ((mask & (IrqSpriteData | IrqSpriteSprite)) != 0 && (enable | dma | _sprDisplayMask) != 0) return 1;
            if ((mask & IrqRaster) != 0 && _rasterCompare < lines)
            {
                int d = (_rasterCompare - line) * perLine + (_rasterCompare == 0 ? 2 : 1) - cycle;
                if (d <= 0) d += perLine * lines;
                best = Math.Min(best, d);
            }
        }
        if (_fastMode) return best;

        // Bad lines: BA is low from cycle 12 to cycle 54.
        if (_badLine && cycle < 55)
        {
            best = Math.Min(best, cycle < 12 ? 12 - cycle : 55 - cycle);
        }
        else
        {
            bool den = (r11 & 0x10) != 0;
            if (line < 0x30 ? den : _denLatch || (line == 0x30 && den))
            {
                int next = Math.Max(line + 1, 0x30);
                next += ((r11 & 7) - next) & 7;
                if (next <= 0xF7) best = Math.Min(best, (next - line) * perLine + 12 - cycle);
            }
        }

        // Sprites with DMA: the five cycles of each of them. Sprites without: the first line with a matching Y,
        // where the DMA can start in cycle 55.
        int[] baStart = _spriteBaStart;
        for (int n = 0; n < 8; n++)
        {
            int bit = 1 << n;
            if ((dma & bit) != 0)
            {
                int d = baStart[n] - cycle;
                if (d <= 0) d += perLine;
                best = Math.Min(best, d);
                d = baStart[n] + 5 - cycle;
                if (d <= 0) d += perLine;
                else if (d > perLine) d -= perLine;
                best = Math.Min(best, d);
            }
            else if ((enable & bit) != 0)
            {
                int y = _regs[(n << 1) | 1];
                int first = cycle < 56 ? line : line + 1;
                if (y < first) y += 0x100;
                if (y < first || y >= lines) continue;
                best = Math.Min(best, Math.Max(1, (y - line) * perLine + 55 - cycle));
            }
        }
        return best;
    }

    /// <summary>
    /// The pages of the 16K bank that the VIC can read while the CPU runs: character generator or bitmap and the idle
    /// byte. All other accesses come while BA stops the CPU, except for the pointers of sprites that are off; they
    /// have no effect but on <see cref="SpritePointer"/>, so they count in the last line of a frame only.
    /// </summary>
    internal ulong GraphicsPages(bool lastLine)
    {
        byte r11 = _regs[0x11], r18 = _regs[0x18];
        ulong pages = (r11 & 0x20) != 0
            ? 0xFFFFFFFFUL << ((r18 & 0x08) << 2)
            : 0xFFUL << ((r18 & 0x0E) << 2);
        pages |= 1UL << ((r11 & 0x40) != 0 ? 0x39 : 0x3F);
        if (lastLine) pages |= 1UL << (((r18 & 0xF0) >> 2) | 3);
        return pages;
    }

    /// <summary>
    /// True when the VIC reads <paramref name="address14"/> in the next <paramref name="cycles"/> cycles, in which the
    /// CPU is not stopped and writes no register. May be true without need, but never false when it reads it.
    /// </summary>
    internal bool ReadsWithin(int address14, int cycles)
    {
        if (cycles <= 0) return false;
        byte r11 = _regs[0x11], r18 = _regs[0x18];
        bool ecm = (r11 & 0x40) != 0;
        if (address14 == (ecm ? 0x39FF : 0x3FFF)) return true;
        if (_line == _linesPerFrame - 1 && (address14 & 0x3FF8) == (((r18 & 0xF0) << 6) | 0x3F8)) return true;
        if (!_displayState) return false;      // the next row starts with a bad line, which stops the CPU
        if (ecm) return true;

        // The row of the address must be one that is displayed in these cycles.
        int cycle = _cycle, last = cycle + cycles;
        int line = (address14 & 7) - (cycle < 58 ? _rc : _rc - 1);
        if (line < 0) return false;
        int start = line * _cyclesPerLine;
        if (last < start + 16 || cycle >= start + 55) return false;

        if ((r11 & 0x20) != 0)
            return (address14 & 0x2000) == (r18 & 0x08) << 10 && (((address14 >> 3) - _vcBase) & 0x3FF) < 40;
        return (address14 & 0x3800) == (r18 & 0x0E) << 10
            && _vbuf.AsSpan(0, 40).IndexOf((byte)(address14 >> 3)) >= 0;
    }

    /// <summary>
    /// The value that the VIC left on the data bus in the current cycle when it did an access, for a cycle in which
    /// the CPU reads (BA is high, so there is no sprite data and no video matrix access).
    /// </summary>
    internal bool TryGetBusValue(out byte value)
    {
        int cycle = _cycle;
        bool ntsc = _standard == VideoStandard.Ntsc;
        value = 0;
        if (_fastMode) return false;
        switch (cycle)
        {
            case 1: case 3: case 5: case 7: case 9:
                value = _sprPointer[3 + (cycle >> 1)];
                return true;
            case >= 11 and <= 15:
                value = _memory.PeekVic(0x3F00 | (byte)(_refresh + 1));
                return true;
            case >= 16 and <= 55:
                value = _fetchG;
                return true;
            case 56: case 57:
            case 58 or 59 when ntsc:
                value = _memory.PeekVic((_regs[0x11] & 0x40) != 0 ? 0x39FF : 0x3FFF);
                return true;
            case 58: case 60: case 62: case 64:
                value = _sprPointer[(cycle - (ntsc ? 60 : 58)) >> 1];
                return true;
            default:
                return false;
        }
    }
}
