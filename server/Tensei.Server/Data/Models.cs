namespace Tensei.Server.Data;

// Row types (Dapper maps snake_case columns). Only nickname-level personal data exists (spec 1.4, 4.8).

public sealed class StudentRow
{
    public string Id { get; set; } = "";
    public string Nickname { get; set; } = "";
    public string? NicknameReading { get; set; }
    public long MarkerId { get; set; }
    public long NamePublic { get; set; } = 1;
    public long AvatarConsent { get; set; }
    public string? SeatLabel { get; set; }
    public double? SeatX { get; set; }
    public double? SeatY { get; set; }
    public long Active { get; set; } = 1;
    public string CreatedAt { get; set; } = "";
    public long AuthEpoch { get; set; }
}

public sealed class GameRow
{
    public string? StartedAt { get; set; }
    public string? CurrentStage { get; set; }
    public long ConsecutiveLosses { get; set; }
    public string? ClearedAt { get; set; }
    public long Paused { get; set; }
    public string? Season { get; set; }
    public bool Started => StartedAt != null;
    public bool Cleared => ClearedAt != null;
}

public sealed class DayRow
{
    public string Date { get; set; } = "";
    public string Status { get; set; } = "";
    public string? StageId { get; set; }
    public long? WaveId { get; set; }
    public string? Note { get; set; }
    public string? Phase { get; set; }
    public long Attempts { get; set; }
    public string? FirstAttemptAt { get; set; }
    public string? NextAttemptAt { get; set; }
    public string? Deadline { get; set; }
    public string? ScanId { get; set; }
    public string? ErrorCode { get; set; }
    public string? UpdatedAt { get; set; }
}

public sealed class WaveRow
{
    public long Id { get; set; }
    public string Date { get; set; } = "";
    public string StageId { get; set; } = "";
    public string? StageSha256 { get; set; }
    public string? BundleSha256 { get; set; }
    public string? Outcome { get; set; }
    public long TempleHp { get; set; }
    public long EndTick { get; set; }
    public string? FinalHash { get; set; }
    public long SimMs { get; set; }
    public string? MvpId { get; set; }
    public string? CreatedAt { get; set; }
    public string? PublishedAt { get; set; }
    public long? UnityHashOk { get; set; }
    public long? FallbackUsed { get; set; }
}

public sealed class RevisionRow
{
    public long Id { get; set; }
    public string StudentId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? CommitSha { get; set; }
    public string? TreeId { get; set; }
    public string Status { get; set; } = "";
    public string? IngestedAt { get; set; }
    public string? ApprovedAt { get; set; }
    public long? SessionId { get; set; }
    public string? Error { get; set; }
    public string? SpecJson { get; set; }
}

public sealed class UnitStatRow
{
    public long WaveId { get; set; }
    public string StudentId { get; set; } = "";
    public long Damage { get; set; }
    public long Healing { get; set; }
    public long Shield { get; set; }
    public long Taken { get; set; }
    public long Kills { get; set; }
    public long Downs { get; set; }
    public long Casts { get; set; }
    public long LuaErrors { get; set; }
    public long MvpScore { get; set; }
}

public sealed class LedgerRow
{
    public long Id { get; set; }
    public string StudentId { get; set; } = "";
    public long Delta { get; set; }
    public string Reason { get; set; } = "";
    public string? Ref { get; set; }
    public string CreatedAt { get; set; } = "";
}

public sealed class AnnouncementRow
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? PayloadJson { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? ShowUntil { get; set; }
}

public sealed class ScanRow
{
    public long Id { get; set; }
    public string Date { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? StartedAt { get; set; }
    public string? FinishedAt { get; set; }
    public long? Ok { get; set; }
    public string? ErrorCode { get; set; }
    public string? ResultJson { get; set; }
    public string? ScanId { get; set; }
}

public sealed class AuditRow
{
    public long Id { get; set; }
    public string At { get; set; } = "";
    public string Actor { get; set; } = "";
    public string Action { get; set; } = "";
    public string? DetailJson { get; set; }
}
