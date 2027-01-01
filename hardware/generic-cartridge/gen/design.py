"""The netlist of the generic cartridge board: one source for the schematic and for the board.

Each part: reference, library symbol, value, footprint, {pin number: net}. A pin that is not in the map has no
connection. `sch` is the position on the schematic sheet (mm), `pcb` is (x, y, rotation) on the board (mm, origin
at the top left corner of the board, the contacts are at the bottom edge).
"""

PROJECT = 'c64cart'
BOARD_W = 58.42
BOARD_H = 74.0

R0603 = 'Resistor_SMD:R_0603_1608Metric'
C0603 = 'Capacitor_SMD:C_0603_1608Metric'
C0805 = 'Capacitor_SMD:C_0805_2012Metric'
C0402 = 'Capacitor_SMD:C_0402_1005Metric'
SOT23 = 'Package_TO_SOT_SMD:SOT-23'
TSSOP20 = 'Package_SO:TSSOP-20_4.4x6.5mm_P0.65mm'
SW_SMALL = 'Button_Switch_SMD:SW_Push_1P1T_NO_CK_KMR2'
HDR3 = 'Connector_PinHeader_2.54mm:PinHeader_1x03_P2.54mm_Vertical'

PARTS = []


def part(ref, sym, value, fp, pins, sch, pcb, mpn=''):
    PARTS.append(dict(ref=ref, sym=sym, value=value, fp=fp, pins={str(k): v for k, v in pins.items()},
                      sch=sch, pcb=pcb, mpn=mpn))


# ---------------------------------------------------------------- expansion port
PORT_TOP = ['GND', '+5V_PORT', '+5V_PORT', 'C_IRQ', 'C_RW', None, 'C_IO1', 'C_GAME', 'C_EXROM', 'C_IO2',
            'C_ROML', 'C_BA', 'C_DMA', 'C_D7', 'C_D6', 'C_D5', 'C_D4', 'C_D3', 'C_D2', 'C_D1', 'C_D0', 'GND']
PORT_BOTTOM_NAMES = 'ABCDEFHJKLMNPRSTUVWXYZ'
PORT_BOTTOM = ['GND', 'C_ROMH', 'C_RESET', 'C_NMI', 'C_PHI2'] + ['C_A%d' % a for a in range(15, -1, -1)] + ['GND']
PORT_SIGNALS_TOP = ['GND', '+5V', '+5V', '/IRQ', 'R/W', 'DOTCLK', '/IO1', '/GAME', '/EXROM', '/IO2', '/ROML', 'BA',
                    '/DMA', 'D7', 'D6', 'D5', 'D4', 'D3', 'D2', 'D1', 'D0', 'GND']
PORT_SIGNALS_BOTTOM = ['GND', '/ROMH', '/RESET', '/NMI', 'PHI2'] + ['A%d' % a for a in range(15, -1, -1)] + ['GND']

port = {}
for i, net in enumerate(PORT_TOP):
    if net:
        port[str(i + 1)] = net
for name, net in zip(PORT_BOTTOM_NAMES, PORT_BOTTOM):
    port[name] = net
part('J1', 'c64cart:C64_Expansion_Port', 'C64 expansion port', 'c64cart:C64_Expansion_Edge', port,
     (40, 110), (0, BOARD_H, 0))

# ---------------------------------------------------------------- bus buffers (74LVC245 at 3.3 V)
A_PINS = [2, 3, 4, 5, 6, 7, 8, 9]          # side A: the C64
B_PINS = [18, 17, 16, 15, 14, 13, 12, 11]  # side B: the RP2350


def buffer(ref, a_nets, b_nets, dir_net, oe_net, sch, pcb):
    pins = {1: dir_net, 19: oe_net, 10: 'GND', 20: '+3V3'}
    for p, n in zip(A_PINS, a_nets):
        pins[p] = n
    for p, n in zip(B_PINS, b_nets):
        pins[p] = n
    part(ref, 'Logic_LevelTranslator:SN74LVC245APW', '74LVC245A', TSSOP20, pins, sch, pcb, mpn='SN74LVC245APWR')


# Input buffers: DIR high = A to B, /OE low = always on. The order of the bits follows the order of the contacts.
buffer('U2', ['C_A%d' % a for a in range(15, 7, -1)], ['A%d' % a for a in range(15, 7, -1)], '+3V3', 'GND',
       (105, 70), (17.0, 54.0, 90))
buffer('U3', ['C_A%d' % a for a in range(7, -1, -1)], ['A%d' % a for a in range(7, -1, -1)], '+3V3', 'GND',
       (105, 120), (39.0, 54.0, 90))
buffer('U4', ['C_ROMH', 'C_RESET', 'C_PHI2', 'C_RW', 'C_IO1', 'C_IO2', 'C_ROML', 'C_BA'],
       ['ROMH', 'RESET_IN', 'PHI2', 'RW', 'IO1', 'IO2', 'ROML', 'BA'], '+3V3', 'GND',
       (105, 170), (7.0, 42.0, 0))
# Data buffer: the RP2350 controls the direction. Pull-up resistors keep it off and toward the RP2350 at power-on.
buffer('U5', ['C_D%d' % d for d in range(7, -1, -1)], ['D%d' % d for d in range(7, -1, -1)], 'D_DIR', 'D_OE',
       (105, 220), (46.0, 42.0, 180))
part('R1', 'Device:R', '10k', R0603, {1: '+3V3', 2: 'D_DIR'}, (150, 215), (53.5, 36.0, 0))
part('R2', 'Device:R', '10k', R0603, {1: '+3V3', 2: 'D_OE'}, (162, 215), (53.5, 38.0, 0))

# ---------------------------------------------------------------- open-drain drivers
DRIVERS = [('GAME', 'C_GAME'), ('EXROM', 'C_EXROM'), ('IRQ', 'C_IRQ'), ('NMI', 'C_NMI'), ('RESET', 'C_RESET'),
           ('DMA', 'C_DMA')]
for i, (name, line) in enumerate(DRIVERS):
    x = 48 + i * 34
    part('Q%d' % (i + 1), 'Transistor_FET:2N7002', '2N7002', SOT23, {1: name + '_DRV', 2: 'GND', 3: line},
         (x, 252), (8.0 + i * 5.2, 62.5, 0), mpn='2N7002')
    part('R%d' % (i + 3), 'Device:R', '100k', R0603, {1: name + '_DRV', 2: 'GND'},
         (x - 17, 266), (8.0 + i * 5.2, 59.5, 0))

# ---------------------------------------------------------------- RP2350B
mcu = {81: 'GND', 62: 'GND',
       64: '+3V3', 61: 'VREG_AVDD', 63: 'VREG_LX', 65: '+1V1',
       59: '+3V3', 68: '+3V3', 69: '+3V3',
       30: 'XIN', 31: 'XOUT', 33: 'SWCLK', 34: 'SWDIO', 35: 'RUN',
       66: 'USB_DM', 67: 'USB_DP',
       75: 'QSPI_SS', 71: 'QSPI_SCLK', 72: 'QSPI_SD0', 74: 'QSPI_SD1', 73: 'QSPI_SD2', 70: 'QSPI_SD3'}
for p in (5, 15, 24, 29, 41, 50, 60, 76):
    mcu[p] = '+3V3'
for p in (10, 32, 51):
    mcu[p] = '+1V1'
GPIO_PIN = {}
GPIO_PIN.update({g: 77 + g for g in range(0, 4)})
GPIO_PIN.update({4: 1, 5: 2, 6: 3, 7: 4, 8: 6, 9: 7, 10: 8, 11: 9, 12: 11, 13: 12, 14: 13, 15: 14})
GPIO_PIN.update({16: 16, 17: 17, 18: 18, 19: 19, 20: 20, 21: 21, 22: 22, 23: 23, 24: 25, 25: 26, 26: 27, 27: 28})
GPIO_PIN.update({28: 36, 29: 37, 30: 38, 31: 39, 32: 40, 33: 42, 34: 43, 35: 44, 36: 45, 37: 46, 38: 47, 39: 48})
GPIO_PIN.update({40: 49, 41: 52, 42: 53, 43: 54, 44: 55, 45: 56, 46: 57, 47: 58})
GPIO_NET = {}
for a in range(16):
    GPIO_NET[a] = 'A%d' % a
for d in range(8):
    GPIO_NET[16 + d] = 'D%d' % d
for g, n in zip(range(24, 32), ['PHI2', 'RW', 'IO1', 'IO2', 'ROML', 'ROMH', 'BA', 'RESET_IN']):
    GPIO_NET[g] = n
GPIO_NET[32] = 'D_DIR'
GPIO_NET[33] = 'D_OE'
for g, (n, _) in zip(range(34, 40), DRIVERS):
    GPIO_NET[g] = n + '_DRV'
for b in range(4):
    GPIO_NET[40 + b] = 'BTN%d' % (b + 1)
GPIO_NET[44] = 'UART_TX'
GPIO_NET[45] = 'UART_RX'
GPIO_NET[46] = 'LED'
GPIO_NET[47] = 'PSRAM_CS'
for g, n in GPIO_NET.items():
    mcu[GPIO_PIN[g]] = n
part('U1', 'MCU_RaspberryPi:RP2350B', 'RP2350B', 'Package_DFN_QFN:QFN-80-1EP_10x10mm_P0.4mm_EP3.4x3.4mm_ThermalVias', mcu,
     (228, 115), (29.21, 31.0, 0))

# Supply of the RP2350: decoupling and the core regulator in the chip.
for i in range(8):
    part('C%d' % (i + 1), 'Device:C', '100n', C0402, {1: '+3V3', 2: 'GND'}, (300 + i * 10, 30), None)
for i in range(3):
    part('C%d' % (i + 9), 'Device:C', '100n', C0402, {1: '+1V1', 2: 'GND'}, (300 + i * 10, 60), None)
for i in range(3):
    part('C%d' % (i + 12), 'Device:C', '100n', C0402, {1: '+3V3', 2: 'GND'}, (340 + i * 10, 60), None)
part('C15', 'Device:C', '4u7', C0603, {1: '+3V3', 2: 'GND'}, (300, 90), None)
part('R9', 'Device:R', '33R', R0603, {1: '+3V3', 2: 'VREG_AVDD'}, (312, 90), None)
part('C16', 'Device:C', '4u7', C0603, {1: 'VREG_AVDD', 2: 'GND'}, (324, 90), None)
part('L1', 'Device:L', '3u3', 'Inductor_SMD:L_Abracon_AOTA-B201610S',
     {1: 'VREG_LX', 2: '+1V1'}, (336, 90), None, mpn='AOTA-B201610S3R3-101-T')
part('C17', 'Device:C', '4u7', C0603, {1: '+1V1', 2: 'GND'}, (348, 90), None)
part('C18', 'Device:C', '4u7', C0603, {1: '+1V1', 2: 'GND'}, (360, 90), None)

# Crystal.
part('Y1', 'Device:Crystal_GND24', '12MHz', 'Crystal:Crystal_SMD_3225-4Pin_3.2x2.5mm',
     {1: 'XIN', 2: 'GND', 3: 'XTAL_R', 4: 'GND'}, (300, 125), None, mpn='ABM8-272-T3')
part('C19', 'Device:C', '15p', C0603, {1: 'XIN', 2: 'GND'}, (322, 125), None)
part('C20', 'Device:C', '15p', C0603, {1: 'XTAL_R', 2: 'GND'}, (334, 125), None)
part('R10', 'Device:R', '1k', R0603, {1: 'XTAL_R', 2: 'XOUT'}, (346, 125), None)

# Flash and PSRAM on the QSPI bus.
QSPI = {6: 'QSPI_SCLK', 5: 'QSPI_SD0', 2: 'QSPI_SD1', 3: 'QSPI_SD2', 7: 'QSPI_SD3', 4: 'GND', 8: '+3V3'}
part('U7', 'Memory_Flash:W25Q128JVS', 'W25Q128JV', 'Package_SO:SOIC-8_5.3x5.3mm_P1.27mm',
     {**QSPI, 1: 'QSPI_SS'}, (300, 165), None, mpn='W25Q128JVSIQ')
part('U8', 'Memory_RAM:APS6404L-3SQRx-SN', 'APS6404L', 'Package_SO:SOIC-8_3.9x4.9mm_P1.27mm',
     {**QSPI, 1: 'PSRAM_CS'}, (352, 165), None, mpn='APS6404L-3SQR-SN')
part('C21', 'Device:C', '100n', C0603, {1: '+3V3', 2: 'GND'}, (322, 158), None)
part('C22', 'Device:C', '100n', C0603, {1: '+3V3', 2: 'GND'}, (376, 158), None)
part('R11', 'Device:R', '10k', R0603, {1: '+3V3', 2: 'PSRAM_CS'}, (387, 158), None)
part('R12', 'Device:R', '10k', R0603, {1: '+3V3', 2: 'QSPI_SS'}, (398, 158), None)
part('R13', 'Device:R', '1k', R0603, {1: 'QSPI_SS', 2: 'BOOT_SW'}, (300, 200), None)
part('SW1', 'Switch:SW_Push', 'BOOTSEL', SW_SMALL, {1: 'BOOT_SW', 2: 'GND'}, (320, 205), None)
part('R14', 'Device:R', '10k', R0603, {1: '+3V3', 2: 'RUN'}, (340, 200), None)
part('SW2', 'Switch:SW_Push', 'RUN', SW_SMALL, {1: 'RUN', 2: 'GND'}, (360, 205), None)

# USB-C: programming, console, and a second source of 5 V.
part('J2', 'Connector:USB_C_Receptacle_USB2.0_16P', 'USB-C',
     'Connector_USB:USB_C_Receptacle_GCT_USB4105-xx-A_16P_TopMnt_Horizontal',
     {'A1': 'GND', 'A12': 'GND', 'B1': 'GND', 'B12': 'GND', 'SH': 'GND',
      'A4': 'VBUS', 'A9': 'VBUS', 'B4': 'VBUS', 'B9': 'VBUS',
      'A5': 'CC1', 'B5': 'CC2', 'A6': 'USB_CP', 'B6': 'USB_CP', 'A7': 'USB_CM', 'B7': 'USB_CM'},
     (40, 40), None)
part('R15', 'Device:R', '5k1', R0603, {1: 'CC1', 2: 'GND'}, (75, 30), None)
part('R16', 'Device:R', '5k1', R0603, {1: 'CC2', 2: 'GND'}, (87, 30), None)
part('R17', 'Device:R', '27R', R0603, {1: 'USB_CP', 2: 'USB_DP'}, (99, 30), None)
part('R18', 'Device:R', '27R', R0603, {1: 'USB_CM', 2: 'USB_DM'}, (111, 30), None)

# Supply: the port or USB, whichever is higher, through one diode each; then 3.3 V.
part('D1', 'Device:D_Schottky', 'B5819W', 'Diode_SMD:D_SOD-123', {2: '+5V_PORT', 1: 'VSYS'}, (133, 30), None, mpn='B5819W')
part('D2', 'Device:D_Schottky', 'B5819W', 'Diode_SMD:D_SOD-123', {2: 'VBUS', 1: 'VSYS'}, (163, 30), None, mpn='B5819W')
part('C23', 'Device:C', '10u', C0805, {1: 'VSYS', 2: 'GND'}, (184, 30), None)
part('U6', 'Regulator_Linear:AP2112K-3.3', 'AP2112K-3.3', 'Package_TO_SOT_SMD:SOT-23-5',
     {1: 'VSYS', 3: 'VSYS', 2: 'GND', 5: '+3V3'}, (206, 30), None, mpn='AP2112K-3.3TRG1')
part('C24', 'Device:C', '10u', C0805, {1: '+3V3', 2: 'GND'}, (228, 30), None)
part('C25', 'Device:C', '10u', C0805, {1: '+5V_PORT', 2: 'GND'}, (240, 30), None)
for i in range(4):
    part('C%d' % (26 + i), 'Device:C', '100n', C0603, {1: '+3V3', 2: 'GND'}, (150 + i * 10, 110 + 0 * i), None)

# Buttons, lamp, headers.
for b in range(4):
    part('SW%d' % (b + 3), 'Switch:SW_Push', 'BTN%d' % (b + 1), 'Button_Switch_THT:SW_PUSH_6mm',
         {1: 'BTN%d' % (b + 1), 2: 'GND'}, (34 + (b % 2) * 28, 165 + (b // 2) * 14), None)
part('R19', 'Device:R', '1k', R0603, {1: 'LED', 2: 'LED_A'}, (30, 200), None)
part('D3', 'Device:LED', 'green', 'LED_SMD:LED_0603_1608Metric', {2: 'LED_A', 1: 'GND'}, (52, 205), None)
part('J3', 'Connector_Generic:Conn_01x03', 'SWD', HDR3, {1: 'SWCLK', 2: 'GND', 3: 'SWDIO'}, (45, 225), None)
part('J4', 'Connector_Generic:Conn_01x03', 'UART', HDR3, {1: 'UART_TX', 2: 'UART_RX', 3: 'GND'}, (80, 225), None)

# Nets that have a supply pin but no supply output in the schematic get a power flag.
POWER_FLAGS = ['GND', '+5V_PORT', 'VBUS', 'VSYS', '+1V1', 'VREG_AVDD']
