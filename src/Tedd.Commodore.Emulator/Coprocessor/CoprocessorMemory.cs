using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Tedd.Commodore.Emulator.Coprocessor;

/// <summary>
/// The RAM of the cartridge co-processor: a little-endian address space from 0 to <see cref="Size"/>, kept in 64 KiB
/// pages that are allocated at the first write. Memory that was never written reads as zero and uses no host
/// memory, thus a 64 MiB configuration is cheap and a machine snapshot holds only the pages in use.
/// </summary>
public sealed class CoprocessorMemory
{
    /// <summary>Size of one page.</summary>
    public const int PageSize = 0x10000;

    private readonly byte[]?[] _pages;
    private readonly byte[] _watch;      // one entry for each 8 KiB unit: 1 = a write to it sets WatchHit

    public CoprocessorMemory(uint size)
    {
        if (size == 0 || size % PageSize != 0)
            throw new ArgumentOutOfRangeException(nameof(size), "The RAM size must be a multiple of 64 KiB.");
        Size = size;
        _pages = new byte[size / PageSize][];
        _watch = new byte[size / 8192];
    }

    /// <summary>Number of bytes.</summary>
    public uint Size { get; }

    /// <summary>Number of pages that hold data.</summary>
    public int PagesInUse
    {
        get
        {
            int n = 0;
            foreach (var p in _pages) if (p is not null) n++;
            return n;
        }
    }

    /// <summary>
    /// Set by a write to a watched 8 KiB unit (see <see cref="Watch"/>). The cartridge watches the units that the
    /// C64 sees through the ROML and ROMH windows, because the 6510 core can hold compiled code for them.
    /// </summary>
    public bool WatchHit { get; set; }

    /// <summary>Watches the given 8 KiB units (-1 = none) and no others.</summary>
    public void Watch(int unitA, int unitB)
    {
        Array.Clear(_watch, 0, _watch.Length);
        if (unitA >= 0 && unitA < _watch.Length) _watch[unitA] = 1;
        if (unitB >= 0 && unitB < _watch.Length) _watch[unitB] = 1;
    }

    /// <summary>True when <paramref name="length"/> bytes from <paramref name="address"/> are inside the RAM.</summary>
    public bool Contains(uint address, uint length) => length <= Size && address <= Size - length;

    /// <summary>The page with the given number, allocated when it does not exist. The arrays stay valid until <see cref="Clear"/>.</summary>
    public byte[] Page(int index) => _pages[index] ??= new byte[PageSize];

    /// <summary>Releases all pages: the RAM reads as zero again.</summary>
    public void Clear() => Array.Clear(_pages, 0, _pages.Length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Read8(uint address)
    {
        var page = _pages[address >> 16];
        return page is null ? (byte)0 : page[address & 0xFFFF];
    }

    public void Write8(uint address, byte value)
    {
        if (_watch[address >> 13] != 0) WatchHit = true;
        Page((int)(address >> 16))[address & 0xFFFF] = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read16(uint address)
    {
        int offset = (int)(address & 0xFFFF);
        if (offset > PageSize - 2) return (uint)(Read8(address) | Read8(address + 1) << 8);
        var page = _pages[address >> 16];
        return page is null ? 0u : BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(offset, 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read32(uint address)
    {
        int offset = (int)(address & 0xFFFF);
        if (offset > PageSize - 4)
            return (uint)(Read8(address) | Read8(address + 1) << 8 | Read8(address + 2) << 16 | Read8(address + 3) << 24);
        var page = _pages[address >> 16];
        return page is null ? 0u : BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(offset, 4));
    }

    public void Write16(uint address, uint value)
    {
        int offset = (int)(address & 0xFFFF);
        if (offset > PageSize - 2)
        {
            Write8(address, (byte)value);
            Write8(address + 1, (byte)(value >> 8));
            return;
        }
        if ((_watch[address >> 13] | _watch[(address + 1) >> 13]) != 0) WatchHit = true;
        BinaryPrimitives.WriteUInt16LittleEndian(Page((int)(address >> 16)).AsSpan(offset, 2), (ushort)value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write32(uint address, uint value)
    {
        int offset = (int)(address & 0xFFFF);
        if (offset > PageSize - 4)
        {
            Write8(address, (byte)value);
            Write8(address + 1, (byte)(value >> 8));
            Write8(address + 2, (byte)(value >> 16));
            Write8(address + 3, (byte)(value >> 24));
            return;
        }
        if ((_watch[address >> 13] | _watch[(address + 3) >> 13]) != 0) WatchHit = true;
        BinaryPrimitives.WriteUInt32LittleEndian(Page((int)(address >> 16)).AsSpan(offset, 4), value);
    }

    /// <summary>Copies memory out. The range must be inside the RAM.</summary>
    public void Read(uint address, Span<byte> destination)
    {
        if (!Contains(address, (uint)destination.Length)) throw new ArgumentOutOfRangeException(nameof(address));
        for (int i = 0; i < destination.Length;)
        {
            uint a = address + (uint)i;
            int offset = (int)(a & 0xFFFF);
            int n = Math.Min(PageSize - offset, destination.Length - i);
            var page = _pages[a >> 16];
            if (page is null) destination.Slice(i, n).Clear();
            else page.AsSpan(offset, n).CopyTo(destination.Slice(i, n));
            i += n;
        }
    }

    /// <summary>Copies data in. The range must be inside the RAM.</summary>
    public void Write(uint address, ReadOnlySpan<byte> source)
    {
        if (!Contains(address, (uint)source.Length)) throw new ArgumentOutOfRangeException(nameof(address));
        for (int i = 0; i < source.Length;)
        {
            uint a = address + (uint)i;
            int offset = (int)(a & 0xFFFF);
            int n = Math.Min(PageSize - offset, source.Length - i);
            for (uint unit = a >> 13; unit <= (a + (uint)n - 1) >> 13; unit++)
                if (_watch[unit] != 0) WatchHit = true;
            source.Slice(i, n).CopyTo(Page((int)(a >> 16)).AsSpan(offset, n));
            i += n;
        }
    }
}
