using TMPro;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;
using UnityEngine.UI;

namespace Tensei.Cabinet.Pane
{
    /// <summary>Colours of the cabinet UI (dark temple-night pane with gold accents).</summary>
    public static class Pal
    {
        public static readonly Color32 PaneBg = new Color32(14, 17, 29, 255);
        public static readonly Color32 PaneBg2 = new Color32(22, 27, 45, 255);
        public static readonly Color32 Card = new Color32(28, 34, 56, 255);
        public static readonly Color32 CardHi = new Color32(38, 46, 74, 255);
        public static readonly Color32 Line = new Color32(70, 80, 120, 255);
        public static readonly Color32 Gold = new Color32(236, 196, 96, 255);
        public static readonly Color32 GoldDim = new Color32(150, 122, 62, 255);
        public static readonly Color32 Text = new Color32(236, 238, 246, 255);
        public static readonly Color32 TextDim = new Color32(150, 158, 186, 255);
        public static readonly Color32 Red = new Color32(226, 64, 60, 255);
        public static readonly Color32 Green = new Color32(84, 214, 120, 255);
        public static readonly Color32 Blue = new Color32(96, 170, 255, 255);
        public static readonly Color32 Shadow = new Color32(0, 0, 0, 140);
    }

    /// <summary>Fonts (Noto Sans/Serif CJK JP subsets, OFL) as runtime dynamic TMP font assets, and procedural sprites.</summary>
    public static class UiKit
    {
        static TMP_FontAsset _regular, _bold, _serif;
        static Sprite _circle, _ring, _round, _roundSmall, _white, _gradient;

        public static TMP_FontAsset Regular => _regular ??= Make("Fonts/NotoSansJP-Regular-sub", null);
        public static TMP_FontAsset Bold => _bold ??= Make("Fonts/NotoSansJP-Bold-sub", null);
        public static TMP_FontAsset Serif => _serif ??= Make("Fonts/NotoSerifJP-Bold-sub", Bold);

        static TMP_FontAsset Make(string res, TMP_FontAsset fallback)
        {
            var font = Resources.Load<Font>(res);
            if (font == null) { Debug.LogError("[tensei] font missing: " + res); return TMP_Settings.defaultFontAsset; }
            var fa = TMP_FontAsset.CreateFontAsset(font, 72, 8, GlyphRenderMode.SDFAA, 2048, 2048, AtlasPopulationMode.Dynamic, true);
            fa.name = font.name + " (runtime)";
            if (fallback != null) fa.fallbackFontAssetTable = new System.Collections.Generic.List<TMP_FontAsset> { fallback };
            return fa;
        }

        static Sprite MakeSprite(string name, int size, System.Func<float, float, float> alpha, Vector4 border = default)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { name = name, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float a = Mathf.Clamp01(alpha(x + 0.5f, y + 0.5f));
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255));
                }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100, 0, SpriteMeshType.FullRect, border);
        }

        public static Sprite Circle => _circle ??= MakeSprite("circle", 128, (x, y) => 64f - Mathf.Sqrt((x - 64) * (x - 64) + (y - 64) * (y - 64)));
        public static Sprite RingSprite => _ring ??= MakeSprite("ring", 128, (x, y) =>
        {
            float d = Mathf.Sqrt((x - 64) * (x - 64) + (y - 64) * (y - 64));
            return Mathf.Min(64f - d, d - 50f);
        });
        public static Sprite Round => _round ??= RoundRect(64, 24);
        public static Sprite RoundSmall => _roundSmall ??= RoundRect(32, 10);
        public static Sprite White => _white ??= MakeSprite("white", 4, (x, y) => 1f);
        public static Sprite Gradient => _gradient ??= MakeSpriteGradient();

        static Sprite RoundRect(int size, int r)
        {
            return MakeSprite("round" + r, size, (x, y) =>
            {
                float cx = Mathf.Clamp(x, r, size - r), cy = Mathf.Clamp(y, r, size - r);
                float d = Mathf.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                return r - d;
            }, new Vector4(r + 1, r + 1, r + 1, r + 1));
        }

        static Sprite MakeSpriteGradient()
        {
            var tex = new Texture2D(4, 64, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var px = new Color32[4 * 64];
            for (int y = 0; y < 64; y++) for (int x = 0; x < 4; x++) px[y * 4 + x] = new Color32(255, 255, 255, (byte)(255 * y / 63f));
            tex.SetPixels32(px); tex.Apply(false, true);
            return Sprite.Create(tex, new Rect(0, 0, 4, 64), new Vector2(0.5f, 0.5f), 100);
        }

        // ---- builders (top-left anchored rects in pane pixels; y down) ----
        public static RectTransform Rect(Transform parent, string name, float x, float y, float w, float h)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchorMin = rt.anchorMax = new Vector2(0, 1);
            rt.pivot = new Vector2(0, 1);
            rt.anchoredPosition = new Vector2(x, -y);
            rt.sizeDelta = new Vector2(w, h);
            return rt;
        }

        public static Image Img(Transform parent, string name, float x, float y, float w, float h, Color32 col, Sprite sprite = null, bool sliced = false)
        {
            var rt = Rect(parent, name, x, y, w, h);
            var img = rt.gameObject.AddComponent<Image>();
            img.sprite = sprite ?? White;
            img.type = sliced ? Image.Type.Sliced : Image.Type.Simple;
            img.color = col;
            img.raycastTarget = false;
            return img;
        }

        public static TextMeshProUGUI Text(Transform parent, string name, float x, float y, float w, float h, float size, Color32 col,
            TMP_FontAsset font = null, TextAlignmentOptions align = TextAlignmentOptions.MidlineLeft)
        {
            // Noto CJK line height is ~1.45 em; TMP's Ellipsis mode also truncates vertically, so a rect lower than
            // the line would hide the whole text. Grow the rect symmetrically (the visual centre stays put).
            float need = size * 1.5f;
            if (h < need) { y -= (need - h) * 0.5f; h = need; }
            var rt = Rect(parent, name, x, y, w, h);
            var t = rt.gameObject.AddComponent<TextMeshProUGUI>();
            t.font = font ?? Regular;
            t.fontSize = size;
            t.color = col;
            t.alignment = align;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Ellipsis;
            t.raycastTarget = false;
            t.richText = false;
            return t;
        }

        public static Image Radial(Transform parent, string name, float x, float y, float size, Color32 col)
        {
            var img = Img(parent, name, x, y, size, size, col, RingSprite);
            img.type = Image.Type.Filled;
            img.fillMethod = Image.FillMethod.Radial360;
            img.fillOrigin = (int)Image.Origin360.Top;
            img.fillClockwise = true;
            return img;
        }

        public static void SetFill(Image bar, float fraction, float fullWidth)
        {
            var rt = bar.rectTransform;
            rt.sizeDelta = new Vector2(Mathf.Max(0f, fullWidth * Mathf.Clamp01(fraction)), rt.sizeDelta.y);
        }
    }
}
