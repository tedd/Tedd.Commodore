# Generic co-processor cartridge: design proposal

Status: a proposal. There is no schematic, no layout and no manufacturing file yet. Nothing in this document was
built or measured. Do not order a board from it.

The aim is one cartridge board for the C64 and C128 expansion port that a hobbyist can order assembled (PCBWay or a
similar service) and that does what the emulated co-processor cartridge does (`docs/COPROCESSOR.md`): a RISC-V
microcontroller beside the 6510, registers in I/O 1, a RAM window in I/O 2, the ROML and ROMH windows, the EXROM,
GAME, IRQ, NMI and RESET lines, and buttons.

## Two facts that decide the design

1. **The microcontroller cannot drive the bus itself.** A 6510 read needs valid data about 200 to 300 ns after the
   address and the select line are valid. The measured interrupt latency of an ESP32 is 2 µs at best and more with
   the radio on (forum measurements), which is longer than one full bus cycle. The PARLIO documentation shows no
   mode that answers an address-dependent read; LCD_CAM was not verified. Each ESP32 cartridge project that was found puts
   programmable logic between the bus and the module, and none was shown to work without it. The designs that do
   work without logic use other processors (Kung Fu Flash: STM32F4 with a timer capture on PHI2; RP2040: PIO).
   **Thus the board has an FPGA and a static RAM between the port and the module.**
2. **No Espressif part is "RISC-V, 240 MHz, 2 cores, 64 MiB".** The emulator default is an upper limit, not a part.

   | Part | Core | Clock | Cores | RAM in the package or module | Radio | Note |
   |---|---|---|---|---|---|---|
   | ESP32-P4 (P4NRW32X) | RISC-V rv32imafc | 360 MHz (400 on request) | 2 | 32 MiB PSRAM | none | 55 GPIO. Has the A extension that the emulator uses. |
   | ESP32-C5 | RISC-V | 240 MHz | 1 | up to 16 MiB external | Wi-Fi 6, BLE | Extension set not verified. |
   | ESP32-C6 | RISC-V rv32imac | 160 MHz | 1 | not verified | Wi-Fi 6, BLE | |
   | ESP32-S3 | Xtensa LX7 | 240 MHz | 2 | 16 MiB PSRAM (WROOM-2-N32R16V) | Wi-Fi, BLE | Not RISC-V: the emulator has no such core. |

   Not verified from the datasheets (the PDF files could not be read): supply current, the C5 extensions, a
   64 MiB PSRAM part.

## Proposed architecture

```
 expansion port (5 V)            3.3 V
 +-----------+    +---------+    +--------+    +------------------+    +-------------------+
 | A0-A15    |--->| 74LVC245|--->|        |<-->| SRAM 512 KiB     |    | ESP32-P4 module   |
 | PHI2 R/W  |--->| x3      |--->|  FPGA  |    | 10 ns, 8 bit     |    | 32 MiB PSRAM      |
 | IO1 IO2   |    +---------+    | MachXO2|    +------------------+    | USB-C (program,   |
 | ROML ROMH |    +---------+    | -4000  |<== QSPI + 4 signals ======>|  console, power)  |
 | BA RESET  |    | 74LVC245|<-->| TQFP   |                            +-------------------+
 | D0-D7     |<-->| (dir)   |    | 144    |<--- buttons (up to 8), 2 LEDs
 | GAME EXROM|<---| 2N7002  |<---|        |
 | IRQ NMI   |    | x6 open |    +--------+
 | RESET DMA |    | drain   |
 +-----------+    +---------+
```

* **FPGA** (candidate: Lattice MachXO2-4000HC, TQFP-144; from memory it has internal configuration flash, 3.3 V
  I/O and 114 I/O pins - not verified against the datasheet, and its stock was not checked). It decodes
  the bus, holds the register file of `$DE00-$DE3F`, and answers each read in the same cycle from its registers or
  from the SRAM. In the PHI2-low half of each cycle the SRAM belongs to the module side.
* **SRAM** (512 KiB, 10 ns, 3.3 V; candidate IS61WV5128, not verified): 64 units of 8 KiB. This is what the C64 can see through
  ROML, ROMH and the I/O 2 window. The module fills and changes it through the FPGA.
* **Module**: ESP32-P4 on a castellated module (for example Waveshare ESP32-P4-Core, 24 x 20 mm, 32 MiB PSRAM),
  because the P4 needs several supply rails and a fine-pitch package; a module removes that work from the board.
  USB-C gives programming, a console and optional external power.
* **Level shift.** 74LVC245 at 3.3 V: their inputs accept 5 V, and a 3.3 V output is above the 2.0 V input-high
  level of the C64 chips (this second point is an inference from the 6510 datasheet, not a measurement).
* **Open-drain lines** (GAME, EXROM, IRQ, NMI, RESET, DMA): one 2N7002 each, thus the board never drives them high.
* **Buttons**: pads for 8, fitted with 3 (labels from the cartridge file: for example Freeze, Reset, Menu). Each is
  an FPGA input. The FPGA gives RESET and NMI wiring without firmware (as the `reset` and `nmi` actions of the
  emulator) and passes all levels to the module.
* **Power**: the port gives 450 mA at 5 V in total. A buck converter makes 3.3 V. The current of the module is not
  verified; a jumper selects power from USB-C when the port cannot supply it.
* **Mechanics** (from the open KiCad project OpenC64Cart): board 58.42 mm wide, 1.6 mm thick, 44 contacts (2 x 22)
  at 2.54 mm pitch, pads 1.524 x 8 mm, hard gold fingers with a 30° bevel. The depth of this board will be larger
  than a game cartridge (about 80 mm) and it will not fit a standard case.

Expansion port pins (top row 1-22, bottom row A-Z): 1 GND, 2-3 +5V, 4 IRQ, 5 R/W, 6 DOT CLOCK, 7 I/O1, 8 GAME,
9 EXROM, 10 I/O2, 11 ROML, 12 BA, 13 DMA, 14-21 D7-D0, 22 GND; A GND, B ROMH, C RESET, D NMI, E PHI2, F-Y A15-A0
(no G, I, O, Q), Z GND.

Orientation (read from the board files of OpenC64Cart, KungFuFlash and c64-uni-cart, which agree): row 1-22 is on
the top side, which is the component side; row A-Z is on the bottom side. Seen from the top with the contacts toward
the viewer, contact 1 is at the left and 22 at the right; A is below 1 and Z below 22. The centres of contacts 1 and
22 are 2.54 mm from the board edges. OpenC64Cart marks 35.56 mm from the contact edge as the depth that is inside the
computer. OpenC64Cart has no licence file: use its dimensions, do not copy its footprint file.

## Where the board differs from the emulator

| Emulator | Board |
|---|---|
| A window shows any 8 KiB of the 64 MiB co-processor RAM, at once | The C64 sees the 512 KiB SRAM only. A window register selects one of 64 units at once; other data must be copied into the SRAM first (an estimate: some milliseconds for 8 KiB) |
| Firmware runs from address 0, registers at `0xF0000000` | The P4 has its own memory map, a boot loader and ESP-IDF. Firmware must be built again against a small library that gives the same registers. Binary firmware from the emulator does not run |
| 240 MHz, 64 MiB, 2 cores, one instruction for each clock period | 360 MHz, 32 MiB, 2 cores, pipeline timing. Cycle counts are not the same |
| A register write is visible to the other side in the same cycle | The same for the FPGA registers. The firmware sees them after one transfer on the link (microseconds) |
| The co-processor and the C64 are deterministic together | Two clocks. No determinism |
| RV32IMA, no compressed instructions, no floating point | rv32imafc: a superset. Code for the emulator subset is valid |

To keep one program for both, the emulator should get a second memory model that matches the board (SRAM units as
the only window source, the link delay), and a limits preset for the part.

## Decisions that are open

1. **The processor.** P4 (recommended: two RISC-V cores with atomics, 32 MiB, no radio), C5 or C6 (one core,
   Wi-Fi), or S3 (two Xtensa cores, Wi-Fi, but the emulator then needs an Xtensa core).
2. **The FPGA.** MachXO2 is proposed for its internal flash and 3.3 V I/O. An iCE40 has an open tool chain but
   needs an external flash and has less block RAM. The 5 V CPLD families are at end of life (XC9500XL) or too small.
3. **Case.** A board that fits a standard cartridge case needs the module on the back or a smaller module.

## Work that remains before an order

1. Schematic and layout in KiCad, with the electrical and design rule checks. KiCad is not installed on the
   development computer.
2. FPGA logic (Verilog) with a simulation against the bus timing of the 6510 and of the VIC-II (BA, bad lines).
3. The firmware library for the register set, and the boot path (FPGA first, then the module, then RESET released).
4. Manufacturing files: Gerber RS-274X, drill, BOM, and the centroid file for assembly; gold fingers and bevel are
   options of the order (PCBWay lists the bevel under its advanced service).
5. A first batch is a prototype: expect at least one revision.

## Sources

* Pins and current: https://www.c64-wiki.com/wiki/Expansion_Port
* Board outline: https://github.com/SukkoPera/OpenC64Cart
* Bus timing without logic on other processors: https://github.com/KimJorgensen/KungFuFlash ,
  https://github.com/frntc/Sidekick64
* ESP32 with logic, not built: https://github.com/Tom-Michiels/c64-esp32-cart
* ESP32-P4: https://www.espressif.com/en/products/socs/esp32-p4
* GPIO voltage limit: https://docs.espressif.com/projects/esp-faq/en/latest/hardware-related/hardware-design.html
* PCBWay gold fingers: https://pcbway.com/pcb_prototype/PCB_Gold_fingers.html
