#!/usr/bin/env python3
"""Generates core/Tensei.Core/Util/Trig.cs (10-game-rules ˜1). Run once; the output is committed."""
import math
# (the committed file is the source of truth; this script documents how it was produced)
vals = []
for d in range(360):
    s = math.sin(math.radians(d))
    vals.append(int(math.floor(abs(s) * 65536 + 0.5)) * (1 if s >= 0 else -1))
for k, v in {0: 0, 90: 65536, 180: 0, 270: -65536, 30: 32768, 150: 32768, 210: -32768, 330: -32768}.items():
    vals[k] = v
print(vals)
