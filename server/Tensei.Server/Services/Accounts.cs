using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Tensei.Server.Data;
using Tensei.Server.Infra;

namespace Tensei.Server.Services;

/// <summary>Login codes (40-server §2): 8 chars of an unambiguous alphabet, shown as XXXX-XXXX.
/// Stored only as a PasswordHasher hash plus an HMAC lookup index (keyed with a server-local key).</summary>
public sealed class LoginCodes
{
    public const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
    readonly byte[] _key;
    static readonly PasswordHasher<string> Hasher = new();

    public LoginCodes(TenseiOptions o)
    {
        var dir = Path.Combine(o.StatePath, "keys");
        Directory.CreateDirectory(dir);
        var f = Path.Combine(dir, "code_index.key");
        if (!File.Exists(f))
        {
            File.WriteAllBytes(f, RandomNumberGenerator.GetBytes(32));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        _key = File.ReadAllBytes(f);
    }

    public static string Generate()
    {
        var sb = new StringBuilder(8);
        for (var i = 0; i < 8; i++) sb.Append(Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]);
        return sb.ToString();
    }

    public static string Format(string code) => code.Length == 8 ? $"{code[..4]}-{code[4..]}" : code;

    /// <summary>Uppercase, drop separators and spaces; full-width ASCII is folded too (phones).</summary>
    public static string Normalize(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var s = input.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        return Regex.Replace(s, "[^0-9A-Z]", "");
    }

    public static bool WellFormed(string normalized) =>
        normalized.Length == 8 && normalized.All(ch => Alphabet.Contains(ch));

    public string Index(string normalized)
    {
        using var h = new HMACSHA256(_key);
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(normalized)))[..32].ToLowerInvariant();
    }

    public static string Hash(string normalized) => Hasher.HashPassword("tensei", normalized);
    public static bool Verify(string hash, string normalized) =>
        Hasher.VerifyHashedPassword("tensei", hash, normalized) != PasswordVerificationResult.Failed;
}

public sealed record StudentInput(string Id, string Nickname, string? Reading, int MarkerId, bool NamePublic,
    bool AvatarConsent, string? SeatLabel, double? SeatX, double? SeatY);

public sealed class StudentService(Db db, LoginCodes codes, IClock clock, AuditService audit, RulesProvider rules)
{
    public static readonly Regex IdRe = new("^[a-z][a-z0-9_]{1,19}$");

    public List<StudentRow> All(bool activeOnly = false) => db.Q(c => c.Query<StudentRow>(
        activeOnly ? "SELECT * FROM students WHERE active=1 ORDER BY id" : "SELECT * FROM students ORDER BY id").ToList());

    public StudentRow? Get(string id) => db.Q(c => c.QuerySingleOrDefault<StudentRow>("SELECT * FROM students WHERE id=@id", new { id }));

    /// <summary>Creates a student and returns the plain login code (shown once, never stored).</summary>
    public string Create(StudentInput s, string actor)
    {
        Validate(s);
        var code = LoginCodes.Generate();
        db.Tx((c, tx) =>
        {
            c.Execute("""
                INSERT INTO students(id,nickname,nickname_reading,marker_id,login_code_hash,login_code_index,name_public,avatar_consent,
                  seat_label,seat_x,seat_y,active,created_at)
                VALUES(@Id,@Nickname,@Reading,@MarkerId,@hash,@idx,@np,@ac,@SeatLabel,@SeatX,@SeatY,1,@now)
                """, new { s.Id, s.Nickname, s.Reading, s.MarkerId, hash = LoginCodes.Hash(code), idx = codes.Index(code),
                np = s.NamePublic ? 1 : 0, ac = s.AvatarConsent ? 1 : 0, s.SeatLabel, s.SeatX, s.SeatY, now = Jst.Iso(clock.Now) }, tx);
            c.Execute("INSERT INTO gold_ledger(student_id,delta,reason,ref,created_at) VALUES(@id,@d,'start',NULL,@now)",
                new { id = s.Id, d = rules.Economy().StartGold, now = Jst.Iso(clock.Now) }, tx);
        });
        audit.Log(actor, "student.create", new { s.Id, s.MarkerId });
        return code;
    }

    public void Update(StudentInput s, string actor)
    {
        Validate(s);
        var n = db.Q(c => c.Execute("""
            UPDATE students SET nickname=@Nickname, nickname_reading=@Reading, marker_id=@MarkerId, name_public=@np, avatar_consent=@ac,
              seat_label=@SeatLabel, seat_x=@SeatX, seat_y=@SeatY WHERE id=@Id
            """, new { s.Id, s.Nickname, s.Reading, s.MarkerId, np = s.NamePublic ? 1 : 0, ac = s.AvatarConsent ? 1 : 0, s.SeatLabel, s.SeatX, s.SeatY }));
        if (n == 0) throw new KeyNotFoundException(s.Id);
        audit.Log(actor, "student.update", new { s.Id, s.MarkerId });
    }

    public void SetActive(string id, bool active, string actor)
    {
        db.Q(c => c.Execute("UPDATE students SET active=@a, auth_epoch=auth_epoch+1 WHERE id=@id", new { id, a = active ? 1 : 0 }));
        audit.Log(actor, active ? "student.activate" : "student.deactivate", new { id });
    }

    /// <summary>New code; existing sessions of that student are invalidated (auth_epoch).</summary>
    public string RegenerateCode(string id, string actor)
    {
        var code = LoginCodes.Generate();
        var n = db.Q(c => c.Execute("UPDATE students SET login_code_hash=@h, login_code_index=@i, auth_epoch=auth_epoch+1 WHERE id=@id",
            new { id, h = LoginCodes.Hash(code), i = codes.Index(code) }));
        if (n == 0) throw new KeyNotFoundException(id);
        audit.Log(actor, "student.code_regenerated", new { id });
        return code;
    }

    public StudentRow? FindByCode(string? input)
    {
        var norm = LoginCodes.Normalize(input);
        if (!LoginCodes.WellFormed(norm)) return null;
        var row = db.Q(c => c.QuerySingleOrDefault<(string Id, string Hash)>(
            "SELECT id, login_code_hash AS hash FROM students WHERE login_code_index=@i AND active=1", new { i = codes.Index(norm) }));
        if (row.Id == null || !LoginCodes.Verify(row.Hash, norm)) return null;
        return Get(row.Id);
    }

    void Validate(StudentInput s)
    {
        if (!IdRe.IsMatch(s.Id)) throw new ArgumentException("IDは小文字ローマ字で始まる2〜20文字（英小文字・数字・_）です");
        if (string.IsNullOrWhiteSpace(s.Nickname) || s.Nickname.Length > 16) throw new ArgumentException("ニックネームは1〜16文字です");
        if (s.Reading is { Length: > 32 }) throw new ArgumentException("よみは32文字までです");
        if (s.MarkerId is < 0 or > 49) throw new ArgumentException("マーカーIDは0〜49です");
        var clash = db.Q(c => c.ExecuteScalar<string?>("SELECT id FROM students WHERE marker_id=@m AND id<>@id", new { m = s.MarkerId, id = s.Id }));
        if (clash != null) throw new ArgumentException($"マーカーID {s.MarkerId} は {clash} が使っています");
        var extra = db.Q(c => c.ExecuteScalar<string?>("SELECT id FROM prism_units WHERE marker_id=@m", new { m = s.MarkerId }));
        if (extra != null) throw new ArgumentException($"マーカーID {s.MarkerId} は追加の駒 {extra} が使っています（駒の印刷）");
        if (db.Q(c => c.ExecuteScalar<long>("SELECT COUNT(*) FROM prism_units WHERE id=@id", new { id = s.Id })) > 0)
            throw new ArgumentException($"ID {s.Id} は追加の駒が使っています");
    }

    public static string DisplayName(StudentRow s, string? unitName) =>
        s.NamePublic == 1 ? s.Nickname : (unitName ?? "勇者");
}

public sealed class TeacherService(Db db, AuditService audit)
{
    static readonly PasswordHasher<string> Hasher = new();

    public bool HasPassword => db.Q(c => c.ExecuteScalar<long>("SELECT COUNT(*) FROM teacher")) > 0;

    public void SetPassword(string password, string? displayName = null)
    {
        if (password.Length < 12) throw new ArgumentException("password must be at least 12 characters");
        db.Q(c => c.Execute("""
            INSERT INTO teacher(id,display_name,password_hash) VALUES(1,@d,@h)
            ON CONFLICT(id) DO UPDATE SET password_hash=excluded.password_hash, display_name=COALESCE(excluded.display_name, teacher.display_name)
            """, new { d = displayName, h = Hasher.HashPassword("teacher", password) }));
        audit.Log("cli", "teacher.set_password");
    }

    public string DisplayName => db.Q(c => c.ExecuteScalar<string?>("SELECT display_name FROM teacher WHERE id=1")) ?? "先生";

    public bool Verify(string? password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        var h = db.Q(c => c.ExecuteScalar<string?>("SELECT password_hash FROM teacher WHERE id=1"));
        return h != null && Hasher.VerifyHashedPassword("teacher", h, password) != PasswordVerificationResult.Failed;
    }
}
