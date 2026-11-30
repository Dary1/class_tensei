using System.Collections.Generic;
using UnityEngine;

namespace Tensei.Cinematics
{
    /// <summary>
    /// Art bible of the cinematics (craft floor "art-direction"):
    /// Style — "Storybook summoning hall: chunky rounded primitives, soft toon-like light, gilt against royal night-blue."
    /// Mood — the summoning light falls from above the throne; candles warm the edges; shadows stay cool blue, never black.
    /// Every colour of the opening/ending comes from here.
    /// </summary>
    public static class CinePalette
    {
        public static readonly Color FloorA = Hex("3B3350"), FloorB = Hex("4A4064");       // plum stone tiles
        public static readonly Color Wall = Hex("24304F");                                  // royal navy plaster
        public static readonly Color Carpet = Hex("A8323E"), CarpetHem = Hex("D9A441");    // crimson + gilt hem
        public static readonly Color Gilt = Hex("C9A24A"), GiltDark = Hex("8A6A2A");
        public static readonly Color Stone = Hex("8C8AA6"), StoneDark = Hex("5E5B78");
        public static readonly Color Skin = Hex("F2D7BE"), SkinWarm = Hex("E7BE98"), SkinDeep = Hex("C99572");
        public static readonly Color Parchment = Hex("F2E6CF");
        public static readonly Color Shadow = Hex("141826");
        public static readonly Color Accent = Hex("FFD36B");                                // summoning light
        public static readonly Color Glow = new Color(1.8f, 1.5f, 0.9f);                   // HDR gate light
        public static readonly Color[] Hair = { Hex("2B2230"), Hex("5A3A2A"), Hex("8E5A34"), Hex("D8B56A"), Hex("3C4B7A"), Hex("7A3B5E"), Hex("C9C2BA"), Hex("1E3A34") };
        // classroom
        public static readonly Color WoodFloor = Hex("A27B55"), WoodDesk = Hex("C9A47A"), Cream = Hex("EADFC8"), Board = Hex("2F4A3C"), Metal = Hex("6E7480");

        public static Color Hex(string h)
        {
            int v = System.Convert.ToInt32(h, 16);
            return new Color(((v >> 16) & 255) / 255f, ((v >> 8) & 255) / 255f, (v & 255) / 255f, 1f);
        }

        /// <summary>The unit colour of the board (BoardView.UnitColour) — the same student has the same colour everywhere.</summary>
        public static Color Unit(int slot) => Tensei.Cabinet.Board.BoardView.UnitColour(slot);
    }

    /// <summary>Primitive construction with shared materials (instanced per colour, cached — no per-frame allocation).</summary>
    public static class CineKit
    {
        static Material _lit, _glow;
        static readonly Dictionary<int, Material> Cache = new Dictionary<int, Material>();
        static readonly Dictionary<PrimitiveType, Mesh> Meshes = new Dictionary<PrimitiveType, Mesh>();

        public static Material Lit => _lit ??= LoadOr("Cine/CineLit", "Universal Render Pipeline/Lit");
        public static Material GlowBase => _glow ??= LoadOr("Cine/CineGlow", "Universal Render Pipeline/Unlit");

        static Material LoadOr(string res, string shader)
        {
            var m = Resources.Load<Material>(res);
            if (m != null) return m;
            Debug.LogWarning("[tensei] material missing in Resources: " + res);
            return new Material(Shader.Find(shader));
        }

        public static Material Mat(Color c, float smooth = 0.15f, bool glow = false)
        {
            int key = (c.GetHashCode() * 31 + (int)(smooth * 100)) * 2 + (glow ? 1 : 0);
            if (Cache.TryGetValue(key, out var m) && m != null) return m;
            m = new Material(glow ? GlowBase : Lit);
            m.SetColor("_BaseColor", c);
            if (!glow) m.SetFloat("_Smoothness", smooth);
            Cache[key] = m;
            return m;
        }

        public static void ClearCache()
        {
            foreach (var m in Cache.Values) if (m != null) Object.Destroy(m);
            Cache.Clear();
        }

        static Mesh MeshOf(PrimitiveType t)
        {
            if (Meshes.TryGetValue(t, out var m) && m != null) return m;
            var go = GameObject.CreatePrimitive(t);
            m = go.GetComponent<MeshFilter>().sharedMesh;
            Object.Destroy(go);
            Meshes[t] = m;
            return m;
        }

        /// <summary>Collider-free primitive.</summary>
        public static Transform Prim(PrimitiveType t, Transform parent, Vector3 pos, Vector3 scale, Color c, string name = null, Vector3 euler = default, float smooth = 0.15f, bool glow = false)
        {
            var go = new GameObject(name ?? t.ToString());
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            go.transform.localEulerAngles = euler;
            go.transform.localScale = scale;
            go.AddComponent<MeshFilter>().sharedMesh = MeshOf(t);
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = Mat(c, smooth, glow);
            r.shadowCastingMode = glow ? UnityEngine.Rendering.ShadowCastingMode.Off : UnityEngine.Rendering.ShadowCastingMode.On;
            return go.transform;
        }

        public static Transform Node(string name, Transform parent, Vector3 pos, Vector3 euler = default)
        {
            var t = new GameObject(name).transform;
            t.SetParent(parent, false);
            t.localPosition = pos; t.localEulerAngles = euler;
            return t;
        }

        public static Light PointLight(Transform parent, Vector3 pos, Color c, float range, float intensity)
        {
            var go = new GameObject("Light");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            var l = go.AddComponent<Light>();
            l.type = LightType.Point; l.color = c; l.range = range; l.intensity = intensity; l.shadows = LightShadows.None;
            return l;
        }

        public static void SetRendererColor(Transform root, Color c)
        {
            foreach (var r in root.GetComponentsInChildren<MeshRenderer>()) r.sharedMaterial = Mat(c);
        }
    }
}
