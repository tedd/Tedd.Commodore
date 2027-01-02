# c64dev - a Commodore 64 / 128 with a debugger for AI agents

`c64dev` runs a headless, cycle-exact Commodore 64 or Commodore 128 (the
[Tedd.Commodore](https://github.com/tedd/Tedd.Commodore) emulator) and serves it as a
[Model Context Protocol](https://modelcontextprotocol.io) (MCP) server. An AI agent can then write, run, debug and
optimise programs for these machines: assemble and inject code, set breakpoints and watchpoints, single-step, read
an instruction trace in assembly syntax with memory before and after, measure code to the exact cycle, profile a
frame, log SID/VIC-II/CIA register writes, change memory, sprites, character sets and chip registers, type on the
keyboard, and take screenshots.

## Install

Self-contained downloads (no .NET installation is necessary):
[c64dev-win-x64.zip](https://github.com/tedd/Tedd.Commodore/releases/latest/download/c64dev-win-x64.zip),
[c64dev-linux-x64.tar.gz](https://github.com/tedd/Tedd.Commodore/releases/latest/download/c64dev-linux-x64.tar.gz).

Or as a .NET tool. Necessary: the .NET 11 SDK.

```
dotnet tool install -g Tedd.Commodore.DevTools.Cli
c64dev fetch-openroms
```

`fetch-openroms` downloads the free OpenROMs (LGPL-3.0) into `~/.c64dev/roms`. To use original Commodore ROM
images (necessary for the C128 and for the 1541 disk drive), put them in a directory and give `--roms <directory>`
or set `C64_ROMS` / `C128_ROMS`.

## Connect an agent

```
claude mcp add c64dev -- c64dev mcp
```

or, for a client with a JSON configuration:

```json
{ "mcpServers": { "c64dev": { "command": "c64dev", "args": ["mcp"] } } }
```

`c64dev serve --port 6464` serves the same tools at `http://localhost:6464/mcp` (loopback only, no authentication),
with plain HTTP endpoints `GET /tools` and `POST /tools/<name>` for clients without MCP.

## Commands

```
c64dev mcp [options]                 MCP server on standard input/output
c64dev serve [--port 6464] [options] MCP server on http://localhost:<port>/mcp
c64dev call <tool> [json] [options]  boot a machine, call one tool, print the result
c64dev script <file> [options]       call tools from a file: one per line, "<tool> <json arguments>"
c64dev tools                         list the tools with their arguments
c64dev fetch-openroms [directory]    download the OpenROMs C64 ROM images

--machine c64|c128   --roms <dir>   --ntsc   --no-drive   --80   --load <file>   --no-run   --no-boot   --no-roms   --coprocessor-limits <MHz>,<MiB>,<cores>   --out <dir>
```

## Example

```
$ c64dev script demo.txt
--- assemble {"source":"* = $C000\nstart: ldx #0\nloop: inc $d020\n inx\n cpx #3\n bne loop\n rts\n"}
Injected 11 byte(s) at $C000-$C00A
--- call {"address":"start","sei":true}
Subroutine $C000 (start) returned.
Cycles: 46 system cycles = 46 CPU bus cycles + 0 stolen by the VIC-II; 14 instructions, 0 interrupt(s)
```

## Tools

`machine_status`, `machine_reset`, `machine_load`, `run`, `step`, `pause`, `resume`, `wait_for_stop`, `call`,
`measure`, `clock_set`, `cpu_get`, `cpu_set`, `mem_read`, `mem_write`, `mem_fill`, `mem_search`, `mem_snapshot`,
`mem_load`, `mem_save`, `disassemble`, `assemble`, `symbols`, `break_set`, `break_list`, `break_clear`, `trace`,
`profile`, `io_trace`, `screenshot`, `screen_text`, `sprite_get`, `sprite_set`, `charset_get`, `charset_set`,
`chip_get`, `chip_set`, `type_text`, `key`, `joystick`.

The guide for agents, with work procedures and limits:
https://github.com/tedd/Tedd.Commodore/blob/master/docs/AI-DEVTOOLS.md
(also at https://tedd.no/Tedd.Commodore/ai-devtools.md).

MIT license. The package contains no ROM images.
