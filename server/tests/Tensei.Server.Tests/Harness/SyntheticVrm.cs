using System.Text;
using System.Text.Json.Nodes;
using Tensei.Server.Avatars;

namespace Tensei.Server.Tests;

/// <summary>Synthetic VRMs built in code (no avatar assets in the repo) — shared by the server tests and the E2E
/// (REQ-0014, moved here in REQ-0019). They pass the inspector; they are not renderable models.</summary>
public static class SyntheticVrm
{
    static readonly string[] AllBones = VrmInspector.RequiredBones.Concat(VrmInspector.PoseBones).ToArray();

    public static byte[] Glb(JsonObject json, byte[]? bin = null)
    {
        var j = Encoding.UTF8.GetBytes(json.ToJsonString());
        int jp = (j.Length + 3) & ~3; bin ??= []; int bp = (bin.Length + 3) & ~3;
        var o = new byte[12 + 8 + jp + 8 + bp];
        Encoding.ASCII.GetBytes("glTF").CopyTo(o, 0); BitConverter.GetBytes(2).CopyTo(o, 4); BitConverter.GetBytes(o.Length).CopyTo(o, 8);
        BitConverter.GetBytes(jp).CopyTo(o, 12); Encoding.ASCII.GetBytes("JSON").CopyTo(o, 16); j.CopyTo(o, 20);
        for (int i = j.Length; i < jp; i++) o[20 + i] = 0x20;
        BitConverter.GetBytes(bp).CopyTo(o, 20 + jp); Encoding.ASCII.GetBytes("BIN\0").CopyTo(o, 24 + jp); bin.CopyTo(o, 28 + jp);
        return o;
    }

    public static byte[] Png(int w, int h)
    {
        var b = new byte[33];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(b, 0);
        b[16] = (byte)(w >> 24); b[17] = (byte)(w >> 16); b[18] = (byte)(w >> 8); b[19] = (byte)w;
        b[20] = (byte)(h >> 24); b[21] = (byte)(h >> 16); b[22] = (byte)(h >> 8); b[23] = (byte)h;
        return b;
    }

    public static byte[] Vrm10(Action<JsonObject>? meta = null, IEnumerable<string>? bones = null, long tris = 30000, int texSide = 2048)
    {
        var m = new JsonObject
        {
            ["name"] = "Test", ["authors"] = new JsonArray("Real Name Example"), ["licenseUrl"] = "https://vrm.dev/licenses/1.0/",
            ["avatarPermission"] = "onlyAuthor", ["commercialUsage"] = "personalNonProfit", ["creditNotation"] = "required",
            ["allowRedistribution"] = false, ["modification"] = "prohibited", ["thumbnailImage"] = 0,
        };
        meta?.Invoke(m);
        var hb = new JsonObject();
        int n = 0;
        foreach (var b in bones ?? AllBones) hb[b] = new JsonObject { ["node"] = n++ };
        var png = Png(texSide, texSide);
        return Glb(new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["extensionsUsed"] = new JsonArray("VRMC_vrm"),
            ["extensions"] = new JsonObject
            {
                ["VRMC_vrm"] = new JsonObject
                {
                    ["specVersion"] = "1.0", ["meta"] = m, ["humanoid"] = new JsonObject { ["humanBones"] = hb },
                    ["expressions"] = new JsonObject { ["preset"] = new JsonObject { ["blink"] = new JsonObject() } },
                },
                ["VRMC_springBone"] = new JsonObject { ["springs"] = new JsonArray(new JsonObject { ["joints"] = new JsonArray(new JsonObject(), new JsonObject()) }) },
            },
            ["accessors"] = new JsonArray(new JsonObject { ["count"] = tris * 3 }, new JsonObject { ["count"] = tris }),
            ["meshes"] = new JsonArray(new JsonObject { ["primitives"] = new JsonArray(new JsonObject { ["indices"] = 0, ["attributes"] = new JsonObject { ["POSITION"] = 1 } }) }),
            ["materials"] = new JsonArray(new JsonObject()),
            ["bufferViews"] = new JsonArray(new JsonObject { ["buffer"] = 0, ["byteOffset"] = 0, ["byteLength"] = png.Length }),
            ["images"] = new JsonArray(new JsonObject { ["bufferView"] = 0, ["mimeType"] = "image/png" }),
        }, png);
    }

}
