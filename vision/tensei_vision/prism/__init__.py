"""Character prism pipeline (REQ-0018): avatar + pose -> four orthographic views -> open-bottom square-prism nets with
the unit's ArUco marker on the top face -> packed on A4 -> one print-ready PDF with a Japanese assembly guide.

Modules: `net` (net geometry and the fold simulation), `pack` (A4 packing), `views` (view frames, placeholder renderer,
art preparation), `compose` (PDF writer), `guide` (assembly guide drawing), `units` (unit lists, id parsing, poses),
`render` (Unity bake driver + cache), `pdfscan` (content-stream interpreter for the checks), `verify` (PDF, raster and
physical round trips), `cli` (`python -m tensei_vision.prism ...`, wrapped by `tools/prism/prism.sh`).
"""
