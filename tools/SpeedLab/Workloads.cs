using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tedd.Commodore.Emulator.C128;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Drive;
using Tedd.Commodore.Emulator.Machines;
using Tedd.Commodore.Emulator.Tools;
using Tedd.Commodore.Emulator.Video;

namespace Tedd.Commodore.SpeedLab;

/// <summary>A machine that is ready to run and the input that drives it, one call per frame.</summary>
internal sealed class Workload
{
    public required string Id { get; init; }
    /// <summary>Makes a machine and brings it to the start of the workload; null when files (ROMs, disk) are missing.</summary>
    public required Func<CommodoreMachine?> Create { get; init; }
    /// <summary>Input before each frame (keys, joystick); must be a function of the frame number only.</summary>
    public Action<CommodoreMachine, int>? BeforeFrame { get; init; }
    /// <summary>Frames that run before a measurement.</summary>
    public int WarmupFrames { get; init; } = 100;
    /// <summary>Frames of the bit-exactness check.</summary>
    public int HashFrames { get; init; } = 600;
    /// <summary>null when the state of the machine is correct, else the error.</summary>
    public Func<CommodoreMachine, string?>? Check { get; init; }
}

internal static class Workloads
{
    // ROM and disk images are not in the repository: a folder "media" above the executable file, or the usual ROM folders.
    private static readonly string? RomDirectory = FindUp("media") ?? RomSet.Locate();
    private static readonly string? SampleDirectory = RomDirectory;

    private static string? FindUp(string relative)
    {
        for (var dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var path = Path.Combine(dir, relative);
            if (Directory.Exists(path) || File.Exists(path)) return path;
        }
        return null;
    }

    public static RomSet EmptyRoms()
    {
        var kernal = new byte[RomSet.KernalSize];
        kernal[0x1FFD] = 0xE0;                                   // reset vector $E000: JMP $E000
        kernal[0] = 0x4C;
        kernal[2] = 0xE0;
        return new RomSet(new byte[RomSet.BasicSize], kernal, new byte[RomSet.CharSize], null, "", "empty");
    }

    public static AssemblyResult Assemble(string resource)
    {
        using var stream = typeof(Workloads).Assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return Assembler.Assemble(reader.ReadToEnd());
    }

    /// <summary>A C64 with empty ROMs that runs a program of the harness from its first instruction.</summary>
    private static C64 RomFree(AssemblyResult program, Action<C64>? setup = null)
    {
        var c64 = new C64(EmptyRoms());
        setup?.Invoke(c64);
        for (int i = 0; i < 100; i++) c64.Clock();
        while (!c64.Cpu.AtInstructionBoundary) c64.Clock();
        program.CopyTo(c64.Memory.Ram);
        c64.Cpu.PC = program.Labels["start"];
        return c64;
    }

    private static Workload SpeedTest(string id, byte mode, Action<C64>? setup = null, int hashFrames = 600) => new()
    {
        Id = id,
        HashFrames = hashFrames,
        Create = () =>
        {
            var program = Assemble("speedtest.asm");
            var c64 = RomFree(program, setup);
            c64.Memory.Ram[program.Labels["mode"]] = mode;
            return c64;
        },
        Check = m =>
        {
            var program = Assemble("speedtest.asm");
            if (m.Ram[program.Labels["errors"]] != 0) return "The in-machine check found a wrong result";
            return m.Cpu.Jammed ? "CPU jammed" : null;
        }
    };

    private static Workload Chaos(int seed, byte mask, Action<C64>? setup = null) => new()
    {
        Id = $"chaos-{mask:x2}-{seed}" + (setup is null ? "" : "-ntsc"),
        HashFrames = 400,
        Create = () =>
        {
            var program = Assemble("chaos.asm");
            var c64 = RomFree(program, setup);
            c64.Memory.Ram[program.Labels["seedlo"]] = (byte)(seed * 77 + 13);
            c64.Memory.Ram[program.Labels["seedhi"]] = (byte)(seed * 151 + 5);
            c64.Memory.Ram[program.Labels["regmsk"]] = mask;
            return c64;
        }
    };

    /// <summary>Random bytes as code: all opcodes, all addressing modes, writes everywhere. A jammed CPU starts again.</summary>
    private static Workload RandomCode(int seed) => new()
    {
        Id = $"randomcode-{seed}",
        HashFrames = 400,
        Create = () =>
        {
            var c64 = RomFree(Assemble("chaos.asm"));
            Refill(c64, seed);
            return c64;
        },
        BeforeFrame = (m, frame) =>
        {
            var c64 = (C64)m;
            if (frame % 4 == 3 || c64.Cpu.Jammed)
                Refill(c64, seed * 1000 + frame);
        }
    };

    private static void Refill(C64 c64, int seed)
    {
        var random = new Random(seed);
        while (!c64.Cpu.AtInstructionBoundary && !c64.Cpu.Jammed) c64.Clock();
        if (c64.Cpu.Jammed) c64.Reset();
        for (int i = 0; i < 16; i++) c64.Clock();
        while (!c64.Cpu.AtInstructionBoundary) c64.Clock();
        random.NextBytes(c64.Memory.Ram.AsSpan(2));
        // A jam ends the activity: replace the 12 JAM opcodes with common instructions.
        for (int i = 2; i < 65536; i++)
        {
            byte b = c64.Memory.Ram[i];
            if ((b & 0x1F) == 0x12 || b is 0x02 or 0x22 or 0x42 or 0x62)
                c64.Memory.Ram[i] = (byte)(b ^ 0x07);
        }
        c64.Cpu.PC = (ushort)random.Next(0x0200, 0x8000);
    }

    /// <summary>
    /// Random instructions with addresses that are mostly I/O registers and the memory that the VIC reads, and with
    /// short loops, which the CPU compiles: for the order of the accesses in a frame.
    /// </summary>
    private static Workload IoCode(int seed, Action<C64>? setup = null, string suffix = "-ntsc") => new()
    {
        Id = $"iocode-{seed}" + (setup is null ? "" : suffix),
        HashFrames = 300,
        Create = () =>
        {
            var c64 = RomFree(Assemble("chaos.asm"), setup);
            FillIoCode(c64, seed);
            return c64;
        },
        BeforeFrame = (m, frame) =>
        {
            if (frame % 3 == 2 || m.Cpu.Jammed) FillIoCode((C64)m, seed * 1000 + frame);
        }
    };

    private static void FillIoCode(C64 c64, int seed)
    {
        ReadOnlySpan<byte> highBytes = [0xD0, 0xD0, 0xD0, 0xD0, 0xD1, 0xD4, 0xD8, 0xDC, 0xDC, 0xDD, 0xDD, 0xDE, 0x00, 0x01, 0x04, 0x07, 0x10, 0x20, 0x2F, 0x38, 0x3F, 0x48, 0x60, 0xA0, 0xC0, 0xE0];
        ReadOnlySpan<byte> lowBytes = [0x11, 0x12, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x0D, 0x0E, 0x0F, 0x20, 0x21, 0x1B, 0xFF, 0xF8];
        var random = new Random(seed);
        while (!c64.Cpu.AtInstructionBoundary && !c64.Cpu.Jammed) c64.Clock();
        if (c64.Cpu.Jammed) c64.Reset();
        for (int i = 0; i < 16; i++) c64.Clock();
        while (!c64.Cpu.AtInstructionBoundary) c64.Clock();
        c64.Memory.Write(0, 0x2F);
        c64.Memory.Write(1, (byte)(random.Next(4) == 0 ? random.Next(8) : 0x35));
        var ram = c64.Memory.Ram;
        random.NextBytes(ram.AsSpan(2));
        int loops = random.Next(3);
        for (int i = 0x200; i < 0xFFF0;)
        {
            int op = random.Next(256);
            if ((op & 0x1F) == 0x12 || op is 0x02 or 0x22 or 0x42 or 0x62) continue;
            if (op is 0x00 or 0x40 or 0x60 or 0x6C && random.Next(8) != 0) continue;
            if (random.Next(40) < loops)
            {
                // LDX #n, loop: two instructions, DEX, BNE loop
                ReadOnlySpan<byte> body = [0xA2, (byte)random.Next(1, 90), 0xBD, 0x00, (byte)random.Next(0x20, 0x60), (byte)(random.Next(2) == 0 ? 0x9D : 0x5D), (byte)random.Next(256), (byte)random.Next(0x20, 0x40), 0xCA, 0xD0, 0xF7];
                body.CopyTo(ram.AsSpan(i));
                i += body.Length;
                continue;
            }
            bool three = (op & 0x0C) == 0x0C || (op & 0x1F) is 0x19 or 0x1B || op == 0x20;
            ram[i++] = (byte)op;
            if (!three) continue;                                // a random operand or the next opcode
            if (op is 0x20 or 0x4C)
            {
                ram[i++] = (byte)random.Next(256);
                ram[i++] = (byte)random.Next(2, 0xCF);
                continue;
            }
            ram[i++] = lowBytes[random.Next(lowBytes.Length)];
            ram[i++] = highBytes[random.Next(highBytes.Length)];
        }
        for (int i = 0xFFFA; i < 0x10000; i += 2) { ram[i] = (byte)random.Next(256); ram[i + 1] = (byte)random.Next(2, 0xCF); }
        c64.Cpu.PC = (ushort)random.Next(0x0200, 0x8000);
    }

    /// <summary>
    /// The same for the drive: random code in its RAM and ROM with the VIAs as the favourite addresses, a disk with
    /// random bits, and a C64 that works on the serial bus.
    /// </summary>
    private static Workload DriveCode(int seed) => new()
    {
        Id = $"drivecode-{seed}",
        HashFrames = 300,
        Create = () =>
        {
            var empty = EmptyRoms();
            var c64 = new C64(new RomSet(empty.Basic, empty.Kernal, empty.Char, new byte[16384], "", "drive"));
            c64.AttachDrive();
            var random = new Random(seed);
            var disk = new GcrDisk();
            for (int track = 0; track < GcrDisk.HalfTrackCount; track++)
            {
                var bits = disk[track];
                random.NextBytes(bits.Data);
                for (int i = random.Next(200); i < bits.Data.Length - 5; i += random.Next(20, 400)) bits.Data.AsSpan(i, random.Next(1, 5)).Fill(0xFF);
            }
            c64.Drive!.InsertDisk(disk, writeProtected: seed % 4 == 0);
            for (int i = 0; i < 100; i++) c64.Clock();
            FillIoCode(c64, seed);
            FillDriveCode(c64.Drive, seed);
            return c64;
        },
        BeforeFrame = (m, frame) =>
        {
            if (frame % 5 == 4 || m.Cpu.Jammed) FillIoCode((C64)m, seed * 1000 + frame);
            if (frame % 3 == 2 || m.Drive!.Cpu.Jammed) FillDriveCode(m.Drive!, seed * 1000 + frame);
        }
    };

    private static void FillDriveCode(Drive1541 drive, int seed)
    {
        var random = new Random(seed);
        while (!drive.Cpu.AtInstructionBoundary && !drive.Cpu.Jammed) drive.Cpu.Clock();
        var ram = drive.Memory.Ram;
        var rom = drive.Memory.Rom;
        random.NextBytes(ram);
        Fill(ram, 0x200);
        Fill(rom, 0);
        for (int i = 0x3FFA; i < 0x4000; i += 2) { rom[i] = (byte)random.Next(256); rom[i + 1] = (byte)random.Next(0xC0, 0xFF); }
        if (drive.Cpu.Jammed || random.Next(3) == 0) drive.Reset();
        else drive.Cpu.PC = (ushort)(random.Next(2) == 0 ? random.Next(0x200, 0x700) : random.Next(0xC000, 0xF000));

        void Fill(byte[] memory, int start)
        {
            ReadOnlySpan<byte> highBytes = [0x18, 0x18, 0x18, 0x1C, 0x1C, 0x1C, 0x1C, 0x1F, 0x3C, 0x78, 0x00, 0x01, 0x03, 0x05, 0x07, 0x07, 0x17, 0x1B, 0x10, 0x24, 0x47, 0xC0, 0xFF];
            for (int i = start; i < memory.Length - 24;)
            {
                int op = random.Next(256);
                if ((op & 0x1F) == 0x12 || op is 0x02 or 0x22 or 0x42 or 0x62) continue;
                if (op is 0x00 or 0x40 or 0x60 or 0x6C && random.Next(8) != 0) continue;
                int kind = random.Next(60);
                ReadOnlySpan<byte> body = kind switch
                {
                    0 => [0xA2, (byte)random.Next(1, 90), 0xBD, 0x00, (byte)random.Next(2, 8), 0x9D, (byte)random.Next(256), (byte)random.Next(3, 7), 0xCA, 0xD0, 0xF7],
                    1 => [0x50, 0xFE, 0xB8, 0xAD, 0x01, 0x1C],                       // BVC *, CLV, LDA $1C01
                    2 => [0xA9, 0xEE, 0x8D, 0x0C, 0x1C, 0xA9, 0x6F, 0x8D, 0x02, 0x1C, 0xA9, (byte)(0x04 | random.Next(4) << 5), 0x8D, 0x00, 0x1C], // motor on, SOE
                    3 => [0xA9, (byte)random.Next(256), 0x8D, 0x0B, (byte)(random.Next(2) == 0 ? 0x18 : 0x1C)],   // ACR
                    4 => [0xA9, (byte)(0x80 | random.Next(128)), 0x8D, 0x0E, (byte)(random.Next(2) == 0 ? 0x18 : 0x1C)],   // IER
                    5 => [0xA9, (byte)random.Next(256), 0x8D, 0x0B, 0x1C, 0x8D, 0x05, 0x1C, 0x58],
                    6 => [0xA9, 0x00, 0x8D, 0x0B, 0x1C, 0x8D, 0x0B, 0x18],           // only the timers run
                    7 => [0xA0, (byte)random.Next(1, 60), 0x88, 0xD0, 0xFD],
                    // CA2 in the handshake mode: LDA $1C01 ends the connection of byte ready to V, byte ready opens it
                    8 => [0xA9, (byte)(0x08 | random.Next(2)), 0x8D, 0x0C, 0x1C, 0xB8, 0xAD, 0x01, 0x1C, 0xA0, (byte)random.Next(1, 40), 0x08, 0x68, 0x85, 0x40, 0x88, 0xD0, 0xF9],
                    // A loop that changes its LDA # through a mirror of the RAM
                    9 when start != 0 => [0xA2, (byte)random.Next(20, 90), 0xA9, 0x00, 0x8D, (byte)random.Next(256), 0x03, 0xEE, (byte)(i + 3), (byte)(0x20 + (i + 3 >> 8)), 0xCA, 0xD0, 0xF5],
                    _ => default
                };
                if (body.Length > 0)
                {
                    body.CopyTo(memory.AsSpan(i));
                    i += body.Length;
                    continue;
                }
                bool three = (op & 0x0C) == 0x0C || (op & 0x1F) is 0x19 or 0x1B || op == 0x20;
                memory[i++] = (byte)op;
                if (!three) continue;
                memory[i++] = (byte)random.Next(op is 0x20 or 0x4C ? 256 : 20);
                memory[i++] = op is 0x20 or 0x4C ? (byte)(random.Next(2) == 0 ? random.Next(2, 7) : random.Next(0xC0, 0xFF)) : highBytes[random.Next(highBytes.Length)];
            }
        }
    }

    private static C64? WithRoms(bool drive, string? disk = null)
    {
        if (RomDirectory is null || !Directory.Exists(RomDirectory)) return null;
        var roms = RomSet.Load(RomDirectory);
        var c64 = new C64(roms);
        if (drive)
        {
            if (roms.Drive1541 is null) return null;
            c64.AttachDrive();
            if (disk is not null)
            {
                var path = Path.Combine(SampleDirectory!, disk);
                if (!File.Exists(path)) return null;
                c64.Drive!.InsertDisk(GcrDisk.FromD64(D64Image.Load(path)));
            }
        }
        return c64;
    }

    /// <summary>Boots the ROMs, types the text and continues.</summary>
    private static Workload Rom(string id, string? typed, string? disk, bool drive = true, int warmup = 400, int hashFrames = 1200,
        Action<CommodoreMachine, int>? input = null) => new()
    {
        Id = id,
        WarmupFrames = warmup,
        HashFrames = hashFrames,
        Create = () => WithRoms(drive, disk),
        BeforeFrame = (m, frame) =>
        {
            if (frame == 150 && typed is not null) m.TypeText(typed);
            input?.Invoke(m, frame);
        }
    };

    private static Workload Prg(string id, string path, Action<CommodoreMachine, int> input) => new()
    {
        Id = id,
        WarmupFrames = 300,
        HashFrames = 1200,
        Create = () =>
        {
            if (!File.Exists(path)) return null;
            var data = File.ReadAllBytes(path);
            var c64 = new C64(EmptyRoms());
            for (int i = 0; i < 100; i++) c64.Clock();
            while (!c64.Cpu.AtInstructionBoundary) c64.Clock();
            int load = data[0] | data[1] << 8;
            data.AsSpan(2).CopyTo(c64.Memory.Ram.AsSpan(load));
            int sys = 0;                                          // BASIC line "SYS n"
            for (int i = load + 5; c64.Memory.Ram[i] is >= 0x30 and <= 0x39; i++) sys = sys * 10 + c64.Memory.Ram[i] - 0x30;
            c64.Cpu.PC = (ushort)sys;
            return c64;
        },
        BeforeFrame = input
    };

    private static void Joystick(CommodoreMachine m, int frame)
    {
        int step = frame / 25;
        var j = m.Joystick2;
        j.Up = step % 5 is 1 or 2 or 3;
        j.Left = step % 7 == 2;
        j.Right = step % 7 == 5;
        j.Fire = step % 6 == 4;
        m.Keyboard.Set(C64Key.Space, step % 23 == 9);
    }

    private static void StartGame(CommodoreMachine m, int frame)
    {
        if (frame < 1200) return;
        Joystick(m, frame);
        m.Keyboard.Set(C64Key.H, frame % 160 is > 40 and < 50);
        m.Keyboard.Set(C64Key.Return, frame % 160 is > 90 and < 100);
    }

    private static string KernalCity() =>
        FindUp(Path.Combine("samples", "KernalCity", "build", "kernalcity.prg")) ?? Path.Combine(SampleDirectory ?? "", "kernalcity.prg");

    private static Workload C128(string id, bool column80, string? typed) => new()
    {
        Id = id,
        WarmupFrames = 300,
        HashFrames = 500,
        Create = () =>
        {
            if (RomDirectory is null || !C128RomSet.HasRoms(RomDirectory)) return null;
            var c128 = new C128(C128RomSet.Load(RomDirectory));
            c128.Display40Columns = !column80;
            c128.Reset(hard: true);
            return c128;
        },
        BeforeFrame = (m, frame) => { if (frame == 200 && typed is not null) m.TypeText(typed); }
    };

    private static byte[] Rom128(int size, int seed, ushort start)
    {
        var rom = new byte[size];
        var random = new Random(seed);
        random.NextBytes(rom);
        for (int i = 0; i < size - 24;) i += Code128(rom, i, random, start + i, z80: false);
        return rom;
    }

    /// <summary>
    /// Random code for both CPUs of a C128: the MMU, the 2 MHz mode, the 80 column chip, the change to the other CPU.
    /// </summary>
    private static Workload IoCode128(int seed, double mhz = 0) => new()
    {
        Id = $"iocode128-{seed}" + (mhz == 0 ? "" : FormattableString.Invariant($"-{mhz}mhz")),
        HashFrames = 300,
        Create = () =>
        {
            var kernal = Rom128(C128RomSet.KernalSize, 3, 0xC000);
            ReadOnlySpan<byte> bios = [0x01, 0x05, 0xD5, 0x3E, 0xB1, 0xED, 0x79, 0x18, 0xFE];   // the 8502 runs
            bios.CopyTo(kernal.AsSpan(C128RomSet.Z80BiosOffset));
            for (int i = 0x3FFA; i < 0x4000; i += 2) { kernal[i] = (byte)(i * 37); kernal[i + 1] = 0x21; }
            var c128 = new C128(new C128RomSet(Rom128(C128RomSet.BasicHalfSize, 1, 0x4000), Rom128(C128RomSet.BasicHalfSize, 2, 0x8000), kernal,
                Rom128(C128RomSet.CharSize, 4, 0xD000), Rom128(RomSet.BasicSize, 5, 0xA000), Rom128(RomSet.KernalSize, 6, 0xE000), null, "", "random"));
            if (mhz != 0)
            {
                c128.ClockScalingMode = ClockScalingMode.CpuOnly;
                c128.UseCustomFrequency = true;
                c128.CustomFrequencyMhz = mhz;
            }
            for (int i = 0; i < 200; i++) c128.Clock();
            FillCode128(c128, seed);
            return c128;
        },
        BeforeFrame = (m, frame) =>
        {
            if (frame % 3 == 2 || m.Cpu.Jammed) FillCode128((C128)m, seed * 1000 + frame);
        }
    };

    private static void FillCode128(C128 c, int seed)
    {
        var random = new Random(seed);
        if (c.Cpu.Jammed || c.C64Mode && random.Next(4) == 0) c.Reset();
        // In the 2 MHz mode a loop can have all its instruction boundaries in the middle of a system cycle.
        for (int i = 0; i < 200 || !c.AtInstructionBoundary && i < 2000; i++)
        {
            if (c.Cpu.Jammed) c.Reset();
            c.Clock();
        }
        random.NextBytes(c.Ram);
        for (int bank = 0; bank < 0x20000; bank += 0x10000)
        {
            for (int i = bank + 0x200; i < bank + 0xFFF0;)
                i += Code128(c.Ram, i, random, i & 0xFFFF, (i & 0xFFFF) is >= 0x8000 and < 0xD000);
            for (int i = bank + 0xFFFA; i < bank + 0x10000; i += 2) { c.Ram[i] = (byte)random.Next(256); c.Ram[i + 1] = (byte)random.Next(2, 0x80); }
        }
        if (!c.C64Mode)
        {
            c.Mmu.Write(Mmu8722.RegCr, (byte)(random.Next(2) == 0 ? 0x3E : random.Next(256)));
            c.Mmu.Write(Mmu8722.RegRcr, (byte)random.Next(256));
            c.Mmu.Write(Mmu8722.RegP0L, 0);
            c.Mmu.Write(Mmu8722.RegP1L, 1);
            for (int i = 1; i < 5; i++) c.Mmu.Write(i, (byte)(random.Next(3) == 0 ? random.Next(256) : 0x3E | random.Next(2) << 6));
            c.Mmu.Write(Mmu8722.RegMcr, (byte)(random.Next(3) == 0 ? 0xB0 : random.Next(20) == 0 ? 0xF1 : 0xB1));
        }
        c.Vic.Write(0x30, (byte)(random.Next(3) == 0 ? 1 : 0));
        c.Memory.Write(0, 0x2F);
        c.Memory.Write(1, (byte)(random.Next(4) == 0 ? random.Next(8) : 0x35));
        c.Cpu.PC = (ushort)random.Next(0x0200, 0x8000);
        c.Z80.PC = (ushort)random.Next(0x8000, 0xC000);
        c.Z80.SP = (ushort)random.Next(0x0300, 0xFF00);
        c.Z80.Halted = false;
    }

    /// <summary>Writes one piece of random code at <paramref name="i"/> and returns its length (at most 20).</summary>
    private static int Code128(byte[] memory, int i, Random random, int address, bool z80)
    {
        ReadOnlySpan<byte> highBytes = [0xD0, 0xD0, 0xD0, 0xD0, 0xD1, 0xD4, 0xD5, 0xD5, 0xD6, 0xD6, 0xD7, 0xD8, 0xDC, 0xDC, 0xDD, 0xDD, 0xDE, 0xFF, 0xFF, 0x00, 0x01, 0x04, 0x07, 0x10, 0x20, 0x2F, 0x38, 0x3F, 0x48, 0x60, 0xA0, 0xC0, 0xE0];
        ReadOnlySpan<byte> lowBytes = [0x11, 0x12, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F, 0x00, 0x01, 0x02, 0x03, 0x04, 0x06, 0x0D, 0x0E, 0x0F, 0x20, 0x21, 0x2F, 0x30, 0x1B, 0xFF, 0xF8];
        byte high = highBytes[random.Next(highBytes.Length)], low = lowBytes[random.Next(lowBytes.Length)], any = (byte)random.Next(256);
        if (high == 0xD5) low = (byte)random.Next(5);
        byte[]? body;
        if (z80)
        {
            body = random.Next(24) switch
            {
                0 or 1 or 2 => [0x01, low, high, 0xED, 0x79],                     // LD BC,nn; OUT (C),A
                3 or 4 or 5 => [0x01, low, high, 0xED, 0x78],                     // LD BC,nn; IN A,(C)
                6 => [0x32, low, high],                                           // LD (nn),A
                7 => [0x3A, low, high],                                           // LD A,(nn)
                8 => [0x3E, any],
                9 => [0x21, any, (byte)random.Next(4, 0xFF)],                     // LD HL,nn
                10 => [0x06, (byte)random.Next(1, 60), 0x10, 0xFE],               // LD B,n; DJNZ *
                11 => [0x21, any, 0x30, 0x11, low, 0x20, 0x01, (byte)random.Next(1, 200), 0x00, 0xED, 0xB0],   // LDIR
                12 => [0xFB, 0xED, 0x56],                                         // EI; IM 1
                13 when random.Next(6) == 0 => [0xFB, 0x76],                      // EI; HALT
                14 when random.Next(2) == 0 => [0x01, 0x05, 0xD5, 0x3E, 0xB1, 0xED, 0x79],   // the 8502 runs
                15 => [0x01, 0x00, 0xD5, 0x3E, (byte)random.Next(256), 0xED, 0x79],
                16 => [0x01, 0x00, 0xD6, 0x3E, (byte)random.Next(40), 0xED, 0x79, 0x0C, 0x3E, any, 0xED, 0x79],
                17 => [0x01, 0x30, 0xD0, 0x3E, (byte)random.Next(2), 0xED, 0x79],
                _ => default
            };
            body ??= [any == 0x76 ? (byte)0 : any];
        }
        else
        {
            int op = any;
            body = random.Next(110) switch
            {
                0 => [0xA9, (byte)random.Next(2), 0x8D, 0x30, 0xD0],                          // 2 MHz on or off
                1 => [0xA9, 0xB0, 0x8D, 0x05, 0xD5],                                          // the Z80 runs
                2 or 3 => [0xA9, (byte)(random.Next(3) == 0 ? random.Next(256) : 0x3E | random.Next(2) << 6), 0x8D, 0x00, 0xFF],
                4 => [0x8D, (byte)random.Next(1, 5), 0xFF],
                5 => [0xA9, (byte)random.Next(256), 0x8D, 0x06, 0xD5],                        // common RAM, bank of the VIC
                6 => [0xA9, (byte)random.Next(2), 0x8D, 0x08, 0xD5, 0xA9, (byte)random.Next(256), 0x8D, 0x07, 0xD5],
                7 => [0xA9, (byte)random.Next(2), 0x8D, 0x0A, 0xD5, 0xA9, (byte)random.Next(256), 0x8D, 0x09, 0xD5],
                8 or 9 => [0xA9, (byte)random.Next(40), 0x8D, 0x00, 0xD6, 0xA9, (byte)random.Next(256), 0x8D, 0x01, 0xD6, 0xAD, 0x00, 0xD6],
                10 => [0xA9, 0x3E, 0x8D, 0x00, 0xFF],
                11 or 12 => [0xA2, (byte)random.Next(1, 90), 0xBD, 0x00, (byte)random.Next(0x20, 0x60), (byte)(random.Next(2) == 0 ? 0x9D : 0x5D), low, (byte)random.Next(0x20, 0x40), 0xCA, 0xD0, 0xF7],
                13 => [0xA9, (byte)random.Next(8), 0x85, 0x01],
                14 when random.Next(8) == 0 => [0xA9, 0xF1, 0x8D, 0x05, 0xD5],                // C64 mode
                15 => [0xA9, (byte)(0x80 | random.Next(32)), 0x8D, 0x0D, 0xDC, 0x58],
                _ => default
            };
            if (body is null)
            {
                if ((op & 0x1F) == 0x12 || op is 0x02 or 0x22 or 0x42 or 0x62 || op is 0x00 or 0x40 or 0x60 or 0x6C && random.Next(8) != 0) op = 0xEA;
                bool three = (op & 0x0C) == 0x0C || (op & 0x1F) is 0x19 or 0x1B || op == 0x20;
                if (!three) body = [(byte)op];
                else if (op is 0x20 or 0x4C) body = [(byte)op, (byte)random.Next(256), (byte)random.Next(2, 0x80)];
                else body = [(byte)op, low, high];
            }
        }
        body.CopyTo(memory.AsSpan(i));
        return body.Length;
    }

    private static void Ntsc(C64 c) => c.VideoStandard = VideoStandard.Ntsc;

    private static void Fast(C64 c)
    {
        c.ClockScalingMode = ClockScalingMode.CpuOnly;
        c.UseCustomFrequency = true;
        c.CustomFrequencyMhz = 100;
    }

    private static readonly double[] TurboMhz = [100, 20, 4, 1000, 33.3, 16, 2, 0.5];

    /// <summary>I/O code on a CPU with a clock of its own.</summary>
    private static Workload IoTurbo(int seed)
    {
        double mhz = TurboMhz[seed % TurboMhz.Length];
        return IoCode(seed, c =>
        {
            c.ClockScalingMode = ClockScalingMode.CpuOnly;
            c.UseCustomFrequency = true;
            c.CustomFrequencyMhz = mhz;
        }, FormattableString.Invariant($"-{mhz}mhz"));
    }

    /// <summary>The workloads of the measurements.</summary>
    public static readonly Workload[] Bench =
    [
        SpeedTest("text", 1),
        SpeedTest("game", 2),
        SpeedTest("compute", 3),
        SpeedTest("bitmap", 4),
        Prg("kernalcity", KernalCity(), Joystick),
        Rom("ready", null, null),
        Rom("diskload", "LOAD\"$\",8\n", "Batman - The Movie (Europe).D64", warmup: 230, hashFrames: 900),
        SpeedTest("game-100mhz", 2, Fast, 200),
        C128("c128-40", false, "10 PRINT I;:I=I+1:GOTO 10\nRUN\n"),
    ];

    /// <summary>More workloads for the bit-exactness check.</summary>
    public static readonly Workload[] Exact =
    [
        SpeedTest("all-phases", 0, null, 1500),
        SpeedTest("game-ntsc", 2, Ntsc),
        SpeedTest("bitmap-ntsc", 4, Ntsc),
        Rom("batman", "LOAD\"*\",8,1\nRUN\n", "Batman - The Movie (Europe).D64", hashFrames: 4000, input: StartGame),
        Rom("frogger93", "LOAD\"*\",8,1\nRUN\n", "Frogger '93 (Europe).D64", hashFrames: 4000, input: StartGame),
        Rom("basic", "10 FOR I=1 TO 500:PRINT SIN(I);:POKE 53280,I AND 15:NEXT\n20 GOTO 10\nRUN\n", null, drive: false, hashFrames: 700),
        C128("c128-80", true, "10 PRINT I;:I=I+1:GOTO 10\nRUN\n"),
        .. Enumerable.Range(1, 6).Select(i => Chaos(i, 0x3F)),
        .. Enumerable.Range(1, 3).Select(i => Chaos(i, 0x01)),
        .. Enumerable.Range(1, 3).Select(i => Chaos(i, 0x31)),
        .. Enumerable.Range(1, 2).Select(i => Chaos(i, 0x02)),
        .. Enumerable.Range(1, 4).Select(i => Chaos(i, 0x2C)),
        .. Enumerable.Range(1, 2).Select(i => Chaos(i, 0x3F, Ntsc)),
        .. Enumerable.Range(1, 8).Select(RandomCode),
        .. Enumerable.Range(1, 24).Select(i => IoCode(i)),
        .. Enumerable.Range(25, 4).Select(i => IoCode(i, Ntsc)),
        .. Enumerable.Range(1, 16).Select(DriveCode),
        .. Enumerable.Range(40, 24).Select(IoTurbo),
        .. Enumerable.Range(1, 24).Select(i => IoCode128(i)),
        .. Enumerable.Range(25, 12).Select(i => IoCode128(i, Math.Min(TurboMhz[i % TurboMhz.Length], 200))),
    ];

    public static IEnumerable<Workload> All => Bench.Concat(Exact);
}
