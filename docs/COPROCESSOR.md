# The cartridge co-processor

A cartridge can hold more than ROM. This emulator has a cartridge with its own processor: a RISC-V microcontroller
that runs beside the 6510 and talks to it through the expansion port. The model is a board that a hobbyist can
build: one ESP32 class module, some level shifters and address decoding logic.

| | Default and default limit | |
|---|---|---|
| Processor | RV32IMA, machine mode | 32 bit RISC-V: integer, multiply/divide, atomics, CSR instructions, WFI. No compressed instructions, no floating point. |
| Clock | 240 MHz | One instruction for each clock period and core. |
| RAM | 64 MiB | A multiple of 64 KiB. The address space starts at 0. |
| Cores | 2 | Core 0 starts at reset. It starts the others. |

The limits are configurable: `CoprocessorLimits` in .NET, `c64dev --coprocessor-limits <MHz>,<MiB>,<cores>` and the
`limits` action of the `coprocessor` tool. A cartridge file that asks for more than the limits is refused.

What the cartridge can do to the C64 is what such a board can do on the expansion port, and no more:

* registers in I/O 1 (`$DE00-$DE3F`);
* a 256 byte window into its RAM in I/O 2 (`$DF00-$DFFF`);
* the ROML and ROMH windows (`$8000`, `$A000`): cartridge ROM or co-processor RAM, read only for the C64;
* the EXROM and GAME lines, IRQ and NMI.

It cannot write the RAM of the C64 and the VIC-II cannot see its memory. The 6510 must copy data that the
screen needs. The 6510 can execute code from a RAM window; when the co-processor changes that code, the 6510
executes the new code from the next system cycle.

## Time

The co-processor is locked to the system clock of the computer. In each system cycle each core gets
`frequency / system clock` instructions (about 244 at 240 MHz on a PAL machine, with the fraction carried over).
The cores take turns in slices of 32 instructions. There is no host thread and no host clock in this, thus the same
program gives the same result and the same cycle counts in every run, and a machine snapshot (`state`) holds the
co-processor with its RAM.

* A register write of the 6510 is visible to the co-processor in the same system cycle. A signal from the
  co-processor reaches the IRQ or NMI input of the 6510 in the next cycle.
* One instruction takes one clock period. A real ESP32-C core needs more periods for loads, branches and
  divisions, thus the emulated processor is a little faster than the hardware at the same frequency.
* Host speed: the interpreter executes 100 to 160 million instructions per second on a desktop processor. Two
  cores in busy loops at 240 MHz need 480 million, which makes the emulator run at a quarter to a third of real time.
  A core in `wfi` costs nothing. Write firmware that waits in `wfi` for its work, or set a lower frequency.

## The C64 side

| Address | Read | Write |
|---|---|---|
| `$DE00-$DE0F` | 16 bytes to the processor | the same |
| `$DE10-$DE1F` | 16 bytes from the processor | - |
| `$DE20` | control | bit 0 RUN (0 holds the processor in reset; 0 to 1 starts the firmware again), bit 1 IRQ enable, bit 2 NMI enable |
| `$DE21` | status: bit 0 signal from the processor, bit 1 signal to the processor not yet acknowledged, bit 6 no core executes, bit 7 a core has a fault | bit 0 = 1: acknowledge the signal from the processor (releases IRQ/NMI). bit 1 = 1: signal the processor |
| `$DE22` | data port: the byte of co-processor RAM at the pointer, then pointer + 1 | write that byte, then pointer + 1 |
| `$DE24-$DE27` | pointer of the data port, 32 bit, low byte first | the same |
| `$DE28/$DE29` | ROML window (`$8000`) | bits 0-12: the 8 KiB unit. bit 15: 1 = co-processor RAM (address = unit * 8192), 0 = cartridge ROM. bit 14: 1 = nothing on the bus |
| `$DE2A/$DE2B` | ROMH window (`$A000`; `$E000` in Ultimax mode) | as ROML |
| `$DE2C-$DE2E` | address of the I/O 2 window, bits 8-31 | the same |
| `$DE2F` | bit 0: I/O 2 window enabled | the same |
| `$DE30` | lines: bit 0 EXROM, bit 1 GAME (1 = high = not asserted) | the same |
| `$DE31` | buttons: bit n = button n is down | - |
| `$DE32` | number of buttons | - |
| `$DE34-$DE37` | clock of the processor in Hz | - |
| `$DE38-$DE3B` | the text `RV32` | - |
| `$DE3C` | version of this interface (1) | - |
| `$DE3D` | number of cores | - |
| `$DE3E/$DE3F` | RAM in 64 KiB units | - |
| `$DF00-$DFFF` | 256 bytes of co-processor RAM when the window is enabled | the same |

After a reset: the windows show units 0 and 1 of the cartridge ROM (if the file has them), the lines have the
levels from the file, the I/O 2 window is off and the interrupts are disabled.

A request and its answer on the 6510:

```
        lda #200            ; parameters
        sta $de00
        lda #2              ; signal the processor
        sta $de21
wait:   lda $de21           ; bit 0: the processor answered
        lsr
        bcc wait
        lda $de10           ; the result
        ldx #1              ; acknowledge
        stx $de21
```

## The processor side

RAM is at `0x00000000`. The registers are at `0xF0000000`, 32 bit, little endian.

| Address | Read | Write |
|---|---|---|
| `0xF0000000-0F` | 16 bytes from the C64 (`$DE00-$DE0F`) | - |
| `0xF0000010-1F` | 16 bytes to the C64 (`$DE10-$DE1F`) | the same |
| `0xF0000020` | bit 0: signal from the C64 (this is the external interrupt, `mip` bit 11). bit 1: signal to the C64 not yet acknowledged | bit 0 = 1: acknowledge the signal from the C64. bit 1 = 1: signal the C64 |
| `0xF0000024` | lines: bit 0 EXROM, bit 1 GAME | the same |
| `0xF0000028`, `0xF000002C` | ROML and ROMH window, as `$DE28-$DE2B` | the same |
| `0xF0000030` | I/O 2 window: bits 8-31 address, bit 0 enable | the same |
| `0xF0000040/44` | time: clock periods since the start, 64 bit | - |
| `0xF0000048/4C` | timer compare of this core | timer interrupt (`mip` bit 7) when time >= compare |
| `0xF0000050` | mask of pending software interrupts (`mip` bit 3 of each core) | 1 bits set the interrupt of those cores |
| `0xF0000054` | - | 1 bits clear the interrupt of those cores |
| `0xF0000058` | - | console: one character for the developer (`coprocessor` tool, action `console`) |
| `0xF0000060` | clock in Hz | - |
| `0xF0000064` | RAM in bytes | - |
| `0xF0000068` | number of cores | - |
| `0xF000006C` | system clock of the C64 in Hz (985,248 PAL, 1,022,727 NTSC) | - |
| `0xF0000070` | buttons: bits 0-7 = down now, bits 8-15 = went down and not acknowledged (each such bit is also the external interrupt), bits 16-23 = number of buttons | 1 bits in 0-7 acknowledge those buttons |
| `0xF0000074` | - | bit 0 = 1: pull the RESET line of the computer (this also resets the cartridge) |
| `0xF0000080 + 4n` | state of core n: 0 stopped, 1 running, 2 waiting, 3 fault | an address: start core n there if it does not run (`a0` = n, `sp` = 0) |

Start of the processor (reset of the computer, or RUN from 0 to 1): the firmware is copied to its load address, core
0 starts at the entry address with `sp` at the top of RAM and `a0` = 0. Other RAM keeps its content at a reset and is
cleared at power-on.

Interrupts are the standard machine mode ones: `mstatus.MIE`, `mie`, `mip`, `mtvec` (direct or vectored), `mepc`,
`mcause`, `mret`. `wfi` continues when an interrupt that is enabled in `mie` is pending, also with `mstatus.MIE` = 0;
a program can thus wait for work without a trap handler. An exception when `mtvec` was never written stops the core
with a fault, which the `coprocessor` tool shows with cause and address; `ebreak` is a simple "halt" in a test.

## Buttons

The board can have up to 8 buttons. The cartridge file names them (packet `BTNS`, see `CoprocessorCrt`), thus a
front end shows the buttons of the cartridge that is loaded. Each button has a label and one of three wirings:

| Action | Wiring |
|---|---|
| `input` | An input of the processor only. The firmware decides what it does. |
| `reset` | The RESET line of the computer: a press resets the computer and the cartridge. |
| `nmi` | The NMI line of the computer: low while the button is down. The ROM of the cartridge needs the NMI handler. |

The firmware sees each button in `0xF0000070`, also the `reset` and `nmi` ones: a press sets the "not acknowledged"
bit and the external interrupt until the firmware writes the bit back. Firmware that waits in `wfi` for the signal
of the C64 must acknowledge the buttons too. The C64 reads the levels at `$DE31`. A freezer can thus be made in
two ways: an `nmi` button and a handler in the cartridge ROM, or an `input` button and firmware that prepares a
RAM window, sets the lines and signals the C64 with NMI enabled.

Make them with `rv_buttons` of `file_create` or `buttons` of `coprocessor attach` (`"Freeze:nmi, Reset:reset, Menu"`),
or `CoprocessorSpec.Buttons` in .NET. Press them with the `cartridge` tool, the Machine menu of the WPF front end or
the buttons on the web page. The name of a button for the tools is its label in lower case.

## Write firmware

The tools have an assembler for the co-processor (GNU syntax, flat image):

```
        .equ MMIO, 0xF0000000
_start: li   s0, MMIO
        li   t0, 0x800          # mie: external interrupt = signal from the C64
        csrw mie, t0
loop:   wfi
        lbu  t1, 0(s0)          # the byte at $DE00
        addi t1, t1, 1
        sb   t1, 0x10(s0)       # the answer at $DE10
        li   t0, 3
        sw   t0, 0x20(s0)       # acknowledge, and signal the C64
        j    loop
```

* Instructions: RV32I, M, A, the CSR instructions, `ecall`, `ebreak`, `mret`, `wfi`. Pseudo-instructions: `li la mv
  not neg nop j jr call tail ret seqz snez sltz sgtz beqz bnez blez bgez bltz bgtz bgt ble bgtu bleu csrr csrw csrs
  csrc csrwi csrsi csrci`.
* Labels end with a colon. `_start` is the entry address. Constants: `name = value` or `.equ name, value`; define a
  constant before its first use in `li` (a forward reference costs one more instruction, not an error).
* Directives: `.org .word .half .byte .ascii .asciz .zero .align .balign .include .incbin`. Comments: `#`, `//`, `;`.
* There are no macros and no linker. For C or Rust, build an ELF file for `rv32ima`, `ilp32`, no standard library
  (`riscv32-unknown-elf-gcc -march=rv32ima -mabi=ilp32 -nostdlib -Ttext=0`), and give it as `input` / `rv_input`.

## The tools

| | |
|---|---|
| `coprocessor` `attach` | Plug in a co-processor without C64 ROM: `source` / `source_path` (assembly), `input` (binary or ELF), `mhz`, `ram_mb`, `cores`. The 6510 program is in RAM. Good for experiments. |
| `coprocessor` `status` | Cores with state, registers and fault cause; signals; the C64 registers; load; console text. |
| `coprocessor` `mem_read`, `mem_write`, `assemble`, `disassemble` | The RAM of the co-processor. Labels of the last assembly are accepted as addresses. |
| `coprocessor` `set`, `step`, `start`, `stop`, `console` | Change a core, execute single instructions, switch the processor, read the console. |
| `file_create` with `format: "crt"` and `rv_source_path` (or `rv_source`, `rv_input`) | Write a cartridge file with firmware and, optionally, ROM for the C64 (`source_path`). `rv_mhz`, `rv_ram_mb`, `rv_cores`, `rv_autostart`. |
| `machine_load` | Plug the cartridge file in. |

The cartridge file is a `.crt` container with the private hardware type 21078 and one `RV32` packet (see
`CoprocessorCrt`). Other emulators refuse it.

From .NET: `new CoprocessorCartridge(new CoprocessorSpec { ... })` and `AttachExpansion`, or
`EmulatorSession.AttachCartridge` with the file. `RiscVAssembler` is in `Tedd.Commodore.DevTools`.

## Example

`samples/Coprocessor` is a Mandelbrot zoom. The two cores calculate a 160 x 200 multicolour bitmap in about 30 ms,
the 6510 copies the 8,000 bytes through the data port in about 130 ms: five to six images per second on a C64.
