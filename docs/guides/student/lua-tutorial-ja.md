# Lua チュートリアル — ゼロからテストつきのスキルとアイテムまで

この授業では、全員が自分のユニットの **スキル** と、自分の **アイテム** の効果を Lua で書きます（仕様書 1.2、4.1）。
このページを上から順にやれば、テストに通るスキルとアイテムができあがります。

- 使える効果・標的の選び方・範囲・きっかけの一覧：[効果の一覧](../effects-ja.md)（ライブラリから自動で作られる表。印刷版は `effects-ja.pdf`）
- 紙で考えたカード：[カード設計シート](card-worksheet-ja.pdf)
- 提出のしかた：[プルリクエストの出し方](pr-guide-ja.md)
- このページの完成例（本当にテストに通るもの）：[examples/rei](examples/rei/)（攻撃役）、[examples/nono](examples/nono/)（回復役）

---

## 0. 用意するもの

- 自分の **ID**（先生から配られる。例 `rei`）。Forgejo のログイン名で、フォルダの名前にもなります。本名は使いません。
- Forgejo のアカウント（ログインコードは先生から）。
- エディタ（VS Code など）か、Forgejo の画面の「ファイルを編集」。
- 自分のパソコンでテストを動かすときだけ：.NET 8 SDK（先生の PC やサーバーで動かしてもらってもよい）。
  ブラウザの「テスト」ページ（`/test`）の「**自分のテストを実行**」でも同じテストが動きます。

## 1. Lua の 5 分入門

```lua
local hp = 10          -- 変数（local をつける）
if hp > 5 then         -- もし〜なら
  hp = hp - 1
end
local list = { "a", "b" }      -- 配列（1 から数える）
for i, v in ipairs(list) do    -- くり返し
  -- v は "a"、"b"
end
function hello(name)           -- 関数
  return name .. "さん"        -- .. は文字をつなぐ
end
```
`nil` は「何もない」。`--` から行の終わりまではコメント（説明）です。
数を文字にすると（`tostring(x)` や `"HP " .. x`）、小数は **14けた** までになります（`1/3` → `0.33333333333333`、`1e15` 以上は `1e+15` の形）。
`string.upper` / `string.lower` が変えるのは英字（a〜z、A〜Z）だけです。どちらも、サーバーでも筐体でも同じ結果になります。

**数のルール（大事）**：`skill.lua` と `item.lua` の中に書いてよい数は **0 と 1 だけ** です。
威力・秒数・範囲などの数は、必ず `unit.yaml` / `item.yaml` の `params` に書き、Lua からは `P.名前` で読みます。
数はクラスの投票やバランス調整で見えるようにするためです（どうしても必要な行は、行の最後に `-- number-ok` と書いて先生と相談）。
テスト（`tests/*.lua`）の中では、位置や時間の数を書いてかまいません。

## 2. 自分のフォルダを作る

```
content/students/rei/
  student.yaml          アバターの情報
  unit/unit.yaml        ユニットのデータ（名前、ステータス、スキルのきっかけと params）
  unit/skill.lua        スキルの中身  cast(me)
  unit/card.md          ユニットのカード（説明文）
  item/item.yaml        アイテムのデータ
  item/item.lua         アイテムの中身（フック）
  item/card.md          アイテムのカード（作者のサイン入り）
  tests/test_*.lua      自分で書くテスト
```

`student.yaml`（アバターを VRoid Hub で許可した人は先生が書き方を教えます）：
```yaml
schema: 1
id: rei
avatar:
  source: none
```

## 3. ユニットのデータ（`unit/unit.yaml`）

```yaml
schema: 1
name: 弓使いのレイ
stats: { hp: 4, atk: 7, range: 6, speed: 3 }
skill:
  name: ねらい撃ち
  trigger: { kind: enemy_in_range, range: 6 }
  params:
    power: { type: power, value: 250 }
  preview: { shape: none }
```

- `stats`：体力 `hp`・攻撃 `atk`・射程 `range`・速さ `speed`。それぞれ 1〜10、**合計はちょうど 20**（仕様書 3.4 の固定ポイント）。
- `skill.trigger`：スキルが発動する「きっかけ」。一覧は [効果の一覧 › きっかけ](../effects-ja.md)。
  例：`enemy_in_range`（敵が射程に入ったら）、`enemies_at_least`（敵が集まったら）、`ally_hurt`（味方がけがをしたら）、`always`。
- `skill.params`：Lua で使う数。型は `cells`（マス）、`power`（攻撃力の %）、`percent`、`seconds`、`count`、`degrees`、`number`。
- `preview`：盤に描く範囲の形（「配置を確認」のとき）。`self_circle`、`line`、`cone`、`circle`、`none`。
- **クールダウンは書きません。** クラスの投票で 1〜10 の段階が決まります（何秒になるかは秘密です。仕様書 3.8）。
  スキルはウェーブの始めはクールダウン中から始まります（仕様書 3.5）。

## 4. 最初のスキル（`unit/skill.lua`）

スキルは `cast(me)` という関数です。`me` は自分のユニット。発動したとき **何が起きるか** を書きます（仕様書 3.5）。

```lua
-- ねらい撃ち: いちばん進んでいる敵に、強い一撃
function cast(me)
  local target = me:first("most_advanced")
  if target == nil then
    return
  end
  me:damage(target, { power = P.power })
  me:log("ねらい撃ち！")
end
```

1. **標的を選ぶ**：`me:first(選び方)` は 1 体、`me:find(選び方, { count = … })` は複数、`me:area(形, { … })` は範囲の中の全部。
   選び方：`most_advanced`（いちばん進んだ敵）、`nearest`、`strongest`、`weakest`、`boss`、`lowest_hp_pct`（体力の割合がいちばん低い）など。
   味方を選ぶときは `{ side = "ally" }`。
2. **効果をかける**：`me:damage`、`me:slow`、`me:heal`、`me:shield`、`me:buff` など。くわしい範囲は [効果の一覧](../effects-ja.md)。
   範囲より大きい数は自動で直され、テストに「注意」（`lua_warn`）が出ます。
3. **ログ**：`me:log("文")` は盤のログと自分のページに出ます（40 文字まで）。

`target == nil`（敵がいない）のチェックは大事です。効果に `nil` を渡してもエラーにはなりませんが、
「誰もいないとき」を考えるくせをつけましょう（AI レビューもよく質問してきます）。

### 範囲のスキルの例

```lua
-- 自分のまわりの敵にダメージとスロー
function cast(me)
  local foes = me:area("self_circle", { radius = P.radius })
  me:damage(foes, { power = P.power })
  me:slow(foes, { pct = P.slow_pct, sec = P.slow_sec })
end
```

### 直線スキル（`line`）の注意

`me:area("line", { dir = "facing", length = P.length, width = P.width })` は、駒が **向いている方向** にのびる長方形です。
向きは駒の上面のマーカーで決まります（マーカーの上辺が駒の背面）。

- **はば 1 マスの直線は、まっすぐな道の延長線上（道のまっすぐな部分と同じ列）に立って、道に沿って向けたときだけ当たります。**
  道の横に立って道と平行に向けても、はば 1 の長方形は道に触れません（ライブラリの検証で分かったこと）。
- 道の横から撃つなら、駒を道のほうへ向けるか、はばを 2 以上にします（フィクスチャの `fuuka` は、はば 2）。
- テストでは `test_line` マップ（上から 8 行目、y = 7 の列がまっすぐな道）で、立つ位置と向きを変えて確かめましょう。
  `facing` は度で、0 = 盤の上、90 = 右、時計回りです。

## 5. カード（`unit/card.md`）— 数字を直接書かない

カードの説明文には **数字を書きません**。数は `{{ }}` の「差し込み」で入れます（仕様書 4.5「説明文の数値はテンプレートで差し込む」）。
こうすると、params を変えてもカードと中身がずれません。ゲート 3 が自動でチェックします。

```markdown
# {{unit.name}}
体力 {{value.hp}}・攻撃 {{value.atk}}・射程 {{value.range}}・速さ {{value.speed}}
## スキル「{{skill.name}}」 {{cooldown}}
射程の中でいちばん進んでいる敵に、攻撃力の{{P.power}}%の{{effect.damage}}を与える。
```

| 差し込み | 出るもの |
|---|---|
| `{{P.名前}}` | params の値 |
| `{{value.hp}}` など | ステータスから計算した実際の値（体力 300、射程 2.25マス など） |
| `{{stat.atk}}` | 振ったポイント（アイテムのカードでは `+2` のような増減） |
| `{{cooldown}}` | 「クールダウン Lv.4」（秒は出ません） |
| `{{price}}` | アイテムの値段 |
| `{{effect.damage}}`、`{{shape.line}}` | 効果・形の日本語名 |
| `{{author}}` | 作者のサイン（ニックネーム） |
| `{{timer}}` | アイテムの `timer_sec` |

ルール：差し込みの外に数字（半角・全角とも）を書かない／params は **全部** カードと Lua の両方に出す。

## 6. アイテム（`item/item.yaml`、`item/item.lua`、`item/card.md`）

```yaml
schema: 1
name: 集中のはちまき
stats: { atk: 2, hp: -1 }
hooks: [on_kill]
params:
  pct: { type: percent, value: 20 }
  sec: { type: seconds, value: 3 }
```
- `stats`：装備した人のステータスの増減。それぞれ −3〜+3、プラスの合計は 4 まで。
- `hooks`：`item.lua` に書いた関数の名前と **同じ** にします。

```lua
-- 敵をたおすと、少しのあいだ攻撃が上がる
function on_kill(me, enemy)
  me:buff(me, { stat = "atk", pct = P.pct, sec = P.sec })
end
```
フックの `me` は **アイテムを装備した人** です（自分以外が買うこともあります）。使えるフック：

| フック | いつ |
|---|---|
| `on_wave_start(me)` | ウェーブの始め |
| `on_attack(me, target)` | ふつうの攻撃が当たったあと（よく呼ばれるので威力は小さく制限） |
| `on_skill(me)` | スキルのあと |
| `on_hurt(me, attacker, amount)` | ダメージを受けたとき |
| `on_kill(me, enemy)` | 敵をたおしたとき |
| `on_down(me)` / `on_revive(me)` | 倒れたとき／復活したとき |
| `on_timer(me)` | `timer_sec` 秒ごと（`item.yaml` に `timer_sec:` を書く） |

アイテムのカードには **作者のサイン `{{author}}` が必須** です（仕様書 3.7）：
```markdown
# {{item.name}}　{{price}}
攻撃 {{stat.atk}}・体力 {{stat.hp}}
敵をたおすたびに、{{P.sec}}秒のあいだ攻撃を{{P.pct}}%{{effect.buff}}する。
作：{{author}}
```
「自分専用の尖った品」にするか「みんなが買う汎用品」にするかは、作者が決めます。

## 7. テストを書く（`tests/test_*.lua`）

テストは「自分の効果が思ったとおりに動くか」を確かめるプログラムです（仕様書 4.5「生徒自身が書く、効果のテスト」）。
`test_` で始まる関数が 1 つずつ、新しいテスト用の世界で動きます。テストではクールダウンは全段階 6 秒です（本番の秒数とは関係ありません）。

```lua
-- スキル: 射程の中の敵にダメージが入る
function test_skill_hits_most_advanced()
  local W = test.world{ map = "test_open" }        -- テスト用の世界
  local me = W:me{ x = 5, y = 5 }                  -- 自分のユニットを置く（マス）
  local near = W:enemy{ type = "dummy", x = 6, y = 5 }   -- 動かない的
  W:cast(me)                                       -- スキルを今すぐ使う
  W:run(0.5)                                       -- 0.5 秒すすめる
  expect.lt(near.hp, near.max_hp, "ダメージが入っていない")
  expect.no_error(W)
end

-- アイテム: 敵をたおすと攻撃が上がる
function test_item_buff_on_kill()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }   -- "self" = 自分のアイテムを装備
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:fire(me, "on_kill", e)                         -- フックを直接呼ぶ
  expect.has(me, "buff")
  expect.no_error(W)
end
```

| 書き方 | 意味 |
|---|---|
| `test.world{ map = "test_open" }` | マップ：`test_open`、`test_line`、`test_corner`、`test_fork` |
| `W:me{ x=, y=, facing=, items= }` | 自分のユニット |
| `W:ally{ template = "test_tank", x=, y= }` | テスト用の味方（`test_tank`、`test_healer`、`test_slow`、`test_dps`） |
| `W:enemy{ type = "dummy", x=, y= }` | 動かない的（`dummy`、ボスの `dummy_boss`）。`lane = "A"` で道を歩く |
| `W:cast(h)`、`W:fire(h, "フック名", …)`、`W:run(秒)` | スキルを使う／フックを呼ぶ／時間をすすめる |
| `expect.eq / ne / lt / le / gt / ge(a, b, "メッセージ")` | 比べる |
| `expect.has(h, "slow")`、`expect.truthy(v)`、`expect.no_error(W)` | 状態がある／正しい／エラーなし |

**ゲート 4 の条件**：`W:cast` で自分のスキルを使うテストが 1 つ以上／`item.lua` のフック全部をそれぞれ使うテストがある／全部通る／合計 10 秒以内。

「敵がいないとき」「味方が遠いとき」など、**効かないはずの場面** のテストも書くと強いテストになります（完成例 `nono` の `test_skill_does_not_reach_far_ally`）。

## 8. テストを動かす

ブラウザ：ゲームのページ →「テスト」→ ソースに自分のブランチを選んで「**自分のテストを実行**」。
マップ・テストウェーブ・味方を選んで、自分のユニットを置いて試すこともできます（本番のウェーブは試せません。仕様書 4.3）。

自分のパソコン（リポジトリの一番上のフォルダで）：
```bash
dotnet run --project tools/Tensei.Cli -c Release -- test content/students/rei
```
結果は日本語で出ます。最後が「合格」なら OK、だめなら行番号とメッセージを見て直します。

このページの完成例は次のコマンドで確かめられます（`--content content` は、例のフォルダが `content/students/` の外にあるため）：
```bash
dotnet run --project tools/Tensei.Cli -c Release -- test docs/guides/student/examples/rei --content content
dotnet run --project tools/Tensei.Cli -c Release -- test docs/guides/student/examples/nono --content content
```

## 9. よくあるエラー

| メッセージ・症状 | 原因と直し方 |
|---|---|
| ステータスの合計が 20 ではない | `stats` の 4 つを足して 20 にする |
| Lua に 0 と 1 以外の数がある | 数を `params` に移して `P.名前` で読む |
| カードに数字がある／差し込みが解決できない | 数字を `{{P.名前}}` などにする。名前のつづりを確認 |
| params がカードか Lua に出てこない | 使わない params は消す。使うならカードにも書く |
| `hooks` と関数が合わない | `item.yaml` の `hooks:` と `item.lua` の `function` の名前をそろえる |
| 「処理が長すぎます」 | くり返しが終わらない。`for` や `while` を見直す |
| 「…が無限大（inf）です」「…が nan（数ではない値）です」 | 0 で割った数を効果などに渡した。Lua では `1 / 0` は無限大（inf）、`0 / 0` は nan になり、その場ではエラーになりません（たとえば敵の数 `#foes` が 0 のときの `P.power / #foes`）。割る前に `if #foes > 0 then … end` のように 0 でないか確かめる |
| 「数が大きすぎます: 1e999」 | 書いた数が大きすぎて無限大になる。とても大きい数がほしいときは `math.huge` を使う |
| スキルが止まった（ログ） | 実行中のエラー。そのウェーブの間だけ止まり、ほかの人には影響しません。テストで再現して直す |

## 10. 次へ

- [プルリクエストの出し方](pr-guide-ja.md) で提出します。マージされると「承認待ち」になり、発表会・再発表でクラスに承認されるとゲームに入ります。
- もっと新しい効果を作りたい人は [C# でライブラリを広げる](csharp-extension-ja.md)。
