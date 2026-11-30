# Blender (Cycles) independent validation

Frames rendered: 70 (scan frames 40). Lens: fisheye-polynomial (not an OpenCV model); intrinsics calibrated from the rendered ChArUco views only.

- calibration: {'lens95': {'rms_px': 0.0927, 'views': 15, 'max_view_rms_px': 0.1134}, 'lens88': {'rms_px': 0.0536, 'views': 15, 'max_view_rms_px': 0.0645}}
- decisions correct: 13/13, false ok: 0
- nominal id recall: 1.0
- position (expect=ok scans): {'ray_plane': {'n': 249, 'mean': 0.305, 'p95': 0.71, 'max': 1.117}, 'marker_pnp': {'n': 249, 'mean': 1.802, 'p95': 3.189, 'max': 4.73}, 'scale_centre': {'n': 249, 'mean': 0.543, 'p95': 2.677, 'max': 3.291}}
- heading: {'n': 249, 'mean': 0.508, 'p95': 1.601, 'max': 2.601}

| scan | expect | ok | code | tp/fn/fp | missed | pos p95/max mm (ray_plane) | marker_pnp p95 | scale_centre p95 | heading p95 |
|---|---|---|---|---|---|---|---|---|---|
| bl_nominal_a | ok | True | OK | 25/0/0 | [] | 0.601/0.693 | 2.606 | 0.638 | 1.465 |
| bl_nominal_b_yaw90 | ok | True | OK | 25/0/0 | [] | 0.572/0.587 | 2.957 | 0.576 | 1.596 |
| bl_edges_corners | ok | True | OK | 24/0/0 | [] | 0.044/0.475 | 3.84 | 0.08 | 0.067 |
| bl_touching | ok | True | OK | 25/0/0 | [] | 0.034/0.038 | 1.241 | 0.096 | 0.04 |
| bl_mount_error | ok | True | OK | 25/0/0 | [] | 0.674/0.794 | 2.485 | 3.259 | 1.516 |
| bl_low_light_warm | ok | True | OK | 25/0/0 | [] | 0.783/1.117 | 2.704 | 0.767 | 1.577 |
| bl_glare | ok | True | OK | 25/0/0 | [] | 0.699/0.833 | 4.129 | 0.706 | 1.687 |
| bl_hands | ok | True | OK | 25/0/0 | [] | 0.808/0.938 | 3.149 | 0.802 | 1.06 |
| bl_toppled_missing | not_ok | False | PIECE_NOT_UPRIGHT | 23/0/0 | [] | 0.595/0.619 | 2.854 | 0.59 | 1.191 |
| bl_bright_board | any | True | OK | 25/0/0 | [] | 0.813/0.916 | 2.833 | 0.826 | 1.197 |
| bl_spec_height_edges | any_error | False | MISSING_PIECES | 10/14/0 | [0, 4, 5, 8, 11, 15, 19, 21, 25, 30, 33, 41, 44, 45] | 0.056/0.06 | 2.5 | 1.296 | 0.035 |
| bl_acrylic_5mm | ok | True | OK | 25/0/0 | [] | 0.769/0.912 | 2.822 | 0.739 | 1.763 |
| bl_lens88 | ok | True | OK | 25/0/0 | [] | 0.741/0.744 | 2.513 | 0.765 | 1.607 |
