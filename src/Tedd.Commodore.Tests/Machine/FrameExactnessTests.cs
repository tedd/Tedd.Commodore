using System;
using System.IO;
using NUnit.Framework;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Machines;
using Tedd.Commodore.Emulator.Tools;
using Tedd.Commodore.Emulator.Video;

namespace Tedd.Commodore.Tests.Machine;

using Assembler = Tedd.Commodore.Emulator.Tools.Assembler;

/// <summary>
/// RunFrame lets chips lag behind the CPU and runs them in blocks. Clock runs all chips in every cycle and is the
/// reference: both must give the same pixels, samples, registers and memory. The programs need no ROM images:
/// samples/SpeedTest/speedtest.asm (typical display modes, interrupts, sound) and tools/SpeedLab/chaos.asm (random
/// chip accesses at random cycles).
/// </summary>
[TestFixture]
public class FrameExactnessTests
{
    private static AssemblyResult Assemble(string name) =>
        Assembler.Assemble(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", name)));

    private static C64 Machine(AssemblyResult program, VideoStandard standard = VideoStandard.Pal)
    {
        var kernal = new byte[RomSet.KernalSize];
        kernal[0x1FFD] = 0xE0;                       // reset vector $E000: JMP $E000
        kernal[0] = 0x4C;
        kernal[2] = 0xE0;
        var c64 = new C64(new RomSet(new byte[RomSet.BasicSize], kernal, new byte[RomSet.CharSize], null, "", "empty"))
        {
            VideoStandard = standard
        };
        for (int i = 0; i < 100 || !c64.Cpu.AtInstructionBoundary; i++) c64.Clock();
        program.CopyTo(c64.Memory.Ram);
        c64.Cpu.PC = program.Labels["start"];
        return c64;
    }

    private static void AssertEqual(C64 expected, C64 actual, string where)
    {
        int width = expected.Vic.CurrentFrameWidth;
        var a = expected.Vic.Frame.AsSpan(0, width * expected.Vic.CurrentFrameHeight);
        var b = actual.Vic.Frame.AsSpan(0, a.Length);
        int pixel = a.CommonPrefixLength(b);
        if (pixel < a.Length)
            Assert.Fail($"{where}: first different pixel at column {pixel % width}, line {pixel / width}: {b[pixel]:X8}, expected {a[pixel]:X8}");

        Assert.That(actual.Cycles, Is.EqualTo(expected.Cycles), where);
        var (x, y) = (expected.Cpu, actual.Cpu);
        Assert.That((y.PC, y.A, y.X, y.Y, y.S, y.P, y.Cycles, y.StallCycles, y.Irq, y.Nmi, y.Rdy, y.AtInstructionBoundary, y.InterruptPending),
            Is.EqualTo((x.PC, x.A, x.X, x.Y, x.S, x.P, x.Cycles, x.StallCycles, x.Irq, x.Nmi, x.Rdy, x.AtInstructionBoundary, x.InterruptPending)), where);
        for (int i = 0; i < 0x2F; i++)
            Assert.That(actual.Vic.Peek(i), Is.EqualTo(expected.Vic.Peek(i)), $"{where}: VIC register {i:X2}");
        for (int i = 0; i < 16; i++)
        {
            Assert.That(actual.Cia1.Peek(i), Is.EqualTo(expected.Cia1.Peek(i)), $"{where}: CIA 1 register {i:X}");
            Assert.That(actual.Cia2.Peek(i), Is.EqualTo(expected.Cia2.Peek(i)), $"{where}: CIA 2 register {i:X}");
        }
        for (int i = 0x19; i < 0x1D; i++)
            Assert.That(actual.Sid.Peek(i), Is.EqualTo(expected.Sid.Peek(i)), $"{where}: SID register {i:X2}");
        Assert.That(actual.Memory.Ram.AsSpan().SequenceEqual(expected.Memory.Ram), Is.True, where + ": RAM");
        Assert.That(actual.Memory.ColorRam.AsSpan().SequenceEqual(expected.Memory.ColorRam), Is.True, where + ": color RAM");

        Span<short> s = stackalloc short[2048], t = stackalloc short[2048];
        int n = expected.Audio.Read(s), m = actual.Audio.Read(t);
        Assert.That(m, Is.EqualTo(n), where + ": number of samples");
        Assert.That(t[..m].SequenceEqual(s[..n]), Is.True, where + ": samples");
    }

    private static void CompareFrames(AssemblyResult program, Action<C64> setup, int frames, VideoStandard standard = VideoStandard.Pal)
    {
        var reference = Machine(program, standard);
        var machine = Machine(program, standard);
        setup(reference);
        setup(machine);
        bool done = false;
        reference.Vic.FrameCompleted += () => done = true;
        for (int f = 0; f < frames; f++)
        {
            for (done = false; !done;) reference.Clock();
            machine.RunFrame();
            AssertEqual(reference, machine, $"frame {f}");
        }
    }

    [Test]
    public void SpeedTest_Phases_Match_The_Cycle_Path([Values(1, 2, 3, 4)] int phase, [Values] VideoStandard standard)
    {
        var program = Assemble("speedtest.asm");
        CompareFrames(program, c => c.Memory.Ram[program.Labels["mode"]] = (byte)phase, 60, standard);
    }

    [Test]
    public void Random_Chip_Accesses_Match_The_Cycle_Path([Values(0x3F, 0x31, 0x02, 0x2C)] int chips, [Values(1, 2, 3)] int seed)
    {
        var program = Assemble("chaos.asm");
        CompareFrames(program, c =>
        {
            c.Memory.Ram[program.Labels["seedlo"]] = (byte)(seed * 41 + 7);
            c.Memory.Ram[program.Labels["seedhi"]] = (byte)(seed * 173 + 3);
            c.Memory.Ram[program.Labels["regmsk"]] = (byte)chips;
        }, 60);
    }

    [Test]
    public void SpeedTest_Compute_Phase_Finds_No_Errors()
    {
        var program = Assemble("speedtest.asm");
        var c64 = Machine(program);
        c64.Memory.Ram[program.Labels["mode"]] = 3;
        for (int i = 0; i < 400; i++) c64.RunFrame();
        int passes = c64.Memory.Ram[program.Labels["passes"]] | c64.Memory.Ram[program.Labels["passes"] + 1] << 8;
        Assert.That(c64.Memory.Ram[program.Labels["errors"]], Is.Zero);
        Assert.That(passes, Is.GreaterThan(5));
    }

    [Test]
    public void SpeedTest_Runs_All_Phases_In_Turn()
    {
        var program = Assemble("speedtest.asm");
        var c64 = Machine(program);
        var seen = new bool[5];
        for (int i = 0; i < 1400; i++)
        {
            c64.RunFrame();
            seen[c64.Memory.Ram[program.Labels["phase"]]] = true;
        }
        Assert.That(seen[1..], Is.All.True);
        Assert.That(c64.Cpu.Jammed, Is.False);
    }
}
