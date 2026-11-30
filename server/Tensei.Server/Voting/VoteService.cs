using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Cabinet;
using Tensei.Server.Data;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Voting;

public sealed class VoteSessionRow
{
    public long Id { get; set; }
    public string Kind { get; set; } = "";
    public string? Title { get; set; }
    public string Status { get; set; } = "";
    public long Provisional { get; set; }
    public string? CreatedAt { get; set; }
    public string? AppliedAt { get; set; }
    public long? RepresentRequestId { get; set; }
}

public sealed class VoteItemRow
{
    public long Id { get; set; }
    public long SessionId { get; set; }
    public long Ord { get; set; }
    public string SubjectId { get; set; } = "";
    public string Measure { get; set; } = "";
    public long? RevisionId { get; set; }
    public long NeedsApproval { get; set; }
    public string Status { get; set; } = "";
    public long Round { get; set; } = 1;
    public long? ResultLevel { get; set; }
    public long? ResultApproved { get; set; }
    public long? VotesCounted { get; set; }
    public string? OpenedAt { get; set; }
    public string? ClosedAt { get; set; }
}

public sealed class VoteException(string m) : Exception(m);

/// <summary>Voting sessions (40-server §6): presentation (provisional), 調整パッチ回 (final), re-presentation (final + approvals).</summary>
public sealed class VoteService(Db db, IClock clock, Catalog catalog, StudentService students, AuditService audit, CabinetHub hub,
    ContentStore content)
{
    public static readonly Dictionary<string, string> KindJa = new() { ["presentation"] = "発表会", ["patch"] = "調整パッチ回", ["represent"] = "再発表" };
    public static string MeasureJa(string m) => m == "cooldown" ? "クールダウン" : "値段";

    public List<VoteSessionRow> Sessions() => db.Q(c => c.Query<VoteSessionRow>("SELECT * FROM vote_sessions ORDER BY id DESC").ToList());
    public VoteSessionRow? Session(long id) => db.Q(c => c.QuerySingleOrDefault<VoteSessionRow>("SELECT * FROM vote_sessions WHERE id=@id", new { id }));
    public List<VoteItemRow> Items(long sessionId) => db.Q(c => c.Query<VoteItemRow>("SELECT * FROM vote_items WHERE session_id=@sessionId ORDER BY ord", new { sessionId }).ToList());
    public VoteItemRow? Item(long id) => db.Q(c => c.QuerySingleOrDefault<VoteItemRow>("SELECT * FROM vote_items WHERE id=@id", new { id }));
    public VoteItemRow? OpenItem() => db.Q(c => c.QueryFirstOrDefault<VoteItemRow>(
        "SELECT i.* FROM vote_items i JOIN vote_sessions s ON s.id=i.session_id WHERE i.status='open' AND s.status='open' ORDER BY i.id LIMIT 1"));
    public VoteSessionRow? ActiveSession() => db.Q(c => c.QueryFirstOrDefault<VoteSessionRow>("SELECT * FROM vote_sessions WHERE status='open' ORDER BY id DESC LIMIT 1"));

    /// <summary>Creates a draft session with its items (40-server §6.1).</summary>
    public long CreateSession(string kind, string? title, string actor)
    {
        if (!KindJa.ContainsKey(kind)) throw new VoteException("種類が正しくありません");
        if (Sessions().Any(s => s.Status is "draft" or "open")) throw new VoteException("進行中の投票セッションがあります（適用か中止をしてください）");
        long? requestId = null;
        if (kind == "represent")
        {
            requestId = db.Q(c => c.ExecuteScalar<long?>("SELECT id FROM represent_requests WHERE closed_at IS NULL ORDER BY id DESC LIMIT 1"));
            if (requestId == null) throw new VoteException("再発表の依頼がありません（同じステージで3連敗すると開きます）");
        }
        var items = new List<(string Sid, string Measure, long? Rev, bool Approval)>();
        foreach (var s in students.All(activeOnly: true))
        {
            var au = catalog.Approved(s.Id, "unit"); var pu = catalog.Pending(s.Id, "unit");
            var ai = catalog.Approved(s.Id, "item"); var pi = catalog.Pending(s.Id, "item");
            switch (kind)
            {
                case "presentation":
                    // first revisions: approval + provisional level; students already approved are voted again provisionally only if pending
                    if (au == null && pu != null) items.Add((s.Id, "cooldown", pu.RevisionId, true));
                    if (ai == null && pi != null) items.Add((s.Id, "price", pi.RevisionId, true));
                    break;
                case "patch":
                    if (au != null) items.Add((s.Id, "cooldown", au.RevisionId, false));
                    if (ai != null) items.Add((s.Id, "price", ai.RevisionId, false));
                    break;
                case "represent":
                    // everyone re-presents the skill (spec 2.3); a pending unit rework is approved in the same item
                    if (pu != null) items.Add((s.Id, "cooldown", pu.RevisionId, true));
                    else if (au != null) items.Add((s.Id, "cooldown", au.RevisionId, false));
                    if (pi != null) items.Add((s.Id, "price", pi.RevisionId, true));
                    break;
            }
        }
        if (items.Count == 0) throw new VoteException(kind == "presentation" ? "承認待ちの提出がありません（先にコンテンツを取り込んでください）" : "投票する対象がありません");
        var now = Jst.Iso(clock.Now);
        var id = db.Tx((c, tx) =>
        {
            var sid = c.ExecuteScalar<long>("""
                INSERT INTO vote_sessions(kind,title,status,provisional,created_at,represent_request_id) VALUES(@kind,@title,'draft',@p,@now,@requestId);
                SELECT last_insert_rowid();
                """, new { kind, title = string.IsNullOrWhiteSpace(title) ? KindJa[kind] : title.Trim(), p = kind == "presentation" ? 1 : 0, now, requestId }, tx);
            var ord = 0;
            foreach (var it in items)
                c.Execute("INSERT INTO vote_items(session_id,ord,subject_id,measure,revision_id,needs_approval,status,round) VALUES(@sid,@ord,@s,@m,@r,@a,'pending',1)",
                    new { sid, ord = ++ord, s = it.Sid, m = it.Measure, r = it.Rev, a = it.Approval ? 1 : 0 }, tx);
            if (requestId != null) c.Execute("UPDATE represent_requests SET session_id=@sid WHERE id=@requestId", new { sid, requestId }, tx);
            return sid;
        });
        audit.Log(actor, "vote.session_create", new { id, kind, items = items.Count });
        return id;
    }

    public async Task OpenAsync(long itemId, string actor)
    {
        var it = Item(itemId) ?? throw new VoteException("項目がありません");
        var s = Session(it.SessionId)!;
        if (s.Status is "applied" or "cancelled") throw new VoteException("このセッションは終了しています");
        if (it.Status != "pending") throw new VoteException("この項目はもう開きました（再投票を使ってください）");
        if (OpenItem() is { } other && other.Id != itemId) throw new VoteException("ほかの項目が投票中です。先に締め切ってください");
        db.Q(c => c.Execute("""
            UPDATE vote_sessions SET status='open' WHERE id=@sid AND status='draft';
            UPDATE vote_items SET status='open', opened_at=@now WHERE id=@itemId;
            """, new { sid = it.SessionId, now = Jst.Iso(clock.Now), itemId }));
        audit.Log(actor, "vote.open", new { itemId, it.SubjectId, it.Measure });
        await ShowAsync(itemId);
    }

    public async Task CloseAsync(long itemId, string actor)
    {
        var it = Item(itemId) ?? throw new VoteException("項目がありません");
        if (it.Status != "open") throw new VoteException("投票中ではありません");
        var t = Tally(it);
        db.Q(c => c.Execute("UPDATE vote_items SET status='closed', closed_at=@now, result_level=@lv, result_approved=@ap, votes_counted=@n WHERE id=@itemId",
            new { now = Jst.Iso(clock.Now), lv = t.Level, ap = it.NeedsApproval == 1 ? (t.Approved ? 1 : 0) : (int?)null, n = t.Count, itemId }));
        audit.Log(actor, "vote.close", new { itemId, level = t.Level, approved = it.NeedsApproval == 1 ? t.Approved : (bool?)null, votes = t.Count });
        await ShowAsync(itemId);
    }

    /// <summary>Teacher-forced revote (spec 3.8): round + 1, earlier rounds kept for audit but ignored.</summary>
    public async Task RevoteAsync(long itemId, string actor)
    {
        var it = Item(itemId) ?? throw new VoteException("項目がありません");
        if (it.Status != "closed") throw new VoteException("締め切った項目だけ再投票できます");
        if (Session(it.SessionId)!.Status != "open") throw new VoteException("このセッションは終了しています");
        if (OpenItem() is { } other && other.Id != itemId) throw new VoteException("ほかの項目が投票中です");
        db.Q(c => c.Execute("UPDATE vote_items SET status='open', round=round+1, result_level=NULL, result_approved=NULL, votes_counted=NULL, opened_at=@now, closed_at=NULL WHERE id=@itemId",
            new { now = Jst.Iso(clock.Now), itemId }));
        audit.Log(actor, "vote.revote", new { itemId, round = it.Round + 1 });
        await ShowAsync(itemId);
    }

    public async Task HideAsync(string actor)
    {
        await hub.SendAsync("vote_hide", new JsonObject());
        audit.Log(actor, "vote.hide");
    }

    /// <summary>Applies a session (40-server §6.2.6): levels, approvals, represent request closure.</summary>
    public async Task<string> ApplyAsync(long sessionId, string actor)
    {
        var s = Session(sessionId) ?? throw new VoteException("セッションがありません");
        if (s.Status is "applied" or "cancelled") throw new VoteException("このセッションは終了しています");
        var items = Items(sessionId);
        if (items.Any(i => i.Status != "closed")) throw new VoteException("まだ締め切っていない項目があります");
        var now = Jst.Iso(clock.Now);
        int levels = 0, approved = 0, rejected = 0;
        db.Tx((c, tx) =>
        {
            foreach (var it in items)
            {
                var approvalOk = true;
                if (it.NeedsApproval == 1 && it.RevisionId != null)
                {
                    approvalOk = it.ResultApproved == 1;
                    if (approvalOk)
                    {
                        var kind = c.ExecuteScalar<string>("SELECT kind FROM revisions WHERE id=@r", new { r = it.RevisionId }, tx);
                        c.Execute("UPDATE revisions SET status='superseded' WHERE student_id=@s AND kind=@kind AND status='approved'", new { s = it.SubjectId, kind }, tx);
                        c.Execute("UPDATE revisions SET status='approved', approved_at=@now, session_id=@sessionId WHERE id=@r", new { now, sessionId, r = it.RevisionId }, tx);
                        approved++;
                    }
                    else rejected++;
                }
                // a rejected rework keeps the old revision and its old level (the voted level was for the new card)
                if (approvalOk && it.ResultLevel != null)
                {
                    c.Execute("""
                        INSERT INTO levels(student_id,measure,level,provisional,session_id,set_at) VALUES(@s,@m,@lv,@p,@sessionId,@now)
                        ON CONFLICT(student_id,measure) DO UPDATE SET level=excluded.level, provisional=excluded.provisional, session_id=excluded.session_id, set_at=excluded.set_at
                        """, new { s = it.SubjectId, m = it.Measure, lv = it.ResultLevel, p = s.Provisional, sessionId, now }, tx);
                    levels++;
                }
            }
            c.Execute("UPDATE vote_sessions SET status='applied', applied_at=@now WHERE id=@sessionId", new { now, sessionId }, tx);
            if (s.Kind == "represent" && s.RepresentRequestId != null)
            {
                c.Execute("UPDATE represent_requests SET closed_at=@now, session_id=@sessionId WHERE id=@r", new { now, sessionId, r = s.RepresentRequestId }, tx);
                c.Execute("UPDATE game SET consecutive_losses=0 WHERE id=1", transaction: tx);
            }
        });
        audit.Log(actor, "vote.apply", new { sessionId, levels, approved, rejected });
        await hub.SendAsync("vote_hide", new JsonObject());
        return $"適用しました：数値 {levels} 件、承認 {approved} 件、不承認 {rejected} 件（次のスキャンから反映）";
    }

    public string Cancel(long sessionId, string actor)
    {
        var s = Session(sessionId) ?? throw new VoteException("セッションがありません");
        if (s.Status is "applied" or "cancelled") throw new VoteException("このセッションは終了しています");
        db.Q(c => c.Execute("UPDATE vote_sessions SET status='cancelled' WHERE id=@sessionId; UPDATE vote_items SET status='closed' WHERE session_id=@sessionId AND status='open';",
            new { sessionId }));
        if (s.RepresentRequestId != null) db.Q(c => c.Execute("UPDATE represent_requests SET session_id=NULL WHERE id=@r", new { r = s.RepresentRequestId }));
        audit.Log(actor, "vote.cancel", new { sessionId });
        return "中止しました";
    }

    // ---------------------------------------------------------------- voting by students

    public int Eligible(VoteItemRow it) => students.All(activeOnly: true).Count(s => s.Id != it.SubjectId);

    /// <summary>POST /api/vote/{itemId}: the author can never vote on their own item (spec 3.8).</summary>
    public async Task CastAsync(string voter, long itemId, int level, bool? approve)
    {
        var it = Item(itemId) ?? throw new VoteException("項目がありません");
        if (it.Status != "open") throw new VoteException("投票は締め切られています");
        if (it.SubjectId == voter) throw new VoteException("自分の作品には投票できません");
        var st = students.Get(voter);
        if (st == null || st.Active != 1) throw new VoteException("投票できません");
        if (level is < 1 or > 10) throw new VoteException("1〜10 で選んでください");
        if (it.NeedsApproval == 0) approve = null;
        db.Q(c => c.Execute("""
            INSERT INTO votes(item_id,round,voter_id,level,approve,cast_at) VALUES(@itemId,@round,@voter,@level,@ap,@now)
            ON CONFLICT(item_id,round,voter_id) DO UPDATE SET level=excluded.level, approve=excluded.approve, cast_at=excluded.cast_at
            """, new { itemId, round = it.Round, voter, level, ap = approve == null ? (int?)null : approve.Value ? 1 : 0, now = Jst.Iso(clock.Now) }));
        await ShowAsync(itemId);
    }

    public (int? Level, bool? Approve)? MyVote(string voter, VoteItemRow it)
    {
        var r = db.Q(c => c.QuerySingleOrDefault<(long Level, long? Approve)?>("SELECT level, approve FROM votes WHERE item_id=@id AND round=@round AND voter_id=@voter",
            new { id = it.Id, round = it.Round, voter }));
        return r == null ? null : ((int)r.Value.Level, r.Value.Approve == null ? null : r.Value.Approve == 1);
    }

    public sealed record TallyResult(int Count, int? Level, bool Approved, int Yes, int No, int[] Histogram);

    /// <summary>Normalised votes of the current round (author and inactive voters never count), median, quorum, approval.</summary>
    public TallyResult Tally(VoteItemRow it)
    {
        var votes = db.Q(c => c.Query<(string Voter, long Level, long? Approve)>("""
            SELECT v.voter_id, v.level, v.approve FROM votes v JOIN students s ON s.id=v.voter_id
            WHERE v.item_id=@id AND v.round=@round AND s.active=1 AND v.voter_id<>@subject
            """, new { id = it.Id, round = it.Round, subject = it.SubjectId }).ToList());
        var norm = votes.Select(v => VoteMath.Normalize((int)v.Level, Breakpoints(it.SessionId, v.Voter, it.Measure))).ToList();
        var hist = new int[10];
        foreach (var n in norm) hist[Math.Clamp((n + 500) / 1000, 1, 10) - 1]++;
        int yes = votes.Count(v => v.Approve == 1), no = votes.Count(v => v.Approve == 0);
        return new TallyResult(votes.Count, VoteMath.Result(norm, Eligible(it)), VoteMath.Approved(yes, no), yes, no, hist);
    }

    // ---------------------------------------------------------------- calibration with the reference cards (§6.3)

    public static string CardKind(string measure, string anchor) => (measure == "cooldown" ? "skill_" : "item_") + anchor;

    /// <summary>Reference card spec from content/reference_cards (null when the teacher has not provided it).</summary>
    public ContentSpec? ReferenceCard(string measure, string anchor)
    {
        var head = content.Head();
        if (head == null) return null;
        var dir = "content/reference_cards/" + CardKind(measure, anchor);
        var kind = measure == "cooldown" ? "unit" : "item";
        var y = content.Show(head, $"{dir}/{kind}.yaml");
        if (y == null) return null;
        return new ContentSpec
        {
            Kind = kind, StudentId = "reference", IsDefault = false, Revision = "reference",
            Yaml = Yaml.ToJson(y) as JsonObject ?? new JsonObject(), Card = content.Show(head, $"{dir}/card.md") ?? "",
        };
    }

    public bool CalibrationAvailable(string measure) => new[] { "low", "mid", "high" }.All(a => ReferenceCard(measure, a) != null);

    public Dictionary<string, int> Calibration(long sessionId, string voter, string measure) => db.Q(c => c.Query<(string Anchor, long Level)>(
        "SELECT anchor, level FROM calibrations WHERE session_id=@sessionId AND voter_id=@voter AND measure=@measure", new { sessionId, voter, measure })
        .ToDictionary(x => x.Anchor, x => (int)x.Level));

    public void SetCalibration(long sessionId, string voter, string measure, string anchor, int level)
    {
        if (measure is not ("cooldown" or "price") || anchor is not ("low" or "mid" or "high") || level is < 1 or > 10) throw new VoteException("値が正しくありません");
        if (Session(sessionId) is not { Status: "draft" or "open" }) throw new VoteException("このセッションは終了しています");
        db.Q(c => c.Execute("""
            INSERT INTO calibrations(session_id,voter_id,measure,anchor,level) VALUES(@sessionId,@voter,@measure,@anchor,@level)
            ON CONFLICT(session_id,voter_id,measure,anchor) DO UPDATE SET level=excluded.level
            """, new { sessionId, voter, measure, anchor, level }));
    }

    List<(int X, int Y)>? Breakpoints(long sessionId, string voter, string measure)
    {
        var cal = Calibration(sessionId, voter, measure);
        return VoteMath.Breakpoints(cal.TryGetValue("low", out var l) ? l : null, cal.TryGetValue("mid", out var m) ? m : null, cal.TryGetValue("high", out var h) ? h : null);
    }

    // ---------------------------------------------------------------- cabinet (vote_show / vote_hide)

    public JsonObject CabinetData(VoteItemRow it)
    {
        var st = students.Get(it.SubjectId);
        var spec = it.RevisionId is { } r ? catalog.Revision(r) : null;
        var name = st == null ? it.SubjectId : StudentService.DisplayName(st, catalog.FieldedUnit(st.Id).Name);
        var t = Tally(it);
        return new JsonObject
        {
            ["session_id"] = it.SessionId, ["item_id"] = it.Id, ["subject"] = name, ["measure"] = it.Measure,
            ["card_text"] = spec == null ? "" : catalog.RenderCardText(spec, name),
            ["votes_cast"] = t.Count, ["eligible"] = Eligible(it), ["phase"] = it.Status == "open" ? "open" : "closed",
            ["result_level"] = it.Status == "closed" ? it.ResultLevel : null,
        };
    }

    async Task ShowAsync(long itemId)
    {
        if (Item(itemId) is { } it) await hub.SendAsync("vote_show", CabinetData(it));
    }
}

/// <summary>Open vote: banner on the student home, blocks preview scans, re-sent to a reconnecting cabinet.</summary>
public sealed class VoteFeatureState(VoteService votes) : IHomeBanner, Game.IBusyState, ICabinetStateContributor
{
    public (string Title, string Sub, string Link)? Banner(string studentId) =>
        votes.ActiveSession() is { } s ? ($"{VoteService.KindJa[s.Kind]}の投票をしています", "タップして投票ページへ", "/vote") : null;

    public string? BusyReason() => votes.OpenItem() != null ? "投票中は使えません" : null;

    public async Task SendStateAsync(CabinetHub hub, CancellationToken ct)
    {
        if (votes.OpenItem() is { } it) await hub.SendAsync("vote_show", votes.CabinetData(it), ct);
    }
}
