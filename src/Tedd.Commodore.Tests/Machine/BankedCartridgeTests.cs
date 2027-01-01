using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Tedd.Commodore.DevTools;
using Tedd.Commodore.Emulator.C128;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Media;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Tests.Machine;

/// <summary>
/// .CRT files of the hardware types with bank switching. The files are made here: ROML bank n is filled with the
/// byte n, ROMH bank n with $80 + n. The register rules are those of the VICE documentation of the format.
/// </summary>
[TestFixture]
public class BankedCartridgeTests
{
    private static byte[] Filled(int size, int value)
    {
        var data = new byte[size];
        data.AsSpan().Fill((byte)value);
        return data;
    }

    // Banks of 8 KiB at $8000; with high also banks at $A000.
    private static byte[] Crt(CartridgeHardware type, int banks, bool high = false, int subtype = 0)
    {
        var chips = new System.Collections.Generic.List<CrtChip>();
        for (int b = 0; b < banks; b++)
        {
            chips.Add(new CrtChip(0x8000, Filled(8192, b), b));
            if (high) chips.Add(new CrtChip(0xA000, Filled(8192, 0x80 + b), b));
        }
        byte[] crt = MediaBuilder.BuildCrt("TEST", chips, exrom: true, game: true, hardwareType: (int)type);
        crt[0x1A] = (byte)subtype;
        return crt;
    }

    private static BankedCartridge Device(CartridgeHardware type, int banks, bool high = false, int subtype = 0) =>
        (BankedCartridge)CrtFile.CreateDevice(Crt(type, banks, high, subtype));

    private static int Lo(ExpansionDevice d) => d.RomL![d.RomLOffset];
    private static int Hi(ExpansionDevice d) => d.RomH![d.RomHOffset];
    private static (bool, bool) Lines(ExpansionDevice d) => (d.Exrom, d.Game);

    private static readonly (bool, bool) Off = (true, true), Game8K = (false, true), Game16K = (false, false), Ultimax = (true, false);

    #region The registers of each type

    [Test]
    public void Ocean()
    {
        var d = Device(CartridgeHardware.Ocean, 16);
        Assert.That(Lines(d), Is.EqualTo(Game16K));
        d.WriteIo(0xDE00, 0x85);
        Assert.That(Lo(d), Is.EqualTo(5));
        Assert.That(Hi(d), Is.EqualTo(5), "the same bank at $A000");
        d.WriteIo(0xDF00, 0x82);
        Assert.That(Lo(d), Is.EqualTo(5), "I/O 2 is not the register");
        Assert.That(Lines(Device(CartridgeHardware.Ocean, 64)), Is.EqualTo(Game8K), "the 512 KiB cartridge");
    }

    [Test]
    public void Ocean_256K_file_with_the_upper_banks_at_A000()
    {
        var chips = Enumerable.Range(0, 32).Select(b => new CrtChip((ushort)(b < 16 ? 0x8000 : 0xA000), Filled(8192, b), b)).ToList();
        var d = CrtFile.CreateDevice(MediaBuilder.BuildCrt("TEST", chips, false, false, (int)CartridgeHardware.Ocean));
        d.WriteIo(0xDE00, 0x80 | 20);
        Assert.That(Lo(d), Is.EqualTo(20));
        Assert.That(Hi(d), Is.EqualTo(20));
    }

    [Test]
    public void Fun_Play()
    {
        var d = Device(CartridgeHardware.FunPlay, 16);
        Assert.That(Lines(d), Is.EqualTo(Game8K));
        foreach (var (value, bank) in new[] { (0x00, 0), (0x08, 1), (0x10, 2), (0x38, 7), (0x01, 8), (0x09, 9), (0x39, 15) })
        {
            d.WriteIo(0xDE00, (byte)value);
            Assert.That(Lo(d), Is.EqualTo(bank), $"${value:X2}");
        }
        d.WriteIo(0xDE00, 0x86);
        Assert.That(Lines(d), Is.EqualTo(Off));
    }

    [Test]
    public void Super_Games()
    {
        var d = Device(CartridgeHardware.SuperGames, 4, high: true);
        Assert.That(Lines(d), Is.EqualTo(Game16K));
        d.WriteIo(0xDF00, 0x02);
        Assert.That((Lo(d), Hi(d)), Is.EqualTo((2, 0x82)));
        d.WriteIo(0xDF00, 0x04);
        Assert.That(Lines(d), Is.EqualTo(Off));
        d.WriteIo(0xDF00, 0x09);
        Assert.That((Lo(d), Lines(d)), Is.EqualTo((1, Game16K)));
        d.WriteIo(0xDF00, 0x02);
        Assert.That(Lo(d), Is.EqualTo(1), "the latch holds the register until reset");
        d.Reset(hard: false);
        Assert.That(Lo(d), Is.EqualTo(0));
        d.WriteIo(0xDF00, 0x03);
        Assert.That(Lo(d), Is.EqualTo(3));
    }

    [Test]
    public void C64_Game_System_and_Dinamic()
    {
        var gs = Device(CartridgeHardware.C64GameSystem, 64);
        Assert.That(Lines(gs), Is.EqualTo(Game8K));
        gs.WriteIo(0xDE25, 0);
        Assert.That(Lo(gs), Is.EqualTo(0x25));
        gs.ReadIo(0xDE00);
        Assert.That(Lo(gs), Is.EqualTo(0));

        var dinamic = Device(CartridgeHardware.Dinamic, 16);
        dinamic.WriteIo(0xDE03, 0);
        Assert.That(Lo(dinamic), Is.EqualTo(0), "a write does not select");
        dinamic.PeekIo(0xDE03);
        Assert.That(Lo(dinamic), Is.EqualTo(0), "a debugger read does not select");
        dinamic.ReadIo(0xDE03);
        Assert.That(Lo(dinamic), Is.EqualTo(3));
    }

    [Test]
    public void Magic_Desk_and_Magic_Desk_16K()
    {
        var d = Device(CartridgeHardware.MagicDesk, 8);
        Assert.That(Lines(d), Is.EqualTo(Game8K));
        d.WriteIo(0xDE00, 0x03);
        Assert.That(Lo(d), Is.EqualTo(3));
        d.WriteIo(0xDE00, 0x83);
        Assert.That(Lines(d), Is.EqualTo(Off));
        d.WriteIo(0xDE00, 0x0A);
        Assert.That((Lo(d), Lines(d)), Is.EqualTo((2, Game8K)), "the bank number wraps at the size of the ROM");

        var chips = Enumerable.Range(0, 4).Select(b => new CrtChip(0x8000, Filled(8192, b).Concat(Filled(8192, 0x80 + b)).ToArray(), b)).ToList();
        var d16 = CrtFile.CreateDevice(MediaBuilder.BuildCrt("TEST", chips, false, false, (int)CartridgeHardware.MagicDesk16));
        Assert.That(Lines(d16), Is.EqualTo(Game16K));
        d16.WriteIo(0xDE00, 0x02);
        Assert.That((Lo(d16), Hi(d16)), Is.EqualTo((2, 0x82)));
    }

    [Test]
    public void Comal_80()
    {
        var d = Device(CartridgeHardware.Comal80, 4, high: true);
        Assert.That(Lines(d), Is.EqualTo(Game16K));
        d.WriteIo(0xDE00, 0x02);
        Assert.That((Lo(d), Hi(d)), Is.EqualTo((2, 0x82)));
        d.WriteIo(0xDE00, 0x40);
        Assert.That(Lines(d), Is.EqualTo(Off));

        var grey = Device(CartridgeHardware.Comal80, 4, high: true, subtype: 1);
        grey.WriteIo(0xDE00, 0x41);
        Assert.That((Lo(grey), Lines(grey)), Is.EqualTo((1, Game8K)));
    }

    [Test]
    public void EasyFlash()
    {
        var d = Device(CartridgeHardware.EasyFlash, 64, high: true);
        Assert.That(Lines(d), Is.EqualTo(Ultimax), "the start is in Ultimax mode: the reset vector is in ROMH of bank 0");
        Assert.That(Hi(d), Is.EqualTo(0x80));
        d.WriteIo(0xDE00, 0x03);
        Assert.That((Lo(d), Hi(d)), Is.EqualTo((3, 0x83)));
        d.WriteIo(0xDE02, 0x07);
        Assert.That(Lines(d), Is.EqualTo(Game16K));
        d.WriteIo(0xDE02, 0x06);
        Assert.That(Lines(d), Is.EqualTo(Game8K));
        d.WriteIo(0xDE02, 0x04);
        Assert.That(Lines(d), Is.EqualTo(Off));
        d.WriteIo(0xDE02, 0x05);
        Assert.That(Lines(d), Is.EqualTo(Ultimax));
        d.WriteIo(0xDF10, 0x5A);
        Assert.That(d.ReadIo(0xDF10), Is.EqualTo(0x5A), "256 bytes of RAM in I/O 2");
        d.Reset(hard: false);
        Assert.That((Lo(d), Lines(d)), Is.EqualTo((0, Ultimax)));
        Assert.That(d.PeekIo(0xDF10), Is.EqualTo(0x5A), "the RAM keeps its content over the reset button");
    }

    [Test]
    public void EasyFlash_bank_without_a_chip_reads_FF()
    {
        var chips = new[] { new CrtChip(0xA000, Filled(8192, 0x80), 0), new CrtChip(0x8000, Filled(8192, 9), 9) };
        var d = CrtFile.CreateDevice(MediaBuilder.BuildCrt("TEST", chips, true, false, (int)CartridgeHardware.EasyFlash));
        Assert.That(Lo(d), Is.EqualTo(0xFF));
        d.WriteIo(0xDE00, 9);
        Assert.That((Lo(d), Hi(d)), Is.EqualTo((9, 0xFF)));
    }

    [Test]
    public void Rgcd_and_GMod2()
    {
        var d = Device(CartridgeHardware.Rgcd, 8);
        d.WriteIo(0xDE00, 0x03);
        Assert.That((Lo(d), Lines(d)), Is.EqualTo((3, Game8K)));
        d.WriteIo(0xDE00, 0x08);
        Assert.That(Lines(d), Is.EqualTo(Off));
        d.WriteIo(0xDE00, 0x01);
        Assert.That(Lines(d), Is.EqualTo(Off), "off until reset");
        var hucky = Device(CartridgeHardware.Rgcd, 8, subtype: 1);
        hucky.WriteIo(0xDE00, 0x01);
        Assert.That(Lo(hucky), Is.EqualTo(6), "subtype 1 has the banks in the opposite order");

        var g = Device(CartridgeHardware.GMod2, 64);
        g.WriteIo(0xDE00, 0x05);
        Assert.That((Lo(g), Lines(g)), Is.EqualTo((5, Game8K)));
        g.WriteIo(0xDE00, 0x45);
        Assert.That(Lines(g), Is.EqualTo(Off));
    }

    [Test]
    public void Simons_BASIC_Rex_Final_Cartridge_I_and_Warp_Speed()
    {
        var simons = Device(CartridgeHardware.SimonsBasic, 1, high: true);
        Assert.That(Lines(simons), Is.EqualTo(Game8K));
        simons.WriteIo(0xDE00, 0x01);
        Assert.That((Lines(simons), Hi(simons)), Is.EqualTo((Game16K, 0x80)));
        simons.WriteIo(0xDE00, 0x00);
        Assert.That(Lines(simons), Is.EqualTo(Game8K));

        var rex = Device(CartridgeHardware.RexUtility, 1);
        rex.ReadIo(0xDF00);
        Assert.That(Lines(rex), Is.EqualTo(Off));
        rex.ReadIo(0xDFC0);
        Assert.That(Lines(rex), Is.EqualTo(Game8K));

        var rom = Filled(16384, 0);
        rom[0x1E10] = 0x11;
        rom[0x1F20] = 0x22;
        byte[] Rom16(CartridgeHardware type) => MediaBuilder.BuildCrt("TEST", new[] { new CrtChip(0x8000, rom) }, false, false, (int)type);
        var final1 = CrtFile.CreateDevice(Rom16(CartridgeHardware.FinalCartridge1));
        Assert.That(Lines(final1), Is.EqualTo(Game16K));
        Assert.That(final1.ReadIo(0xDE10), Is.EqualTo(0x11), "the ROM shows in I/O 1");
        Assert.That(Lines(final1), Is.EqualTo(Off), "an access to I/O 1 switches the ROM off");
        Assert.That(final1.PeekIo(0xDF20), Is.EqualTo(0x22));
        Assert.That(Lines(final1), Is.EqualTo(Off), "a debugger read changes nothing");
        final1.WriteIo(0xDF00, 0);
        Assert.That(Lines(final1), Is.EqualTo(Game16K));

        var warp = CrtFile.CreateDevice(Rom16(CartridgeHardware.WarpSpeed));
        warp.WriteIo(0xDF00, 0);
        Assert.That(Lines(warp), Is.EqualTo(Off));
        Assert.That(warp.ReadIo(0xDF20), Is.EqualTo(0x22), "the ROM stays in I/O 1 and I/O 2");
        warp.WriteIo(0xDE00, 0);
        Assert.That(Lines(warp), Is.EqualTo(Game16K));
    }

    #endregion

    #region Files

    [Test]
    public void Unsupported_type_names_the_supported_types()
    {
        var e = Assert.Throws<NotSupportedException>(() => CrtFile.CreateDevice(Crt((CartridgeHardware)9, 4)));
        Assert.That(e!.Message, Does.Contain("type 9").And.Contain("19 (Magic Desk").And.Contain("32 (EasyFlash)"));
        var session = new EmulatorSession(Roms(), attachDrive: false);
        Assert.Throws<NotSupportedException>(() => session.AttachCartridge(Crt((CartridgeHardware)36, 4), "x"));
        Assert.That(session.Machine.Expansion, Is.Null);
    }

    [Test]
    public void Normal_cartridge_file_gives_the_plain_cartridge()
    {
        var d = CrtFile.CreateDevice(MediaBuilder.BuildNormalCrt("N", Filled(8192, 7)));
        Assert.That(d, Is.TypeOf<Cartridge>());
    }

    [Test]
    public void Damaged_packets_are_refused()
    {
        byte[] crt = Crt(CartridgeHardware.MagicDesk, 2);
        byte[] zero = (byte[])crt.Clone();
        zero[0x44] = zero[0x45] = zero[0x46] = zero[0x47] = 0;             // packet length 0
        Assert.Throws<InvalidDataException>(() => CrtFile.Parse(zero));
        Assert.Throws<InvalidDataException>(() => Cartridge.FromCrt(Patch(zero, 0x17, 0)));
        Assert.Throws<InvalidDataException>(() => CrtFile.Parse(crt.AsSpan(0, crt.Length - 100).ToArray()));

        var file = CrtFile.Parse(crt);
        Assert.That(file.HardwareType, Is.EqualTo(19));
        Assert.That(file.Chips.Select(c => c.Bank), Is.EqualTo(new[] { 0, 1 }));
        Assert.That(file.Chips[1].LoadAddress, Is.EqualTo(0x8000));
    }

    [Test]
    public void Normal_cartridge_files_with_known_defects_load()
    {
        byte[] crt = MediaBuilder.BuildNormalCrt("N", Filled(8192, 7));
        var cut = CrtFile.CreateDevice(crt.AsSpan(0, crt.Length - 100).ToArray());
        Assert.That(cut.RomL![0], Is.EqualTo(7), "the last packet is cut short");
        var header20 = CrtFile.CreateDevice(Patch(crt, 0x13, 0x20));
        Assert.That(header20.RomL![0], Is.EqualTo(7), "the header gives the length $20");
        Assert.That(CrtFile.Parse(Patch(crt, 0x13, 0x20)).Chips.Count, Is.EqualTo(1));
    }

    private static byte[] Patch(byte[] data, int at, byte value)
    {
        var copy = (byte[])data.Clone();
        copy[at] = value;
        return copy;
    }

    #endregion

    #region In the machine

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

    private static void Run(DevToolsHost host, string source, int cycles)
    {
        Ok(host, "assemble", System.Text.Json.JsonSerializer.Serialize(new { source = "* = $C000\n sei\n" + source, set_pc = true }));
        for (int i = 0; i < cycles; i++) host.Machine.Clock();
    }

    // Each bank: its number at $8000 and the routine LDA #bank, RTS at $8010.
    private static byte[] MagicDeskWithCode(int banks)
    {
        var chips = new System.Collections.Generic.List<CrtChip>();
        for (int b = 0; b < banks; b++)
        {
            byte[] rom = Filled(8192, b);
            rom[0x10] = 0xA9; rom[0x11] = (byte)(0x40 + b); rom[0x12] = 0x60;
            chips.Add(new CrtChip(0x8000, rom, b));
        }
        return MediaBuilder.BuildCrt("TEST", chips, false, true, (int)CartridgeHardware.MagicDesk);
    }

    // The 6510 runs code from the ROM and changes the bank, also with the compiled fast path of a scaled CPU clock.
    [TestCase(false)]
    [TestCase(true)]
    public void Program_switches_banks_and_runs_code_from_them(bool scaledCpu)
    {
        using var host = Host();
        host.Session.AttachCartridge(MagicDeskWithCode(4), "test");
        if (scaledCpu) Ok(host, "clock_set", "{\"mhz\":63.055872,\"scaling\":\"cpu\"}");
        // Each change of the bank makes the fast path compile again, thus the scaled run is short.
        Run(host, """
            loop: lda #2
                  sta $de00
                  lda $8000
                  sta $0400
                  jsr $8010
                  sta $0401
                  lda #1
                  sta $de00
                  jsr $8010
                  sta $0402
                  lda #$80
                  sta $de00
                  lda $8000
                  sta $0403
                  jmp loop
            """, scaledCpu ? 5_000 : 300_000);
        var ram = host.Machine.Ram;
        ram[0x8000] = 0x99;
        for (int i = 0; i < 2000; i++) host.Machine.Clock();
        Assert.That(new[] { ram[0x0400], ram[0x0401], ram[0x0402], ram[0x0403] }, Is.EqualTo(new byte[] { 2, 0x42, 0x41, 0x99 }));
    }

    [Test]
    public void Reset_selects_bank_0_again()
    {
        using var host = Host();
        host.Session.AttachCartridge(MagicDeskWithCode(4), "test");
        host.Machine.WriteMemory(0xDE00, 0x83);
        Assert.That(host.Machine.PeekMemory(0x8000), Is.Not.EqualTo(3), "the ROM is off");
        host.Machine.WriteMemory(0xDE00, 0x03);
        Assert.That(host.Machine.PeekMemory(0x8000), Is.EqualTo(3));
        host.Machine.Reset(hard: false);
        Assert.That(host.Machine.PeekMemory(0x8000), Is.EqualTo(0));
    }

    [Test]
    public void Machine_state_keeps_the_bank()
    {
        using var a = Host();
        a.Session.AttachCartridge(MagicDeskWithCode(4), "test");
        a.Machine.WriteMemory(0xDE00, 0x03);
        byte[] state = MachineState.Save(a.Machine);

        using var b = Host();
        MachineState.Load(b.Machine, state);
        var cart = b.Machine.Expansion as BankedCartridge;
        Assert.That(cart, Is.Not.Null, "the load made the cartridge");
        Assert.That(cart!.Bank, Is.EqualTo(3));
        Assert.That(b.Machine.PeekMemory(0x8000), Is.EqualTo(3));
        b.Machine.WriteMemory(0xDE00, 0x01);
        Assert.That(b.Machine.PeekMemory(0x8000), Is.EqualTo(1), "the cartridge is connected to the memory map");
        b.Machine.WriteMemory(0xDE00, 0x80);
        b.Machine.Ram[0x8000] = 0x77;
        Assert.That(b.Machine.PeekMemory(0x8000), Is.EqualTo(0x77));
    }

    [Test]
    public void Zaxxon_selects_the_bank_with_a_read_of_ROML()
    {
        var chips = new[]
        {
            new CrtChip(0x8000, Filled(4096, 0x5A), 0), new CrtChip(0xA000, Filled(8192, 0xA0), 0), new CrtChip(0xA000, Filled(8192, 0xA1), 1),
        };
        using var host = Host();
        host.Session.AttachCartridge(MediaBuilder.BuildCrt("TEST", chips, false, false, (int)CartridgeHardware.Zaxxon), "test");
        Assert.That(host.Machine.PeekMemory(0x9000), Is.EqualTo(0x5A), "the 4 KiB ROM repeats");
        Assert.That(host.Machine.PeekMemory(0xA000), Is.EqualTo(0xA0), "a debugger read does not select");
        Run(host, """
                  lda $9000
                  lda $a000
                  sta $0400
                  lda $8000
                  sta $0402
                  lda $a000
                  sta $0401
            stop: jmp stop
            """, 200);
        var ram = host.Machine.Ram;
        Assert.That(new[] { ram[0x0400], ram[0x0401], ram[0x0402] }, Is.EqualTo(new byte[] { 0xA1, 0xA0, 0x5A }));
    }

    public enum RunMode { Clock, RunFrame, ScaledCpu }

    // Starts the CPU at $8000 and runs at least the given number of system cycles.
    private static void RunFrom8000(DevToolsHost host, RunMode mode, int cycles)
    {
        if (mode == RunMode.ScaledCpu) Ok(host, "clock_set", "{\"mhz\":63.055872,\"scaling\":\"cpu\"}");
        Ok(host, "cpu_set", "{\"pc\":\"$8000\"}");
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

    // The cartridge code itself runs in ROML: each opcode fetch goes through the watched window.
    [TestCase(RunMode.Clock)]
    [TestCase(RunMode.RunFrame)]
    [TestCase(RunMode.ScaledCpu)]
    public void Zaxxon_code_in_ROML_selects_the_bank(RunMode mode)
    {
        byte[] rom = Filled(4096, 0xEA);
        new byte[] { 0x78, 0x4C, 0x10, 0x90 }.CopyTo(rom, 0);                                           // sei, jmp $9010
        new byte[] { 0xAD, 0x00, 0xA0, 0x8D, 0x00, 0x04, 0x4C, 0x20, 0x80 }.CopyTo(rom, 0x10);        // lda $a000, sta $0400, jmp $8020
        new byte[] { 0xAD, 0x00, 0xA0, 0x8D, 0x01, 0x04, 0x4C, 0x26, 0x80 }.CopyTo(rom, 0x20);        // lda $a000, sta $0401, jmp *
        var chips = new[] { new CrtChip(0x8000, rom, 0), new CrtChip(0xA000, Filled(8192, 0xA0), 0), new CrtChip(0xA000, Filled(8192, 0xA1), 1) };
        using var host = Host();
        host.Session.AttachCartridge(MediaBuilder.BuildCrt("TEST", chips, false, false, (int)CartridgeHardware.Zaxxon), "test");
        RunFrom8000(host, mode, 500);
        Assert.That(new[] { host.Machine.Ram[0x0400], host.Machine.Ram[0x0401] }, Is.EqualTo(new byte[] { 0xA1, 0xA0 }));
    }

    // 1,280 cycles of code in the ROM (the ROM must stay on), then more than 512 cycles in RAM (the ROM goes off).
    [TestCase(RunMode.Clock)]
    [TestCase(RunMode.RunFrame)]
    public void Epyx_FastLoad_code_in_ROML_holds_the_ROM_on(RunMode mode)
    {
        byte[] rom = Filled(8192, 0xEA);
        new byte[] { 0x78, 0xA2, 0x00, 0xE8, 0xD0, 0xFD, 0xA9, 0xE5, 0x8D, 0x00, 0x04, 0x4C, 0x00, 0xC0 }.CopyTo(rom, 0);
        using var host = Host();
        host.Session.AttachCartridge(MediaBuilder.BuildCrt("TEST", new[] { new CrtChip(0x8000, rom) }, false, true, (int)CartridgeHardware.EpyxFastLoad), "test");
        host.Machine.Ram[0x8000] = 0x11;
        Ok(host, "assemble", System.Text.Json.JsonSerializer.Serialize(new
        {
            source = """
                * = $C000
                      ldy #3
                      ldx #0
                wait: dex
                      bne wait
                      dey
                      bne wait
                      lda $8000
                      sta $0401
                      lda $de00
                      lda $8000
                      sta $0402
                stop: jmp stop
                """,
        }));
        RunFrom8000(host, mode, 8000);
        var ram = host.Machine.Ram;
        Assert.That(new[] { ram[0x0400], ram[0x0401], ram[0x0402] }, Is.EqualTo(new byte[] { 0xE5, 0x11, 0x78 }));
    }

    [Test]
    public void Epyx_FastLoad_switches_off_after_512_cycles_without_a_read()
    {
        byte[] rom = Filled(8192, 0xE5);
        rom[0x1F07] = 0x77;
        using var host = Host();
        host.Session.AttachCartridge(MediaBuilder.BuildCrt("TEST", new[] { new CrtChip(0x8000, rom) }, false, true, (int)CartridgeHardware.EpyxFastLoad), "test");
        var machine = host.Machine;
        machine.Ram[0x8000] = 0x11;
        Assert.That(machine.PeekMemory(0x8000), Is.EqualTo(0xE5));
        for (int i = 0; i < 500; i++) machine.Clock();
        Assert.That(machine.PeekMemory(0x8000), Is.EqualTo(0xE5));
        for (int i = 0; i < 20; i++) machine.Clock();
        Assert.That(machine.PeekMemory(0x8000), Is.EqualTo(0x11), "the ROM is off");
        Assert.That(machine.PeekMemory(0xDF07), Is.EqualTo(0x77), "the last page of the ROM stays in I/O 2");

        // A read of I/O 1 switches it on; reads of the ROM hold it on.
        Run(host, """
                  lda $de00
            loop: lda $8000
                  sta $0400
                  jmp loop
            """, 3000);
        Assert.That(machine.Ram[0x0400], Is.EqualTo(0xE5));
        Assert.That(machine.PeekMemory(0x8000), Is.EqualTo(0xE5));
    }

    // Bank 0 starts through the CBM80 signature, copies a routine to RAM that selects bank 1 and stores $9FFF in $02.
    private static byte[] AutostartMagicDesk()
    {
        byte[] bank0 = Filled(8192, 0xB0);
        new byte[]
        {
            0x09, 0x80, 0x09, 0x80, 0xC3, 0xC2, 0xCD, 0x38, 0x30,
            0x78, 0xA2, 0x0C, 0xBD, 0x18, 0x80, 0x9D, 0x34, 0x03, 0xCA, 0x10, 0xF7, 0x4C, 0x34, 0x03,
            0xA9, 0x01, 0x8D, 0x00, 0xDE, 0xAD, 0xFF, 0x9F, 0x85, 0x02, 0x4C, 0x3E, 0x03,
        }.CopyTo(bank0, 0);
        var chips = new[] { new CrtChip(0x8000, bank0, 0), new CrtChip(0x8000, Filled(8192, 0xB1), 1) };
        return MediaBuilder.BuildCrt("TEST", chips, false, true, (int)CartridgeHardware.MagicDesk);
    }

    [Test]
    public void C64_KERNAL_starts_a_banked_cartridge()
    {
        var roms = RomSet.TryLoadDefault();
        if (roms is null) Assert.Ignore("C64 ROM images not available");
        var session = new EmulatorSession(roms!, attachDrive: false);
        session.AttachCartridge(AutostartMagicDesk(), "test");
        for (int i = 0; i < 100; i++) session.Machine.RunFrame();
        Assert.That(session.Machine.Ram[0x02], Is.EqualTo(0xB1));
    }

    [Test]
    public void C128_starts_a_banked_cartridge_in_C64_mode()
    {
        var session = new EmulatorSession(C128SystemTests.Roms(), attachDrive: false);
        session.AttachCartridge(AutostartMagicDesk(), "test");
        for (int i = 0; i < 100; i++) session.Machine.RunFrame();
        Assert.That(session.C128!.C64Mode, Is.True);
        Assert.That(session.Machine.Ram[0x02], Is.EqualTo(0xB1));
    }

    // The start-up code of the Z80 selects C64 mode when the Commodore key is down; no cartridge is needed.
    [Test]
    public void C128_with_the_Commodore_key_at_reset_starts_BASIC_V2()
    {
        var session = new EmulatorSession(C128SystemTests.Roms(), attachDrive: false);
        session.Machine.Reset(hard: true);
        session.Machine.Keyboard.Press(C64Key.Commodore);
        for (int i = 0; i < 60; i++) session.Machine.RunFrame();
        session.Machine.Keyboard.Release(C64Key.Commodore);
        for (int i = 0; i < 200; i++) session.Machine.RunFrame();
        Assert.That(session.C128!.C64Mode, Is.True);
        Assert.That(session.Machine.GetScreenText(), Does.Contain("BASIC V2"));
    }

    [Test]
    public void File_create_writes_a_cartridge_with_banks()
    {
        string dir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "banked-crt");
        Directory.CreateDirectory(dir);
        string bank1 = Path.Combine(dir, "bank1.prg");
        File.WriteAllBytes(bank1, new byte[] { 0x00, 0x80, 0x31, 0x32 });
        string crt = Path.Combine(dir, "game.crt");
        using var host = Host();
        string text = Ok(host, "file_create", System.Text.Json.JsonSerializer.Serialize(new
        {
            format = "crt", hardware = "magicdesk", path = crt, load = true, files = new[] { bank1 },
            source = "* = $8000\n .byte $30\n",
        }));
        Assert.That(text, Does.Contain("hardware type 19").And.Contain("2 bank(s)"));
        var cart = host.Machine.Expansion as BankedCartridge;
        Assert.That(cart, Is.Not.Null);
        Assert.That(cart!.Hardware, Is.EqualTo(CartridgeHardware.MagicDesk));
        Assert.That(host.Machine.PeekMemory(0x8000), Is.EqualTo(0x30));
        host.Machine.WriteMemory(0xDE00, 1);
        Assert.That(host.Machine.PeekMemory(0x8001), Is.EqualTo(0x32));
        Assert.That(host.Machine.PeekMemory(0x8002), Is.EqualTo(0xFF));

        File.WriteAllBytes(bank1, new byte[] { 0x00, 0xC0, 0x31 });
        var wrong = host.Call("file_create", System.Text.Json.JsonSerializer.Serialize(new { format = "crt", hardware = "ocean", path = crt, files = new[] { bank1 }, hex = "00" }));
        Assert.That(wrong.IsError, Is.True);
        Assert.That(wrong.Text, Does.Contain("$C000"));
    }

    #endregion
}
