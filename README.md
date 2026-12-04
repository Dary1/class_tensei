# クラス転移タワーディフェンス（class_tensei）

ゲーム科の授業のための、クラス全員で作って遊ぶ協力型タワーディフェンスです。
50 型の 4K パネルを机のように水平に置き、ARマーカー付きの角柱の駒を立てて配置を決めると、毎日お昼に真上のカメラが駒を読み取り、ウェーブが自動で戦います。
生徒は自分のユニットとアイテムを **Lua** で作り（希望者は **C#** でライブラリを拡張）、Git のプルリクエストで提出します。

> ゲーム科に入学したら、クラスごと異世界に転移して、神殿を守るタワーディフェンスに参加させられていた。

**見本のクラスは架空です。** `content/students/` の 25 人（ニックネーム、ユニット、アイテム、Lua）は、テストと見本のために作った
架空のクラスで、実在の生徒のデータは入っていません。アバター（VRM）、王様の声の音声、本番用のステージもこのリポジトリには入っていません
（[第三者のもののライセンス](docs/THIRD_PARTY.md)）。

## まず読むもの

| 読む人 | 文書 |
|---|---|
| 採用を考えている学校 | [あなたの学校で採用する](docs/guides/adopt-ja.md)（ノート PC とスマホの試作から） |
| 先生 | [先生用ガイド](docs/guides/teacher-ja.md)（コマの計画、管理画面、毎日の運用、同意と規約の確認） |
| 生徒 | [Lua チュートリアル](docs/guides/student/lua-tutorial-ja.md)・[効果の一覧](docs/guides/effects-ja.md)・[カード設計シート](docs/guides/student/card-worksheet-ja.pdf)・[プルリクエストの出し方](docs/guides/student/pr-guide-ja.md)・[C# の拡張](docs/guides/student/csharp-extension-ja.md) |
| 筐体を作る人 | [ハードウェアガイド](hardware/guide-ja.md)（部品表、カメラ、保護材、筐体、照明、駒、設置とキャリブレーション） |
| 筐体 PC を設定する人 | [本番のインストール](docs/guides/install-production-ja.md) |
| 公開する人 | [公開の手引き](docs/guides/publishing-ja.md)（取り除くもの、ライセンス、動画） |
| 開発者 | 設計書 `docs/design/`（英語） |

## リポジトリの構成

| フォルダ | 中身 |
|---|---|
| `core/` | ゲームのシミュレーション（C#、決定的）、Lua の実行環境とライブラリ（`Tensei.Library`） |
| `server/` | ゲームサーバー（ASP.NET Core＋SQLite）：毎日のウェーブ、投票、ショップ、生徒と先生の Web 画面 |
| `vision/` | マーカー読み取り（Python＋OpenCV）：ArUco、レンズの補正、視差の補正、シミュレーション |
| `unity/` | 筐体の画面（Unity）：盤とデータ表示、オープニングとエンディング |
| `content/` | 生徒のユニットとアイテム（架空のクラス 25 人）、基準カード、テスト用のマップと味方 |
| `tools/` | プルリクエストのゲート、AI レビュー、ステージ生成、CLI（`tensei-cli`）、テストと公開の道具 |
| `hardware/` | ハードウェアガイド、図面、印刷物（マーカー、駒の展開図、キャリブレーション用ボード） |
| `docs/` | ガイド（日本語）、設計書（英語） |

## ビルドとテスト

必要なもの：.NET 8 SDK、Python 3.12（筐体の画面は Unity 6000.6.7f1、URP、Linux Build Support (Mono)。Unity Hub で入れれば設定不要、別の場所なら `UNITY_EDITOR`）。

```bash
# Python（ビジョン、駒の印刷、道具）。サーバーのテストもこの環境を使う
python3.12 -m venv .venv && . .venv/bin/activate && pip install -e "vision[test]"
export PRISM_PY="$PWD/.venv/bin/python"
# C#：コア、ライブラリ、ゲート、ステージ生成（単体テスト）
dotnet build Tensei.sln -c Release
dotnet test Tensei.sln -c Release --no-build --filter "Category!=Perf"   # perf checks: tools/perf/core_perf.sh
# ゲームサーバー（単体・結合・セキュリティ。Web の E2E は Playwright が必要）
dotnet build server/Tensei.Server.sln -c Release
dotnet test server/tests/Tensei.Server.Tests -c Release --no-build --filter "Category=Unit|Category=Integration|Category=Security"
# ビジョンと道具のテスト
(cd vision && python -m pytest -q -rs)   # 4 tests of the prism nets need pdftoppm (poppler-utils), otherwise they skip
python tools/py_tests.py --elsewhere vision/tests=vision   # every other Python test, found automatically (skips name their reason)
```
同じ手順をきれいなコンテナで確かめるスクリプト：`tools/publish/standalone_check.sh`。

ノート PC とスマホのカメラで動かす試作の手順は [あなたの学校で採用する](docs/guides/adopt-ja.md) にあります。
学校で運用するサーバー（Forgejo、AI レビュー、本番のステージ）の作り方は [本番のインストール](docs/guides/install-production-ja.md) です。

## ライセンス

このリポジトリのもの（コード、文書、ハードウェアの図面と印刷物）は MIT ライセンスです（[LICENSE](LICENSE)）。
フォント・ライブラリなど第三者のものはそれぞれのライセンスに従います（[docs/THIRD_PARTY.md](docs/THIRD_PARTY.md)、`LICENSES/`）。

---

## English

*Class Transfer Tower Defense* is a cooperative, classroom-built tower-defence game for a high-school game course.
A 50" 4K panel lies flat as a table; each student owns one square piece with an ArUco marker (DICT_4X4_50) on top.
Every day at noon an overhead 4K camera scans the pieces, the ASP.NET Core server runs a deterministic C# simulation
of the wave, and the Unity cabinet client replays it. Students write their unit's skill and their item in sandboxed
Lua (MoonSharp), test it with their own tests, and submit it through pull requests on a self-hosted Forgejo with
automated gates and an AI first review that only asks questions. Advanced students extend the C# library.

- **The class in `content/students/` is fictional** (25 invented nicknames for tests and examples). No real student
  data, no avatars, no generated voice and no production stages are included (`docs/THIRD_PARTY.md`).
- Build and test: .NET 8 SDK and Python 3.12 — see the commands above (`dotnet build/test Tensei.sln`, the server
  tests, `pytest` for `vision/` and `tools/`). The cabinet display is a Unity 6000.6.7f1 (URP) project in `unity/`.
- Try it: `docs/guides/adopt-ja.md` (prototype on an Ubuntu laptop + smartphone camera). Build the cabinet:
  `hardware/guide-ja.md`. Install: `docs/guides/install-production-ja.md`. Design documents (English): `docs/design/`.
- Licence: everything written for this project (code, documents, hardware) is MIT (`LICENSE`); third-party fonts and libraries
  keep their own licences (`docs/THIRD_PARTY.md`, `LICENSES/`).
