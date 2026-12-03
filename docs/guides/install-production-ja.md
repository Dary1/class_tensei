# 本番の筐体PCへのインストール（Ubuntu）

教室の筐体 PC で、ゲームサーバー・ビジョン（マーカー読み取り）・筐体プレイヤー（Unity）を 24 時間動かすための手順です。
構成は設計書 `docs/design/00-overview.md` §2（筐体 PC のプロセス）と §5（開発と本番の違い）に従います。
ユニットファイルは開発サーバーで使っている `tools/systemd/*` をもとにしています。本番用に新しく書いたもの（ビジョン・筐体プレイヤー・バックアップ）は **（提案）** です。

| プロセス | ポート・出力 | systemd ユーザーユニット |
|---|---|---|
| ゲームサーバー | `127.0.0.1:8920`（生徒用に LAN かトンネル） | `class-tensei-server.service` |
| ビジョン | `127.0.0.1:8931` | `class-tensei-vision.service`（提案） |
| 筐体プレイヤー | 全画面 3840×2160 | `class-tensei-cabinet.service`（自動ログインの画面セッション、提案） |
| トンネル（使う場合） | — | `class-tensei-tunnel.service` |
| バックアップ | `~/class_tensei_state/backup/` | `class-tensei-backup.timer`（毎晩、提案） |

Forgejo（生徒の Git）・AI レビュー・ステージ作成は筐体ではなく、先生のサーバー（このプロジェクトでは devserver）で動きます。

## 1. OS とユーザー

1. Ubuntu LTS（デスクトップ版）をインストール。ユーザー名 `tensei`（パスワードは学校の管理者が保管）。
2. 自動ログイン：設定 → ユーザー →「自動ログイン」をオン（GDM の場合 `/etc/gdm3/custom.conf` の `AutomaticLoginEnable=true`、`AutomaticLogin=tensei`）。
3. 画面のロック・スクリーンセーバー・画面オフを無効にする（設定 → プライバシー → 画面ロック：オフ、電源 → 画面のブランク：しない）。
4. ユーザーのサービスをログアウト中も動かす：`sudo loginctl enable-linger tensei`
5. 時刻：`timedatectl set-timezone Asia/Tokyo`、NTP を有効に（`sudo apt install chrony`、`chronyc tracking` で同期を確認）。
   **お昼の判定は筐体の時計で行う** ので必須です。学校のネットワークで外部 NTP が使えなければ、学校の NTP サーバーを `/etc/chrony/chrony.conf` に書く。
6. 自動更新：`unattended-upgrades` はセキュリティ更新のみ、再起動は授業日の夜中（例：`Unattended-Upgrade::Automatic-Reboot-Time "03:30";`）。
7. BIOS：「電源が戻ったら自動で起動（AC Power Recovery: On）」。停電から自動で復帰させるため。
8. パッケージ：`sudo apt install git git-lfs curl v4l-utils sqlite3 chrony`

## 2. ツールチェーン（ユーザー `tensei` で、sudo なし）

```bash
git clone <学校の Forgejo>/class/tensei.git ~/class_tensei     # または公開リポジトリ
cd ~/class_tensei
mkdir -p ~/class_tensei_state/toolchains ~/secrets/class_tensei && chmod 700 ~/class_tensei_state ~/secrets/class_tensei
# .NET 8 SDK（global.json の版）
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 8.0 --install-dir ~/class_tensei_state/toolchains/dotnet
# uv（Python 3.12 の管理）
curl -LsSf https://astral.sh/uv/install.sh | env UV_INSTALL_DIR=~/class_tensei_state/toolchains/bin sh
. tools/env.sh          # dotnet / uv にパスが通る
dotnet --version        # 8.0.4xx
```

## 3. ゲームサーバー

```bash
. ~/class_tensei/tools/env.sh
S=~/class_tensei_state/server
dotnet publish server/Tensei.Server/Tensei.Server.csproj -c Release -o $S/app
# トークン（筐体プレイヤー用）。中身は表示しない
head -c 32 /dev/urandom | base64 | tr -dc A-Za-z0-9 | head -c 40 > ~/secrets/class_tensei/cabinet_token
chmod 600 ~/secrets/class_tensei/cabinet_token
cd $S/app
Tensei__StateDir=$S dotnet Tensei.Server.dll migrate
# 先生のパスワード：標準入力から（コマンドラインに書かない）
Tensei__StateDir=$S dotnet Tensei.Server.dll admin set-password < ~/secrets/class_tensei/teacher_admin_password
```
`teacher_admin_password` は先生が作り、`chmod 600` で保管します。

非公開リポジトリ（ステージと、クールダウンの段階→秒の表）を先生のサーバーから受け取ります（生徒には見せない、設計 D8）：
```bash
git clone ssh://<先生のサーバー>/~/class_tensei_state/private ~/class_tensei_state/private
```

ユニット（開発用の `tools/systemd/class-tensei-server.service` から、開発専用の行を消したもの）：
`~/.config/systemd/user/class-tensei-server.service`
```ini
[Unit]
Description=class_tensei game server (production)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
WorkingDirectory=%h/class_tensei_state/server/app
ExecStart=%h/class_tensei_state/toolchains/dotnet/dotnet %h/class_tensei_state/server/app/Tensei.Server.dll
Restart=always
RestartSec=5
Environment=DOTNET_ROOT=%h/class_tensei_state/toolchains/dotnet
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=Tensei__StateDir=%h/class_tensei_state/server
Environment=Tensei__PrivateRepoPath=%h/class_tensei_state/private
Environment=Tensei__VisionUrl=http://127.0.0.1:8931
Environment=Tensei__ContentRepoUrl=<先生のサーバーの Forgejo>/class/tensei.git
Environment=Tensei__PublicBaseUrl=http://<筐体の名前>:8920
# 学校の LAN から生徒が開く場合だけ（§6）
#Environment=Kestrel__Endpoints__Http__Url=http://0.0.0.0:8920
NoNewPrivileges=yes
MemoryMax=1G
StandardOutput=journal
StandardError=journal
SyslogIdentifier=class-tensei-server

[Install]
WantedBy=default.target
```
`Tensei__DevMode` は書かない（本番は `false`）。Forgejo のトークン・Webhook の秘密は `~/secrets/class_tensei/forgejo_server_token`、
`forgejo_webhook_secret` に置きます（先生のサーバーの `tools/forgejo/provision.py` が作る）。

## 4. ビジョン（マーカー読み取り）

```bash
. ~/class_tensei/tools/env.sh
uv venv ~/class_tensei_state/venvs/vision --python 3.12
uv pip install --python ~/class_tensei_state/venvs/vision/bin/python -e ~/class_tensei/vision
```
`~/.config/systemd/user/class-tensei-vision.service`（提案）
```ini
[Unit]
Description=class_tensei vision service (127.0.0.1:8931)
After=network-online.target

[Service]
Type=simple
WorkingDirectory=%h/class_tensei/vision
ExecStart=%h/class_tensei_state/venvs/vision/bin/python -m tensei_vision serve --host 127.0.0.1 --port 8931 --state %h/class_tensei_state/vision
Restart=always
RestartSec=5
SupplementaryGroups=video
NoNewPrivileges=yes
MemoryMax=2G
StandardOutput=journal
StandardError=journal
SyslogIdentifier=class-tensei-vision

[Install]
WantedBy=default.target
```
カメラの設定（初回だけ、設定は状態フォルダに残る）：
```bash
curl -X PUT -H 'content-type: application/json' http://127.0.0.1:8931/config/source \
  -d '{"kind":"v4l2","device":"/dev/video0","width":3840,"height":2160,"fps":30,"fourcc":"MJPG","exposure":156,"focus":30,"gain":0}'
curl -X PUT -H 'content-type: application/json' http://127.0.0.1:8931/config/geometry \
  -d '{"pitch_mm":0.2854,"piece_top_mm":104.0,"cover_sheet":{"thickness_mm":3.0,"refractive_index":1.52},"camera_height_mm":800}'
```
値はハードウェアガイド §4.1（露出・焦点）、§2（ピッチ）、§5（高さ）、§8（保護ガラス）で決めたもの。ユーザー `tensei` は `video` グループに入れる（`sudo usermod -aG video tensei`）。

## 5. 筐体プレイヤー（Unity）

Linux 用プレイヤーは Windows の Unity エディタで作ります（`tools/unity/build_linux.sh`）。エディタは Unity Hub で
Unity 6000.6.7f1 と **Linux Build Support (Mono)** モジュールを入れたもの（Unity Hub の標準の場所なら設定不要、別の場所なら
環境変数 `UNITY_EDITOR` に `Unity.exe` のパス。モジュールがないとスクリプトが止まって知らせます）。できた `Tensei.x86_64` 一式を
`~/class_tensei_state/builds/unity-<版>/` に置き、`unity-latest` というシンボリックリンクを張ります。

`~/.config/systemd/user/class-tensei-cabinet.service`（提案。画面のあるセッションで動かす）
```ini
[Unit]
Description=class_tensei cabinet player (fullscreen 3840x2160)
After=graphical-session.target class-tensei-server.service
PartOf=graphical-session.target

[Service]
Type=simple
ExecStart=%h/class_tensei_state/builds/unity-latest/Tensei.x86_64 -screen-fullscreen 1 -screen-width 3840 -screen-height 2160 \
  -logFile %h/class_tensei_state/cabinet-player.log \
  --tensei-server ws://127.0.0.1:8920/ws/cabinet --tensei-token-file %h/secrets/class_tensei/cabinet_token
Restart=always
RestartSec=5

[Install]
WantedBy=graphical-session.target
```
- 画面の設定：パネルを 3840×2160・60 Hz、拡大率 100%、ほかの画面なし。夜間に画面を切る設定はしない（24 時間表示）。
- マウスカーソルを隠す（`unclutter` など）。スキャン画面にはカーソルも描いてはいけません（vision-interface §2.1）。
- 通知（アップデートのお知らせなど）が画面に出ないようにする（GNOME：通知をオフ）。

## 6. 生徒が使う入口（LAN かトンネル、学校が決める）

| 方法 | 設定 | 注意 |
|---|---|---|
| 学校の LAN（提案：まずこちら） | サーバーユニットの `Kestrel__Endpoints__Http__Url=http://0.0.0.0:8920` を有効に。ファイアウォール `sudo ufw allow from <学校のLAN>/24 to any port 8920` | 生徒は `http://<筐体の名前>:8920`。インターネットがなくてもお昼のウェーブは動く |
| Cloudflare トンネル | `class-tensei-tunnel.service`（`tools/systemd/`）、トークンは `~/secrets/class_tensei/tunnel_token`（600） | 学校のネットワーク規則と、公開ホスト名の扱いを確認 |

ビジョン（8931）は常に `127.0.0.1` だけ。外に出さない。

## 7. 起動と確認

```bash
systemctl --user daemon-reload
systemctl --user enable --now class-tensei-server class-tensei-vision class-tensei-cabinet class-tensei-backup.timer
curl -fsS http://127.0.0.1:8920/healthz && curl -fsS http://127.0.0.1:8931/health
journalctl --user -u class-tensei-server -n 50
```
管理画面 `/admin` →「状況」で、筐体（Unity）とビジョンが「正常」になっていること。続けてハードウェアガイド §10（キャリブレーション、設置チェック、スキャンの試験）。

**一人で設置チェックをするとき（提案）**：筐体プレイヤーを止めて、スキャン画面の画像を等倍・全画面で出してから「設置チェック」を押す。
```bash
systemctl --user stop class-tensei-cabinet
eog --fullscreen ~/class_tensei/vision/reference/scan_screen_3840x2160.png   # 等倍で表示されること
# 管理画面「カメラ」→「設置チェック」。終わったら
systemctl --user start class-tensei-cabinet
```

## 8. バックアップ（提案）

`~/class_tensei_state/server/tensei.db`（SQLite、WAL）を毎晩コピーします。`sqlite3 .backup` を使うと動作中でも安全です。

`~/.config/systemd/user/class-tensei-backup.service`
```ini
[Unit]
Description=class_tensei nightly backup

[Service]
Type=oneshot
ExecStart=/bin/sh -c 'd=%h/class_tensei_state/backup; mkdir -p $d; sqlite3 %h/class_tensei_state/server/tensei.db ".backup $d/tensei-$(date +%%Y%%m%%d).db" && find $d -name "tensei-*.db" -mtime +30 -delete'
```
`~/.config/systemd/user/class-tensei-backup.timer`
```ini
[Unit]
Description=class_tensei nightly backup timer

[Timer]
OnCalendar=*-*-* 02:30:00
Persistent=true

[Install]
WantedBy=timers.target
```
週 1 回、`backup/` を USB メモリか先生のサーバーへコピー（鍵付きの場所に保管。ニックネームが入っているので学校の外に持ち出さない）。
ビジョンの設定とキャリブレーション（`~/class_tensei_state/vision/`）も一緒にコピーしておくと、PC の交換のときにやり直さずに済みます。

## 9. 更新

- ゲームサーバー：`server/deploy.sh` と同じ流れで、`git pull` → `dotnet publish` → `migrate` → `systemctl --user restart class-tensei-server`。
  `server/deploy.sh` は開発用（偽のビジョン・開発用ステージ・25 人の仮の生徒を作る）なので、本番では §3 のコマンドを使い、
  **スキャン開始からウェーブの公開までの間は更新しない**（deploy.sh はその間は止まる。同じ確認を手で行う：管理画面「状況」が待機中のとき）。
- ビジョン：`git pull` → `uv pip install -e vision` → `systemctl --user restart class-tensei-vision`。
- 筐体プレイヤー：ライブラリ（C#）の変更が入ったら作り直して入れ替え、`systemctl --user restart class-tensei-cabinet`。
  入れ替えるまでは、サーバーが計算したフレームで表示されます（ゲームは止まらない）。
- 授業日のお昼の前後 30 分は、どの更新もしない。

## 10. 困ったとき

| 症状 | 確認 |
|---|---|
| サービスが動かない | `systemctl --user status class-tensei-*`、`journalctl --user -u <ユニット> -n 100` |
| ログアウトするとサービスが止まる | `loginctl show-user tensei | grep Linger`（`yes` にする） |
| お昼にならない／時刻がずれる | `timedatectl`、`chronyc tracking` |
| 停電のあと | 全部自動で起動する。「状況」で今日の状態を確認（サーバーが 15:00 までに戻れば追いつきで実行） |
| カメラ・スキャンの失敗 | [ハードウェアガイド](../../hardware/guide-ja.md) §14 |
