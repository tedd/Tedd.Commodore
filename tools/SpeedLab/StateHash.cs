using System;
using System.Runtime.InteropServices;
using Tedd.Commodore.Emulator.C128;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.IO;
using Tedd.Commodore.Emulator.Machines;
using Tedd.Commodore.Emulator.Video;

namespace Tedd.Commodore.SpeedLab;

/// <summary>FNV-1a hash of all state that a program or a user can see: pixels, samples, memory, registers, cycle counts.</summary>
internal sealed class StateHash
{
    private readonly short[] _samples = new short[4096];
    private ulong _hash = 14695981039346656037;

    public ulong Value => _hash;

    private void Add(ReadOnlySpan<byte> data)
    {
        ulong h = _hash;
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (ulong w in words)
            h = (h ^ w) * 1099511628211 ^ (h >> 47);
        foreach (byte b in data[(words.Length * 8)..])
            h = (h ^ b) * 1099511628211;
        _hash = h;
    }

    private void Add(long value) => Add(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1)));

    private void Add(Cpu6502 cpu)
    {
        Add(cpu.PC | (long)cpu.A << 16 | (long)cpu.X << 24 | (long)cpu.Y << 32 | (long)cpu.S << 40 | (long)cpu.P << 48);
        Add(cpu.Cycles);
        Add(cpu.StallCycles);
        Add((cpu.Irq ? 1 : 0) | (cpu.Nmi ? 2 : 0) | (cpu.Rdy ? 4 : 0) | (cpu.Jammed ? 8 : 0) | (cpu.AtInstructionBoundary ? 16 : 0) | (cpu.InterruptPending ? 32 : 0));
    }

    private void Add(Cia6526 cia)
    {
        for (int i = 0; i < 16; i++) Add(cia.Peek(i));
        Add(cia.IrqLine ? 1 : 0);
    }

    public void AddFrame(CommodoreMachine m, bool memory)
    {
        Add(MemoryMarshal.AsBytes(m.Vic.Frame.AsSpan(0, m.Vic.CurrentFrameWidth * m.Vic.CurrentFrameHeight)));
        int n;
        while ((n = m.Audio.Read(_samples)) > 0)
            Add(MemoryMarshal.AsBytes(_samples.AsSpan(0, n)));
        Add(m.Cycles);
        Add(m.Cpu);
        Add(m.Cia1);
        Add(m.Cia2);
        for (int i = 0; i < 0x2F; i++) Add(m.Vic.Peek(i));
        Add(m.Vic.RasterLine * 1000 + m.Vic.RasterCycle);
        if (m is C128 c128)
        {
            Add(MemoryMarshal.AsBytes(c128.Vdc.Frame.AsSpan()));
            var z = c128.Z80;
            Add(z.AF | (long)z.BC << 16 | (long)z.DE << 32 | (long)z.HL << 48);
            Add(z.IX | (long)z.IY << 16 | (long)z.SP << 32 | (long)z.PC << 48);
            Add(z.Cycles << 3 | (z.Irq ? 1L : 0) | (z.Halted ? 2L : 0) | (c128.Z80Active ? 4L : 0));
            Add(c128.Mmu.Registers);
            for (int i = 0; i < Vdc8563.RegisterCount; i++) Add(c128.Vdc.Register(i));
            Add(c128.Vdc.RasterLine << 1 | (c128.Vdc.Ready ? 1 : 0));
            if (memory) Add(c128.Vdc.Ram);
        }
        if (m.Drive is { } drive)
        {
            Add(drive.Cpu);
            Add(drive.Cycles);
            for (int i = 0; i < 16; i++) Add(drive.Via1.Peek(i) | drive.Via2.Peek(i) << 8);
        }
        if (!memory) return;
        Add(m.Ram);
        Add(m.ColorRam);
        if (m.Drive is not null) Add(m.Drive.Memory.Ram);
    }
}
