using System.Text.RegularExpressions;
using Dapper;
using Tensei.Server.Avatars;
using Tensei.Server.Data;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Prism;

public sealed class PrismUnitRow
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public long MarkerId { get; set; }
    public string? Note { get; set; }
    public string CreatedAt { get; set; } = "";
}

/// <summary>
/// REQ-0019 D2: extra pieces of this instance (spare/test pieces) outside the class roster — printed from /admin/prism
/// only. Not students: no login, no content, no vote, not in scans, waves or the simulation. Their marker ids never
/// collide with a student's (checked here and in StudentService).
/// </summary>
public sealed class PrismUnitStore(Db db, AvatarStore avatars, AuditService audit)
{
    static readonly Regex IdRe = new("^[a-z][a-z0-9_]{1,19}$");

    public List<PrismUnitRow> All() => db.Q(c => c.Query<PrismUnitRow>(
        "SELECT id, display_name AS DisplayName, marker_id AS MarkerId, note, created_at AS CreatedAt FROM prism_units ORDER BY marker_id").ToList());

    public PrismUnitRow? Get(string id) => All().FirstOrDefault(u => u.Id == id);

    public void Add(string id, int markerId, string displayName, string? note, string actor)
    {
        if (!IdRe.IsMatch(id)) throw new ArgumentException("IDは小文字ローマ字で始まる2〜20文字（英小文字・数字・_）です");
        if (markerId is < 0 or > 49) throw new ArgumentException("マーカーIDは0〜49です");
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 16) throw new ArgumentException("表示名は1〜16文字です");
        var st = db.Q(c => c.ExecuteScalar<string?>("SELECT id FROM students WHERE id=@id OR marker_id=@m LIMIT 1", new { id, m = markerId }));
        if (st != null) throw new ArgumentException($"生徒 {st} がこのIDかマーカー番号 {markerId} を使っています（生徒と重ならない番号にしてください）");
        var ex = db.Q(c => c.ExecuteScalar<string?>("SELECT id FROM prism_units WHERE marker_id=@m AND id<>@id", new { id, m = markerId }));
        if (ex != null) throw new ArgumentException($"マーカー番号 {markerId} は追加の駒 {ex} が使っています");
        db.Q(c => c.Execute("""
            INSERT INTO prism_units(id, display_name, marker_id, note, created_at) VALUES(@id, @displayName, @markerId, @note, @now)
            ON CONFLICT(id) DO UPDATE SET display_name=excluded.display_name, marker_id=excluded.marker_id, note=excluded.note
            """, new { id, displayName = displayName.Trim(), markerId, note, now = DateTimeOffset.UtcNow.ToString("o") }));
        audit.Log(actor, "prism.unit.add", new { id, markerId });
    }

    public bool Remove(string id, string actor)
    {
        var n = db.Q(c => c.Execute("DELETE FROM prism_units WHERE id=@id", new { id }));
        avatars.RemoveExtra(id);
        audit.Log(actor, "prism.unit.remove", new { id });
        return n > 0;
    }
}

/// <summary>`dotnet Tensei.Server.dll prism-unit …` (wrapper: tools/avatars/import_vrm.sh unit-*). Japanese output;
/// exit 0 ok, 2 usage, 3 rejected.</summary>
public static class PrismUnitCli
{
    public static int Run(IServiceProvider sp, string[] a)
    {
        var store = sp.GetRequiredService<PrismUnitStore>();
        var avatars = sp.GetRequiredService<AvatarStore>();
        bool third = a.Contains("--third-party");
        var pos = a.Skip(2).Where(x => !x.StartsWith("--")).ToList();
        try
        {
            switch (a.Length > 1 ? a[1] : "")
            {
                case "add" when pos.Count is 3 or 4 && int.TryParse(pos[1], out var marker):
                    store.Add(pos[0], marker, pos[2], null, "teacher-cli");
                    Console.WriteLine($"追加の駒 {pos[0]}（マーカー {marker}、{pos[2]}）を登録しました。");
                    return pos.Count == 4 ? Avatar(avatars, pos[0], pos[3], !third) : 0;
                case "avatar" when pos.Count == 2:
                    if (store.Get(pos[0]) == null) { Console.WriteLine($"追加の駒 {pos[0]} はありません。先に add してください。"); return 3; }
                    return Avatar(avatars, pos[0], pos[1], !third);
                case "remove" when pos.Count == 1:
                    Console.WriteLine(store.Remove(pos[0], "teacher-cli") ? "削除しました（VRMも消しました）。" : "ありませんでした。");
                    return 0;
                case "list":
                    foreach (var u in store.All())
                        Console.WriteLine($"{u.MarkerId,2}  {u.Id,-20} {u.DisplayName}  {(File.Exists(avatars.ExtraVrmPath(u.Id)) ? "VRMあり" : "VRMなし（代わりの人形）")}");
                    return 0;
                default:
                    Console.WriteLine("使い方: prism-unit add <id> <マーカー番号> <表示名> [<file.vrm>] [--third-party] | avatar <id> <file.vrm> | remove <id> | list");
                    return 2;
            }
        }
        catch (ArgumentException e) { Console.WriteLine(e.Message); return 3; }
    }

    static int Avatar(AvatarStore avatars, string id, string file, bool selfMade)
    {
        var r = avatars.ImportExtra(id, File.ReadAllBytes(file), Path.GetFileName(file), selfMade);
        Console.Write(AvatarStore.Text(r.Json));
        Console.WriteLine(r.Stored ? "VRMを取り込みました（サーバーの保存場所だけ。リポジトリには入りません）。" : "取り込みませんでした。");
        return r.Stored ? 0 : 3;
    }
}
