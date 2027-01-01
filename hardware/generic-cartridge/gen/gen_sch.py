"""Writes c64cart.kicad_sch, the project symbol library and the library tables from design.py.

Run with the Python of KiCad or any Python 3:  python gen/gen_sch.py
Each pin gets a short wire and a net label; pins without a net get a no-connect mark.
"""
import copy
import os
import sys
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from sexpr import parse, dump, find, first, Q  # noqa: E402
import design as D  # noqa: E402

OUT = os.path.dirname(HERE)
SHARE = os.environ.get('KICAD_SHARE', os.path.expandvars(r'%LOCALAPPDATA%\Programs\KiCad\10.0\share\kicad'))
NS = uuid.UUID('6f0c64ca-0000-4000-8000-00000000c64c')


def uid(key):
    return Q(str(uuid.uuid5(NS, key)))


def num(v):
    s = ('%.4f' % v).rstrip('0').rstrip('.')
    return '0' if s in ('-0', '') else s


def font(hide=False, justify=None, size=1.27):
    e = ['effects', ['font', ['size', num(size), num(size)]]]
    if justify:
        e.append(['justify'] + justify.split())
    if hide:
        e.append(['hide', 'yes'])
    return e


# ---------------------------------------------------------------- project symbol library
def port_symbol():
    body = ['symbol', Q('C64_Expansion_Port_0_1'),
            ['rectangle', ['start', '-12.7', '30.48'], ['end', '12.7', '-30.48'],
             ['stroke', ['width', '0.254'], ['type', 'default']], ['fill', ['type', 'background']]]]
    pins = ['symbol', Q('C64_Expansion_Port_1_1')]
    for i in range(22):
        y = 26.67 - i * 2.54
        pins.append(['pin', 'passive', 'line', ['at', '-17.78', num(y), '0'], ['length', '5.08'],
                     ['name', Q(D.PORT_SIGNALS_TOP[i]), font()], ['number', Q(str(i + 1)), font()]])
        pins.append(['pin', 'passive', 'line', ['at', '17.78', num(y), '180'], ['length', '5.08'],
                     ['name', Q(D.PORT_SIGNALS_BOTTOM[i]), font()],
                     ['number', Q(D.PORT_BOTTOM_NAMES[i]), font()]])
    sym = ['symbol', Q('C64_Expansion_Port'), ['pin_names', ['offset', '1.016']],
           ['exclude_from_sim', 'no'], ['in_bom', 'yes'], ['on_board', 'yes'],
           ['property', Q('Reference'), Q('J'), ['at', '0', '33.02', '0'], font()],
           ['property', Q('Value'), Q('C64_Expansion_Port'), ['at', '0', '-33.02', '0'], font()],
           ['property', Q('Footprint'), Q('c64cart:C64_Expansion_Edge'), ['at', '0', '0', '0'], font(hide=True)],
           ['property', Q('Datasheet'), Q(''), ['at', '0', '0', '0'], font(hide=True)],
           ['property', Q('Description'),
            Q('Commodore 64 expansion port, card edge, 2 x 22 contacts. 1-22 top side, A-Z bottom side'),
            ['at', '0', '0', '0'], font(hide=True)],
           body, pins]
    return ['kicad_symbol_lib', ['version', '20251024'], ['generator', Q('c64cart_gen')],
            ['generator_version', Q('10.0')], sym]


_libs = {}


def library(name):
    if name not in _libs:
        if name == D.PROJECT:
            _libs[name] = port_symbol()
        else:
            with open(os.path.join(SHARE, 'symbols', name + '.kicad_sym'), encoding='utf-8') as f:
                _libs[name] = parse(f.read())
    return _libs[name]


def flat_symbol(lib, name):
    """The symbol with its parent ('extends') merged in, as a schematic stores it."""
    for s in find(library(lib), 'symbol'):
        if s[1] == name:
            ext = first(s, 'extends')
            if not ext:
                return copy.deepcopy(s)
            parent = flat_symbol(lib, ext[1])
            pname = parent[1]
            out = ['symbol', Q(name)]
            for x in parent[2:]:
                if isinstance(x, list) and x[0] == 'property':
                    continue
                if isinstance(x, list) and x[0] == 'symbol':
                    x[1] = Q(name + x[1][len(pname):])
                out.append(x)
            units = [x for x in out if isinstance(x, list) and x[0] == 'symbol']
            out = [x for x in out if x not in units] + find(s, 'property') + units
            return out
    raise KeyError(lib + ':' + name)


def symbol_pins(sym):
    pins = []
    for unit in find(sym, 'symbol'):
        for p in find(unit, 'pin'):
            at = first(p, 'at')
            pins.append(dict(number=str(first(p, 'number')[1]), type=p[1], x=float(at[1]), y=float(at[2]),
                             angle=int(float(at[3]))))
    return pins


OUTWARD = {0: (-1, 0), 180: (1, 0), 90: (0, 1), 270: (0, -1)}       # on the sheet (y down)
LABEL = {(-1, 0): (180, 'right bottom'), (1, 0): (0, 'left bottom'), (0, -1): (90, 'left bottom'),
         (0, 1): (270, 'right bottom')}
STUB = 2.54


def build():
    root = uid('root')
    items = []
    lib_symbols = ['lib_symbols']
    used = {}
    parts = list(D.PARTS)
    for i, net in enumerate(D.POWER_FLAGS):
        parts.append(dict(ref='#FLG%02d' % (i + 1), sym='power:PWR_FLAG', value='PWR_FLAG', fp='', pins={'1': net},
                          sch=(40 + i * 15, 280), flag=True))
    nets = {}
    for p in parts:
        lib, name = p['sym'].split(':')
        if p['sym'] not in used:
            s = flat_symbol(lib, name)
            used[p['sym']] = symbol_pins(s)
            s[1] = Q(p['sym'])
            lib_symbols.append(s)
        pins = used[p['sym']]
        X = round(p['sch'][0] / 1.27) * 1.27
        Y = round(p['sch'][1] / 1.27) * 1.27
        known = {q['number'] for q in pins}
        for n in p['pins']:
            if n not in known:
                raise SystemExit('%s: the symbol has no pin %s' % (p['ref'], n))
        minx = min(q['x'] for q in pins)
        maxy = max(q['y'] for q in pins)
        two_pin = len(pins) <= 2 or p.get('flag')
        if two_pin:
            ref_at, val_at, just = (X + 2.2, Y - 1.2), (X + 2.2, Y + 1.4), 'left'
        else:
            ref_at, val_at, just = (X + minx, Y - maxy - 6.5), (X + minx, Y - maxy - 4.7), 'left'
        inst = ['symbol', ['lib_id', Q(p['sym'])], ['at', num(X), num(Y), '0'], ['unit', '1'],
                ['exclude_from_sim', 'no'], ['in_bom', 'no' if p.get('flag') else 'yes'],
                ['on_board', 'no' if p.get('flag') else 'yes'], ['dnp', 'no'], ['uuid', uid('sym/' + p['ref'])],
                ['property', Q('Reference'), Q(p['ref']), ['at', num(ref_at[0]), num(ref_at[1]), '0'],
                 font(hide=bool(p.get('flag')), justify=just)],
                ['property', Q('Value'), Q(p['value']), ['at', num(val_at[0]), num(val_at[1]), '0'],
                 font(hide=bool(p.get('flag')), justify=just)],
                ['property', Q('Footprint'), Q(p['fp']), ['at', num(X), num(Y), '0'], font(hide=True)],
                ['property', Q('Datasheet'), Q(''), ['at', num(X), num(Y), '0'], font(hide=True)],
                ['property', Q('Description'), Q(''), ['at', num(X), num(Y), '0'], font(hide=True)]]
        if p.get('mpn'):
            inst.append(['property', Q('MPN'), Q(p['mpn']), ['at', num(X), num(Y), '0'], font(hide=True)])
        for q in pins:
            inst.append(['pin', Q(q['number']), ['uuid', uid('pin/%s/%s' % (p['ref'], q['number']))]])
        inst.append(['instances', ['project', Q(D.PROJECT),
                                   ['path', Q('/' + root), ['reference', Q(p['ref'])], ['unit', '1']]]])
        items.append(inst)

        by_pos = {}
        for q in pins:
            by_pos.setdefault((q['x'], q['y'], q['angle']), []).append(q)
        for (px, py, ang), group in by_pos.items():
            names = {p['pins'].get(q['number']) for q in group}
            if len(names) > 1:
                raise SystemExit('%s: pins %s are at one position but have different nets'
                                 % (p['ref'], [q['number'] for q in group]))
            net = names.pop()
            sx, sy = X + px, Y - py
            if net is None:
                if any(q['type'] != 'no_connect' for q in group):
                    items.append(['no_connect', ['at', num(sx), num(sy)],
                                  ['uuid', uid('nc/%s/%s' % (p['ref'], group[0]['number']))]])
                continue
            for q in group:
                nets.setdefault(net, []).append(p['ref'] + '.' + q['number'])
            ox, oy = OUTWARD[ang]
            ex, ey = sx + ox * STUB, sy + oy * STUB
            key = '%s/%s' % (p['ref'], group[0]['number'])
            items.append(['wire', ['pts', ['xy', num(sx), num(sy)], ['xy', num(ex), num(ey)]],
                          ['stroke', ['width', '0'], ['type', 'default']], ['uuid', uid('w/' + key)]])
            angle, just = LABEL[(ox, oy)]
            items.append(['label', Q(net), ['at', num(ex), num(ey), str(angle)], font(justify=just),
                          ['uuid', uid('l/' + key)]])

    single = sorted(n for n, pads in nets.items() if len(pads) < 2)
    if single:
        raise SystemExit('nets with one pin only: %s' % single)

    notes = [(30, 12, 'USB-C and supply'), (30, 72, 'Expansion port'), (84, 48, 'Bus buffers, 3.3 V'),
             (196, 52, 'RP2350B'), (292, 18, 'Decoupling and core regulator'), (292, 112, 'Crystal'),
             (292, 145, 'Flash and PSRAM'), (292, 190, 'Boot and run'), (22, 152, 'Buttons, lamp, headers'),
             (22, 238, 'Open-drain drivers'), (140, 98, 'Decoupling of the buffers')]
    for i, (x, y, text) in enumerate(notes):
        items.append(['text', Q(text), ['exclude_from_sim', 'no'], ['at', num(x), num(y), '0'],
                      font(justify='left bottom', size=2.0), ['uuid', uid('note/%d' % i)]])

    sch = ['kicad_sch', ['version', '20260306'], ['generator', Q('eeschema')], ['generator_version', Q('10.0')],
           ['uuid', root], ['paper', Q('A3')],
           ['title_block', ['title', Q('Generic co-processor cartridge, RP2350B')], ['rev', Q('0.1')],
            ['comment', '1', Q('Made by gen/gen_sch.py from gen/design.py. Change the design there.')],
            ['comment', '2', Q('Prototype. Not built, not measured.')]],
           lib_symbols] + items + [['sheet_instances', ['path', Q('/'), ['page', Q('1')]]],
                                   ['embedded_fonts', 'no']]
    return sch, nets


def main():
    sch, nets = build()
    with open(os.path.join(OUT, D.PROJECT + '.kicad_sym'), 'w', encoding='utf-8', newline='\n') as f:
        f.write(dump(port_symbol()) + '\n')
    with open(os.path.join(OUT, D.PROJECT + '.kicad_sch'), 'w', encoding='utf-8', newline='\n') as f:
        f.write(dump(sch) + '\n')
    with open(os.path.join(OUT, 'sym-lib-table'), 'w', encoding='utf-8', newline='\n') as f:
        f.write('(sym_lib_table\n\t(version 7)\n\t(lib (name "c64cart")(type "KiCad")'
                '(uri "${KIPRJMOD}/c64cart.kicad_sym")(options "")(descr "Symbols of this project"))\n)\n')
    with open(os.path.join(OUT, 'fp-lib-table'), 'w', encoding='utf-8', newline='\n') as f:
        f.write('(fp_lib_table\n\t(version 7)\n\t(lib (name "c64cart")(type "KiCad")'
                '(uri "${KIPRJMOD}/c64cart.pretty")(options "")(descr "Footprints of this project"))\n)\n')
    print('%d parts, %d nets' % (len(D.PARTS), len(nets)))


if __name__ == '__main__':
    main()
