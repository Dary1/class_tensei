using System.Globalization;

namespace Tensei.Server.Infra;

/// <summary>Injected time source. Every schedule and "day" uses JST (Asia/Tokyo = UTC+9, no DST).</summary>
public interface IClock
{
    DateTimeOffset Now { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset Now => DateTimeOffset.UtcNow;
}

/// <summary>Settable clock for tests and the dev-only `/api/admin/clock` endpoint.</summary>
public sealed class FakeClock : IClock
{
    readonly object _gate = new();
    DateTimeOffset _now;
    public FakeClock(DateTimeOffset start) => _now = start;
    public DateTimeOffset Now { get { lock (_gate) return _now; } }
    public void Set(DateTimeOffset t) { lock (_gate) _now = t; }
    public void Advance(TimeSpan d) { lock (_gate) _now = _now + d; }
}

/// <summary>
/// Switchable clock: the real clock unless a fake time was set (dev mode only). Lets the dev instance
/// run the semester simulation without a restart.
/// </summary>
public sealed class SwitchableClock : IClock
{
    readonly IClock _real;
    FakeClock? _fake;
    public SwitchableClock(IClock real) => _real = real;
    public DateTimeOffset Now => _fake?.Now ?? _real.Now;
    public bool IsFake => _fake != null;
    public void SetFake(DateTimeOffset t) { if (_fake == null) _fake = new FakeClock(t); else _fake.Set(t); }
    public void Advance(TimeSpan d) { if (_fake == null) _fake = new FakeClock(_real.Now); _fake.Advance(d); }
    public void Reset() => _fake = null;
}

public static class Jst
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(9);

    public static DateTimeOffset ToJst(DateTimeOffset t) => t.ToOffset(Offset);
    public static DateOnly Date(DateTimeOffset t) => DateOnly.FromDateTime(ToJst(t).DateTime);
    public static TimeOnly TimeOfDay(DateTimeOffset t) => TimeOnly.FromDateTime(ToJst(t).DateTime);
    /// <summary>ISO weekday 1 = Monday … 7 = Sunday.</summary>
    public static int IsoWeekday(DateOnly d) => d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;
    public static DateTimeOffset At(DateOnly d, TimeOnly t) => new(d.ToDateTime(t), Offset);
    /// <summary>"2027-04-12T12:00:00+09:00" — the protocol and DB format (sortable: all rows share the offset).</summary>
    public static string Iso(DateTimeOffset t) => ToJst(t).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    public static string DateStr(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static DateOnly ParseDate(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static DateTimeOffset Parse(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);
    public static TimeOnly ParseTime(string s) => TimeOnly.ParseExact(s, ["HH:mm:ss", "HH:mm"], CultureInfo.InvariantCulture);
    /// <summary>Monday of the ISO week containing d.</summary>
    public static DateOnly WeekStart(DateOnly d) => d.AddDays(1 - IsoWeekday(d));
    public static string Display(DateTimeOffset t) => ToJst(t).ToString("M/d(ddd) HH:mm", new CultureInfo("ja-JP"));
    public static string DisplayDate(DateOnly d) => d.ToString("M/d(ddd)", new CultureInfo("ja-JP"));
}
