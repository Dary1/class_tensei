# Piece side art (spec 5.4 「側面…立ち絵を貼る」) — hand-off format `tensei-piece-art/1`

Produced by the cabinet player: `Tensei.x86_64 --tensei-bake-avatars <roster.json> <out>` (needs a display; Xvfb is
fine). VRMs are taken from `<dir of roster.json>/avatars/<id>.vrm`, otherwise the generated stand-in is used.
The latest fixture bake lives on devserver in `~/class_tensei_state/printables/piece_art/out/` (≈18 MB, not in git).

```
out/manifest.json                 format, dpi 300, side_px [354, 1181] (= 30 × 100 mm), face_px 256, students[]
out/art/<id>/front.png            the side the piece faces (marker bottom edge, vision-interface §1.2)
out/art/<id>/right.png  back.png  left.png      in this order around the piece (clockwise seen from above)
out/faces/<id>.png                256×256 roster face (cabinet data pane, 40-server `/faces/{id}.png`)
```
Framing (REQ-0014): the avatar stands (arms 80° down, spring bones settled) with its feet on a baseline 3 % above the bottom edge
and a 3 % top margin; the scale is measured from the skinned vertices (hair, skirt and accessories included) and is the same for
all four sides of a piece — height fit, or width fit when a wide skirt/hair would otherwise touch the 30 mm edges. Nothing is
ever cropped. Every PNG carries a pHYs chunk of 300 dpi, so print tools place it at exactly 30 × 100 mm. `manifest.json` also
records per student `figure_height_m`, `px_per_m`, `baseline_px`, `figure_px`, `fit` and, for VRMs, the licence summary
(`vrm.avatar_permission`, `commercial_usage`, `credit_notation`, …; no author names). Real VRMs are baked at full texture
resolution. Whether a student's avatar may be printed at all is decided by the server's import report (`uses.piece_print`).

All PNGs are RGBA with a transparent background; the net generator (`python -m tensei_vision class-nets --art <bake>
--out <dir>`, REQ-0001) composites them onto the four 30 × 100 mm side panels of the net. **Strip order on the sheet,
left to right: front, left, back, right** — folded with mountain folds (printed side out), the panel to the right of the
front panel becomes the piece's own left flank, so going right along the strip is counter-clockwise seen from above.
(The first template labelled the panels front, right, back, left, which would have put each flank's art on the opposite
side; fixed in REQ-0001.) The file names keep their meaning: `right.png` is the piece's own right flank. A student's own drawings in `content/students/<id>/art/`
take precedence (30-content-format §2).

REQ-0018 uses the same bake in **prism mode** (pose per unit, 2× supersampling, camera-relative light) for the open-bottom
paper prisms packed 3 per A4: `tools/prism/prism.sh` (CLI) and the teacher page `/admin/prism`; see `hardware/guide-ja.md` §9.1.
