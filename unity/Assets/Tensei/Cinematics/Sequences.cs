using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Tensei.Cabinet.Pane;
using TMPro;
using UnityEngine;
using UnityEngine.Timeline;

namespace Tensei.Cinematics
{
    public sealed class CastMember
    {
        public string Id, DisplayName, UnitName, ItemName, Seat;
        public int Slot, MarkerId, Commits, LibraryPrs, MvpCount;
        public AudioClip Call;
        public AvatarRig Rig;
    }

    /// <summary>
    /// Opening (spec 3.10, 4.7; 50-unity-client §6): summoning burst, throne room, all avatars kneel, the king calls every
    /// nickname (NameCallTrack, one clip per student in marker-id order, with the generated voice), finale line, fade.
    /// </summary>
    public sealed class OpeningSequence : Stage, ICueSink
    {
        const double Intro = 15, PerName = 3.5, Finale = 10;
        List<CastMember> _cast;
        Sets.Throne _room;
        AvatarRig _king;
        float _spacing = 1f;
        readonly Dictionary<string, AudioClip> _king_lines = new Dictionary<string, AudioClip>();
        Unity.Cinemachine.CinemachineCamera _dolly, _kingCam, _wide, _finale;
        public double Duration => Intro + PerName * (_cast?.Count ?? 0) + Finale;

        public void Build(List<CastMember> cast, Dictionary<string, AudioClip> kingLines)
        {
            _cast = cast;
            foreach (var kv in kingLines) _king_lines[kv.Key] = kv.Value;
            BuildStage("Opening");
            _room = Sets.ThroneRoom(transform);
            _king = AvatarFactory.StandIn("king", "王", 0, transform, king: true);
            _king.transform.SetPositionAndRotation(_room.KingSpot.position, _room.KingSpot.rotation);
            _king.transform.localScale = Vector3.one * 1.25f;
            _king.HeadUp = 1f;
            // rows were laid out for the 1.25 m stand-ins; real VRoid avatars (≈1.6 m) need more room (REQ-0014)
            float maxH = 0; foreach (var c in cast) maxH = Mathf.Max(maxH, c.Rig.Height);
            _spacing = Mathf.Clamp(maxH / 1.25f, 1f, 1.5f);
            for (int i = 0; i < cast.Count; i++)
            {
                var r = cast[i].Rig;
                r.transform.SetParent(transform, true);
                r.Pose = PoseKind.Kneel; r.HeadUp = 0f;
                r.Teleport(Sets.KneelSpot(_room, i, cast.Count, _spacing), Quaternion.identity);   // facing the throne (+z)
                r.LookTarget = _king.Head;
            }
            var throne = _room.KingSpot.position;
            _dolly = VCam("Establish", new Vector3(0, 6.5f, -7f), new Vector3(0, 1.5f, 10f), 42);
            _kingCam = VCam("King", throne + new Vector3(1.6f, 1.2f, -3.6f), throne + new Vector3(0, 1.35f, 0), 30);
            _wide = VCam("OverShoulder", throne + new Vector3(2.6f, 2.4f, 0.9f), Sets.KneelSpot(_room, cast.Count / 2, cast.Count, _spacing) + Vector3.up * 0.5f, 44);
            _finale = VCam("Finale", new Vector3(-5.5f, 3.2f, 3f), new Vector3(0, 1.2f, 12f), 45);

            var cues = Timeline.CreateTrack<CueTrack>(null, "Parts");
            var names = Timeline.CreateTrack<NameCallTrack>(null, "NameCall");
            var voice = Timeline.CreateTrack<AudioTrack>(null, "Voice");
            Shot(_dolly, 0, 6.5); Shot(_kingCam, 6.5, 5.5); Shot(_wide, 12, Intro - 12);
            Cue(cues, "summon", 0, 0, 4.5); Cue(cues, "establish", 0, 4.5, Intro - 4.5);
            Audio(voice, Line("intro"), 6.8); Audio(voice, Line("intro2"), 9.0); Audio(voice, Line("call_all"), 12.6);
            for (int i = 0; i < cast.Count; i++)
            {
                double t0 = Intro + i * PerName;
                var p = cast[i].Rig.transform.position;
                // between the rows (rows are 1.35 m apart), so the row in front never hides the face; framed on the
                // avatar's own kneeling head height (VRMs keep their authored height, REQ-0014)
                float k = Mathf.Clamp(cast[i].Rig.Height / 1.25f, 0.8f, 1.5f);
                var cam = VCam("Name_" + cast[i].Id, p + new Vector3(0.3f * k, 1.2f * k, Mathf.Min(1.1f * k, 1.35f * _spacing * 0.85f)), p + new Vector3(0, 0.55f * k, 0), 38);
                Shot(cam, t0, PerName);
                Cue(names, "name", i, t0, PerName);
                Audio(voice, cast[i].Call, t0 + 0.25);
            }
            double tf = Intro + cast.Count * PerName;
            Shot(_finale, tf, Finale);
            Cue(cues, "finale", 0, tf, Finale);
            Audio(voice, Line("outro"), tf + 1.0);
            Bind();
            Director.Play();
        }

        AudioClip Line(string k) => _king_lines.TryGetValue(k, out var c) ? c : null;

        public void OnCue(string cue, int index, float t, bool first)
        {
            switch (cue)
            {
                case "summon":
                    SetFade(t < 0.15f ? 1f - t / 0.15f : 0f);
                    float s = Mathf.Sin(Mathf.Clamp01(t) * Mathf.PI) * 9f;
                    _room.Burst.localScale = Vector3.one * s;
                    _dolly.transform.position = Vector3.Lerp(new Vector3(0, 6.5f, -7f), new Vector3(0, 4.5f, -2f), Mathf.SmoothStep(0, 1, t));
                    Caption(null, null);
                    break;
                case "establish":
                    _room.Burst.localScale = Vector3.zero;
                    SetFade(0);
                    if (t < 0.15f) Caption(null, null);
                    else if (t < 0.45f) Caption("よくぞ参った、異世界の勇者たちよ。", "王");
                    else if (t < 0.7f) Caption("この神殿は、魔王の軍勢に狙われておる。", "王");
                    else Caption("これより、一人ずつ名を呼ぶ。", "王");
                    break;
                case "name":
                    {
                        var m = _cast[index];
                        m.Rig.HeadUp = Mathf.SmoothStep(0, 1, Mathf.Clamp01((t - 0.25f) / 0.4f));
                        Caption(m.DisplayName, string.IsNullOrEmpty(m.UnitName) ? "勇者よ、前へ" : m.UnitName);
                        break;
                    }
                case "finale":
                    foreach (var m in _cast) { m.Rig.HeadUp = 1f; m.Rig.Smile = Mathf.Clamp01(t * 3f) * 0.6f; }
                    Caption(t < 0.75f ? "神殿を守るのだ。頼んだぞ、勇者たちよ。" : null, t < 0.75f ? "王" : null);
                    _finale.transform.position = Vector3.Lerp(new Vector3(-5.5f, 3.2f, 3f), new Vector3(-3.5f, 5.5f, -4f), t);
                    _finale.transform.LookAt(new Vector3(0, 1.2f, 12f));
                    SetFade(t > 0.8f ? (t - 0.8f) / 0.2f : 0f);
                    break;
            }
        }
    }

    /// <summary>
    /// Ending (spec 3.10, 4.7; 50-unity-client §7): end roll with the MVP wave highlight on the board and popular items,
    /// then every avatar walks through the gate of light one by one, reappears at its first-day seat in the classroom
    /// (replaceable 3D-scan prefab), and the frame cuts to the classroom photo with the powered-off cabinet.
    /// </summary>
    public sealed class EndingSequence : Stage, ICueSink
    {
        public double Roll = 24, PerGate = 3, Return = 12, Photo = 10;
        List<CastMember> _cast;
        JObject _data;
        Sets.Gate _gate;
        Sets.Room _room;
        RectTransform _credits;
        float _creditsH;
        UnityEngine.UI.RawImage _photo;
        Texture _photoTex;
        Unity.Cinemachine.CinemachineCamera _gateCam, _roomCam, _photoCam;
        public System.Action<bool> RollActive;     // the host shows the board (MVP replay) while the roll runs
        public double Duration => Roll + PerGate * (_cast?.Count ?? 0) + Return + Photo;

        public void Build(List<CastMember> cast, JObject ending, Texture photo, Dictionary<string, AudioClip> kingLines)
        {
            _cast = cast; _data = ending; _photoTex = photo;
            BuildStage("Ending");
            _gate = Sets.GateOfLight(transform);
            _room = Sets.Classroom(transform);
            var gp = _gate.Portal.position;
            _gateCam = VCam("Gate", gp + new Vector3(4.2f, 0.4f, -6.5f), gp + new Vector3(-0.6f, -0.6f, 0), 40);
            var rc = _room.Root.position;
            _roomCam = VCam("Classroom", rc + new Vector3(-3.2f, 1.7f, 3.4f), rc + new Vector3(0.4f, 0.7f, -0.4f), 50);
            _photoCam = VCam("Photo", rc + new Vector3(4.2f, 2.2f, 3.9f), rc + new Vector3(-1.6f, 0.5f, -2.9f), 62);
            BuildCredits();
            BuildPhoto();

            var cues = Timeline.CreateTrack<CueTrack>(null, "Parts");
            var voice = Timeline.CreateTrack<AudioTrack>(null, "Voice");
            Cue(cues, "roll", 0, 0, Roll);
            double t = Roll;
            for (int i = 0; i < cast.Count; i++)
            {
                var r = cast[i].Rig;
                r.transform.SetParent(transform, true);
                r.gameObject.SetActive(false);
                Cue(cues, "gate", i, t + i * PerGate, PerGate);
            }
            Shot(_gateCam, t, PerGate * cast.Count);
            if (kingLines.TryGetValue("ending", out var e1)) Audio(voice, e1, t + 0.3);
            t += PerGate * cast.Count;
            Shot(_roomCam, t, Return);
            Cue(cues, "return", 0, t, Return);
            if (kingLines.TryGetValue("ending2", out var e2)) Audio(voice, e2, t + 1.0);
            t += Return;
            Shot(_photoCam, t, Photo);
            Cue(cues, "photo", 0, t, Photo);
            Bind();
            Cam.enabled = false;
            Director.Play();
        }

        void BuildCredits()
        {
            // the roll occupies the pane (x ≥ 2160) while the board plays the MVP wave on the left
            var cv = new GameObject("CreditsCanvas", typeof(RectTransform)).AddComponent<Canvas>();
            cv.transform.SetParent(transform, false);
            cv.renderMode = RenderMode.ScreenSpaceOverlay; cv.sortingOrder = 90;
            var sc = cv.gameObject.AddComponent<UnityEngine.UI.CanvasScaler>();
            sc.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize; sc.referenceResolution = new Vector2(3840, 2160); sc.matchWidthOrHeight = 1;
            var root = (RectTransform)cv.transform;
            var bg = UiKit.Img(root, "Bg", 2160, 0, 1680, 2160, new Color32(10, 12, 22, 255));
            var mask = UiKit.Rect(root, "Mask", 2160, 0, 1680, 2160);
            mask.gameObject.AddComponent<UnityEngine.UI.RectMask2D>();
            _credits = UiKit.Rect(mask, "Credits", 0, 2160, 1680, 100);
            float y = 0;
            void Line(string s, float size, Color32 col, TMP_FontAsset f = null, float gap = 1.6f)
            {
                var t = UiKit.Text(_credits, "L", 80, y, 1520, size * 1.5f, size, col, f ?? UiKit.Regular, TextAlignmentOptions.Center);
                t.text = s; y += size * gap;
            }
            var d = _data ?? new JObject();
            Line("クラス転移タワーディフェンス", 96, Pal.Gold, UiKit.Serif, 2.2f);
            Line($"{(int?)d["school_days"] ?? 0}日間　{(int?)d["waves"] ?? 0}回のウェーブ　{(int?)d["wins"] ?? 0}勝", 48, Pal.Text, null, 3f);
            if (d["mvp_wave"] is JObject mw)
            {
                Line("いちばんの激戦", 56, Pal.Gold, UiKit.Bold);
                Line($"ステージ {(string)mw["stage_id"]}　神殿の残り {(int?)mw["temple_hp"]}", 44, Pal.Text, null, 3f);
            }
            Line("ステージ", 56, Pal.Gold, UiKit.Bold);
            foreach (JObject s in d["stages"] as JArray ?? new JArray())
                Line($"{(string)s["id"]}　{(string)s["name"]}　挑戦{(int?)s["attempts"]}回　MVP {(string)(s["mvp"] as JObject)?["display_name"]}", 38, Pal.Text);
            y += 80;
            Line("人気のアイテム", 56, Pal.Gold, UiKit.Bold);
            foreach (JObject it in d["popular_items"] as JArray ?? new JArray())
                Line($"{(string)it["name"]}（作：{(string)it["author"]}）　{(int?)it["purchases"]}個", 40, Pal.Text);
            y += 80;
            Line("勇者たち", 56, Pal.Gold, UiKit.Bold);
            foreach (JObject st in d["students"] as JArray ?? new JArray())
            {
                Line((string)st["display_name"], 46, Pal.Text, UiKit.Bold, 1.3f);
                Line($"{(string)st["unit_name"]}／{(string)st["item_name"]}　コミット{(int?)st["commits"]}　ライブラリ{(int?)st["library_prs"]}　MVP{(int?)st["mvp_count"]}", 30, Pal.TextDim, null, 2.0f);
            }
            y += 80;
            // VRM credit notation (REQ-0014): only avatars shown in class, self-made ones credited by display name
            if (d["avatar_credits"] is JArray credits && credits.Count > 0)
            {
                Line("アバター", 56, Pal.Gold, UiKit.Bold);
                foreach (var c in credits) Line((string)c, 34, Pal.TextDim, null, 1.6f);
                y += 80;
            }
            Line("先生", 56, Pal.Gold, UiKit.Bold);
            Line((string)d["teacher"] ?? "", 44, Pal.Text, null, 4f);
            Line("ありがとう", 96, Pal.Gold, UiKit.Serif, 2f);
            _creditsH = y;
            _credits.sizeDelta = new Vector2(1680, y);
            cv.gameObject.SetActive(false);
        }

        void BuildPhoto()
        {
            var t = UiKit.Rect(Overlay, "Photo", 0, 0, 3840, 2160);
            t.SetSiblingIndex(0);
            _photo = t.gameObject.AddComponent<UnityEngine.UI.RawImage>();
            _photo.texture = _photoTex; _photo.raycastTarget = false;
            t.gameObject.SetActive(false);
        }

        public void OnCue(string cue, int index, float t, bool first)
        {
            switch (cue)
            {
                case "roll":
                    if (first) { RollActive?.Invoke(true); _credits.parent.parent.gameObject.SetActive(true); Cam.enabled = false; SetFade(0); }
                    _credits.anchoredPosition = new Vector2(0, -2160 + (_creditsH + 2160) * t);
                    if (t >= 1f) { RollActive?.Invoke(false); _credits.parent.parent.gameObject.SetActive(false); }
                    Caption(null, null);
                    break;
                case "gate":
                    {
                        if (first) { Cam.enabled = true; _credits.parent.parent.gameObject.SetActive(false); }
                        var m = _cast[index];
                        var r = m.Rig;
                        var gp = _gate.Portal.position;
                        r.Pose = PoseKind.Walk; r.Phase = t * 3f; r.HeadUp = 1f; r.Smile = 0.4f; r.LookTarget = _gate.Portal;
                        var from = gp + new Vector3(-2.5f, -1.9f, -4f);
                        var to = gp + new Vector3(0, -1.9f, 0.3f);
                        if (first || !r.gameObject.activeSelf && t < 0.97f)
                        {
                            r.gameObject.SetActive(true);
                            r.transform.localScale = r.BaseScale;
                            r.Teleport(Vector3.Lerp(from, to, t), Quaternion.LookRotation(to - from));
                        }
                        r.gameObject.SetActive(t < 0.97f);
                        r.transform.position = Vector3.Lerp(from, to, t);
                        r.transform.rotation = Quaternion.LookRotation(to - from);
                        float vanish = Mathf.Clamp01((t - 0.75f) / 0.22f);
                        r.transform.localScale = r.BaseScale * (1f - 0.6f * vanish);
                        Caption(m.DisplayName, "またね");
                        SetFade(index == 0 && t < 0.1f ? 1f - t / 0.1f : 0f);
                        break;
                    }
                case "return":
                    for (int i = 0; i < _cast.Count; i++)
                    {
                        var m = _cast[i];
                        bool show = t > 0.05f + 0.5f * i / Mathf.Max(1, _cast.Count);
                        bool was = m.Rig.gameObject.activeSelf;
                        m.Rig.gameObject.SetActive(show);
                        if (!show || (was && !first)) continue;
                        var seat = SeatFor(m, i);
                        m.Rig.transform.localScale = m.Rig.BaseScale;
                        m.Rig.Pose = PoseKind.Sit; m.Rig.HeadUp = 1f; m.Rig.Smile = 0.3f; m.Rig.LookTarget = null;
                        m.Rig.Teleport(seat.position, seat.rotation);
                    }
                    _roomCam.transform.position = _room.Root.position + Vector3.Lerp(new Vector3(-3.2f, 1.7f, 3.4f), new Vector3(-0.8f, 1.5f, 3.8f), t);
                    _roomCam.transform.LookAt(_room.Root.position + new Vector3(0.4f, 0.7f, -0.4f));
                    Caption(t < 0.6f ? "召喚された初日の席へ" : null, null);
                    break;
                case "photo":
                    if (first) foreach (var m in _cast) m.Rig.gameObject.SetActive(false); // the photo shows the empty classroom
                    _photo.gameObject.SetActive(_photoTex != null && t > 0.12f);
                    SetFade(t < 0.12f ? t / 0.12f : t < 0.2f ? 1f - (t - 0.12f) / 0.08f : t > 0.9f ? (t - 0.9f) / 0.1f : 0f);
                    Caption(t > 0.2f && t < 0.9f && _photoTex == null ? "教室の写真（差し替え）" : null, null);
                    break;
            }
        }

        Transform SeatFor(CastMember m, int i)
        {
            if (!string.IsNullOrEmpty(m.Seat) && _room.Seats.TryGetValue(m.Seat, out var s)) return s;
            // no seat chart entered (00-overview §8 item 9): fill seats in order
            var keys = new List<string>(_room.Seats.Keys);
            keys.Sort(string.CompareOrdinal);
            return _room.Seats[keys[i % keys.Count]];
        }
    }
}
