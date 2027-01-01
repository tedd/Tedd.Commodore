; SpeedTest - the benchmark program of the emulator. It runs inside the emulated C64.
;
; It uses no ROM: it banks BASIC and KERNAL out, has its own interrupt vectors and makes its own character set,
; so it runs with an empty ROM set. On a machine with ROMs, LOAD and RUN start it also.
;
; Store the number of a phase in "mode" before the start to run only this phase:
;   1 text     screen scroll with the CPU (screen and colour RAM), keyboard scan in a 60 Hz CIA timer interrupt
;   2 game     multicolour characters, 8 moving sprites, 3 raster interrupts per frame, smooth scroll, 3 SID voices
;              with a filter sweep, game logic in the main loop, wait for the next frame
;   3 compute  CPU kernels with a known result (CRC-16, sieve, multiply, recursion, sort, copy). "passes" counts the
;              completed rounds and "errors" the wrong results
;   4 bitmap   multicolour and high resolution bitmap split, plot loop, expanded sprites
; With mode = 0 the program runs the phases in turn, 256 interrupts each.
;
; tools/SpeedLab measures the emulator with this program; SpeedTestProgramTests checks its results.

SCREEN  = $0400
COLOR   = $d800
CHARSET = $3000            ; 2 KB, generated
SPRITES = $3800            ; 8 shapes, generated
BSCREEN = $4400            ; phase 4: VIC bank 1
BITMAP  = $6000
FLAGS   = $c000            ; sieve, 2048 flags
BLOCK   = $c800            ; CRC block
SORTBUF = $c900
COPYBUF = $ca00

; ---------------------------------------------------------------------------------------------- zero page
seed    = $10              ; random numbers (2)
frame   = $12              ; interrupts since the start of the phase (2)
phase   = $14
ptr     = $15              ; general pointer (2)
dst     = $17              ; general pointer (2)
tmp     = $19
ma      = $1a              ; multiply: factor, low byte of the product
mb      = $1b
sum     = $1c              ; (2)
cnt     = $1e              ; (2)
crc     = $20              ; (2)
acc     = $22
prime   = $23
lastf   = $24
xscr    = $25
split   = $26
sweep   = $27
note    = $28
keys    = $29              ; keyboard matrix (8)
px      = $31
py      = $32
swap    = $33
objx    = $40              ; 16 objects: x (16.8), y, speed
objxh   = $50
objy    = $60
objs    = $70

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
        lda #$35           ; RAM and I/O
        sta $01
        lda #<nmi
        sta $fffa
        lda #>nmi
        sta $fffb
        lda #<irq
        sta $fffe
        lda #>irq
        sta $ffff
        lda #$5a
        sta seed
        lda #$c3
        sta seed+1
        lda #0
        sta passes
        sta passes+1
        sta errors
        jsr quiet
        jsr mkgfx
        lda mode
        bne st1
        lda #1
st1:    sta phase

newph:  sei
        jsr quiet
        lda #0
        sta frame
        sta frame+1
        lda phase
        cmp #2
        beq st2
        cmp #3
        beq st3
        cmp #4
        beq st4
        jmp text
st2:    jmp game
st3:    jmp comp
st4:    jmp bitm

; Returns to the caller while the phase continues, else starts the next phase.
chkph:  lda mode
        bne ck1
        lda frame+1
        beq ck1
        ldx #$ff
        txs
        ldx phase
        inx
        cpx #5
        bcc ck2
        ldx #1
ck2:    stx phase
        jmp newph
ck1:    rts

; Stops the interrupt sources, the sprites and the sound.
quiet:  lda #$7f
        sta $dc0d
        sta $dd0d
        lda $dc0d
        lda $dd0d
        lda #0
        sta $d01a
        sta $d015
        sta $dc0e
        sta $dc0f
        ldx #24
qu1:    sta $d400,x
        dex
        bpl qu1
        lda #$ff
        sta $d019
        sta $dc02
        lda #0
        sta $dc03
        lda $dd00
        ora #3             ; VIC bank 0
        sta $dd00
        lda #$1b
        sta $d011
        lda #$c8
        sta $d016
        lda #$1c           ; screen $0400, characters $3000
        sta $d018
        lda #6
        sta $d021
        lda #14
        sta $d020
        rts

; 16-bit xorshift random numbers, result in A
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

; Character set, sprite shapes, bitmap colours
mkgfx:  lda #<CHARSET
        sta ptr
        lda #>CHARSET
        sta ptr+1
        ldy #0
mk1:    jsr rnd
        sta tmp
        jsr rnd
        and tmp
        sta (ptr),y
        iny
        bne mk1
        inc ptr+1
        lda ptr+1
        cmp #>(SPRITES+$200)
        bne mk1
        lda #0             ; character 32 is empty
        ldx #7
mk2:    sta CHARSET+256,x
        dex
        bpl mk2
        ldx #0
mk3:    jsr rnd
        and #$3f
        sta SCREEN,x
        jsr rnd
        and #$3f
        sta SCREEN+$100,x
        jsr rnd
        ora #$20
        and #$3f
        sta SCREEN+$200,x
        sta SCREEN+$2e8,x
        jsr rnd
        sta COLOR,x
        sta COLOR+$100,x
        sta COLOR+$200,x
        sta COLOR+$2e8,x
        inx
        bne mk3
        ldx #7
mk4:    txa
        clc
        adc #SPRITES/64
        sta SCREEN+$3f8,x
        sta BSCREEN+$3f8,x
        dex
        bpl mk4
        rts

; ---------------------------------------------------------------------------------------------- phase 1: text
text:   lda #<irqtxt
        sta irqvec
        lda #>irqtxt
        sta irqvec+1
        jsr timer
        cli
tx1:    ldx #0
tx2:    lda SCREEN+40,x
        sta SCREEN,x
        lda COLOR+40,x
        sta COLOR,x
        lda SCREEN+280,x
        sta SCREEN+240,x
        lda COLOR+280,x
        sta COLOR+240,x
        lda SCREEN+520,x
        sta SCREEN+480,x
        lda COLOR+520,x
        sta COLOR+480,x
        lda SCREEN+760,x
        sta SCREEN+720,x
        lda COLOR+760,x
        sta COLOR+720,x
        inx
        cpx #240
        bne tx2
        ldx #39
tx3:    jsr rnd
        and #$3f
        sta SCREEN+960,x
        lda seed
        and #$0f
        sta COLOR+960,x
        dex
        bpl tx3
        jsr chkph
        jmp tx1

; CIA 1 timer A interrupt, 60 Hz as the KERNAL sets it on a PAL machine
timer:  lda #$25
        sta $dc04
        lda #$40
        sta $dc05
        lda #$81
        sta $dc0d
        lda #$11
        sta $dc0e
        rts

irqtxt: pha
        txa
        pha
        lda $dc0d
        inc frame
        bne it1
        inc frame+1
it1:    ldx #7             ; keyboard matrix
        lda #$7f
it2:    sta $dc00
        pha
        lda $dc01
        sta keys,x
        pla
        sec
        ror
        dex
        bpl it2
        lda frame
        and #$0f
        bne it3
        lda SCREEN+500     ; cursor
        eor #$80
        sta SCREEN+500
it3:    pla
        tax
        pla
nmi:    rti

irq:    jmp (irqvec)

; ---------------------------------------------------------------------------------------------- phase 2: game
game:   lda #<irqgam
        sta irqvec
        lda #>irqgam
        sta irqvec+1
        ldx #15
ga1:    jsr rnd
        sta objx,x
        lda #0
        sta objxh,x
        jsr rnd
        and #$7f
        clc
        adc #60
        sta objy,x
        jsr rnd
        and #3
        sec
        sbc #2
        sta objs,x
        dex
        bpl ga1
        ldx #7
ga2:    txa
        clc
        adc #2
        sta $d027,x
        dex
        bpl ga2
        lda #$ff
        sta $d015
        lda #$f0
        sta $d01c          ; 4 multicolour sprites
        lda #$0c
        sta $d017
        lda #$30
        sta $d01d
        lda #$55
        sta $d01b
        lda #11
        sta $d022
        lda #12
        sta $d023
        lda #1
        sta $d025
        lda #15
        sta $d026
        ldx #20            ; sound: 3 voices
ga3:    lda sidini,x
        sta $d400,x
        dex
        bpl ga3
        lda #$73           ; filter: resonance 7, voices 1 and 2
        sta $d417
        lda #$1f           ; low pass, volume 15
        sta $d418
        lda #0
        sta split
        sta sweep
        sta note
        sta xscr
        sta lastf
        lda #50
        sta $d012
        lda #$1b
        sta $d011
        lda #1
        sta $d01a
        sta $d019
        cli

ga4:    ldx #15            ; game logic: move the objects, 16-bit positions
ga5:    lda objs,x
        bmi ga6
        clc
        adc objx,x
        sta objx,x
        bcc ga7
        lda objxh,x
        eor #1
        sta objxh,x
        jmp ga7
ga6:    clc
        adc objx,x
        sta objx,x
        bcs ga7
        lda objxh,x
        eor #1
        sta objxh,x
ga7:    lda objy,x
        sta ma
        lda objx,x
        sta mb
        txa
        pha
        jsr mul            ; distance term of the object
        sta tmp
        pla
        tax
        lda tmp
        and #7
        adc objy,x
        cmp #230
        bcc ga8
        lda #55
ga8:    sta objy,x
        dex
        bpl ga5
        ldx #39            ; hard scroll of two rows
        lda SCREEN+40*10
        pha
        ldx #0
ga9:    lda SCREEN+40*10+1,x
        sta SCREEN+40*10,x
        lda SCREEN+40*11+1,x
        sta SCREEN+40*11,x
        inx
        cpx #39
        bne ga9
        pla
        sta SCREEN+40*11+39
        jsr rnd
        and #$3f
        sta SCREEN+40*10+39
        jsr chkph
ga10:   lda frame          ; wait for the next frame
        cmp lastf
        beq ga10
        sta lastf
        jmp ga4

irqgam: pha
        txa
        pha
        tya
        pha
        lda #1
        sta $d019
        ldx split
        lda splcol,x
        sta $d021
        lda splcol+1,x
        sta $d020
        lda xscr
        cpx #1
        beq ig1
        lda #0
ig1:    ora #$d0           ; multicolour, 38 columns
        sta $d016
        inx
        cpx #3
        bcc ig2
        ldx #0
ig2:    stx split
        lda splrow,x
        sta $d012
        cpx #0
        beq ig3
        jmp ig9
ig3:    inc frame          ; last split: frame work
        bne ig4
        inc frame+1
ig4:    dec xscr
        lda xscr
        and #7
        sta xscr
        ldx #7             ; sprites
        ldy #14
        lda #0
        sta tmp
ig5:    lda objx,x
        sta $d000,y
        lda objy,x
        sta $d001,y
        lda objxh,x
        lsr
        rol tmp
        dey
        dey
        dex
        bpl ig5
        lda tmp
        sta $d010
        lda $d01e          ; collisions
        ora $d01f
        sta tmp
        lda $dc00          ; joysticks
        and $dc01
        sta keys
        inc sweep          ; filter sweep
        lda sweep
        sta $d416
        and #7
        bne ig8
        inc note           ; next note on voice 1 and 2
        lda note
        and #7
        tax
        lda freqhi,x
        sta $d401
        lsr
        sta $d408
        lda #$20           ; gate off, on
        sta $d404
        lda #$21
        sta $d404
        lda note
        and #3
        bne ig8
        lda #$80
        sta $d412
        lda #$81
        sta $d412
ig8:    lda sweep
        sta $d409          ; pulse width
ig9:    pla
        tay
        pla
        tax
        pla
        rti

; ---------------------------------------------------------------------------------------------- phase 3: compute
comp:   lda #<irqtxt
        sta irqvec
        lda #>irqtxt
        sta irqvec+1
        jsr timer
        cli
co1:    jsr crc16
        lda crc
        cmp #$bd           ; CRC-16/CCITT-FALSE of the bytes 0-255
        bne co2
        lda crc+1
        cmp #$3f
        beq co3
co2:    inc errors
co3:    jsr sieve
        lda cnt
        cmp #<309          ; 309 primes below 2048
        bne co4
        lda cnt+1
        cmp #>309
        beq co5
co4:    inc errors
co5:    jsr squares
        lda sum
        cmp #$80           ; sum of i*i for i = 0-255, modulo 65536
        bne co6
        lda sum+1
        cmp #$d5
        beq co7
co6:    inc errors
co7:    lda #0
        sta acc
        ldx #11
        jsr fib
        lda acc
        cmp #89            ; 11th Fibonacci number
        beq co8
        inc errors
co8:    jsr sort
        beq co9
        inc errors
co9:    jsr copy
        beq co10
        inc errors
co10:   inc passes
        bne co11
        inc passes+1
co11:   jsr chkph
        jmp co1

crc16:  lda #$ff
        sta crc
        sta crc+1
        ldy #0
cr1:    tya
        sta BLOCK,y
        iny
        bne cr1
cr2:    lda BLOCK,y
        eor crc+1
        sta crc+1
        ldx #8
cr3:    asl crc
        rol crc+1
        bcc cr4
        lda crc+1
        eor #$10
        sta crc+1
        lda crc
        eor #$21
        sta crc
cr4:    dex
        bne cr3
        iny
        bne cr2
        rts

sieve:  lda #0
        tax
si1:    sta FLAGS,x
        sta FLAGS+$100,x
        sta FLAGS+$200,x
        sta FLAGS+$300,x
        sta FLAGS+$400,x
        sta FLAGS+$500,x
        sta FLAGS+$600,x
        sta FLAGS+$700,x
        inx
        bne si1
        lda #2
        sta prime
si2:    ldy prime
        lda FLAGS,y
        bne si5
        lda prime
        asl
        sta ptr
        lda #>FLAGS
        sta ptr+1
        ldy #0
si3:    lda #1
        sta (ptr),y
        clc
        lda ptr
        adc prime
        sta ptr
        bcc si3
        inc ptr+1
        lda ptr+1
        cmp #>(FLAGS+$800)
        bcc si3
si5:    inc prime
        lda prime
        cmp #46
        bcc si2
        lda #0
        sta cnt
        sta cnt+1
        sta ptr
        lda #>FLAGS
        sta ptr+1
        ldy #2
si6:    lda (ptr),y
        bne si7
        inc cnt
        bne si7
        inc cnt+1
si7:    iny
        bne si6
        inc ptr+1
        lda ptr+1
        cmp #>(FLAGS+$800)
        bne si6
        rts

squares:
        lda #0
        sta sum
        sta sum+1
        sta tmp
sq1:    lda tmp
        sta ma
        sta mb
        jsr mul
        tay
        clc
        lda ma
        adc sum
        sta sum
        tya
        adc sum+1
        sta sum+1
        inc tmp
        bne sq1
        rts

; ma * mb: high byte in A, low byte in ma. Uses X.
mul:    lda #0
        ldx #8
        lsr ma
mu1:    bcc mu2
        clc
        adc mb
mu2:    ror
        ror ma
        dex
        bne mu1
        rts

; Adds the Fibonacci number X to acc.
fib:    cpx #2
        bcc fi1
        dex
        txa
        pha
        jsr fib
        pla
        tax
        dex
        jmp fib
fi1:    txa
        clc
        adc acc
        sta acc
        rts

; Bubble sort of 64 random bytes. Z = 1 when the result is in order.
sort:   ldx #63
so1:    jsr rnd
        sta SORTBUF,x
        dex
        bpl so1
so2:    lda #0
        sta swap
        ldx #0
so3:    lda SORTBUF,x
        cmp SORTBUF+1,x
        bcc so4
        beq so4
        tay
        lda SORTBUF+1,x
        sta SORTBUF,x
        tya
        sta SORTBUF+1,x
        inc swap
so4:    inx
        cpx #63
        bne so3
        lda swap
        bne so2
        ldx #0
so5:    lda SORTBUF+1,x
        cmp SORTBUF,x
        bcc so6
        inx
        cpx #63
        bne so5
        lda #0
        rts
so6:    lda #1
        rts

; Copies 4 pages and compares them. Z = 1 when they are equal.
copy:   lda #<start
        sta ptr
        lda #>start
        sta ptr+1
        lda #<COPYBUF
        sta dst
        lda #>COPYBUF
        sta dst+1
        ldx #4
        ldy #0
cp1:    lda (ptr),y
        sta (dst),y
        iny
        bne cp1
        inc ptr+1
        inc dst+1
        dex
        bne cp1
        lda #>start
        sta ptr+1
        lda #>COPYBUF
        sta dst+1
        ldx #4
cp2:    lda (ptr),y
        cmp (dst),y
        bne cp3
        iny
        bne cp2
        inc ptr+1
        inc dst+1
        dex
        bne cp2
cp3:    rts

; ---------------------------------------------------------------------------------------------- phase 4: bitmap
bitm:   lda #<irqbit
        sta irqvec
        lda #>irqbit
        sta irqvec+1
        ldx #0
bi1:    jsr rnd
        sta BSCREEN,x
        sta BSCREEN+$100,x
        sta BSCREEN+$200,x
        sta BSCREEN+$2e8,x
        inx
        bne bi1
        lda #<BITMAP
        sta ptr
        lda #>BITMAP
        sta ptr+1
        ldy #0
        tya
bi2:    sta (ptr),y
        iny
        bne bi2
        inc ptr+1
        ldx ptr+1
        cpx #>(BITMAP+$2000)
        bne bi2
        ldx #7
bi3:    lda bspx,x
        sta $d000,x
        lda #7
        sta $d027,x
        dex
        bpl bi3
        lda #0
        sta $d010
        sta $d01b
        sta split
        lda #$0f
        sta $d015
        sta $d017
        sta $d01d
        lda #$05
        sta $d01c
        lda $dd00
        and #$fc
        ora #2             ; VIC bank 1
        sta $dd00
        lda #$18           ; screen $4400, bitmap $6000
        sta $d018
        lda #$3b
        sta $d011
        lda #150
        sta $d012
        lda #1
        sta $d01a
        sta $d019
        cli
bi4:    lda #64            ; 64 points, then a test for the end of the phase
        sta cnt
bi5:    jsr rnd
        cmp #200
        bcs bi5
        sta py
        jsr rnd
        sta px
        lda py             ; address = BITMAP + (y / 8) * 320 + (y & 7) + (x & $f8)
        lsr
        lsr
        lsr
        tax
        lda py
        and #7
        clc
        adc rowlo,x
        sta ptr
        lda rowhi,x
        adc #0
        sta ptr+1
        lda px
        and #$f8
        tay
        lda px
        and #7
        tax
        lda (ptr),y
        eor bitmsk,x
        sta (ptr),y
        dec cnt
        bne bi5
        jsr chkph
        jmp bi4

irqbit: pha
        txa
        pha
        lda #1
        sta $d019
        lda split
        eor #1
        sta split
        beq ib1
        lda #$c8           ; lower part: high resolution
        sta $d016
        lda #250
        sta $d012
        jmp ib3
ib1:    lda #$d8           ; upper part: multicolour
        sta $d016
        lda #150
        sta $d012
        inc frame
        bne ib2
        inc frame+1
ib2:    ldx #6
        inc $d000
        dec $d002
        inc $d005
        dec $d007
ib3:    pla
        tax
        pla
        rti

; ---------------------------------------------------------------------------------------------- data
splrow: .byte 50, 130, 210
splcol: .byte 0, 9, 14, 6
freqhi: .byte 17, 19, 21, 22, 25, 28, 32, 34
sidini: .byte $25, $11, $00, $08, $21, $29, $8a    ; voice 1: sawtooth
        .byte $12, $08, $00, $08, $41, $1a, $c9    ; voice 2: pulse
        .byte $00, $30, $00, $00, $81, $08, $f7    ; voice 3: noise
bspx:   .byte 60, 80, 120, 120, 180, 160, 240, 200
bitmsk: .byte 128, 64, 32, 16, 8, 4, 2, 1
rowlo:  .byte $00, $40, $80, $c0, $00, $40, $80, $c0, $00, $40, $80, $c0, $00
        .byte $40, $80, $c0, $00, $40, $80, $c0, $00, $40, $80, $c0, $00
rowhi:  .byte $60, $61, $62, $63, $65, $66, $67, $68, $6a, $6b, $6c, $6d, $6f
        .byte $70, $71, $72, $74, $75, $76, $77, $79, $7a, $7b, $7c, $7e

irqvec: .word 0
mode:   .byte 0            ; 0 = all phases in turn, 1-4 = this phase only
passes: .word 0            ; completed rounds of phase 3
errors: .byte 0            ; wrong results in phase 3
