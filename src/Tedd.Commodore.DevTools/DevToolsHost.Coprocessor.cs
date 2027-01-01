using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Coprocessor;

namespace Tedd.Commodore.DevTools;

public sealed partial class DevToolsHost
{
    private IReadOnlyDictionary<string, long> _rvSymbols = new Dictionary<string, long>();

    private void RegisterCoprocessorTools()
    {
        Add("coprocessor",
            "The cartridge co-processor: a RISC-V microcontroller (RV32IMA, machine mode) on a cartridge, by default 240 MHz, 64 MiB of RAM and 2 cores (the class of an ESP32 module). It runs locked to the C64 clock, thus every run gives the same cycle counts. " +
            "The C64 talks to it through registers at $DE00-$DE3F (16 bytes to the processor, 16 bytes from it, signals with IRQ/NMI, a data port into its RAM), a 256 byte RAM window at $DF00 and the ROML/ROMH windows; the processor has its registers at 0xF0000000. Read docs/COPROCESSOR.md (or the 'map' action) for the two register maps. " +
            "Actions: 'attach' plugs in a co-processor with a program from RISC-V assembly ('source'/'source_path'), a flat binary or an ELF file ('input') or 'hex' - without a ROM for the C64 (for a cartridge with C64 ROM use file_create with format crt and the rv_ arguments, and load=true); 'detach'; 'status' (default) shows the cores with their registers, the signals and the console text; " +
            "'mem_read' / 'mem_write' / 'assemble' / 'disassemble' work on the RAM of the co-processor; 'set' changes a core (pc, registers); 'start' and 'stop' switch the processor; 'step' executes instructions on one core and lists them; 'console' returns and empties the text the firmware wrote to its console register; 'map' prints the register maps; 'limits' shows or changes the largest co-processor that is accepted.",
            Schema().Enum("action", "Default status.", new[] { "status", "attach", "detach", "mem_read", "mem_write", "assemble", "disassemble", "set", "start", "stop", "step", "console", "map", "limits" })
                    .String("source", "attach, assemble: RISC-V assembly source (GNU syntax; see docs/COPROCESSOR.md).")
                    .String("source_path", "attach, assemble: RISC-V assembly source file.")
                    .String("input", "attach: firmware file, a flat binary or an ELF executable (rv32ima). mem_write: a file with the bytes.")
                    .String("hex", "attach, mem_write: the bytes as hex.")
                    .Address("address", "Address in the co-processor RAM (a label of the last assembly is possible). attach: load address of a flat binary or of the source, default 0.")
                    .Address("entry", "attach: start address of core 0. Default: the label _start, the ELF entry or the load address.")
                    .Number("mhz", "attach: clock in MHz. Default 240.")
                    .Number("ram_mb", "attach: RAM in MiB (a multiple of 1/16). Default 64.")
                    .Int("cores", "attach: number of cores. Default 2.")
                    .Bool("autostart", "attach: the processor starts at reset. Default true. With false the C64 starts it with bit 0 of $DE20.")
                    .String("buttons", "attach: the buttons on the board, at most 8, as \"label:action\" separated by commas; the action is input (the firmware reads it; default), reset (wired to RESET of the C64) or nmi (wired to NMI of the C64). Example: \"Freeze:nmi, Reset:reset, Menu\". Press them with the cartridge tool.")
                    .Bool("reset", "attach, detach: reset the C64 afterwards. Default false.")
                    .Int("length", "mem_read: number of bytes (default 256). disassemble: number of instructions (default 16).")
                    .String("path", "mem_read: write the bytes to this file on the host and omit the dump.")
                    .Int("core", "set, step, disassemble: the core. Default 0.")
                    .Address("pc", "set: new program counter.")
                    .String("registers", "set: register values, for example \"a0=1, sp=0x10000\".")
                    .Int("count", "step: number of instructions (default 1).")
                    .Bool("listing", "assemble: return the listing. Default true.")
                    .Number("max_mhz", "limits: new largest clock in MHz.")
                    .Number("max_ram_mb", "limits: new largest RAM in MiB.")
                    .Int("max_cores", "limits: new largest number of cores."),
            Coprocessor);

        Add("cartridge",
            "The device in the expansion port and its buttons. 'status' (default) names the device, its lines (EXROM, GAME, IRQ, NMI) and its buttons. 'press' presses a button and releases it after 'hold_cycles' system cycles: the freeze button of Action Replay, Final Cartridge I and III and Super Snapshot V5, the reset button of Action Replay and Final Cartridge III, or a button of a co-processor cartridge (they are named in its file). " +
            "A freeze button asserts NMI; the cartridge takes control when the CPU starts the NMI sequence, thus run the machine afterwards. A reset button resets the machine at once. 'release' releases a held button; 'hold' presses without a release.",
            Schema().Enum("action", "Default status.", new[] { "status", "press", "hold", "release" })
                    .String("button", "press, hold, release: the name of the button from 'status' (for example freeze, reset).")
                    .Int("hold_cycles", "press: system cycles until the release. Default 20000 (about one frame)."),
            CartridgeTool);
    }

    private ToolResult CartridgeTool(ToolArgs args)
    {
        string action = args.Str("action") ?? "status";
        var device = Machine.Expansion;
        if (action == "status")
        {
            if (device is null) return ToolResult.FromText("The expansion port is empty.");
            var sb = new StringBuilder();
            sb.Append($"Expansion port: \"{device.Name}\" ({device.GetType().Name}");
            if (device is BankedCartridge banked) sb.Append($", {banked.Hardware}, {banked.Banks} bank(s) of 8K, bank {banked.Bank} selected{(banked.RamSelected ? ", RAM at $8000" : "")}{(banked.FreezePending ? ", freeze pending" : "")}");
            sb.Append($"). EXROM {(device.Exrom ? 1 : 0)} GAME {(device.Game ? 1 : 0)}; IRQ line {(device.Irq ? "asserted" : "released")}; NMI line {(device.Nmi ? "asserted" : "released")}.\n");
            if (device.Buttons.Count == 0) sb.Append("Buttons: none.\n");
            else sb.Append("Buttons: ").Append(string.Join(", ", device.Buttons.Select(b => $"{b.Id} (\"{b.Label}\", {b.Kind.ToString().ToLowerInvariant()})"))).Append(".\n");
            return ToolResult.FromText(sb.ToString());
        }
        if (device is null) throw new ToolException("The expansion port is empty.");
        string id = args.Str("button") ?? throw new ToolException("'button' is necessary. Use action=status for the names.");
        var button = device.Buttons.FirstOrDefault(b => b.Id == id)
            ?? throw new ToolException(device.Buttons.Count == 0
                ? $"The device \"{device.Name}\" has no buttons."
                : $"The device \"{device.Name}\" has no button '{id}'. Its buttons: {string.Join(", ", device.Buttons.Select(b => b.Id))}.");
        switch (action)
        {
            case "press":
                Machine.PressExpansionButton(id, args.Int("hold_cycles", 20000));
                break;
            case "hold":
                Machine.SetExpansionButton(id, true);
                break;
            case "release":
                Machine.SetExpansionButton(id, false);
                return ToolResult.FromText($"Button '{id}' released.");
            default:
                throw new ToolException($"Unknown action '{action}'.");
        }
        Cpu.InvalidateCode();
        if (button.Kind == ExpansionButtonKind.Reset)
        {
            Debugger.NotifyReset();
            return ToolResult.FromText($"Button '{id}' pressed: the machine did a reset.");
        }
        return ToolResult.FromText(button.Kind == ExpansionButtonKind.Freeze
            ? $"Button '{id}' pressed: the NMI line of the cartridge is asserted. Run the machine; the cartridge program starts when the CPU takes the NMI."
            : $"Button '{id}' pressed.");
    }

    private CoprocessorCartridge? CoprocessorOrNull => Machine.Expansion as CoprocessorCartridge;

    private CoprocessorCartridge RequireCoprocessor() =>
        CoprocessorOrNull ?? throw new ToolException("There is no co-processor cartridge in the expansion port. Use coprocessor action=attach, or load a co-processor .crt file.");

    private uint? RvNumber(ToolArgs args, string name)
    {
        if (args.Str(name) is not { Length: > 0 } text) return null;
        long? value = ToolArgs.ParseNumber(text, s => _rvSymbols.TryGetValue(s, out long v) && v is >= 0 and <= int.MaxValue ? (int)v : null);
        if (value is null && text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex)) value = hex;
        if (value is null or < 0 or > uint.MaxValue) throw new ToolException($"Argument '{name}': cannot read '{text}' as a co-processor address (number, $hex, 0xhex or a label of the last RISC-V assembly).");
        return (uint)value.Value;
    }

    private RiscVAssembly AssembleRiscV(string? source, string? sourcePath, uint origin)
    {
        string name = "<input>";
        Func<string, byte[]>? readFile = null;
        if (sourcePath is { Length: > 0 })
        {
            string full = Path.GetFullPath(sourcePath);
            if (!File.Exists(full)) throw new ToolException($"File not found: {full}");
            source = File.ReadAllText(full);
            name = Path.GetFileName(full);
            string dir = Path.GetDirectoryName(full)!;
            readFile = file =>
            {
                string p = Path.GetFullPath(Path.Combine(dir, file));
                if (!File.Exists(p)) throw new ArgumentException($"file not found: {p}");
                return File.ReadAllBytes(p);
            };
        }
        if (source is null) throw new ToolException("Give 'source' or 'source_path'.");
        try
        {
            var result = RiscVAssembler.Assemble(source, origin, readFile, name);
            _rvSymbols = result.Symbols;
            return result;
        }
        catch (RiscVAssemblyException e)
        {
            throw new ToolException("RISC-V assembly failed:\n" + e.Message);
        }
    }

    // The firmware from the arguments: source, file or hex. 'prefix' is "" for the coprocessor tool and "rv_" for file_create.
    private FirmwareImage? FirmwareFor(ToolArgs args, string prefix, StringBuilder log)
    {
        uint address = RvNumber(args, prefix + "address") ?? 0;
        FirmwareImage? image = null;
        if (args.Has(prefix + "source") || args.Has(prefix + "source_path"))
        {
            var asm = AssembleRiscV(args.Str(prefix + "source"), args.Str(prefix + "source_path"), address);
            if (asm.Data.Length == 0) throw new ToolException("The RISC-V source produced no bytes.");
            log.Append($"RISC-V: assembled {Num(asm.Data.Length)} byte(s) at ${asm.Origin:X8}, entry ${asm.Entry:X8}, {asm.Symbols.Count} symbol(s).\n");
            image = new FirmwareImage(asm.Origin, asm.Entry, asm.Data);
        }
        else if (args.Str(prefix + "input") is { Length: > 0 } input)
        {
            string full = Path.GetFullPath(input);
            if (!File.Exists(full)) throw new ToolException($"File not found: {full}");
            byte[] data = File.ReadAllBytes(full);
            if (FirmwareImage.IsElf(data))
            {
                try { image = FirmwareImage.FromElf(data); }
                catch (FormatException e) { throw new ToolException($"{full}: {e.Message}"); }
                log.Append($"RISC-V: ELF image, {Num(image.Data.Length)} byte(s) at ${image.LoadAddress:X8}, entry ${image.Entry:X8}.\n");
            }
            else image = new FirmwareImage(address, address, data);
        }
        else if (prefix.Length == 0 && args.Str("hex") is { Length: > 0 } hex)
        {
            image = new FirmwareImage(address, address, AsmText.ParseHex(hex));
        }
        if (image is not null && RvNumber(args, prefix + "entry") is { } entry) image = new FirmwareImage(image.LoadAddress, entry, image.Data);
        return image;
    }

    private CoprocessorSpec SpecFor(ToolArgs args, string prefix, FirmwareImage? firmware)
    {
        double mhz = args.OptDouble(prefix + "mhz") ?? 240;
        double ramMb = args.OptDouble(prefix + "ram_mb") ?? 64;
        long ram = (long)Math.Ceiling(ramMb * 16) * 65536;
        var spec = new CoprocessorSpec
        {
            FrequencyHz = (long)Math.Round(mhz * 1e6),
            RamBytes = ram,
            Cores = args.Int(prefix + "cores", 2),
            AutoStart = args.Bool(prefix + "autostart", true),
        };
        if (args.Str(prefix + "buttons") is { } buttons)
        {
            try { spec.Buttons = CoprocessorButton.ParseList(buttons); }
            catch (ArgumentException e) { throw new ToolException(e.Message); }
        }
        if (firmware is not null)
        {
            spec.Firmware = firmware.Data;
            spec.LoadAddress = firmware.LoadAddress;
            spec.EntryAddress = firmware.Entry;
        }
        return spec;
    }

    private static string DescribeSpec(CoprocessorSpec spec) =>
        $"{spec.FrequencyHz / 1e6:0.###} MHz, {spec.RamBytes / 1048576.0:0.####} MiB RAM, {spec.Cores} core(s), firmware {spec.Firmware.Length:N0} byte(s) at ${spec.LoadAddress:X8}, entry ${spec.EntryAddress:X8}" +
        (spec.C64Rom.Length > 0 ? $", C64 ROM {spec.C64Rom.Length / 1024}K" : ", no C64 ROM") + (spec.AutoStart ? "" : ", started by the C64") +
        (spec.Buttons.Count > 0 ? $", buttons {string.Join(", ", spec.Buttons)}" : "");

    private ToolResult Coprocessor(ToolArgs args)
    {
        string action = args.Str("action") ?? "status";
        switch (action)
        {
            case "map":
                return ToolResult.FromText(CoprocessorMap);

            case "limits":
            {
                if (args.Has("max_mhz") || args.Has("max_ram_mb") || args.Has("max_cores"))
                {
                    var old = Session.CoprocessorLimits;
                    try
                    {
                        Session.CoprocessorLimits = new CoprocessorLimits(
                            args.OptDouble("max_mhz") is { } m ? (long)Math.Round(m * 1e6) : old.MaxFrequencyHz,
                            args.OptDouble("max_ram_mb") is { } r ? (long)Math.Ceiling(r * 16) * 65536 : old.MaxRamBytes,
                            args.Int("max_cores", old.MaxCores));
                    }
                    catch (ArgumentException e) { throw new ToolException(e.Message); }
                }
                return ToolResult.FromText($"Largest co-processor: {Session.CoprocessorLimits}. (Default: {CoprocessorLimits.Default}, the class of one ESP32 module.)");
            }

            case "attach":
            {
                var sb = new StringBuilder();
                var firmware = FirmwareFor(args, "", sb);
                var spec = SpecFor(args, "", firmware);
                CoprocessorCartridge device;
                try { device = new CoprocessorCartridge(spec, "co-processor", Session.CoprocessorLimits); }
                catch (ArgumentException e) { throw new ToolException(e.Message); }
                Session.AttachExpansion(device, args.Bool("reset"));
                Cpu.InvalidateCode();
                if (args.Bool("reset")) Debugger.NotifyReset();
                sb.Append("Co-processor attached: ").Append(DescribeSpec(spec)).Append(".\n");
                if (firmware is null) sb.Append("It has no firmware: all RAM is zero, which is an illegal instruction. Use action=assemble and action=start, or attach with source/input.\n");
                return ToolResult.FromText(sb.ToString());
            }

            case "detach":
                RequireCoprocessor();
                Session.AttachExpansion(null, args.Bool("reset"));
                Cpu.InvalidateCode();
                return ToolResult.FromText("The expansion port is empty.");
        }

        var cp = RequireCoprocessor();
        switch (action)
        {
            case "status":
                return ToolResult.FromText(CoprocessorStatus(cp));

            case "console":
                return ToolResult.FromText(cp.ReadConsole() is { Length: > 0 } text ? text : "(no console output)");

            case "start":
                cp.Start();
                return ToolResult.FromText("The co-processor started: firmware copied to RAM, core 0 at the entry address.\n" + CoprocessorStatus(cp));

            case "stop":
                cp.Stop();
                return ToolResult.FromText("The co-processor is held in reset.");

            case "mem_read":
            {
                uint address = RvNumber(args, "address") ?? 0;
                int length = args.Int("length", 256);
                if (length < 1 || !cp.Memory.Contains(address, (uint)length)) throw new ToolException($"${address:X8} + {length} is outside the co-processor RAM (0 to ${cp.Memory.Size - 1:X8}).");
                if (args.Str("path") is { Length: > 0 } path)
                {
                    if (length > 64 << 20) throw new ToolException("At most 64 MiB.");
                    var data = new byte[length];
                    cp.Memory.Read(address, data);
                    path = Path.GetFullPath(path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, data);
                    return ToolResult.FromText($"{Num(length)} byte(s) from ${address:X8} written to {path}.");
                }
                if (length > 4096) throw new ToolException("At most 4096 bytes in a dump; give 'path' to write more to a file.");
                return ToolResult.FromText(AsmText.HexDump(a => cp.Memory.Read8((uint)a), (int)address, length, 8));
            }

            case "mem_write":
            {
                uint address = RvNumber(args, "address") ?? throw new ToolException("Give 'address'.");
                byte[] data;
                if (args.Str("input") is { Length: > 0 } input)
                {
                    input = Path.GetFullPath(input);
                    if (!File.Exists(input)) throw new ToolException($"File not found: {input}");
                    data = File.ReadAllBytes(input);
                }
                else data = AsmText.ParseHex(args.Str("hex") ?? throw new ToolException("Give 'hex' or 'input'."));
                if (!cp.Memory.Contains(address, (uint)data.Length)) throw new ToolException($"${address:X8} + {data.Length} is outside the co-processor RAM.");
                cp.Memory.Write(address, data);
                return ToolResult.FromText($"{Num(data.Length)} byte(s) written to ${address:X8}-${address + data.Length - 1:X8} of the co-processor RAM.");
            }

            case "assemble":
            {
                uint address = RvNumber(args, "address") ?? 0;
                var asm = AssembleRiscV(args.Str("source"), args.Str("source_path"), address);
                if (asm.Data.Length == 0) throw new ToolException("The source produced no bytes.");
                if (!cp.Memory.Contains(asm.Origin, (uint)asm.Data.Length)) throw new ToolException($"${asm.Origin:X8} + {asm.Data.Length} is outside the co-processor RAM.");
                cp.Memory.Write(asm.Origin, asm.Data);
                var sb = new StringBuilder($"Assembled {Num(asm.Data.Length)} byte(s) into the co-processor RAM at ${asm.Origin:X8}-${asm.Origin + asm.Data.Length - 1:X8}; {asm.Symbols.Count} symbol(s). " +
                                           "A restart of the processor copies the firmware of the cartridge over its load range again.\n");
                if (args.Bool("listing", true))
                    foreach (string line in asm.Listing.Take(400)) sb.Append(line).Append('\n');
                return ToolResult.FromText(sb.ToString());
            }

            case "disassemble":
            {
                int core = CoreIndex(cp, args);
                uint address = RvNumber(args, "address") ?? cp.Cores[core].Pc;
                int count = Math.Clamp(args.Int("length", 16), 1, 1000);
                var sb = new StringBuilder();
                for (int i = 0; i < count; i++, address += 4)
                {
                    if (!cp.Memory.Contains(address, 4)) break;
                    uint ins = cp.Memory.Read32(address);
                    sb.Append($"{address:X8}  {ins:X8}  {RiscVDisassembler.Disassemble(ins, address)}");
                    foreach (var pair in _rvSymbols)
                        if (pair.Value == address) { sb.Append($"    ; {pair.Key}"); break; }
                    sb.Append('\n');
                }
                return ToolResult.FromText(sb.ToString());
            }

            case "set":
            {
                int index = CoreIndex(cp, args);
                var core = cp.Cores[index];
                if (RvNumber(args, "pc") is { } pc)
                {
                    if ((pc & 3) != 0) throw new ToolException("The pc must be a multiple of 4.");
                    core.Pc = pc;
                }
                if (args.Str("registers") is { Length: > 0 } list)
                {
                    foreach (string item in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        string[] kv = item.Split('=', 2, StringSplitOptions.TrimEntries);
                        int reg = -1;
                        for (int i = 0; i < 32 && kv.Length == 2; i++)
                            if (string.Equals(kv[0], RiscVAssembler.RegisterName(i), StringComparison.OrdinalIgnoreCase) || string.Equals(kv[0], "x" + i, StringComparison.OrdinalIgnoreCase)) reg = i;
                        long? value = kv.Length == 2 ? ToolArgs.ParseNumber(kv[1], s => _rvSymbols.TryGetValue(s, out long v) ? (int)v : null) : null;
                        if (reg < 0 || value is null) throw new ToolException($"Cannot read '{item}'. Form: \"a0=1, sp=0x10000\".");
                        if (reg != 0) core.X[reg] = (uint)value.Value;
                    }
                }
                return ToolResult.FromText(CoreText(cp, index));
            }

            case "step":
            {
                int index = CoreIndex(cp, args);
                var core = cp.Cores[index];
                int count = Math.Clamp(args.Int("count", 1), 1, 1_000_000);
                var sb = new StringBuilder();
                int done = 0;
                for (; done < count; done++)
                {
                    uint pc = core.Pc;
                    if (done < 200 && cp.Memory.Contains(pc, 4))
                        sb.Append($"{pc:X8}  {RiscVDisassembler.Disassemble(cp.Memory.Read32(pc), pc)}\n");
                    if (cp.Step(index, 1) == 0) break;
                }
                if (done > 200) sb.Append($"... {done - 200} more instruction(s)\n");
                sb.Append($"{done} instruction(s) executed on core {index}. The other cores and the C64 did not advance.\n").Append(CoreText(cp, index));
                return ToolResult.FromText(sb.ToString());
            }

            default:
                throw new ToolException($"Unknown action '{action}'.");
        }
    }

    private static int CoreIndex(CoprocessorCartridge cp, ToolArgs args)
    {
        int core = args.Int("core", 0);
        if (core < 0 || core >= cp.Cores.Count) throw new ToolException($"The co-processor has cores 0 to {cp.Cores.Count - 1}.");
        return core;
    }

    private string CoreText(CoprocessorCartridge cp, int index)
    {
        var core = cp.Cores[index];
        var sb = new StringBuilder($"core {index}: {core.State.ToString().ToLowerInvariant()}  pc=${core.Pc:X8}");
        if (cp.Memory.Contains(core.Pc, 4)) sb.Append($"  [{RiscVDisassembler.Disassemble(cp.Memory.Read32(core.Pc), core.Pc)}]");
        sb.Append($"  instructions={Num(core.Instructions)}\n");
        if (core.State == RiscVCoreState.Fault)
            sb.Append($"  FAULT: {RiscVCore.CauseName(core.FaultCause)} at pc=${core.FaultPc:X8}, value ${core.FaultValue:X8}. (The program set no trap vector: write mtvec to handle exceptions.)\n");
        for (int i = 0; i < 32; i++)
        {
            sb.Append($"  {RiscVAssembler.RegisterName(i),-4}={core.X[i]:X8}");
            if (i % 8 == 7) sb.Append('\n');
        }
        sb.Append($"  mstatus={core.Mstatus:X8} mie={core.Mie:X8} mip={core.Mip:X8} mtvec={core.Mtvec:X8} mepc={core.Mepc:X8} mcause={core.Mcause:X8} mtval={core.Mtval:X8}\n");
        return sb.ToString();
    }

    private string CoprocessorStatus(CoprocessorCartridge cp)
    {
        var sb = new StringBuilder();
        sb.Append($"Co-processor \"{cp.Name}\": {DescribeSpec(cp.Spec)}.\n");
        sb.Append($"{(cp.Running ? "Runs" : "Held in reset")}; time {Num(cp.Time)} clock period(s) ({cp.Time / (double)cp.Spec.FrequencyHz:0.######} s); RAM in use: {cp.Memory.PagesInUse * 64} KiB.\n");
        long total = cp.Time * cp.Cores.Count;
        if (total > 0) sb.Append($"Load: {100.0 * (total - cp.IdleTicks) / total:0.##}% of the core time executed instructions.\n");
        sb.Append($"Signals: C64->processor {(cp.RequestPending ? "pending" : "none")}; processor->C64 {(cp.ResponsePending ? "pending" : "none")}; IRQ line {(cp.Irq ? "asserted" : "released")}; NMI line {(cp.Nmi ? "asserted" : "released")}; EXROM {(cp.Exrom ? 1 : 0)} GAME {(cp.Game ? 1 : 0)}.\n");
        if (cp.Buttons.Count > 0)
            sb.Append("Buttons: ").Append(string.Join(", ", cp.Buttons.Select((b, i) => $"{b.Id}{((cp.ButtonLevels >> i & 1) != 0 ? " (down)" : "")}{((cp.ButtonLatch >> i & 1) != 0 ? " (not acknowledged)" : "")}"))).Append(".\n");
        sb.Append("$DE00 (to processor):   ").Append(string.Join(' ', cp.ToProcessor.ToArray().Select(b => b.ToString("X2")))).Append('\n');
        sb.Append("$DE10 (from processor): ").Append(string.Join(' ', cp.ToComputer.ToArray().Select(b => b.ToString("X2")))).Append('\n');
        sb.Append("$DE20-$DE3F:            ");
        for (int i = 0x20; i < 0x40; i++) sb.Append((cp.PeekIo((ushort)(0xDE00 + i)) ?? 0).ToString("X2")).Append(i == 0x2F ? "  " : " ");
        sb.Append('\n');
        for (int i = 0; i < cp.Cores.Count; i++) sb.Append(CoreText(cp, i));
        string console = cp.ReadConsole(clear: false);
        if (console.Length > 0)
            sb.Append("Console (action=console empties it):\n").Append(console.Length > 2000 ? "..." + console[^2000..] : console).Append('\n');
        return sb.ToString();
    }

    private const string CoprocessorMap =
        "C64 side, I/O 1:\n" +
        "  $DE00-$DE0F  16 bytes to the processor (read/write)\n" +
        "  $DE10-$DE1F  16 bytes from the processor (read only)\n" +
        "  $DE20  control: bit 0 RUN (0 holds the processor in reset; 0->1 starts the firmware again), bit 1 IRQ enable, bit 2 NMI enable\n" +
        "  $DE21  status, read: bit 0 signal from the processor, bit 1 signal to the processor not yet acknowledged, bit 6 no core executes, bit 7 a core has a fault\n" +
        "         write: bit 0 = 1 acknowledges the signal from the processor (releases IRQ/NMI), bit 1 = 1 signals the processor (its external interrupt)\n" +
        "  $DE22  data port: the byte of co-processor RAM at the pointer; each access adds 1 to the pointer\n" +
        "  $DE24-$DE27  pointer of the data port (32 bit, low byte first)\n" +
        "  $DE28/$DE29  ROML window ($8000), $DE2A/$DE2B ROMH window ($A000; $E000 in Ultimax mode): bits 0-12 the 8 KiB unit,\n" +
        "         bit 15 = 1 co-processor RAM (address = unit * 8192), 0 = cartridge ROM; bit 14 = 1 nothing on the bus\n" +
        "  $DE2C-$DE2E  address of the I/O 2 window in co-processor RAM, bits 8-31; $DE2F bit 0 enables the window\n" +
        "  $DE30  lines: bit 0 EXROM, bit 1 GAME (1 = high = not asserted)\n" +
        "  $DE31  buttons: bit n = button n is down    $DE32  number of buttons\n" +
        "  $DE34-$DE37  clock of the processor in Hz    $DE38-$DE3B \"RV32\"    $DE3C interface version (1)\n" +
        "  $DE3D  cores    $DE3E/$DE3F  RAM in 64 KiB units\n" +
        "C64 side, I/O 2:\n" +
        "  $DF00-$DFFF  256 bytes of co-processor RAM (read/write) when the window is enabled\n" +
        "Processor side (RAM from 0; registers are 32 bit, little endian):\n" +
        "  0xF0000000-0F  16 bytes from the C64 (read only)      0xF0000010-1F  16 bytes to the C64\n" +
        "  0xF0000020  signals, read: bit 0 signal from the C64 (= external interrupt, mip bit 11; a button that went down sets it too), bit 1 signal to the C64 not yet acknowledged\n" +
        "              write: bit 0 = 1 acknowledges the signal from the C64, bit 1 = 1 signals the C64 (IRQ/NMI when the C64 enabled it)\n" +
        "  0xF0000024  lines: bit 0 EXROM, bit 1 GAME        0xF0000028  ROML window    0xF000002C  ROMH window (as $DE28-$DE2B)\n" +
        "  0xF0000030  I/O 2 window: bits 8-31 address, bit 0 enable\n" +
        "  0xF0000040/44  time: clock periods since the start (64 bit)    0xF0000048/4C  timer compare of this core (timer interrupt, mip bit 7, when time >= compare)\n" +
        "  0xF0000050  software interrupts (mip bit 3): write 1 bits to set for those cores, read the pending mask    0xF0000054  write 1 bits to clear\n" +
        "  0xF0000058  console: write a character (for the developer; the coprocessor tool shows the text)\n" +
        "  0xF0000060  clock in Hz    0xF0000064  RAM bytes    0xF0000068  cores    0xF000006C  system clock of the C64 in Hz\n" +
        "  0xF0000070  buttons, read: bits 0-7 down now, bits 8-15 went down and not acknowledged (= external interrupt too), bits 16-23 number of buttons; write 1 bits in 0-7 to acknowledge\n" +
        "  0xF0000074  write bit 0 = 1: pull the RESET line of the computer (this also resets the cartridge)\n" +
        "  0xF0000080 + 4*n  core n: read the state (0 stopped, 1 running, 2 waiting, 3 fault); write an address to start a stopped core there (a0 = n, sp = 0)\n" +
        "Start: core 0 at the entry address, sp = top of RAM, a0 = 0. One instruction for each clock period and core.\n" +
        "An exception without a trap vector (mtvec never written) stops the core with a fault; EBREAK is thus a simple 'halt'.\n";
}
