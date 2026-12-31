; Kernal City as a 16K cartridge: the program is copied from the ROM to RAM and started.
; Build: mkcart.py writes cartdata.inc from build/kernalcity.prg.

        .target c64
src     = $fb
dst     = $fd

* = $8000
        .word cold
        .word cold
        .byte $c3, $c2, $cd, $38, $30       ; "CBM80"
cold:   sei
        cld
        ldx #$ff
        txs
        lda #$2f
        sta $00
        lda #$37
        sta $01
        ; no KERNAL start: the video chip shows nothing until the program sets it
        lda #0
        sta $d011
        sta $d020
        lda #<cartcode
        sta src
        lda #>cartcode
        sta src+1
        lda #<$0810
        sta dst
        lda #>$0810
        sta dst+1
        ldx #>(cartcode_len+255)
        jsr copy
        lda #<cartdata
        sta src
        lda #>cartdata
        sta src+1
        lda #<$4000
        sta dst
        lda #>$4000
        sta dst+1
        ldx #>(cartdata_len+255)
        jsr copy
        jmp $0810

; Copies X pages from (src) to (dst).
copy:   ldy #0
-:      lda (src),y
        sta (dst),y
        iny
        bne -
        inc src+1
        inc dst+1
        dex
        bne -
        rts

        .include "cartdata.inc"
