using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Tensei.Cabinet.Board;
using Tensei.Cabinet.Pane;
using Tensei.Cabinet.Protocol;
using Tensei.Cabinet.Scan;
using Tensei.Cabinet.Sim;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Networking;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace Tensei.Cabinet.App
{
    public enum Mode { Offline, Idle, Preview, Scan, Wave, Result, Vote, Opening, Ending, Replay }

    /// <summary>
    /// The cabinet client (50-unity-client §2): builds the 3840×2160 layout, runs the mode state machine driven by the
    /// server (I5), verifies and plays waves, shows every failure state. One instance lives in the Cabinet scene.
    /// </summary>
    public sealed class CabinetApp : MonoBehaviour
    {
        public const int ScanLayer = 30, BoardLayer = 29;
        public static CabinetApp Instance { get; private set; }
        public static Func<ICabinetTransport> TransportOverride;    // tests
        public static Func<IContentSource> ContentOverride;         // tests

        public AppArgs Args { get; private set; }
        public Mode Mode { get; private set; } = Mode.Offline;
        public Camera MainCamera { get; private set; }
        public BoardView Board { get; private set; }
        public DataPane Pane { get; private set; }
        public ScanScreen ScanScreen { get; private set; }
        public CabinetClient Client { get; private set; }
        public IContentSource Content { get; private set; }
        public ICabinetTransport Transport { get; private set; }
        public readonly List<UnitInfo> Units = new List<UnitInfo>();
        public MapInfo NextMap { get; private set; }
        public string ErrorBanner { get; private set; }
        public JObject LastWavePlayed { get; private set; }
        public int WavesPlayed { get; private set; }
        public Metrics Metrics { get; private set; }
        public Func<string, JObject, IEnumerator> CinematicHook;     // REQ-0011: opening/ending (Tensei.Cinematics)

        Mode _beforeScan = Mode.Idle;
        string _scanId;
        float _scanStarted;
        float _resultUntil;
        float _previewUntil;
        int _attempt;
        DateTimeOffset? _nextWaveAt;
        bool _paused;
        DateTimeOffset? _retryAt;
        readonly WavePlayer _player = new WavePlayer();
        readonly BoardFrame _idleFrame = new BoardFrame();
        JObject _pendingBoardMap;
        int _waveId = -1;
        bool _waveFallback, _waveHashOk = true;
        int _firstMismatch = -1;
        List<string> _expectedCheckpoints;
        string _expectedFinal;
        string _expectedText;          // wave_play.text_digest (REQ-0031); null from older servers / results → state hash only
        bool _waveTextOk = true;
        float _waveBannerUntil;
        bool _waveStarted, _wavePlayedSent;
        Coroutine _waveRoutine;
        string _lastBundleJson; JObject _lastBundle;
        bool _statusOverlay;
        UnityEngine.UI.Text _statusText;
        float _lastClockUpdate = -1;
        Autotest _autotest;
        public int LastScanReadyFrame { get; private set; }

        // ------------------------------------------------------------------ boot
        void Awake()
        {
            Instance = this;
            Args = AppArgs.FromEnvironment();
            if (!string.IsNullOrEmpty(Args.HashCheck) && !Application.isEditor) { enabled = false; return; } // Boot handles it
            if (!string.IsNullOrEmpty(Args.BakeIn)) { enabled = false; return; }                             // CinematicsHost bakes avatars
            Application.runInBackground = true;
            Application.targetFrameRate = 60;
            QualitySettings.vSyncCount = 1;
            Cursor.visible = false;
            if (!Application.isEditor && Args.OutputScale == 1f && (Screen.width != Geo.ScreenW || Screen.height != Geo.ScreenH))
                Screen.SetResolution(Geo.ScreenW, Geo.ScreenH, FullScreenMode.FullScreenWindow);
            Metrics = new Metrics(Args.Metrics);
            BuildScene();
            CabinetScreen.SetScale(Screen.height / (float)Geo.ScreenH);

            Transport = TransportOverride?.Invoke() ?? MakeTransport();
            Content = ContentOverride?.Invoke() ?? MakeContent();
            Client = new CabinetClient(Transport, Hello);
            Client.Message += OnMessage;
            Client.OnlineChanged += OnOnline;
            if (!string.IsNullOrEmpty(Args.Autotest)) _autotest = new Autotest(this, Args);
            _player.Event += OnSimEvent;
            _player.Checkpoint += OnCheckpoint;
            EnterOffline();
        }

        ICabinetTransport MakeTransport()
        {
            string url = Args.Server ?? "ws://127.0.0.1:8920/ws/cabinet";
            string token = null;
            if (!string.IsNullOrEmpty(Args.TokenFile) && File.Exists(Args.TokenFile)) token = File.ReadAllText(Args.TokenFile).Trim();
            return new WsTransport(url, token);
        }

        IContentSource MakeContent()
        {
            if (!string.IsNullOrEmpty(Args.Mock)) return new DirectoryContentSource(Args.Mock);
            string url = Args.Server ?? "ws://127.0.0.1:8920/ws/cabinet";
            string token = null;
            if (!string.IsNullOrEmpty(Args.TokenFile) && File.Exists(Args.TokenFile)) token = File.ReadAllText(Args.TokenFile).Trim();
            return new HttpContentSource(url, token);
        }

        JObject Hello() => new JObject
        {
            ["client"] = "unity",
            ["version"] = Application.version,
            ["core_commit"] = SimFactory.CoreCommit,
            ["library_hash"] = SimFactory.LibraryHash,
            ["screen"] = new JArray(Screen.width, Screen.height),
            ["autotest"] = Args.Autotest,
        };

        void BuildScene()
        {
            var shader = Shader.Find("Tensei/VertexColor");
            var mat = new Material(shader) { name = "TenseiVertexColor" };

            var camGo = new GameObject("CabinetCamera");
            camGo.transform.SetParent(transform, false);
            camGo.transform.position = new Vector3(16f, -9f, -10f);
            MainCamera = camGo.AddComponent<Camera>();
            MainCamera.orthographic = true;
            MainCamera.orthographicSize = 9f;   // 18 cells = 2160 px tall; 32 cells wide at 16:9
            MainCamera.clearFlags = CameraClearFlags.SolidColor;
            MainCamera.backgroundColor = new Color32(8, 9, 14, 255);
            MainCamera.cullingMask = ~(1 << ScanLayer);
            MainCamera.allowHDR = false;
            MainCamera.allowMSAA = false;
            MainCamera.nearClipPlane = 0.01f;
            MainCamera.farClipPlane = 50f;
            MainCamera.depth = 0;
            var cd = MainCamera.GetUniversalAdditionalCameraData();
            cd.renderPostProcessing = false;
            cd.antialiasing = AntialiasingMode.None;
            cd.renderShadows = false;

            var boardGo = new GameObject("Board");
            boardGo.transform.SetParent(transform, false);
            Board = boardGo.AddComponent<BoardView>();
            Board.Init(mat);
            foreach (var bt in boardGo.GetComponentsInChildren<Transform>(true)) bt.gameObject.layer = BoardLayer; // cinematic cameras skip it

            var canvasGo = new GameObject("ScreenCanvas", typeof(RectTransform));
            canvasGo.transform.SetParent(transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = MainCamera;
            canvas.planeDistance = 1f;
            canvas.pixelPerfect = false;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            CabinetScreen.Track(scaler);
            var root = (RectTransform)canvasGo.transform;
            var paneHost = UiKit.Rect(root, "PaneHost", Geo.PaneX, 0, Geo.PaneW, Geo.ScreenH);
            Pane = paneHost.gameObject.AddComponent<DataPane>();
            Pane.Build(paneHost);

            // F1 status overlay (legacy Text with the built-in font: works even if TMP fonts fail)
            var st = UiKit.Rect(root, "StatusOverlay", 2200, 1700, 1600, 440);
            var bg = st.gameObject.AddComponent<Image>(); bg.color = new Color32(0, 0, 0, 220); bg.raycastTarget = false;
            var tr = UiKit.Rect(st, "Text", 20, 10, 1560, 420);
            _statusText = tr.gameObject.AddComponent<UnityEngine.UI.Text>();
            _statusText.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            _statusText.fontSize = 28; _statusText.color = Color.white; _statusText.raycastTarget = false;
            st.gameObject.SetActive(false);
            _statusOverlay = Args.ShowStatus;

            var scanGo = new GameObject("Scan");
            scanGo.transform.SetParent(transform, false);
            ScanScreen = scanGo.AddComponent<ScanScreen>();
            ScanScreen.Build(ScanLayer);

            Pane.SetStage(null, 0);
            Pane.SetTemple(0, 0, "");
        }

        // ------------------------------------------------------------------ frame loop
        void Update()
        {
            float now = Time.unscaledTime;
            Client.Tick(now);
            HandleKeys();
            Metrics.Frame(Time.unscaledDeltaTime, now);

            switch (Mode)
            {
                case Mode.Scan:
                    if (now - _scanStarted > 20f) // safety timeout (vision-interface §5)
                    {
                        Debug.LogWarning("[tensei] scan screen safety timeout");
                        ExitScan();
                        Pane.Log("スキャンが時間内に終わりませんでした", Pal.Red);
                    }
                    break;
                case Mode.Wave:
                case Mode.Replay:
                    UpdateWave(now);
                    break;
                case Mode.Result:
                    if (now >= _resultUntil) { Pane.HidePanel(); if (_pendingBoardMap != null) ApplyBoardMap(_pendingBoardMap); else EnterIdle(); }
                    break;
                case Mode.Preview:
                    if (now >= _previewUntil) EnterIdle();
                    break;
            }
            if (_highlight && _player.Sim != null && !_player.Finished)
            {
                _player.Advance(Time.deltaTime);
                Board.Alpha = _player.Alpha;
                Pane.UpdateUnits(_player.Cur);
                UpdateTemplePanel(_player.Cur);
            }
            if (now - _lastClockUpdate >= 0.25f) { _lastClockUpdate = now; UpdateClock(); }
            if (Mode != Mode.Scan) Board.Paint(now);
            UpdateStatusOverlay();
            _autotest?.Update();
        }

        void HandleKeys()
        {
            var kb = Keyboard.current;
            if (kb == null) return;
            if (kb.f1Key.wasPressedThisFrame) _statusOverlay = !_statusOverlay;
            if (kb.f5Key.wasPressedThisFrame) { Pane.Log("再接続します", Pal.TextDim); Client.ForceReconnect(); }
            if (kb.f9Key.wasPressedThisFrame && _lastBundle != null && Mode != Mode.Scan) StartReplay(_lastBundleJson, _lastBundle, 0, false);
            if (kb.qKey.wasPressedThisFrame && kb.ctrlKey.isPressed && kb.shiftKey.isPressed) Quit(0);
        }

        public void Quit(int code)
        {
            Client?.Shutdown();
            Metrics?.Flush();
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit(code);
#endif
        }

        void UpdateStatusOverlay()
        {
            var go = _statusText.transform.parent.gameObject;
            if (go.activeSelf != _statusOverlay) go.SetActive(_statusOverlay);
            if (!_statusOverlay || Time.frameCount % 15 != 0) return;
            _statusText.text =
                $"mode {Mode}  link {Client.State} online {Client.Online}  reconnects {Client.Reconnects}\n" +
                $"server {Args.Server}  err {Client.LastError}\n" +
                $"sim {(SimFactory.UsesCore ? "core" : "stub")}  library {SimFactory.LibraryHash}  core {SimFactory.CoreCommit}\n" +
                $"wave {_waveId} tick {(_player.Sim != null ? _player.Sim.Tick : 0)} fallback {_waveFallback} hash_ok {_waveHashOk}  waves played {WavesPlayed}\n" +
                Metrics.Summary();
        }

        void UpdateClock()
        {
            var now = DateTimeOffset.Now;
            string clock = now.ToString("M月d日(ddd) HH:mm", CultureInfo.GetCultureInfo("ja-JP"));
            string label = "", value = "";
            if (Mode == Mode.Wave && _player.Sim != null)
            {
                label = _waveFallback ? "ウェーブ（再生）" : "ウェーブ";
                int s = _player.Sim.Tick / Geo.TicksPerSecond;
                value = $"{s / 60:00}:{s % 60:00}";
            }
            else IdleCountdown(_paused, _retryAt, _nextWaveAt, now, out label, out value);
            Pane.SetClock(clock, label, value);
        }

        /// <summary>Countdown under the clock outside a wave. A paused daily schedule shows 「一時停止中」, never a next-wave
        /// time (REQ-0017; the server also sends no next_wave_at while paused).</summary>
        public static void IdleCountdown(bool paused, DateTimeOffset? retryAt, DateTimeOffset? nextWaveAt, DateTimeOffset now,
            out string label, out string value)
        {
            label = ""; value = "";
            if (paused)
            {
                label = "毎日のウェーブ";
                value = "一時停止中";
            }
            else if (retryAt.HasValue && retryAt.Value > now)
            {
                label = "再スキャンまで";
                var d = retryAt.Value - now;
                value = $"{(int)d.TotalMinutes:00}:{d.Seconds:00}";
            }
            else if (nextWaveAt.HasValue && nextWaveAt.Value > now)
            {
                label = "次のウェーブまで";
                var d = nextWaveAt.Value - now;
                value = $"{(int)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}";
            }
        }

        // ------------------------------------------------------------------ modes
        void SetMode(Mode m)
        {
            Mode = m;
            Board.Dim = m == Mode.Offline || m == Mode.Vote;
            Board.ShowRanges = m == Mode.Preview;
            Pane.SetModeLabel(ModeLabel(m));
            RefreshBanner();
        }

        static string ModeLabel(Mode m)
        {
            switch (m)
            {
                case Mode.Offline: return "オフライン";
                case Mode.Preview: return "配置の確認";
                case Mode.Scan: return "スキャン中";
                case Mode.Wave: return "ウェーブ中";
                case Mode.Replay: return "リプレイ";
                case Mode.Result: return "結果";
                case Mode.Vote: return "投票";
                default: return "配置タイム";
            }
        }

        void RefreshBanner()
        {
            if (Mode == Mode.Offline) Pane.SetBanner("サーバーに接続できません\n自動で再接続します", new Color32(150, 40, 40, 255));
            else if (!string.IsNullOrEmpty(ErrorBanner)) Pane.SetBanner(ErrorBanner, Pal.Red);
            else Pane.SetBanner(null, default);
        }

        void EnterOffline()
        {
            if (Mode == Mode.Wave && !_player.Finished) return; // keep playing; wave_played is queued in the outbox
            SetMode(Mode.Offline);
        }

        void EnterIdle()
        {
            Pane.HidePanel();
            SetMode(Mode.Idle);
            ShowIdleUnits(false);
        }

        void OnOnline(bool online)
        {
            if (!online)
            {
                Pane.Log("サーバーとの接続が切れました", Pal.Red);
                if (Mode != Mode.Wave && Mode != Mode.Replay) EnterOffline();
                else RefreshBanner();
            }
            else
            {
                if (Mode == Mode.Offline) EnterIdle();
                Pane.Log("サーバーに接続しました", Pal.TextDim);
            }
        }

        // ------------------------------------------------------------------ messages
        void OnMessage(Envelope env)
        {
            var d = env.Data;
            try
            {
                switch (env.Type)
                {
                    case "hello_ack":
                        ScanScreen.SetFidWhite((int?)d["fid_white"] ?? ScanScreen.DefaultFidWhite);
                        break;
                    case "roster": ApplyRoster(d); break;
                    case "board_map":
                        if (Mode == Mode.Result || Mode == Mode.Scan || ((Mode == Mode.Wave || Mode == Mode.Replay) && !_player.Finished)) _pendingBoardMap = d;
                        else ApplyBoardMap(d);
                        break;
                    case "scan_begin": BeginScan(d); break;
                    case "scan_end": EndScan(d); break;
                    case "preview_show": ShowPreview(d); break;
                    case "wave_play":
                        // the same wave re-sent after a reconnect while we are still on it: keep going
                        if (((int?)d["wave_id"] ?? -1) == _waveId && Mode == Mode.Wave && !_wavePlayedSent) break;
                        if (_waveRoutine != null) StopCoroutine(_waveRoutine);
                        _waveRoutine = StartCoroutine(PlayWave(d));
                        break;
                    case "result_show": ShowResult(d); break;
                    case "announce": Announce(d); break;
                    case "vote_show": SetMode(Mode.Vote); Pane.ShowVote(d); break;
                    case "vote_hide": Pane.HidePanel(); EnterIdle(); break;
                    case "error_show":
                        ErrorBanner = (string)d["message_ja"] ?? (string)d["code"];
                        Pane.Log(ErrorBanner, Pal.Red);
                        RefreshBanner();
                        break;
                    case "error_clear": ErrorBanner = null; RefreshBanner(); break;
                    case "opening_play":
                    case "ending_play":
                        StartCoroutine(RunCinematic(env.Type, d));
                        break;
                    case "replay_play": StartCoroutine(FetchAndReplay(d)); break;
                    default:
                        if (env.Type.StartsWith("autotest_")) _autotest?.OnMessage(env);
                        break;
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[tensei] handling {env.Type}: {e}");
                Client.Send("log", new JObject { ["level"] = "error", ["message"] = $"{env.Type}: {e.Message}" });
            }
        }

        void ApplyRoster(JObject d)
        {
            Units.Clear();
            var arr = (JArray)d["units"] ?? new JArray();
            foreach (JObject u in arr)
            {
                var ui = new UnitInfo
                {
                    Id = (string)u["id"], DisplayName = (string)u["display_name"] ?? (string)u["id"],
                    UnitName = (string)u["unit_name"] ?? "", SkillName = (string)u["skill_name"] ?? "",
                    MarkerId = (int?)u["marker_id"] ?? -1, Preview = u["preview"] as JObject,
                    FaceUrl = (string)u["face_url"], AvatarUrl = (string)u["avatar_url"],
                };
                if (u["equipped"] is JArray eq)
                    foreach (JObject it in eq) ui.Equipped.Add(((string)it["id"], (string)it["name"], (string)it["author"]));
                Units.Add(ui);
            }
            // slot = index in ascending student id (30-content-format §7.3)
            Units.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            for (int k = 0; k < Units.Count; k++) Units[k].Slot = k;
            Board.UnitInfos = Units;
            Pane.SetRoster(Units);
            foreach (var u in Units) if (!string.IsNullOrEmpty(u.FaceUrl)) StartCoroutine(LoadFace(u));
        }

        IEnumerator LoadFace(UnitInfo u)
        {
            byte[] data = null;
            yield return Content.Get(u.FaceUrl, (b, e) => data = b);
            if (data == null) yield break;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!tex.LoadImage(data) || !Units.Contains(u) || !Pane.SetFace(u.Slot, tex)) Destroy(tex);
        }

        public string DisplayName(string id)
        {
            foreach (var u in Units) if (u.Id == id) return u.DisplayName;
            return id;
        }

        void ApplyBoardMap(JObject d)
        {
            _pendingBoardMap = null;
            var stage = (JObject)d["stage"];
            if (stage != null)
            {
                NextMap = MapInfo.FromStageJson(stage);
                Board.SetMap(NextMap);
            }
            _attempt = (int?)d["attempt"] ?? 1;
            Pane.SetStage(NextMap, _attempt);
            _nextWaveAt = TryDate((string)d["next_wave_at"]);
            _paused = (string)d["game_state"] == "paused";
            if ((string)d["game_state"] == "cleared") Pane.Log("ゲームクリア！", Pal.Gold);
            if (Mode != Mode.Wave && Mode != Mode.Replay && Mode != Mode.Scan && Mode != Mode.Vote) EnterIdle();
        }

        static DateTimeOffset? TryDate(string s) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var v) ? v : (DateTimeOffset?)null;

        /// <summary>Idle/preview board: unit rings at the last known (or previewed) positions, full HP, cooldown ready.</summary>
        void ShowIdleUnits(bool keep)
        {
            if (!keep)
            {
                if (_player.Sim != null) _idleFrame.CopyFrom(_player.Cur);
                else _idleFrame.UnitCount = 0;
                for (int k = 0; k < _idleFrame.UnitCount; k++)
                {
                    ref var u = ref _idleFrame.Units[k];
                    u.Hp = u.MaxHp; u.Down = false; u.Cd = 0; u.Status = StatusMask.None; u.Shield = 0; u.SkillStopped = false;
                }
                _idleFrame.EnemyCount = 0;
                _idleFrame.TempleHp = _idleFrame.TempleMax = 0;
            }
            Board.Cur = _idleFrame; Board.Prev = null; Board.Alpha = 1f;
            Board.HasFrame = _idleFrame.UnitCount > 0;
            Pane.SetTemple(0, 0, "");
            Pane.SetBoss(null, 0, 0);
        }

        void ShowPreview(JObject d)
        {
            var pl = (JArray)d["placements"] ?? new JArray();
            _idleFrame.UnitCount = 0; _idleFrame.EnemyCount = 0; _idleFrame.TempleHp = 0; _idleFrame.TempleMax = 0;
            var misplaced = new List<string>();
            foreach (JObject p in pl)
            {
                string id = (string)p["unit"];
                int slot = Units.FindIndex(u => u.Id == id);
                if (slot < 0 || _idleFrame.UnitCount >= BoardFrame.MaxUnits) continue;
                bool mis = (bool?)p["misplaced"] ?? false;
                _idleFrame.Units[_idleFrame.UnitCount++] = new UnitState
                {
                    Slot = slot, X = (long?)p["snapped_x"] ?? (long)p["x"], Y = (long?)p["snapped_y"] ?? (long)p["y"],
                    ScanX = (long)p["x"], ScanY = (long)p["y"], Facing = (int?)p["facing"] ?? 0,
                    Hp = 1, MaxHp = 1, Cd = 0, CdTotal = 1, Misplaced = mis, Range = (int?)p["range"] ?? 0,
                };
                if (mis) misplaced.Add(DisplayName(id));
            }
            SetMode(Mode.Preview);
            ShowIdleUnits(true);
            _previewUntil = Time.unscaledTime + ((float?)d["duration_s"] ?? 60f);
            Pane.Log(misplaced.Count == 0 ? "配置の確認：全員の駒を確認しました" : "置けない場所の駒：" + string.Join("、", misplaced), misplaced.Count == 0 ? Pal.Green : Pal.Red);
        }

        void Announce(JObject d)
        {
            string title = (string)d["title_ja"] ?? "", body = (string)d["body_ja"] ?? "";
            Pane.Log(string.IsNullOrEmpty(title) ? body : $"{title}：{body}", Pal.Gold);
        }

        // ------------------------------------------------------------------ scan
        void BeginScan(JObject d)
        {
            if (Mode == Mode.Scan) return;
            _beforeScan = Mode == Mode.Offline ? Mode.Idle : Mode;
            _scanId = (string)d["scan_id"];
            _scanStarted = Time.unscaledTime;
            SetMode(Mode.Scan);
            MainCamera.enabled = false;
            ScanScreen.Show(true);
            StartCoroutine(SendDisplayReady(_scanId));
        }

        IEnumerator SendDisplayReady(string scanId)
        {
            // wait until the scan camera has actually rendered a frame (batch-mode editors never render: give up after
            // a few frames there), then one more frame so that it has been presented (50-unity-client §4)
            int start = ScanScreen.RenderCount, frames = 0;
            while (ScanScreen.RenderCount == start && Mode == Mode.Scan && _scanId == scanId)
            {
                if (Application.isBatchMode && ++frames > 3) break;
                yield return null;
            }
            yield return null;
            yield return null;
            if (Mode != Mode.Scan || _scanId != scanId) yield break;
            LastScanReadyFrame = Time.frameCount;
            Client.Send("display_ready", new JObject { ["scan_id"] = scanId });
        }

        void ExitScan()
        {
            ScanScreen.Hide();
            MainCamera.enabled = true;
            var back = _beforeScan;
            if (back == Mode.Scan || back == Mode.Offline) back = Mode.Idle;
            if (back == Mode.Idle || back == Mode.Preview) { SetMode(Mode.Idle); ShowIdleUnits(false); }
            else SetMode(back);
            if (_pendingBoardMap != null && Mode == Mode.Idle) ApplyBoardMap(_pendingBoardMap);
        }

        void EndScan(JObject d)
        {
            if (Mode == Mode.Scan) ExitScan();
            bool ok = (bool?)d["ok"] ?? false;
            _retryAt = ok ? null : TryDate((string)d["retry_at"]);
            if (ok)
            {
                ErrorBanner = null;
                Pane.Log("スキャン完了：全員の駒を確認しました", Pal.Green);
            }
            else
            {
                string msg = (string)d["message_ja"];
                if (string.IsNullOrEmpty(msg)) msg = ScanErrorText(d);
                ErrorBanner = msg;
                Pane.Log(msg, Pal.Red);
                if (d["missing"] is JArray miss && miss.Count > 0)
                {
                    var names = new List<string>();
                    foreach (JObject m in miss) names.Add((string)m["display_name"] ?? ("#" + (int?)m["marker_id"]));
                    Pane.Log("足りない駒：" + string.Join("、", names), Pal.Red);
                }
                if (d["unexpected"] is JArray un && un.Count > 0)
                {
                    var ids = new List<string>();
                    foreach (var x in un) ids.Add(x is JObject o ? ((string)o["display_name"] ?? "#" + (int?)o["marker_id"]) : "#" + (int)x);
                    Pane.Log("余分な駒（取り除いてください）：" + string.Join("、", ids), Pal.Red);
                }
            }
            RefreshBanner();
        }

        static string ScanErrorText(JObject d)
        {
            switch ((string)d["error_code"])
            {
                case "MISSING_PIECES": return "駒が足りません";
                case "UNEXPECTED_PIECES": return "盤の上に余分な駒があります";
                case "DUPLICATE_ID": return "同じマーカーの駒が2つあります";
                case "PIECE_NOT_UPRIGHT": return "倒れている駒があります";
                case "BOARD_NOT_FOUND": return "カメラが盤を見つけられません";
                case "CAMERA_UNAVAILABLE":
                case "VISION_DOWN": return "カメラに接続できません";
                case "NOT_CALIBRATED": return "カメラの調整が済んでいません";
                case "DISPLAY_TIMEOUT": return "スキャン画面の表示が間に合いませんでした";
                default: return "スキャンに失敗しました";
            }
        }

        // ------------------------------------------------------------------ wave
        IEnumerator PlayWave(JObject d)
        {
            int waveId = (int?)d["wave_id"] ?? -1;
            _waveId = waveId;
            _player.Dispose();          // the previous wave must not be reported as this one
            Board.HasFrame = false;
            _waveFallback = false; _waveHashOk = true; _firstMismatch = -1; _waveStarted = false; _wavePlayedSent = false;
            _expectedFinal = (string)d["final_hash"];
            _expectedText = (string)d["text_digest"];
            _waveTextOk = true;
            _expectedCheckpoints = null;
            float speed = (float?)d["speed"] ?? 1f;
            int resumeTick = (int?)d["resume_tick"] ?? 0;
            ErrorBanner = null;
            SetMode(Mode.Wave);
            Pane.ClearLog();
            Pane.ShowPanel("ウェーブ", Pal.Gold, "準備中…", "", Pal.Gold);

            string bundleJson = null; string err = null;
            yield return Content.Get((string)d["bundle_url"], (b, e) => { if (b != null) bundleJson = Bytes.Text(b); err = e; if (b != null && d["bundle_sha256"] != null && Bytes.Sha256Hex(b) != (string)d["bundle_sha256"]) err = "bundle_sha256 mismatch"; });
            if (d["checkpoints_url"] != null)
                yield return Content.Get((string)d["checkpoints_url"], (b, e) =>
                {
                    if (b == null) return;
                    try { _expectedCheckpoints = Json.ParseArray(Bytes.Text(b)).ToObject<List<string>>(); } catch { }
                });

            JObject bundle = null;
            bool verifyOk = false;
            if (bundleJson != null && err == null)
            {
                try { bundle = Json.Parse(bundleJson); } catch (Exception e) { err = "bundle parse: " + e.Message; }
            }
            if (bundle != null && (string)bundle["library_hash"] != SimFactory.LibraryHash)
            {
                err = $"library_hash {(string)bundle["library_hash"]} != {SimFactory.LibraryHash}";
                _waveHashOk = false;
            }
            else if (bundle != null)
            {
                // verify first, headless on a worker thread (< 1 s)
                SimFactory.Verdict v = null; Exception ve = null;
                var task = Task.Run(() => { try { v = SimFactory.RunToEnd(bundleJson, bundle); } catch (Exception e) { ve = e; } });
                while (!task.IsCompleted) yield return null;
                if (ve != null) err = "verify: " + ve.Message;
                else
                {
                    verifyOk = v.FinalHash == _expectedFinal;
                    // REQ-0031: the student-visible log/error texts must agree too — a different text (number formatting,
                    // runtime) would otherwise be shown silently; on a mismatch the server's frames (with its texts) play
                    _waveTextOk = string.IsNullOrEmpty(_expectedText) || v.TextDigest == _expectedText;
                    if (!verifyOk)
                    {
                        _firstMismatch = FirstMismatch(v.Checkpoints, _expectedCheckpoints);
                        err = $"hash mismatch local {v.FinalHash} server {_expectedFinal}";
                    }
                    else if (!_waveTextOk) err = $"text digest mismatch local {v.TextDigest} server {_expectedText}";
                    verifyOk = verifyOk && _waveTextOk;
                    _waveHashOk = verifyOk;
                }
            }
            IWaveSim sim = null;
            if (verifyOk)
            {
                sim = SimFactory.Create(bundleJson, bundle);
                _lastBundleJson = bundleJson; _lastBundle = bundle;
            }
            else
            {
                Debug.LogWarning("[tensei] wave " + waveId + " fallback: " + err);
                Client.Send("log", new JObject { ["level"] = "warn", ["message"] = $"wave {waveId} fallback frames: {err}" });
                _waveFallback = true;
                string framesUrl = (string)d["frames_url"] ?? $"/api/cabinet/waves/{waveId}/frames";
                string framesJson = null;
                yield return Content.Get(framesUrl, (b, e) => { if (b != null) framesJson = Bytes.Text(b); else err += "; frames: " + e; });
                if (framesJson != null)
                {
                    try { sim = new FramesWaveSim(Json.Parse(framesJson), bundle); }
                    catch (Exception e) { err += "; frames parse: " + e.Message; }
                }
            }
            if (sim == null)
            {
                // nothing to show: the server publishes anyway (fallback_used); report and wait for result_show
                Pane.HidePanel();
                Pane.Log("ウェーブを表示できませんでした（結果はサーバーで確定します）", Pal.Red);
                Client.SendReliable("wave_played", new JObject
                {
                    ["wave_id"] = waveId, ["final_hash"] = null, ["hash_ok"] = false, ["text_ok"] = _waveTextOk, ["first_mismatch"] = _firstMismatch >= 0 ? (JToken)_firstMismatch : null,
                    ["fallback_used"] = true, ["error"] = err,
                });
                _wavePlayedSent = true;
                yield break;
            }

            BeginPlayback(sim, speed, resumeTick);
            if (resumeTick > 0) Pane.Log("ウェーブの途中から再開します", Pal.TextDim);
        }

        static int FirstMismatch(List<string> local, List<string> server)
        {
            if (server == null) return -1;
            int n = Math.Min(local.Count, server.Count);
            for (int k = 0; k < n; k++) if (local[k] != server[k]) return k + 1;
            return local.Count != server.Count ? n + 1 : -1;
        }

        void BeginPlayback(IWaveSim sim, float speed, int fromTick)
        {
            Board.ClearFx();
            Pane.ResetCards();
            _player.Start(sim, speed);
            if (fromTick > 0) _player.FastForward(fromTick);
            Board.Cur = _player.Cur; Board.Prev = _player.Prev; Board.HasFrame = true;
            _waveBannerUntil = Time.unscaledTime + (fromTick > 0 ? 0.5f : 3f / Mathf.Max(1f, speed));
            Pane.ShowPanel("ウェーブ開始", Pal.Gold, "", "", Pal.Gold);
            UpdateTemplePanel(_player.Cur);
        }

        void UpdateWave(float now)
        {
            if (_player.Sim == null) return;
            if (!_waveStarted)
            {
                float left = _waveBannerUntil - now;
                if (left > 0) { Pane.SetModeLabel($"開始まで {Mathf.CeilToInt(left)}"); Board.Alpha = 1f; return; }
                _waveStarted = true;
                Pane.HidePanel();
                Pane.SetModeLabel(ModeLabel(Mode));
                Metrics.WaveStart();
            }
            _player.Advance(Time.unscaledDeltaTime);
            Board.Alpha = _player.Alpha;
            Pane.UpdateUnits(_player.Cur);
            UpdateTemplePanel(_player.Cur);
            if (_player.Finished && !_wavePlayedSent)
            {
                _wavePlayedSent = true;
                WavesPlayed++;
                Metrics.WaveEnd(WavesPlayed);
                if (Mode == Mode.Replay)
                {
                    Client.SendReliable("replay_done", new JObject());
                    return;
                }
                string fin = _player.Sim.HasHashes ? _player.LastCheckpoint : null;
                if (!_waveFallback && fin != _expectedFinal) { _waveHashOk = false; }
                LastWavePlayed = new JObject
                {
                    ["wave_id"] = _waveId, ["final_hash"] = fin, ["hash_ok"] = _waveHashOk, ["text_ok"] = _waveTextOk,
                    ["first_mismatch"] = _firstMismatch >= 0 ? (JToken)_firstMismatch : null, ["fallback_used"] = _waveFallback,
                };
                Client.SendReliable("wave_played", LastWavePlayed);
                if (_pendingBoardMap != null && Mode == Mode.Wave) { /* applied after result */ }
            }
        }

        void UpdateTemplePanel(BoardFrame f)
        {
            int alive = f.EnemyCount, left = alive + f.EnemiesPending;
            Pane.SetTemple(f.TempleHp, f.TempleMax, $"残りの敵 {left}　倒した敵 {f.Killed}　侵入 {f.Leaked}");
            string boss = null; int bhp = 0, bmax = 0;
            for (int k = 0; k < f.EnemyCount; k++)
            {
                var e = f.Enemies[k];
                var kind = f.Kinds != null && e.Kind < f.Kinds.Count ? f.Kinds[e.Kind] : null;
                if (kind == null || !kind.Boss) continue;
                boss = kind.Ja; bhp = e.Hp; bmax = e.MaxHp; break;
            }
            Pane.SetBoss(boss, bhp, bmax);
        }

        void OnCheckpoint(int index, string hash)
        {
            if (Mode != Mode.Wave) return;
            if (_expectedCheckpoints != null && index - 1 < _expectedCheckpoints.Count && _expectedCheckpoints[index - 1] != hash && _waveHashOk)
            {
                _waveHashOk = false; _firstMismatch = index;
            }
            Client.Send("wave_progress", new JObject { ["wave_id"] = _waveId, ["checkpoint"] = index, ["hash"] = hash });
        }

        void OnSimEvent(CabinetEvent ev)
        {
            float now = Time.unscaledTime;
            Board.OnEvent(ev, now);
            string Name(int slot) => slot >= 0 && slot < Units.Count ? Units[slot].DisplayName : "？";
            switch (ev.Kind)
            {
                case EvKind.LuaLog: Pane.Log($"{Name(ev.UnitSlot)}：{ev.Text}", Pal.Text); break;
                case EvKind.LuaError: Pane.Log($"{Name(ev.UnitSlot)}のスキルが止まった", new Color32(255, 196, 40, 255)); break;
                case EvKind.Down: Pane.Log($"{Name(ev.UnitSlot)}が倒れた", Pal.TextDim); break;
                case EvKind.Revive: Pane.Log($"{Name(ev.UnitSlot)}が復活した", Pal.Green); break;
                case EvKind.SkillCast:
                    {
                        string skill = ev.UnitSlot >= 0 && ev.UnitSlot < Units.Count ? Units[ev.UnitSlot].SkillName : "";
                        if (!string.IsNullOrEmpty(skill)) Pane.Log($"{Name(ev.UnitSlot)}「{skill}」", BoardView.UnitColour(Math.Max(0, ev.UnitSlot)));
                        break;
                    }
                case EvKind.Kill: if (ev.Text == "boss") Pane.Log("ボスを倒した！", Pal.Gold); break;
                case EvKind.Leak: Pane.Log($"敵が神殿に侵入した（-{ev.Amount}）", Pal.Red); break;
            }
        }

        void ShowResult(JObject d)
        {
            if ((Mode == Mode.Wave) && !_player.Finished && _player.Sim != null)
            {
                // the server published while we were still playing (e.g. we were offline): jump to the end
                _player.FastForward(int.MaxValue);
                Board.Cur = _player.Cur; Board.Prev = _player.Prev;
            }
            SetMode(Mode.Result);
            Pane.ShowResult(d, DisplayName);
            _resultUntil = Time.unscaledTime + 10f;
            if ((bool?)d["cleared"] == true) Pane.Log("全ステージ制覇！", Pal.Gold);
        }

        // ------------------------------------------------------------------ replay / cinematics
        IEnumerator FetchAndReplay(JObject d)
        {
            string json = null;
            yield return Content.Get((string)d["bundle_url"], (b, e) => { if (b != null) json = Bytes.Text(b); });
            if (json == null) { Client.SendReliable("replay_done", new JObject { ["error"] = "bundle" }); yield break; }
            var bundle = Json.Parse(json);
            StartReplay(json, bundle, (int?)d["from_tick"] ?? 0, true);
        }

        void StartReplay(string json, JObject bundle, int fromTick, bool fromServer)
        {
            if ((string)bundle["library_hash"] != SimFactory.LibraryHash) { Pane.Log("このウェーブはリプレイできません", Pal.Red); if (fromServer) Client.SendReliable("replay_done", new JObject { ["error"] = "library_hash" }); return; }
            SetMode(Mode.Replay);
            _wavePlayedSent = false; _waveStarted = false; _waveFallback = false;
            BeginPlayback(SimFactory.Create(json, bundle), 1f, fromTick);
        }

        bool _highlight;

        /// <summary>Ending: replay the MVP wave on the board from a tick, no protocol messages (50-unity-client §7).</summary>
        public void PlayHighlight(string bundleJson, int fromTick)
        {
            try
            {
                var b = Json.Parse(bundleJson);
                _highlight = true; _wavePlayedSent = true; _waveStarted = true;
                BeginPlayback(SimFactory.Create(bundleJson, b), 1f, fromTick);
                Pane.HidePanel();
            }
            catch (Exception e) { Debug.LogWarning("[tensei] highlight: " + e.Message); _highlight = false; }
        }

        public void StopHighlight() { _highlight = false; }

        IEnumerator RunCinematic(string type, JObject d)
        {
            var prev = Mode;
            SetMode(type == "opening_play" ? Mode.Opening : Mode.Ending);
            if (CinematicHook != null) yield return CinematicHook(type, d);
            else
            {
                Pane.Log(type == "opening_play" ? "オープニング" : "エンディング", Pal.Gold);
                yield return new WaitForSecondsRealtime(1f);
            }
            Client.SendReliable(type == "opening_play" ? "opening_done" : "ending_done", new JObject());
            EnterIdle();
        }

        void OnDestroy()
        {
            Client?.Shutdown();
            _player.Dispose();
            Metrics?.Flush();
            if (Instance == this) Instance = null;
        }
    }
}
