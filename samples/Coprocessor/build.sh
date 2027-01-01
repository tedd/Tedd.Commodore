#!/bin/sh
# Builds mandelzoom.crt: the C64 ROM (c64.asm) and the firmware of the co-processor (firmware.s) in one cartridge file.
# usage: ./build.sh [path of c64dev]      No ROM images are necessary (--no-roms).
cd "$(dirname "$0")"
C64DEV="${1:-c64dev}"
HERE="$(pwd -W 2>/dev/null || pwd)"
"$C64DEV" call file_create "{\"format\":\"crt\",\"path\":\"$HERE/mandelzoom.crt\",\"name\":\"MANDELZOOM\",\"source_path\":\"$HERE/c64.asm\",\"rv_source_path\":\"$HERE/firmware.s\",\"rv_mhz\":240,\"rv_ram_mb\":1,\"rv_cores\":2}" --no-roms
