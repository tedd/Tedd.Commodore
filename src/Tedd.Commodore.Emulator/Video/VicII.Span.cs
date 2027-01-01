using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
#endif
using Tedd.Commodore.Emulator.Machines;

namespace Tedd.Commodore.Emulator.Video;

/// <summary>
/// Many cycles at once. Between two register writes nothing in a raster line depends on the CPU, so the accesses, the
/// counters and the pixels of a span of cycles can be done one kind after the other instead of one cycle after the
/// other. The state after a span is the state after the same number of <see cref="Clock"/> calls, field by field;
/// <see cref="Clock"/> stays the reference.
///
/// Columns are pixel columns of the line, 0 = first pixel of cycle 1.
/// </summary>
public sealed partial class VicII
{
    private const int LeftColumn40 = 124, LeftColumn38 = 131, RightColumn40 = 444, RightColumn38 = 435;

    /// <summary>Pixels of one sprite from <see cref="Column"/> on: bit planes, the leftmost pixel in bit 63.</summary>
    private struct SpriteRun
    {
        public int Sprite, Column;
        public ulong High, Low;
    }

    private readonly IVicSpans? _spans;

    // Graphics data of a span: [0] was fetched in the cycle before the span, [1].. in the span.
    private readonly byte[] _cellG = new byte[64], _cellV = new byte[64], _cellC = new byte[64];
    // Foreground pixels as bits; byte 8 is the first cell of the span (column _foregroundColumn).
    private readonly byte[] _foreground = new byte[80];
    private int _foregroundColumn, _foregroundEnd;
    private readonly SpriteRun[] _runs = new SpriteRun[64];
    private int _runCount;

    /// <summary>The same as <paramref name="cycles"/> calls of <see cref="Clock"/>, except for the value left on the data bus.</summary>
    internal void Run(int cycles)
    {
        if (_spans is null || _fastMode)
        {
            for (; cycles > 0; cycles--) Clock();
            return;
        }
        while (cycles > 0)
        {
            if (_cycle >= _cyclesPerLine)
            {
                _cycle = 0;
                if (++_line >= _linesPerFrame) _line = 0;
            }
            int n = Math.Min(cycles, _cyclesPerLine - _cycle);
            RunSpan(_cycle + 1, _cycle + n);
            cycles -= n;
        }
    }

    /// <summary>Cycles <paramref name="first"/> to <paramref name="last"/> of the current line.</summary>
    private void RunSpan(int first, int last)
    {
        byte[] regs = _regs;
        byte r11 = regs[0x11], r16 = regs[0x16], r18 = regs[0x18];
        bool den = (r11 & 0x10) != 0;
        int cyclesPerLine = _cyclesPerLine;
        IVicSpans memory = _spans!;
        _cycle = last;

        // Raster counter, bad line condition
        if (first == 1 && _line == 0)
        {
            _vcBase = 0;
            _refresh = 0xFF;
            _lightPenLatched = false;
        }
        int rasterCycle = _line == 0 ? 2 : 1;
        if (first <= rasterCycle && last >= rasterCycle)
        {
            _raster = _line;
            if (_raster == _rasterCompare) SetIrq(IrqRaster);
        }
        if (_raster == 0x30)
        {
            if (first == 1) _denLatch = den;
            else if (den) _denLatch = true;
        }
        bool badLine = _denLatch && _raster >= 0x30 && _raster <= 0xF7 && ((_raster ^ r11) & 7) == 0;
        _badLine = badLine;
        if (badLine) _displayState = true;

        // Counters in the cycles 11-16
        if (first <= 15 && last >= 11)
            _refresh -= (byte)(Math.Min(last, 15) - Math.Max(first, 11) + 1);
        if (first <= 14 && last >= 14)
        {
            _vc = _vcBase;
            _vmli = 0;
            if (badLine) _rc = 0;
        }
        int dma1 = _sprDmaMask, display1 = _sprDisplayMask;          // cycles 1-15, cycles 1-57
        if (dma1 != 0)
        {
            if (first <= 15 && last >= 15) AdvanceMcBase(2);
            if (first <= 16 && last >= 16)
            {
                AdvanceMcBase(1);
                EndSpriteDma();
            }
        }
        int dma2 = _sprDmaMask;                                      // cycles 16-54

        // c-accesses, then g-accesses: a g-access reads what the c-access of the cycle before it wrote
        int gFirst = Math.Max(first, 16), gCount = Math.Max(Math.Min(last, 55) - gFirst + 1, 0);
        if (badLine && first <= 54 && last >= 15)
        {
            int from = Math.Max(first, 15);
            int ahead = from >= 16 ? from - gFirst + 1 : 0;
            MatrixAccesses(memory, r18, (_vmli + ahead) & 0x3F, (_vc + ahead) & 0x3FF, Math.Min(last, 54) - from + 1,
                BaCycles(from, first, true, dma1, dma2, dma2, dma2));
        }
        byte[] cellG = _cellG, cellV = _cellV, cellC = _cellC;
        cellG[0] = _fetchG;
        cellV[0] = _fetchV;
        cellC[0] = _fetchC;
        if (gCount > 0) GraphicsAccesses(memory, r11, r18, gCount);

        // Sprite DMA in the cycles 55 and 56, end of the row in cycle 58
        int dma3 = dma2;                                             // cycle 55
        if (first <= 55 && last >= 55)
        {
            _sprExpMask = (_sprExpMask ^ 0xFF) | (regs[0x17] ^ 0xFF);
            if (regs[0x15] != 0) SpriteDmaCheck();
            dma3 = _sprDmaMask;
        }
        if (first <= 56 && last >= 56 && regs[0x15] != 0) SpriteDmaCheck();
        int dma4 = _sprDmaMask;                                      // from cycle 56 on

        // Sprites
        _runCount = 0;
        int runs1 = 0;
        if (first <= 57)
        {
            int to = Math.Min(last, 57);
            for (int mask = first <= 10 ? display1 & 7 : display1; mask != 0; mask &= mask - 1)
                SpritePixels(LowestBit(mask), (first - 1) * 8, to * 8);
            if (first <= 10) SpriteFetches(memory, r18, first, to, 3, 8, 1, dma1, display1);
            runs1 = _runCount;
        }
        if (last >= 58)
        {
            if (first <= 58)
            {
                EndRow();
                StartSpriteDisplay();
            }
            int from = Math.Max(first, 58), display2 = _sprDisplayMask;
            SpriteFetches(memory, r18, from, last, 0, 3, cyclesPerLine - 5, dma4, display2);
            for (int mask = display2 & ~7; mask != 0; mask &= mask - 1)
                SpritePixels(LowestBit(mask), (from - 1) * 8, last * 8);
        }

        // Where the graphics data is loaded into the shift register
        int start = (first - 1) * 8, end = last * 8;
        int loadAt = 4 + (r16 & 7), loads, load, loadColumn;
        if (loadAt < 8)
        {
            loads = gCount;
            load = 1;
            loadColumn = (gFirst - 1) * 8 + loadAt;
        }
        else
        {
            int from = Math.Max(first, 17);                          // the data of the cycle before
            loads = Math.Max(Math.Min(last, 56) - from + 1, 0);
            load = from == first ? 0 : 1;
            loadColumn = (from - 2) * 8 + loadAt;
        }

        // Border flip-flops (3.9): at most one change of each in a span
        bool csel = (r16 & 8) != 0;
        int left = csel ? LeftColumn40 : LeftColumn38, right = csel ? RightColumn40 : RightColumn38;
        int openFrom = _verticalBorder ? end : start, openTo = end;  // the columns with the vertical flip-flop off
        bool leftInSpan = left >= start && left < end, rightInSpan = right >= start && right < end;
        bool leftChange = false;
        if (leftInSpan) leftChange = VerticalBorderCheck(r11);
        if (leftChange && _verticalBorder) openTo = left;
        else if (leftChange) openFrom = left;
        int from1 = !_mainBorder ? start : leftInSpan && !_verticalBorder ? left : end;
        int to1 = rightInSpan && from1 < end ? Math.Max(right, from1) : end;
        _mainBorder = rightInSpan || from1 == end;
        if (last == cyclesPerLine && VerticalBorderCheck(r11))
        {
            if (_verticalBorder) openTo = end - 8;
            else openFrom = end - 8;
        }

        // Pixels
        int mode = ((r11 & 0x40) >> 4) | ((r11 & 0x20) >> 4) | ((r16 & 0x10) >> 4);      // ECM<<2 | BMM<<1 | MCM
        int fb = _line * _frameWidth;
        uint border = Palette[regs[0x20]];
        if (from1 > start) Frame.AsSpan(fb + start, from1 - start).Fill(border);
        if (to1 < end) Frame.AsSpan(fb + to1, end - to1).Fill(border);
        if (from1 < to1)
        {
            int a = Math.Min(Math.Max(openFrom, from1), to1), b = Math.Max(Math.Min(openTo, to1), a);
            DrawGraphics(mode, fb, from1, a, start, loadColumn, load, loads, blank: true);
            DrawGraphics(mode, fb, a, b, start, loadColumn, load, loads, blank: false);
            DrawGraphics(mode, fb, b, to1, start, loadColumn, load, loads, blank: true);
        }
        if (_runCount != 0)
        {
            PrepareForeground(mode, start, loadColumn, load, loads);
            CompositeSprites(fb, runs1, from1, to1, openFrom, openTo);
        }

        EndShiftRegister(end - start, end - loadColumn, load, loads);

        // The two stages of the graphics data pipeline
        int lastFetch = Math.Min(last, 55), beforeLast = Math.Min(last - 1, 55);
        if (last > first)
        {
            int index = beforeLast >= gFirst ? beforeLast - gFirst + 1 : 0;
            _prevG = cellG[index];
            _prevV = cellV[index];
            _prevC = cellC[index];
            _prevValid = last - 1 is >= 16 and <= 55;
        }
        else
        {
            _prevG = _fetchG;
            _prevV = _fetchV;
            _prevC = _fetchC;
            _prevValid = _fetchValid;
        }
        if (lastFetch >= gFirst)
        {
            _fetchG = cellG[gCount];
            _fetchV = cellV[gCount];
            _fetchC = cellC[gCount];
        }
        _fetchValid = last is >= 16 and <= 55;

        _baCount = badLine || (dma1 | dma4) != 0 ? BaCycles(last, first, badLine, dma1, dma2, dma3, dma4) : 0;
        _ba = _baCount != 0;

        if (last == cyclesPerLine && _line == _linesPerFrame - 1)
        {
            _frameCount++;
            FrameCompleted?.Invoke();
        }
    }

    /// <summary>Compares the raster line with the top and the bottom of the window; true when the vertical flip-flop changes.</summary>
    private bool VerticalBorderCheck(byte r11)
    {
        bool rsel = (r11 & 8) != 0;
        bool on = _verticalBorder;
        if (_raster == (rsel ? DisplayWindowBottom25 : DisplayWindowBottom24)) on = true;
        else if (_raster == (rsel ? DisplayWindowTop25 : DisplayWindowTop24) && (r11 & 0x10) != 0) on = false;
        bool change = on != _verticalBorder;
        _verticalBorder = on;
        return change;
    }

    /// <summary>
    /// Number of cycles up to and including <paramref name="cycle"/> in which BA is low without a break; the DMA masks
    /// are those of the cycles 1-15, 16-54, 55 and 56-65.
    /// </summary>
    private int BaCycles(int cycle, int first, bool badLine, int dma1, int dma2, int dma3, int dma4)
    {
        byte[] table = _spriteBa;
        int n = 0;
        for (; cycle >= first; cycle--, n++)
        {
            int dma = cycle < 16 ? dma1 : cycle < 55 ? dma2 : cycle == 55 ? dma3 : dma4;
            if (!(badLine && cycle >= 12 && cycle <= 54) && (table[cycle] & dma) == 0) return n;
        }
        return n + _baCount;
    }

    /// <summary>c-accesses of successive cycles of a bad line (see <see cref="MatrixAccess"/>).</summary>
    private void MatrixAccesses(IVicSpans memory, byte r18, int vmli, int vc, int count, int baCycles)
    {
        byte[] vbuf = _vbuf, cbuf = _cbuf;
        for (; count > 0 && baCycles < 4; count--, baCycles++)       // the CPU still has the bus
        {
            vbuf[vmli] = 0xFF;
            cbuf[vmli] = _lastColor;
            vmli = (vmli + 1) & 0x3F;
            vc = (vc + 1) & 0x3FF;
        }
        if (count <= 0) return;
        ReadOnlySpan<byte> matrix = memory.VicBlock((r18 & 0xF0) << 6).Slice((r18 & 0x30) << 6, 0x400);
        ReadOnlySpan<byte> colors = memory.VicColorRam;
        for (; count > 0; count--)
        {
            vbuf[vmli] = matrix[vc];
            cbuf[vmli] = _lastColor = (byte)(colors[vc] & 0x0F);
            vmli = (vmli + 1) & 0x3F;
            vc = (vc + 1) & 0x3FF;
        }
    }

    /// <summary>g-accesses of successive cycles into the cells 1.. (see <see cref="GraphicsAccess"/>).</summary>
    private void GraphicsAccesses(IVicSpans memory, byte r11, byte r18, int count)
    {
        bool ecm = (r11 & 0x40) != 0;
        Span<byte> g = _cellG.AsSpan(1, count), v = _cellV.AsSpan(1, count), c = _cellC.AsSpan(1, count);
        if (!_displayState)
        {
            g.Fill(memory.VicBlock(0x3000)[ecm ? 0x9FF : 0xFFF]);
            v.Clear();
            c.Clear();
            return;
        }
        int vmli = _vmli, vc = _vc;
        if (vmli + count <= 64)
        {
            _vbuf.AsSpan(vmli, count).CopyTo(v);
            _cbuf.AsSpan(vmli, count).CopyTo(c);
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                v[i] = _vbuf[(vmli + i) & 0x3F];
                c[i] = _cbuf[(vmli + i) & 0x3F];
            }
        }
        int mask = ecm ? 0x9FF : 0xFFF;
        if ((r11 & 0x20) != 0)
        {
            int address = ((r18 & 0x08) << 10) | (vc << 3) | _rc;
            ReadOnlySpan<byte> data = memory.VicBlock(address);
            for (int i = 0; i < g.Length; i++)
            {
                g[i] = data[address & mask];
                int next = (address & 0x2000) | ((address + 8) & 0x1FFF);
                if (((next ^ address) & 0x1000) != 0) data = memory.VicBlock(next);
                address = next;
            }
        }
        else
        {
            int address = ((r18 & 0x0E) << 10) | _rc;
            ReadOnlySpan<byte> data = memory.VicBlock(address);
            address &= 0xFFF;
            for (int i = 0; i < g.Length; i++)
                g[i] = data[(address | (v[i] << 3)) & mask];
        }
        _vc = (vc + count) & 0x3FF;
        _vmli = (vmli + count) & 0x3F;
    }

    #region Sprites

    /// <summary>
    /// Pointer and data accesses of the sprites <paramref name="from"/> to <paramref name="to"/> - 1, two cycles for
    /// each from <paramref name="cycle"/> on, and the pixels of those that are displayed.
    /// </summary>
    private void SpriteFetches(IVicSpans memory, byte r18, int first, int last, int from, int to, int cycle, int dma, int display)
    {
        ReadOnlySpan<byte> pointers = memory.VicBlock((r18 & 0xF0) << 6).Slice(((r18 & 0x30) << 6) | 0x3F8, 8);
        int start = (first - 1) * 8, end = last * 8;
        for (int n = from; n < to; n++, cycle += 2)
        {
            int bit = 1 << n;
            bool shown = (display & bit) != 0;
            if (cycle >= first && cycle <= last) _sprPointer[n] = pointers[n];
            if ((dma & bit) != 0 && cycle <= last && cycle + 1 >= first)
            {
                // A sprite that is still shifting out while its next line is loaded gets a mix of both.
                int column = start;
                if (cycle >= first)
                {
                    if (shown) SpritePixels(n, column, cycle * 8);
                    column = cycle * 8;
                    SpriteData(memory, n);
                }
                if (cycle + 1 <= last)
                {
                    SpriteData(memory, n);
                    if (shown) SpritePixels(n, column, cycle * 8 + 8);
                    column = cycle * 8 + 8;
                    SpriteData(memory, n);
                }
                if (shown) SpritePixels(n, column, end);
            }
            else if (shown)
            {
                SpritePixels(n, start, end);
            }
        }
    }

    private void SpriteData(IVicSpans memory, int n)
    {
        int address = (_sprPointer[n] << 6) | _sprMc[n];
        _sprShift[n] = ((_sprShift[n] << 8) | memory.VicBlock(address)[address & 0xFFF]) & 0xFFFFFF;
        _sprMc[n] = (_sprMc[n] + 1) & 0x3F;
    }

    /// <summary>Shifts sprite <paramref name="n"/> through the columns and keeps its pixels for <see cref="CompositeSprites"/>.</summary>
    private void SpritePixels(int n, int from, int to)
    {
        if (from >= to) return;
        int bit = 1 << n;
        int column = _sprX[n] + 100;                                 // X = $194 (NTSC $19C) is column 0
        if (_standard == VideoStandard.Ntsc) column &= 0x1FF;
        else if (column >= FrameWidth) column = _sprX[n] < FrameWidth ? column - FrameWidth : int.MaxValue;

        if ((_sprActiveMask & bit) == 0)
        {
            if (column < from || column >= to) return;
            from = column;
            _sprActiveMask |= bit;
            _sprShifted[n] = 0;
            _sprSub[n] = 0;
        }
        bool multicolor = (_regs[0x1C] & bit) != 0, wide = (_regs[0x1D] & bit) != 0;
        int step = multicolor ? 2 : 1;                               // bits per step
        int stepShift = (wide ? 1 : 0) + (multicolor ? 1 : 0);       // pixels per step: 1, 2 or 4
        while (true)
        {
            int period = 1 << stepShift;
            int skip = Math.Min(_sprSub[n], period - 1);             // pixels of the first step that are done
            int left = (((24 - _sprShifted[n] + step - 1) / step) << stepShift) - skip;
            int length = Math.Min(left, to - from);

            ulong high = (ulong)_sprShift[n] << 40, low = 0;
            if (multicolor)
            {
                low = high & 0x5555550000000000;
                high &= 0xAAAAAA0000000000;
                low |= low << 1;
                high |= high >> 1;
            }
            if (wide)
            {
                high = DoubleBits(high);
                low = DoubleBits(low);
            }
            ulong window = ~(ulong.MaxValue >> length);              // length is 48 at most
            high = (high << skip) & window;
            low = (low << skip) & window;
            if ((high | low) != 0)
            {
                ref SpriteRun run = ref _runs[_runCount++];
                run.Sprite = n;
                run.Column = from;
                run.High = high;
                run.Low = low;
            }

            int done = skip + length, bits = (done >> stepShift) * step;
            _sprShift[n] = (_sprShift[n] << bits) & 0xFFFFFF;
            _sprShifted[n] += bits;
            _sprSub[n] = done & (period - 1);
            from += length;
            if (_sprShifted[n] < 24) return;
            _sprActiveMask &= ~bit;
            if (column < from || column >= to) return;
            from = column;
            _sprActiveMask |= bit;
            _sprShifted[n] = 0;
            _sprSub[n] = 0;
        }
    }

    /// <summary>Every bit of the upper half twice.</summary>
    private static ulong DoubleBits(ulong value)
    {
        ulong x = value >> 32;
        x = (x | (x << 16)) & 0x0000FFFF0000FFFF;
        x = (x | (x << 8)) & 0x00FF00FF00FF00FF;
        x = (x | (x << 4)) & 0x0F0F0F0F0F0F0F0F;
        x = (x | (x << 2)) & 0x3333333333333333;
        x = (x | (x << 1)) & 0x5555555555555555;
        return x | (x << 1);
    }

    /// <summary>Priorities and collisions (3.8.2) of the runs, then their pixels in the columns without border.</summary>
    private void CompositeSprites(int fb, int secondPart, int from, int to, int openFrom, int openTo)
    {
        byte[] regs = _regs;
        SpriteRun[] runs = _runs;
        int hitSprites = 0, hitData = 0;
        for (int i = 0; i < _runCount; i++)
        {
            ref SpriteRun run = ref runs[i];
            int bit = 1 << run.Sprite, column = run.Column;
            ulong pixels = run.High | run.Low;
            ulong foreground = ForegroundWindow(column) & Window(column, openFrom, openTo);
            if ((pixels & foreground) != 0) hitData |= bit;

            // The runs are in the order of the sprite numbers, in each of the two parts of a line.
            ulong covered = 0;
            for (int j = i < secondPart ? 0 : secondPart; j < i; j++)
            {
                ref SpriteRun other = ref runs[j];
                int distance = column - other.Column;
                if (distance is <= -64 or >= 64) continue;
                ulong its = other.High | other.Low;
                its = distance >= 0 ? its << distance : its >> -distance;
                covered |= its;
                if ((its & pixels) != 0) hitSprites |= bit | (1 << other.Sprite);
            }
            ulong visible = pixels & ~covered & Window(column, from, to);
            if ((regs[0x1B] & bit) != 0) visible &= ~foreground;      // behind the foreground graphics
            if (visible != 0)
                DrawSprite(fb + column, visible, run.High, run.Low, regs[0x27 + run.Sprite], regs[0x25], regs[0x26]);
        }
        if (hitSprites != 0)
        {
            if (regs[0x1E] == 0) SetIrq(IrqSpriteSprite);
            regs[0x1E] |= (byte)hitSprites;
        }
        if (hitData != 0)
        {
            if (regs[0x1F] == 0) SetIrq(IrqSpriteData);
            regs[0x1F] |= (byte)hitData;
        }
    }

    /// <summary>Bits for the 64 columns from <paramref name="column"/> on that are in <paramref name="from"/>..<paramref name="to"/> - 1.</summary>
    private static ulong Window(int column, int from, int to)
    {
        ulong window = ulong.MaxValue;
        if (from > column) window = from - column >= 64 ? 0 : window >> (from - column);
        if (to < column + 64) window = to <= column ? 0 : window & ~(ulong.MaxValue >> (to - column));
        return window;
    }

    /// <summary>The foreground pixels of the 48 columns from <paramref name="column"/> on.</summary>
    private ulong ForegroundWindow(int column)
    {
        int position = column - _foregroundColumn + 64;
        if (position <= 0 || position >= _foregroundEnd) return 0;
        return BinaryPrimitives.ReadUInt64BigEndian(_foreground.AsSpan(position >> 3, 8)) << (position & 7);
    }

    /// <summary>Makes the bit stream of the foreground pixels of the span.</summary>
    private void PrepareForeground(int mode, int start, int loadColumn, int load, int loads)
    {
        // The pixels that are left in the shift register
        int head = 0, shift = _gShift, pair = _gPair;
        bool odd = _gOdd;
        bool pairs = (mode & 1) != 0 && ((mode & 2) != 0 || (_cLatch & 8) != 0);
        for (int i = 0; i < 8; i++)
        {
            if (!odd) pair = shift >> 6;
            head = (head << 1) | (pairs ? pair >> 1 : shift >> 7);
            shift = (shift << 1) & 0xFF;
            odd = !odd;
        }

        byte[] stream = _foreground;
        Array.Clear(stream, 0, 8);
        if (loads == 0)
        {
            _foregroundColumn = start;
            stream[8] = (byte)head;
            loads = 1;
        }
        else
        {
            _foregroundColumn = loadColumn;
            int distance = loadColumn - start;
            if (distance is > 0 and < 8) stream[7] = (byte)(head >> (8 - distance));
            else if (distance is >= 8 and < 16)
            {
                int bits = head << (16 - distance);
                stream[6] = (byte)(bits >> 8);
                stream[7] = (byte)bits;
            }
            Span<byte> to = stream.AsSpan(8, loads);
            ReadOnlySpan<byte> g = _cellG.AsSpan(load, loads), c = _cellC.AsSpan(load, loads);
            if ((mode & 1) == 0)
                g.CopyTo(to);
            else if ((mode & 2) != 0)
                for (int i = 0; i < to.Length; i++) to[i] = (byte)((g[i] & 0xAA) * 3 >> 1);
            else
                for (int i = 0; i < to.Length; i++) to[i] = (c[i] & 8) != 0 ? (byte)((g[i] & 0xAA) * 3 >> 1) : g[i];
        }
        Array.Clear(stream, 8 + loads, 8);
        _foregroundEnd = (8 + loads) * 8;
    }

    #endregion

    #region Pixels

    /// <summary>State of the shift register after the span of <paramref name="length"/> pixels.</summary>
    private void EndShiftRegister(int length, int sinceFirstLoad, int load, int loads)
    {
        int shift = _gShift, pixels = length;
        bool odd = _gOdd;
        if (loads > 0)
        {
            load += loads - 1;
            pixels = sinceFirstLoad - (loads - 1) * 8;
            shift = _cellG[load];
            odd = false;
            _vLatch = _cellV[load];
            _cLatch = _cellC[load];
        }
        // The pair register was loaded with the last pixel at which the parity was even.
        int lastEven = odd != ((pixels & 1) != 0) ? pixels - 1 : pixels - 2;
        if (lastEven >= 0) _gPair = lastEven >= 8 ? 0 : ((shift << lastEven) & 0xFF) >> 6;
        _gShift = pixels >= 8 ? 0 : (shift << pixels) & 0xFF;
        _gOdd = odd ^ ((pixels & 1) != 0);
    }

    /// <summary>Draws the graphics in the columns; <paramref name="blank"/>: the vertical border flip-flop is on.</summary>
    private void DrawGraphics(int mode, int fb, int from, int to, int start, int loadColumn, int load, int loads, bool blank)
    {
        while (from < to)
        {
            int cell = loads == 0 || from < loadColumn ? -1 : Math.Min((from - loadColumn) >> 3, loads - 1);
            if (cell < 0)
            {
                int limit = loads == 0 ? to : Math.Min(to, loadColumn);
                DrawPixels(mode, fb, from, limit, blank ? 0 : _gShift, _gOdd, blank ? 0 : _gPair, from - start, _vLatch, _cLatch);
                from = limit;
                continue;
            }
            int done = from - (loadColumn + cell * 8);
            if (done == 0 && to - from >= 8 && !blank)
            {
                int count = Math.Min(loads - cell, (to - from) >> 3);
                DrawCells(mode, fb + from, load + cell, count);
                from += count * 8;
                continue;
            }
            int cellEnd = cell == loads - 1 ? to : Math.Min(to, loadColumn + cell * 8 + 8);
            DrawPixels(mode, fb, from, cellEnd, blank ? 0 : _cellG[load + cell], false, 0, done, _cellV[load + cell], _cellC[load + cell]);
            from = cellEnd;
        }
    }

    /// <summary>Draws from a shift register that has already moved by <paramref name="done"/> pixels.</summary>
    private void DrawPixels(int mode, int fb, int from, int to, int shift, bool odd, int pair, int done, byte v, byte c)
    {
        uint[] palette = Palette;
        Span<uint> pixels = Frame.AsSpan(fb + from, to - from);
        int i = 0;
        for (int n = 0; n < Math.Min(done, 9); n++)
        {
            if (!odd) pair = shift >> 6;
            shift = (shift << 1) & 0xFF;
            odd = !odd;
        }
        if (done > 9 && ((done - 9) & 1) != 0) odd = !odd;
        for (; i < pixels.Length && (shift | pair) != 0; i++)
        {
            if (!odd) pair = shift >> 6;
            pixels[i] = palette[PixelColor(mode, shift >> 7, pair, v, c)];
            shift = (shift << 1) & 0xFF;
            odd = !odd;
        }
        pixels[i..].Fill(palette[PixelColor(mode, 0, 0, v, c)]);
    }

    /// <summary>Color index of a pixel (3.7.3.1 to 3.7.3.8).</summary>
    private int PixelColor(int mode, int bit, int pair, byte v, byte c)
    {
        byte[] regs = _regs;
        switch (mode)
        {
            case 0: return bit != 0 ? c : regs[0x21];
            case 1:
                if ((c & 8) == 0) return bit != 0 ? c & 7 : regs[0x21];
                return pair == 3 ? c & 7 : regs[0x21 + pair];
            case 2: return bit != 0 ? v >> 4 : v & 0x0F;
            case 3: return pair switch { 0 => regs[0x21], 1 => v >> 4, 2 => v & 0x0F, _ => c };
            case 4: return bit != 0 ? c : regs[0x21 + (v >> 6)];
            default: return 0;
        }
    }

    /// <summary>Draws whole cells of 8 pixels.</summary>
    private void DrawCells(int mode, int fb, int cell, int count)
    {
        byte[] regs = _regs;
        uint[] palette = Palette;
        if (mode > 4)
        {
            Frame.AsSpan(fb, count * 8).Fill(palette[0]);
            return;
        }
        uint background = palette[regs[0x21]];
#if NET8_0_OR_GREATER
        ref uint to = ref MemoryMarshal.GetReference(Frame.AsSpan(fb, count * 8));
        ref byte g = ref MemoryMarshal.GetReference(_cellG.AsSpan(cell, count));
        ref byte v = ref MemoryMarshal.GetReference(_cellV.AsSpan(cell, count));
        ref byte c = ref MemoryMarshal.GetReference(_cellC.AsSpan(cell, count));
        ref uint colors = ref MemoryMarshal.GetReference(palette.AsSpan(0, 16));       // the nibbles are 0..15
        Vector256<uint> back = Vector256.Create(background);
        Vector256<uint> bits = Vector256.Create(0x80u, 0x40, 0x20, 0x10, 8, 4, 2, 1);
        Vector256<uint> highBits = Vector256.Create(0x80u, 0x80, 0x20, 0x20, 8, 8, 2, 2);
        Vector256<uint> lowBits = Vector256.Create(0x40u, 0x40, 0x10, 0x10, 4, 4, 1, 1);
        switch (mode)
        {
            case 0:
                for (nuint i = 0; i < (nuint)count; i++)
                {
                    Vector256<uint> off = Vector256.Equals(Vector256.Create((uint)Unsafe.Add(ref g, i)) & bits, Vector256<uint>.Zero);
                    Vector256.ConditionalSelect(off, back, Vector256.Create(Unsafe.Add(ref colors, (nuint)Unsafe.Add(ref c, i))))
                        .StoreUnsafe(ref to, i * 8);
                }
                break;
            case 1:
            {
                Vector256<uint> color1 = Vector256.Create(palette[regs[0x22]]), color2 = Vector256.Create(palette[regs[0x23]]);
                for (nuint i = 0; i < (nuint)count; i++)
                {
                    Vector256<uint> data = Vector256.Create((uint)Unsafe.Add(ref g, i));
                    int nibble = Unsafe.Add(ref c, i);
                    Vector256<uint> color3 = Vector256.Create(Unsafe.Add(ref colors, (nuint)(uint)(nibble & 7)));
                    Vector256<uint> pixels;
                    if ((nibble & 8) != 0)
                    {
                        Vector256<uint> noHigh = Vector256.Equals(data & highBits, Vector256<uint>.Zero);
                        Vector256<uint> noLow = Vector256.Equals(data & lowBits, Vector256<uint>.Zero);
                        pixels = Vector256.ConditionalSelect(noHigh,
                            Vector256.ConditionalSelect(noLow, back, color1), Vector256.ConditionalSelect(noLow, color2, color3));
                    }
                    else
                    {
                        pixels = Vector256.ConditionalSelect(Vector256.Equals(data & bits, Vector256<uint>.Zero), back, color3);
                    }
                    pixels.StoreUnsafe(ref to, i * 8);
                }
                break;
            }
            case 2:
                for (nuint i = 0; i < (nuint)count; i++)
                {
                    Vector256<uint> off = Vector256.Equals(Vector256.Create((uint)Unsafe.Add(ref g, i)) & bits, Vector256<uint>.Zero);
                    uint pair = Unsafe.Add(ref v, i);
                    Vector256.ConditionalSelect(off, Vector256.Create(Unsafe.Add(ref colors, pair & 0x0F)), Vector256.Create(Unsafe.Add(ref colors, pair >> 4)))
                        .StoreUnsafe(ref to, i * 8);
                }
                break;
            case 3:
                for (nuint i = 0; i < (nuint)count; i++)
                {
                    Vector256<uint> data = Vector256.Create((uint)Unsafe.Add(ref g, i));
                    uint pair = Unsafe.Add(ref v, i);
                    Vector256<uint> noHigh = Vector256.Equals(data & highBits, Vector256<uint>.Zero);
                    Vector256<uint> noLow = Vector256.Equals(data & lowBits, Vector256<uint>.Zero);
                    Vector256.ConditionalSelect(noHigh,
                            Vector256.ConditionalSelect(noLow, back, Vector256.Create(Unsafe.Add(ref colors, pair >> 4))),
                            Vector256.ConditionalSelect(noLow, Vector256.Create(Unsafe.Add(ref colors, pair & 0x0F)), Vector256.Create(Unsafe.Add(ref colors, (nuint)Unsafe.Add(ref c, i)))))
                        .StoreUnsafe(ref to, i * 8);
                }
                break;
            default:
                for (nuint i = 0; i < (nuint)count; i++)
                {
                    Vector256<uint> off = Vector256.Equals(Vector256.Create((uint)Unsafe.Add(ref g, i)) & bits, Vector256<uint>.Zero);
                    uint cellBackground = Unsafe.Add(ref colors, (nuint)regs[0x21 + (Unsafe.Add(ref v, i) >> 6)]);
                    Vector256.ConditionalSelect(off, Vector256.Create(cellBackground), Vector256.Create(Unsafe.Add(ref colors, (nuint)Unsafe.Add(ref c, i))))
                        .StoreUnsafe(ref to, i * 8);
                }
                break;
        }
#else
        for (int i = 0; i < count; i++)
        {
            Span<uint> pixels = Frame.AsSpan(fb + i * 8, 8);
            int data = _cellG[cell + i];
            byte v = _cellV[cell + i], c = _cellC[cell + i];
            if (mode == 3 || (mode == 1 && (c & 8) != 0))
            {
                for (int p = 0; p < 8; p += 2)
                    pixels[p] = pixels[p + 1] = palette[PixelColor(mode, 0, (data >> (6 - p)) & 3, v, c)];
            }
            else
            {
                uint on = palette[PixelColor(mode, 1, 0, v, c)], off = mode == 0 ? background : palette[PixelColor(mode, 0, 0, v, c)];
                for (int p = 0; p < 8; p++)
                    pixels[p] = (data & (0x80 >> p)) != 0 ? on : off;
            }
        }
#endif
    }

    /// <summary>Draws the pixels of a sprite that are set in <paramref name="visible"/>; 48 at most.</summary>
    private void DrawSprite(int fb, ulong visible, ulong high, ulong low, int color, int multicolor0, int multicolor1)
    {
        uint[] palette = Palette;
        uint c2 = palette[color], c1 = palette[multicolor0], c3 = palette[multicolor1];
#if NET8_0_OR_GREATER
        // The frame buffer is larger than any frame: the 48 pixels from a column of the last line on are inside it.
        ref uint to = ref MemoryMarshal.GetReference(Frame.AsSpan(fb, 48));
        Vector256<uint> bits = Vector256.Create(0x80u, 0x40, 0x20, 0x10, 8, 4, 2, 1);
        Vector256<uint> color1 = Vector256.Create(c1), color2 = Vector256.Create(c2), color3 = Vector256.Create(c3);
        do
        {
            uint group = (uint)(visible >> 56);
            if (group != 0)
            {
                Vector256<uint> hidden = Vector256.Equals(Vector256.Create(group) & bits, Vector256<uint>.Zero);
                Vector256<uint> noHigh = Vector256.Equals(Vector256.Create((uint)(high >> 56)) & bits, Vector256<uint>.Zero);
                Vector256<uint> noLow = Vector256.Equals(Vector256.Create((uint)(low >> 56)) & bits, Vector256<uint>.Zero);
                Vector256<uint> pixels = Vector256.ConditionalSelect(noLow, color2, Vector256.ConditionalSelect(noHigh, color1, color3));
                Vector256.ConditionalSelect(hidden, Vector256.LoadUnsafe(ref to), pixels).StoreUnsafe(ref to);
            }
            to = ref Unsafe.Add(ref to, 8);
            high <<= 8;
            low <<= 8;
            visible <<= 8;
        } while (visible != 0);
#else
        uint[] frame = Frame;
        for (; visible != 0; visible <<= 1, high <<= 1, low <<= 1, fb++)
            if ((long)visible < 0)
                frame[fb] = (long)low < 0 ? (long)high < 0 ? c3 : c1 : c2;
#endif
    }

    #endregion
}
