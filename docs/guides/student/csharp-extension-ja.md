# C# でライブラリを広げる（希望者向け）

全員が書くのは Lua です。Lua で使える「効果」「標的の選び方」「範囲の形」「きっかけ」を **新しく増やしたい** 人だけが、
C# で **ライブラリ** に機能を足すプルリクエストを出せます（仕様書 1.2、4.1、4.5）。Unity（C#）の学習にもなります。
ゲームの進行・勝ち負け・マーカー読み取りなどの **コア** は先生の担当で、生徒はさわれません（仕様書 4.1）。

先に [Lua チュートリアル](lua-tutorial-ja.md) と [プルリクエストの出し方](pr-guide-ja.md) を終えておいてください。

## 1. どこに書くか

| もの | 場所 |
|---|---|
| 拡張のコード | `core/Tensei.Library/Extensions/<自分のID>/*.cs` |
| テスト（xUnit、1 つの拡張につき 1 つ以上） | `core/tests~/Tensei.Library.Tests/Extensions/<自分のID>/*.cs` |

ライブラリの PR は **この 2 か所だけ** をさわります（コンテンツと混ぜない。ゲート 0 が確認します）。
完成例：`core/Tensei.Library/Extensions/_sample/Freeze.cs`（効果 `freeze` 凍結）と、
そのテスト `core/tests~/Tensei.Library.Tests/LuaGoldenAndExtensionTests.cs` の `ExtensionTests.FreezeStopsAndMarksTheEnemy`。

## 2. 4 つの拡張ポイント

| インターフェイス | 属性 | Lua からの使い方 | 例 |
|---|---|---|---|
| `IEffect` | `[LuaEffect("名前", Ja=, Side=, Help=, Example=)]` | `me:名前(標的, { … })` | 凍結、吸い取り |
| `ISelector` | `[LuaSelector(…)]` | `me:find("名前")` | 「いちばん速い敵」 |
| `IShape` | `[LuaShape(…)]` | `me:area("名前", { … })` | 十字、リング |
| `ITrigger` | `[LuaTrigger(…)]` | `unit.yaml` の `trigger: { kind: 名前 }` | 「ボスの体力が半分を切ったら」 |

効果の例（完成例を短くしたもの）：
```csharp
namespace Tensei.Library.Extensions.Rei {
  [LuaEffect("freeze", Ja = "凍結", Side = Side.Enemy,
             Help = "{sec}秒のあいだ動きも攻撃も止める（ボスは半分）",
             Example = "me:freeze(me:first(\"most_advanced\"), { sec = P.sec })")]
  public sealed class Freeze : IEffect {
    [Param("sec", ParamKind.Seconds, Min = 0.25, Max = 3, Ja = "止める秒数")] public int SecTicks;  // ライブラリが入れる
    public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets) {
      int n = 0;
      foreach (var t in targets) {
        if (!t.IsEnemy || !ctx.World.IsAlive(t)) continue;
        ctx.World.AddStatus(t, StatusKey.Stun, SecTicks);
        n++;
      }
      return n;
    }
  }
}
```

## 3. 守ること（ゲート 1 とアナライザーが自動で確認）

- 使ってよいのは `EffectContext.World`（`WorldApi`）だけ：敵や味方を調べる、図形の計算、`ApplyDamage`、`Heal`、`AddShield`、
  `AddStatus`（今ある状態だけ）、`Knockback`、`CutCooldown`、`Log`。新しい状態の種類やルールの変更はコアの変更なので先生の担当です。
- 名前は `snake_case` の英数字。ほかと同じ名前・組み込みと同じ名前は不可。`Ja`（日本語名）と `Help`（説明）は必須
  （[効果の一覧](../effects-ja.md) はここから自動で作られます）。
- **同じ入力なら必ず同じ結果**（決定的）にするため、アナライザー `Tensei.Analyzers` が次を禁止します：

| コード | 禁止 |
|---|---|
| `TENSEI001` | `float` / `double`（小数）を使う計算。整数（`int`、`long`）で書く。平方根は `Isqrt`、角度は `Trig.Sin65536` の表 |
| `TENSEI002` | 乱数 `System.Random`、時刻 `DateTime` / `DateTimeOffset` / `Stopwatch` / `TimeZoneInfo`、`Guid`、`Environment`、`Process`、`Activator`、`AppDomain`、`GC`、`Console`、`Dictionary` / `HashSet`（並び順が決まらない）、`GetHashCode`、名前空間 `System.Threading` / `System.IO` / `System.Net` / `System.Reflection` / `System.Runtime.InteropServices` / `System.Security.Cryptography` |
| `TENSEI003` | 書きかえられる `static` の変数 |

警告もエラー扱いです（`dotnet build` が警告ゼロで通ること）。

## 4. テスト

```bash
. tools/env.sh   # 先生のサーバーの場合
dotnet test core/tests~/Tensei.Library.Tests --filter "FullyQualifiedName~Extensions.Rei"
```
完成例のテストのように、小さな世界（`LK.Solo(...)`）に敵を出し、Lua から自分の効果を呼んで、イベントや状態を確かめます。
ゲート 4 では、自分のテストに加えて **ライブラリとコアの全部のテスト・リプレイの一致・全員の生徒のテスト** が動きます
（自分の変更が、ほかの人のスキルをこわしていないことを確かめるため）。

## 5. ライブラリの PR の流れ

1. ブランチ `<自分のID>/<内容>` で push し、PR を出す。ゲート 0 がラベル `library` を自動で付けます。
2. ライブラリの PR は C# のコードを実行するので、**先生がコードを読んでラベル `library-run` を付けるまで、テスト（`gate/tests`）は保留** のままです。
3. ゲートが全部緑になり、先生がマージすると、サーバーで使えるようになり（テスト環境とブラウザのテストページ）、効果の一覧も作り直されます。
4. **筐体の画面（Unity）は、先生が筐体のプレイヤーを作り直す（リビルド）まで新しい効果を知りません。**
   そのあいだ、その効果を使うウェーブは、サーバーが計算した結果（フレーム）をそのまま筐体に流して表示します。ゲームは止まりませんが、
   演出が少し簡単になることがあります。
5. 新しい効果をスキルで使うのは、ふつうのコンテンツの PR（自分の `skill.lua`）で。発表会・再発表でクラスの承認が要るのは同じです。
