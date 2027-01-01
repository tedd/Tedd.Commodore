; Chaos - writes and reads random chip registers at random cycles, with interrupts from all sources.
; The harness compares two builds (or the frame path with the cycle path) with it: all registers, pixels and samples.
;
; "seedlo"/"seedhi" select the sequence. "regmsk" selects the chips: bit 0 VIC-II, bit 1 SID, bit 2 CIA 1, bit 3 CIA 2,
; bit 4 memory writes into the video matrix and the zero page, bit 5 reads.

seed    = $10
frame   = $12
ptr     = $14
tmp     = $16
val     = $17
nmis    = $18
chk     = $19

        * = $0801
        .word basend, 10
        .byte $9e, "2061", 0
basend: .word 0
start:  sei
        cld
        ldx #$ff
        txs
        lda #$2f
        sta $00
        lda #$35
        sta $01
        lda #<nmi
        sta $fffa
        lda #>nmi
        sta $fffb
        lda #<irq
        sta $fffe
        lda #>irq
        sta $ffff
        lda seedlo
        sta seed
        lda seedhi
        ora #1
        sta seed+1
        lda #$ff
        sta $dc02
        lda #0
        sta $dc03
        lda #$3f
        sta $dd02
        lda #$1b
        sta $d011
        lda #$14
        sta $d018
        lda #50
        sta $d012
        lda #$01
        sta $d01a
        ldx #0
fill:   jsr rnd
        sta $0400,x
        jsr rnd
        sta $0500,x
        sta $0c00,x
        jsr rnd
        sta $2000,x
        sta $3000,x
        sta $3f00,x
        inx
        bne fill
        ldx #7
fill2:  jsr rnd
        sta $07f8,x
        dex
        bpl fill2
        cli

loop:   jsr rnd
        and #$3f
        tay
        lda dtab,y         ; chip: weighted table
        and regmsk
        beq loop2
        lsr
        bcs vic
        lsr
        bcs sid
        lsr
        bcs cia1
        lsr
        bcs cia2
        lsr
        bcs mem
        lsr
        bcc loop2
        jmp read
loop2:  jsr rnd
        and #$1f
        tax
wait:   dex
        bpl wait
        lsr
        bcc loop           ; one cycle more or less
        jmp loop

vic:    jsr rnd
        and #$3f
        cmp #$2f
        bcs vic
        tax
        jsr rnd
        cpx #$11
        bne vic1
        and #$7f           ; keep the display on for most of the time, avoid raster lines above 255
        ora #$10
vic1:   sta $d000,x
        jmp loop2
sid:    jsr rnd
        and #$1f
        cmp #$19
        bcs sid
        tax
        jsr rnd
        sta $d400,x
        jmp loop2
cia1:   jsr rnd
        and #$0f
        tax
        jsr rnd
        sta $dc00,x
        jmp loop2
cia2:   jsr rnd
        and #$0f
        tax
        jsr rnd
        cpx #$02
        bne ci1
        and #$3f
ci1:    sta $dd00,x
        jmp loop2
mem:    jsr rnd
        tax
        jsr rnd
        sta $0400,x
        eor seed
        sta $0600,x
        sta $d800,x
        sta $da00,x
        sta $2000,x
        inc $3000,x
        sta $40
        dec $40
        jsr rnd
        and #$3f
        ora #$40
        sta ptr+1
        lda #0
        sta ptr
        jsr rnd
        tay
        sta (ptr),y        ; any page of VIC bank 1
        ror seed
        jsr rnd
        and #7
        tay
        lda seed
        sta $07f8,y        ; sprite pointers of the next lines
        lda #$34
        sta $01            ; RAM below the chips
        lda $d012
        sta $d020
        lda #$35
        sta $01
        jmp loop2
read:   jsr rnd
        and #$3f
        tax
        lda $d000,x
        sta tmp
        lda $d400,x
        eor tmp
        sta tmp
        lda $dc00,x
        eor tmp
        sta tmp
        lda $dd00,x
        eor tmp
        eor $de00,x
        sta tmp
        lda $d800,x        ; the high nibble is the last value on the bus
        eor $d900,x
        eor $d019
        sec
        adc tmp
        adc chk
        rol
        sta chk            ; every value that was read, in turn
        inc $d020
        asl $d021
        lsr $d019
        jmp loop2

rnd:    lda seed+1
        lsr
        lda seed
        ror
        eor seed+1
        sta seed+1
        ror
        eor seed
        sta seed
        eor seed+1
        sta seed+1
        rts

irq:    pha
        lda $d019
        sta $d019
        lda $dc0d
        inc frame
        bne irq1
        inc frame+1
irq1:   pla
        rti
nmi:    pha
        lda $dd0d
        inc nmis
        pla
        rti

dtab:   .byte 1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1
        .byte 2,2,2,2,2,2,2,2,2,2,2,2,4,4,4,4
        .byte 4,4,4,8,8,8,8,8,8,16,16,16,16,16,16,32
        .byte 32,32,32,32,32,32,32,32,1,1,1,1,1,16,16,16
seedlo: .byte $34
seedhi: .byte $12
regmsk: .byte $3f
