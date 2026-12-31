using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Tedd.Commodore.DevTools;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Drive;
using Tedd.Commodore.Emulator.Media;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Tests.DevTools;

/// <summary>The media writers (<see cref="MediaBuilder"/>) and the file_create tool: each format is read back by the loader of the emulator.</summary>
[TestFixture]
public class MediaToolTests
{
    private string _dir = "";

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string P(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    private static DevToolsHost Host()
    {
        var kernal = new byte[RomSet.KernalSize];
        kernal[0] = 0x4C; kernal[1] = 0x00; kernal[2] = 0xE0;
        kernal[0x1FFC] = 0x00; kernal[0x1FFD] = 0xE0;
        var roms = new RomSet(new byte[RomSet.BasicSize], kernal, new byte[RomSet.CharSize], null, "", "synthetic");
        return new DevToolsHost(new EmulatorSession(roms, attachDrive: false));
    }

    private static byte[] Pattern(int length, int seed = 1)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)(i * 7 + seed + (i >> 8));
        return data;
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(254)]
    [TestCase(255)]
    [TestCase(508)]
    [TestCase(40_000)]
    public void D64_file_is_read_back(int length)
    {
        var disk = D64Image.CreateEmpty("TEST", "T1");
        int free = disk.FreeBlocks;
        byte[] data = Pattern(length);
        var entry = disk.AddFile("FILE", data);
        Assert.That(entry.Name, Is.EqualTo("FILE"));
        Assert.That(entry.FileType, Is.EqualTo(D64FileType.Prg));
        Assert.That(entry.Closed, Is.True);
        int blocks = Math.Max(1, (length + 253) / 254);
        Assert.That(entry.Blocks, Is.EqualTo(blocks));
        Assert.That(disk.FreeBlocks, Is.EqualTo(free - blocks));

        var again = new D64Image(disk.ToBytes());
        var read = again.ReadDirectory().Single();
        Assert.That(again.ReadFile(read), Is.EqualTo(data));
    }

    [Test]
    public void D64_takes_many_files_and_reports_a_full_disk()
    {
        var disk = D64Image.CreateEmpty("MANY", "MF");
        for (int i = 0; i < 20; i++)
            disk.AddFile("F" + i, Pattern(300 + i, i));
        var entries = disk.ReadDirectory();
        Assert.That(entries.Count, Is.EqualTo(20), "more than one directory sector");
        for (int i = 0; i < 20; i++)
            Assert.That(disk.ReadFile(entries[i]), Is.EqualTo(Pattern(300 + i, i)));
        Assert.Throws<InvalidOperationException>(() => disk.AddFile("F3", new byte[10]), "name exists");
        int free = disk.FreeBlocks;
        Assert.Throws<InvalidOperationException>(() => disk.AddFile("BIG", new byte[200_000]));
        Assert.That(disk.FreeBlocks, Is.EqualTo(free), "a refused file uses no blocks");

        // Fill the disk completely: the directory track is not used for data.
        disk.AddFile("REST", new byte[free * 254]);
        Assert.That(disk.FreeBlocks, Is.EqualTo(0));
        Assert.That(disk.ReadFile(disk.ReadDirectory().Last()).Length, Is.EqualTo(free * 254));
    }

    [Test]
    public void T64_is_read_back()
    {
        var a = new PrgFile(0x0801, Pattern(1000));
        var b = new PrgFile(0xC000, Pattern(77, 9));
        byte[] file = MediaBuilder.BuildT64("MY TAPE", new[] { ("FIRST", a), ("SECOND", b) });
        Assert.That(T64Image.IsT64(file), Is.True);
        var tape = T64Image.Load(file);
        Assert.That(tape.Entries.Count, Is.EqualTo(2));
        Assert.That(tape.Entries[0].Name, Is.EqualTo("FIRST"));
        Assert.That(tape.Entries[0].EndAddressWasCorrected, Is.False);
        Assert.That(tape.GetProgram(0).LoadAddress, Is.EqualTo(0x0801));
        Assert.That(tape.GetProgram(0).Data, Is.EqualTo(a.Data));
        Assert.That(tape.GetProgram(1).LoadAddress, Is.EqualTo(0xC000));
        Assert.That(tape.GetProgram(1).Data, Is.EqualTo(b.Data));
    }

    [Test]
    public void Crt_is_read_back()
    {
        byte[] rom = Pattern(5000);
        var cart = Cartridge.FromCrt(MediaBuilder.BuildNormalCrt("my cart", rom));
        Assert.That(cart.Name, Is.EqualTo("MY CART"));
        Assert.That(cart.Exrom, Is.False);
        Assert.That(cart.Game, Is.True);
        Assert.That(cart.RomL!.AsSpan(0, 5000).SequenceEqual(rom), Is.True);
        Assert.That(cart.RomL![5000], Is.EqualTo(0xFF));

        byte[] big = Pattern(12000);
        var cart16 = Cartridge.FromCrt(MediaBuilder.BuildNormalCrt("BIG", big));
        Assert.That(cart16.Exrom, Is.False);
        Assert.That(cart16.Game, Is.False);
        Assert.That(cart16.RomL!.AsSpan().SequenceEqual(big.AsSpan(0, 8192)), Is.True);
        Assert.That(cart16.RomH!.AsSpan(0, 12000 - 8192).SequenceEqual(big.AsSpan(8192)), Is.True);

        var max = Cartridge.FromCrt(MediaBuilder.BuildNormalCrt("MAX", new byte[] { 1, 2, 3, 4, 5, 6 }, ultimax: true));
        Assert.That(max.IsUltimax, Is.True);
        Assert.That(max.RomH!.AsSpan(8192 - 6).ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 6 }));
    }

    [Test]
    public void Tool_writes_a_prg_with_a_basic_line()
    {
        using var host = Host();
        string path = P("a.prg");
        var result = host.Call("file_create", $$"""{"format":"prg","path":"{{path}}","source":"* = $0810\n lda #1\n sta $d020\n rts\n","basic_start":true}""");
        Assert.That(result.IsError, Is.False, result.Text);
        var prg = PrgFile.Load(path);
        Assert.That(prg.LoadAddress, Is.EqualTo(0x0801));
        // 10 SYS 2064
        Assert.That(prg.Data.AsSpan(0, 12).ToArray(), Is.EqualTo(new byte[] { 0x0B, 0x08, 10, 0, 0x9E, (byte)'2', (byte)'0', (byte)'6', (byte)'4', 0, 0, 0 }));
        Assert.That(prg.Data[0x0810 - 0x0801], Is.EqualTo(0xA9));
        Assert.That(prg.EndAddress, Is.EqualTo(0x0816));

        // Code that is too low for the BASIC line.
        Assert.That(host.Call("file_create", $$"""{"format":"prg","path":"{{path}}","source":"* = $0801\n rts\n","basic_start":true}""").IsError, Is.True);
    }

    [Test]
    public void Tool_writes_disk_tape_and_cartridge()
    {
        using var host = Host();
        host.Call("mem_write", """{"address":"$C000","hex":"A9 05 8D 20 D0 60"}""");
        string prg = P("mem.prg");
        Assert.That(host.Call("file_create", $$"""{"format":"prg","path":"{{prg}}","start":"$C000","end":"$C005"}""").IsError, Is.False);
        Assert.That(File.ReadAllBytes(prg), Is.EqualTo(new byte[] { 0x00, 0xC0, 0xA9, 0x05, 0x8D, 0x20, 0xD0, 0x60 }));

        string d64 = P("disk.d64");
        var r = host.Call("file_create", $$"""{"format":"d64","path":"{{d64}}","hex":"01 02 03","address":"$2000","name":"data","disk_name":"my disk","files":["{{prg}}"]}""");
        Assert.That(r.IsError, Is.False, r.Text);
        r = host.Call("file_create", $$"""{"format":"d64","path":"{{d64}}","append":true,"input":"{{prg}}","name":"third"}""");
        Assert.That(r.IsError, Is.False, r.Text);
        var disk = D64Image.Load(d64);
        Assert.That(disk.DiskName, Is.EqualTo("MY DISK"));
        var entries = disk.ReadDirectory();
        Assert.That(entries.Select(e => e.Name), Is.EqualTo(new[] { "DATA", "MEM", "THIRD" }));
        Assert.That(disk.ReadFile(entries[0]), Is.EqualTo(new byte[] { 0x00, 0x20, 1, 2, 3 }));
        Assert.That(disk.ReadFile(entries[2]), Is.EqualTo(File.ReadAllBytes(prg)));

        string t64 = P("tape.t64");
        Assert.That(host.Call("file_create", $$"""{"format":"t64","path":"{{t64}}","files":["{{prg}}"]}""").IsError, Is.False);
        Assert.That(T64Image.Load(t64).GetFirstProgram()!.LoadAddress, Is.EqualTo(0xC000));

        string crt = P("cart.crt");
        r = host.Call("file_create", $$"""{"format":"crt","path":"{{crt}}","load":true,"source":"* = $8000\n .word start\n .word start\n .byte $c3,$c2,$cd,$38,$30\nstart: inc $d020\n jmp start\n"}""");
        Assert.That(r.IsError, Is.False, r.Text);
        Assert.That(r.Text, Does.Not.Contain("no 'CBM80'"));
        var cart = Cartridge.Load(crt);
        Assert.That(cart.RomL![4], Is.EqualTo(0xC3));
        Assert.That(host.Session.Machine.PeekMemory(0x8004), Is.EqualTo(0xC3), "the cartridge is plugged in");

        // Wrong address for a cartridge.
        Assert.That(host.Call("file_create", $$"""{"format":"crt","path":"{{crt}}","hex":"00","address":"$C000"}""").IsError, Is.True);
    }

    [Test]
    public void A_program_on_a_created_disk_loads_through_the_1541()
    {
        var roms = RomSet.TryLoadDefault();
        if (roms is null || roms.Drive1541 is null) Assert.Ignore("No C64 ROM images with a 1541 ROM found.");
        using var host = new DevToolsHost(new EmulatorSession(roms!, attachDrive: true));
        host.Call("run", """{"frames":140}""");
        string d64 = P("boot.d64");
        var r = host.Call("file_create", $$"""{"format":"d64","path":"{{d64}}","name":"border","basic_start":true,"load":true,"source":"* = $0810\n lda #$05\n sta $d020\n lda #$a5\n sta $c123\n rts\n"}""");
        Assert.That(r.IsError, Is.False, r.Text);
        host.Call("type_text", """{"text":"LOAD\"BORDER\",8\n"}""");
        host.Call("run", """{"frames":900}""");
        host.Call("type_text", """{"text":"RUN\n"}""");
        host.Call("run", """{"frames":60}""");
        string screen = host.Call("screen_text", "{}").Text;
        Assert.That(screen, Does.Contain("LOADING"), screen);
        Assert.That(host.Session.Machine.Ram[0xC123], Is.EqualTo(0xA5), screen);
        Assert.That(host.Session.Machine.PeekMemory(0xD020) & 0x0F, Is.EqualTo(5));
    }
}
