using System;
using System.IO;
using System.Text.Json;
using NUnit.Framework;
using Tedd.Commodore.DevTools;
using Tedd.Commodore.DevTools.Mcp;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Tests.DevTools;

/// <summary>
/// The development tools on a C64 with a synthetic KERNAL (no Commodore ROM images needed): the reset vector leads
/// to an endless loop, the interrupt vectors to an RTI. The tests put their own code into RAM at $C000.
/// </summary>
[TestFixture]
public class DevToolsTests
{
    private static RomSet Roms()
    {
        var kernal = new byte[RomSet.KernalSize];
        // $E000: JMP $E000
        kernal[0] = 0x4C; kernal[1] = 0x00; kernal[2] = 0xE0;
        // $E010: RTI
        kernal[0x10] = 0x40;
        void Vector(int address, ushort target)
        {
            kernal[address - 0xE000] = (byte)target;
            kernal[address - 0xE000 + 1] = (byte)(target >> 8);
        }
        Vector(0xFFFA, 0xE010);
        Vector(0xFFFC, 0xE000);
        Vector(0xFFFE, 0xE010);
        return new RomSet(new byte[RomSet.BasicSize], kernal, new byte[RomSet.CharSize], null, "", "synthetic");
    }

    private static DevToolsHost Host() => new(new EmulatorSession(Roms(), attachDrive: false));

    private static string Ok(DevToolsHost host, string tool, string json = "{}")
    {
        var result = host.Call(tool, json);
        Assert.That(result.IsError, Is.False, $"{tool} {json}: {result.Text}");
        return result.Text;
    }

    private const string Loop = "* = $C000\\nstart: ldx #0\\nloop: inc $d020\\n inx\\n cpx #3\\n bne loop\\n lda #$41\\n sta $d404\\n sta $0400\\n rts\\n";

    [Test]
    public void Assemble_injects_code_and_defines_symbols()
    {
        using var host = Host();
        string text = Ok(host, "assemble", $"{{\"source\":\"{Loop}\"}}");
        Assert.That(text, Does.Contain("Injected 19 byte(s) at $C000-$C012"));
        Assert.That(host.Machine.Ram[0xC000], Is.EqualTo(0xA2));
        Assert.That(Ok(host, "symbols"), Does.Contain("$C002  loop"));
        // A symbol is accepted where an address is expected.
        Assert.That(Ok(host, "disassemble", "{\"address\":\"loop\",\"count\":1}"), Does.Contain("INC $D020"));
    }

    [Test]
    public void Address_accepts_a_symbol_with_an_offset_and_assemble_can_omit_the_listing()
    {
        var host = Host();
        string full = Ok(host, "assemble", "{\"source\":\"" + Loop + "\"}");
        string brief = Ok(host, "assemble", "{\"source\":\"" + Loop + "\",\"listing\":false}");
        Assert.That(brief.Length, Is.LessThan(full.Length));
        Assert.That(brief, Does.Not.Contain("INX").IgnoreCase);
        Ok(host, "mem_write", "{\"address\":\"start+1\",\"hex\":\"07\"}");
        Assert.That(host.Session.Machine.PeekMemory(0xC001), Is.EqualTo(0x07));
        Assert.That(Ok(host, "mem_read", "{\"address\":\"$C002-1\",\"length\":1}"), Does.Contain("C001: 07"));
        Assert.That(host.Call("mem_read", "{\"address\":\"start+nosuch\"}").IsError, Is.True);
    }

    [Test]
    public void Assemble_reports_errors_as_tool_errors()
    {
        using var host = Host();
        var result = host.Call("assemble", "{\"source\":\" lda nolabel\\n bogus 1\\n\"}");
        Assert.That(result.IsError, Is.True);
        Assert.That(result.Text, Does.Contain("Assembly failed"));
    }

    [Test]
    public void Call_counts_the_exact_cycles_of_a_subroutine()
    {
        using var host = Host();
        Ok(host, "assemble", $"{{\"source\":\"{Loop}\"}}");
        string text = Ok(host, "call", "{\"address\":\"start\",\"sei\":true}");
        // LDX 2 + 3 * (INC abs 6 + INX 2 + CPX 2) + BNE 3 + 3 + 2 + LDA 2 + STA 4 + STA 4 + RTS 6 = 56 CPU cycles.
        Assert.That(text, Does.Contain("returned"));
        Assert.That(text, Does.Contain("56 CPU bus cycles"));
        Assert.That(text, Does.Contain("17 instructions"));
        Assert.That(host.Machine.Cpu.X, Is.EqualTo(3));
        Assert.That(host.Machine.Ram[0x0400], Is.EqualTo(0x41));
    }

    [Test]
    public void Call_stays_exact_when_the_cpu_runs_two_cycles_per_system_cycle()
    {
        using var host = Host();
        Ok(host, "assemble", $"{{\"source\":\"{Loop}\"}}");
        // Twice the PAL frequency, CPU only: instruction boundaries fall inside system cycles, as in the C128's 2 MHz mode.
        Ok(host, "clock_set", "{\"mhz\":1.970496,\"scaling\":\"cpu\"}");
        for (int pass = 0; pass < 2; pass++)   // the two passes start at different halves of a system cycle
        {
            string text = Ok(host, "call", "{\"address\":\"start\",\"sei\":true}");
            Assert.That(text, Does.Contain("returned"));
            Assert.That(text, Does.Contain("56 CPU bus cycles"), text);
            Assert.That(text, Does.Contain("17 instructions"), text);
            Ok(host, "run", "{\"cycles\":7}");
        }
        Ok(host, "cpu_set", "{\"pc\":\"start\",\"interrupt_disable\":true}");
        Ok(host, "run", "{\"instructions\":5}");
        Assert.That(host.Machine.Cpu.X, Is.EqualTo(1), "LDX, INC, INX, CPX, BNE have run");
        Ok(host, "run", "{\"until_pc\":\"$C00A\"}");
        Assert.That(host.Machine.Cpu.X, Is.EqualTo(3));
    }

    [Test]
    public void Exec_breakpoint_stops_before_the_instruction_and_does_not_retrigger()
    {
        using var host = Host();
        Ok(host, "assemble", $"{{\"source\":\"{Loop}\"}}");
        Ok(host, "cpu_set", "{\"pc\":\"start\",\"interrupt_disable\":true}");
        Ok(host, "break_set", "{\"address\":\"loop\"}");
        string first = Ok(host, "run");
        Assert.That(first, Does.Contain("execution at $C002"));
        Assert.That(host.Machine.Cpu.PC, Is.EqualTo(0xC002));
        Assert.That(host.Machine.Cpu.AtInstructionBoundary, Is.True);
        // Running again leaves the breakpoint under the PC and stops at the next pass.
        Ok(host, "run");
        Assert.That(host.Machine.Cpu.PC, Is.EqualTo(0xC002));
        Assert.That(host.Machine.Cpu.X, Is.EqualTo(1));
        Assert.That(Ok(host, "break_list"), Does.Contain("hits 2"));
    }

    [Test]
    public void Write_watchpoint_reports_old_and_new_value()
    {
        using var host = Host();
        Ok(host, "assemble", $"{{\"source\":\"{Loop}\"}}");
        Ok(host, "cpu_set", "{\"pc\":\"start\",\"interrupt_disable\":true}");
        Ok(host, "break_set", "{\"kind\":\"write\",\"address\":\"$0400\"}");
        string text = Ok(host, "run");
        Assert.That(text, Does.Contain("write of $41 to $0400 (was $00)"));
        // The instruction that wrote has completed.
        Assert.That(host.Machine.Cpu.PC, Is.EqualTo(0xC012));
    }

    [Test]
    public void Watchpoint_with_value_ignores_other_values()
    {
        using var host = Host();
        Ok(host, "assemble", "{\"source\":\"* = $C000\\n lda #1\\n sta $0400\\n lda #2\\n sta $0400\\n lda #3\\n sta $0400\\nhang: jmp hang\\n\"}");
        Ok(host, "cpu_set", "{\"pc\":\"$C000\",\"interrupt_disable\":true}");
        Ok(host, "break_set", "{\"kind\":\"write\",\"address\":\"$0400\",\"value\":2}");
        Ok(host, "run");
        Assert.That(host.Machine.Cpu.A, Is.EqualTo(2));
        Assert.That(host.Machine.Cpu.PC, Is.EqualTo(0xC00A));
    }

    [Test]
    public void Step_into_returns_each_instruction_as_assembly_with_cycles_and_memory_change()
    {
        using var host = Host();
        Ok(host, "assemble", $"{{\"source\":\"{Loop}\"}}");
        Ok(host, "cpu_set", "{\"pc\":\"start\",\"interrupt_disable\":true}");
        string text = Ok(host, "step", "{\"count\":2}");
        Assert.That(text, Does.Contain("LDX #$00"));
        Assert.That(text, Does.Contain("INC $D020"));
        Assert.That(text, Does.Contain("6cy"));
        Assert.That(text, Does.Match(@"W \$D020: \$[0-9A-F]{2} -> \$[0-9A-F]{2}"));
        Assert.That(host.Machine.Cpu.PC, Is.EqualTo(0xC005));
        Assert.That(host.Debugger.TraceEnabled, Is.False, "the step's own trace is switched off again");
    }

    [Test]
    public void Step_over_runs_a_subroutine_as_one_step()
    {
        using var host = Host();
        Ok(host, "assemble", "{\"source\":\"* = $C000\\n jsr sub\\n nop\\nhang: jmp hang\\nsub: ldx #7\\n rts\\n\"}");
        Ok(host, "cpu_set", "{\"pc\":\"$C000\",\"interrupt_disable\":true}");
        Ok(host, "step", "{\"mode\":\"over\"}");
        Assert.That(host.Machine.Cpu.PC, Is.EqualTo(0xC003));
        Assert.That(host.Machine.Cpu.X, Is.EqualTo(7));
    }

    [Test]
    public void Step_out_returns_to_the_caller()
    {
        using var host = Host();
        Ok(host, "assemble", "{\"source\":\"* = $C000\\n jsr sub\\n nop\\nhang: jmp hang\\nsub: ldx #7\\n ldy #8\\n rts\\n\"}");
        Ok(host, "cpu_set", "{\"pc\":\"$C000\",\"interrupt_disable\":true}");
        Ok(host, "step", "{\"count\":2}");
        Assert.That(host.Machine.Cpu.PC, Is.EqualTo(0xC009));
        Ok(host, "step", "{\"mode\":\"out\"}");
        Assert.That(host.Machine.Cpu.PC, Is.EqualTo(0xC003));
    }

    [Test]
    public void Trace_records_instructions_with_cycle_counts_that_add_up()
    {
        using var host = Host();
        Ok(host, "assemble", $"{{\"source\":\"{Loop}\"}}");
        Ok(host, "trace", "{\"action\":\"start\",\"from\":\"$C000\",\"to\":\"$CFFF\"}");
        Ok(host, "call", "{\"address\":\"start\",\"sei\":true}");
        var debugger = host.Debugger;
        Assert.That(debugger.TraceCount, Is.EqualTo(17));
        Span<TraceAccess> accesses = stackalloc TraceAccess[MachineDebugger.MaxAccesses];
        int cycles = 0;
        for (int i = 0; i < debugger.TraceCount; i++)
        {
            ref readonly TraceEntry e = ref debugger.GetTrace(i, accesses, out _);
            Assert.That(e.Complete, Is.True);
            Assert.That(e.Kind, Is.EqualTo(CpuMonitor.Opcode));
            cycles += e.CpuCycles + e.StallCycles;
        }
        Assert.That(cycles, Is.EqualTo(56));
        string text = Ok(host, "trace", "{\"action\":\"get\"}");
        Assert.That(text, Does.Contain("STA $0400         ; C00F  8D 00 04  4cy | W $0400: $00 -> $41"));
        Assert.That(text, Does.Contain("BNE $C002         ; C008  D0 F8     2cy"), "the branch not taken takes two cycles");
        Ok(host, "trace", "{\"action\":\"stop\"}");
        Assert.That(host.Machine.Cpu.Monitor, Is.Null, "nothing is hooked into the CPU when every feature is off");
    }

    [Test]
    public void Page_crossing_costs_one_more_cycle_in_the_trace()
    {
        using var host = Host();
        Ok(host, "assemble", "{\"source\":\"* = $C000\\n ldx #$01\\n lda $10FF,x\\n ldx #$00\\n lda $10FF,x\\n rts\\n\"}");
        Ok(host, "trace", "{\"action\":\"start\",\"from\":\"$C000\",\"to\":\"$CFFF\"}");
        Ok(host, "call", "{\"address\":\"$C000\",\"sei\":true}");
        string text = Ok(host, "trace", "{\"action\":\"get\"}");
        Assert.That(text, Does.Contain("C002  BD FF 10  5cy | R $1100"));
        Assert.That(text, Does.Contain("C007  BD FF 10  4cy | R $10FF"));
    }

    [Test]
    public void Io_trace_logs_sid_writes_with_register_names()
    {
        using var host = Host();
        Ok(host, "assemble", $"{{\"source\":\"{Loop}\"}}");
        Ok(host, "io_trace", "{\"action\":\"start\",\"chip\":\"sid\"}");
        Ok(host, "call", "{\"address\":\"start\",\"sei\":true}");
        string text = Ok(host, "io_trace", "{\"action\":\"get\"}");
        Assert.That(text, Does.Contain("$D404 = $41"));
        Assert.That(text, Does.Contain("SID V1 CONTROL: GATE PULSE"));
        Assert.That(text, Does.Contain("[pc $C00C"));
        Assert.That(text, Does.Not.Contain("$D020"), "VIC-II writes are outside the logged range");
        Assert.That(Ok(host, "io_trace", "{\"action\":\"get\",\"format\":\"asm\"}"), Does.Contain("STA $D404"));
        Ok(host, "io_trace", "{\"action\":\"stop\"}");
        Assert.That(host.Machine.IoWriteObserver, Is.Null);
    }

    [Test]
    public void The_value_before_a_write_is_the_byte_the_write_replaces()
    {
        using var host = Host();
        // $D418 is write-only (a read gives the bus latch); $E000 is KERNAL ROM with RAM below it.
        Ok(host, "mem_write", "{\"address\":\"$E000\",\"hex\":\"77\",\"space\":\"ram\"}");
        Ok(host, "assemble", "{\"source\":\"* = $C000\\n lda #$0f\\n sta $d418\\n lda #$41\\n sta $d404\\n lda #$0a\\n sta $d418\\n sta $e000\\n rts\\n\"}");
        Ok(host, "io_trace", "{\"action\":\"start\"}");
        Ok(host, "trace", "{\"action\":\"start\",\"from\":\"$C000\",\"to\":\"$CFFF\"}");
        Ok(host, "call", "{\"address\":\"$C000\",\"sei\":true}");
        Assert.That(Ok(host, "io_trace", "{\"action\":\"get\"}"), Does.Contain("$D418 = $0A ($0F)"));
        string trace = Ok(host, "trace", "{\"action\":\"get\"}");
        Assert.That(trace, Does.Contain("W $D418: $0F -> $0A"));
        Assert.That(trace, Does.Contain("W $E000: $77 -> $0A"));
    }

    [Test]
    public void Profile_accounts_for_every_cycle()
    {
        using var host = Host();
        Ok(host, "assemble", $"{{\"source\":\"{Loop}\"}}");
        Ok(host, "cpu_set", "{\"interrupt_disable\":true}");
        Ok(host, "profile", "{\"action\":\"start\"}");
        Ok(host, "call", "{\"address\":\"start\"}");
        var (hits, cycles, _) = host.Debugger.GetProfile(0xC002);
        Assert.That(hits, Is.EqualTo(3));
        Assert.That(cycles, Is.EqualTo(18));
        Assert.That(Ok(host, "profile", "{\"action\":\"report\",\"from\":\"$C000\",\"to\":\"$CFFF\"}"), Does.Contain("INC $D020"));
    }

    [Test]
    public void Run_frames_counts_frames_once_and_cycles_exactly()
    {
        using var host = Host();
        long frames = host.Machine.Frames;
        Ok(host, "step", "{\"mode\":\"frame\"}");     // to a frame start
        long cycles = host.Machine.Cycles;
        frames = host.Machine.Frames;
        string text = Ok(host, "run", "{\"frames\":3}");
        Assert.That(host.Machine.Frames - frames, Is.EqualTo(3));
        Assert.That(host.Machine.Cycles - cycles, Is.EqualTo(3 * host.Machine.CurrentCyclesPerFrame));
        Assert.That(text, Does.Contain("3 frame(s) completed"));
    }

    [Test]
    public void A_stop_in_the_middle_of_a_frame_does_not_lose_or_repeat_a_frame()
    {
        using var host = Host();
        Ok(host, "step", "{\"mode\":\"frame\"}");
        long frames = host.Machine.Frames;
        long cycles = host.Machine.Cycles;
        Ok(host, "run", "{\"cycles\":1000}");
        Ok(host, "run", "{\"until_line\":200}");
        Assert.That(host.Machine.Vic.RasterLine, Is.EqualTo(200));
        Assert.That(host.Machine.Frames, Is.EqualTo(frames));
        Ok(host, "step", "{\"mode\":\"frame\"}");
        Assert.That(host.Machine.Frames, Is.EqualTo(frames + 1));
        Assert.That(host.Machine.Cycles - cycles, Is.EqualTo(host.Machine.CurrentCyclesPerFrame));
    }

    [Test]
    public void Raster_breakpoint_stops_at_line_and_cycle()
    {
        using var host = Host();
        Ok(host, "break_set", "{\"kind\":\"raster\",\"line\":100,\"cycle\":20}");
        Ok(host, "run");
        Assert.That(host.Machine.Vic.RasterLine, Is.EqualTo(100));
        Assert.That(host.Machine.Vic.RasterCycle, Is.EqualTo(20));
        long cycles = host.Machine.Cycles;
        Ok(host, "run");
        Assert.That(host.Machine.Cycles - cycles, Is.EqualTo(host.Machine.CurrentCyclesPerFrame), "the next hit is one frame later");
    }

    [Test]
    public void Memory_tools_read_write_fill_search_and_diff()
    {
        using var host = Host();
        Ok(host, "mem_snapshot", "{\"action\":\"take\"}");
        Ok(host, "mem_write", "{\"address\":\"$2000\",\"hex\":\"DE AD BE EF\"}");
        Ok(host, "mem_fill", "{\"address\":\"$2100\",\"length\":4,\"pattern\":\"01 02\"}");
        Assert.That(Ok(host, "mem_read", "{\"address\":\"$2000\",\"length\":4,\"format\":\"bytes\"}"), Is.EqualTo("DEADBEEF"));
        Assert.That(Ok(host, "mem_read", "{\"address\":\"$2100\",\"length\":4,\"format\":\"asm\"}"), Does.Contain(".byte $01,$02,$01,$02"));
        Assert.That(Ok(host, "mem_search", "{\"hex\":\"AD ?? EF\"}"), Does.Contain("$2001:"));
        string diff = Ok(host, "mem_snapshot", "{\"action\":\"diff\",\"from\":\"$2000\",\"to\":\"$2FFF\"}");
        Assert.That(diff, Does.Contain("$2000: 00 00 00 00  ->  DE AD BE EF"));
        Assert.That(diff, Does.Contain("8 byte(s) in 2 range(s)"));
    }

    [Test]
    public void Ram_space_reaches_the_ram_under_the_io_area()
    {
        using var host = Host();
        Ok(host, "mem_write", "{\"address\":\"$D020\",\"hex\":\"05\",\"space\":\"ram\"}");
        Assert.That(host.Machine.Ram[0xD020], Is.EqualTo(5));
        Ok(host, "mem_write", "{\"address\":\"$D020\",\"hex\":\"07\"}");
        Assert.That(host.Machine.Vic.Peek(0x20) & 15, Is.EqualTo(7), "the cpu space writes the VIC-II register");
        Assert.That(host.Machine.Ram[0xD020], Is.EqualTo(5));
    }

    [Test]
    public void Chip_set_and_sprite_set_change_the_vic()
    {
        using var host = Host();
        // The synthetic KERNAL does not set up the VIC-II: select the power-on memory layout (screen $0400).
        Ok(host, "chip_set", "{\"chip\":\"vic\",\"register\":24,\"value\":\"$15\"}");
        Ok(host, "chip_set", "{\"chip\":\"vic\",\"register\":33,\"value\":4}");
        Assert.That(host.Machine.Vic.Peek(0x21) & 15, Is.EqualTo(4));
        Ok(host, "sprite_set", "{\"sprite\":2,\"x\":300,\"y\":120,\"enabled\":true,\"color\":7,\"pointer\":13,\"rows\":[\"#.......................\",\".......................#\"]}");
        var vic = host.Machine.Vic;
        Assert.That(vic.Peek(0x15) & 4, Is.EqualTo(4));
        Assert.That(vic.SpriteX(2), Is.EqualTo(300));
        Assert.That(vic.Peek(5), Is.EqualTo(120));
        Assert.That(host.Machine.Ram[0x07FA], Is.EqualTo(13));
        Assert.That(host.Machine.Ram[0x0340], Is.EqualTo(0x80));
        Assert.That(host.Machine.Ram[0x0345], Is.EqualTo(0x01));
        Assert.That(Ok(host, "sprite_get", "{\"sprite\":2}"), Does.Contain("#......................."));
    }

    [Test]
    public void Charset_can_be_moved_to_ram_and_changed()
    {
        using var host = Host();
        Ok(host, "chip_set", "{\"chip\":\"vic\",\"register\":24,\"value\":\"$15\"}");   // character set at $1000: the ROM
        var refused = host.Call("charset_set", "{\"char\":1,\"data\":\"FF\"}");
        Assert.That(refused.IsError, Is.True, "the power-on character set is ROM");
        Ok(host, "charset_set", "{\"copy_rom_to\":\"$3000\"}");
        Ok(host, "charset_set", "{\"char\":1,\"rows\":[\"########\",\"#......#\"]}");
        Assert.That(host.Machine.Ram[0x3008], Is.EqualTo(0xFF));
        Assert.That(host.Machine.Ram[0x3009], Is.EqualTo(0x81));
        Assert.That(Ok(host, "charset_get", "{\"char\":1}"), Does.Contain("#......#"));
    }

    [Test]
    public void Screenshot_returns_a_png()
    {
        using var host = Host();
        var result = host.Call("screenshot", "{}");
        Assert.That(result.IsError, Is.False);
        byte[]? png = null;
        foreach (var item in result.Content) png ??= item.Png;
        Assert.That(png, Is.Not.Null);
        Assert.That(png!.AsSpan(0, 8).ToArray(), Is.EqualTo(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
    }

    [Test]
    public void Cpu_set_changes_registers_only_at_an_instruction_boundary()
    {
        using var host = Host();
        Ok(host, "run", "{\"cycles\":1}");   // into the middle of the JMP of the synthetic KERNAL
        Assert.That(host.Machine.Cpu.AtInstructionBoundary, Is.False);
        Ok(host, "cpu_set", "{\"a\":\"$12\",\"x\":3,\"pc\":\"$C000\",\"carry\":true}");
        var cpu = host.Machine.Cpu;
        Assert.That(cpu.AtInstructionBoundary, Is.True);
        Assert.That((cpu.A, cpu.X, cpu.PC, cpu.FlagCarry), Is.EqualTo(((byte)0x12, (byte)3, (ushort)0xC000, true)));
    }

    [Test]
    public void A_jammed_cpu_is_reported_and_released()
    {
        using var host = Host();
        Ok(host, "mem_write", "{\"address\":\"$C000\",\"hex\":\"02\"}");
        Ok(host, "cpu_set", "{\"pc\":\"$C000\"}");
        Assert.That(Ok(host, "run", "{\"max_cycles\":1000}"), Does.Contain("Jammed"));
        Ok(host, "cpu_set", "{\"pc\":\"$E000\"}");
        Assert.That(host.Machine.Cpu.Jammed, Is.False);
        Assert.That(Ok(host, "run", "{\"instructions\":2}"), Does.Contain("[Instructions]"));
    }

    [Test]
    public void Bad_arguments_come_back_as_errors_not_exceptions()
    {
        using var host = Host();
        Assert.That(host.Call("mem_read", "{}").IsError, Is.True);
        Assert.That(host.Call("mem_read", "{\"address\":\"nosuchsymbol\"}").IsError, Is.True);
        Assert.That(host.Call("mem_read", "{\"address\":70000}").IsError, Is.True);
        Assert.That(host.Call("no_such_tool", "{}").IsError, Is.True);
        Assert.That(host.Call("run", "not json").IsError, Is.True);
        Assert.That(host.Call("resume", "{}").IsError, Is.True, "a headless machine does not run by itself");
    }

    [Test]
    public void Disassembly_in_asm_format_assembles_back_to_the_same_bytes()
    {
        using var host = Host();
        // Documented and undocumented opcodes, and an absolute operand in page zero.
        Ok(host, "mem_write", "{\"address\":\"$C000\",\"hex\":\"A9 01 8D 20 D0 AD 12 00 A7 10 0B 22 EA 1A 9C 34 12 6C FE FF 60\"}");
        string asm = Ok(host, "disassemble", "{\"address\":\"$C000\",\"to\":\"$C014\",\"format\":\"asm\"}");
        var result = Tedd.Commodore.Assembler.CommodoreAssembler.Assemble(asm);
        byte[] expected = host.Machine.Ram.AsSpan(0xC000, 21).ToArray();
        Assert.That(result.Origin, Is.EqualTo(0xC000));
        Assert.That(result.Bytes, Is.EqualTo(expected), asm);
    }

    [Test]
    public void Mcp_server_answers_initialize_list_and_call()
    {
        using var host = Host();
        var server = new McpServer(host);
        using (var init = JsonDocument.Parse(server.HandleMessage("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}}}")!))
        {
            var result = init.RootElement.GetProperty("result");
            Assert.That(result.GetProperty("protocolVersion").GetString(), Is.EqualTo("2025-06-18"));
            Assert.That(result.GetProperty("capabilities").TryGetProperty("tools", out _), Is.True);
        }
        Assert.That(server.HandleMessage("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"), Is.Null);
        using (var list = JsonDocument.Parse(server.HandleMessage("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}")!))
        {
            var tools = list.RootElement.GetProperty("result").GetProperty("tools");
            Assert.That(tools.GetArrayLength(), Is.EqualTo(host.Tools.Count));
            foreach (var tool in tools.EnumerateArray())
            {
                Assert.That(tool.GetProperty("name").GetString(), Does.Match("^[a-z_]+$"));
                Assert.That(tool.GetProperty("inputSchema").GetProperty("type").GetString(), Is.EqualTo("object"));
            }
        }
        using (var call = JsonDocument.Parse(server.HandleMessage("{\"jsonrpc\":\"2.0\",\"id\":\"x\",\"method\":\"tools/call\",\"params\":{\"name\":\"screenshot\",\"arguments\":{}}}")!))
        {
            Assert.That(call.RootElement.GetProperty("id").GetString(), Is.EqualTo("x"));
            var content = call.RootElement.GetProperty("result").GetProperty("content");
            Assert.That(content[0].GetProperty("type").GetString(), Is.EqualTo("text"));
            Assert.That(content[1].GetProperty("type").GetString(), Is.EqualTo("image"));
            Assert.That(content[1].GetProperty("mimeType").GetString(), Is.EqualTo("image/png"));
        }
        using (var unknown = JsonDocument.Parse(server.HandleMessage("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"nope\"}")!))
            Assert.That(unknown.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32601));
        using (var bad = JsonDocument.Parse(server.HandleMessage("{not json")!))
            Assert.That(bad.RootElement.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32700));
    }

    [Test]
    public void Stdio_transport_answers_line_by_line()
    {
        using var host = Host();
        var input = new StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}\n\n{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}\n");
        var output = new StringWriter { NewLine = "\n" };
        StdioTransport.Run(new McpServer(host), input, output);
        string[] lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines, Has.Length.EqualTo(2));
        Assert.That(lines[1], Does.Contain("\"id\":2"));
    }

    [Test]
    public void A_live_machine_stops_at_a_breakpoint_and_resumes()
    {
        var session = new EmulatorSession(Roms(), attachDrive: false) { Warp = true };
        using var runner = new EmulatorRunner(session);
        using var host = new DevToolsHost(session, runner);
        runner.Start();
        Ok(host, "assemble", "{\"source\":\"* = $C000\\nloop: inc $0400\\n jmp loop\\n\"}");
        Ok(host, "pause");
        Assert.That(host.Stopped, Is.True);
        Ok(host, "cpu_set", "{\"pc\":\"$C000\"}");
        Ok(host, "break_set", "{\"kind\":\"write\",\"address\":\"$0400\",\"value\":5}");
        Ok(host, "resume");
        string text = Ok(host, "wait_for_stop", "{\"timeout_ms\":20000}");
        Assert.That(text, Does.Contain("write of $05 to $0400"));
        Assert.That(host.Stopped, Is.True);
        Assert.That(session.Machine.Ram[0x0400], Is.EqualTo(5));
        Ok(host, "break_clear");
        Ok(host, "resume");
        Assert.That(host.Stopped, Is.False);
        Assert.That(session.FrameStep is null, Is.True, "without breakpoints the session runs its frames itself again");
    }
}
