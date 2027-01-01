# Mandelbrot zoom with the cartridge co-processor

![One image of the zoom](mandelzoom.png)

A C64 cartridge with a RISC-V co-processor (240 MHz, two cores; see [docs/COPROCESSOR.md](../../docs/COPROCESSOR.md)).
The C64 shows a zoom into the Mandelbrot set at five to six images per second. The C64 does no arithmetic: it asks
for an image, waits for the signal and copies 8,000 bytes into its bitmap.

| File | |
|---|---|
| [c64.asm](c64.asm) | The 6510 program, an 8K cartridge ROM at `$8000`. |
| [firmware.s](firmware.s) | The co-processor program. Core 0 calculates the even character rows, core 1 the odd ones; the two wait in `wfi` between images. |
| [build.sh](build.sh) | Writes `mandelzoom.crt` with `c64dev` (tool `file_create`). No ROM images are necessary. |
| `mandelzoom.crt` | The built cartridge. It runs in this emulator only: the co-processor has a private CRT hardware type. |

Run it: `c64dev serve --load samples/Coprocessor/mandelzoom.crt`, or open the file in the desktop program.

Time for one image, measured with the tools: the two cores need about 7 million instructions each (30 ms); the copy
loop of the 6510 needs 130,000 cycles (130 ms). The copy is the limit, not the arithmetic.
