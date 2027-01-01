using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Tedd.Commodore.Emulator.Cpu;
using Tedd.Commodore.Emulator.Machines;

namespace Tedd.Commodore.DevTools;

public sealed partial class DevToolsHost
{
    private void RegisterRunTools()
    {
        Add("machine_status",
            "Overview of the machine: model, video standard, run state and why it last stopped, CPU registers and the next instruction, raster position, memory configuration, attached media and which debug features are on. Call this first.",
            Schema(), _ => ToolResult.FromText(StatusText()));

        Add("machine_reset",
            "Resets the machine. A hard reset also clears RAM (power cycle). On a stopped machine it then runs until the BASIC READY prompt unless wait_ready is false.",
            Schema().Bool("hard", "Power cycle: RAM is cleared too. Default false.")
                    .Bool("wait_ready", "Run until BASIC shows READY (at most 10 seconds of machine time). Default true on a stopped machine."),
            MachineReset);

        Add("machine_load",
            "Loads a file into the machine: .prg/.p00/.t64 programs are injected into RAM as LOAD would do it, .d64 disks are inserted into drive 8, .crt/.bin cartridges are plugged in (resets; .crt: normal cartridges and the bank switching types Ocean, Magic Desk, EasyFlash, C64 Game System, Epyx FastLoad and others, an unsupported hardware type gives an error with the list). With run=true a program is started with RUN (BASIC start address) or SYS (machine code); on a stopped machine call 'run' afterwards to let that happen.",
            Schema().String("path", "File on the computer the tool server runs on.")
                    .String("base64", "The file content as base64, instead of path.")
                    .String("name", "File name (with extension) when base64 is used. Default program.prg.")
                    .Bool("run", "Start it (RUN / SYS, or LOAD\"*\",8,1 + RUN for a disk). Default true."),
            MachineLoad);

        Add("run",
            "Runs the machine until the first of the given limits or a breakpoint/watchpoint. Without any limit it runs until a breakpoint (or max_cycles). Returns why it stopped, the exact number of system cycles, CPU bus cycles, cycles stolen by the VIC-II (BA), instructions and interrupts, and the CPU state.",
            Schema().Int("frames", "Stop after this many completed video frames.")
                    .Int("cycles", "Stop after this many system cycles (PAL: 63 per line, 19656 per frame).")
                    .Int("instructions", "Stop after this many instructions.")
                    .Address("until_pc", "Stop before the instruction at this address executes.")
                    .Int("until_line", "Stop when the raster beam reaches this line.")
                    .Int("until_line_cycle", "With until_line: the cycle within the line (0-62 PAL). Default: start of the line.")
                    .Int("max_cycles", "Safety limit in system cycles. Default 50,000,000 (about 50 seconds of machine time)."),
            Run);

        Add("step",
            "Single stepping. mode 'into' executes one instruction (an interrupt sequence counts as one); 'over' treats JSR as one step; 'out' runs until the current subroutine returns (until the stack pointer has risen by two, at most 5,000,000 cycles); 'cycle' advances single system cycles; 'line' runs to the start of the next raster line; 'frame' completes the current frame. For into/over each executed instruction is returned as a line of assembly with its cycle count and the memory it changed.",
            Schema().Enum("mode", "Default into.", new[] { "into", "over", "out", "cycle", "line", "frame" })
                    .Int("count", "How many steps. Default 1."),
            Step);

        Add("pause",
            "Stops a live machine at the next instruction boundary so that it can be inspected and stepped. A headless machine always stands still between tool calls.",
            Schema(), Pause);

        Add("resume",
            "Lets a live machine run freely again (breakpoints stay active and stop it). Not for headless machines: use 'run' there.",
            Schema(), Resume);

        Add("wait_for_stop",
            "Waits until a live machine stops at a breakpoint (or is paused), then reports why. Returns after timeout_ms when it is still running.",
            Schema().Int("timeout_ms", "Longest wait in milliseconds. Default 5000, at most 60000."),
            WaitForStop, exclusive: false);

        Add("call",
            "Calls a machine code subroutine as JSR would and runs it until its RTS, then reports the exact cycles it took and the registers it returned. Execution afterwards continues where the machine stood. Use it to test and to benchmark a routine.",
            Schema().Address("address", "Entry point of the subroutine.", required: true)
                    .Int("a", "Accumulator on entry.")
                    .Int("x", "X register on entry.")
                    .Int("y", "Y register on entry.")
                    .Bool("carry", "Carry flag on entry.")
                    .Bool("sei", "Set the interrupt disable flag for the call, so that IRQs do not disturb the measurement. Default false.")
                    .Bool("restore", "Put A, X, Y and the flags back afterwards. Default false.")
                    .Int("max_cycles", "Give up after this many system cycles. Default 5,000,000."),
            CallRoutine);

        Add("measure",
            "Cycle exact benchmark of the code between two addresses as the program itself reaches them: runs until 'start' is about to execute, then counts until 'end' is about to execute. Reports system cycles, CPU bus cycles, cycles stolen by the VIC-II (bad lines, sprite DMA) and interrupts taken; with runs > 1 also minimum, maximum and average.",
            Schema().Address("start", "Address where counting starts.", required: true)
                    .Address("end", "Address where counting stops.", required: true)
                    .Int("runs", "How many passes to measure. Default 1, at most 1000.")
                    .Int("max_cycles", "Give up when a pass (or the way to 'start') takes longer. Default 5,000,000."),
            Measure);

        Add("clock_set",
            "Changes how the machine is clocked: video standard (changes the cycles per line and lines per frame), a custom CPU frequency for speed experiments, and warp for a live machine.",
            Schema().Enum("standard", "Video standard.", new[] { "pal", "ntsc" })
                    .Number("mhz", "Custom CPU frequency in MHz; 0 returns to the standard frequency.")
                    .Enum("scaling", "What a custom frequency scales: only the CPU, or the whole machine.", new[] { "cpu", "machine" })
                    .Bool("warp", "Live machine: run as fast as the host can."),
            ClockSet);
    }

    private string StatusText()
    {
        var sb = new StringBuilder();
        var machine = Machine;
        sb.Append("Machine: ").Append(machine.Model).Append(' ').Append(machine.VideoStandard.ToString().ToUpperInvariant())
          .Append(" (").Append(machine.Vic.CurrentCyclesPerLine).Append(" cycles/line, ").Append(machine.Vic.CurrentLinesPerFrame).Append(" lines, ")
          .Append(machine.CurrentCyclesPerFrame).Append(" cycles/frame), CPU ").Append(machine.FrequencyMhz.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)).Append(" MHz");
        if (machine.UseCustomFrequency) sb.Append(" (custom, scaling ").Append(machine.ClockScalingMode).Append(')');
        sb.Append('\n');
        sb.Append("Host: ").Append(Headless ? "headless (the machine advances only through run/step/call/measure)" : "live front-end").Append('\n');
        sb.Append("State: ").Append(Stopped ? "stopped" : "running");
        if (Debugger.LastStopReason != StopReason.None) sb.Append(" - last stop: ").Append(Debugger.LastStopDescription);
        sb.Append('\n');
        sb.Append("Time: cycle ").Append(Num(machine.Cycles)).Append(", frame ").Append(Num(machine.Frames)).Append(", raster ").Append(RasterText()).Append('\n');
        sb.Append("CPU: ").Append(CpuLine()).Append('\n');
        sb.Append("Memory: ").Append(MemoryConfigText()).Append('\n');
        sb.Append("ROMs: ").Append(Session.RomDescription).Append('\n');
        if (Session.MediaDescription.Length > 0) sb.Append("Media: ").Append(Session.MediaDescription).Append('\n');
        sb.Append("Drive 8: ").Append(machine.Drive is null ? "none" : "1541 attached").Append('\n');
        sb.Append("Debug: ").Append(Debugger.Breakpoints.Count).Append(" breakpoint(s), trace ").Append(Debugger.TraceEnabled ? $"on ({Debugger.TraceCount} instructions)" : "off")
          .Append(", profile ").Append(Debugger.ProfileEnabled ? "on" : "off")
          .Append(", I/O log ").Append(Debugger.IoLogEnabled ? $"on (${Debugger.IoLogFrom:X4}-${Debugger.IoLogTo:X4}, {Debugger.IoLogCount} writes)" : "off")
          .Append(", ").Append(_symbols.Count).Append(" symbol(s)\n");
        if (machine.PendingTypeAhead > 0) sb.Append("Keyboard: ").Append(machine.PendingTypeAhead).Append(" typed character(s) waiting\n");
        return sb.ToString();
    }

    private string RunSummary(in RunResult r)
    {
        var sb = new StringBuilder();
        sb.Append("Stopped: ").Append(r.Description).Append(" [").Append(r.Reason).Append("]\n");
        sb.Append("Ran: ").Append(Num(r.Cycles)).Append(" system cycles = ").Append(Num(r.CpuCycles)).Append(" CPU bus cycles + ").Append(Num(r.StallCycles))
          .Append(" stolen by the VIC-II (BA); ").Append(Num(r.Instructions)).Append(" instructions, ").Append(Num(r.Interrupts)).Append(" interrupt(s), ")
          .Append(r.Frames).Append(" frame(s) completed\n");
        sb.Append("Now: cycle ").Append(Num(Machine.Cycles)).Append(", frame ").Append(Num(Machine.Frames)).Append(", raster ").Append(RasterText()).Append('\n');
        sb.Append("CPU: ").Append(CpuLine()).Append('\n');
        return sb.ToString();
    }

    private RunResult RunCore(in RunRequest request)
    {
        TakeControl();
        var result = Debugger.Run(request);
        Present();
        return result;
    }

    private ToolResult MachineReset(ToolArgs args)
    {
        bool hard = args.Bool("hard");
        Session.Reset(hard);
        Debugger.NotifyReset();
        Cpu.InvalidateCode();
        var sb = new StringBuilder(hard ? "Hard reset done.\n" : "Reset done.\n");
        if (Stopped && args.Bool("wait_ready", true))
        {
            int frames = RunUntilReady(600);
            if (frames >= 0)
                sb.Append($"BASIC is ready after {frames} frame(s).\n");
            else if (Debugger.LastStopReason != StopReason.Frames)
                sb.Append($"The run to the READY prompt stopped early: {Debugger.LastStopDescription}.\n");
            else
                sb.Append("BASIC did not show READY within 600 frames (a cartridge or autostart program may be running).\n");
        }
        sb.Append(StatusText());
        return ToolResult.FromText(sb.ToString());
    }

    /// <summary>Runs whole frames until BASIC shows READY. Returns the number of frames, or -1 when it did not within <paramref name="maxFrames"/>.</summary>
    public int RunUntilReady(int maxFrames = 600)
    {
        int result = -1;
        Exclusive(() =>
        {
            var request = RunRequest.Create();
            request.Frames = 1;
            for (int i = 0; i < maxFrames; i++)
            {
                if (Machine.IsBasicReady() && i > 0)
                {
                    result = i;
                    return;
                }
                var r = Debugger.Run(request);
                if (r.Reason != StopReason.Frames) return;
            }
        });
        return result;
    }

    private ToolResult MachineLoad(ToolArgs args)
    {
        byte[] data;
        string name;
        if (args.Str("path") is { Length: > 0 } path)
        {
            if (!File.Exists(path)) throw new ToolException($"File not found: {path}");
            data = File.ReadAllBytes(path);
            name = Path.GetFileName(path);
        }
        else if (args.Str("base64") is { Length: > 0 } b64)
        {
            data = Convert.FromBase64String(b64);
            name = args.Str("name", "program.prg")!;
        }
        else
        {
            throw new ToolException("Give 'path' or 'base64'.");
        }
        bool run = args.Bool("run", true);
        Session.AttachAuto(data, name, run);
        Cpu.InvalidateCode();
        Debugger.NotifyReset();
        var sb = new StringBuilder();
        sb.Append("Loaded ").Append(name).Append(" (").Append(data.Length).Append(" bytes). ").Append(Session.MediaDescription).Append('\n');
        if (Stopped && run)
            sb.Append("The start command is typed into the keyboard buffer; call 'run' (for example frames=100) to let the machine execute it.\n");
        return ToolResult.FromText(sb.ToString());
    }

    private ToolResult Run(ToolArgs args)
    {
        var request = RunRequest.Create();
        request.Frames = args.Int("frames", 0);
        request.Cycles = args.Long("cycles", 0);
        request.Instructions = args.Long("instructions", 0);
        request.UntilPc = OptAddress16(args, "until_pc") ?? -1;
        request.UntilLine = args.Int("until_line", -1);
        request.UntilLineCycle = args.Int("until_line_cycle", -1);
        request.MaxCycles = args.Long("max_cycles", 0);
        if (request.UntilLine >= Machine.Vic.CurrentLinesPerFrame)
            throw new ToolException($"until_line must be 0..{Machine.Vic.CurrentLinesPerFrame - 1}");
        var result = RunCore(request);
        return ToolResult.FromText(RunSummary(result));
    }

    private ToolResult Step(ToolArgs args)
    {
        string mode = args.Str("mode", "into")!;
        int count = Math.Clamp(args.Int("count", 1), 1, 1_000_000);
        TakeControl();
        bool traced = mode is "into" or "over";
        bool ownTrace = traced && !Debugger.TraceEnabled && count <= 4096;
        if (ownTrace) Debugger.StartTrace(Math.Max(16, count + 8));
        long startTraced = Debugger.TraceTotal;

        RunResult last = default;
        long cycles = 0, cpuCycles = 0, stall = 0, instructions = 0, interrupts = 0;
        int frames = 0;
        try
        {
            if (mode is "into" or "over" or "out") RequireNoZ80("instruction stepping");
            for (int i = 0; i < count; i++)
            {
                var request = RunRequest.Create();
                switch (mode)
                {
                    case "into":
                        request.Instructions = 1;
                        break;
                    case "over":
                        if (Cpu.AtInstructionBoundary && !Cpu.InterruptPending && Machine.PeekMemory(Cpu.PC) == 0x20)
                        {
                            request.UntilPc = (ushort)(Cpu.PC + 3);
                            request.UntilSp = Cpu.S;
                        }
                        else
                        {
                            request.Instructions = 1;
                        }
                        break;
                    case "out":
                        Debugger.StepToBoundary();
                        request.UntilSp = Cpu.S;
                        request.UntilSpAbove = 2;
                        request.MaxCycles = 5_000_000;
                        break;
                    case "cycle":
                        request.Cycles = 1;
                        break;
                    case "line":
                        request.UntilLine = (Machine.Vic.RasterLine + 1) % Machine.Vic.CurrentLinesPerFrame;
                        break;
                    case "frame":
                        request.Frames = 1;
                        break;
                    default:
                        throw new ToolException($"Unknown step mode '{mode}'");
                }
                last = Debugger.Run(request);
                cycles += last.Cycles; cpuCycles += last.CpuCycles; stall += last.StallCycles;
                instructions += last.Instructions; interrupts += last.Interrupts; frames += last.Frames;
                bool expected = last.Reason is StopReason.Instructions or StopReason.UntilPc or StopReason.Cycles or StopReason.UntilRaster or StopReason.Frames;
                if (!expected) break;
            }

            var sb = new StringBuilder();
            if (traced && Debugger.TraceEnabled)
            {
                int executed = (int)Math.Min(Debugger.TraceTotal - startTraced, Debugger.TraceCount);
                int show = Math.Min(executed, 200);
                if (executed > show) sb.Append("; ... ").Append(executed - show).Append(" earlier instruction(s) not shown\n");
                AppendTrace(sb, Debugger.TraceCount - show, show, raster: true);
            }
            var total = new RunResult(last.Reason, last.Description, cycles, instructions, frames, cpuCycles, stall, interrupts);
            sb.Append(RunSummary(total));
            Present();
            return ToolResult.FromText(sb.ToString());
        }
        finally
        {
            if (ownTrace) Debugger.StopTrace();
        }
    }

    private ToolResult Pause(ToolArgs args)
    {
        if (Runner is null)
            return ToolResult.FromText("The machine is headless and stands still between tool calls.\n" + StatusText());
        Session.Paused = true;
        Debugger.StepToBoundary();
        Present();
        return ToolResult.FromText("Paused.\n" + StatusText());
    }

    private ToolResult Resume(ToolArgs args)
    {
        if (Runner is null)
            throw new ToolException("A headless machine does not run by itself. Use 'run' with frames, cycles, until_pc or a breakpoint.");
        Debugger.BeginFreeRun();
        SyncFrameControl();
        Session.Paused = false;
        Runner.Paused = false;
        return ToolResult.FromText("Running. Breakpoints stay active; use 'wait_for_stop' to wait for one, or 'pause'.");
    }

    private ToolResult WaitForStop(ToolArgs args)
    {
        int timeout = Math.Clamp(args.Int("timeout_ms", 5000), 0, 60_000);
        var clock = Stopwatch.StartNew();
        while (!Stopped && clock.ElapsedMilliseconds < timeout)
            Thread.Sleep(10);
        string text = "";
        Exclusive(() => text = (Stopped ? "" : $"Still running after {timeout} ms.\n") + StatusText());
        return ToolResult.FromText(text);
    }

    private ToolResult CallRoutine(ToolArgs args)
    {
        int address = Address16(args, "address");
        RequireNoZ80("call");
        TakeControl();
        Debugger.StepToBoundary();
        var cpu = Cpu;
        if (cpu.Jammed) throw new ToolException("The CPU is jammed. Reset the machine or set the PC with cpu_set first.");
        if (!cpu.AtInstructionBoundary) throw new ToolException(NoBoundaryMessage);

        byte a0 = cpu.A, x0 = cpu.X, y0 = cpu.Y, p0 = cpu.P, s0 = cpu.S;
        ushort pc0 = cpu.PC;
        if (args.Has("a")) cpu.A = Byte(args, "a");
        if (args.Has("x")) cpu.X = Byte(args, "x");
        if (args.Has("y")) cpu.Y = Byte(args, "y");
        if (args.OptBool("carry") is { } carry) cpu.FlagCarry = carry;
        if (args.Bool("sei")) cpu.FlagInterrupt = true;

        // What JSR does: push the address of its last byte, so that RTS continues at the instruction after it.
        ushort ret = (ushort)(pc0 - 1);
        Machine.WriteMemory((ushort)(0x100 | cpu.S), (byte)(ret >> 8));
        cpu.S--;
        Machine.WriteMemory((ushort)(0x100 | cpu.S), (byte)ret);
        cpu.S--;
        cpu.PC = (ushort)address;

        var request = RunRequest.Create();
        request.UntilPc = pc0;
        request.UntilSp = s0;
        request.MaxCycles = args.Long("max_cycles", 5_000_000);
        var result = Debugger.Run(request);

        var sb = new StringBuilder();
        bool returned = result.Reason == StopReason.UntilPc;
        sb.Append(returned ? $"Subroutine {AddressText(address)} returned.\n" : $"Subroutine {AddressText(address)} did NOT return: {result.Description} [{result.Reason}]. The stack and PC are as the routine left them.\n");
        // With two CPU cycles per system cycle (C128 2 MHz mode) the return can fall inside a system cycle: the
        // machine then stops one CPU cycle into the instruction it returned to, which is not part of the routine.
        bool inside = returned && !cpu.AtInstructionBoundary;
        long cpuCycles = result.CpuCycles - (inside ? 1 : 0), instructions = result.Instructions - (inside ? 1 : 0);
        sb.Append("Cycles: ").Append(Num(result.Cycles)).Append(" system cycles = ").Append(Num(cpuCycles)).Append(" CPU bus cycles + ").Append(Num(result.StallCycles))
          .Append(" stolen by the VIC-II; ").Append(Num(instructions)).Append(" instructions, ").Append(Num(result.Interrupts)).Append(" interrupt(s)\n");
        if (cpuCycles > result.Cycles)
            sb.Append("(The CPU ran faster than the system clock - C128 2 MHz mode or a custom frequency: more than one CPU bus cycle per system cycle.)\n");
        sb.Append("(JSR itself is not included: add 6 cycles for the caller's JSR. The RTS is included.)\n");
        sb.Append("Returned: ").Append(AsmText.Registers(cpu.A, cpu.X, cpu.Y, cpu.S, cpu.P)).Append('\n');
        if (returned && args.Bool("restore"))
        {
            cpu.A = a0; cpu.X = x0; cpu.Y = y0; cpu.P = p0;
            sb.Append("Registers and flags restored to their values before the call.\n");
        }
        else if (returned && args.Bool("sei") && (p0 & Cpu6502.FlagI) == 0)
        {
            cpu.FlagInterrupt = false;
        }
        Present();
        return ToolResult.FromText(sb.ToString());
    }

    private ToolResult Measure(ToolArgs args)
    {
        int start = Address16(args, "start");
        int end = Address16(args, "end");
        int runs = Math.Clamp(args.Int("runs", 1), 1, 1000);
        long max = args.Long("max_cycles", 5_000_000);
        RequireNoZ80("measure");
        TakeControl();
        Debugger.StepToBoundary();

        var samples = new List<RunResult>(runs);
        var sb = new StringBuilder();
        for (int i = 0; i < runs; i++)
        {
            if (Cpu.PC != start || i > 0 || !Cpu.AtInstructionBoundary)
            {
                var seek = RunRequest.Create();
                seek.UntilPc = start;
                seek.MaxCycles = max;
                var s = Debugger.Run(seek);
                if (s.Reason != StopReason.UntilPc)
                {
                    sb.Append("Pass ").Append(i + 1).Append(": 'start' ").Append(AddressText(start)).Append(" was not reached: ").Append(s.Description).Append(" [").Append(s.Reason).Append("]\n");
                    break;
                }
            }
            var request = RunRequest.Create();
            request.UntilPc = end;
            request.MaxCycles = max;
            var r = Debugger.Run(request);
            if (r.Reason != StopReason.UntilPc)
            {
                sb.Append("Pass ").Append(i + 1).Append(": 'end' ").Append(AddressText(end)).Append(" was not reached: ").Append(r.Description).Append(" [").Append(r.Reason).Append("]\n");
                break;
            }
            samples.Add(r);
        }

        if (samples.Count > 0)
        {
            sb.Append("Measured ").Append(AddressText(start)).Append(" -> ").Append(AddressText(end)).Append(", ").Append(samples.Count).Append(" pass(es)\n");
            sb.Append("pass   system cycles   CPU cycles   VIC-II stolen   instructions   interrupts\n");
            long min = long.MaxValue, maxSeen = 0, sum = 0, sumCpu = 0, sumStall = 0;
            int shown = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                var r = samples[i];
                min = Math.Min(min, r.Cycles);
                maxSeen = Math.Max(maxSeen, r.Cycles);
                sum += r.Cycles; sumCpu += r.CpuCycles; sumStall += r.StallCycles;
                if (shown++ < 40)
                    sb.Append($"{i + 1,4}   {r.Cycles,13}   {r.CpuCycles,10}   {r.StallCycles,13}   {r.Instructions,12}   {r.Interrupts,10}\n");
            }
            if (samples.Count > 40) sb.Append("  ... (").Append(samples.Count - 40).Append(" more passes not listed)\n");
            if (samples.Count > 1)
            {
                double n = samples.Count;
                sb.Append(System.FormattableString.Invariant($"system cycles: min {min}, max {maxSeen}, average {sum / n:0.##}; CPU cycles average {sumCpu / n:0.##}; VIC-II stolen average {sumStall / n:0.##}\n"));
            }
            sb.Append("System cycles = CPU bus cycles + cycles the VIC-II halted the CPU (bad lines, sprite DMA). Interrupt handlers that ran in between are included; a frame has ")
              .Append(Machine.CurrentCyclesPerFrame).Append(" cycles.\n");
        }
        sb.Append("CPU: ").Append(CpuLine()).Append('\n');
        Present();
        return ToolResult.FromText(sb.ToString());
    }

    private ToolResult ClockSet(ToolArgs args)
    {
        if (args.Str("standard") is { } standard)
            Session.VideoStandard = standard.Equals("ntsc", StringComparison.OrdinalIgnoreCase) ? VideoStandard.Ntsc : VideoStandard.Pal;
        if (args.Str("scaling") is { } scaling)
            Session.ClockScalingMode = scaling.StartsWith("m", StringComparison.OrdinalIgnoreCase) ? ClockScalingMode.WholeMachine : ClockScalingMode.CpuOnly;
        if (args.OptDouble("mhz") is { } mhz)
        {
            if (mhz <= 0)
            {
                Session.UseCustomFrequency = false;
            }
            else
            {
                Session.CustomFrequencyMhz = mhz;
                Session.UseCustomFrequency = true;
            }
        }
        if (args.OptBool("warp") is { } warp) Session.Warp = warp;
        return ToolResult.FromText(StatusText());
    }
}
