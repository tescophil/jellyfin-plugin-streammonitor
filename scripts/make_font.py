#!/usr/bin/env python3
"""Turns a TrueType font into the plugin's small outline format (glyph contours flattened to points).

Usage: make_font.py font.ttf out.bin
Format (little endian): u16 count, u16 unitsPerEm, then per glyph: u16 codepoint, i16 advance, u16 contours,
per contour: u16 points, then (i16 x, i16 y) per point.
"""
import struct, sys
from fontTools.ttLib import TTFont
from fontTools.pens.basePen import BasePen

CHARS = list(range(32, 127)) + list(range(160, 256)) + [0x2013, 0x2014, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2026, 0x20AC, 0x2191, 0x2193, 0x25B6]

class FlatPen(BasePen):
    def __init__(self, gs):
        super().__init__(gs); self.contours = []; self.cur = []
    def _moveTo(self, p): self.cur = [p]
    def _lineTo(self, p): self.cur.append(p)
    def _qCurveToOne(self, p1, p2):
        p0 = self.cur[-1]; n = 6
        for i in range(1, n + 1):
            t = i / n
            self.cur.append(((1-t)**2*p0[0] + 2*(1-t)*t*p1[0] + t*t*p2[0], (1-t)**2*p0[1] + 2*(1-t)*t*p1[1] + t*t*p2[1]))
    def _curveToOne(self, p1, p2, p3):
        p0 = self.cur[-1]; n = 8
        for i in range(1, n + 1):
            t = i / n; u = 1 - t
            self.cur.append((u**3*p0[0] + 3*u*u*t*p1[0] + 3*u*t*t*p2[0] + t**3*p3[0], u**3*p0[1] + 3*u*u*t*p1[1] + 3*u*t*t*p2[1] + t**3*p3[1]))
    def _closePath(self):
        if len(self.cur) > 2: self.contours.append(self.cur)
        self.cur = []
    _endPath = _closePath

f = TTFont(sys.argv[1]); cmap = f.getBestCmap(); gs = f.getGlyphSet(); hmtx = f['hmtx']
out = []
for cp in CHARS:
    if cp not in cmap: continue
    name = cmap[cp]; pen = FlatPen(gs); gs[name].draw(pen)
    out.append((cp, hmtx[name][0], pen.contours))
with open(sys.argv[2], 'wb') as o:
    o.write(struct.pack('<HH', len(out), f['head'].unitsPerEm))
    for cp, adv, contours in out:
        o.write(struct.pack('<HhH', cp, adv, len(contours)))
        for c in contours:
            o.write(struct.pack('<H', len(c)))
            for x, y in c: o.write(struct.pack('<hh', int(round(x)), int(round(y))))
print(sys.argv[2], len(out), 'glyphs')
