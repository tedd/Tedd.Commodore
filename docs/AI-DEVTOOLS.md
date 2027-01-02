# Tedd.Commodore development tools for AI agents

This document is written for an AI agent (and for the person who sets the agent up). It tells you how to install a
cycle-exact Commodore 64 / Commodore 128 with a debugger, how to connect to it, and how to use its tools to write,
test, debug and speed up programs for those machines.

The tools are served through the Model Context Protocol (MCP). Each tool describes its own arguments in
`tools/list`; this document gives the overview, the work procedures and the limits.

* Package `Tedd.Commodore.DevTools.Cli`: the command `c64dev`, a headless machine with an MCP server.
* Package `Tedd.Commodore.DevTools`: the same tools as a .NET library, for a program that hosts the emulator.
* The WPF and SDL2 front-ends serve the same tools for the machine that runs in their window.

## 1. Set up the development environment

### 1.1 Install

Download `c64dev` (self-contained: no .NET installation is necessary), extract it and put its directory on the `PATH`,
or use the full path of the program in place of `c64dev`:

* Windows x64: https://github.com/tedd/Tedd.Commodore/releases/latest/download/c64dev-win-x64.zip
* Linux x64: https://github.com/tedd/Tedd.Commodore/releases/latest/download/c64dev-linux-x64.tar.gz

Or install the NuGet packages
[Tedd.Commodore.DevTools.Cli](https://www.nuget.org/packages/Tedd.Commodore.DevTools.Cli) and
[Tedd.Commodore.Assembler.Cli](https://www.nuget.org/packages/Tedd.Commodore.Assembler.Cli).
Necessary: the .NET 11 SDK (https://dotnet.microsoft.com/download). Windows, Linux and macOS are supported.

```
dotnet tool install -g Tedd.Commodore.DevTools.Cli
dotnet tool install -g Tedd.Commodore.Assembler.Cli
```

The first command installs `c64dev`. The second one is optional: it installs the assembler `c64asm`, which makes
`.prg` files on disk (the `assemble` tool of `c64dev` uses the same assembler internally).

From source, without the packages:

```
git clone https://github.com/tedd/Tedd.Commodore
cd Tedd.Commodore
dotnet run -c Release --project src/Tedd.Commodore.DevTools.Cli -- tools
```

### 1.2 ROM images

The machine needs ROM images. The Commodore ROMs are copyrighted and are not part of the packages.

* Free: `c64dev fetch-openroms` downloads the OpenROMs (LGPL-3.0, https://github.com/MEGA65/open-roms) into
  `~/.c64dev/roms`. They replace the C64 BASIC, KERNAL and character ROM. Machine code programs run correctly.
  The KERNAL and BASIC entry points and the screen messages are not those of the Commodore ROMs, and there is no
  1541 ROM: the machine has no disk drive, and programs are loaded with `machine_load`.
* Original: put the Commodore ROM images in one directory and give it with `--roms <directory>` or the `C64_ROMS`
  environment variable (`C128_ROMS` for the C128). File names as published at
  https://www.zimmers.net/anonftp/pub/cbm/firmware/computers/ are found automatically (`basic.901226-01.bin`,
  `kernal.901227-03.bin`, `characters.901225-01.bin`, `1541-II.251968-03.bin`, and for the C128
  `basic-4000.318018-04.bin`, `basic-8000.318019-04.bin`, `kernal.318020-05.bin`, `characters.390059-01.bin`), and
  also `basic.bin`, `kernal.bin`, `chargen.bin`.

No ROM images at all: the option `--no-roms` (see 1.4).

The search order is: `--roms`, then `C64_ROMS` / `C128_ROMS`, then the directory of the program and the current
directory (each also with a `roms` sub-directory, and the same in their parent directories), then `~/.c64dev/roms`.
The C128 and the 1541 disk drive need the original ROMs. `machine_status` shows which ROM files are in use.

### 1.3 Connect an MCP client

Headless machine, started by the client (standard input/output):

```
claude mcp add c64dev -- c64dev mcp
claude mcp add c128dev -- c64dev mcp --machine c128
```

The same for a client that uses a JSON configuration (Claude Desktop, Cursor, VS Code and others):

```json
{
  "mcpServers": {
    "c64dev": { "command": "c64dev", "args": ["mcp", "--roms", "/path/to/roms"] }
  }
}
```

A machine that you can see (a window with picture and sound, which the person can also use):

```
Tedd.Commodore.Sdl --mcp-port 6464          (SDL2 front-end, Windows/Linux/macOS)
Tedd.Commodore.GUI --mcp-port 6464          (WPF front-end; or Tools > AI Developer Tools Server (MCP))
claude mcp add --transport http c64 http://localhost:6464/mcp
```

Downloads of the front-ends:
[WPF, Windows x64](https://github.com/tedd/Tedd.Commodore/releases/latest/download/Tedd.Commodore-win-x64.zip),
[SDL2, Windows x64](https://github.com/tedd/Tedd.Commodore/releases/latest/download/Tedd.Commodore-sdl-win-x64.zip),
[SDL2, Linux x64](https://github.com/tedd/Tedd.Commodore/releases/latest/download/Tedd.Commodore-sdl-linux-x64.tar.gz).

A headless machine as an HTTP server: `c64dev serve --port 6464`.

The HTTP server listens on the loopback interface only and refuses requests that carry an `Origin` header of a web
page. It has no authentication: every program on the computer can use it while it runs.

### 1.4 Without MCP

Each tool can be called from a shell. This is useful in scripts and for a client that has no MCP support.

```
c64dev tools                                         list the tools and their arguments
c64dev call screen_text                              boot, call one tool, print the result
c64dev call assemble '{"path":"demo.asm","set_pc":true}' --out shots
c64dev script session.txt --out shots                one machine, many calls: a line is "<tool> <json>"
curl -X POST http://localhost:6464/tools/screen_text -d '{}'        with "c64dev serve"
```

`call` starts a new machine each time. Use `script` (or the HTTP server) when calls must share one machine.

Options of `c64dev`: `--machine c64|c128`, `--roms <dir>`, `--ntsc`, `--no-drive`, `--80` (C128: 80-column screen),
`--load <file>` (`--no-run`), `--no-boot` (do not run to the READY prompt), `--out <dir>` (save returned images),
`--no-roms` (a C64 with empty ROMs; implies `--no-boot` and `--no-drive`), `--coprocessor-limits <MHz>,<MiB>,<cores>`
(the largest cartridge co-processor that is accepted; default `240,64,2`).

`--no-roms` needs no ROM images. Use it for machine code that calls no ROM routine and does not read the character
ROM, and in build scripts and build pipelines that only assemble and write media (`assemble`, `file_create`). The
reset routine of this machine starts a cartridge that has the `CBM80` signature; without one the CPU stays in a
loop until you set the program counter.

## 2. How the machine behaves

**Headless machine (`c64dev`).** The machine stands still between tool calls. It advances only when you call `run`,
`step`, `call`, `measure`, `key` (tap) or `machine_reset`. All results are deterministic: the same calls give the
same cycle counts. At the start the machine has run to the BASIC READY prompt.

**Live machine (a front-end).** The machine runs in real time. `pause` stops it at an instruction boundary;
`resume` lets it run again. A breakpoint stops it; `wait_for_stop` waits for that. Tools that change the CPU or step
need a stopped machine and tell you so. Tools that read (memory, screen, chips) work while it runs.

**Time.** One system cycle is one cycle of the 1 MHz clock (PAL: 63 cycles per raster line, 312 lines, 19656 cycles
per frame; NTSC: 65 x 263 = 17095). In each system cycle the CPU does one bus access, or it waits because the
VIC-II holds the bus (BA low: bad lines and sprite data fetches). The tools report both: *CPU bus cycles* (the
cycle count from the opcode table plus page-crossing and branch penalties) and *cycles stolen by the VIC-II*.
Their sum is the real time.

**Addresses.** An address argument is a number or a string: `"$C000"`, `"0xC000"`, `"%1010"`, decimal, or a symbol
name, or a sum of these (`"table+3"`, `"$C000-1"`). `assemble` adds its labels to the symbol table; with
`"listing":false` it returns only the summary, which is the correct selection for a large program. `"pc"` and `"sp"` are the current program counter and the
address of the stack pointer.

**Memory spaces.** `cpu` (default) is what the CPU sees with the current banking; a write goes through the bus, so
a write to `$D000-$DFFF` reaches the I/O chips when I/O is banked in. `ram` is the RAM under ROM and I/O (C128:
`$00000-$1FFFF`, bank 1 from `$10000`). Also: `ram1` (C128 bank 1), `color`, `vic` (the 16 KiB the VIC-II sees),
`vdc` (C128 80-column RAM), `basic`, `kernal`, `chargen` (ROM, read-only), `drive` (the 1541's memory).

## 3. The tools

| Tool | Function |
|---|---|
| `machine_status` | Model, run state, last stop reason, CPU, raster position, banking, media, debug features. Call this first. |
| `machine_reset` | Soft or hard reset; on a stopped machine then runs to the READY prompt. |
| `machine_load` | Load `.prg/.p00/.t64` into RAM, insert a `.d64`, plug in a `.crt`; optionally start it. |
| `run` | Run to a limit (frames, cycles, instructions, `until_pc`, raster line) or to a breakpoint. Reports exact cycles. |
| `step` | `into`, `over`, `out`, `cycle`, `line`, `frame`. Returns each instruction with cycles and memory changes. |
| `pause`, `resume`, `wait_for_stop` | Freeze and continue a live machine. |
| `file_create` | Write a PRG, a D64 disk image, a T64 tape container or a CRT cartridge image from assembly source, a memory range, hex bytes or a file; optional BASIC `SYS` line; optionally attach it. |
| `coprocessor` | The cartridge co-processor, a RISC-V microcontroller (RV32IMA, default 240 MHz, 64 MiB, 2 cores) that runs locked to the C64 clock: `attach` with firmware from RISC-V assembly, a binary or an ELF file; `status`; `mem_read`, `mem_write`, `assemble`, `disassemble` on its RAM; `set`, `step`, `start`, `stop`, `console`, `map`, `limits`. See [COPROCESSOR.md](COPROCESSOR.md). |
| `cartridge` | The device in the expansion port: `status` names it with its lines and buttons; `press` (`button`, `hold_cycles`), `hold` and `release` operate a button: the freeze and reset buttons of Action Replay, Final Cartridge I / III and Super Snapshot V5, or the buttons that a co-processor cartridge file names. A freeze button asserts NMI, thus run the machine afterwards. |
| `state` | Machine snapshots (save states): `save` the complete machine under a name and/or to a file, `load` it again, `list`, `drop`. |
| `call` | Call a subroutine as JSR does, run to its RTS, report exact cycles and returned registers. |
| `measure` | Count cycles between two addresses as the program reaches them; many passes give minimum, maximum, average. |
| `clock_set` | PAL/NTSC, a custom CPU frequency, warp. |
| `cpu_get`, `cpu_set` | Registers, flags, program counter (the execution pointer), stack, interrupt lines. |
| `mem_read` | Hex dump, `.byte` lines, text, plain hex, base64. |
| `mem_write`, `mem_fill` | Binary injection: hex text, byte array, text (PETSCII or screen codes), base64. |
| `mem_search` | Byte pattern with `??` wildcards, or text. |
| `mem_snapshot` | `take` a copy, run code, `diff`: every changed byte as old -> new (or as `.byte` lines with the old bytes as comment). |
| `mem_load`, `mem_save` | Files on the host: raw or PRG. |
| `disassemble` | Listing, or source text that assembles back to the same bytes. Undocumented opcodes included. |
| `assemble` | Assemble source text and inject it into RAM. Labels become symbols. Can also write a `.prg`. |
| `symbols` | The symbol table: list, add, remove, load a VICE label file. |
| `break_set`, `break_list`, `break_clear` | Execution breakpoints, read/write watchpoints (optionally for one value), raster line/cycle breakpoints, hit counts, ignore counts, temporary breakpoints. |
| `trace` | Ring buffer of executed instructions, returned as assembly source with cycles, memory before -> after, registers and raster position. |
| `profile` | Cycles per instruction address or per routine: where the time of a frame goes. |
| `io_trace` | Cycle-stamped log of writes to the SID (default), VIC-II, CIAs or any I/O range, with register names and decoded values. Also as LDA/STA source or CSV. |
| `screenshot` | The picture as PNG (VIC-II or the C128's VDC), returned as an image. |
| `screen_text` | The text screen as text. The fastest way to read program output. |
| `sprite_get`, `sprite_set` | Sprite registers, data pointers and the 63 shape bytes (also as text rows or a picture). |
| `charset_get`, `charset_set` | The character set in use; copy the ROM set to RAM, change character shapes. |
| `chip_get`, `chip_set` | All registers and the internal state of VIC-II, SID, CIA 1/2, C128 MMU and VDC, the processor port; write any register. |
| `type_text`, `key`, `joystick` | Keyboard buffer text, keys of the keyboard matrix, joystick state. |

## 4. Work procedures

### 4.1 Write code, run it, read the result

```
assemble      {"source": "* = $C000\nstart: lda #$05\n sta $d020\n rts\n"}
call          {"address": "start"}
chip_get      {"chip": "vic"}
screenshot    {}
```

`assemble` returns the listing with addresses and bytes. `call` runs the routine and returns:

```
Subroutine $C000 (start) returned.
Cycles: 12 system cycles = 12 CPU bus cycles + 0 stolen by the VIC-II; 3 instructions, 0 interrupt(s)
```

For a complete program, load the `.prg` with `machine_load` (`run: true` types RUN or SYS), then `run {"frames": 50}`
and read `screen_text` or `screenshot`. To give input, use `type_text` (BASIC and KERNAL input), `key` (programs that
scan the keyboard matrix) and `joystick`, each followed by `run`.

### 4.2 Find a defect

1. `break_set {"address": "label"}` or a watchpoint: `break_set {"kind": "write", "address": "$D020"}`.
   A watchpoint with `"value"` stops only for that byte value.
2. `run {}` stops at the first hit and names it: `breakpoint 1: write of $05 to $D020 (was $0E)`.
3. `step {"count": 10}` returns each instruction that ran. `step {"mode": "over"}` runs a JSR as one step,
   `step {"mode": "out"}` runs to the return of the current subroutine.
4. To see what happened before a stop, start the trace first: `trace {"action": "start"}`, run, then
   `trace {"action": "get", "count": 50}`.
5. To see what a piece of code changed: `mem_snapshot {"action": "take"}`, run it, `mem_snapshot {"action": "diff"}`.

A trace line is assembly source. The comment holds the address, the bytes, the cycles, each write as
`W address: old -> new`, the value read, the registers after the instruction and the raster position:

```
loop:
        INC $D020         ; C002  EE 20 D0  6cy | W $D020: $FF -> $00 | R $D020 = $FF | A=00 X=00 Y=0A SP=F1 nv-bdIZc | L0 C13
        LDA $0400,X       ; C005  BD 00 04  4cy | R $0400 = $20 | A=20 X=00 Y=0A SP=F1 nv-bdIzc | L0 C19
        STA $0500,X       ; C008  9D 00 05  5cy | W $0500: $20 -> $20 | A=20 X=00 Y=0A SP=F1 nv-bdIzc | L0 C23
        BNE $C002         ; C012  D0 EE     3cy | A=20 X=01 Y=0A SP=F1 Nv-bdIzc | L0 C44
```

`5cy+3ba` means 5 CPU bus cycles and 3 cycles in which the VIC-II held the CPU.

### 4.3 Make code faster

1. Measure first. `call` gives the cost of one routine. `measure {"start": "a", "end": "b", "runs": 50}` gives the
   cost of a code section inside the running program, with minimum, maximum and average (the difference comes from
   bad lines, sprites and interrupts).
2. `profile {"action": "start"}`, `run {"frames": 50}`, `profile {"action": "report"}` lists the instructions that
   cost the most cycles. `"by": "routine"` sums per symbol. The report also gives the cycles in interrupt entries.
3. Read the `trace` of the hot loop: each line shows the cycles of that instruction. Look for a page crossing on an
   indexed access (`LDA $10FF,X` takes 5 cycles instead of 4), a taken branch that crosses a page (4 instead of 3),
   absolute addressing where the zero page is possible, and read-modify-write instructions on I/O registers.
4. Change the code (`assemble` again at the same origin, or `mem_write` to patch bytes), and measure again.
5. Cycles stolen by the VIC-II are not a property of your code but of where on the screen it runs. A raster
   breakpoint (`break_set {"kind": "raster", "line": 51, "cycle": 10}`) and `step {"mode": "cycle"}` let you
   examine raster-timed code cycle for cycle. `chip_get {"chip": "vic"}` shows bad line state and sprite DMA.

On a C128, the 2 MHz mode (`$D030` bit 0) gives the CPU two bus cycles per system cycle: a routine of 507 CPU bus
cycles then takes 254 system cycles, and the tools report both numbers. An access to another memory bank takes the
same number of cycles as any other access; the cost of banking is the code that switches the configuration (for
example `STA $FF00`), which the trace and the profile show like all other code.

### 4.4 Sound

`io_trace {"action": "start", "chip": "sid"}`, run the player for some frames, then `io_trace {"action": "get"}`:

```
       cycle  frame line cy  addr  = val (was)  register / meaning / writer
     2142511    109    0  8  $D404 = $41 ($00)  SID V1 CONTROL: GATE PULSE  [pc $C002]
     2142517    109    0 14  $D418 = $0F ($00)  SID MODE/VOLUME: volume 15  [pc $C007]
```

`"format": "asm"` returns the same writes as LDA/STA source with the cycle distance between them, and `"csv"`
returns a table. `chip_get {"chip": "sid"}` shows the registers and the internal envelope and oscillator state.
A headless machine makes no sound; use a front-end to hear it.

### 4.5 Graphics data

* Sprites: `sprite_get {"sprite": 0}` shows registers and shape. `sprite_set` changes position, colours, flags, the
  data pointer and the shape (`rows`: 21 text rows of 24 characters, `.` is transparent).
* Characters: the power-on character set is in ROM. `charset_set {"copy_rom_to": "$3000"}` copies it to RAM and
  points `$D018` at it; then `charset_set {"char": 1, "rows": [...]}` changes a character.
* VIC bank, screen address and character set address: `chip_get {"chip": "vic"}` and `charset_get`.
* All other peripheral state: `chip_set {"chip": "cia1", "register": 14, "value": 0}` writes a register as the CPU
  would, independent of the banking.

## 5. Rules and limits

* A screenshot of a stopped machine shows the current frame down to the raster position and the previous frame
  below it. Use `step {"mode": "frame"}` first when you need a complete frame.
* `type_text` puts text into the KERNAL keyboard buffer. The machine must run before the text appears.
* Breakpoints and watchpoints use CPU addresses and ignore the banking. A watchpoint stops after the instruction
  that made the access; an execution breakpoint stops before the instruction.
* `step out` stops when the stack pointer has risen by two. Code that changes the stack by hand can mislead it.
* While trace, profile, I/O log or breakpoints are active, the emulator uses its exact per-cycle path only, which is
  slower than its normal speed. Stop the features that you do not use.
* The Z80 of the C128 (CP/M) is not traced and has no breakpoints.
* The machine can stop only between system cycles. While the CPU runs faster than the system clock (C128 2 MHz
  mode, a custom frequency), an instruction boundary can fall inside a system cycle: a stop is then reported one
  CPU cycle into the next instruction, and the report says so. `call` and `measure` stay exact.
* "Memory before" of a write is the byte that the write replaces: the RAM under a ROM, and for a write-only SID
  register the value last written.
* Chip registers can be written; the internal counters of a chip (for example a CIA timer's current value, the SID
  envelope level) can be read but not set directly.
* ROM spaces are read-only.
* A machine snapshot (`state`) holds the complete machine down to the cycle inside an instruction: RAM, all chips,
  the disk drive with its disk, cartridge hardware. It holds no ROM images, only their checksums: load it into a
  machine of the same model with the same ROMs. A snapshot file belongs to the emulator version that wrote it; a
  later version can refuse it. Breakpoints, symbols, trace and profile are not part of a snapshot.
  Save once after the program has loaded and load before each experiment: each run then starts from the same cycle.
* `file_create` writes normal cartridges (CRT hardware type 0: 8K, 16K, Ultimax), with `hardware` cartridges with
  bank switching in 8K banks (`magicdesk`, `ocean`, `c64gs`; the content is bank 0, each `.prg` of `files` one more
  bank) and, with the `rv_` arguments, co-processor cartridges (a private hardware type that only this emulator
  reads).
* `machine_load` reads standard `.crt` files of these hardware types: normal (0), Action Replay (1), Final Cartridge III (3), Simons' BASIC (4), Ocean (5), Fun Play / Power Play (7), Super Games (8), Epyx FastLoad (10), Rex Utility (12), Final Cartridge I (13, with its freeze button), C64 Game System / System 3 (15), Warp Speed (16), Dinamic (17), Zaxxon (18), Magic Desk / Domark / HES Australia (19), Super Snapshot V5 (20), Comal-80 (21), EasyFlash (32), RGCD (57), GMod2 (60) and Magic Desk 16K (85).
  Flash memory is read-only and GMod2 has no EEPROM. The freeze and reset buttons are in the `cartridge` tool.
  Other freezer cartridges (Atomic Power, Retro Replay and similar) and other types are refused with a message
  that lists the supported types. The T64 format is a tape
  container, not the tape signal: the emulator has no datasette and no `.tap` support.
* `path` arguments name files on the computer where the tool server runs.
* The trace ring holds 65536 instructions by default; set `capacity` when you need more.

## 6. Use the tools from .NET

```csharp
using Tedd.Commodore.DevTools;
using Tedd.Commodore.DevTools.Mcp;

var session = new EmulatorSession(RomSet.TryLoadDefault()!, attachDrive: false);
using var tools = new DevToolsHost(session);            // headless: the machine stands still between calls
tools.RunUntilReady(600);
ToolResult result = tools.Call("assemble", """{"source":"* = $C000\n inc $d020\n rts\n"}""");
Console.WriteLine(tools.Call("call", """{"address":"$C000"}""").Text);

// A live machine: give the runner too. Then serve it to an agent.
using var live = new DevToolsHost(session, runner);
using var http = new HttpTransport(new McpServer(live), port: 6464);
http.Start();                                           // http://localhost:6464/mcp
```

`MachineDebugger` (property `DevToolsHost.Debugger`) is the engine below the tools: breakpoints, the trace ring, the
profile counters and the I/O log, for programs that want the data and not the text.
