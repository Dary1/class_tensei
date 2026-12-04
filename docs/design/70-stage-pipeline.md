# 70 — Stage content pipeline (spec 4.3 「大量のレベルデザインを、正常かつ安定して生成する」)

Status: design v1 (REQ-0002). Track D implements (`tools/Tensei.StageGen`, dotnet, uses `Tensei.Core`/`Tensei.Content`).
Output: the private repo (30-content-format §5). Everything is (proposed).

## 1. Principles
- Stages are made **before** the semester and never fitted to the class's actual roster (spec 3.9); they are calibrated
  against **reference rosters** only.
- The battle is RNG-free; the *generator* uses a seeded PRNG of its own (`Pcg32`, implemented in the tool — not
  `System.Random`, whose sequence is not guaranteed across .NET versions) so output is reproducible.
- Every stage passes structural validators, a determinism check and a balance band before it is accepted.
- "Stage changes every time" (spec 3.9): no two stages share a map; each has its own wave script and theme.

## 2. Inputs — `private/pipeline/config.yaml`
```yaml
schema: 1
season: 2027a
generator_version: 1.0.0
master_seed: 12345678            # stage seed = Pcg32(master_seed).fork(stage_id, candidate); example value —
                                 # the production seed exists only in the private repo (REQ-0020)
candidates_per_stage: 8
max_tune_iterations: 6
themes: { 1: forest, 2: snow, 3: castle }
reference_rosters: [fixture25, balanced25, glass25, tanky25, weak25]
placement_strategies: [greedy_coverage, front_tank, corner_cluster, spread_even, random_valid_x20]
progression_allowance: { gold_per_point: 250, max_points_per_unit: 6 }
curve: see §5
```

## 3. Generation steps (per stage id, per candidate)
| Step | Rule |
|---|---|
| Map frame | 18×18, keep-out `~` (10-game-rules §2); entrance on a ring side **different** from the previous stage's |
| Temple | 2×2, Manhattan distance from `E` ≥ 9 cells, not on the ring |
| Lane A | seeded self-avoiding orthogonal walk E → T: length 35–60 cells, ≥ 4 turns, ≥ 1 straight run ≥ 5 cells (line skills, spec 3.3), ≥ 1 U-shaped pocket where one cell sees ≥ 3 lane segments within 2 cells (self-centred circle "round corner", spec 3.3) |
| Lanes B/C | act 2 (from 2-2) and act 3: alternative walks sharing the first ≥ 3 and last ≥ 2 cells with A, length within ±30 % |
| Obstacles | `#` on 5–12 % of free cells, keeping ≥ 60 buildable cells within 3 cells of a lane and ≥ 30 within 1.5 cells |
| Waves | groups from wave templates (`intro`, `mix`, `rush`, `elite`, `ranged_screen`, `boss`) filled from the act's archetype pool (act 1: grunt, runner, archer, brute; act 2: + mage, shaman; act 3: + flyer) until the threat budget `D` (§5) is met; walls end with the act boss |
| Lane split | `lane: alternate` or per-group lane so each lane receives 30–70 % of the threat |

Threat points of an enemy = `hp_eff × (1 + dps_eff / 10) / 100` (+50 % ranged, ×3 boss) — only a generator heuristic;
the balance simulation (§4) is what accepts or rejects.

## 4. Validation
| Validator | Fails when |
|---|---|
| V1 schema | 30-content-format §4 loader rules |
| V2 geometry | keep-out violated, lanes not 4-connected, `=` off-lane, temple/entrance rules |
| V3 vision safety | a buildable cell inside the 2×2 corner blocks or the ring (fiducials, coverage limit, vision-interface §2.2/§6) |
| V4 playability | < 60 buildable cells within 3 cells of lanes; a lane segment > 8 cells with no buildable cell within 2 cells |
| V5 determinism | 3 identical runs differ in final hash; or a dotnet vs. golden-runtime mismatch in CI (80-test-strategy §3) |
| V6 sim health | any exception, Lua error from reference content, wave longer than `time_limit_s` in > 50 % of runs |
| V7 balance | §5 band missed after `max_tune_iterations` |
| V8 diversity | Jaccard similarity of lane cells with any earlier accepted stage ≥ 0.5, or same entrance side as the previous stage |

**Balance simulation**: for each reference roster × placement strategy (5 × 24 = 120 runs), `Simulation.RunToEnd`;
metrics: win rate `W`, median temple HP on wins, median duration, leaks. Tuning scales group levels/counts
(binary search on `D`) to move `W` into the band. The candidate closest to the band centre that passes V1–V8 wins;
the others are kept in `candidates/` for the teacher.

## 5. Difficulty curve (target band of `W` over all 120 runs, roster strength at stage n includes the progression allowance)

| Stage | W band | | Stage | W band | | Stage | W band |
|---|---|---|---|---|---|---|---|
| 1-1 | ≥ 0.95 | | 2-1 | 0.80–0.90 | | 3-1 | 0.70–0.80 |
| 1-2 | 0.88–0.95 | | 2-2 | 0.75–0.85 | | 3-2 | 0.65–0.75 |
| 1-3 | 0.80–0.90 | | 2-3 | 0.70–0.80 | | 3-3 | 0.55–0.70 |
| 1-4 | 0.70–0.85 | | 2-4 | 0.60–0.75 | | 3-4 | 0.50–0.65 |
| **1-5 wall** | 0.45–0.60 | | **2-5 wall** | 0.35–0.50 | | **3-5 wall** | 0.25–0.40 |

Additional constraints: every stage is won by the best strategy of `balanced25` and of `fixture25`; non-wall stages are
won by `weak25` with `greedy_coverage`; walls are lost by `random_valid` placements ≥ 60 % of the time (placement
matters). **Progression allowance** models items: at stage n every reference unit gets
`min(6, floor(cumulative_win_gold(n−1) / 250))` extra stat points distributed by its archetype, and cooldown levels 5–6.
Expected semester: ~15 wins + ~25–40 losses ≈ 40–55 school days (fits one term, spec 1.3).

## 6. Reference rosters and placement strategies
- `fixture25` = the 25 fixture students (Track D fixture, 80-test-strategy §5) with their approved content and votes.
- Synthetic: `balanced25` (mixed roles), `glass25` (high ATK/low HP), `tanky25`, `weak25` (default-unit-like) built from
  `content/reference_cards` style skills.
- Strategies: `greedy_coverage` (maximise lane cells in range, tanks closest to the lane front), `front_tank`,
  `corner_cluster`, `spread_even`, `random_valid` ×20 (seeded, buildable cells within 3 cells of a lane).
  Facing = toward the nearest lane cell.

## 7. Reproducibility and output
- Same `config.yaml` + `generator_version` + `master_seed` ⇒ byte-identical stage YAML (canonical writer: LF, fixed key
  order, no timestamps inside stage files). `manifest.yaml` records sha256 per file; reports carry all metrics.
- `dotnet run --project tools/Tensei.StageGen -- generate --config private/pipeline/config.yaml [--from 2-3] [--commit]`
  writes `stages/<season>/…` and commits to the private repo (`stages: season 2027a gen 1.0.0 seed <master_seed>`).
- `… -- validate --season 2027a` re-runs V1–V8 on stored stages (e.g. after a lever change) and reports drift without
  rewriting. Used stages are immutable (their sha256 is stored with each wave).
- CI (public repo) runs the generator on a **public demo config** (`tools/Tensei.StageGen/demo-config.yaml`, different
  seed) and checks byte-identical output and all validators — production seeds/stages never enter CI logs.
- Cost: ≈ 15 × 8 × 6 × 120 runs × ~0.1 s ≈ 2.4 CPU-hours → ~40 min with 4 parallel workers at `nice 10` on devserver.

## 8. Implementation amendments (REQ-0008, all (proposed))
Where this section and §1–§7 differ, this section wins.

| # | Was | Now | Why |
|---|---|---|---|
| S1 | 5 reference rosters × 24 strategies = 120 runs | `fixture25`, `balanced25`, `weak25` × (`greedy_coverage`, `front_tank`, `corner_cluster`, `spread_even`, 20 × `random_valid`) = **72 runs** per evaluation | `glass25`/`tanky25` added little signal over balanced25's mixed profiles; the run set stays inside the CPU budget (season ≈ 6 min on 4 threads, `nice 10`) |
| S2 | "threat budget D" | **D = difficulty knob** of a seeded wave *plan*: the plan (templates, archetypes, lanes) is fixed by the seed; D scales group counts (×(1 + 0.12·g)), the wall boss level = 1 + round(4·(D − 1)); binary search on D ∈ [0.2, 8] | W falls monotonically enough with D; the structure never changes during tuning |
| S3 | enemy level unspecified | level of normal groups = 1 + (stage number − 1) / 2 (1-1 → 1 … 3-5 → 8) | progression next to the item allowance |
| S4 | "U-shaped pocket where one cell sees ≥ 3 lane segments" | a buildable cell with ≥ 6 lane cells within 2 cells that belong to ≥ 2 separate passes of the lane (index gap > 3) — the round corner of spec 3.3; obstacles never remove it | precise and testable |
| S5 | lanes per act | act 1: 1; act 2: 1 at 2-1, 2 from 2-2; act 3: 2 (3-1…3-3), 3 (3-4, 3-5) | 10-game-rules §2 table |
| S6 | V7 constraints of §5 | hard: band + `fixture25` and `balanced25` each win with at least one non-random strategy; reported (notes): weak25-greedy on non-walls, random ≥ 60 % losses on walls | hard-failing every soft constraint made several act-3 stages impossible; the evidence report (`evidence` command) shows them per stage |
| S7 | progression allowance as stat points | two pseudo-items (`zz_allow_<role>_<k>`, each ±3 / Σ+ ≤ 4) per unit by role; cooldown levels 5/6 alternate by slot | same rules path as real items |
| S8 | — | `explore --count N`: N candidates round-robin over the 15 ids, structural validity + rejection reasons + W at D = 1 (cheap run set); `evidence`: fixture class per strategy without/with/many items | the "many valid stages reliably" proof and the wall evidence |
| S9 | `boss_lord` 12000 HP (10-game-rules §11) | **6500 HP** in `content/rules/rules.yaml` (full enemy table there) | at 12000 (and 8000) no reference roster could win 3-5 even at the lowest D |
| S10 | production stages only | dev server season `s1` from the PUBLIC `tools/Tensei.StageGen/dev-config.yaml` (`make_dev_private.sh`), with a public dev cooldown table | the dev instance is reachable on the internet: it must never hold production stages or the hidden table |
| S11 | hidden table in the design docs | the class repo contains **no** production cooldown values (10 §20 now gives only constraints); the production table was regenerated (draft values in git history are retired). `tools/gates/check_private_leak.py` blocks `sync.sh` from pushing if the table or a production stage appears in the class repo | spec 3.8 |
| S12 | production seed in the design docs | the example config of §2 had carried the production master seed (REQ-0008…0020) — readable in the class repo history. REQ-0021 rotated the seed (the season was regenerated; the old value is retired) and added `tools/gates/check_history_leak.py`: every commit `sync.sh` is about to push to Forgejo (blobs and messages) is checked against the live hidden values (table, stages, seed, private files, secrets); `tools/gates/audit_forgejo_history.sh` audits all refs of every class repo | students can read the whole history, not only HEAD |

## 9. Class validator V9 (REQ-0015, all (proposed))
Where this section and §1–§8 differ, this section wins (production and dev configs; the public demo config keeps §8).

**Why.** The §5/S7 progression allowance gave every reference unit its own item for free plus pseudo-items worth
`min(6, gold/250)` pure, role-matched stat points; real items are trade-offs bought with real gold. With a realistic
item choice the 25-student fixture class had half the damage per second the pipeline assumed, so stages tuned "inside
the band" (2-3: D 6.25, 231 enemies) were not winnable by the class in the semester simulation (REQ-0012). Root-cause
numbers: REQ-0015 "Analysis" (`tensei-stagegen crosscheck`).

| # | Rule |
|---|---|
| C1 | **Class model** (`ClassModel.cs`): the approved student content with the voted cooldown/price levels of `private/pipeline/class_state.yaml` (pre-season: fixture model; mid-term: `tools/balance/export_class_state.py`). Gold before attempt 1 of stage n = 100 + Σ win gold(1…n−1). Thoughtful equipment: each student buys within that gold the items with the best positive role fit and equips the best three; careless: cheapest items, alphabetical. |
| C2 | **Plausible placements** (what a thoughtful class finds): `greedy_coverage`, `front_tank`, `corner_cluster`, `spread_even` + 4 × `perturbed_greedy` + 4 × `perturbed_front` (heuristic layout, 4 seeded units moved ≤ 2 cells) = 12 runs. **Careless**: 8 × `random_valid` with careless equipment. |
| C3 | **Tuning**: binary search on D so that W = plausible win rate lies in the stage's `class_curve` band (table below). |
| C4 | **V9 hard checks**: band; ≥ 1 plausible win (no stage impossible); normal stages — careless placements do not win every run; walls — the previous stage's formation (class greedy layout, pieces left in place, snapped by the core) loses on first contact, and a plausible placement wins with the gold of three more losses. |
| C5 | **Season length** (spec 1.3): Σ expected attempts (1/W per stage) must lie in `season_days` = 30–50 school days; `generate` fails otherwise and writes `reports/season.json`. |
| C6 | **Partial regeneration** (teacher lever, guide §12): `generate --stages <remaining ids>` keeps earlier stages byte-identical (and their manifest lines); they still count for V8, the entrance side and the wall's previous formation. |
| C7 | **Spec 3.9**: the season is calibrated against the fixture class (a stand-in for a typical class), never fitted to the real roster or placements; a mid-term regeneration only moves the hidden difficulty of stages not yet presented. |

Class curve (band of W; expected attempts ≈ 1/W; band centres sum to ≈ 34 school days):

| Stage | W band | | Stage | W band | | Stage | W band |
|---|---|---|---|---|---|---|---|
| 1-1 | 0.80–1.0 | | 2-1 | 0.45–0.70 | | 3-1 | 0.40–0.65 |
| 1-2 | 0.65–0.90 | | 2-2 | 0.40–0.65 | | 3-2 | 0.35–0.60 |
| 1-3 | 0.55–0.80 | | 2-3 | 0.35–0.60 | | 3-3 | 0.30–0.55 |
| 1-4 | 0.45–0.70 | | 2-4 | 0.30–0.55 | | 3-4 | 0.25–0.50 |
| **1-5 wall** | 0.25–0.40 | | **2-5 wall** | 0.20–0.35 | | **3-5 wall** | 0.15–0.30 |

D (the count multiplier of S2) searches [0.2, 12] for the class model (was [0.2, 8]: the thoughtful class reached D ≈ 7.8 in act 2). A group still holds at most 60 enemies (stage schema); where D asks for more, the group's level rises instead by round((wanted/60 − 1)/0.15) (+15 % HP per level), capped at level 20.
