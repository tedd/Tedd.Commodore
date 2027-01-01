# Generic co-processor cartridge (RP2350B)

Status: **prototype design, not complete. Do not order a board from it.** The schematic is complete and passes the
electrical rule check. The board has its outline, all parts at their positions and all nets, but **no tracks**.
Nothing in this directory was built or measured, and the firmware does not exist.

The aim is one cartridge board for the C64 and C128 expansion port that a hobbyist can order assembled (PCBWay or a
similar service) and that does what the emulated co-processor cartridge does (`docs/COPROCESSOR.md`): a RISC-V
microcontroller beside the 6510, registers in I/O 1, a RAM window in I/O 2, the ROML and ROMH windows, the EXROM,
GAME, IRQ, NMI, RESET and DMA lines, and buttons.

## Why an RP2350 and not an ESP32

A 6510 read needs valid data about 200 to 300 ns after the address and the select line are valid, and the answer
depends on the address. The 6510 does not wait.

* An ESP32 cannot do this in software: its interrupt latency is 2 µs at best (forum measurements). It can
  communicate through a handshake (as a serial-bus or user-port device) or through latch chips, but it cannot be a
  ROM. A board with an ESP32-P4 thus needs an FPGA and a static RAM between the port and the module.
* The RP2350 has programmable I/O (PIO): state machines in the chip that sample and drive pins in step with PHI2,
  without software. PIO with DMA, or PIO with one core in a loop, answers a read in the cycle.
  `c64-pico-ram-interface` does this on the C64 expansion port with an RP2040 and buffer chips for ROML and ROMH.
  No published project was found that serves the full port (PHI2-qualified I/O, writes, the VIC-II half cycle)
  from an RP2350 alone: **that part of this design is not proven.**

The selected design is the RP2350B alone. It has two RISC-V cores (Hazard3) with the multiply and atomic
instructions that the emulator uses.

| | This board | ESP32-P4 (Stamp-P4X) + FPGA + SRAM |
|---|---|---|
| Core | RISC-V, 150 MHz | RISC-V, 400 MHz |
| Cores free for the program | 1 (the other serves the bus) | 2 |
| Large memory | 8 MiB PSRAM fitted (16 MiB is the limit of one chip select) | 32 MiB |
| Memory that the C64 sees | part of the 520 KiB in the chip, about 256 KiB | 512 KiB |
| Main parts | 1 chip, flash, PSRAM, 4 buffers | module, FPGA, SRAM, flash, buffers |
| Logic to write | PIO programs and a bus loop | FPGA logic and firmware |

The emulator has a limits preset for this board: `CoprocessorLimits.Rp2350Board` (150 MHz, 8 MiB, 1 core).

## The circuit

```
 expansion port (5 V)          3.3 V
 +-----------+   +-----------+        +-------------+      +--------------------+
 | A0-A15    |-->| U2 U3     |------->| GPIO 0-15   |      | W25Q128 flash 16M  |
 | PHI2 R/W  |-->| U4        |------->| GPIO 24-29, | QSPI | APS6404L PSRAM 8M  |
 | IO1 IO2   |   | 74LVC245A |        |      32-33  |<====>| (CS on GPIO 47)    |
 | ROML ROMH |   +-----------+        |  RP2350B    |      +--------------------+
 | BA RESET  |   +-----------+        |             |
 | D0-D7     |<->| U5 (DIR,  |<------>| GPIO 16-23  |<---- 4 buttons (GPIO 40-43), BOOTSEL, RUN
 | GAME EXROM|   |  /OE)     |        | GPIO 30-31  |----> lamp (GPIO 46), UART (GPIO 44-45), SWD
 | IRQ NMI   |<--| 6 x 2N7002|<-------| GPIO 34-39  |<===> USB-C
 | RESET DMA |   +-----------+        +-------------+
 +-----------+
```

* **Buffers.** Four 74LVC245A at 3.3 V. Their inputs accept 5 V, and the RP2350 pins then never see 5 V. Three are
  fixed inputs (address, control). The data buffer U5 has its direction and enable on GPIO 30 and 31; pull-up
  resistors keep it off, and toward the RP2350, until the firmware runs. A 3.3 V output is above the 2.0 V
  input-high level of the C64 chips (an inference from data sheets, not a measurement).
* **Open-drain lines** (GAME, EXROM, IRQ, NMI, RESET, DMA): one 2N7002 each, with a 100 kΩ resistor from gate to
  ground. The board never drives these lines high, and it releases all of them while the RP2350 has no program.
* **GPIO order.** Address on GPIO 0-15 and data on GPIO 16-23 are in bit order, because a PIO program reads and
  writes consecutive pins. One PIO block reaches 32 consecutive pins (GPIO 0-31 or 16-47; from the Pico SDK, not
  checked in the data sheet). All signals that the bus timing needs are thus in GPIO 0-31: address, data, PHI2,
  R/W, I/O 1, I/O 2, ROML, ROMH (24-29) and the control of the data buffer (30-31). BA and the RESET input are on
  GPIO 32-33. GPIO 40-47 are not 5 V tolerant and have only 3.3 V signals.
* **What the lines can do.** The board reads the address bus and never drives it. DMA can thus stop the 6510, but
  the board cannot then read or write the memory of the computer. RESET and NMI are driven by the RP2350 only: a
  button operates them through the firmware, and not at all while the RP2350 has no program.
* **Supply.** The port gives 5 V at 450 mA maximum; the estimate for this board is 50 to 100 mA. The port and
  USB-C each feed VSYS through one Schottky diode, thus the two 5 V sources are never connected to each other and
  the board operates from the computer alone, from USB alone, or from both. An AP2112K makes 3.3 V. The regulator
  in the RP2350 makes the 1.1 V core supply (3.3 µH inductor, which has a polarity mark).
* **The RP2350 circuit** follows "Hardware design with RP2350" of Raspberry Pi: 12 MHz crystal ABM8-272-T3 with
  15 pF and 1 kΩ, 27 Ω in the USB lines, 33 Ω and 4.7 µF for VREG_AVDD, 4.7 µF at the regulator input and output,
  1 kΩ from QSPI_SS to the BOOTSEL button, 10 kΩ pull-up on each chip select.
* **Buttons.** Four buttons for the cartridge (for example Freeze, Reset, Menu, and one spare); the cartridge file
  names them. The emulator permits eight: more need a port expander.

Expansion port pins (row 1-22, row A-Z): 1 GND, 2-3 +5V, 4 IRQ, 5 R/W, 6 DOT CLOCK, 7 I/O1, 8 GAME, 9 EXROM,
10 I/O2, 11 ROML, 12 BA, 13 DMA, 14-21 D7-D0, 22 GND; A GND, B ROMH, C RESET, D NMI, E PHI2, F-Y A15-A0
(no G, I, O, Q), Z GND. DOT CLOCK has no connection.

Orientation (read from the board files of OpenC64Cart, KungFuFlash, c64-uni-cart and Versa64Cart, which agree):
row 1-22 is on the top side, which is the component side; row A-Z is on the bottom side. Seen from the top with
the contacts toward the viewer, contact 1 is at the left and 22 at the right; A is below 1 and Z below 22.
OpenC64Cart marks 35.56 mm from the contact edge as the depth that is inside the computer. Neither OpenC64Cart nor
Versa64Cart has a licence file: their dimensions were used, their files were not copied.

## The board

* 58.42 x 74 mm, 1.6 mm, 4 copper layers (signal, ground, 3.3 V, signal). The width is that of OpenC64Cart and
  KungFuFlash; Versa64Cart is 57.91 mm.
* The contacts are 1.524 x 8 mm at 2.54 mm pitch and go to the board edge. Order hard gold on the contacts and a
  bevel. The inner planes stop 9 mm from the contact edge.
* All parts are on the top side, except the 14 decoupling capacitors (0402) below the RP2350. Assembly is thus on
  two sides.
* USB-C, the four buttons and the two headers are in the part of the board that is outside the computer.
  `gen_pcb.py` stops if a through-hole part is in the 35.56 mm that are inside.
* The board is longer than a game cartridge and does not fit a standard cartridge case.

## Files

| File | Content |
|---|---|
| `gen/design.py` | The netlist: each part, its value, footprint and the net of each pin. **The source.** |
| `gen/gen_sch.py` | Writes `c64cart.kicad_sch`, `c64cart.kicad_sym` and the library tables |
| `gen/gen_footprint.py` | Writes the card edge footprint `c64cart.pretty/C64_Expansion_Edge.kicad_mod` |
| `gen/gen_pcb.py` | Writes `c64cart.kicad_pcb` (outline, positions, nets, zones; no tracks) and `c64cart.kicad_pro` (rules, net classes) |
| `c64cart.kicad_dru` | One rule: the contacts can touch the board edge |

The KiCad files are generated (KiCad 10.0.9). To change the circuit, change `gen/design.py` and run, with the
Python of KiCad (`<KiCad>/bin/python`):

```
python gen/gen_footprint.py
python gen/gen_sch.py
python gen/gen_pcb.py
kicad-cli sch erc c64cart.kicad_sch
kicad-cli pcb drc c64cart.kicad_pcb --schematic-parity
```

`gen_pcb.py` writes a board without tracks. It stops if the board file has tracks, unless `--force` is given.

The checks need the symbol and footprint libraries of KiCad in its global library tables. KiCad makes these
tables at its first start; for `kicad-cli` alone, copy `sym-lib-table` and `fp-lib-table` from
`<KiCad>/share/kicad/template` to the KiCad configuration directory.

State of the checks: the electrical rule check gives 0 violations. The design rule check gives 0 differences between
schematic and board, 0 clearance errors, and 218 connections without a track (the board is not routed); the other
messages are silkscreen text on pads. In the schematic, some reference texts are on top of net labels.

## Where the board differs from the emulator

| Emulator | Board |
|---|---|
| A window shows any 8 KiB of the co-processor RAM, at once | The C64 sees memory in the chip only (about 256 KiB). Data in the PSRAM must be copied there first |
| Firmware runs from address 0, registers at `0xF0000000` | The RP2350 has its own memory map, a boot ROM and the Pico SDK. Firmware must be built again against a library that gives the same registers. Binary firmware from the emulator does not run |
| 240 MHz, 64 MiB, 2 cores by default | 150 MHz, 8 MiB, 1 free core: use `CoprocessorLimits.Rp2350Board` |
| A `reset` or `nmi` button is wired to the line | All buttons go to the RP2350; the firmware operates the lines |
| A register write is visible to the other side in the same cycle | The same, if the bus loop keeps its timing |
| The co-processor and the C64 are deterministic together | Two clocks. No determinism |
| RV32IMA | Hazard3: RV32IMAC and bit-manipulation extensions, a superset |
| Up to 8 buttons | 4 buttons |

## Not verified

* The bus timing: that PIO and one core answer each read in time, for I/O 1, I/O 2, ROML, ROMH and, in Ultimax
  mode, the VIC-II half cycle. This decides whether the design works.
* The facts from the RP2350 data sheet come from its release of July 2025, not from the current release.
* The direction of the polarity mark of the inductor, and the land pattern of the QFN-80 against the data sheet
  drawing (the footprint is that of the KiCad library).
* The package of the PSRAM in stock (SOIC-8 150 mil is assumed) and the stock of all parts.
* The width of the port opening and the height that is free inside the computer.
* The footprint of the card edge against a real cartridge.

## Work that remains before an order

1. Route the board (KiCad has no automatic router), then a clean design rule check.
2. Firmware: PIO programs and the bus loop, with a measurement on a real C64 and C128. A first test is possible on
   a Pico 2 board with buffer chips on a breadboard adapter before a board is ordered.
3. The firmware library for the register set of `docs/COPROCESSOR.md`.
4. Manufacturing files: Gerber, drill, BOM and position file; hard gold and bevel are options of the order.
5. A first batch is a prototype: expect at least one revision.

## Sources

* Pins and current: https://www.c64-wiki.com/wiki/Expansion_Port
* Board outline and contacts: https://github.com/SukkoPera/OpenC64Cart , https://github.com/bwack/Versa64Cart ,
  https://github.com/KimJorgensen/KungFuFlash
* RP2350: https://datasheets.raspberrypi.com/rp2350/rp2350-datasheet.pdf ,
  https://datasheets.raspberrypi.com/rp2350/hardware-design-with-rp2350.pdf
* RP2040 on the C64 expansion port with PIO and DMA: https://codeberg.org/Commodore-Bench/c64-pico-ram-interface
* ESP32-P4 module (the alternative): https://docs.m5stack.com/en/core/Stamp-P4X
* PCBWay gold fingers: https://pcbway.com/pcb_prototype/PCB_Gold_fingers.html
