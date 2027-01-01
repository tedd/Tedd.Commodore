using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Tedd.Commodore.Assembler;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Coprocessor;
using Tedd.Commodore.Emulator.Drive;
using Tedd.Commodore.Emulator.Media;

namespace Tedd.Commodore.DevTools;

public sealed partial class DevToolsHost
{
    private void RegisterMediaTools()
    {
        Add("file_create",
            "Creates a program or media file on the host, for release or for a test as a user would run it: a PRG program file, a D64 disk image (1541), a T64 tape container or a CRT cartridge image. " +
            "The content comes from one of: assembly source ('source' or 'source_path'), a memory range of the machine ('start' and 'end'), bytes ('hex') or an existing file ('input': a .prg keeps its load address, any other file is raw). " +
            "prg: the two byte load address and the data. d64: a formatted disk with the program as the first file; with append=true the file is added to the disk image that exists at 'path'; 'files' adds more files. t64: a tape container with the program. crt: a normal cartridge - 8K at $8000, 16K at $8000-$BFFF, or Ultimax at $E000 (kind=ultimax); the content has no load address and must start at $8000 (the autostart signature 'CBM80' at $8004 and the vectors at $8000/$8002 are your work); with 'hardware' a cartridge with bank switching. " +
            "With basic_start=true a program gets a BASIC line '10 SYS <address>' at $0801 so that RUN starts it (the code must begin at $080E or higher). With load=true the new file is attached to the machine as machine_load does (not started).",
            Schema().Enum("format", "The file format.", new[] { "prg", "d64", "t64", "crt" }, required: true)
                    .String("path", "The file to write, on the computer the tool server runs on.", required: true)
                    .String("source", "Assembly source. '* = $xxxx' sets the address.")
                    .String("source_path", "Assembly source file.")
                    .Address("start", "First address of a memory range of the machine (RAM).")
                    .Address("end", "Last address of the memory range (inclusive).")
                    .String("hex", "The content as hex bytes.")
                    .String("input", "An existing file with the content (.prg with load address; other files raw).")
                    .Address("address", "Load address for hex and raw input, default address for assembly source. Default $0801 ($8000 for crt).")
                    .Bool("basic_start", "Put a BASIC line with SYS in front of the code (prg, d64, t64). Default false.")
                    .Address("sys", "With basic_start: the address for SYS. Default: the first address of the code.")
                    .String("name", "File name on the disk or tape (at most 16 characters), or the cartridge name. Default: from 'path'.")
                    .Bool("append", "d64: add the file to the image that exists at 'path'. Default false: a new disk.")
                    .String("disk_name", "d64: disk name of a new disk. Default: 'name'.")
                    .String("disk_id", "d64: two character disk ID of a new disk. Default '64'.")
                    .StringArray("files", "d64/t64: more program files (.prg paths) to add; the name on the disk is the file name without extension.")
                    .Enum("kind", "crt: default from the size (8k up to 8192 bytes, else 16k).", new[] { "8k", "16k", "ultimax" })
                    .Enum("hardware", "crt: a cartridge with bank switching in 8K banks at $8000. The content is bank 0 (content above 8192 bytes continues in the next banks); each .prg file of 'files' (load address $8000, at most 8192 bytes) is one more bank. magicdesk: write the bank number to $DE00, bit 7 switches the ROM off. ocean: write the bank number to $DE00 (the same bank also shows at $A000). c64gs: a write to $DE00+n selects bank n.", new[] { "normal", "magicdesk", "ocean", "c64gs" })
                    .String("rv_source", "crt: makes a co-processor cartridge (see the coprocessor tool); RISC-V assembly source of its firmware. The C64 content (source, input, ...) is then optional: it is the ROM the C64 sees.")
                    .String("rv_source_path", "crt: RISC-V assembly source file of the co-processor firmware.")
                    .String("rv_input", "crt: co-processor firmware file, a flat binary or an ELF executable (rv32ima).")
                    .Address("rv_address", "crt: load address of the firmware in co-processor RAM (flat binary, source). Default 0.")
                    .Address("rv_entry", "crt: start address of core 0. Default: the label _start, the ELF entry or the load address.")
                    .Number("rv_mhz", "crt: clock of the co-processor in MHz. Default 240.")
                    .Number("rv_ram_mb", "crt: RAM of the co-processor in MiB. Default 64.")
                    .Int("rv_cores", "crt: number of cores. Default 2.")
                    .Bool("rv_autostart", "crt: the processor starts at reset. Default true.")
                    .String("rv_buttons", "crt: the buttons on the board of the co-processor cartridge, at most 8, as \"label:action\" separated by commas; the action is input (the firmware reads it; default), reset (RESET of the C64) or nmi (NMI of the C64). Example: \"Freeze:nmi, Reset:reset, Menu\". The file keeps them; press them with the cartridge tool.")
                    .Bool("load", "Attach the new file to the machine. Default false."),
            FileCreate);
    }

    // The content of the new file: a load address and bytes.
    private PrgFile? ContentFor(ToolArgs args, ushort defaultAddress, StringBuilder log)
    {
        int sources = 0;
        if (args.Has("source") || args.Has("source_path")) sources++;
        if (args.Has("start") || args.Has("end")) sources++;
        if (args.Has("hex")) sources++;
        if (args.Has("input")) sources++;
        if (sources == 0) return null;
        if (sources > 1) throw new ToolException("Give one content source only: source/source_path, start+end, hex or input.");

        ushort address = (ushort)(OptAddress16(args, "address") ?? defaultAddress);
        if (args.Has("source") || args.Has("source_path"))
        {
            string source;
            string sourceName = "<input>";
            if (args.Str("source_path") is { Length: > 0 } sourcePath)
            {
                if (!File.Exists(sourcePath)) throw new ToolException($"File not found: {sourcePath}");
                source = File.ReadAllText(sourcePath);
                sourceName = sourcePath;
            }
            else
            {
                source = args.RequiredStr("source");
            }
            var options = new AssemblerOptions
            {
                Target = IsC128 && !C128!.C64Mode ? TargetMachine.C128 : TargetMachine.C64,
                DefaultOrigin = address,
                SourceName = sourceName,
            };
            if (sourceName != "<input>" && Path.GetDirectoryName(Path.GetFullPath(sourceName)) is { } dir)
                options.IncludePaths.Add(dir);
            AssemblerResult result;
            try
            {
                result = CommodoreAssembler.Assemble(source, options);
            }
            catch (AssemblerException e)
            {
                var err = new StringBuilder("Assembly failed:\n");
                if (e.Diagnostics.Count > 0)
                    foreach (var d in e.Diagnostics) err.Append(d.ToString()).Append('\n');
                else
                    err.Append(e.Message).Append('\n');
                throw new ToolException(err.ToString());
            }
            if (result.Bytes.Length == 0) throw new ToolException("The source produced no bytes.");
            log.Append($"Assembled {Num(result.Bytes.Length)} byte(s) at ${result.Origin:X4}-${result.Origin + result.Bytes.Length - 1:X4}.\n");
            return new PrgFile(result.Origin, result.Bytes);
        }
        if (args.Has("start") || args.Has("end"))
        {
            int start = OptAddress16(args, "start") ?? throw new ToolException("Give 'start' and 'end'.");
            int end = OptAddress16(args, "end") ?? throw new ToolException("Give 'start' and 'end'.");
            if (end < start) throw new ToolException("'end' is below 'start'.");
            var data = new byte[end - start + 1];
            Array.Copy(Machine.Ram, start, data, 0, data.Length);
            return new PrgFile((ushort)start, data);
        }
        if (args.Has("hex"))
        {
            byte[] data = AsmText.ParseHex(args.RequiredStr("hex"));
            if (data.Length == 0) throw new ToolException("'hex' holds no bytes.");
            return new PrgFile(address, data);
        }
        string input = Path.GetFullPath(args.RequiredStr("input"));
        if (!File.Exists(input)) throw new ToolException($"File not found: {input}");
        byte[] raw = File.ReadAllBytes(input);
        if (Path.GetExtension(input).Equals(".prg", StringComparison.OrdinalIgnoreCase))
        {
            if (raw.Length < 3) throw new ToolException($"{input} is too short for a program file.");
            return PrgFile.FromBytes(raw);
        }
        if (raw.Length == 0) throw new ToolException($"{input} is empty.");
        return new PrgFile(address, raw);
    }

    // 10 SYS <address> at $0801, then zero bytes up to the code.
    private static PrgFile WithBasicStart(PrgFile code, int sys)
    {
        string digits = sys.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var stub = new List<byte> { 0, 0, 10, 0, 0x9E };
        foreach (char c in digits) stub.Add((byte)c);
        stub.Add(0);
        int next = 0x0801 + stub.Count;
        stub[0] = (byte)next;
        stub[1] = (byte)(next >> 8);
        stub.Add(0);
        stub.Add(0);
        int codeStart = 0x0801 + stub.Count;
        if (code.LoadAddress < codeStart)
            throw new ToolException($"basic_start: the code begins at ${code.LoadAddress:X4}; the BASIC line needs $0801-${codeStart - 1:X4}. Begin the code at ${codeStart:X4} or higher.");
        var data = new byte[code.LoadAddress - 0x0801 + code.Data.Length];
        stub.CopyTo(data);
        code.Data.CopyTo(data, code.LoadAddress - 0x0801);
        return new PrgFile(0x0801, data);
    }

    private static string DiskFileName(string text)
    {
        string name = text.ToUpperInvariant();
        return name.Length > 16 ? name[..16] : name;
    }

    private ToolResult FileCreate(ToolArgs args)
    {
        string format = args.RequiredStr("format").ToLowerInvariant();
        string path = Path.GetFullPath(args.RequiredStr("path"));
        var sb = new StringBuilder();
        PrgFile? content = ContentFor(args, (ushort)(format == "crt" ? 0x8000 : 0x0801), sb);
        string name = args.Str("name") ?? Path.GetFileNameWithoutExtension(path);
        string[] more = args.Has("files") ? args.Strings("files") : System.Array.Empty<string>();

        if (content is not null && args.Bool("basic_start"))
        {
            if (format == "crt") throw new ToolException("basic_start is not for a cartridge.");
            int sys = OptAddress16(args, "sys") ?? content.LoadAddress;
            content = WithBasicStart(content, sys);
            sb.Append($"BASIC line '10 SYS {sys}' at $0801.\n");
        }

        var programs = new List<(string Name, PrgFile Program)>();
        if (content is not null) programs.Add((DiskFileName(name), content));
        foreach (string file in more)
        {
            string full = Path.GetFullPath(file);
            if (!File.Exists(full)) throw new ToolException($"File not found: {full}");
            programs.Add((DiskFileName(Path.GetFileNameWithoutExtension(full)), PrgFile.FromBytes(File.ReadAllBytes(full))));
        }

        byte[] output;
        switch (format)
        {
            case "prg":
                if (content is null) throw new ToolException("Give the content: source/source_path, start+end, hex or input.");
                if (more.Length > 0) throw new ToolException("'files' is for d64 and t64.");
                output = content.ToBytes();
                sb.Append($"PRG ${content.LoadAddress:X4}-${content.EndAddress - 1:X4}");
                break;

            case "d64":
            {
                D64Image disk;
                if (args.Bool("append"))
                {
                    if (!File.Exists(path)) throw new ToolException($"append: there is no disk image {path}.");
                    disk = D64Image.Load(path);
                }
                else
                {
                    string id = args.Str("disk_id") ?? "64";
                    disk = D64Image.CreateEmpty(DiskFileName(args.Str("disk_name") ?? name), id.Length > 2 ? id[..2] : id);
                }
                try
                {
                    foreach (var (fileName, program) in programs)
                    {
                        var entry = disk.AddFile(fileName, program.ToBytes());
                        sb.Append($"  \"{entry.Name}\" PRG {entry.Blocks} block(s), ${program.LoadAddress:X4}-${program.EndAddress - 1:X4}\n");
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException)
                {
                    throw new ToolException(e.Message);
                }
                output = disk.ToBytes();
                sb.Append($"D64 \"{disk.DiskName}\", {disk.ReadDirectory().Count} file(s), {disk.FreeBlocks} blocks free");
                break;
            }

            case "t64":
                if (programs.Count == 0) throw new ToolException("Give the content: source/source_path, start+end, hex, input or files.");
                output = MediaBuilder.BuildT64(name.ToUpperInvariant(), programs);
                foreach (var (fileName, program) in programs)
                    sb.Append($"  \"{fileName}\" ${program.LoadAddress:X4}-${program.EndAddress - 1:X4}\n");
                sb.Append($"T64 with {programs.Count} program(s)");
                break;

            case "crt" when args.Has("rv_source") || args.Has("rv_source_path") || args.Has("rv_input"):
            {
                if (more.Length > 0) throw new ToolException("'files' is for d64 and t64.");
                var firmware = FirmwareFor(args, "rv_", sb);
                var spec = SpecFor(args, "rv_", firmware);
                string kind = args.Str("kind") ?? (content is null ? "none" : content.Data.Length <= 8192 ? "8k" : "16k");
                if (content is not null)
                {
                    if (kind == "ultimax") throw new ToolException("A co-processor cartridge with an Ultimax ROM is not possible with file_create; the firmware can select Ultimax mode with the line register.");
                    int limit = kind == "16k" ? 16384 : 8192;
                    if (content.Data.Length > limit) throw new ToolException($"The C64 content has {Num(content.Data.Length)} bytes; a {kind} ROM holds {Num(limit)}.");
                    if (content.LoadAddress != 0x8000) throw new ToolException($"The C64 content begins at ${content.LoadAddress:X4}; the ROM is read from $8000. Use '* = $8000' (or address).");
                    spec.C64Rom = new byte[limit];
                    spec.C64Rom.AsSpan().Fill(0xFF);
                    content.Data.CopyTo(spec.C64Rom, 0);
                    spec.Exrom = false;
                    spec.Game = kind != "16k";
                }
                try
                {
                    output = CoprocessorCrt.Build(name, spec, Session.CoprocessorLimits);
                }
                catch (ArgumentException e)
                {
                    throw new ToolException(e.Message);
                }
                sb.Append($"CRT \"{name.ToUpperInvariant()}\", co-processor cartridge (hardware type {CoprocessorCartridge.CrtHardwareType}, for this emulator only): {DescribeSpec(spec)}");
                break;
            }

            case "crt" when (args.Str("hardware") ?? "normal") != "normal":
            {
                if (content is null) throw new ToolException("Give the content: source/source_path, start+end, hex or input.");
                if (args.Has("kind")) throw new ToolException("'kind' is for a normal cartridge.");
                string hardware = args.Str("hardware")!;
                var (type, maxBanks, game) = hardware switch
                {
                    "magicdesk" => (CartridgeHardware.MagicDesk, 128, true),
                    "ocean" => (CartridgeHardware.Ocean, 64, false),
                    "c64gs" => (CartridgeHardware.C64GameSystem, 64, true),
                    _ => throw new ToolException($"Unknown hardware '{hardware}'. Use normal, magicdesk, ocean or c64gs."),
                };
                var chips = new List<CrtChip>();
                foreach (var (fileName, program) in programs)
                {
                    if (program.LoadAddress != 0x8000)
                        throw new ToolException($"\"{fileName}\" begins at ${program.LoadAddress:X4}; each bank is read from $8000. Use '* = $8000' (or address).");
                    if (chips.Count > 0 && program.Data.Length > 8192)
                        throw new ToolException($"\"{fileName}\" has {Num(program.Data.Length)} bytes; a bank holds 8192.");
                    for (int at = 0; at < program.Data.Length; at += 8192)
                    {
                        var bank = new byte[8192];
                        bank.AsSpan().Fill(0xFF);
                        program.Data.AsSpan(at, Math.Min(8192, program.Data.Length - at)).CopyTo(bank);
                        chips.Add(new CrtChip(0x8000, bank, chips.Count));
                    }
                }
                if (chips.Count > maxBanks) throw new ToolException($"{chips.Count} banks; a {hardware} cartridge has at most {maxBanks}.");
                if (type == CartridgeHardware.Ocean && chips.Count > 32) game = true;       // the 512 KiB cartridge
                output = MediaBuilder.BuildCrt(name, chips, exrom: false, game: game, hardwareType: (int)type);
                sb.Append($"CRT \"{name.ToUpperInvariant()}\", {hardware} (hardware type {(int)type}), {chips.Count} bank(s) of 8192 bytes");
                if (!chips[0].Data.AsSpan(4, 5).SequenceEqual(new byte[] { 0xC3, 0xC2, 0xCD, 0x38, 0x30 }))
                    sb.Append(". Note: no 'CBM80' signature at $8004 of bank 0 ($C3 $C2 $CD $38 $30): the KERNAL does not start this cartridge at reset");
                break;
            }

            case "crt":
            {
                if (content is null) throw new ToolException("Give the content: source/source_path, start+end, hex or input.");
                if (more.Length > 0) throw new ToolException("'files' is for d64 and t64, and for a crt with 'hardware'.");
                string kind = args.Str("kind") ?? (content.Data.Length <= 8192 ? "8k" : "16k");
                bool ultimax = kind == "ultimax";
                int limit = kind == "16k" ? 16384 : 8192;
                if (content.Data.Length > limit)
                    throw new ToolException($"The content has {Num(content.Data.Length)} bytes; a {kind} cartridge holds {Num(limit)}.");
                int expected = ultimax ? 0x10000 - content.Data.Length : 0x8000;
                if (ultimax && content.Data.Length < 8192 && content.LoadAddress == 0xE000)
                    throw new ToolException("An Ultimax image that begins at $E000 must have 8192 bytes (the vectors are at $FFFA-$FFFF).");
                if (content.LoadAddress != expected)
                    throw new ToolException($"The content begins at ${content.LoadAddress:X4}; this cartridge is read from ${expected:X4}. Use '* = ${expected:X4}' (or address).");
                try
                {
                    if (kind == "16k")
                    {
                        var image = new byte[16384];
                        image.AsSpan().Fill(0xFF);
                        content.Data.CopyTo(image, 0);
                        output = MediaBuilder.BuildCrt(name, new[] { new CrtChip(0x8000, image) }, exrom: false, game: false);
                    }
                    else
                    {
                        output = MediaBuilder.BuildNormalCrt(name, content.Data, ultimax);
                    }
                }
                catch (ArgumentException e)
                {
                    throw new ToolException(e.Message);
                }
                sb.Append($"CRT \"{name.ToUpperInvariant()}\", {kind}, {Num(content.Data.Length)} byte(s) of ROM");
                if (!ultimax && (content.Data.Length < 9 || !content.Data.AsSpan(4, 5).SequenceEqual(new byte[] { 0xC3, 0xC2, 0xCD, 0x38, 0x30 })))
                    sb.Append(". Note: no 'CBM80' signature at $8004 ($C3 $C2 $CD $38 $30): the KERNAL does not start this cartridge at reset");
                break;
            }

            default:
                throw new ToolException($"Unknown format '{format}'. Use prg, d64, t64 or crt.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, output);
        sb.Append($".\nWritten to {path} ({Num(output.Length)} bytes).\n");

        if (args.Bool("load"))
        {
            Session.AttachAuto(output, Path.GetFileName(path), false);
            Cpu.InvalidateCode();
            Debugger.NotifyReset();
            sb.Append("Attached to the machine: ").Append(Session.MediaDescription).Append('\n');
        }
        return ToolResult.FromText(sb.ToString());
    }
}
