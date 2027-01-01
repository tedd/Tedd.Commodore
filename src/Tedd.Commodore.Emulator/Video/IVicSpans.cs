using System;

namespace Tedd.Commodore.Emulator.Video;

/// <summary>Direct views of the memory of the VIC, for the code that draws many cycles at once.</summary>
internal interface IVicSpans
{
    /// <summary>The 4K block of the current VIC bank that holds <paramref name="address14"/> (0..$3FFF), as <see cref="IVicMemory.PeekVic"/> reads it.</summary>
    ReadOnlySpan<byte> VicBlock(int address14);

    /// <summary>The 1K of color RAM that the VIC sees; only the lower four bits are valid.</summary>
    ReadOnlySpan<byte> VicColorRam { get; }
}
