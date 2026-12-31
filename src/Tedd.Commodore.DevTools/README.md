# Tedd.Commodore.DevTools

Debugger and AI tooling for the [Tedd.Commodore](https://github.com/tedd/Tedd.Commodore) cycle-exact
Commodore 64 / Commodore 128 emulator, as a library. It is what the `c64dev` tool
(`Tedd.Commodore.DevTools.Cli`) and the WPF and SDL2 front-ends use. Add it to a program that hosts the emulator
to give an AI agent (or your own code) control of the running machine.

* `MachineDebugger`: execution breakpoints, read/write watchpoints, raster breakpoints, runs with exact limits
  (cycles, instructions, frames, address, raster position), an instruction trace ring with every bus access, a
  cycle profile per instruction address, and a cycle-stamped log of I/O register writes (SID, VIC-II, CIA).
* `DevToolsHost`: 41 tools with JSON arguments and text/PNG results: CPU and memory access, assembly and binary
  injection, disassembly, snapshots and diffs, sprites, character sets, chip registers, keyboard and joystick,
  screenshots, cycle-exact `call` and `measure`.
* `Mcp.McpServer`, `Mcp.StdioTransport`, `Mcp.HttpTransport`: a Model Context Protocol server for those tools, with
  no dependency outside .NET.

```csharp
using Tedd.Commodore.DevTools;
using Tedd.Commodore.DevTools.Mcp;
using Tedd.Commodore.Emulator.C64;
using Tedd.Commodore.Hosting;

// Headless: the machine stands still between tool calls.
var session = new EmulatorSession(RomSet.TryLoadDefault()!, attachDrive: false);
using var tools = new DevToolsHost(session);
tools.RunUntilReady(600);
tools.Call("assemble", """{"source":"* = $C000\n inc $d020\n rts\n"}""");
Console.WriteLine(tools.Call("call", """{"address":"$C000"}""").Text);

// Live: a machine that an EmulatorRunner drives in real time, served to an agent.
using var live = new DevToolsHost(session, runner);
using var http = new HttpTransport(new McpServer(live), port: 6464);
http.Start();     // http://localhost:6464/mcp, loopback only
```

While a trace, a profile, an I/O log or a breakpoint is active, the debugger attaches a `CpuMonitor` to the CPU and
an `ExecutionGuard` to the machine, and the emulator uses its exact per-cycle path only. With all of them off,
nothing is attached and the machine runs at its normal speed.

The tools, work procedures and limits are described in the guide for agents:
https://github.com/tedd/Tedd.Commodore/blob/master/docs/AI-DEVTOOLS.md

Target framework: .NET 11. MIT license.
