using System;
using System.IO;
using NUnit.Framework;
using Tedd.Commodore.Emulator.C128;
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

    private static void AssertEqual(CommodoreMachine expected, CommodoreMachine actual, string where)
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
        Assert.That(actual.Ram.AsSpan().SequenceEqual(expected.Ram), Is.True, where + ": RAM");
        Assert.That(actual.ColorRam.AsSpan().SequenceEqual(expected.ColorRam), Is.True, where + ": color RAM");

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

    // Loops that the CPU compiles or folds, with a raster interrupt that saves the flags to the stack and then to $0400.
    private const string LoopFrame = """
                *= $1000
        start:  sei
                lda #$7F
                sta $DC0D
                lda #$1B
                sta $D011
                lda #$14
                sta $D018
                lda #0
                sta $C6
                lda #$35
                sta $01
                lda #<irq
                sta $FFFE
                lda #>irq
                sta $FFFF
                lda #1
                sta $D01A
                cli
                jmp main
        irq:    pha
                txa
                pha
                tsx
                lda $0103,x
                ldx $FB
                sta $0400,x
                inc $FB
                lda $D012
                adc #23
                sta $D012
                lsr $D019
                pla
                tax
                pla
                rti
        """;

    [TestCase("hidden instruction", """
        main:   ldx #0
        loop:   lda $20,x
                bne skip
                lda #$48
                .byte $24
        skip:   pha
                txa
                adc $30
                sta $30
                pla
                sta $3000,x
                inx
                bne loop
                jmp main
        """)]
    [TestCase("flags at the end of a loop", """
        main:   ldx #0
        loop:   cmp #$40
                lda $31
                asl
                adc #7
                sta $31
                lsr $32
                inx
                bne loop
                jmp main
        """)]
    [TestCase("waits for a key", """
        main:   lda $C6
                sta $CC
                sta $0292
                beq main
        """)]
    [TestCase("fills pages", """
        main:   ldx #0
                lda $30
        loop:   sta $3000,x
                inx
                bne loop
                inc $30
                jmp main
        """)]
    public void Fast_Loops_Match_The_Cycle_Path(string name, string source) =>
        CompareFrames(Assembler.Assemble(LoopFrame + "\n" + source), _ => { }, 80);

    [TestCase("code over the end of the memory", """
        main:   sei
                ldx #6
        copy:   lda tail,x
                sta $02,x
                dex
                bpl copy
                lda #$AD                ; $FFFD: LDA $3412, then PC goes round to the port: RLA $2035 at $0000
                sta $FFFD
                lda #$12
                sta $FFFE
                lda #$34
                sta $FFFF
        again:  inc $2035
                jmp $FFFD
        tail:   .byte $20, $4C, <again, >again, 0, 0, 0
        """)]
    public void Code_In_Special_Places_Matches_The_Cycle_Path(string name, string source) =>
        CompareFrames(Assembler.Assemble(LoopFrame + "\n" + source), _ => { }, 20);

    private static void Turbo(CommodoreMachine machine, double mhz)
    {
        machine.ClockScalingMode = ClockScalingMode.CpuOnly;
        machine.UseCustomFrequency = true;
        machine.CustomFrequencyMhz = mhz;
    }

    [Test]
    public void A_Cpu_With_Its_Own_Clock_Matches_The_Cycle_Path([Values(0.5, 2, 20, 100, 1000)] double mhz, [Values(0x3F, 0x02)] int chips)
    {
        var program = Assemble("chaos.asm");
        CompareFrames(program, c =>
        {
            Turbo(c, mhz);
            c.Memory.Ram[program.Labels["seedlo"]] = 99;
            c.Memory.Ram[program.Labels["seedhi"]] = 7;
            c.Memory.Ram[program.Labels["regmsk"]] = (byte)chips;
        }, 25);
    }

    [Test]
    public void Floating_Bits_Of_The_Data_Bus_Match_The_Cycle_Path([Values(0.5, 0.985248, 4, 50)] double mhz) =>
        CompareFrames(Assembler.Assemble(LoopFrame + "\n" + """
        main:   ldx #0
        loop:   lda $D800,x
                eor $DE00,x
                adc $3000,x
                sta $3000,x
                inx
                bne loop
                jmp main
        """), c => Turbo(c, mhz), 25);

    // Everything that is special in a C128: two banks of RAM, the 2 MHz mode, the VDC, the Z80, a moved zero page.
    private const string C128Program = """
                *= $0A00
        start:  sei
                lda #$3E
                sta $FF00
                lda #$0D                ; common RAM: the first and the last 4K
                sta $D506
                lda #$3E
                sta $D501
                lda #$7E
                sta $D502
                lda #<irq
                sta $FFFE
                lda #>irq
                sta $FFFF
                lda #$7F
                sta $DC0D
                lda #$1B
                sta $D011
                lda #$01
                sta $D01A
                sta $D015
                cli
        main:   ldx #0
        copy:   sta $FF02
                lda $4000,x
                adc $D012
                sta $4000,x
                sta $FF01
                sta $0400,x
                sta $D800,x
                sta $3000,x             ; a character set of the VIC
                inx
                bne copy
                lda #$12
                sta $D600
                lda $30
                sta $D601
                lda #$1F
                sta $D600
        wait:   inc $34
                bit $D600
                bpl wait
                sta $D601
                inx
                cpx #40
                bne wait
                lda #1
                sta $D030
                ldy #0
        fast:   inc $31
                lda $D012
                sta $3000,y
                iny
                bne fast
                lda $D600
                sta $32
                lda #0
                sta $D030
                lda #$B0                ; the Z80 works and gives the bus back
                sta $D505
                nop
                inc $30
                lda $30
                and #$3F
                ora #$10
                ldx #0
                stx $D508
                sta $D507               ; another zero page
                inc $33
                ldx #0
                stx $D507
                jmp main
        irq:    pha
                txa
                pha
                inc $D020
                lda $D012
                adc #37
                sta $D012
                lda $D018
                eor #$04
                ora #$18
                sta $D018
                lsr $D019
                pla
                tax
                pla
                rti
        """;

    private static C128 Machine128(AssemblyResult program)
    {
        var kernal = new byte[C128RomSet.KernalSize];
        // The Z80 starts the 8502; each time it gets the bus back it writes to the RAM and to the border.
        ReadOnlySpan<byte> bios = [0x21, 0x00, 0x50, 0x01, 0x20, 0xD0, 0xED, 0x79, 0x34, 0x23, 0x3C, 0xFE, 0x20, 0x20, 0xF7, 0x01, 0x05, 0xD5, 0x3E, 0xB1, 0xED, 0x79, 0x18, 0xE8];
        bios.CopyTo(kernal.AsSpan(C128RomSet.Z80BiosOffset));
        kernal[0x2000] = 0x4C;                          // JMP $E000
        kernal[0x2002] = 0xE0;
        kernal[0x3FFD] = 0xE0;
        var c128 = new C128(new C128RomSet(new byte[C128RomSet.BasicHalfSize], new byte[C128RomSet.BasicHalfSize], kernal, new byte[C128RomSet.CharSize],
            new byte[RomSet.BasicSize], new byte[RomSet.KernalSize], null, "", "empty"));
        for (int i = 0; i < 2000 || c128.Z80Active || !c128.Cpu.AtInstructionBoundary; i++) c128.Clock();
        program.CopyTo(c128.Memory.Ram);
        c128.Cpu.PC = program.Labels["start"];
        return c128;
    }

    [Test]
    public void C128_Matches_The_Cycle_Path([Values(0, 0.5, 4, 20, 100)] double mhz)
    {
        var program = Assembler.Assemble(C128Program);
        C128 reference = Machine128(program), machine = Machine128(program);
        if (mhz != 0)
        {
            Turbo(reference, mhz);
            Turbo(machine, mhz);
        }
        bool done = false, z80 = false;
        reference.Vic.FrameCompleted += () => done = true;
        for (int f = 0; f < 50; f++)
        {
            for (done = false; !done;)
            {
                reference.Clock();
                z80 |= reference.Z80Active;
            }
            machine.RunFrame();
            string where = $"frame {f}";
            AssertEqual(reference, machine, where);
            Assert.That(machine.Z80.ToString(), Is.EqualTo(reference.Z80.ToString()), where);
            Assert.That(machine.Vdc.Ram.AsSpan().SequenceEqual(reference.Vdc.Ram), Is.True, where + ": VDC RAM");
            Assert.That(machine.Vdc.Frame.AsSpan().SequenceEqual(reference.Vdc.Frame), Is.True, where + ": VDC picture");
            Assert.That((machine.Vdc.RasterLine, machine.Vdc.Ready), Is.EqualTo((reference.Vdc.RasterLine, reference.Vdc.Ready)), where);
        }
        Assert.That(z80, Is.True, "the Z80 never ran");
        Assert.That(machine.Cpu.Jammed, Is.False);
    }

    private sealed class Observer : ExpansionDevice
    {
        public readonly System.Collections.Generic.List<(long, int, byte, byte, byte)> Seen = new();
        public C64? Machine;
        public Observer() : base("Observer") { }
        public override void WriteIo(ushort address, byte value)
        {
            Seen.Add((Machine!.Cycles, Machine.Vic.RasterLine * 100 + Machine.Vic.RasterCycle, Machine.Sid.Peek(0x1B), Machine.Cia1.Peek(4), value));
        }
    }

    [Test]
    public void A_Device_In_The_Expansion_Port_Sees_The_Chips_In_Step()
    {
        var program = Assembler.Assemble("""
                *= $1000
        start:  lda #$11
                sta $DC0E
                lda #$80
                sta $D412
                sta $D40F
        loop:   inx
                stx $DE00
                bne loop
                beq loop
        """);
        var reference = Machine(program);
        var machine = Machine(program);
        Observer a = new() { Machine = reference }, b = new() { Machine = machine };
        reference.AttachExpansion(a);
        machine.AttachExpansion(b);
        bool done = false;
        reference.Vic.FrameCompleted += () => done = true;
        while (!done) reference.Clock();
        machine.RunFrame();
        Assert.That(a.Seen, Is.Not.Empty);
        Assert.That(b.Seen, Is.EqualTo(a.Seen));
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
