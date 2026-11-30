using UniVRM10;
using UnityEngine;

namespace Tensei.Cinematics
{
    /// <summary>
    /// Drives UniVRM's FastSpringBoneService manually (REQ-0014): after <see cref="Vrm10Instance"/> has applied the
    /// posed control rig (order 11000), so the springs see this frame's pose instead of the last one; with the frame
    /// time split into ≤ 1/60 s sub-steps and capped, so a long frame (loading 25 avatars, a hitch) cannot make hair and
    /// skirts explode; and with a settle burst (2 s of simulated time) after a teleport, so a placed avatar starts at
    /// rest instead of with its hair flying.
    /// </summary>
    [DefaultExecutionOrder(12000)]
    public sealed class SpringDriver : MonoBehaviour
    {
        const float Step = 1f / 60f, MaxFrame = 4f / 60f, SettleSeconds = 2f;
        static SpringDriver _instance;
        /// <summary>Spring bones on/off for every avatar (budget policy / measurements); off = the last shape is kept.</summary>
        public static bool Enabled = true;
        /// <summary>Spring LOD (class budget): at most this many avatars simulate their springs — the ones closest to
        /// the rendering camera; the others keep their settled shape (they kneel/sit still or are far away). 0 = all.</summary>
        public static int MaxActive;
        static readonly System.Collections.Generic.List<VrmAvatar> _avatars = new System.Collections.Generic.List<VrmAvatar>();
        public static void Register(VrmAvatar a) { if (!_avatars.Contains(a)) _avatars.Add(a); }
        public static void Unregister(VrmAvatar a) => _avatars.Remove(a);
        public static int ActiveCount { get; private set; }
        float _nextLod;
        bool _settle;

        public static SpringDriver Ensure()
        {
            if (_instance != null) return _instance;
            var go = new GameObject("Tensei SpringDriver");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<SpringDriver>();
            return _instance;
        }

        /// <summary>Simulate the springs to rest at the end of this frame (after the new pose is applied).</summary>
        public static void RequestSettle() => Ensure()._settle = true;

        void LateUpdate()
        {
            var svc = UniVRM10.FastSpringBones.FastSpringBoneService.Instance;
            svc.UpdateType = UniVRM10.FastSpringBones.FastSpringBoneService.UpdateTypes.Manual;
            if (!Enabled) return;
            // settle BEFORE the LOD may freeze anyone: a freshly teleported avatar frozen in the same frame would keep
            // its T-pose rest shape (bowed heads with hair sticking out — seen in the 25-real opening render)
            if (_settle)
            {
                _settle = false;
                for (int i = 0; i < Mathf.RoundToInt(SettleSeconds / Step); i++) svc.ManualUpdate(Step);
            }
            if (Time.unscaledTime >= _nextLod) { _nextLod = Time.unscaledTime + 0.25f; Lod(); }
            float dt = Mathf.Min(Time.deltaTime, MaxFrame);
            if (dt <= 0f) return;
            int n = Mathf.Max(1, Mathf.CeilToInt(dt / Step - 1e-3f));
            for (int i = 0; i < n; i++) svc.ManualUpdate(dt / n);
        }

        static void Lod()
        {
            _avatars.RemoveAll(a => a == null);
            Camera cam = null;
            foreach (var c in Camera.allCameras) if (c.isActiveAndEnabled && c.targetTexture == null && (cam == null || c.depth > cam.depth)) cam = c;
            var live = new System.Collections.Generic.List<(float d, VrmAvatar a)>();
            foreach (var a in _avatars)
            {
                if (!a.isActiveAndEnabled) { a.SetSpringsActive(false); continue; }
                float d = cam == null ? 0 : (a.transform.position - cam.transform.position).sqrMagnitude;
                live.Add((d, a));
            }
            live.Sort((x, y) => x.d.CompareTo(y.d));
            int n = 0;
            for (int i = 0; i < live.Count; i++)
            {
                bool on = MaxActive <= 0 || i < MaxActive;
                live[i].a.SetSpringsActive(on);
                if (on) n++;
            }
            ActiveCount = n;
        }

        void OnDestroy() { if (_instance == this) _instance = null; }
    }
}
