#!/bin/sh
# Builds build/kernalcity.prg, .d64, .t64 and .crt with the c64dev tool (Tedd.Commodore.DevTools.Cli).
# usage: ./build.sh [path of c64dev]
set -e
cd "$(dirname "$0")"
C64DEV="${1:-c64dev}"
HERE="$(pwd -W 2>/dev/null || pwd)"
mkdir -p build
python gen.py
"$C64DEV" call file_create "{\"format\":\"prg\",\"path\":\"$HERE/build/kernalcity.prg\",\"source_path\":\"$HERE/kernalcity.asm\"}" --no-boot --no-drive
python mkcart.py
"$C64DEV" call file_create "{\"format\":\"d64\",\"path\":\"$HERE/build/kernalcity.d64\",\"input\":\"$HERE/build/kernalcity.prg\",\"name\":\"KERNAL CITY\",\"disk_name\":\"KERNAL CITY\",\"disk_id\":\"KC\"}" --no-boot --no-drive
"$C64DEV" call file_create "{\"format\":\"t64\",\"path\":\"$HERE/build/kernalcity.t64\",\"input\":\"$HERE/build/kernalcity.prg\",\"name\":\"KERNAL CITY\"}" --no-boot --no-drive
"$C64DEV" call file_create "{\"format\":\"crt\",\"path\":\"$HERE/build/kernalcity.crt\",\"source_path\":\"$HERE/cart.asm\",\"kind\":\"16k\",\"name\":\"KERNAL CITY\"}" --no-boot --no-drive
