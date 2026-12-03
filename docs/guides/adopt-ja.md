# あなたの学校で採用する（クイックスタート）

「クラス転移タワーディフェンス」は、50 型の 4K パネルを机のように平らに置き、ARマーカー付きの駒を立てて遊ぶ、
クラス全員で作る協力型タワーディフェンスの授業です。生徒は自分のユニットとアイテムを Lua で作り、Git のプルリクエストで提出します。
このページは、ほかの学校がまず **小さな試作**（仕様書 1.7：Ubuntu ノート PC とスマホで、ユニット数体）を動かすための手順です。

## 1. 何が必要か

| 段階 | 機材 | 費用感 |
|---|---|---|
| 試作（このページ） | Ubuntu のノート PC 1 台、フルHD のモニター 1 台（平らに置く）、スマホ 1 台とスタンド、駒 3〜6 個（紙と木材） | 手持ちの物でできる |
| 本番 | 50型4Kパネル（水平置き対応）、筐体、4K UVC カメラ、照明、PC、駒 25 個以上 | [ハードウェアガイド](../../hardware/guide-ja.md) |

授業の進め方：[先生用ガイド](teacher-ja.md)。生徒用：[Lua チュートリアル](student/lua-tutorial-ja.md)。公開と注意：[公開の手引き](publishing-ja.md)。

## 2. 試作の仕組み

```
スマホ（IPカメラアプリ）──映像(Wi-Fi)──▶ ビジョン 127.0.0.1:8931 ──▶ ゲームサーバー 127.0.0.1:8920 ◀── 先生・生徒のブラウザ
                                                                         │ WebSocket
                                       フルHD モニター（平置き）◀── 筐体プレイヤー（Unity、--output-scale 0.5）
```
本番との違い（設計書 00-overview §5）：画面はフルHD、Unity は 3840×2160 で描いて半分に縮小（`--output-scale 0.5`）、
カメラはスマホの映像（ビジョンの `url` ソース）、ビジョンの `pitch_mm` は「盤の実寸 ÷ 2160」、駒は 3〜6 個。

## 3. 手順

### 3.1 準備（Ubuntu 24.04 LTS）
```bash
sudo apt install git git-lfs curl
git clone <公開リポジトリの URL> ~/class_tensei && cd ~/class_tensei
mkdir -p ~/class_tensei_state/toolchains ~/secrets/class_tensei && chmod 700 ~/class_tensei_state ~/secrets/class_tensei
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 8.0 --install-dir ~/class_tensei_state/toolchains/dotnet
curl -LsSf https://astral.sh/uv/install.sh | env UV_INSTALL_DIR=~/class_tensei_state/toolchains/bin sh
. tools/env.sh && dotnet --version
```

### 3.2 ゲームサーバー
```bash
. ~/class_tensei/tools/env.sh
S=~/class_tensei_state/server
dotnet publish server/Tensei.Server/Tensei.Server.csproj -c Release -o $S/app
tools/Tensei.StageGen/make_dev_private.sh ~/class_tensei_state/private     # 公開用の練習ステージ（本番のステージは各校で作る）
head -c 32 /dev/urandom | base64 | tr -dc A-Za-z0-9 | head -c 40 > ~/secrets/class_tensei/cabinet_token
head -c 32 /dev/urandom | base64 | tr -dc A-Za-z0-9 | head -c 20 > ~/secrets/class_tensei/teacher_admin_password
chmod 600 ~/secrets/class_tensei/*
export Tensei__StateDir=$S Tensei__PrivateRepoPath=~/class_tensei_state/private \
       Tensei__ContentRepoUrl=$HOME/class_tensei Tensei__PublicBaseUrl=http://127.0.0.1:8920
cd $S/app
dotnet Tensei.Server.dll migrate
dotnet Tensei.Server.dll admin set-password < ~/secrets/class_tensei/teacher_admin_password
dotnet Tensei.Server.dll &          # 本番ではユニットにする（install-production-ja.md §3）
curl http://127.0.0.1:8920/healthz
```
- 試作では Forgejo を使わず、生徒のフォルダは手元のリポジトリ（`Tensei__ContentRepoUrl` にパスを書く）から取り込みます（提案）。
- 先生のパスワードはファイルから読むだけで、画面には出しません。ブラウザで `http://127.0.0.1:8920/admin` にログイン。

### 3.3 ビジョン（スマホをカメラにする）
```bash
. ~/class_tensei/tools/env.sh
uv venv ~/class_tensei_state/venvs/vision --python 3.12
uv pip install --python ~/class_tensei_state/venvs/vision/bin/python -e ~/class_tensei/vision
cd ~/class_tensei/vision
~/class_tensei_state/venvs/vision/bin/python -m tensei_vision serve --port 8931 &
```
1. スマホに IP カメラのアプリ（MJPEG か RTSP で映像を出せるもの）を入れ、PC と同じ Wi-Fi に。解像度 1920×1080、可能なら露出とピントを固定。
2. 映像の URL をビジョンに設定：
   ```bash
   curl -X PUT -H 'content-type: application/json' http://127.0.0.1:8931/config/source \
     -d '{"kind":"url","url":"http://<スマホのIP>:8080/video"}'
   ```
3. モニターを平らに置き、盤（画面の左の正方形、1080×1080 px）の一辺を定規で測る。`pitch_mm` = 盤の実寸(mm) ÷ 2160。
   例：盤が 340 mm なら 0.1574。
   ```bash
   curl -X PUT -H 'content-type: application/json' http://127.0.0.1:8931/config/geometry \
     -d '{"pitch_mm":0.1574,"piece_top_mm":101.0,"cover_sheet":{"thickness_mm":0,"refractive_index":1.5}}'
   ```
   （保護板なし：駒 100 mm ＋ フェルト 1 mm。）
4. スマホを盤の中心の真上に固定（盤全体と少しの余白が映る高さ）。

### 3.4 筐体プレイヤー（Unity）
Linux 用のプレイヤー一式（`Tensei.x86_64`）を `~/class_tensei_state/builds/unity-latest/` に置きます
（自分で作る場合は Windows に Unity Hub で Unity 6000.6.7f1 と Linux Build Support (Mono) を入れ、`tools/unity/build_linux.sh`）。
```bash
~/class_tensei_state/builds/unity-latest/Tensei.x86_64 -screen-fullscreen 1 -screen-width 1920 -screen-height 1080 \
  --output-scale 0.5 --tensei-server ws://127.0.0.1:8920/ws/cabinet --tensei-token-file ~/secrets/class_tensei/cabinet_token
```
フルHD のモニターに全画面で出します（ノート PC の画面は「ミラー」にしない）。

### 3.5 キャリブレーションと最初のウェーブ
1. `hardware/printables/calibration_target_charuco_a4.pdf` を実寸で印刷。管理画面「カメラ」で「**キャリブレーション用に撮影**」を 10 回以上（いろいろな位置・角度）→「**キャリブレーションを計算**」。
2. 「生徒」で 3〜6 人（ニックネームだけ）を登録、マーカー ID 0〜5。
3. `hardware/printables/piece_nets_ids_0-49.pdf` から ID 0〜5 の展開図をつや消しで印刷し、駒を作る（[ハードウェアガイド](../../hardware/guide-ja.md) §9）。
4. 駒を盤に置き、「ゲーム」→「**確認スキャン**」→「カメラ」の「注釈つきスナップショットを開く」で全部の ID が見えるか確認。
   スマホの位置は「**設置チェック**」の助言で直す（スキャン画面が出ている間に押す）。
5. 「**ゲーム開始**」→「**今すぐウェーブ**」。

ビジョンのシミュレーションでは、1080p のスマホ映像（自動露出・圧縮あり）でも、暗いスキャン画面なら全部の駒が正しく読めました。
明るいゲーム画面のままでは読み間違いがあるので、必ずスキャン画面（暗い単色＋基準マーカー）で読みます。

## 4. 本番に進むとき

1. 学校の許可と、生徒の同意（[先生用ガイド](teacher-ja.md) §1）。
2. 機材（[ハードウェアガイド](../../hardware/guide-ja.md)）と筐体 PC（[install-production-ja.md](install-production-ja.md)）。
3. 生徒の Git（Forgejo）と AI レビュー（`tools/forgejo/`、`tools/ai_review/`）。AI レビューの API キーは各校で用意し、規約を確認。
4. 自分の学校用の本番ステージを作る（`tools/Tensei.StageGen`、非公開リポジトリ。生徒に見せない）。

---

## English summary

*Class Transfer Tower Defense* is a classroom AR tower-defence game: a 50" 4K panel laid flat as a table, square pieces
with ArUco markers read by an overhead camera, a Unity cabinet client, an ASP.NET Core game server and student-written
Lua. To try it at your school, start with the prototype above (Ubuntu laptop, a flat 1080p monitor, a smartphone
camera stream via the vision `url` source, Unity with `--output-scale 0.5`, vision `pitch_mm` = board side / 2160,
3–6 pieces). Then follow the hardware guide (`hardware/guide-ja.md`) and the production install guide. Everything
written for the project is MIT; see `LICENSE`, `docs/THIRD_PARTY.md` and `docs/guides/publishing-ja.md`.
