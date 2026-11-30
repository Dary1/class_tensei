using System.Text.Json;
using System.Text.Json.Nodes;
using Tensei.Server.Data;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Avatars;

/// <summary>
/// The private avatar store (REQ-0014 decision 4): `&lt;state&gt;/avatars/&lt;id&gt;.vrm` + `&lt;id&gt;.report.json` in the
/// server state dir — never the class-visible repo. Files are imported by the teacher (CLI `avatar import`, VRoid Hub
/// fetch) after validation; the cabinet gets an avatar only when consent and the licence policy allow class display.
/// </summary>
public sealed class AvatarStore(TenseiOptions o, StudentService students)
{
    public string Dir => Path.Combine(o.StatePath, "avatars");
    public string VrmPath(string id) => Path.Combine(Dir, id + ".vrm");
    public string ReportPath(string id) => Path.Combine(Dir, id + ".report.json");
    /// <summary>REQ-0019: VRMs of the extra pieces (not students) — same privacy rules, own folder.</summary>
    public string ExtraDir => Path.Combine(Dir, "extra");
    public string ExtraVrmPath(string id) => Path.Combine(ExtraDir, id + ".vrm");
    public string ExtraReportPath(string id) => Path.Combine(ExtraDir, id + ".report.json");

    /// <summary>Validates and stores the VRM of an extra piece. There is no student consent flag: the teacher states
    /// that the piece may be printed (self-made or licensed); the meta policy is evaluated with consent.</summary>
    public ImportResult ImportExtra(string id, byte[] bytes, string fileName, bool selfMade = true)
    {
        var rep = VrmInspector.Inspect(bytes, fileName);
        var uses = AvatarPolicy.Evaluate(rep.Meta, consent: true, selfMade, publicConsent: false);
        var json = AvatarPolicy.ToJson(rep, uses, selfMade, false, AvatarPolicy.Credit(rep.Meta, selfMade, id));
        json["extra_unit"] = id;
        if (!rep.Ok) return new(false, rep, json);
        Directory.CreateDirectory(ExtraDir);
        TryChmod(Dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        TryChmod(ExtraDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        AtomicWrite(ExtraVrmPath(id), bytes);
        json["imported_at"] = DateTimeOffset.UtcNow.ToString("o");
        AtomicWrite(ExtraReportPath(id), System.Text.Encoding.UTF8.GetBytes(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
        return new(true, rep, json);
    }

    public JsonObject? ExtraReport(string id)
    {
        var f = ExtraReportPath(id);
        if (!File.Exists(f)) return null;
        try { return JsonNode.Parse(File.ReadAllText(f))?.AsObject(); } catch (JsonException) { return null; }
    }

    public void RemoveExtra(string id)
    {
        foreach (var f in new[] { ExtraVrmPath(id), ExtraReportPath(id) }) if (File.Exists(f)) File.Delete(f);
    }

    /// <summary>Null when the file looks like a usable glTF binary, else a Japanese reason (REQ-0019 D4).</summary>
    public static string? Unusable(string path)
    {
        try
        {
            if (!File.Exists(path)) return "VRMファイルがありません（サーバーの保存場所から消えています）";
            using var f = File.OpenRead(path);
            var head = new byte[12];
            if (f.Read(head, 0, 12) < 12 || head[0] != (byte)'g' || head[1] != (byte)'l' || head[2] != (byte)'T' || head[3] != (byte)'F')
                return "VRMファイルが壊れています（VRM/glTF の形式ではありません）";
            if (BitConverter.ToUInt32(head, 8) > f.Length) return "VRMファイルが途中で切れています";
            return null;
        }
        catch (IOException) { return "VRMファイルを読めません"; }
        catch (UnauthorizedAccessException) { return "VRMファイルを読む権限がありません"; }
    }

    public sealed record ImportResult(bool Stored, VrmReport Report, JsonObject Json);

    /// <summary>Validates and (if valid) stores the VRM for a student. A rejected file is never stored.</summary>
    public ImportResult Import(string studentId, byte[] bytes, string fileName, bool selfMade = true, bool publicConsent = false)
    {
        var s = students.Get(studentId) ?? throw new ArgumentException($"生徒 {studentId} が登録されていません。");
        var rep = VrmInspector.Inspect(bytes, fileName);
        var json = Evaluate(rep, s, selfMade, publicConsent);
        if (!rep.Ok) return new(false, rep, json);
        Directory.CreateDirectory(Dir);
        TryChmod(Dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        AtomicWrite(VrmPath(studentId), bytes);
        json["imported_at"] = DateTimeOffset.UtcNow.ToString("o");
        AtomicWrite(ReportPath(studentId), System.Text.Encoding.UTF8.GetBytes(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
        return new(true, rep, json);
    }

    public JsonObject Evaluate(VrmReport rep, StudentRow s, bool selfMade, bool publicConsent)
    {
        var uses = AvatarPolicy.Evaluate(rep.Meta, s.AvatarConsent != 0, selfMade, publicConsent);
        var credit = AvatarPolicy.Credit(rep.Meta, selfMade, StudentService.DisplayName(s, s.Id));
        var json = AvatarPolicy.ToJson(rep, uses, selfMade, publicConsent, credit);
        json["student_id"] = s.Id;
        return json;
    }

    /// <summary>The stored report re-evaluated against the current consent flag (consent can be withdrawn).</summary>
    public JsonObject? Report(string id)
    {
        var f = ReportPath(id);
        if (!File.Exists(f) || !File.Exists(VrmPath(id))) return null;
        JsonObject? j;
        try { j = JsonNode.Parse(File.ReadAllText(f))?.AsObject(); } catch (JsonException) { return null; }
        if (j == null || students.Get(id) is not { } st) return j;
        // consent can be given or withdrawn after the import: re-evaluate the uses from the stored meta
        var m = MetaFrom(j["meta"] as JsonObject);
        bool self = j["self_made"]?.GetValue<bool>() ?? true, pub = j["public_consent"]?.GetValue<bool>() ?? false;
        var uses = AvatarPolicy.Evaluate(m, st.AvatarConsent != 0, self, pub);
        j["uses"] = new JsonObject(uses.Select(u => new KeyValuePair<string, JsonNode?>(u.Use, new JsonObject
        {
            ["verdict"] = u.Verdict.ToString().ToLowerInvariant(), ["reason"] = u.Reason,
        })));
        return j;
    }

    static VrmMeta MetaFrom(JsonObject? m)
    {
        if (m == null) return new VrmMeta();
        string? S(string k) => m[k] is JsonValue v && v.TryGetValue<string>(out var x) ? x : null;
        bool B(string k) => m[k] is JsonValue v && v.TryGetValue<bool>(out var x) && x;
        return new VrmMeta
        {
            Present = true, Name = S("name"), Version = S("version"),
            Authors = (m["authors"] as JsonArray ?? []).Select(a => a?.ToString() ?? "").Where(a => a.Length > 0).ToList(),
            AvatarPermission = S("avatar_permission") ?? "onlyAuthor", CommercialUsage = S("commercial_usage") ?? "personalNonProfit",
            CreditNotation = S("credit_notation") ?? "required", Redistribution = B("redistribution"), Modification = S("modification") ?? "prohibited",
            Violent = B("violent"), Sexual = B("sexual"), PoliticalOrReligious = B("political_religious"), AntisocialOrHate = B("antisocial_hate"),
            HasThumbnail = B("thumbnail"),
        };
    }

    /// <summary>Whether the cabinet may show this student's VRM (consent now + stored policy for class display).</summary>
    public bool CabinetAllowed(StudentRow s)
    {
        if (s.AvatarConsent == 0) return false;
        var r = Report(s.Id);
        var v = r?["uses"]?[AvatarPolicy.ClassDisplay]?["verdict"]?.GetValue<string>();
        return r?["ok"]?.GetValue<bool>() == true && (v == "allowed" || v == "warn");
    }

    /// <summary>End-roll credit (only for avatars the cabinet shows). Self-made: the display name, never meta authors.</summary>
    public string? Credit(StudentRow s, string displayName)
    {
        if (!CabinetAllowed(s)) return null;
        var r = Report(s.Id)!;
        if (r["credit"] == null) return null;
        bool self = r["self_made"]?.GetValue<bool>() ?? true;
        if (self) return $"アバター：{displayName}（VRoid Studio）";
        return r["credit"]!.GetValue<string>();
    }

    public bool Remove(string id)
    {
        bool any = false;
        foreach (var f in new[] { VrmPath(id), ReportPath(id) }) if (File.Exists(f)) { File.Delete(f); any = true; }
        return any;
    }

    static void AtomicWrite(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, data);
        TryChmod(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, true);
    }

    static void TryChmod(string p, UnixFileMode m)
    {
        if (!OperatingSystem.IsWindows()) try { File.SetUnixFileMode(p, m); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Human-readable Japanese report for the CLI / admin page.</summary>
    public static string Text(JsonObject j)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"ファイル: {j["file"]}（{j["size_mb"]} MB, VRM {j["vrm_version"]}）");
        sb.AppendLine(j["ok"]!.GetValue<bool>() ? "判定: 取り込み可" : "判定: 取り込めません");
        foreach (var e in j["errors"]!.AsArray()) sb.AppendLine("  エラー: " + e);
        foreach (var w in j["warnings"]!.AsArray()) sb.AppendLine("  注意: " + w);
        sb.AppendLine($"三角形 {j["triangles"]:N0} / マテリアル {j["materials"]} / テクスチャ {j["textures"]}（最大 {j["texture_max_px"]} px, 約 {j["texture_mb"]} MB）/ 揺れ物ジョイント {j["spring_joints"]}");
        var m = j["meta"]!;
        sb.AppendLine($"meta: 名前「{m["name"]}」 作者 {string.Join("・", m["authors"]!.AsArray().Select(x => x!.ToString()))}（先生のみ表示。筐体には送りません）");
        sb.AppendLine($"  アバター利用 {m["avatar_permission"]} / 商用 {m["commercial_usage"]} / クレジット {m["credit_notation"]} / 再配布 {(m["redistribution"]!.GetValue<bool>() ? "可" : "不可")} / 改変 {m["modification"]}");
        sb.AppendLine($"本人作成: {(j["self_made"]!.GetValue<bool>() ? "はい" : "いいえ（第三者のモデル）")} / 公開の同意: {(j["public_consent"]!.GetValue<bool>() ? "あり" : "なし")}");
        foreach (var kv in j["uses"]!.AsObject())
        {
            var v = kv.Value!["verdict"]!.GetValue<string>();
            string mark = v == "allowed" ? "可" : v == "warn" ? "要確認" : "不可";
            sb.AppendLine($"  {AvatarPolicy.UseJa[kv.Key]}: {mark} — {kv.Value!["reason"]}");
        }
        if (j["credit"] != null) sb.AppendLine("エンドロールのクレジット: " + j["credit"]);
        return sb.ToString();
    }
}
