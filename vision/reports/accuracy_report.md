# Vision simulation accuracy report

Generated 2026-11-22T18:38:26+00:00 · commit `7c60e10` · subset `full` · seeds [1, 2, 3]

## Targets

| target | value | met |
|---|---|---|
| nominal_ids_100pct | 1.0 | yes |
| pos_p95_le_3mm | 0.988 | yes |
| pos_max_le_6mm | 2.791 | yes |
| heading_p95_le_3deg | 1.447 | yes |
| never_false_ok | 0 | yes |

Most accurate localisation method: **ray_plane** (default: ray_plane)

## Position error at 4K (accuracy scenarios, mm)

| method | n | mean | p95 | max |
|---|---|---|---|---|
| ray_plane | 1509 | 0.441 | 0.988 | 2.791 |
| marker_pnp | 1509 | 3.211 | 6.684 | 20.727 |
| scale_centre | 1509 | 0.857 | 1.781 | 4.355 |

Heading error (deg): {'n': 1509, 'mean': 0.569, 'p95': 1.447, 'max': 2.221}

### By distance of the piece from the board centre (ray_plane / scale_centre p95, max)

| distance mm | n | ray_plane p95 | ray_plane max | marker_pnp p95 | scale_centre p95 | scale_centre max |
|---|---|---|---|---|---|---|
| 0-100 | 159 | 0.795 | 1.026 | 1.721 | 1.749 | 2.596 |
| 100-200 | 455 | 0.877 | 1.801 | 4.784 | 1.703 | 3.227 |
| 200-300 | 660 | 1.135 | 2.088 | 7.414 | 1.824 | 4.355 |
| 300-450 | 235 | 1.422 | 2.791 | 10.972 | 1.919 | 4.064 |

Detection time per 4K frame (ms): {'n': 156, 'mean': 480.74, 'p95': 650.7, 'max': 754.3}

## Scenarios

| scenario | expect | scans | decision ok | ok scans | false ok | codes | id recall | id precision | pos p95/max mm | heading p95 |
|---|---|---|---|---|---|---|---|---|---|---|
| nominal_95 (標準（95°レンズ・推奨高さ）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.713/1.009 | 1.454 |
| nominal_88 (標準（88°レンズ・推奨高さ）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.717/1.059 | 1.107 |
| nominal_95_yaw90 (カメラを90°回して設置) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.751/0.933 | 1.392 |
| rotations (駒の向き 0〜359°（全方位）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.614/0.831 | 1.442 |
| touching (駒どうしが接触（密集）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.68/0.869 | 1.352 |
| edges_corners (盤の端と角に駒（推奨高さ）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.775/1.045 | 1.388 |
| spec_height_95_edges (仕様の高さ 62cm（95°）で端に駒) | any_error | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.3889 | 1.0 | 0.657/0.916 | 0.996 |
| spec_height_88_edges (仕様の高さ 70cm（88°）で端に駒) | any_error | 3 | 3/3 | 0 | 0 | MISSING_PIECES PIECE_NOT_UPRIGHT | 0.4167 | 1.0 | 0.652/0.84 | 1.091 |
| spec_height_95_buildable (仕様の高さ 62cm（95°）・外周1マスを除く盤面) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.4167 | 1.0 | 0.712/0.749 | 1.66 |
| crowded_30 (30個（予備含む）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 1.924/2.791 | 1.379 |
| mount_error (設置誤差（設置確認後の許容内：1cmずれ・0.5°傾き）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.701/1.026 | 1.5 |
| mount_error_medium (設置誤差（1.5cmずれ・1.5°傾き）) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.79/1.021 | 1.459 |
| mount_error_large (大きな設置誤差（3cmずれ・3°傾き）) | any | 3 | 3/3 | 2 | 0 | MISSING_PIECES OK | 0.96 | 1.0 | 0.777/0.973 | 1.253 |
| low_light (暗い教室（150lx・3000K）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.753/0.956 | 1.186 |
| bright_light (明るい教室（1500lx・6500K）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.664/1.247 | 1.287 |
| glare (天井照明の映り込み（保護板）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.743/0.947 | 1.525 |
| exposure_under (露出 -1.5段) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.771/0.88 | 1.593 |
| exposure_over (露出 +1段) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.692/0.951 | 1.26 |
| defocus (ピンぼけ（σ=1.6px）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.733/0.843 | 1.511 |
| defocus_strong (強いピンぼけ（σ=3px）) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.843/1.138 | 2.039 |
| motion_blur (振動によるブレ（6px）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.781/1.029 | 1.684 |
| vibration (フレーム間の揺れ（0.3°）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.788/0.978 | 1.185 |
| hands (手や腕が駒を隠す（6割のフレーム）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.667/0.78 | 1.215 |
| hands_all_frames (全フレームで手が残る) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.655/0.797 | 1.327 |
| toppled (倒れた駒が1個) | PIECE_NOT_UPRIGHT | 3 | 3/3 | 0 | 0 | PIECE_NOT_UPRIGHT | 1.0 | 1.0 | 0.852/1.044 | 1.356 |
| toppled_two (倒れた駒が2個（88°レンズ）) | PIECE_NOT_UPRIGHT | 3 | 3/3 | 0 | 0 | PIECE_NOT_UPRIGHT | 0.9855 | 1.0 | 0.773/1.026 | 1.435 |
| toppled_hands (倒れた駒＋手が通る) | PIECE_NOT_UPRIGHT | 3 | 3/3 | 0 | 0 | PIECE_NOT_UPRIGHT | 1.0 | 1.0 | 2.168/3.24 | 1.268 |
| toppled_phone (倒れた駒（スマホ1080p）) | PIECE_NOT_UPRIGHT | 3 | 3/3 | 0 | 0 | PIECE_NOT_UPRIGHT | 1.0 | 1.0 | 0.714/1.201 | 1.476 |
| missing (駒が1個足りない) | MISSING_PIECES | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 1.0 | 1.0 | 0.703/0.828 | 1.4 |
| foreign (期待外のIDと別辞書のマーカー) | UNEXPECTED_PIECES | 3 | 3/3 | 0 | 0 | UNEXPECTED_PIECES | 1.0 | 1.0 | 0.737/1.108 | 1.424 |
| other_dict_only (別辞書のマーカーだけ混入) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.809/1.135 | 1.563 |
| duplicate (同じIDの駒が2個) | DUPLICATE_ID | 3 | 3/3 | 0 | 0 | DUPLICATE_ID | 1.0 | 1.0 | 0.717/1.012 | 1.426 |
| moved_during_scan (スキャン中に駒を動かす) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.684/1.071 | 1.191 |
| sheet_unmodelled (保護板5mm（設定は0mm）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 1.839/2.044 | 1.349 |
| bright_board_locked (明るいゲーム画面のまま（最大輝度・露出固定）) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.811/1.128 | 1.398 |
| bright_board_auto (明るいゲーム画面のまま（最大輝度・自動露出）) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.731/0.844 | 1.317 |
| bright_board_phone (明るいゲーム画面のまま（スマホ・自動露出）) | any | 3 | 3/3 | 1 | 0 | OK PIECE_NOT_UPRIGHT | 1.0 | 1.0 | 0.732/0.919 | 1.323 |
| dark_no_fiducials (基準マーカーなし（Unity未切替）) | BOARD_NOT_FOUND | 3 | 3/3 | 0 | 0 | BOARD_NOT_FOUND | 0.0 | 0.0 | -/- | - |
| phone_1080p (スマホ1080p（自動露出・圧縮）) | ok | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.868/1.029 | 1.532 |
| phone_1080p_low_light (スマホ1080p・暗い教室) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.863/1.105 | 1.372 |
| height_62_95_edge (高さ62cm・95°レンズ・端に接する駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.4167 | 1.0 | 0.625/0.663 | 1.147 |
| height_62_95_ring (高さ62cm・95°レンズ・外周1マスの内側の駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.4167 | 1.0 | 0.584/0.879 | 1.234 |
| height_66_95_edge (高さ66cm・95°レンズ・端に接する駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.4167 | 1.0 | 0.698/0.873 | 1.457 |
| height_66_95_ring (高さ66cm・95°レンズ・外周1マスの内側の駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES PIECE_NOT_UPRIGHT | 0.4306 | 1.0 | 0.674/0.892 | 1.305 |
| height_70_95_edge (高さ70cm・95°レンズ・端に接する駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.4306 | 1.0 | 0.621/0.808 | 1.195 |
| height_70_95_ring (高さ70cm・95°レンズ・外周1マスの内側の駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.7917 | 1.0 | 0.732/1.118 | 1.256 |
| height_80_95_edge (高さ80cm・95°レンズ・端に接する駒) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.663/0.947 | 1.334 |
| height_80_95_ring (高さ80cm・95°レンズ・外周1マスの内側の駒) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.751/0.864 | 1.235 |
| height_62_88_edge (高さ62cm・88°レンズ・端に接する駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.3333 | 1.0 | 0.63/0.902 | 1.338 |
| height_62_88_ring (高さ62cm・88°レンズ・外周1マスの内側の駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.3611 | 1.0 | 0.619/0.746 | 1.655 |
| height_66_88_edge (高さ66cm・88°レンズ・端に接する駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.375 | 1.0 | 0.69/0.872 | 1.027 |
| height_66_88_ring (高さ66cm・88°レンズ・外周1マスの内側の駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES PIECE_NOT_UPRIGHT | 0.4167 | 1.0 | 0.74/0.858 | 1.203 |
| height_70_88_edge (高さ70cm・88°レンズ・端に接する駒) | any | 3 | 3/3 | 0 | 0 | MISSING_PIECES | 0.4167 | 1.0 | 0.635/0.671 | 1.298 |
| height_70_88_ring (高さ70cm・88°レンズ・外周1マスの内側の駒) | any | 3 | 3/3 | 0 | 0 | PIECE_NOT_UPRIGHT | 0.4167 | 1.0 | 0.732/0.786 | 1.427 |
| height_80_88_edge (高さ80cm・88°レンズ・端に接する駒) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.727/0.887 | 1.232 |
| height_80_88_ring (高さ80cm・88°レンズ・外周1マスの内側の駒) | any | 3 | 3/3 | 3 | 0 | OK | 1.0 | 1.0 | 0.698/0.93 | 1.4 |

## Simulated installation calibration

- cam88: rms 0.100 px over 17 views; lens model error vs truth (after best-fit rotation) whole image mean 0.207 / max 0.526 px, board region max 0.356 px
- cam95: rms 0.107 px over 17 views; lens model error vs truth (after best-fit rotation) whole image mean 0.073 / max 0.225 px, board region max 0.166 px
- phone: rms 0.204 px over 16 views; lens model error vs truth (after best-fit rotation) whole image mean 0.996 / max 2.036 px, board region max 1.668 px

## Operating limits found

- spec_height_95_edges (仕様の高さ 62cm（95°）で端に駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.3889, missed [2, 3, 4, 5, 6, 8, 9, 14, 15, 18], pos p95/max 0.657/0.916 mm — parallax pushes edge markers out of the frame
- spec_height_88_edges (仕様の高さ 70cm（88°）で端に駒): ok 0/3, codes ['MISSING_PIECES', 'PIECE_NOT_UPRIGHT'], id recall 0.4167, missed [0, 1, 2, 4, 5, 6, 7, 8, 9, 10], pos p95/max 0.652/0.84 mm
- spec_height_95_buildable (仕様の高さ 62cm（95°）・外周1マスを除く盤面): ok 0/3, codes ['MISSING_PIECES'], id recall 0.4167, missed [0, 4, 5, 7, 12, 13, 14, 15, 16, 17], pos p95/max 0.712/0.749 mm — pieces on the boundary of the buildable area (centre 36 mm from the edge)
- mount_error_medium (設置誤差（1.5cmずれ・1.5°傾き）): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.79/1.021 mm — pieces within ~44 mm of an edge may leave the frame (coverage table, contract §6)
- mount_error_large (大きな設置誤差（3cmずれ・3°傾き）): ok 2/3, codes ['MISSING_PIECES', 'OK'], id recall 0.96, missed [8, 26, 40], pos p95/max 0.777/0.973 mm — edge pieces on the side the camera leans away from leave the frame; mount check flags it
- defocus_strong (強いピンぼけ（σ=3px）): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.843/1.138 mm
- hands_all_frames (全フレームで手が残る): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.655/0.797 mm
- bright_board_locked (明るいゲーム画面のまま（最大輝度・露出固定）): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.811/1.128 mm
- bright_board_auto (明るいゲーム画面のまま（最大輝度・自動露出）): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.731/0.844 mm
- bright_board_phone (明るいゲーム画面のまま（スマホ・自動露出）): ok 1/3, codes ['OK', 'PIECE_NOT_UPRIGHT'], id recall 1.0, missed [], pos p95/max 0.732/0.919 mm
- phone_1080p_low_light (スマホ1080p・暗い教室): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.863/1.105 mm
- height_62_95_edge (高さ62cm・95°レンズ・端に接する駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.4167, missed [1, 4, 5, 8, 9, 10, 12, 13, 14, 15], pos p95/max 0.625/0.663 mm — camera-height study
- height_62_95_ring (高さ62cm・95°レンズ・外周1マスの内側の駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.4167, missed [0, 3, 4, 5, 6, 8, 9, 10, 11, 12], pos p95/max 0.584/0.879 mm — camera-height study
- height_66_95_edge (高さ66cm・95°レンズ・端に接する駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.4167, missed [1, 2, 3, 4, 5, 6, 8, 10, 12, 13], pos p95/max 0.698/0.873 mm — camera-height study
- height_66_95_ring (高さ66cm・95°レンズ・外周1マスの内側の駒): ok 0/3, codes ['MISSING_PIECES', 'PIECE_NOT_UPRIGHT'], id recall 0.4306, missed [0, 1, 2, 4, 5, 6, 7, 8, 10, 12], pos p95/max 0.674/0.892 mm — camera-height study
- height_70_95_edge (高さ70cm・95°レンズ・端に接する駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.4306, missed [0, 1, 4, 5, 6, 7, 8, 9, 10, 11], pos p95/max 0.621/0.808 mm — camera-height study
- height_70_95_ring (高さ70cm・95°レンズ・外周1マスの内側の駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.7917, missed [0, 1, 3, 13, 16, 25, 27, 28, 33, 35], pos p95/max 0.732/1.118 mm — camera-height study
- height_80_95_edge (高さ80cm・95°レンズ・端に接する駒): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.663/0.947 mm — camera-height study
- height_80_95_ring (高さ80cm・95°レンズ・外周1マスの内側の駒): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.751/0.864 mm — camera-height study
- height_62_88_edge (高さ62cm・88°レンズ・端に接する駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.3333, missed [0, 1, 2, 3, 5, 6, 8, 9, 10, 11], pos p95/max 0.63/0.902 mm — camera-height study
- height_62_88_ring (高さ62cm・88°レンズ・外周1マスの内側の駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.3611, missed [0, 2, 3, 4, 5, 6, 7, 8, 11, 12], pos p95/max 0.619/0.746 mm — camera-height study
- height_66_88_edge (高さ66cm・88°レンズ・端に接する駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.375, missed [0, 1, 5, 6, 8, 9, 10, 11, 12, 13], pos p95/max 0.69/0.872 mm — camera-height study
- height_66_88_ring (高さ66cm・88°レンズ・外周1マスの内側の駒): ok 0/3, codes ['MISSING_PIECES', 'PIECE_NOT_UPRIGHT'], id recall 0.4167, missed [3, 4, 5, 6, 11, 12, 13, 14, 15, 16], pos p95/max 0.74/0.858 mm — camera-height study
- height_70_88_edge (高さ70cm・88°レンズ・端に接する駒): ok 0/3, codes ['MISSING_PIECES'], id recall 0.4167, missed [2, 3, 8, 9, 11, 12, 13, 14, 16, 20], pos p95/max 0.635/0.671 mm — camera-height study
- height_70_88_ring (高さ70cm・88°レンズ・外周1マスの内側の駒): ok 0/3, codes ['PIECE_NOT_UPRIGHT'], id recall 0.4167, missed [0, 1, 2, 3, 5, 6, 8, 9, 10, 11], pos p95/max 0.732/0.786 mm — camera-height study
- height_80_88_edge (高さ80cm・88°レンズ・端に接する駒): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.727/0.887 mm — camera-height study
- height_80_88_ring (高さ80cm・88°レンズ・外周1マスの内側の駒): ok 3/3, codes ['OK'], id recall 1.0, missed [], pos p95/max 0.698/0.93 mm — camera-height study
