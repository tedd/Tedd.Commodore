"""Writes c64cart.pretty/C64_Expansion_Edge.kicad_mod: the card edge of the C64 expansion port.

Origin: the left corner of the board at the contact edge. The board is above the origin (negative y).
Row 1-22 is on the top side with contact 1 at the left; row A-Z is on the bottom side with A below 1.
Dimensions: 44 contacts, pitch 2.54 mm, contact 1 at 2.54 mm from the left edge, board width 58.42 mm,
contact 1.524 x 8 mm that ends at the board edge. No solder mask and no paste on the contact area.
"""
import os

OUT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'c64cart.pretty')
W, PITCH, PAD_W, PAD_L = 58.42, 2.54, 1.524, 8.0
BOTTOM = 'ABCDEFHJKLMNPRSTUVWXYZ'


def main():
    out = ['(footprint "C64_Expansion_Edge"', '\t(version 20241229)', '\t(generator "c64cart_gen")',
           '\t(layer "F.Cu")',
           '\t(descr "Commodore 64 expansion port card edge, 2x22 contacts, 2.54 mm pitch, board 58.42 x 1.6 mm")',
           '\t(tags "C64 C128 expansion port cartridge edge")',
           '\t(property "Reference" "REF**" (at 29.21 -10.5 0) (layer "F.SilkS") '
           '(effects (font (size 1 1) (thickness 0.15))))',
           '\t(property "Value" "C64_Expansion_Edge" (at 29.21 -12 0) (layer "F.Fab") '
           '(effects (font (size 1 1) (thickness 0.15))))']
    out.append('\t(fp_line (start 0 -35.56) (end %g -35.56) (stroke (width 0.1) (type dash)) (layer "Dwgs.User"))' % W)
    out.append('\t(fp_text user "Below this line the board is inside the computer" (at 29.21 -36.4 0) '
               '(layer "Dwgs.User") (effects (font (size 0.8 0.8) (thickness 0.1))))')
    out.append('\t(fp_text user "1" (at 2.54 -9 0) (layer "F.SilkS") (effects (font (size 0.8 0.8) (thickness 0.12))))')
    out.append('\t(fp_text user "22" (at 55.88 -9 0) (layer "F.SilkS") (effects (font (size 0.8 0.8) (thickness 0.12))))')
    out.append('\t(fp_text user "A" (at 2.54 -9 0) (layer "B.SilkS") '
               '(effects (font (size 0.8 0.8) (thickness 0.12)) (justify mirror)))')
    out.append('\t(fp_text user "Z" (at 55.88 -9 0) (layer "B.SilkS") '
               '(effects (font (size 0.8 0.8) (thickness 0.12)) (justify mirror)))')
    for i in range(22):
        x = PITCH * (i + 1)
        out.append('\t(pad "%d" connect rect (at %g %g) (size %g %g) (layers "F.Cu" "F.Mask"))'
                   % (i + 1, x, -PAD_L / 2, PAD_W, PAD_L))
        out.append('\t(pad "%s" connect rect (at %g %g) (size %g %g) (layers "B.Cu" "B.Mask"))'
                   % (BOTTOM[i], x, -PAD_L / 2, PAD_W, PAD_L))
    out.append(')')
    os.makedirs(OUT, exist_ok=True)
    with open(os.path.join(OUT, 'C64_Expansion_Edge.kicad_mod'), 'w', encoding='utf-8', newline='\n') as f:
        f.write('\n'.join(out) + '\n')


if __name__ == '__main__':
    main()
