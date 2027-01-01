using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Tedd.Commodore.DevTools;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Coprocessor;
using Tedd.Commodore.Emulator.Media;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Tests.Machine;

/// <summary>
/// The buttons of cartridges: the freeze and reset buttons of the known freezer cartridges and the buttons that a
/// co-processor cartridge file names. The cartridge files are made here; no ROM of a real cartridge is used. The
/// register rules are those of the VICE source (actionreplay.c, final3.c, final.c, supersnapshot.c).
/// </summary>
[TestFixture]
public class CartridgeButtonTests
{
    private static byte[] Filled(int size, int value)
    {
        var data = new byte[size];
        data.AsSpan().Fill((byte)value);
        return data;
    }

    private static int Lo(ExpansionDevice d) => d.RomL![d.RomLOffset];
    private static int Hi(ExpansionDevice d) => d.RomH![d.RomHOffset];
    private static (bool, bool) Lines(ExpansionDevice d) => (d.Exrom, d.Game);

    private static readonly (bool, bool) Off = (true, true), Game8K = (false, true), Game16K = (false, false), Ultimax = (true, false);

    // Action Replay: 4 banks of 8 KiB, bank n filled with n.
    private static BankedCartridge ActionReplay() =>
        (BankedCartridge)CrtFile.CreateDevice(MediaBuilder.BuildCrt("TEST",
            Enumerable.Range(0, 4).Select(b => new CrtChip(0x8000, Filled(8192, b), b)).ToList(), false, true, (int)CartridgeHardware.ActionReplay));

    // 16 KiB banks: the first half filled with n, the second half with $80 + n.
    private static BankedCartridge Banks16K(CartridgeHardware type, int banks) =>
        (BankedCartridge)CrtFile.CreateDevice(MediaBuilder.BuildCrt("TEST",
            Enumerable.Range(0, banks).Select(b => new CrtChip(0x8000, Filled(8192, b).Concat(Filled(8192, 0x80 + b)).ToArray(), b)).ToList(),
            false, false, (int)type));

    #region The registers

    [Test]
    public void Action_Replay_register()
    {
        var d = ActionReplay();
        Assert.That(d.Buttons.Select(b => b.Id), Is.EqualTo(new[] { "freeze", "reset" }));
        Assert.That((Lines(d), Lo(d)), Is.EqualTo((Game8K, 0)));
        d.WriteIo(0xDE00, 0x10);
        Assert.That((Lines(d), Lo(d), Hi(d)), Is.EqualTo((Game8K, 2, 2)), "bits 3-4 are the bank; the same ROM is in both windows");
        Assert.That(d.ReadIo(0xDF10), Is.EqualTo(2), "I/O 2 shows the ROM");
        d.WriteIo(0xDE00, 0x01);
        Assert.That(Lines(d), Is.EqualTo(Game16K));
        d.WriteIo(0xDE00, 0x03);
        Assert.That(Lines(d), Is.EqualTo(Ultimax));

        d.WriteIo(0xDE00, 0x20);
        Assert.That(d.RamSelected, Is.True);
        d.RomLWrite(0x8000, 0x5A);
        d.WriteIo(0xDF00, 0x6B);
        Assert.That((Lo(d), d.RomL![0x1F00], d.ReadIo(0xDF00)), Is.EqualTo((0x5A, 0x6B, (byte?)0x6B)), "RAM in ROML and in I/O 2");
        d.WriteIo(0xDE00, 0x00);
        d.RomLWrite(0x8000, 0x11);
        Assert.That(Lo(d), Is.EqualTo(0), "a write does not change the ROM");

        d.WriteIo(0xDE00, 0x0E);
        Assert.That((Lines(d), d.ReadIo(0xDF00)), Is.EqualTo((Off, (byte?)null)), "bit 2 switches the cartridge off");
        d.WriteIo(0xDE00, 0x00);
        Assert.That(Lines(d), Is.EqualTo(Off), "and the register with it");
        d.Reset(hard: false);
        Assert.That((Lines(d), Lo(d)), Is.EqualTo((Game8K, 0)));
        d.WriteIo(0xDE00, 0x20);
        Assert.That(Lo(d), Is.EqualTo(0x5A), "the RAM keeps its content at a reset");
    }

    [Test]
    public void Action_Replay_freeze()
    {
        var d = ActionReplay();
        d.WriteIo(0xDE00, 0x1E);                    // off, bank 3
        d.SetButton("freeze", true);
        d.SetButton("freeze", false);
        Assert.That((d.Nmi, d.FreezePending, Lines(d)), Is.EqualTo((true, true, Off)), "the map changes when the CPU starts the NMI sequence");
        d.NmiTaken();
        Assert.That((Lines(d), d.RamSelected, Hi(d), d.FreezePending), Is.EqualTo((Ultimax, true, 0, false)), "Ultimax, RAM at $8000, bank 0 at $E000");
        Assert.That(d.Nmi, Is.True, "until the program releases it");
        d.WriteIo(0xDE00, 0x40);
        Assert.That((d.Nmi, Lines(d)), Is.EqualTo((false, Game8K)));
        d.NmiTaken();
        Assert.That(Lines(d), Is.EqualTo(Game8K), "an NMI of another source does nothing");
        Assert.That(() => d.SetButton("turbo", true), Throws.ArgumentException);
    }

    [Test]
    public void Final_Cartridge_III()
    {
        var d = Banks16K(CartridgeHardware.FinalCartridge3, 4);
        Assert.That(d.Buttons.Select(b => b.Id), Is.EqualTo(new[] { "freeze", "reset" }));
        Assert.That((Lines(d), Lo(d), Hi(d)), Is.EqualTo((Game16K, 0, 0x80)));
        d.WriteIo(0xDFFE, 0x42);
        Assert.That(Lo(d), Is.EqualTo(0), "only $DFFF is the register");
        d.WriteIo(0xDFFF, 0x42);
        Assert.That((Lines(d), Lo(d), Hi(d), d.Nmi), Is.EqualTo((Game16K, 2, 0x82, false)));
        Assert.That((d.ReadIo(0xDE00), d.ReadIo(0xDF00)), Is.EqualTo(((byte?)2, (byte?)2)), "the ROM shows in I/O 1 and I/O 2");
        d.WriteIo(0xDFFF, 0x50);
        Assert.That(Lines(d), Is.EqualTo(Ultimax), "bit 4 EXROM, bit 5 GAME");
        d.WriteIo(0xDFFF, 0x60);
        Assert.That(Lines(d), Is.EqualTo(Game8K));
        d.WriteIo(0xDFFF, 0x70);
        Assert.That(Lines(d), Is.EqualTo(Off));
        d.WriteIo(0xDFFF, 0x30);
        Assert.That(d.Nmi, Is.True, "bit 6 = 0 pulls NMI");
        d.WriteIo(0xDFFF, 0xF1);
        Assert.That((d.Nmi, Lo(d)), Is.EqualTo((false, 1)));
        d.WriteIo(0xDFFF, 0x42);
        Assert.That(Lo(d), Is.EqualTo(1), "bit 7 hides the register");

        d.SetButton("freeze", true);
        d.NmiTaken();
        Assert.That((Lines(d), Lo(d), Hi(d), d.Nmi), Is.EqualTo((Ultimax, 1, 0x81, true)), "the freeze keeps the bank");
        d.WriteIo(0xDFFF, 0x43);
        Assert.That((Lo(d), d.Nmi), Is.EqualTo((3, false)), "and shows the register again");
    }

    [Test]
    public void Final_Cartridge_I_and_Super_Snapshot()
    {
        var f = Banks16K(CartridgeHardware.FinalCartridge1, 1);
        Assert.That(f.Buttons.Select(b => b.Id), Is.EqualTo(new[] { "freeze" }));
        f.WriteIo(0xDE00, 0);
        Assert.That(Lines(f), Is.EqualTo(Off));
        f.SetButton("freeze", true);
        f.NmiTaken();
        Assert.That((Lines(f), Hi(f), f.Nmi), Is.EqualTo((Ultimax, 0x80, false)), "Ultimax, and the NMI line is released at once");
        f.ReadIo(0xDF00);
        Assert.That(Lines(f), Is.EqualTo(Game16K));

        var s = Banks16K(CartridgeHardware.SuperSnapshot5, 4);
        Assert.That((Lines(s), s.RamSelected, Hi(s)), Is.EqualTo((Ultimax, true, 0x80)), "it starts in Ultimax with its RAM at $8000");
        s.WriteIo(0xDE00, 0x16);                    // bank 3, EXROM low, GAME low
        Assert.That((Lines(s), Lo(s), Hi(s), s.ReadIo(0xDE00)), Is.EqualTo((Game16K, 3, 0x83, (byte?)3)));
        s.WriteIo(0xDE00, 0x09);                    // ROM and register off, both lines high
        Assert.That((Lines(s), s.ReadIo(0xDE00)), Is.EqualTo((Off, (byte?)null)));
        s.WriteIo(0xDE00, 0x16);
        Assert.That(Lines(s), Is.EqualTo(Off), "the register is off too");
        s.SetButton("freeze", true);
        s.NmiTaken();
        Assert.That((Lines(s), s.RamSelected, Hi(s), s.Nmi), Is.EqualTo((Ultimax, true, 0x80, true)));
        s.WriteIo(0xDE00, 0x03);
        Assert.That((s.Nmi, Lines(s), s.RamSelected), Is.EqualTo((false, Game8K, false)), "bit 0 releases NMI");
    }

    [Test]
    public void Cartridges_without_buttons_have_none()
    {
        var d = CrtFile.CreateDevice(MediaBuilder.BuildCrt("TEST", new[] { new CrtChip(0x8000, Filled(8192, 0), 0) }, false, true, (int)CartridgeHardware.MagicDesk));
        Assert.That(d.Buttons, Is.Empty);
        Assert.That(() => d.SetButton("freeze", true), Throws.ArgumentException);
    }

    #endregion

    #region In the machine

    // KERNAL: RTI everywhere; reset at $E000 (JMP $E000); the vectors go to an RTI.
    private static RomSet Roms()
    {
        var kernal = Filled(RomSet.KernalSize, 0x40);
        kernal[0] = 0x4C; kernal[1] = 0x00; kernal[2] = 0xE0;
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

    public enum RunMode { Clock, RunFrame, ScaledCpu }

    private static void Run(DevToolsHost host, RunMode mode, int cycles)
    {
        if (mode == RunMode.RunFrame)
        {
            long end = host.Machine.Cycles + cycles;
            while (host.Machine.Cycles < end) host.Machine.RunFrame();
        }
        else
        {
            for (int i = 0; i < cycles; i++) host.Machine.Clock();
        }
    }

    // The program of the computer: it counts in $0402/$0403. All of it is above $1000, thus it is not on the bus
    // in the Ultimax configuration.
    private static void StartCounter(DevToolsHost host, RunMode mode)
    {
        host.Machine.Ram[0x0FF0] = host.Machine.Ram[0x0FF1] = 0;
        if (mode == RunMode.ScaledCpu) Ok(host, "clock_set", "{\"mhz\":63.055872,\"scaling\":\"cpu\"}");
        Ok(host, "assemble", System.Text.Json.JsonSerializer.Serialize(new { source = "* = $C000\nloop: inc $0402\n bne loop\n inc $0403\n jmp loop\n", set_pc = true }));
    }

    // A freezer ROM: the NMI vector (read at $FFFA in Ultimax) goes to $E100. The handler stores the marker, tests
    // the RAM at $8000 when the cartridge has it, and writes 'exit' to the register at 'register'. The KERNAL has
    // an RTI at each address, thus the program continues after the cartridge leaves the bus.
    private static byte[] FreezerRom(int bank, bool ram, ushort register, byte exit)
    {
        byte[] rom = Filled(8192, bank);
        var code = new List<byte> { 0xA9, 0xA5, 0x8D, 0xF0, 0x0F };                                    // lda #$a5, sta $0ff0
        if (ram) code.AddRange(new byte[] { 0xA9, 0x5A, 0x8D, 0x00, 0x80, 0xAD, 0x00, 0x80, 0x8D, 0xF1, 0x0F });   // lda #$5a, sta $8000, lda $8000, sta $0ff1
        code.AddRange(new byte[] { 0xA9, exit, 0x8D, (byte)register, (byte)(register >> 8) });        // lda #exit, sta register
        code.CopyTo(rom, 0x100);
        rom[0x1FFA] = 0x00; rom[0x1FFB] = 0xE1;
        return rom;
    }

    private static byte[] ActionReplayCrt() =>
        MediaBuilder.BuildCrt("TEST", Enumerable.Range(0, 4).Select(b => new CrtChip(0x8000, FreezerRom(b, true, 0xDE00, 0x46), b)).ToList(),
            false, true, (int)CartridgeHardware.ActionReplay);

    // The button stops a running program: the CPU reads the NMI vector from the cartridge, the cartridge program
    // sees its RAM, leaves, and the program of the computer continues.
    [TestCase(RunMode.Clock)]
    [TestCase(RunMode.RunFrame)]
    [TestCase(RunMode.ScaledCpu)]
    public void Action_Replay_freeze_button_runs_the_cartridge_program(RunMode mode)
    {
        using var host = Host();
        host.Session.AttachCartridge(ActionReplayCrt(), "test");
        host.Machine.WriteMemory(0xDE00, 0x06);                 // the cartridge is off: a program runs
        StartCounter(host, mode);
        Run(host, mode, 3000);
        Assert.That(host.Machine.Ram[0x0FF0], Is.EqualTo(0), "nothing happens without the button");
        host.Session.PressCartridgeButton("freeze");
        Run(host, mode, 3000);
        var cart = (BankedCartridge)host.Machine.Expansion!;
        Assert.That(host.Machine.Ram[0x0FF0], Is.EqualTo(0xA5), "the NMI handler of the cartridge ran");
        Assert.That(host.Machine.Ram[0x0FF1], Is.EqualTo(0x5A), "with the cartridge RAM at $8000");
        Assert.That((cart.Exrom, cart.Game, cart.Nmi), Is.EqualTo((true, true, false)), "the cartridge left the bus and released NMI");
        int before = host.Machine.Ram[0x0402] | host.Machine.Ram[0x0403] << 8;
        Run(host, mode, 2000);
        int after = host.Machine.Ram[0x0402] | host.Machine.Ram[0x0403] << 8;
        Assert.That(after, Is.Not.EqualTo(before), "the program continues");
        Assert.That(host.Machine.Cpu.PC, Is.InRange(0xC000, 0xC00A));
    }

    [TestCase(RunMode.Clock)]
    [TestCase(RunMode.RunFrame)]
    public void Final_Cartridge_III_freeze_button_runs_the_cartridge_program(RunMode mode)
    {
        var chips = Enumerable.Range(0, 4).Select(b =>
            new CrtChip(0x8000, Filled(8192, b).Concat(FreezerRom(0x80 + b, false, 0xDFFF, 0xF0)).ToArray(), b)).ToList();
        using var host = Host();
        host.Session.AttachCartridge(MediaBuilder.BuildCrt("TEST", chips, false, false, (int)CartridgeHardware.FinalCartridge3), "test");
        host.Machine.WriteMemory(0xDFFF, 0xF2);                 // off, bank 2, register hidden
        StartCounter(host, mode);
        Run(host, mode, 3000);
        host.Session.PressCartridgeButton("freeze");
        Run(host, mode, 3000);
        var cart = (BankedCartridge)host.Machine.Expansion!;
        Assert.That(host.Machine.Ram[0x0FF0], Is.EqualTo(0xA5));
        Assert.That((cart.Exrom, cart.Game, cart.Nmi, cart.Bank), Is.EqualTo((true, true, false, 0)));
        int before = host.Machine.Ram[0x0402] | host.Machine.Ram[0x0403] << 8;
        Run(host, mode, 2000);
        Assert.That(host.Machine.Ram[0x0402] | host.Machine.Ram[0x0403] << 8, Is.Not.EqualTo(before));
    }

    // The program is in a BRK sequence most of the time: the press comes at each offset of it, also where the NMI
    // takes over the BRK sequence just before the vector fetch.
    [Test]
    public void Freeze_works_at_each_cycle_of_a_program_with_BRK()
    {
        for (int offset = 0; offset < 48; offset++)
        {
            using var host = Host();
            host.Session.AttachCartridge(ActionReplayCrt(), "test");
            host.Machine.WriteMemory(0xDE00, 0x06);
            host.Machine.Ram[0x0FF0] = 0;
            Ok(host, "assemble", System.Text.Json.JsonSerializer.Serialize(new { source = "* = $C000\nloop: brk\n nop\n inc $0402\n jmp loop\n", set_pc = true }));
            Run(host, RunMode.Clock, 200 + offset);
            host.Session.PressCartridgeButton("freeze");
            Run(host, RunMode.Clock, 300);
            var cart = (BankedCartridge)host.Machine.Expansion!;
            Assert.That((host.Machine.Ram[0x0FF0], cart.Nmi, cart.FreezePending), Is.EqualTo(((byte)0xA5, false, false)), $"offset {offset}");
        }
    }

    [Test]
    public void Machine_state_keeps_a_held_button_and_the_coprocessor_buttons()
    {
        using var a = Host();
        Ok(a, "coprocessor", "{\"action\":\"attach\",\"mhz\":8,\"ram_mb\":1,\"cores\":1,\"buttons\":\"Freeze:nmi, Menu\",\"source\":" + Json(ButtonFirmware) + "}");
        Run(a, RunMode.Clock, 200);
        a.Machine.PressExpansionButton("freeze", 500);
        a.Machine.SetExpansionButton("menu", true);
        Run(a, RunMode.Clock, 100);
        byte[] state = MachineState.Save(a.Machine);

        using var b = Host();
        MachineState.Load(b.Machine, state);
        var cp = (CoprocessorCartridge)b.Machine.Expansion!;
        Assert.That(cp.Buttons.Select(x => x.Id), Is.EqualTo(new[] { "freeze", "menu" }));
        Assert.That((cp.ButtonLevels, cp.Nmi, cp.Memory.Read32(0x1000)), Is.EqualTo(((byte)3, true, 1u)), "both are down; the firmware counted one event for the two presses");
        Run(b, RunMode.Clock, 500);
        Assert.That((cp.ButtonLevels, cp.Nmi), Is.EqualTo(((byte)2, false)), "the held button is released at its time");
        b.Machine.SetExpansionButton("menu", false);
        b.Machine.SetExpansionButton("menu", true);
        Run(b, RunMode.Clock, 200);
        Assert.That(cp.Memory.Read32(0x1000), Is.EqualTo(2u));
    }

    [Test]
    public void Reset_button_resets_the_machine()
    {
        using var host = Host();
        host.Session.AttachCartridge(ActionReplayCrt(), "test");
        host.Machine.WriteMemory(0xDE00, 0x1E);
        StartCounter(host, RunMode.Clock);
        Run(host, RunMode.Clock, 1000);
        host.Session.PressCartridgeButton("reset");
        var cart = (BankedCartridge)host.Machine.Expansion!;
        Assert.That((cart.Exrom, cart.Game, cart.Bank), Is.EqualTo((false, true, 0)), "the cartridge is in its reset state");
        Run(host, RunMode.Clock, 100);
        Assert.That(host.Machine.Cpu.PC, Is.InRange(0xE000, 0xE003), "the CPU runs from the reset vector");
    }

    [Test]
    public void Machine_state_keeps_a_pending_freeze()
    {
        using var a = Host();
        a.Session.AttachCartridge(ActionReplayCrt(), "test");
        a.Machine.WriteMemory(0xDE00, 0x06);
        StartCounter(a, RunMode.Clock);
        Run(a, RunMode.Clock, 500);
        a.Machine.SetExpansionButton("freeze", true);
        byte[] state = MachineState.Save(a.Machine);

        using var b = Host();
        MachineState.Load(b.Machine, state);
        Assert.That(((BankedCartridge)b.Machine.Expansion!).FreezePending, Is.True);
        Run(b, RunMode.Clock, 500);
        Assert.That((b.Machine.Ram[0x0FF0], b.Machine.Ram[0x0FF1]), Is.EqualTo(((byte)0xA5, (byte)0x5A)));
    }

    [Test]
    public void C128_in_C64_mode_freezes_with_the_cartridge_RAM()
    {
        var session = new EmulatorSession(C128SystemTests.Roms(), attachDrive: false);
        session.AttachCartridge(ActionReplayCrt(), "test");
        for (int i = 0; i < 100; i++) session.Machine.RunFrame();
        if (!session.C128!.C64Mode) Assert.Ignore("The C128 did not enter C64 mode (no CBM80 signature is needed for EXROM low).");
        session.Machine.Ram[0x0FF0] = session.Machine.Ram[0x0FF1] = 0;
        session.PressCartridgeButton("freeze");
        for (int i = 0; i < 3; i++) session.Machine.RunFrame();
        Assert.That((session.Machine.Ram[0x0FF0], session.Machine.Ram[0x0FF1]), Is.EqualTo(((byte)0xA5, (byte)0x5A)));
    }

    [Test]
    public void Cartridge_tool_lists_and_presses_the_buttons()
    {
        using var host = Host();
        Assert.That(Ok(host, "cartridge", "{}"), Does.Contain("empty"));
        host.Session.AttachCartridge(ActionReplayCrt(), "test");
        string status = Ok(host, "cartridge", "{}");
        Assert.That(status, Does.Contain("ActionReplay").And.Contain("freeze").And.Contain("reset"));
        Assert.That(host.Call("cartridge", "{\"action\":\"press\",\"button\":\"turbo\"}").IsError, Is.True);
        host.Machine.WriteMemory(0xDE00, 0x06);
        StartCounter(host, RunMode.Clock);
        Ok(host, "cartridge", "{\"action\":\"press\",\"button\":\"freeze\"}");
        Run(host, RunMode.Clock, 1000);
        Assert.That(host.Machine.Ram[0x0FF0], Is.EqualTo(0xA5));
    }

    #endregion

    #region Buttons of a co-processor cartridge

    // The firmware counts the presses of its buttons at the address 0x1000 and stores the latch at 0x1004.
    private const string ButtonFirmware = """
                .equ MMIO, 0xF0000000
        _start: li   s0, MMIO
                li   s1, 0x1000
                li   t0, 0x800
                csrw mie, t0
        loop:   wfi
                lw   t1, 0x70(s0)
                srli t1, t1, 8
                andi t1, t1, 0xFF
                beqz t1, loop
                sw   t1, 4(s1)
                sw   t1, 0x70(s0)
                lw   t2, 0(s1)
                addi t2, t2, 1
                sw   t2, 0(s1)
                j    loop
        """;

    private static string Json(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    [Test]
    public void Crt_file_keeps_the_buttons()
    {
        var spec = new CoprocessorSpec { RamBytes = 65536, Cores = 1, FrequencyHz = 1_000_000 };
        spec.Buttons = CoprocessorButton.ParseList("Freeze:nmi, Reset:reset, Menu");
        byte[] crt = CoprocessorCrt.Build("BUTTONS", spec);
        var read = CoprocessorCrt.ReadSpec(crt, out _);
        Assert.That(read.Buttons.Select(b => b.ToString()), Is.EqualTo(new[] { "Freeze:nmi", "Reset:reset", "Menu:input" }));
        var device = CoprocessorCrt.Load(crt);
        Assert.That(device.Buttons.Select(b => (b.Id, b.Kind)), Is.EqualTo(new[]
        {
            ("freeze", ExpansionButtonKind.Freeze), ("reset", ExpansionButtonKind.Reset), ("menu", ExpansionButtonKind.Input),
        }));

        spec.Buttons.Clear();
        Assert.That(CoprocessorCrt.ReadSpec(CoprocessorCrt.Build("NONE", spec), out _).Buttons, Is.Empty, "a file without the packet has no buttons");
        spec.Buttons = CoprocessorButton.ParseList("A,B,C,D,E,F,G,H,I");
        Assert.That(() => spec.Validate(), Throws.ArgumentException, "at most 8");
        spec.Buttons = CoprocessorButton.ParseList("Go, go");
        Assert.That(() => spec.Validate(), Throws.ArgumentException, "two buttons with one name");
        Assert.That(() => CoprocessorButton.ParseList("Go:fly"), Throws.ArgumentException);
    }

    [Test]
    public void Coprocessor_buttons_reach_the_firmware_the_C64_and_the_lines()
    {
        using var host = Host();
        Ok(host, "coprocessor", "{\"action\":\"attach\",\"mhz\":8,\"ram_mb\":1,\"cores\":1,\"buttons\":\"Freeze:nmi, Reset:reset, Menu\",\"source\":" + Json(ButtonFirmware) + "}");
        var cp = (CoprocessorCartridge)host.Machine.Expansion!;
        Assert.That(Ok(host, "cartridge", "{}"), Does.Contain("freeze").And.Contain("menu"));
        Run(host, RunMode.Clock, 200);
        Assert.That(cp.Memory.Read32(0x1000), Is.EqualTo(0));

        // An input button: the firmware gets the external interrupt, the C64 reads the level at $DE31.
        host.Machine.SetExpansionButton("menu", true);
        Assert.That((host.Machine.PeekMemory(0xDE31), host.Machine.PeekMemory(0xDE32), cp.Nmi), Is.EqualTo(((byte)4, (byte)3, false)));
        Run(host, RunMode.Clock, 200);
        Assert.That((cp.Memory.Read32(0x1000), cp.Memory.Read32(0x1004), cp.ButtonLatch), Is.EqualTo((1u, 4u, (byte)0)));
        host.Machine.SetExpansionButton("menu", false);
        Run(host, RunMode.Clock, 200);
        Assert.That((cp.Memory.Read32(0x1000), host.Machine.PeekMemory(0xDE31)), Is.EqualTo((1u, (byte)0)), "the release is no event");

        // An NMI button: the line is low while the button is down.
        Ok(host, "cartridge", "{\"action\":\"press\",\"button\":\"freeze\",\"hold_cycles\":300}");
        Assert.That(cp.Nmi, Is.True);
        Run(host, RunMode.Clock, 400);
        Assert.That((cp.Nmi, cp.Memory.Read32(0x1000), cp.Memory.Read32(0x1004)), Is.EqualTo((false, 2u, 1u)));

        // A reset button: the machine resets, which starts the firmware again.
        StartCounter(host, RunMode.Clock);
        Run(host, RunMode.Clock, 100);
        string text = Ok(host, "cartridge", "{\"action\":\"press\",\"button\":\"reset\"}");
        Assert.That(text, Does.Contain("reset"));
        Run(host, RunMode.Clock, 100);
        Assert.That(host.Machine.Cpu.PC, Is.InRange(0xE000, 0xE003));
    }

    [Test]
    public void Firmware_pulls_the_reset_line()
    {
        using var host = Host();
        Ok(host, "coprocessor", "{\"action\":\"attach\",\"mhz\":1,\"ram_mb\":1,\"cores\":1,\"autostart\":false,\"source\":" + Json("""
            _start: li   s0, 0xF0000000
                    li   t0, 1
                    sw   t0, 0x74(s0)
            stop:   j    stop
            """) + "}");
        StartCounter(host, RunMode.Clock);
        Run(host, RunMode.Clock, 100);
        Assert.That(host.Machine.Cpu.PC, Is.InRange(0xC000, 0xC00A));
        host.Machine.WriteMemory(0xDE20, 1);                    // RUN
        Run(host, RunMode.Clock, 100);
        Assert.That(host.Machine.Cpu.PC, Is.InRange(0xE000, 0xE003), "the computer did a reset");
        Assert.That(((CoprocessorCartridge)host.Machine.Expansion!).Running, Is.False, "the reset holds a processor without autostart");
    }

    [Test]
    public void File_create_writes_the_buttons()
    {
        using var host = Host();
        string path = System.IO.Path.Combine(TestContext.CurrentContext.WorkDirectory, "buttons-test.crt");
        try
        {
            string text = Ok(host, "file_create", "{\"format\":\"crt\",\"path\":" + Json(path) + ",\"rv_mhz\":8,\"rv_ram_mb\":1,\"rv_cores\":1,\"rv_buttons\":\"Freeze:nmi, Menu\",\"rv_source\":" + Json(ButtonFirmware) + "}");
            Assert.That(text, Does.Contain("Freeze:nmi"));
            var spec = CoprocessorCrt.ReadSpec(System.IO.File.ReadAllBytes(path), out _);
            Assert.That(spec.Buttons.Select(b => b.Id), Is.EqualTo(new[] { "freeze", "menu" }));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    #endregion
}
