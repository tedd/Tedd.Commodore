; Mandelbrot zoom: the C64 side. A cartridge ROM at $8000 that shows the images the co-processor calculates.
; The C64 does no arithmetic: it asks for an image, waits for the signal and copies 8,000 bytes from the
; co-processor RAM into the bitmap. The register map is in docs/COPROCESSOR.md.

cp_status  = $de21      ; read: bit 0 signal from the processor. write: bit 0 acknowledge, bit 1 signal the processor
cp_data    = $de22      ; the byte at the pointer; the pointer then goes to the next byte
cp_pointer = $de24      ; 32 bit, low byte first
ptr        = $fb

* = $8000
        .word start             ; cold start
        .word start             ; warm start (RESTORE)
        .byte $c3, $c2, $cd, $38, $30   ; "CBM80"

start:  sei
        ldx #$ff
        txs
        cld
        lda #$2f
        sta $00
        lda #$37
        sta $01
        lda #$7f                ; no CIA interrupts
        sta $dc0d
        sta $dd0d
        lda #$00
        sta $d01a               ; no VIC-II interrupts
        sta $d015               ; no sprites
        lda #$3f
        sta $dd02
        lda #$17                ; VIC-II bank 0
        sta $dd00
        lda #$3b                ; bitmap mode
        sta $d011
        lda #$18                ; multicolour
        sta $d016
        lda #$18                ; screen at $0400, bitmap at $2000
        sta $d018
        lda #$00
        sta $d020
        sta $d021               ; colour 0: black (inside the set)

        ldx #0
fill:   lda #$6e                ; colour 1: blue, colour 2: light blue
        sta $0400,x
        sta $0500,x
        sta $0600,x
        sta $0700,x
        lda #$01                ; colour 3: white
        sta $d800,x
        sta $d900,x
        sta $da00,x
        sta $db00,x
        inx
        bne fill

image:  lda #$02                ; ask for the next image
        sta cp_status
wait:   lda cp_status
        lsr
        bcc wait
        lda #$01                ; acknowledge
        sta cp_status

        lda #$00                ; pointer = $00010000, the bitmap in the co-processor RAM
        sta cp_pointer
        sta cp_pointer+1
        sta cp_pointer+3
        lda #$01
        sta cp_pointer+2

        lda #$00                ; copy 8,000 bytes to $2000: 31 pages and 64 bytes
        sta ptr
        lda #$20
        sta ptr+1
        ldx #31
        ldy #0
page:   lda cp_data
        sta (ptr),y
        iny
        bne page
        inc ptr+1
        dex
        bne page
rest:   lda cp_data
        sta (ptr),y
        iny
        cpy #64
        bne rest
        jmp image
