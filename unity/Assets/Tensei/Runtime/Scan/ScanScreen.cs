using TMPro;
using Tensei.Cabinet.Pane;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace Tensei.Cabinet.Scan
{
    /// <summary>
    /// The scan screen (vision-interface §2.1, 50-unity-client §4): the whole window SCAN_BG (16,16,16) with the
    /// reference board image (8 AprilTag fiducials) blitted 1:1 into x 0–2159. Its own camera: no post-processing,
    /// no AA, no dithering; point-filtered, unmipped, uncompressed sRGB textures, so the presented pixels equal the
    /// reference PNG byte for byte. Optional 「スキャン中」 only inside the pane at x ≥ 2400, colour ≤ (64,64,64).
    /// </summary>
    public sealed class ScanScreen : MonoBehaviour
    {
        public const int ScanBg = 16, DefaultFidWhite = 128;
        public Camera Camera { get; private set; }
        public Texture2D BoardTexture { get; private set; }
        Texture2D _reference, _bg;
        RawImage _board, _bgImg;
        TextMeshProUGUI _status;
        int _fidWhite = DefaultFidWhite;
        public bool Visible => Camera != null && Camera.enabled;
        /// <summary>Number of frames the scan camera has rendered (RenderPipelineManager callback).</summary>
        public int RenderCount { get; private set; }

        void OnEnable() => UnityEngine.Rendering.RenderPipelineManager.endCameraRendering += OnEndCamera;
        void OnDisable() => UnityEngine.Rendering.RenderPipelineManager.endCameraRendering -= OnEndCamera;
        void OnEndCamera(UnityEngine.Rendering.ScriptableRenderContext ctx, Camera cam) { if (cam == Camera && cam.targetTexture == null) RenderCount++; }

        public void Build(int layer)
        {
            _reference = Resources.Load<Texture2D>("Scan/scan_board_2160");
            if (_reference == null) Debug.LogError("[tensei] scan reference image missing (Resources/Scan/scan_board_2160)");
            BoardTexture = _reference;

            var camGo = new GameObject("ScanCamera");
            camGo.transform.SetParent(transform, false);
            camGo.transform.position = new Vector3(0, 0, -10);
            Camera = camGo.AddComponent<Camera>();
            Camera.orthographic = true;
            Camera.orthographicSize = 1;
            Camera.clearFlags = CameraClearFlags.SolidColor;
            Camera.backgroundColor = new Color32(ScanBg, ScanBg, ScanBg, 255);
            Camera.cullingMask = 1 << layer;
            Camera.depth = 100;
            Camera.allowHDR = false;
            Camera.allowMSAA = false;
            Camera.nearClipPlane = 0.01f;
            Camera.farClipPlane = 50f;
            var data = Camera.GetUniversalAdditionalCameraData();
            data.renderPostProcessing = false;
            data.antialiasing = AntialiasingMode.None;
            data.dithering = false;
            data.renderShadows = false;
            data.stopNaN = false;
            Camera.enabled = false;

            var canvasGo = new GameObject("ScanCanvas", typeof(RectTransform));
            canvasGo.layer = layer;
            canvasGo.transform.SetParent(transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = Camera;
            canvas.planeDistance = 1;
            canvas.pixelPerfect = true;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 1;
            CabinetScreen.Track(scaler);

            _bg = new Texture2D(1, 1, TextureFormat.RGBA32, false, false) { filterMode = FilterMode.Point, name = "ScanBg" };
            _bg.SetPixel(0, 0, new Color32(ScanBg, ScanBg, ScanBg, 255));
            _bg.Apply(false, true);

            var root = (RectTransform)canvasGo.transform;
            _bgImg = Raw(root, "Background", 0, 0, 3840, 2160, _bg, layer);
            _board = Raw(root, "Board", 0, 0, 2160, 2160, _reference, layer);
            _status = UiKit.Text(root, "Status", 2400, 1000, 1200, 160, 96, new Color32(48, 48, 48, 255), UiKit.Bold, TextAlignmentOptions.Center);
            _status.gameObject.layer = layer;
            _status.text = "スキャン中";
            canvasGo.SetActive(false);
        }

        static RawImage Raw(RectTransform parent, string name, float x, float y, float w, float h, Texture tex, int layer)
        {
            var rt = UiKit.Rect(parent, name, x, y, w, h);
            rt.gameObject.layer = layer;
            var img = rt.gameObject.AddComponent<RawImage>();
            img.texture = tex;
            img.raycastTarget = false;
            img.color = Color.white;
            return img;
        }

        /// <summary>fid_white from hello_ack: recolour the light fiducial cells if it differs from 128.</summary>
        public void SetFidWhite(int fidWhite)
        {
            fidWhite = Mathf.Clamp(fidWhite, 0, 255);
            if (fidWhite == _fidWhite || _reference == null) return;
            _fidWhite = fidWhite;
            if (fidWhite == DefaultFidWhite) { BoardTexture = _reference; _board.texture = _reference; return; }
            var src = _reference.GetPixels32();
            var dst = new Color32[src.Length];
            var w = new Color32((byte)fidWhite, (byte)fidWhite, (byte)fidWhite, 255);
            for (int i = 0; i < src.Length; i++)
                dst[i] = src[i].r == DefaultFidWhite && src[i].g == DefaultFidWhite && src[i].b == DefaultFidWhite ? w : src[i];
            var t = new Texture2D(_reference.width, _reference.height, TextureFormat.RGBA32, false, false) { filterMode = FilterMode.Point, name = "ScanBoardTinted" };
            t.SetPixels32(dst);
            t.Apply(false, false);
            if (BoardTexture != _reference) Destroy(BoardTexture);
            BoardTexture = t;
            _board.texture = t;
        }

        public void Show(bool showStatus)
        {
            Camera.enabled = true;
            _board.transform.parent.gameObject.SetActive(true);
            _status.gameObject.SetActive(showStatus);
        }

        public void Hide()
        {
            Camera.enabled = false;
            _board.transform.parent.gameObject.SetActive(false);
        }
    }

    /// <summary>Keeps every canvas at 1 canvas px = 1 window px at 3840×2160, or exactly ½ for --output-scale 0.5.</summary>
    public static class CabinetScreen
    {
        static readonly System.Collections.Generic.List<CanvasScaler> Scalers = new System.Collections.Generic.List<CanvasScaler>();
        public static float Scale = 1f;
        public static void Track(CanvasScaler s) { Scalers.Add(s); s.scaleFactor = Scale; }
        public static void SetScale(float scale)
        {
            Scale = scale;
            Scalers.RemoveAll(s => s == null);
            foreach (var s in Scalers) s.scaleFactor = scale;
        }
    }
}
