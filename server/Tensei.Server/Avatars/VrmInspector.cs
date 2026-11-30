using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tensei.Server.Avatars;

/// <summary>
/// Reads a VRM (GLB) without a game engine and checks it for the class pipeline (REQ-0014 scope 5–6): VRM version
/// (1.0 native, 0.x migrated by UniVRM), size, polygon/texture budget, humanoid completeness and the licence meta
/// (0.x fields mapped conservatively to the VRM 1.0 vocabulary). Messages are Japanese (teacher-facing).
/// </summary>
public static class VrmInspector
{
    public const long MaxBytes = 60L * 1024 * 1024;                // 50-unity-client §8
    public const int TrianglesWarn = 100_000, TrianglesMax = 300_000;
    public const int TextureSideMax = 8192, TextureSideWarn = 4096;
    public const double TextureMbWarn = 400;                         // RGBA32 + mips, before the cabinet's class budget

    /// <summary>VRM 1.0 required humanoid bones (spec) — without them no pose can be retargeted.</summary>
    public static readonly string[] RequiredBones =
    [
        "hips", "spine", "head", "leftUpperArm", "leftLowerArm", "leftHand", "rightUpperArm", "rightLowerArm", "rightHand",
        "leftUpperLeg", "leftLowerLeg", "leftFoot", "rightUpperLeg", "rightLowerLeg", "rightFoot",
    ];
    /// <summary>Optional in VRM, used by the cinematic poses (bowing neck, chest, toes on the floor).</summary>
    public static readonly string[] PoseBones = ["chest", "neck", "leftToes", "rightToes"];

    public static VrmReport Inspect(string path) => Inspect(File.ReadAllBytes(path), Path.GetFileName(path));

    public static VrmReport Inspect(byte[] b, string name = "avatar.vrm")
    {
        var r = new VrmReport { File = name, SizeBytes = b.LongLength };
        if (b.LongLength > MaxBytes) r.Error($"ファイルが大きすぎます（{b.LongLength / 1048576.0:F1} MB、上限 {MaxBytes / 1048576} MB）。VRoid Studio の書き出しで「ポリゴン削減」「テクスチャ解像度を下げる」を使ってください。");
        if (b.Length < 20 || Encoding.ASCII.GetString(b, 0, 4) != "glTF")
        {
            r.Error("VRM ファイルではありません（GLB 形式ではない）。VRoid Studio の「エクスポート → VRMエクスポート」で書き出した .vrm を提出してください。");
            return r;
        }
        JsonObject json;
        int jsonLen = BitConverter.ToInt32(b, 12);
        try
        {
            if (BitConverter.ToUInt32(b, 4) != 2) r.Warn("glTF のバージョンが 2 ではありません。");
            if (jsonLen <= 0 || 20 + jsonLen > b.Length || Encoding.ASCII.GetString(b, 16, 4) != "JSON") throw new FormatException("JSON chunk");
            json = JsonNode.Parse(Encoding.UTF8.GetString(b, 20, jsonLen))!.AsObject();
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException)
        {
            r.Error("ファイルが壊れています（GLB の JSON を読めません）。もう一度書き出してください。");
            return r;
        }
        int binStart = 20 + jsonLen + 8;
        var ext = json["extensions"] as JsonObject;
        if (ext?["VRMC_vrm"] is JsonObject v1)
        {
            r.Version = "1.0";
            r.SpecVersion = v1["specVersion"]?.GetValue<string>();
            ReadMeta10(v1["meta"] as JsonObject, r);
            ReadBones(v1["humanoid"]?["humanBones"] as JsonObject, r);
            var exp = v1["expressions"]?["preset"] as JsonObject;
            r.HasBlink = exp?["blink"] != null;
            r.LookAtType = v1["lookAt"]?["type"]?.GetValue<string>();
            if (ext["VRMC_springBone"] is JsonObject sb)
                foreach (var s in sb["springs"] as JsonArray ?? []) r.SpringJoints += (s?["joints"] as JsonArray)?.Count ?? 0;
        }
        else if (ext?["VRM"] is JsonObject v0)
        {
            r.Version = "0.x";
            r.SpecVersion = v0["specVersion"]?.GetValue<string>() ?? "0.0";
            r.Warn("VRM 0.x です。読み込み時に VRM 1.0 へ自動変換して使います。可能なら VRoid Studio で「VRM 1.0」を選んで書き出し直してください（表情・揺れ物・ライセンス項目がより正確になります）。");
            ReadMeta0(v0["meta"] as JsonObject, r);
            var map = new JsonObject();
            foreach (var hb in v0["humanoid"]?["humanBones"] as JsonArray ?? [])
                if (hb?["bone"]?.GetValue<string>() is { } bone && hb["node"] != null) map[bone] = new JsonObject { ["node"] = hb["node"]!.GetValue<int>() };
            ReadBones(map, r);
            foreach (var g in v0["blendShapeMaster"]?["blendShapeGroups"] as JsonArray ?? [])
                if (string.Equals(g?["presetName"]?.GetValue<string>(), "blink", StringComparison.OrdinalIgnoreCase)) r.HasBlink = true;
            foreach (var g in v0["secondaryAnimation"]?["boneGroups"] as JsonArray ?? []) r.SpringJoints += (g?["bones"] as JsonArray)?.Count ?? 0;
        }
        else
        {
            r.Error("VRM の情報（VRMC_vrm / VRM 拡張）がありません。glTF/GLB ではなく VRoid Studio から VRM として書き出してください。");
            return r;
        }
        if (!r.HasBlink) r.Warn("まばたき（blink）の表情がありません。オープニングでまばたきしません。");
        // geometry
        var acc = json["accessors"] as JsonArray ?? [];
        foreach (var m in json["meshes"] as JsonArray ?? [])
            foreach (var p in m?["primitives"] as JsonArray ?? [])
            {
                int? ia = p?["indices"]?.GetValue<int>();
                int? pa = p?["attributes"]?["POSITION"]?.GetValue<int>();
                if (ia is int i && i < acc.Count) r.Triangles += (acc[i]?["count"]?.GetValue<long>() ?? 0) / 3;
                else if (pa is int q && q < acc.Count) r.Triangles += (acc[q]?["count"]?.GetValue<long>() ?? 0) / 3;
                if (pa is int pp && pp < acc.Count) r.Vertices += acc[pp]?["count"]?.GetValue<long>() ?? 0;
            }
        if (r.Triangles > TrianglesMax) r.Error($"ポリゴンが多すぎます（{r.Triangles:N0} 三角形、上限 {TrianglesMax:N0}）。VRoid Studio の書き出し設定で減らしてください。");
        else if (r.Triangles > TrianglesWarn) r.Warn($"ポリゴンが多めです（{r.Triangles:N0} 三角形）。25人分を同時に表示するので、書き出し時の削減をおすすめします。");
        r.Materials = (json["materials"] as JsonArray)?.Count ?? 0;
        // textures: read PNG/JPEG headers from the BIN chunk
        var views = json["bufferViews"] as JsonArray ?? [];
        foreach (var im in json["images"] as JsonArray ?? [])
        {
            r.Textures++;
            if (im?["bufferView"]?.GetValue<int>() is not int vi || vi >= views.Count) continue;
            long off = binStart + (views[vi]?["byteOffset"]?.GetValue<long>() ?? 0);
            var (w, h) = ImageSize(b, off);
            if (w <= 0) continue;
            r.TextureMaxSide = Math.Max(r.TextureMaxSide, Math.Max(w, h));
            r.TextureMb += w * (double)h * 4 * 4 / 3 / 1048576.0;
        }
        r.TextureMb = Math.Round(r.TextureMb, 1);
        if (r.TextureMaxSide > TextureSideMax) r.Error($"テクスチャが大きすぎます（最大 {r.TextureMaxSide} px、上限 {TextureSideMax} px）。");
        else if (r.TextureMaxSide > TextureSideWarn) r.Warn($"{r.TextureMaxSide} px のテクスチャがあります。筐体では自動で縮小します。");
        if (r.TextureMb > TextureMbWarn) r.Warn($"テクスチャの合計が大きめです（展開後 約{r.TextureMb:F0} MB）。筐体では 1024 px に縮小・圧縮して表示します。");
        return r;
    }

    static (int w, int h) ImageSize(byte[] b, long off)
    {
        if (off < 0 || off + 24 > b.LongLength) return (0, 0);
        int o = (int)off;
        if (b[o] == 0x89 && b[o + 1] == 'P' && b[o + 2] == 'N' && b[o + 3] == 'G')
            return ((b[o + 16] << 24) | (b[o + 17] << 16) | (b[o + 18] << 8) | b[o + 19], (b[o + 20] << 24) | (b[o + 21] << 16) | (b[o + 22] << 8) | b[o + 23]);
        if (b[o] == 0xFF && b[o + 1] == 0xD8)
        {
            int p = o + 2;
            while (p + 9 < b.Length && b[p] == 0xFF)
            {
                byte marker = b[p + 1];
                int len = (b[p + 2] << 8) | b[p + 3];
                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    return ((b[p + 7] << 8) | b[p + 8], (b[p + 5] << 8) | b[p + 6]);
                p += 2 + len;
            }
        }
        return (0, 0);
    }

    static void ReadBones(JsonObject? bones, VrmReport r)
    {
        if (bones == null) { r.Error("ヒューマノイドのボーン情報がありません。"); return; }
        foreach (var kv in bones) r.Bones.Add(kv.Key);
        var missing = RequiredBones.Where(x => !r.Bones.Contains(x)).ToList();
        if (missing.Count > 0) r.Error($"必須のボーンがありません：{string.Join(", ", missing)}。VRoid Studio 以外で編集した場合は、ヒューマノイド設定を確認してください。");
        var weak = PoseBones.Where(x => !r.Bones.Contains(x)).ToList();
        if (weak.Count > 0) r.Warn($"ポーズで使うボーンがありません（{string.Join(", ", weak)}）。ひざまずき・お辞儀が少し不自然になります。");
    }

    static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool B(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var x) && x;

    static void ReadMeta10(JsonObject? m, VrmReport r)
    {
        if (m == null) { r.Error("ライセンス情報（meta）がありません。VRoid Studio の書き出し画面で利用条件を設定してください。"); return; }
        var meta = r.Meta;
        meta.Present = true;
        meta.Name = S(m["name"]);
        meta.Version = S(m["version"]);
        meta.Authors = (m["authors"] as JsonArray ?? []).Select(S).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList();
        meta.CopyrightInformation = S(m["copyrightInformation"]);
        meta.ContactInformation = S(m["contactInformation"]);
        meta.LicenseUrl = S(m["licenseUrl"]);
        meta.OtherLicenseUrl = S(m["otherLicenseUrl"]);
        meta.AvatarPermission = S(m["avatarPermission"]) ?? "onlyAuthor";               // VRM 1.0 defaults
        meta.CommercialUsage = S(m["commercialUsage"]) ?? "personalNonProfit";
        meta.CreditNotation = S(m["creditNotation"]) ?? "required";
        meta.Redistribution = B(m["allowRedistribution"]);
        meta.Modification = S(m["modification"]) ?? "prohibited";
        meta.Violent = B(m["allowExcessivelyViolentUsage"]);
        meta.Sexual = B(m["allowExcessivelySexualUsage"]);
        meta.PoliticalOrReligious = B(m["allowPoliticalOrReligiousUsage"]);
        meta.AntisocialOrHate = B(m["allowAntisocialOrHateUsage"]);
        meta.HasThumbnail = m["thumbnailImage"] != null;
        if (meta.Authors.Count == 0) r.Warn("作者名（authors）が空です。");
        if (string.IsNullOrEmpty(meta.Name)) r.Warn("アバター名（name）が空です。");
    }

    /// <summary>VRM 0.x meta → VRM 1.0 vocabulary, conservatively (unknown = the more restrictive value).</summary>
    static void ReadMeta0(JsonObject? m, VrmReport r)
    {
        if (m == null) { r.Error("ライセンス情報（meta）がありません。"); return; }
        var meta = r.Meta;
        meta.Present = true;
        meta.Name = S(m["title"]);
        meta.Version = S(m["version"]);
        meta.Authors = S(m["author"]) is { Length: > 0 } a ? [a] : [];
        meta.ContactInformation = S(m["contactInformation"]);
        meta.OtherLicenseUrl = S(m["otherLicenseUrl"]);
        meta.AvatarPermission = S(m["allowedUserName"]) switch
        {
            "Everyone" => "everyone", "ExplicitlyLicensedPerson" => "onlySeparatelyLicensedPerson", _ => "onlyAuthor",
        };
        meta.Violent = S(m["violentUssageName"]) == "Allow";
        meta.Sexual = S(m["sexualUssageName"]) == "Allow";
        // 0.x has a single commercial flag: "Allow" does not say "corporations", so it maps to personalProfit
        meta.CommercialUsage = S(m["commercialUssageName"]) == "Allow" ? "personalProfit" : "personalNonProfit";
        string lic = S(m["licenseName"]) ?? "Other";
        meta.LicenseUrl = lic;
        meta.Redistribution = lic is "CC0" or "CC_BY" or "CC_BY_NC" or "CC_BY_SA" or "CC_BY_NC_SA" or "CC_BY_ND" or "CC_BY_NC_ND";
        meta.Modification = lic switch
        {
            "CC0" or "CC_BY" or "CC_BY_NC" or "CC_BY_SA" or "CC_BY_NC_SA" => "allowModificationRedistribution",
            _ => "prohibited",
        };
        meta.CreditNotation = lic == "CC0" ? "unnecessary" : "required";
        meta.PoliticalOrReligious = false;             // not expressible in 0.x → "not allowed"
        meta.AntisocialOrHate = false;
        meta.HasThumbnail = m["texture"] != null;
        if (lic == "Other") r.Warn("VRM 0.x のライセンスが「その他（Other）」です。otherLicenseUrl の条件を先生が確認してください。");
    }
}

public sealed class VrmMeta
{
    public bool Present { get; set; }
    public string? Name { get; set; }
    public string? Version { get; set; }
    public List<string> Authors { get; set; } = [];
    public string? CopyrightInformation { get; set; }
    public string? ContactInformation { get; set; }
    public string? LicenseUrl { get; set; }
    public string? OtherLicenseUrl { get; set; }
    public string AvatarPermission { get; set; } = "onlyAuthor";
    public string CommercialUsage { get; set; } = "personalNonProfit";
    public string CreditNotation { get; set; } = "required";
    public bool Redistribution { get; set; }
    public string Modification { get; set; } = "prohibited";
    public bool Violent { get; set; }
    public bool Sexual { get; set; }
    public bool PoliticalOrReligious { get; set; }
    public bool AntisocialOrHate { get; set; }
    public bool HasThumbnail { get; set; }
}

public sealed class VrmReport
{
    public string File { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? Version { get; set; }          // "1.0" | "0.x"
    public string? SpecVersion { get; set; }
    public VrmMeta Meta { get; set; } = new();
    public HashSet<string> Bones { get; set; } = [];
    public bool HasBlink { get; set; }
    public string? LookAtType { get; set; }
    public int SpringJoints { get; set; }
    public long Triangles { get; set; }
    public long Vertices { get; set; }
    public int Materials { get; set; }
    public int Textures { get; set; }
    public int TextureMaxSide { get; set; }
    public double TextureMb { get; set; }
    public List<string> Errors { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public bool Ok => Errors.Count == 0;
    public void Error(string m) => Errors.Add(m);
    public void Warn(string m) => Warnings.Add(m);
}
