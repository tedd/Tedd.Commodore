using System;
using NUnit.Framework;
using Tedd.Commodore.DevTools;
using Tedd.Commodore.Emulator.C128;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Drive;
using Tedd.Commodore.Emulator.Machines;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Tests.DevTools;

/// <summary>
/// Machine states (<see cref="MachineState"/>). The strict test: save, run on, save again; load the first state into
/// a newly made machine, run the same number of cycles and save: the two second states must be equal byte for byte.
/// Loading into the machine that saved would hide every part of the state that is not written.
/// </summary>
[TestFixture]
public class MachineStateTests
{
    private static RomSet SyntheticRoms()
    {
        var kernal = new byte[RomSet.KernalSize];
        kernal[0] = 0x4C; kernal[1] = 0x00; kernal[2] = 0xE0;   // $E000: JMP $E000
        kernal[0x10] = 0x40;                                     // $E010: RTI
        kernal[0x1FFA] = 0x10; kernal[0x1FFB] = 0xE0;
        kernal[0x1FFC] = 0x00; kernal[0x1FFD] = 0xE0;
        kernal[0x1FFE] = 0x10; kernal[0x1FFF] = 0xE0;
        return new RomSet(new byte[RomSet.BasicSize], kernal, new byte[RomSet.CharSize], null, "", "synthetic");
    }

    // Timer interrupts, sprites, sound and a main loop that writes to the screen and the VIC-II.
    private const string Busy = """
        {"source":"* = $C000\n sei\n lda #$35\n sta $01\n lda #<irq\n sta $fffe\n lda #>irq\n sta $ffff\n lda #$7f\n sta $dc0d\n lda #$81\n sta $dc0d\n lda #$37\n sta $dc04\n lda #$01\n sta $dc05\n lda #$11\n sta $dc0e\n lda #$1b\n sta $d011\n lda #$ff\n sta $d015\n lda #$0f\n sta $d418\n lda #$21\n sta $d404\n sta $d401\n cli\nloop: inc $0400\n inc $d020\n ldx $d012\n stx $d000\n stx $d001\n jmp loop\nirq: pha\n inc $d021\n inc $d400\n lda $dc0d\n pla\n rti\n","set_pc":true}
        """;

    private static void Clock(CommodoreMachine machine, int cycles)
    {
        for (int i = 0; i < cycles; i++) machine.Clock();
    }

    private static void AssertSame(byte[] expected, byte[] actual)
    {
        int n = Math.Min(expected.Length, actual.Length);
        for (int i = 0; i < n; i++)
            if (expected[i] != actual[i])
                Assert.Fail($"The states differ at byte {i} of {expected.Length} / {actual.Length}.");
        Assert.That(actual.Length, Is.EqualTo(expected.Length));
    }

    // The strict test described on the class.
    private static void RoundTrip(Func<EmulatorSession> create, Action<EmulatorSession> prepare, int before, int after)
    {
        var a = create();
        prepare(a);
        Clock(a.Machine, before);
        byte[] first = MachineState.Save(a.Machine);
        Clock(a.Machine, after);
        byte[] second = MachineState.Save(a.Machine);

        var b = create();
        Clock(b.Machine, 4321);                 // another moment, another raster position
        MachineState.Load(b.Machine, first);
        AssertSame(first, MachineState.Save(b.Machine));
        Clock(b.Machine, after);
        AssertSame(second, MachineState.Save(b.Machine));
        Assert.That(b.Machine.Cycles, Is.EqualTo(a.Machine.Cycles));
        Assert.That(b.Machine.Cpu.PC, Is.EqualTo(a.Machine.Cpu.PC));
    }

    [Test]
    public void A_state_loaded_into_a_new_machine_continues_identically()
    {
        RoundTrip(
            () => new EmulatorSession(SyntheticRoms(), attachDrive: false),
            session =>
            {
                using var host = new DevToolsHost(session);
                Assert.That(host.Call("assemble", Busy).IsError, Is.False);
            },
            before: 123_457,      // inside a frame and, as the next test shows, inside an instruction
            after: 400_000);
    }

    [Test]
    public void A_state_can_be_saved_inside_an_instruction()
    {
        var session = new EmulatorSession(SyntheticRoms(), attachDrive: false);
        using var host = new DevToolsHost(session);
        Assert.That(host.Call("assemble", Busy).IsError, Is.False);
        var machine = session.Machine;
        Clock(machine, 50_000);
        while (machine.Cpu.AtInstructionBoundary) machine.Clock();
        byte[] state = MachineState.Save(machine);
        long cycles = machine.Cycles;
        ushort pc = machine.Cpu.PC;
        Clock(machine, 30_000);
        byte[] later = MachineState.Save(machine);

        MachineState.Load(machine, state);
        Assert.That(machine.Cycles, Is.EqualTo(cycles));
        Assert.That(machine.Cpu.PC, Is.EqualTo(pc));
        Assert.That(machine.Cpu.AtInstructionBoundary, Is.False);
        Clock(machine, 30_000);
        AssertSame(later, MachineState.Save(machine));
    }

    [Test]
    public void State_tool_returns_to_the_saved_point_and_keeps_host_references()
    {
        var session = new EmulatorSession(SyntheticRoms(), attachDrive: false);
        using var host = new DevToolsHost(session);
        byte[] ram = session.Machine.Ram;
        host.Call("mem_write", """{"address":"$2000","hex":"11 22 33"}""");
        Assert.That(host.Call("state", """{"action":"save","name":"a"}""").IsError, Is.False);
        host.Call("mem_write", """{"address":"$2000","hex":"FF FF FF"}""");
        host.Call("run", """{"frames":3}""");
        var result = host.Call("state", """{"action":"load","name":"a"}""");
        Assert.That(result.IsError, Is.False, result.Text);
        Assert.That(session.Machine.Ram, Is.SameAs(ram), "the RAM array is filled in place");
        Assert.That(ram[0x2000], Is.EqualTo(0x11));
        Assert.That(host.Call("state", """{"action":"load","name":"nosuch"}""").IsError, Is.True);
        // The machine runs on after a load.
        Assert.That(host.Call("run", """{"frames":2}""").IsError, Is.False);
    }

    [Test]
    public void Damaged_states_and_states_of_another_model_are_refused()
    {
        var session = new EmulatorSession(SyntheticRoms(), attachDrive: false);
        byte[] state = MachineState.Save(session.Machine);
        Assert.Throws<MachineStateException>(() => MachineState.Load(session.Machine, new byte[] { 1, 2, 3 }));
        Assert.Throws<MachineStateException>(() => MachineState.Load(session.Machine, state.AsSpan(0, state.Length / 2)));

        // Other ROM images: refused unless asked for.
        var kernal = new byte[RomSet.KernalSize];
        kernal[0] = 0xEA;
        var other = new EmulatorSession(new RomSet(new byte[RomSet.BasicSize], kernal, new byte[RomSet.CharSize], null, "", "other"), attachDrive: false);
        var ex = Assert.Throws<MachineStateException>(() => MachineState.Load(other.Machine, state));
        Assert.That(ex!.Message, Does.Contain("ROM"));
        Assert.DoesNotThrow(() => MachineState.Load(other.Machine, state, requireSameRoms: false));
    }

    [Test]
    public void A_state_holds_no_rom_images()
    {
        var roms = SyntheticRoms();
        for (int i = 0x100; i < 0x140; i++) roms.Basic[i] = (byte)(0xA5 ^ i);   // a pattern to look for
        var session = new EmulatorSession(roms, attachDrive: false);
        byte[] state = MachineState.Save(session.Machine);
        Assert.That(state.AsSpan().IndexOf(roms.Basic.AsSpan(0x100, 0x40)), Is.EqualTo(-1));
        var (saved, kept) = MachineState.Describe(session.Machine);
        Assert.That(kept.Keys, Has.Some.StartsWith("ROM "));
        Assert.That(saved.Keys, Has.Some.Contains("Cpu6502"));
        Assert.That(saved.Keys, Has.Some.Contains("VicII"));
        Assert.That(saved.Keys, Has.Some.Contains("Sid6581"));
    }

    [Test]
    public void C64_with_a_busy_disk_drive_continues_identically()
    {
        var roms = RomSet.TryLoadDefault();
        if (roms is null || roms.Drive1541 is null) Assert.Ignore("No C64 ROM images with a 1541 ROM found.");
        var disk = D64Image.CreateEmpty("STATE TEST", "ST");
        RoundTrip(
            () => new EmulatorSession(roms!, attachDrive: true),
            session =>
            {
                for (int i = 0; i < 140; i++) session.RunFrame();          // to the READY prompt
                session.AttachDisk(disk.ToBytes(), "state.d64", autostart: false);
                session.Machine.TypeText("LOAD\"$\",8\r");
                for (int i = 0; i < 60; i++) session.RunFrame();           // the drive is searching the directory
            },
            before: 77_777,
            after: 1_500_000);
    }

    [Test]
    public void C128_continues_identically()
    {
        var roms = C128RomSet.TryLoadDefault();
        if (roms is null) Assert.Ignore("No C128 ROM images found.");
        RoundTrip(
            () => new EmulatorSession(roms!, attachDrive: roms!.Drive1541 is not null),
            session =>
            {
                for (int i = 0; i < 40; i++) session.RunFrame();           // the Z80 has started the machine; the 8502 is booting
            },
            before: 55_555,
            after: 2_000_000);
    }
}
