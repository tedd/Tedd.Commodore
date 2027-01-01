# SpeedTest

The benchmark program of the emulator. It runs inside the emulated C64 and needs no ROM images: it banks BASIC and
KERNAL out, has its own interrupt vectors and generates its character set and sprites.

| Phase | Workload |
| --- | --- |
| 1 `text` | Screen and color RAM scroll with the CPU, keyboard scan in a 60 Hz CIA timer interrupt |
| 2 `game` | Multicolor characters, 8 moving sprites, 3 raster interrupts per frame, smooth scroll, 3 SID voices with a filter sweep, game logic, wait for the next frame |
| 3 `compute` | CRC-16, sieve, multiply, recursion, sort and copy. Each result has a known correct value: `passes` counts the rounds, `errors` the wrong results |
| 4 `bitmap` | Multicolor and high resolution bitmap split, plot loop, expanded sprites |

With `mode` = 0 the phases run in turn. Store 1-4 in `mode` to run one phase only.

Assemble it with the assembler of this repository (`Tedd.Commodore.Assembler.Cli`, or `file_create` of `c64dev`),
then `LOAD` and `RUN` it. `tools/SpeedLab` measures the emulator with it, `FrameExactnessTests` checks it.
