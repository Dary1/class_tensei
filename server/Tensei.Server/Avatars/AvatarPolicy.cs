using System.Text.Json.Nodes;

namespace Tensei.Server.Avatars;

public enum UseVerdict { Allowed, Warn, Blocked }

/// <summary>One evaluated use of an avatar (class display, piece print, public video).</summary>
public sealed record UseDecision(string Use, UseVerdict Verdict, string Reason);

/// <summary>
/// Licence policy of REQ-0014 decision 5 (spec 1.5 consent, 1.6 public video, 2.2 lesson 1). Inputs: the VRM meta, the
/// student's avatar consent (DB flag), whether the avatar is self-made (the student is the author — confirmed by the
/// teacher at import) and whether the student consented to publication (public video). Output per use plus the
/// end-roll credit line. Meta authors are never used for a self-made avatar's credit (they may be a real name, 1.4).
/// </summary>
public static class AvatarPolicy
{
    public const string ClassDisplay = "class_display", PiecePrint = "piece_print", PublicVideo = "public_video";
    public static readonly Dictionary<string, string> UseJa = new()
    {
        [ClassDisplay] = "授業での表示（筐体・オープニング・エンディング）", [PiecePrint] = "駒の印刷", [PublicVideo] = "公開動画",
    };

    public static List<UseDecision> Evaluate(VrmMeta meta, bool consent, bool selfMade, bool publicConsent)
    {
        var r = new List<UseDecision>();
        if (!consent)
        {
            foreach (var u in new[] { ClassDisplay, PiecePrint, PublicVideo })
                r.Add(new(u, UseVerdict.Blocked, "本人のアバター利用の同意がありません（仕様1.5）。シルエットで表示します。"));
            return r;
        }
        if (!meta.Present)
        {
            foreach (var u in new[] { ClassDisplay, PiecePrint, PublicVideo })
                r.Add(new(u, UseVerdict.Blocked, "ライセンス情報（meta）がありません。"));
            return r;
        }
        if (selfMade)
        {
            // the student is the author and licenses the class by consent; restrictive meta is informational
            var notes = Restrictions(meta);
            string why = notes.Count == 0 ? "本人作成・同意あり" : "本人作成・同意あり（VRMの利用条件は第三者向け：" + string.Join("、", notes) + "）";
            r.Add(new(ClassDisplay, UseVerdict.Allowed, why));
            r.Add(new(PiecePrint, UseVerdict.Allowed, why));
            r.Add(publicConsent
                ? new(PublicVideo, notes.Count == 0 ? UseVerdict.Allowed : UseVerdict.Warn, publicConsent && notes.Count == 0 ? "本人作成・公開の同意あり" : "本人作成・公開の同意あり。VRMの利用条件が公開を制限しているため、本人に書き出し設定の変更か、動画での利用の確認をしてください")
                : new(PublicVideo, UseVerdict.Blocked, "公開の同意が確認されていません（仕様1.5・1.6）。動画ではシルエットにします。"));
            return r;
        }
        // third-party model: its meta governs
        bool everyone = meta.AvatarPermission == "everyone";
        bool corp = meta.CommercialUsage == "corporation";
        if (!everyone)
        {
            string why = meta.AvatarPermission == "onlySeparatelyLicensedPerson"
                ? "作者が個別に許可した人だけが使えるモデルです。作者からの許可を確認するまで使えません。"
                : "作者本人だけが使えるモデルです（avatarPermission: onlyAuthor）。";
            r.Add(new(ClassDisplay, UseVerdict.Blocked, why));
            r.Add(new(PiecePrint, UseVerdict.Blocked, why));
            r.Add(new(PublicVideo, UseVerdict.Blocked, why));
            return r;
        }
        r.Add(new(ClassDisplay, corp ? UseVerdict.Allowed : UseVerdict.Warn,
            corp ? "第三者のモデル・誰でも利用可・法人利用可" : "第三者のモデル・誰でも利用可。学校での利用が「個人の非営利」の範囲か先生が確認してください"));
        r.Add(new(PiecePrint, corp ? UseVerdict.Allowed : UseVerdict.Warn, corp ? "第三者のモデル・誰でも利用可・法人利用可" : "学校での利用の範囲を確認してください"));
        r.Add(!publicConsent ? new(PublicVideo, UseVerdict.Blocked, "公開の同意が確認されていません。")
            : corp ? new(PublicVideo, UseVerdict.Allowed, "誰でも利用可・法人利用可")
            : new(PublicVideo, UseVerdict.Blocked, "公開動画は法人（学校）の利用になるため、commercialUsage が corporation のモデルだけ使えます。"));
        return r;
    }

    static List<string> Restrictions(VrmMeta m)
    {
        var n = new List<string>();
        if (m.AvatarPermission != "everyone") n.Add(m.AvatarPermission == "onlyAuthor" ? "作者のみ利用可" : "個別許可のみ");
        if (m.CommercialUsage != "corporation") n.Add(m.CommercialUsage == "personalNonProfit" ? "個人の非営利のみ" : "法人利用不可");
        if (!m.Redistribution) n.Add("再配布不可");
        if (m.Modification == "prohibited") n.Add("改変不可");
        return n;
    }

    /// <summary>End-roll credit line (null when not required).</summary>
    public static string? Credit(VrmMeta meta, bool selfMade, string displayName)
    {
        if (!meta.Present) return null;
        if (selfMade) return meta.CreditNotation == "required" ? $"アバター：{displayName}（VRoid Studio）" : null;
        string who = meta.Authors.Count > 0 ? string.Join("・", meta.Authors) : "作者不明";
        return meta.CreditNotation == "required" ? $"アバター「{meta.Name ?? "（無題）"}」作：{who}（{displayName} が使用）" : null;
    }

    public static JsonObject ToJson(VrmReport r, List<UseDecision> uses, bool selfMade, bool publicConsent, string? credit) => new()
    {
        ["format"] = "tensei-avatar-report/1",
        ["file"] = r.File, ["size_mb"] = Math.Round(r.SizeBytes / 1048576.0, 2), ["vrm_version"] = r.Version, ["spec_version"] = r.SpecVersion,
        ["ok"] = r.Ok, ["errors"] = new JsonArray(r.Errors.Select(e => (JsonNode)e).ToArray()), ["warnings"] = new JsonArray(r.Warnings.Select(e => (JsonNode)e).ToArray()),
        ["triangles"] = r.Triangles, ["vertices"] = r.Vertices, ["materials"] = r.Materials, ["textures"] = r.Textures,
        ["texture_max_px"] = r.TextureMaxSide, ["texture_mb"] = r.TextureMb, ["spring_joints"] = r.SpringJoints,
        ["humanoid_bones"] = r.Bones.Count, ["blink"] = r.HasBlink, ["look_at"] = r.LookAtType,
        ["self_made"] = selfMade, ["public_consent"] = publicConsent,
        ["meta"] = new JsonObject
        {
            ["name"] = r.Meta.Name, ["version"] = r.Meta.Version,
            ["authors"] = new JsonArray(r.Meta.Authors.Select(a => (JsonNode)a).ToArray()),
            ["copyright"] = r.Meta.CopyrightInformation, ["license_url"] = r.Meta.LicenseUrl, ["other_license_url"] = r.Meta.OtherLicenseUrl,
            ["avatar_permission"] = r.Meta.AvatarPermission, ["commercial_usage"] = r.Meta.CommercialUsage, ["credit_notation"] = r.Meta.CreditNotation,
            ["redistribution"] = r.Meta.Redistribution, ["modification"] = r.Meta.Modification,
            ["violent"] = r.Meta.Violent, ["sexual"] = r.Meta.Sexual, ["political_religious"] = r.Meta.PoliticalOrReligious, ["antisocial_hate"] = r.Meta.AntisocialOrHate,
            ["thumbnail"] = r.Meta.HasThumbnail,
        },
        ["uses"] = new JsonObject(uses.Select(u => new KeyValuePair<string, JsonNode?>(u.Use, new JsonObject
        {
            ["verdict"] = u.Verdict.ToString().ToLowerInvariant(), ["reason"] = u.Reason,
        }))),
        ["credit"] = credit,
    };
}
