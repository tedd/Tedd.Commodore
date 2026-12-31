# Kernal City

An original first-person city game for the Commodore 64 (PAL), written in 6502 assembly language. It was made as a
test of the AI development tools (`c64dev`, see [docs/AI-DEVTOOLS.md](../../docs/AI-DEVTOOLS.md)): all assembly,
debugging, profiling and media creation was done with these tools.

![On foot](docs/game.png) ![In a car](docs/driving.png)

The game has its own repository, with a version that runs in the browser:
https://github.com/tedd/Tedd.KernalCity. This directory is a copy of the game source as a sample.

## The game

Eight cases of cash are hidden in the yards of a city of 32 x 32 cells. Collect them all. Gang members shoot at you.
If you hit a citizen, the police come ("heat"). Parked cars can be taken: a car is fast and it runs over enemies,
but a collision with a wall costs health. Medical kits give health back. The bottom line tells where the next case is.

| Control | Function |
|---|---|
| Joystick in port 2, left / right | Turn |
| Joystick up / down | Walk or drive forward / backward |
| Fire | Shoot (on foot) |
| SPACE | Get into the car in front of you / get out |

## Files to run

`build/kernalcity.prg`, `build/kernalcity.d64` (`LOAD"*",8,1` then `RUN`), `build/kernalcity.t64` and
`build/kernalcity.crt` (16K cartridge, starts at power-on).

## Technique

- Raycaster in character mode: 40 columns x 22 rows, extended colour mode for the walls, with a raster interrupt
  that changes to standard text mode for the status lines. Each character row has three height steps
  (special top-edge and bottom-edge characters), thus the walls have 66 height steps.
- One ray is cast for each even column (grid DDA, 8.8 fixed point, multiplication by tables of squares). An odd
  column is interpolated when its two neighbours hit the same wall at a similar distance; if not, its ray is cast.
- Logarithm tables replace the divisions (fisheye correction, wall height, sprite projection).
- Only the cells that changed since the previous frame are written to the screen.
- People, cars and pickups are multicolour sprites in three size classes, sorted by distance (maximum seven, plus
  the weapon or the steering wheel), hidden behind walls with the depth of each column.
- Speed: 17 to 18 game frames per second (measured with the `FPS` counter and with the `profile` tool). The first
  version made 12.
- The game has its own font and calls no ROM routine.

## Build

`./build.sh <path of c64dev>` runs `gen.py` (tables, city map, sprite shapes), assembles `kernalcity.asm`, and writes
the four media files with the `file_create` tool. Python 3 is necessary for the generators.
