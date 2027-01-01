"""Writes c64cart.kicad_pcb from design.py: outline, footprints at their positions, nets, zones. No tracks.

Run with the Python of KiCad (it has the pcbnew module):  <KiCad>/bin/python gen/gen_pcb.py
The script stops if the board file has tracks, because it writes a new board without them. Give --force to
write the board nevertheless.
"""
import json
import os
import sys
import uuid

import pcbnew

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import design as D  # noqa: E402
import gen_sch as S  # noqa: E402

OUT = os.path.dirname(HERE)
SHARE = os.environ.get('KICAD_SHARE', os.path.expandvars(r'%LOCALAPPDATA%\Programs\KiCad\10.0\share\kicad'))
NS = uuid.UUID('6f0c64ca-0000-4000-8000-00000000c64c')
OX, OY = 100.0, 50.0            # position of the board on the page
W, H = D.BOARD_W, D.BOARD_H
CX, CY = 29.21, 31.0            # centre of the RP2350
INSIDE = 35.56                  # depth from the contact edge that is inside the computer

# ref: (x, y, rotation, side)
PLACE = {
    'J1': (0, H, 0, 'F'),
    'U1': (CX, CY, 0, 'F'),
    'U4': (9.0, 50.0, 90, 'F'), 'U2': (24.0, 50.0, 90, 'F'), 'U3': (44.5, 49.0, 90, 'F'), 'U5': (44.5, 58.5, 90, 'F'),
    'C26': (9.0, 45.0, 0, 'F'), 'C27': (24.0, 45.0, 0, 'F'), 'C28': (44.5, 44.0, 0, 'F'), 'C29': (50.3, 58.5, 90, 'F'),
    'R1': (38.5, 56.4, 0, 'F'), 'R2': (38.5, 58.4, 0, 'F'),
    'Y1': (29.2, 41.8, 0, 'F'), 'C19': (25.6, 41.8, 90, 'F'), 'C20': (32.8, 41.8, 90, 'F'), 'R10': (34.8, 41.8, 90, 'F'),
    'U7': (14.0, 19.0, 0, 'F'), 'U8': (25.5, 19.0, 0, 'F'), 'C21': (14.0, 14.6, 0, 'F'), 'C22': (25.5, 14.8, 0, 'F'),
    'R11': (30.5, 15.0, 0, 'F'), 'R12': (9.0, 14.6, 0, 'F'), 'R13': (8.0, 23.6, 0, 'F'), 'SW1': (4.5, 12.5, 0, 'F'),
    'R14': (50.5, 28.0, 90, 'F'), 'SW2': (53.8, 28.0, 90, 'F'),
    'C15': (32.0, 23.0, 90, 'F'), 'L1': (35.5, 22.6, 0, 'F'), 'C17': (38.6, 22.6, 90, 'F'), 'C18': (40.4, 22.6, 90, 'F'),
    'R9': (42.6, 22.6, 90, 'F'), 'C16': (44.4, 22.6, 90, 'F'),
    # The board edge line of the USB connector footprint is 3.675 mm from its origin.
    'J2': (CX, 3.675, 180, 'F'), 'R15': (23.0, 10.8, 90, 'F'), 'R16': (35.4, 10.8, 90, 'F'),
    'R17': (28.0, 11.6, 90, 'F'), 'R18': (30.4, 11.6, 90, 'F'),
    'D2': (40.5, 11.0, 0, 'F'), 'D1': (44.5, 18.5, 0, 'F'), 'U6': (49.5, 13.5, 0, 'F'),
    'C23': (45.5, 13.5, 90, 'F'), 'C24': (53.5, 13.5, 90, 'F'), 'C25': (4.0, 60.0, 90, 'F'),
    'SW3': (3.5, 3.5, 0, 'F'), 'SW4': (13.0, 3.5, 0, 'F'), 'SW5': (39.0, 3.5, 0, 'F'), 'SW6': (48.5, 3.5, 0, 'F'),
    'D3': (36.8, 13.4, 0, 'F'), 'R19': (36.8, 15.4, 0, 'F'),
    'J3': (2.6, 16.5, 0, 'F'), 'J4': (2.6, 26.0, 0, 'F'),
}
for i in range(6):
    PLACE['Q%d' % (i + 1)] = (9.0 + i * 4.8, 62.6, 0, 'F')
    PLACE['R%d' % (i + 3)] = (9.0 + i * 4.8, 59.6, 0, 'F')


def under_chip(pin, shift=0.0):
    """Position on the bottom side below a pin of the QFN-80, 3.3 mm from the centre line of that side."""
    side, idx = (pin - 1) // 20, (pin - 1) % 20
    t = (idx - 9.5) * 0.4 + shift
    return {0: (CX - 3.3, CY + t, 0), 1: (CX + t, CY + 3.3, 90), 2: (CX + 3.3, CY - t, 0),
            3: (CX - t, CY - 3.3, 90)}[side]


CAP_PIN = {1: (5, 0), 2: (15, 0), 3: (24, 0), 4: (29, 0), 5: (41, 0), 6: (50, -0.5), 7: (60, 0.5), 8: (76, -0.8),
           9: (10, 0), 10: (32, 0), 11: (51, 0.5), 12: (59, -0.5), 13: (68, -0.5), 14: (69, 0.5)}
for c, (pin, shift) in CAP_PIN.items():
    x, y, r = under_chip(pin, shift)
    PLACE['C%d' % c] = (x, y, r, 'B')


def mm(v):
    return pcbnew.FromMM(v)


def pt(x, y):
    return pcbnew.VECTOR2I(mm(OX + x), mm(OY + y))


def line(board, x1, y1, x2, y2, layer=pcbnew.Edge_Cuts, width=0.1):
    s = pcbnew.PCB_SHAPE(board)
    s.SetShape(pcbnew.SHAPE_T_SEGMENT)
    s.SetStart(pt(x1, y1))
    s.SetEnd(pt(x2, y2))
    s.SetLayer(layer)
    s.SetWidth(mm(width))
    board.Add(s)


def zone(board, net, layer, x1, y1, x2, y2, name):
    z = pcbnew.ZONE(board)
    z.SetLayer(layer)
    z.SetNetCode(net.GetNetCode())
    z.SetZoneName(name)
    o = z.Outline()
    o.NewOutline()
    for x, y in ((x1, y1), (x2, y1), (x2, y2), (x1, y2)):
        o.Append(mm(OX + x), mm(OY + y))
    z.SetLocalClearance(mm(0.2))
    z.SetMinThickness(mm(0.2))
    z.SetPadConnection(pcbnew.ZONE_CONNECTION_THERMAL)
    z.SetThermalReliefGap(mm(0.25))
    z.SetThermalReliefSpokeWidth(mm(0.3))
    board.Add(z)
    return z


POWER_NETS = ['GND', '+3V3', '+1V1', '+5V_PORT', 'VBUS', 'VSYS', 'VREG_LX', 'VREG_AVDD']


def write_project():
    """The project file holds the design rules and the net classes."""
    def netclass(name, width, clearance):
        return {'name': name, 'clearance': clearance, 'track_width': width, 'via_diameter': 0.5, 'via_drill': 0.25,
                'microvia_diameter': 0.3, 'microvia_drill': 0.1, 'diff_pair_gap': 0.2, 'diff_pair_width': 0.2,
                'diff_pair_via_gap': 0.25, 'wire_width': 6, 'bus_width': 12, 'line_style': 0,
                'pcb_color': 'rgba(0, 0, 0, 0.000)', 'schematic_color': 'rgba(0, 0, 0, 0.000)', 'priority': 0}
    default = netclass('Default', 0.15, 0.15)
    default['priority'] = 2147483647
    pro = {
        'board': {'design_settings': {'rules': {
            'min_clearance': 0.127, 'min_track_width': 0.127, 'min_via_diameter': 0.45,
            'min_through_hole_diameter': 0.2, 'min_via_annular_width': 0.1, 'min_hole_clearance': 0.15,
            'min_hole_to_hole': 0.25, 'min_copper_edge_clearance': 0.25, 'min_silk_clearance': 0.0,
            'min_text_height': 0.7, 'min_text_thickness': 0.08, 'solder_mask_to_copper_clearance': 0.0,
            'min_connection': 0.0, 'min_microvia_diameter': 0.2, 'min_microvia_drill': 0.1,
            'min_resolved_spokes': 1, 'min_groove_width': 0.0, 'max_error': 0.005, 'use_height_for_length_calcs': True},
            'track_widths': [0.0, 0.15, 0.2, 0.4], 'via_dimensions': [{'diameter': 0.0, 'drill': 0.0},
                                                                    {'diameter': 0.5, 'drill': 0.25}]}},
        'meta': {'filename': D.PROJECT + '.kicad_pro', 'version': 3},
        'net_settings': {'classes': [default, netclass('Power', 0.4, 0.15)], 'meta': {'version': 4},
                         'netclass_patterns': [{'netclass': 'Power', 'pattern': '/' + n} for n in POWER_NETS]},
    }
    with open(os.path.join(OUT, D.PROJECT + '.kicad_pro'), 'w', encoding='utf-8', newline='\n') as f:
        json.dump(pro, f, indent=2)
        f.write('\n')


def main():
    path = os.path.join(OUT, D.PROJECT + '.kicad_pcb')
    if os.path.exists(path) and '--force' not in sys.argv:
        tracks = len(pcbnew.LoadBoard(path).GetTracks())
        if tracks:
            raise SystemExit('%s has %d tracks and vias. This script writes a board without tracks; '
                             'give --force to replace it.' % (os.path.basename(path), tracks))
    write_project()
    board = pcbnew.CreateEmptyBoard()
    board.SetCopperLayerCount(4)
    ds = board.GetDesignSettings()
    ds.SetBoardThickness(mm(1.6))
    ds.m_TrackMinWidth = mm(0.127)
    ds.m_MinClearance = mm(0.127)
    ds.m_ViasMinSize = mm(0.45)
    ds.m_MinThroughDrill = mm(0.2)
    ds.m_CopperEdgeClearance = mm(0.3)

    # Outline: square corners at the contact edge, round corners (1.5 mm) at the far edge.
    r = 1.5
    line(board, 0, r, 0, H)
    line(board, 0, H, W, H)
    line(board, W, H, W, r)
    line(board, r, 0, W - r, 0)
    for cx, cy, sx, sy, ex, ey in ((r, r, 0, r, r, 0), (W - r, r, W - r, 0, W, r)):
        a = pcbnew.PCB_SHAPE(board)
        a.SetShape(pcbnew.SHAPE_T_ARC)
        a.SetCenter(pt(cx, cy))
        a.SetStart(pt(sx, sy))
        a.SetArcAngleAndEnd(pcbnew.EDA_ANGLE(90, pcbnew.DEGREES_T))
        a.SetLayer(pcbnew.Edge_Cuts)
        a.SetWidth(mm(0.1))
        board.Add(a)

    nets = {}

    def net(name, local=True):
        if name not in nets:
            # A local label on the root sheet gives the net name '/NAME' in KiCad.
            n = pcbnew.NETINFO_ITEM(board, '/' + name if local else name)
            board.Add(n)
            nets[name] = n
        return nets[name]

    root = str(uuid.uuid5(NS, 'root'))
    missing = []
    for p in D.PARTS:
        lib, name = p['fp'].split(':')
        libdir = os.path.join(OUT, lib + '.pretty') if lib == D.PROJECT else os.path.join(
            SHARE, 'footprints', lib + '.pretty')
        fp = pcbnew.FootprintLoad(libdir, name)
        if fp is None:
            raise SystemExit('%s: no footprint %s' % (p['ref'], p['fp']))
        if p['ref'] not in PLACE:
            missing.append(p['ref'])
            continue
        x, y, rot, side = PLACE[p['ref']]
        fp.SetFPID(pcbnew.LIB_ID(lib, name))
        fp.SetReference(p['ref'])
        fp.SetValue(p['value'])
        fp.SetPath(pcbnew.KIID_PATH('/' + str(uuid.uuid5(NS, 'sym/' + p['ref']))))
        fp.SetSheetname('/')
        fp.SetSheetfile(D.PROJECT + '.kicad_sch')
        if p.get('mpn'):
            fp.SetField('MPN', p['mpn'])
            for f in fp.GetFields():
                if f.GetName() == 'MPN':
                    f.SetVisible(False)
        board.Add(fp)
        fp.SetPosition(pt(x, y))
        if side == 'B':
            fp.Flip(fp.GetPosition(), pcbnew.FLIP_DIRECTION_LEFT_RIGHT)
        fp.SetOrientationDegrees(rot)
        if p['ref'] != 'J1':
            for pad in fp.Pads():
                inside = pcbnew.ToMM(pad.GetPosition().y) - OY > H - INSIDE
                if inside and pad.GetAttribute() == pcbnew.PAD_ATTRIB_PTH:
                    raise SystemExit('%s: a through-hole part is in the %g mm of the board that are inside the '
                                     'computer' % (p['ref'], INSIDE))
        numbers = set()
        slib, sname = p['sym'].split(':')
        names = {}
        for unit in S.find(S.flat_symbol(slib, sname), 'symbol'):
            for pin in S.find(unit, 'pin'):
                names[str(S.first(pin, 'number')[1])] = str(S.first(pin, 'name')[1])
        for pad in fp.Pads():
            numbers.add(pad.GetNumber())
            n = p['pins'].get(pad.GetNumber())
            if n:
                pad.SetNet(net(n))
            elif pad.GetNumber() in names:
                # The name that KiCad gives to the net of a pin with a no-connect mark.
                pin = names[pad.GetNumber()]
                middle = '' if pin in ('', '~') else pin + '-'
                pad.SetNet(net('unconnected-(%s-%sPad%s)' % (p['ref'], middle, pad.GetNumber()), local=False))
        for pin in p['pins']:
            if pin not in numbers:
                raise SystemExit('%s: the footprint %s has no pad %s' % (p['ref'], p['fp'], pin))
    if missing:
        raise SystemExit('no position for: %s' % ' '.join(missing))

    # Planes. No inner copper below the contacts (bevel), thus the planes stop 9 mm from the contact edge.
    zone(board, net('GND'), pcbnew.In1_Cu, 0.5, 0.5, W - 0.5, H - 9.0, 'GND plane')
    zone(board, net('+3V3'), pcbnew.In2_Cu, 0.5, 0.5, W - 0.5, H - 9.0, '+3V3 plane')
    zone(board, net('GND'), pcbnew.F_Cu, 0.5, 0.5, W - 0.5, H - 9.0, 'GND top')
    zone(board, net('GND'), pcbnew.B_Cu, 0.5, 0.5, W - 0.5, H - 9.0, 'GND bottom')

    t = pcbnew.PCB_TEXT(board)
    t.SetText('Generic cartridge RP2350B  rev 0.1')
    t.SetLayer(pcbnew.B_SilkS)
    t.SetPosition(pt(W / 2, 44.5))
    t.SetMirrored(True)
    t.SetTextSize(pcbnew.VECTOR2I(mm(1.0), mm(1.0)))
    t.SetTextThickness(mm(0.15))
    board.Add(t)

    pcbnew.ZONE_FILLER(board).Fill(board.Zones())
    pcbnew.SaveBoard(path, board)
    print('%d footprints, %d nets' % (len(board.GetFootprints()), len(nets)))


if __name__ == '__main__':
    main()
