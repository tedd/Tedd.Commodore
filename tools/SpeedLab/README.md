# SpeedLab

Measures the speed of the emulator core and proves that a change keeps it bit exact. The workloads are the phases of
`samples/SpeedTest`, the Kernal City sample, the ROM boot screen, a disk load with the 1541, a 100 MHz CPU and the C128.

```
SpeedLab time [filter] [--frames n] [--runs n]   time per frame, for a quick check
SpeedLab hash [filter] [--clock] > file          hashes of pixels, samples, registers and memory, every 50 frames
SpeedLab compare file1 file2                     compares two hash files
SpeedLab diff [filter] [--every n] [--writes]    compares RunFrame() with Clock() and names the first different field
SpeedLab png workload frame file                 picture of a frame
SpeedLab --harness workspace                     scenarios for DotNetLab (compare_builds, captures, disassembly)
```

How to change the core for speed:

1. Build SpeedLab against the old core: `-p:EmulatorProject=<path of Tedd.Commodore.Emulator.csproj in a worktree>`.
2. `hash` with both builds, then `compare`. `hash --clock` uses `Clock()` in a loop, the reference path, and must give
   the same file as `hash`, which uses `RunFrame()`. When they differ, `diff` shows the frame and the field; `--writes`
   adds the first different I/O write, but its observer keeps the chips in step, so an error can hide from it.
3. Measure with DotNetLab `compare_builds`. Without DotNetLab the project builds too; only `--harness` is missing.

ROM and disk images are not in the repository. SpeedLab uses a folder `media` above the executable file or the usual ROM
folders (`RomSet.Locate`), and leaves out the workloads whose files are missing. `chaos.asm` makes random chip accesses at
random cycles; it finds differences that normal programs do not show. `iocode` and `iocode128` make random programs from
a seed, also for a CPU with a clock of its own (`iocode-40-100mhz` = seed 40 at 100 MHz) and for the 2 MHz mode, the MMU
and the Z80 of the C128.
