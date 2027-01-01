using System;
using System.Linq;
using NUnit.Framework;
using Tedd.Commodore.DevTools;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Coprocessor;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Tests.Machine;

/// <summary>
/// The cartridge co-processor: the RISC-V assembler against instruction encodings from the specification, the
/// interpreter against results calculated by hand, the timer and the cores against exact times, and the complete
/// path C64 program - registers - RISC-V program - registers - C64 program on a machine with a synthetic KERNAL.
/// </summary>
[TestFixture]
public class CoprocessorTests
{
    private static uint Word(string source, uint origin = 0)
    {
        var asm = RiscVAssembler.Assemble(source, origin);
        Assert.That(asm.Data.Length, Is.EqualTo(4), source);
        return BitConverter.ToUInt32(asm.Data, 0);
    }

    // The expected words are from the RISC-V specification (and the output of GNU as), not from this assembler.
    [TestCase("addi x1, x0, 1", 0x00100093u)]
    [TestCase("add x3, x1, x2", 0x002081B3u)]
    [TestCase("sub x3, x1, x2", 0x402081B3u)]
    [TestCase("mul x3, x1, x2", 0x022081B3u)]
    [TestCase("lui x5, 0x12345", 0x123452B7u)]
    [TestCase("sw x2, 8(x1)", 0x0020A423u)]
    [TestCase("lw x2, 8(x1)", 0x0080A103u)]
    [TestCase("srai x1, x1, 4", 0x4040D093u)]
    [TestCase("beq x1, x2, .+8", 0x00208463u)]
    [TestCase("bne x1, x0, .-4", 0xFE009EE3u)]
    [TestCase("jal ra, .+16", 0x010000EFu)]
    [TestCase("ret", 0x00008067u)]
    [TestCase("csrw mtvec, t0", 0x30529073u)]
    [TestCase("ecall", 0x00000073u)]
    [TestCase("mret", 0x30200073u)]
    [TestCase("wfi", 0x10500073u)]
    [TestCase("lr.w t0, (t1)", 0x100322AFu)]
    [TestCase("amoswap.w t0, t2, (t1)", 0x087322AFu)]
    [TestCase("li a0, -1", 0xFFF00513u)]
    [TestCase("mv a0, a1", 0x00058513u)]
    public void Assembler_gives_the_encodings_of_the_specification(string source, uint expected)
    {
        Assert.That(Word(source, 0x100), Is.EqualTo(expected), $"{source}: 0x{Word(source, 0x100):X8}");
    }

    [Test]
    public void Disassembler_output_assembles_to_the_same_word()
    {
        uint[] words =
        {
            0x00100093, 0x002081B3, 0x402081B3, 0x022081B3, 0x123452B7, 0x0020A423, 0x0080A103, 0x4040D093, 0x00208463,
            0xFE009EE3, 0x010000EF, 0x00008067, 0x30529073, 0x00000073, 0x30200073, 0x10500073, 0x100322AF, 0x087322AF,
            0x02B655B3, 0x0FF57513, 0x00C59593, 0x3412D073,
        };
        foreach (uint word in words)
        {
            string text = RiscVDisassembler.Disassemble(word, 0x100);
            Assert.That(Word(text, 0x100), Is.EqualTo(word), text);
        }
    }

    [Test]
    public void Assembler_resolves_labels_constants_and_large_immediates()
    {
        var asm = RiscVAssembler.Assemble("""
            BASE = 0xF0000000
            _start: li t0, BASE + 0x20      # low 12 bits not zero: two instructions
                    la a0, text
                    j _start
            text:   .asciz "hi"
                    .align 2
            end:
            """, 0x1000);
        Assert.That(asm.Origin, Is.EqualTo(0x1000u));
        Assert.That(asm.Entry, Is.EqualTo(0x1000u));
        Assert.That(asm.Symbols["text"], Is.EqualTo(0x1014));
        Assert.That(asm.Symbols["end"], Is.EqualTo(0x1018));
        Assert.That(BitConverter.ToUInt32(asm.Data, 0), Is.EqualTo(0xF00002B7u));   // lui t0, 0xF0000
        Assert.That(BitConverter.ToUInt32(asm.Data, 4), Is.EqualTo(0x02028293u));   // addi t0, t0, 0x20
        Assert.That(asm.Data[0x14], Is.EqualTo((byte)'h'));
        Assert.Throws<RiscVAssemblyException>(() => RiscVAssembler.Assemble("addi a0, a0, 5000"));
        Assert.Throws<RiscVAssemblyException>(() => RiscVAssembler.Assemble("j nowhere"));
        Assert.Throws<RiscVAssemblyException>(() => RiscVAssembler.Assemble("frobnicate a0"));
    }

    private static CoprocessorCartridge Make(string source, int cores = 1, long frequency = 240_000_000)
    {
        var asm = RiscVAssembler.Assemble(source);
        return new CoprocessorCartridge(new CoprocessorSpec
        {
            Firmware = asm.Data, LoadAddress = asm.Origin, EntryAddress = asm.Entry, RamBytes = 1 << 20, Cores = cores, FrequencyHz = frequency,
        });
    }

    [Test]
    public void Interpreter_gives_the_results_of_the_specification()
    {
        var cp = Make("""
                li a0, 7
                li a1, -3
                div a2, a0, a1
                rem a3, a0, a1
                li t0, 0
                div a4, a0, t0
                rem a5, a0, t0
                li t1, 0x80000000
                li t2, -1
                div a6, t1, t2
                rem a7, t1, t2
                mulh s2, t1, t1
                mulhu s3, t2, t2
                mulhsu s4, t2, t2
                li s5, 1
                li t3, 33
                sll s5, s5, t3
                srai s6, t1, 31
                srli s7, t1, 31
                addi zero, zero, 5
                mv s8, zero
                la t4, data
                lb s9, 0(t4)
                lbu s10, 0(t4)
                lh s11, 0(t4)
                lhu t5, 0(t4)
                slt t6, t2, a0
                sltu gp, t2, a0
                divu tp, t2, a0
                ebreak
            data: .byte 0x80, 0xFF, 0, 0
            """);
        cp.Advance(1000);
        var core = cp.Cores[0];
        Assert.That(core.State, Is.EqualTo(RiscVCoreState.Fault));
        Assert.That(core.FaultCause, Is.EqualTo(3u), "EBREAK");
        var x = core.X;
        Assert.Multiple(() =>
        {
            Assert.That(x[12], Is.EqualTo(0xFFFFFFFEu), "7 / -3");
            Assert.That(x[13], Is.EqualTo(1u), "7 % -3");
            Assert.That(x[14], Is.EqualTo(0xFFFFFFFFu), "division by zero");
            Assert.That(x[15], Is.EqualTo(7u), "remainder of a division by zero");
            Assert.That(x[16], Is.EqualTo(0x80000000u), "overflow of the division");
            Assert.That(x[17], Is.EqualTo(0u), "remainder at overflow");
            Assert.That(x[18], Is.EqualTo(0x40000000u), "mulh");
            Assert.That(x[19], Is.EqualTo(0xFFFFFFFEu), "mulhu");
            Assert.That(x[20], Is.EqualTo(0xFFFFFFFFu), "mulhsu");
            Assert.That(x[21], Is.EqualTo(2u), "the shift amount uses 5 bits");
            Assert.That(x[22], Is.EqualTo(0xFFFFFFFFu), "srai");
            Assert.That(x[23], Is.EqualTo(1u), "srli");
            Assert.That(x[0], Is.EqualTo(0u), "x0");
            Assert.That(x[24], Is.EqualTo(0u), "x0 stays zero");
            Assert.That(x[25], Is.EqualTo(0xFFFFFF80u), "lb");
            Assert.That(x[26], Is.EqualTo(0x80u), "lbu");
            Assert.That(x[27], Is.EqualTo(0xFFFFFF80u), "lh");
            Assert.That(x[30], Is.EqualTo(0xFF80u), "lhu");
            Assert.That(x[31], Is.EqualTo(1u), "slt");
            Assert.That(x[3], Is.EqualTo(0u), "sltu");
            Assert.That(x[4], Is.EqualTo(613566756u), "divu");
        });
    }

    [Test]
    public void Faults_without_a_trap_vector_stop_the_core_with_the_cause()
    {
        var cp = Make("li t0, 0x40000000\n lw a0, 0(t0)\n");
        cp.Advance(100);
        Assert.That(cp.Cores[0].State, Is.EqualTo(RiscVCoreState.Fault));
        Assert.That(cp.Cores[0].FaultCause, Is.EqualTo(5u));
        Assert.That(cp.Cores[0].FaultValue, Is.EqualTo(0x40000000u));

        cp = Make(".word 0xFFFFFFFF\n");
        cp.Advance(100);
        Assert.That(cp.Cores[0].FaultCause, Is.EqualTo(2u));
    }

    private const string TimerProgram = """
        _start: la t0, handler
                csrw mtvec, t0
                li t0, 0xF0000000
                li t1, 1000
                sw t1, 0x48(t0)
                sw zero, 0x4C(t0)
                li t1, 0x80
                csrw mie, t1
                csrsi mstatus, 8
                wfi
                li s1, 1
        done:   j done
        handler:
                csrr s2, mcause
                csrr s3, mepc
                li t1, -1
                sw t1, 0x48(t0)
                sw t1, 0x4C(t0)
                lw s4, 0x40(t0)
                mret
        """;

    [TestCase(5000)]
    [TestCase(244)]
    [TestCase(7)]
    public void Timer_interrupt_arrives_at_the_exact_clock_period(int chunk)
    {
        var cp = Make(TimerProgram);
        for (int t = 0; t < 5000; t += chunk) cp.Advance(chunk);
        var x = cp.Cores[0].X;
        Assert.That(x[9], Is.EqualTo(1u), "the program continued after WFI");
        Assert.That(x[18], Is.EqualTo(0x80000007u), "mcause: timer interrupt");
        // The handler starts at period 1000; the read of the time is its sixth instruction.
        Assert.That(x[20], Is.EqualTo(1005u));
        Assert.That(cp.IdleTicks, Is.GreaterThan(900), "the wait costs no instructions");
    }

    [Test]
    public void Two_cores_share_memory_with_atomic_operations()
    {
        var cp = Make("""
            _start: li t0, 0xF0000000
                    la t1, worker
                    sw t1, 0x84(t0)
            worker: la t2, counter
                    li t3, 1000
                    li t4, 1
            loop:   amoadd.w zero, t4, (t2)
                    addi t3, t3, -1
                    bnez t3, loop
                    ebreak
            counter: .word 0
            """, cores: 2);
        cp.Advance(10000);
        Assert.That(cp.Cores[0].State, Is.EqualTo(RiscVCoreState.Fault));
        Assert.That(cp.Cores[1].State, Is.EqualTo(RiscVCoreState.Fault));
        Assert.That(cp.Cores[1].X[10], Is.EqualTo(1u), "a0 of core 1 is its number");
        Assert.That(cp.Memory.Read32((uint)(cp.Cores[0].FaultPc + 4)), Is.EqualTo(2000u));
    }

    [Test]
    public void Limits_are_enforced_and_can_be_raised()
    {
        var spec = new CoprocessorSpec { FrequencyHz = 480_000_000 };
        Assert.Throws<ArgumentException>(() => new CoprocessorCartridge(spec));
        Assert.DoesNotThrow(() => new CoprocessorCartridge(spec, limits: new CoprocessorLimits(maxFrequencyHz: 1_000_000_000)));
        Assert.Throws<ArgumentException>(() => new CoprocessorCartridge(new CoprocessorSpec { Cores = 3 }));
        Assert.Throws<ArgumentException>(() => new CoprocessorCartridge(new CoprocessorSpec { RamBytes = 128L << 20 }));
        // 64 MiB of RAM costs nothing until it is written.
        var cp = new CoprocessorCartridge(new CoprocessorSpec());
        Assert.That(cp.Memory.Size, Is.EqualTo(64u << 20));
        Assert.That(cp.Memory.PagesInUse, Is.LessThanOrEqualTo(1));
    }

    [Test]
    public void Crt_file_keeps_the_configuration()
    {
        var rom = new byte[16384];
        rom[0] = 0x42; rom[8192] = 0x43;
        var spec = new CoprocessorSpec
        {
            FrequencyHz = 160_000_000, RamBytes = 4 << 20, Cores = 1, Firmware = new byte[] { 1, 2, 3, 4, 5 }, LoadAddress = 0x1000,
            EntryAddress = 0x1000, AutoStart = false, C64Rom = rom, Exrom = false, Game = false,
        };
        byte[] crt = CoprocessorCrt.Build("Test Cart", spec);
        Assert.That(Cartridge.IsCrt(crt), Is.True);
        Assert.That(CoprocessorCrt.IsCoprocessorCrt(crt), Is.True);
        Assert.Throws<NotSupportedException>(() => Cartridge.FromCrt(crt), "the plain cartridge loader refuses the hardware type");
        var cp = CoprocessorCrt.Load(crt);
        Assert.That(cp.Name, Is.EqualTo("TEST CART"));
        Assert.That(cp.Spec.FrequencyHz, Is.EqualTo(160_000_000));
        Assert.That(cp.Spec.RamBytes, Is.EqualTo(4 << 20));
        Assert.That(cp.Spec.Cores, Is.EqualTo(1));
        Assert.That(cp.Spec.Firmware, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
        Assert.That(cp.Spec.LoadAddress, Is.EqualTo(0x1000u));
        Assert.That(cp.Running, Is.False);
        Assert.That(cp.Exrom, Is.False);
        Assert.That(cp.RomL![cp.RomLOffset], Is.EqualTo(0x42));
        Assert.That(cp.RomH![cp.RomHOffset], Is.EqualTo(0x43));
    }

    #region With the C64

    private static RomSet Roms()
    {
        var kernal = new byte[RomSet.KernalSize];
        kernal[0] = 0x4C; kernal[1] = 0x00; kernal[2] = 0xE0;   // $E000: JMP $E000
        kernal[0x10] = 0x40;                                     // $E010: RTI
        kernal[0x1FFA] = 0x10; kernal[0x1FFB] = 0xE0;
        kernal[0x1FFC] = 0x00; kernal[0x1FFD] = 0xE0;
        kernal[0x1FFE] = 0x10; kernal[0x1FFF] = 0xE0;
        return new RomSet(new byte[RomSet.BasicSize], kernal, new byte[RomSet.CharSize], null, "", "synthetic");
    }

    private static DevToolsHost Host() => new(new EmulatorSession(Roms(), attachDrive: false));

    private static string Ok(DevToolsHost host, string tool, string json)
    {
        var result = host.Call(tool, json);
        Assert.That(result.IsError, Is.False, $"{tool} {json}: {result.Text}");
        return result.Text;
    }

    private static string Json(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    // Waits for a request, multiplies the two bytes from the C64 and answers with the 16 bit product.
    private const string Multiplier = """
        _start: la t0, trap
                csrw mtvec, t0
                li t0, 0x800
                csrw mie, t0
                csrsi mstatus, 8
        idle:   wfi
                j idle
        trap:   li t0, 0xF0000000
                lbu t1, 0(t0)
                lbu t2, 1(t0)
                mul t1, t1, t2
                sh t1, 0x10(t0)
                li t2, 3
                sw t2, 0x20(t0)
                mret
        """;

    private const string Caller = """
        * = $C000
        start:  lda #200
                sta $de00
                lda #123
                sta $de01
                lda #2
                sta $de21
        wait:   lda $de21
                and #1
                beq wait
                lda $de10
                sta $0400
                lda $de11
                sta $0401
                lda #1
                sta $de21
                rts
        """;

    private static string RunMultiplier(DevToolsHost host)
    {
        Ok(host, "coprocessor", $"{{\"action\":\"attach\",\"source\":{Json(Multiplier)},\"ram_mb\":1}}");
        Ok(host, "assemble", $"{{\"source\":{Json(Caller)}}}");
        Ok(host, "run", "{\"cycles\":100}");
        return Ok(host, "call", "{\"address\":\"start\",\"sei\":true}");
    }

    [Test]
    public void C64_program_gets_an_answer_from_the_coprocessor_with_the_same_timing_in_each_run()
    {
        using var host = Host();
        string first = RunMultiplier(host);
        Assert.That(first, Does.Contain("returned"), first);
        // 200 * 123 = 24600 = $6018
        Assert.That(host.Machine.Ram[0x0400], Is.EqualTo(0x18));
        Assert.That(host.Machine.Ram[0x0401], Is.EqualTo(0x60));
        var cp = (CoprocessorCartridge)host.Machine.Expansion!;
        Assert.That(cp.ResponsePending, Is.False);
        Assert.That(cp.RequestPending, Is.False);
        Assert.That(cp.Cores[0].State, Is.EqualTo(RiscVCoreState.Waiting));
        Assert.That(cp.IdleTicks, Is.GreaterThan(cp.Time / 2), "the processor waited most of the time");

        using var second = Host();
        Assert.That(RunMultiplier(second), Is.EqualTo(first), "the second run has the same cycle counts");

        string status = Ok(host, "coprocessor", "{}");
        Assert.That(status, Does.Contain("core 0: waiting"));
        Assert.That(Ok(host, "coprocessor", "{\"action\":\"disassemble\",\"address\":\"trap\",\"length\":2}"), Does.Contain("lui t0, 0xf0000"));
    }

    [Test]
    public void Signal_from_the_coprocessor_drives_the_irq_line_when_enabled()
    {
        using var host = Host();
        Ok(host, "coprocessor", $"{{\"action\":\"attach\",\"source\":{Json(Multiplier)},\"ram_mb\":1}}");
        var cp = (CoprocessorCartridge)host.Machine.Expansion!;
        for (int i = 0; i < 20; i++) host.Machine.Clock();
        cp.WriteIo(0xDE20, 0x03);
        cp.WriteIo(0xDE21, 0x02);
        Assert.That(cp.Irq, Is.False);
        host.Machine.Clock();
        Assert.That(cp.Irq, Is.True, "the answer came within one system cycle");
        Assert.That(cp.ReadIo(0xDE21)!.Value & 3, Is.EqualTo(1));
        cp.WriteIo(0xDE21, 0x01);
        Assert.That(cp.Irq, Is.False);
    }

    [Test]
    public void Data_port_and_windows_show_the_coprocessor_ram()
    {
        using var host = Host();
        Ok(host, "coprocessor", "{\"action\":\"attach\",\"ram_mb\":1,\"autostart\":false}");
        var cp = (CoprocessorCartridge)host.Machine.Expansion!;
        var machine = host.Machine;
        // pointer = $00012000, then three bytes through the data port
        machine.WriteMemory(0xDE24, 0x00); machine.WriteMemory(0xDE25, 0x20); machine.WriteMemory(0xDE26, 0x01); machine.WriteMemory(0xDE27, 0x00);
        machine.WriteMemory(0xDE22, 0x11); machine.WriteMemory(0xDE22, 0x22); machine.WriteMemory(0xDE22, 0x33);
        Assert.That(cp.Memory.Read8(0x12001), Is.EqualTo(0x22));
        Assert.That(cp.PeekIo(0xDE24), Is.EqualTo(0x03));
        // I/O 2 window at $00012000
        machine.WriteMemory(0xDE2C, 0x20); machine.WriteMemory(0xDE2D, 0x01); machine.WriteMemory(0xDE2F, 0x01);
        Assert.That(machine.PeekMemory(0xDF02), Is.EqualTo(0x33));
        machine.WriteMemory(0xDF10, 0x77);
        Assert.That(cp.Memory.Read8(0x12010), Is.EqualTo(0x77));
        // ROML window: RAM unit 9 ($00012000), 8K configuration (EXROM low)
        machine.WriteMemory(0xDE28, 0x09); machine.WriteMemory(0xDE29, 0x80); machine.WriteMemory(0xDE30, 0x02);
        Assert.That(machine.PeekMemory(0x8000), Is.EqualTo(0x11));
        Assert.That(machine.PeekMemory(0x8010), Is.EqualTo(0x77));
        Assert.That(Ok(host, "coprocessor", "{\"action\":\"mem_read\",\"address\":\"$12000\",\"length\":3}"), Does.Contain("00012000: 11 22 33"));
    }

    [Test]
    public void Machine_state_with_a_running_coprocessor_continues_identically()
    {
        const string busy = """
            _start: li t0, 0xF0000000
                    la t1, second
                    sw t1, 0x84(t0)
            second: li t0, 0xF0000000
                    li s0, 0
            loop:   addi s0, s0, 1
                    sw s0, 0x10(t0)
                    j loop
            """;
        string attach = $"{{\"action\":\"attach\",\"source\":{Json(busy)},\"ram_mb\":1,\"mhz\":10}}";
        using var a = Host();
        Ok(a, "coprocessor", attach);
        for (int i = 0; i < 5000; i++) a.Machine.Clock();
        byte[] first = MachineState.Save(a.Machine);
        for (int i = 0; i < 5000; i++) a.Machine.Clock();
        byte[] second = MachineState.Save(a.Machine);

        using var b = Host();
        MachineState.Load(b.Machine, first);
        var cp = b.Machine.Expansion as CoprocessorCartridge;
        Assert.That(cp, Is.Not.Null, "the load made the cartridge");
        for (int i = 0; i < 5000; i++) b.Machine.Clock();
        byte[] again = MachineState.Save(b.Machine);
        var cpA = (CoprocessorCartridge)a.Machine.Expansion!;
        Assert.That(cp!.Time, Is.EqualTo(cpA.Time));
        Assert.That(cp.Cores[0].X[8], Is.EqualTo(cpA.Cores[0].X[8]));
        Assert.That(cp.Cores[1].X[8], Is.EqualTo(cpA.Cores[1].X[8]));
        Assert.That(again.Length, Is.EqualTo(second.Length));
        for (int i = 0; i < again.Length; i++)
            if (again[i] != second[i]) Assert.Fail($"The states differ at byte {i} of {again.Length}: {System.Text.Encoding.Latin1.GetString(second, Math.Max(0, i - 300), 340).Replace('\0', '.')}");
        Assert.That(cp!.Cores[1].State, Is.EqualTo(RiscVCoreState.Running));
        // The loaded cartridge is connected to the memory map: a window change shows at once.
        b.Machine.WriteMemory(0xDE28, 0x00); b.Machine.WriteMemory(0xDE29, 0x80); b.Machine.WriteMemory(0xDE30, 0x02);
        Assert.That(b.Machine.PeekMemory(0x8000), Is.EqualTo(cp.Memory.Read8(0)));
    }

    // The 6510 executes code from a RAM window, also with the compiled fast path of a scaled CPU clock; the
    // co-processor then changes that code (a store, no CPU write) or moves the window.
    [TestCase(false)]
    [TestCase(true)]
    public void Code_in_a_ram_window_follows_changes_made_by_the_coprocessor(bool scaledCpu)
    {
        using var host = Host();
        Ok(host, "coprocessor", "{\"action\":\"attach\",\"ram_mb\":1,\"autostart\":false}");
        var cp = (CoprocessorCartridge)host.Machine.Expansion!;
        var machine = host.Machine;
        if (scaledCpu) Ok(host, "clock_set", "{\"mhz\":63.055872,\"scaling\":\"cpu\"}");
        cp.Memory.Write(0x10000, new byte[] { 0xA9, 0x11, 0x60 });      // unit 8: LDA #$11, RTS
        cp.Memory.Write(0x12000, new byte[] { 0xA9, 0x33, 0x60 });      // unit 9: LDA #$33, RTS
        machine.WriteMemory(0xDE28, 0x08);
        machine.WriteMemory(0xDE29, 0x80);
        machine.WriteMemory(0xDE30, 0x02);                              // EXROM low: ROML at $8000
        Ok(host, "assemble", "{\"source\":\"* = $C000\\nstart: sei\\nloop: jsr $8000\\n sta $0400\\n jmp loop\\n\",\"set_pc\":true}");
        for (int i = 0; i < 300_000; i++) machine.Clock();              // long enough for the fast path to compile the loop
        Assert.That(machine.Ram[0x0400], Is.EqualTo(0x11));

        cp.Memory.Write8(0x10001, 0x22);                                // as a store of the firmware does
        for (int i = 0; i < 2000; i++) machine.Clock();
        Assert.That(machine.Ram[0x0400], Is.EqualTo(0x22), "the changed code runs");

        machine.WriteMemory(0xDE22 + 2, 0x01);                          // pointer = $00010001, then the data port
        machine.WriteMemory(0xDE25, 0x00); machine.WriteMemory(0xDE26, 0x01); machine.WriteMemory(0xDE27, 0x00);
        machine.WriteMemory(0xDE22, 0x44);
        for (int i = 0; i < 2000; i++) machine.Clock();
        Assert.That(machine.Ram[0x0400], Is.EqualTo(0x44), "the code changed through the data port runs");

        cp.WriteIo(0xDE28, 0x09);                                       // move the window to unit 9
        for (int i = 0; i < 2000; i++) machine.Clock();
        Assert.That(machine.Ram[0x0400], Is.EqualTo(0x33), "the code of the new window runs");
    }

    private static string? SampleDirectory()
    {
        for (var dir = new System.IO.DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir is not null; dir = dir.Parent)
        {
            string path = System.IO.Path.Combine(dir.FullName, "samples", "Coprocessor");
            if (System.IO.File.Exists(System.IO.Path.Combine(path, "firmware.s"))) return path;
        }
        return null;
    }

    [Test]
    public void Sample_cartridge_builds_and_draws_an_image()
    {
        string? sample = SampleDirectory();
        if (sample is null) Assert.Ignore("The samples directory is not here.");
        string crt = System.IO.Path.Combine(TestContext.CurrentContext.WorkDirectory, "mandelzoom-test.crt");
        using var host = Host();
        string built = Ok(host, "file_create", System.Text.Json.JsonSerializer.Serialize(new
        {
            format = "crt", path = crt, name = "MANDELZOOM", rv_ram_mb = 1, load = true,
            source_path = System.IO.Path.Combine(sample!, "c64.asm"), rv_source_path = System.IO.Path.Combine(sample, "firmware.s"),
        }));
        Assert.That(built, Does.Contain("co-processor cartridge"));
        // The committed cartridge is the build of the committed source.
        Assert.That(System.IO.File.ReadAllBytes(crt), Is.EqualTo(System.IO.File.ReadAllBytes(System.IO.Path.Combine(sample, "mandelzoom.crt"))));

        var cp = (CoprocessorCartridge)host.Machine.Expansion!;
        // The synthetic KERNAL of these tests does not start cartridges: go to the cold start vector of the ROM.
        Ok(host, "cpu_set", "{\"pc\":\"$8009\"}");
        Ok(host, "run", "{\"frames\":12}");
        Assert.That(cp.Cores[0].State, Is.EqualTo(RiscVCoreState.Waiting));
        Assert.That(cp.Cores[1].Instructions, Is.GreaterThan(1_000_000), "core 1 calculated its rows");
        Assert.That(host.Machine.PeekMemory(0xD011) & 0x20, Is.EqualTo(0x20), "bitmap mode");
        // The first image (pixel height 3/160 * 7/8, centre -0.1011 + 0.9563i): the byte at character row 9,
        // column 20 is the point -0.1 + 0.5i, inside the main cardioid (colour 0); the top left corner is far outside.
        var ram = host.Machine.Ram;
        Assert.That(ram[0x2000 + 9 * 320 + 20 * 8], Is.EqualTo(0x00));
        Assert.That(ram[0x2000], Is.Not.EqualTo(0x00));
        int set = 0;
        for (int i = 0; i < 8000; i++) if (ram[0x2000 + i] == 0) set++;
        Assert.That(set, Is.InRange(500, 4000), "a part of the image is the set");
    }

    #endregion
}
