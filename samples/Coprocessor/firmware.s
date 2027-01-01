# Mandelbrot zoom: the firmware of the co-processor (RISC-V, RV32IM, two cores).
#
# At each request from the C64 the two cores calculate one multicolour bitmap (160 x 200 pixels, 8,000 bytes)
# into the RAM at BITMAP and then signal the C64, which copies the bytes through the data port at $DE22.
# Core 0 calculates the even character rows, core 1 the odd ones. A core that has no work waits in WFI,
# which costs no time on the host. No trap handler is necessary: the global interrupt enable stays off, and WFI
# continues when an interrupt that is enabled in mie becomes pending.
#
# Numbers are fixed point with 26 fraction bits (FRAC).

        .equ MMIO,     0xF0000000
        .equ SIGNAL,   0x20             # read: bit 0 request from the C64; write: bit 0 acknowledge, bit 1 signal the C64
        .equ SOFT_SET, 0x50             # software interrupt: set for the cores in the mask
        .equ SOFT_CLR, 0x54
        .equ CORE1,    0x84             # write an address: start core 1
        .equ BITMAP,   0x10000
        .equ FRAC,     26
        .equ ONE,      1 << FRAC
        .equ MAXIT,    64
        .equ FRAMES,   40               # images in one zoom
        .equ CENTER_X,  -6784706        # -0.1011 * ONE
        .equ CENTER_Y,  64176207        #  0.9563 * ONE
        .equ STEP0,      1258291        # first pixel height: 3 / 160 * ONE

_start: li   s0, MMIO
        la   t0, core1
        sw   t0, CORE1(s0)
        li   t0, 0x808                  # mie: external interrupt (C64) and software interrupt (core 1)
        csrw mie, t0

next:   wfi                             # wait for the request of the C64
        lw   t0, SIGNAL(s0)
        andi t0, t0, 1
        beqz t0, next
        li   t0, 1
        sw   t0, SIGNAL(s0)             # acknowledge

        la   t1, frame                  # the zoom: each image shows 7/8 of the one before
        lw   t2, 0(t1)
        la   t3, step
        lw   t4, 0(t3)
        srli t5, t4, 3
        sub  t4, t4, t5
        addi t2, t2, 1
        li   t5, FRAMES
        blt  t2, t5, keep
        li   t2, 0
        li   t4, STEP0
keep:   sw   t2, 0(t1)
        sw   t4, 0(t3)

        la   t0, done1
        sw   zero, 0(t0)
        li   t0, 2
        sw   t0, SOFT_SET(s0)           # core 1: go
        li   a0, 0
        call render                     # the even rows
wait1:  la   t0, done1
        lw   t0, 0(t0)
        bnez t0, ready
        wfi                             # core 1 sets the software interrupt of core 0 when it is done
        j    wait1
ready:  li   t0, 1
        sw   t0, SOFT_CLR(s0)
        li   t0, 2
        sw   t0, SIGNAL(s0)             # the image is complete: signal the C64
        j    next

core1:  li   s0, MMIO
        li   t0, 0x008                  # mie: software interrupt
        csrw mie, t0
idle1:  wfi
        li   t0, 2
        sw   t0, SOFT_CLR(s0)
        li   a0, 1
        call render                     # the odd rows
        la   t0, done1
        li   t1, 1
        sw   t1, 0(t0)
        sw   t1, SOFT_SET(s0)           # wake core 0
        j    idle1

# render: a0 = 0 for the even character rows, 1 for the odd ones. A leaf routine (no stack).
#   s1 step   s2 real part of the left pixel   s3 imaginary part of the top line
#   s4 row    s5 column   s6 line in the row   s7 pixel in the byte   s8 address   s9 the byte
render: la   t0, step
        lw   s1, 0(t0)
        li   t0, 160                    # a pixel is two units wide: left = centre - 80 * 2 * step
        mul  t0, t0, s1
        li   s2, CENTER_X
        sub  s2, s2, t0
        li   t0, 100
        mul  t0, t0, s1
        li   s3, CENTER_Y
        sub  s3, s3, t0
        mv   s4, a0
row:    li   t0, 320
        mul  s8, s4, t0
        li   t0, BITMAP
        add  s8, s8, t0
        li   s5, 0
col:    li   s6, 0
line:   slli t0, s4, 3                  # ci = top + (row * 8 + line) * step
        add  t0, t0, s6
        mul  t0, t0, s1
        add  a3, s3, t0
        li   s9, 0
        li   s7, 0
pixel:  slli t0, s5, 2                  # cr = left + (column * 4 + pixel) * 2 * step
        add  t0, t0, s7
        mul  t0, t0, s1
        slli t0, t0, 1
        add  a2, s2, t0

        li   a4, 0                      # zr
        li   a5, 0                      # zi
        li   a6, 0                      # iterations
iter:   mul  t0, a4, a4                 # zr * zr
        mulh t1, a4, a4
        srli t0, t0, FRAC
        slli t1, t1, 32 - FRAC
        or   t3, t0, t1
        mul  t0, a5, a5                 # zi * zi
        mulh t1, a5, a5
        srli t0, t0, FRAC
        slli t1, t1, 32 - FRAC
        or   t4, t0, t1
        add  t0, t3, t4
        li   t1, 4 * ONE
        bgt  t0, t1, out                # |z| > 2: the point is outside
        mul  t0, a4, a5                 # zi = 2 * zr * zi + ci
        mulh t1, a4, a5
        srli t0, t0, FRAC - 1
        slli t1, t1, 33 - FRAC
        or   a5, t0, t1
        add  a5, a5, a3
        sub  a4, t3, t4                 # zr = zr * zr - zi * zi + cr
        add  a4, a4, a2
        addi a6, a6, 1
        li   t0, MAXIT
        blt  a6, t0, iter
        li   t0, 0                      # inside: colour 0
        j    put
out:    li   t1, 3                      # outside: colours 1 to 3 in bands
        remu t0, a6, t1
        addi t0, t0, 1
put:    slli s9, s9, 2
        or   s9, s9, t0
        addi s7, s7, 1
        li   t0, 4
        blt  s7, t0, pixel
        sb   s9, 0(s8)
        addi s8, s8, 1
        addi s6, s6, 1
        li   t0, 8
        blt  s6, t0, line
        addi s5, s5, 1
        li   t0, 40
        blt  s5, t0, col
        addi s4, s4, 2
        li   t0, 25
        blt  s4, t0, row
        ret

        .align 2
step:   .word STEP0
frame:  .word 0
done1:  .word 0
