using System;
using System.Collections.Generic;
using TMPro;
using Tensei.Cabinet.Pane;
using Unity.Cinemachine;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Timeline;
using UnityEngine.UI;

namespace Tensei.Cinematics
{
    /// <summary>
    /// Shared stage for the opening and the ending: a cinematic camera with a CinemachineBrain and post-processing,
    /// key/ambient light (craft floor "scene-lighting": warm key, cool fill, nothing pure black), captions, fade, audio,
    /// and a PlayableDirector whose TimelineAsset is assembled at runtime.
    /// </summary>
    public class Stage : MonoBehaviour
    {
        public Camera Cam { get; private set; }
        public CinemachineBrain Brain { get; private set; }
        public PlayableDirector Director { get; private set; }
        public TimelineAsset Timeline { get; private set; }
        public AudioSource Voice { get; private set; }
        protected TextMeshProUGUI CaptionTitle, CaptionSub;
        protected Image Fade, CaptionBg;
        protected RectTransform Overlay;
        readonly List<CinemachineCamera> _cams = new List<CinemachineCamera>();
        CinemachineTrack _camTrack;
        Volume _volume;

        protected void BuildStage(string name)
        {
            var camGo = new GameObject(name + "Camera");
            camGo.transform.SetParent(transform, false);
            Cam = camGo.AddComponent<Camera>();
            Cam.depth = 50;
            Cam.clearFlags = CameraClearFlags.SolidColor;
            Cam.backgroundColor = CinePalette.Shadow;
            Cam.fieldOfView = 35; Cam.nearClipPlane = 0.05f; Cam.farClipPlane = 200f;
            Cam.cullingMask = ~((1 << Tensei.Cabinet.App.CabinetApp.ScanLayer) | (1 << Tensei.Cabinet.App.CabinetApp.BoardLayer));
            var data = Cam.GetUniversalAdditionalCameraData();
            data.renderPostProcessing = true;
            data.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            data.renderShadows = true;
            Brain = camGo.AddComponent<CinemachineBrain>();
            Brain.DefaultBlend = new CinemachineBlendDefinition(CinemachineBlendDefinition.Styles.EaseInOut, 0.9f);
            Voice = camGo.AddComponent<AudioSource>();
            Voice.playOnAwake = false; Voice.spatialBlend = 0;

            var prof = Resources.Load<VolumeProfile>("Cine/CineVolume");
            if (prof != null)
            {
                _volume = gameObject.AddComponent<Volume>();
                _volume.isGlobal = true; _volume.priority = 10; _volume.sharedProfile = prof;
            }

            var key = new GameObject("Key").AddComponent<Light>();
            key.transform.SetParent(transform, false);
            key.type = LightType.Directional; key.color = new Color(1f, 0.88f, 0.7f); key.intensity = 1.25f;
            key.shadows = LightShadows.Soft; key.shadowStrength = 0.6f;
            key.transform.rotation = Quaternion.Euler(52, -30, 0);
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = CinePalette.Hex("5A6A9C");
            RenderSettings.ambientEquatorColor = CinePalette.Hex("4A4060");
            RenderSettings.ambientGroundColor = CinePalette.Hex("2A2438");
            RenderSettings.fog = true; RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = CinePalette.Hex("1C2238"); RenderSettings.fogStartDistance = 18; RenderSettings.fogEndDistance = 60;

            // overlay: captions + fade (Screen Space Overlay → part of every presented frame and of captures)
            var cv = new GameObject(name + "Overlay", typeof(RectTransform)).AddComponent<Canvas>();
            cv.transform.SetParent(transform, false);
            cv.renderMode = RenderMode.ScreenSpaceOverlay; cv.sortingOrder = 100;
            var sc = cv.gameObject.AddComponent<CanvasScaler>();
            sc.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize; sc.referenceResolution = new Vector2(3840, 2160); sc.matchWidthOrHeight = 1;
            Overlay = (RectTransform)cv.transform;
            CaptionBg = UiKit.Img(Overlay, "CaptionBg", 0, 1720, 3840, 330, new Color32(8, 10, 20, 150));
            CaptionTitle = UiKit.Text(Overlay, "CaptionTitle", 0, 1750, 3840, 170, 130, Pal.Text, UiKit.Serif, TextAlignmentOptions.Center);
            CaptionTitle.fontStyle = FontStyles.Bold;
            CaptionTitle.outlineWidth = 0.12f; CaptionTitle.outlineColor = new Color32(20, 16, 30, 255);
            CaptionSub = UiKit.Text(Overlay, "CaptionSub", 0, 1920, 3840, 90, 60, Pal.Gold, UiKit.Bold, TextAlignmentOptions.Center);
            Caption(null, null);
            Fade = UiKit.Img(Overlay, "Fade", 0, 0, 3840, 2160, Color.black);
            SetFade(1f);

            Director = gameObject.AddComponent<PlayableDirector>();
            Director.playOnAwake = false;
            Director.timeUpdateMode = DirectorUpdateMode.GameTime;
            Director.extrapolationMode = DirectorWrapMode.None;
            Timeline = ScriptableObject.CreateInstance<TimelineAsset>();
            Timeline.name = name + "Timeline";
            _camTrack = Timeline.CreateTrack<CinemachineTrack>(null, "Cameras");
        }

        public void Caption(string title, string sub)
        {
            bool on = !string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(sub);
            CaptionBg.gameObject.SetActive(on);
            CaptionTitle.text = title ?? ""; CaptionSub.text = sub ?? "";
        }

        public void SetFade(float a)
        {
            Fade.color = new Color(0, 0, 0, Mathf.Clamp01(a));
            Fade.enabled = a > 0.001f;
        }

        /// <summary>A static virtual camera (moves are scripted by cues), placed and aimed at <paramref name="look"/>.</summary>
        protected CinemachineCamera VCam(string name, Vector3 pos, Vector3 look, float fov = 35f)
        {
            var go = new GameObject("VCam_" + name);
            go.transform.SetParent(transform, false);
            go.transform.position = pos;
            go.transform.rotation = Quaternion.LookRotation(look - pos);
            var c = go.AddComponent<CinemachineCamera>();
            var l = c.Lens; l.FieldOfView = fov; l.NearClipPlane = 0.05f; l.FarClipPlane = 200f; c.Lens = l;
            _cams.Add(c);
            return c;
        }

        protected void Shot(CinemachineCamera cam, double start, double duration)
        {
            var clip = _camTrack.CreateClip<CinemachineShot>();
            clip.start = start; clip.duration = duration; clip.displayName = cam.name;
            var shot = (CinemachineShot)clip.asset;
            var key = new PropertyName(cam.name + "_" + start.ToString("F2"));
            shot.VirtualCamera = new ExposedReference<CinemachineVirtualCameraBase> { exposedName = key };
            Director.SetReferenceValue(key, cam);
        }

        protected void Cue<T>(T track, string cue, int index, double start, double duration) where T : TrackAsset
        {
            var clip = track.CreateClip<CueClip>();
            clip.start = start; clip.duration = Math.Max(0.05, duration); clip.displayName = cue + index;
            var c = (CueClip)clip.asset; c.Cue = cue; c.Index = index;
        }

        protected void Audio(AudioTrack track, AudioClip clip, double start)
        {
            if (clip == null) return;
            var c = track.CreateClip(clip);
            c.start = start;
        }

        protected void Bind()
        {
            Director.playableAsset = Timeline;
            Director.SetGenericBinding(_camTrack, Brain);
            foreach (var output in Timeline.outputs)
                if (output.sourceObject is AudioTrack at) Director.SetGenericBinding(at, Voice);
            Director.RebuildGraph();
        }

        public bool Finished => Director.state != PlayState.Playing || Director.time >= Timeline.duration - 1e-3;

        protected virtual void OnDestroy()
        {
            if (Timeline != null) Destroy(Timeline);
        }
    }

    /// <summary>16-bit PCM WAV → AudioClip (the king's voice files from tools/voice).</summary>
    public static class Wav
    {
        public static AudioClip Load(byte[] b, string name)
        {
            if (b == null || b.Length < 44 || b[0] != 'R' || b[1] != 'I') return null;
            int pos = 12, ch = 1, rate = 44100, bits = 16, dataPos = -1, dataLen = 0;
            while (pos + 8 <= b.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
                int len = BitConverter.ToInt32(b, pos + 4);
                if (id == "fmt ") { ch = BitConverter.ToInt16(b, pos + 10); rate = BitConverter.ToInt32(b, pos + 12); bits = BitConverter.ToInt16(b, pos + 22); }
                if (id == "data") { dataPos = pos + 8; dataLen = Math.Min(len, b.Length - dataPos); break; }
                pos += 8 + len + (len & 1);
            }
            if (dataPos < 0 || bits != 16) return null;
            int n = dataLen / 2;
            var f = new float[n];
            for (int i = 0; i < n; i++) f[i] = BitConverter.ToInt16(b, dataPos + i * 2) / 32768f;
            var clip = AudioClip.Create(name, n / ch, ch, rate, false);
            clip.SetData(f, 0);
            return clip;
        }
    }
}
