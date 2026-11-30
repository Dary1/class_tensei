using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace Tensei.Cinematics
{
    /// <summary>
    /// The cinematic sets. Each is REPLACEABLE (50-unity-client §11): if a prefab with the set's name exists in
    /// Resources (`ThroneRoom`, `GateOfLight`, `Classroom` — e.g. the teacher's 3D scan of the real classroom with
    /// `SeatAnchors/<label>` children), it is used instead of the procedural placeholder built here.
    /// </summary>
    public static class Sets
    {
        static Transform TryPrefab(string name, Transform parent)
        {
            var p = Resources.Load<GameObject>(name);
            if (p == null) return null;
            var go = Object.Instantiate(p, parent);
            go.name = name;
            return go.transform;
        }

        // ------------------------------------------------------------------ throne room
        public sealed class Throne
        {
            public Transform Root, KingSpot, KneelOrigin, SummonCircle;
            public Light[] Candles;
            public Transform Burst;
        }

        public static Throne ThroneRoom(Transform parent)
        {
            var t = new Throne();
            t.Root = TryPrefab("ThroneRoom", parent);
            if (t.Root != null)
            {
                t.KingSpot = t.Root.Find("KingSpot") ?? t.Root; t.KneelOrigin = t.Root.Find("KneelOrigin") ?? t.Root;
                return t;
            }
            var r = t.Root = CineKit.Node("ThroneRoom", parent, Vector3.zero);
            // floor tiles (checker), 16 × 24 m hall, throne at +z
            for (int x = -8; x < 8; x++)
                for (int z = -6; z < 18; z++)
                    CineKit.Prim(PrimitiveType.Cube, r, new Vector3(x + 0.5f, -0.05f, z + 0.5f), new Vector3(0.98f, 0.1f, 0.98f), ((x + z) & 1) == 0 ? CinePalette.FloorA : CinePalette.FloorB, "Tile", smooth: 0.45f);
            // carpet with gilt hem
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, 0.01f, 6f), new Vector3(2.6f, 0.03f, 22f), CinePalette.CarpetHem, "CarpetHem");
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, 0.03f, 6f), new Vector3(2.3f, 0.03f, 22f), CinePalette.Carpet, "Carpet");
            // walls
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, 4f, 18f), new Vector3(16f, 8f, 0.4f), CinePalette.Wall, "BackWall");
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(-8.2f, 4f, 6f), new Vector3(0.4f, 8f, 24f), CinePalette.Wall, "WallL");
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(8.2f, 4f, 6f), new Vector3(0.4f, 8f, 24f), CinePalette.Wall, "WallR");
            // stained windows (glowing) and banners
            for (int k = -1; k <= 1; k += 2)
            {
                CineKit.Prim(PrimitiveType.Cube, r, new Vector3(k * 4.2f, 4.6f, 17.75f), new Vector3(1.4f, 3.2f, 0.05f), new Color(0.55f, 0.7f, 1.4f), "Window", glow: true);
                CineKit.Prim(PrimitiveType.Cube, r, new Vector3(k * 2.1f, 4.2f, 17.7f), new Vector3(1.1f, 4.4f, 0.05f), CinePalette.Carpet, "Banner");
                CineKit.Prim(PrimitiveType.Sphere, r, new Vector3(k * 2.1f, 4.9f, 17.65f), new Vector3(0.6f, 0.6f, 0.05f), CinePalette.Gilt, "Emblem", smooth: 0.7f);
            }
            // pillars
            for (int z = 0; z < 5; z++)
                for (int k = -1; k <= 1; k += 2)
                {
                    var p = new Vector3(k * 4.6f, 0, -1f + z * 4f);
                    CineKit.Prim(PrimitiveType.Cylinder, r, p + new Vector3(0, 3.5f, 0), new Vector3(0.8f, 3.5f, 0.8f), CinePalette.Stone, "Pillar");
                    CineKit.Prim(PrimitiveType.Cube, r, p + new Vector3(0, 0.15f, 0), new Vector3(1.1f, 0.3f, 1.1f), CinePalette.StoneDark, "Base");
                    CineKit.Prim(PrimitiveType.Cube, r, p + new Vector3(0, 6.9f, 0), new Vector3(1.1f, 0.3f, 1.1f), CinePalette.Gilt, "Capital", smooth: 0.6f);
                }
            // dais + throne
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, 0.2f, 15.2f), new Vector3(6f, 0.4f, 4f), CinePalette.StoneDark, "Dais");
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, 0.5f, 15.2f), new Vector3(5f, 0.2f, 3.4f), CinePalette.Carpet, "DaisCarpet");
            var th = CineKit.Node("Throne", r, new Vector3(0, 0.6f, 16.2f));
            CineKit.Prim(PrimitiveType.Cube, th, new Vector3(0, 0.45f, 0), new Vector3(1.4f, 0.9f, 1.1f), CinePalette.Gilt, "Seat", smooth: 0.6f);
            CineKit.Prim(PrimitiveType.Cube, th, new Vector3(0, 1.6f, 0.45f), new Vector3(1.4f, 2.4f, 0.25f), CinePalette.Gilt, "Back", smooth: 0.6f);
            CineKit.Prim(PrimitiveType.Cube, th, new Vector3(0, 1.5f, 0.3f), new Vector3(1.0f, 1.8f, 0.05f), CinePalette.Carpet, "Cushion");
            CineKit.Prim(PrimitiveType.Sphere, th, new Vector3(0, 2.95f, 0.45f), new Vector3(0.5f, 0.5f, 0.25f), CinePalette.Accent, "Jewel", glow: true);
            t.KingSpot = CineKit.Node("KingSpot", r, new Vector3(0, 0.6f, 14.9f), new Vector3(0, 180, 0));
            t.KneelOrigin = CineKit.Node("KneelOrigin", r, new Vector3(0, 0.05f, 9.6f), new Vector3(0, 0, 0));
            // summoning circle on the floor (glowing rings)
            t.SummonCircle = CineKit.Node("SummonCircle", r, new Vector3(0, 0.06f, 6.5f));
            // three thin glowing rings of runes (beads), not filled discs
            for (int k = 0; k < 3; k++)
            {
                float rad = 4.4f - k * 1.15f; int n = 64 - k * 14;
                for (int q = 0; q < n; q++)
                {
                    float a = q * Mathf.PI * 2f / n;
                    CineKit.Prim(PrimitiveType.Cube, t.SummonCircle, new Vector3(Mathf.Cos(a) * rad, 0, Mathf.Sin(a) * rad), new Vector3(0.16f, 0.02f, (q % 4 == 0 ? 0.32f : 0.12f)),
                        new Color(1.0f, 0.8f, 0.42f), "Rune", new Vector3(0, -a * Mathf.Rad2Deg, 0), glow: true);
                }
            }
            t.Burst = CineKit.Prim(PrimitiveType.Sphere, r, new Vector3(0, 1.5f, 6.5f), Vector3.zero, new Color(2.4f, 2.0f, 1.3f), "Burst", glow: true);
            // candles
            var cs = new List<Light>();
            for (int z = 0; z < 5; z++)
                for (int k = -1; k <= 1; k += 2)
                {
                    var p = new Vector3(k * 3.6f, 0, -1f + z * 4f);
                    CineKit.Prim(PrimitiveType.Cylinder, r, p + new Vector3(0, 0.6f, 0), new Vector3(0.12f, 0.6f, 0.12f), CinePalette.GiltDark, "Stand");
                    CineKit.Prim(PrimitiveType.Sphere, r, p + new Vector3(0, 1.32f, 0), new Vector3(0.12f, 0.2f, 0.12f), new Color(2.2f, 1.4f, 0.5f), "Flame", glow: true);
                    if (z % 2 == 0) cs.Add(CineKit.PointLight(r, p + new Vector3(0, 1.5f, 0), new Color(1f, 0.72f, 0.42f), 5f, 1.6f));
                }
            t.Candles = cs.ToArray();
            return t;
        }

        /// <summary>Kneeling positions: rows facing the throne, 5 per row, 1.25 m apart (spec 3.10 「玉座の前に全員のアバターが膝をつき」).</summary>
        public static Vector3 KneelSpot(Throne t, int i, int n, float spacing = 1f)
        {
            int perRow = Mathf.Min(5, Mathf.Max(1, n));
            int row = i / perRow, col = i % perRow;
            int inRow = Mathf.Min(perRow, n - row * perRow);
            float x = (col - (inRow - 1) * 0.5f) * 1.25f * spacing;
            return t.KneelOrigin.position + new Vector3(x, 0, -row * 1.35f * spacing);
        }

        // ------------------------------------------------------------------ gate of light
        public sealed class Gate { public Transform Root, Portal; public Light Light; }

        public static Gate GateOfLight(Transform parent)
        {
            var g = new Gate { Root = TryPrefab("GateOfLight", parent) };
            if (g.Root != null) { g.Portal = g.Root.Find("Portal") ?? g.Root; return g; }
            var r = g.Root = CineKit.Node("GateOfLight", parent, new Vector3(40, 0, 0));
            // dusk meadow of stars: dark floor disc, floating motes
            CineKit.Prim(PrimitiveType.Cylinder, r, new Vector3(0, -0.05f, 0), new Vector3(30, 0.05f, 30), CinePalette.Hex("1B2140"), "Ground");
            for (int k = 0; k < 60; k++)
            {
                float a = k * 2.399f, d = 3f + (k * 37 % 100) / 8f;
                CineKit.Prim(PrimitiveType.Sphere, r, new Vector3(Mathf.Cos(a) * d, 0.5f + (k * 13 % 40) / 10f, Mathf.Sin(a) * d + 4f), Vector3.one * 0.05f, new Color(1.5f, 1.3f, 0.8f), "Mote", glow: true);
            }
            // the gate: two stone pillars and an arch of glowing blocks around a bright portal plane
            for (int k = -1; k <= 1; k += 2)
            {
                CineKit.Prim(PrimitiveType.Cube, r, new Vector3(k * 1.5f, 1.6f, 4f), new Vector3(0.5f, 3.2f, 0.6f), CinePalette.Stone, "GatePillar");
                CineKit.Prim(PrimitiveType.Cube, r, new Vector3(k * 1.5f, 3.3f, 4f), new Vector3(0.7f, 0.2f, 0.8f), CinePalette.Gilt, "GateCap", smooth: 0.6f);
            }
            for (int k = 0; k <= 10; k++)
            {
                float a = Mathf.PI * k / 10f;
                CineKit.Prim(PrimitiveType.Cube, r, new Vector3(Mathf.Cos(a) * 1.5f, 3.4f + Mathf.Sin(a) * 1.1f, 4f), new Vector3(0.35f, 0.35f, 0.6f), CinePalette.Glow, "ArchStone", new Vector3(0, 0, a * Mathf.Rad2Deg), glow: true);
            }
            g.Portal = CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, 1.9f, 4f), new Vector3(2.5f, 3.8f, 0.05f), new Color(2.2f, 2.0f, 1.6f), "Portal", glow: true);
            g.Light = CineKit.PointLight(r, new Vector3(0, 2f, 3.2f), new Color(1f, 0.92f, 0.75f), 12f, 3.5f);
            return g;
        }

        // ------------------------------------------------------------------ classroom (stand-in for the 3D scan)
        public sealed class Room { public Transform Root, Cabinet; public Dictionary<string, Transform> Seats = new Dictionary<string, Transform>(); }

        public static Room Classroom(Transform parent)
        {
            var room = new Room { Root = TryPrefab("Classroom", parent) };
            if (room.Root != null)
            {
                var anchors = room.Root.Find("SeatAnchors");
                if (anchors != null) foreach (Transform a in anchors) room.Seats[a.name] = a;
                room.Cabinet = room.Root.Find("Cabinet");
                return room;
            }
            var r = room.Root = CineKit.Node("Classroom", parent, new Vector3(-40, 0, 0));
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, -0.05f, 0), new Vector3(10, 0.1f, 9), CinePalette.WoodFloor, "Floor", smooth: 0.35f);
            for (int k = 0; k < 10; k++) CineKit.Prim(PrimitiveType.Cube, r, new Vector3(-4.5f + k, 0.001f, 0), new Vector3(0.02f, 0.1f, 9), CinePalette.Hex("8A6646"), "Plank");
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, 1.6f, 4.5f), new Vector3(10, 3.2f, 0.2f), CinePalette.Cream, "FrontWall");
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, 1.6f, -4.5f), new Vector3(10, 3.2f, 0.2f), CinePalette.Cream, "BackWall");
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(-5f, 1.6f, 0), new Vector3(0.2f, 3.2f, 9), CinePalette.Cream, "WallL");
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(5f, 1.6f, 0), new Vector3(0.2f, 3.2f, 9), CinePalette.Cream, "WallR");
            CineKit.Prim(PrimitiveType.Cube, r, new Vector3(0, 1.6f, 4.38f), new Vector3(4.2f, 1.3f, 0.04f), CinePalette.Board, "Blackboard");
            var chalk = new GameObject("Chalk").AddComponent<TextMeshPro>();
            chalk.transform.SetParent(r, false); chalk.transform.localPosition = new Vector3(0, 1.75f, 4.33f); chalk.transform.localEulerAngles = new Vector3(0, 180, 0);
            chalk.font = Tensei.Cabinet.Pane.UiKit.Regular; chalk.fontSize = 3.2f; chalk.color = new Color(0.92f, 0.94f, 0.9f); chalk.alignment = TextAlignmentOptions.Center;
            chalk.rectTransform.sizeDelta = new Vector2(4, 1); chalk.text = "ようこそ　ゲーム科へ";
            for (int k = 0; k < 3; k++) CineKit.Prim(PrimitiveType.Cube, r, new Vector3(4.88f, 1.9f, -3f + k * 2.6f), new Vector3(0.04f, 1.4f, 1.8f), new Color(1.3f, 1.25f, 1.1f), "Window", glow: true);
            // desks: rows A–E (front→back) × columns 1–6
            for (int row = 0; row < 5; row++)
                for (int col = 0; col < 6; col++)
                {
                    string label = $"{(char)('A' + row)}-{col + 1}";
                    var p = new Vector3(-3.4f + col * 1.36f, 0, 2.4f - row * 1.3f);
                    var d = CineKit.Node("Desk_" + label, r, p);
                    CineKit.Prim(PrimitiveType.Cube, d, new Vector3(0, 0.7f, 0.25f), new Vector3(0.9f, 0.05f, 0.55f), CinePalette.WoodDesk, "Top", smooth: 0.4f);
                    foreach (var o in new[] { new Vector3(-0.4f, 0.35f, 0.02f), new Vector3(0.4f, 0.35f, 0.02f), new Vector3(-0.4f, 0.35f, 0.48f), new Vector3(0.4f, 0.35f, 0.48f) })
                        CineKit.Prim(PrimitiveType.Cube, d, o, new Vector3(0.04f, 0.7f, 0.04f), CinePalette.Metal, "Leg");
                    CineKit.Prim(PrimitiveType.Cube, d, new Vector3(0, 0.42f, -0.25f), new Vector3(0.42f, 0.04f, 0.4f), CinePalette.WoodDesk, "Chair");
                    CineKit.Prim(PrimitiveType.Cube, d, new Vector3(0, 0.68f, -0.46f), new Vector3(0.42f, 0.5f, 0.04f), CinePalette.WoodDesk, "ChairBack");
                    var seat = CineKit.Node(label, d, new Vector3(0, 0.0f, -0.18f));
                    room.Seats[label] = seat;
                }
            room.Cabinet = Cabinet(r, new Vector3(-3.9f, 0, -3.7f));
            CineKit.PointLight(r, new Vector3(0, 2.9f, 0), new Color(1f, 0.95f, 0.86f), 9f, 1.6f);
            return room;
        }

        /// <summary>The cabinet itself, powered off, in the classroom corner (spec 3.10 last sentence).</summary>
        static Transform Cabinet(Transform parent, Vector3 pos)
        {
            var c = CineKit.Node("Cabinet", parent, pos, new Vector3(0, -30, 0));
            CineKit.Prim(PrimitiveType.Cube, c, new Vector3(0, 0.4f, 0), new Vector3(1.2f, 0.8f, 0.72f), CinePalette.Hex("3A3F4A"), "Body");
            CineKit.Prim(PrimitiveType.Cube, c, new Vector3(0, 0.82f, 0), new Vector3(1.14f, 0.03f, 0.66f), CinePalette.Hex("0C0E12"), "DarkScreen", smooth: 0.95f);
            CineKit.Prim(PrimitiveType.Cube, c, new Vector3(0.52f, 1.15f, -0.3f), new Vector3(0.04f, 0.7f, 0.04f), CinePalette.Metal, "Arm");
            CineKit.Prim(PrimitiveType.Cube, c, new Vector3(0.3f, 1.5f, -0.3f), new Vector3(0.5f, 0.04f, 0.04f), CinePalette.Metal, "ArmTop");
            CineKit.Prim(PrimitiveType.Cube, c, new Vector3(0.05f, 1.48f, -0.3f), new Vector3(0.08f, 0.05f, 0.08f), CinePalette.Shadow, "Camera");
            return c;
        }
    }
}
