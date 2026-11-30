using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Infra;
using Tensei.Server.Services;
using Tensei.Server.Voting;
using Xunit;

namespace Tensei.Server.Tests;

[Trait("Category", "Unit")]
public class VoteMathTests
{
    [Fact]
    public void Identity_when_not_calibrated_or_non_monotonic()
    {
        Assert.Null(VoteMath.Breakpoints(null, 5, 8));
        Assert.Null(VoteMath.Breakpoints(6, 5, 8));      // a_low ≥ a_mid
        Assert.Null(VoteMath.Breakpoints(5, 5, 8));
        Assert.Equal(7000, VoteMath.Normalize(7, null));
    }

    [Fact]
    public void Piecewise_linear_normalisation_through_the_anchors()
    {
        // a harsh voter rates the cards 4 / 7 / 9 → their 7 means "mid" (5), their 4 means "low" (2)
        var bp = VoteMath.Breakpoints(4, 7, 9)!;
        Assert.Equal(new (int, int)[] { (1, 1), (4, 2), (7, 5), (9, 8), (10, 10) }, bp);
        Assert.Equal(5000, VoteMath.Normalize(7, bp));
        Assert.Equal(2000, VoteMath.Normalize(4, bp));
        Assert.Equal(1333, VoteMath.Normalize(2, bp));     // 1 + 1/3
        Assert.Equal(3000, VoteMath.Normalize(5, bp));
        Assert.Equal(6500, VoteMath.Normalize(8, bp));
        Assert.Equal(10000, VoteMath.Normalize(10, bp));
        // anchors at the ends merge with (1,1)/(10,10) keeping the anchor
        var edge = VoteMath.Breakpoints(1, 5, 10)!;
        Assert.Equal(new (int, int)[] { (1, 2), (5, 5), (10, 8) }, edge);
        Assert.Equal(2000, VoteMath.Normalize(1, edge));
        Assert.Equal(8000, VoteMath.Normalize(10, edge));
    }

    [Fact]
    public void Normalisation_is_monotonic_for_every_valid_calibration()
    {
        for (var l = 1; l <= 10; l++)
            for (var m = 1; m <= 10; m++)
                for (var h = 1; h <= 10; h++)
                {
                    var bp = VoteMath.Breakpoints(l, m, h);
                    var prev = int.MinValue;
                    for (var raw = 1; raw <= 10; raw++)
                    {
                        var v = VoteMath.Normalize(raw, bp);
                        Assert.InRange(v, 1000, 10000);
                        Assert.True(v >= prev, $"{l}/{m}/{h} raw {raw}");
                        prev = v;
                    }
                }
    }

    [Fact]
    public void Median_quorum_and_rounding()
    {
        Assert.Equal(5, VoteMath.Result([5000, 4000, 9000, 5000, 6000], 24));
        Assert.Equal(6, VoteMath.Result([5000, 6000, 5000, 7000, 6000, 8000], 24));   // (6000+6000)/2
        Assert.Equal(6, VoteMath.Result([5000, 5000, 6000, 6000, 1000, 10000], 24)); // 5.5 → 6 (half up)
        Assert.Equal(5, VoteMath.Result([5000, 5000, 5499, 6000, 1000], 24));
        Assert.Null(VoteMath.Result([5000, 5000, 5000, 5000], 24));                    // quorum 5
        Assert.Equal(3, VoteMath.Result([3000, 3000], 2));                              // quorum = min(5, eligible)
        Assert.Null(VoteMath.Result([], 0));
        var rnd = new Random(7);
        for (var i = 0; i < 500; i++)
        {
            var vs = Enumerable.Range(0, rnd.Next(5, 25)).Select(_ => rnd.Next(1000, 10001)).ToList();
            var r = VoteMath.Result(vs, 24)!.Value;
            Assert.InRange(r, 1, 10);
            Assert.InRange(r, (vs.Min() + 500) / 1000 - 1, (vs.Max() + 500) / 1000 + 1);
        }
        Assert.True(VoteMath.Approved(3, 3));
        Assert.False(VoteMath.Approved(2, 3));
    }
}

[Trait("Category", "Integration")]
public class VotingTests
{
    static long AddPending(Db db, string sid, string kind, string name)
    {
        var spec = kind == "unit"
            ? """{"yaml":{"schema":1,"name":"@NAME","stats":{"hp":5,"atk":5,"range":5,"speed":5},"skill":{"name":"新スキル","params":{}}},"lua":"function cast(me) end","card":"# {{unit.name}}\n{{cooldown}}"}"""
            : """{"yaml":{"schema":1,"name":"@NAME","stats":{"atk":1},"hooks":[],"params":{}},"lua":"","card":"# {{item.name}} {{price}} 作：{{author}}"}""";
        spec = spec.Replace("@NAME", name);
        return db.Q(c => c.ExecuteScalar<long>("""
            INSERT INTO revisions(student_id,kind,commit_sha,tree_id,status,ingested_at,spec_json) VALUES(@sid,@kind,'beef000000000000000000000000000000000000',@t,'submitted','2027-04-12T09:00:00+09:00',@spec);
            SELECT last_insert_rowid();
            """, new { sid, kind, t = Guid.NewGuid().ToString("N"), spec }));
    }

    [Fact]
    public async Task Presentation_with_24_voters_author_rejection_revote_and_provisional_apply()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(25);
        AddPending(h.Db, ids[0], "unit", "氷の魔導士"); AddPending(h.Db, ids[0], "item", "疾風の靴");
        AddPending(h.Db, ids[1], "unit", "炎の騎士");
        var v = h.Get<VoteService>();
        var sid = v.CreateSession("presentation", null, "test");
        var items = v.Items(sid);
        Assert.Equal(3, items.Count);
        Assert.All(items, i => Assert.Equal(1, i.NeedsApproval));
        await using var cab = await h.ConnectCabinetAsync();
        var first = items.First(i => i.SubjectId == ids[0] && i.Measure == "cooldown");
        await v.OpenAsync(first.Id, "test");
        var show = await cab.WaitForAsync("vote_show", TimeSpan.FromSeconds(2));
        Assert.Equal(24, show["data"]!["eligible"]!.GetValue<int>());
        Assert.Equal("open", show["data"]!["phase"]!.GetValue<string>());
        // the author tries to vote: rejected by the server, through HTTP too
        await Assert.ThrowsAsync<VoteException>(() => v.CastAsync(ids[0], first.Id, 1, true));
        var authorBrowser = await h.LoginAsync(ids[0]);
        var tok = await ServerHarness.AntiforgeryTokenAsync(authorBrowser, "/vote");
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/vote/{first.Id}") { Content = JsonContent.Create(new { level = 1, approve = true }) };
        req.Headers.Add("RequestVerificationToken", tok);
        var resp = await authorBrowser.SendAsync(req);
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Contains("自分の作品には投票できません", await resp.Content.ReadAsStringAsync());
        var state = await authorBrowser.GetFromJsonAsync<JsonObject>("/api/vote/state");
        Assert.True(state!["item"]!["is_author"]!.GetValue<bool>());
        // 24 voters; level changes allowed while open
        for (var i = 1; i < 25; i++) await v.CastAsync(ids[i], first.Id, i % 2 == 0 ? 4 : 6, i % 5 != 0);
        await v.CastAsync(ids[1], first.Id, 9, true);   // changed mind
        await v.CloseAsync(first.Id, "test");
        var closed = v.Item(first.Id)!;
        Assert.Equal(24, closed.VotesCounted);
        Assert.Equal(5, closed.ResultLevel);             // median of 12×4, 11×6, 1×9 → (4+6)/2 = 5
        Assert.Equal(1, closed.ResultApproved);
        Assert.Equal(0, h.Db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM votes WHERE voter_id=@a", new { a = ids[0] })));
        var res = await cab.WaitForAsync("vote_show", TimeSpan.FromSeconds(2), d => d["phase"]!.GetValue<string>() == "closed");
        Assert.Equal(5, res["data"]!["result_level"]!.GetValue<int>());
        Assert.DoesNotContain("秒", res["data"]!["card_text"]!.GetValue<string>());
        // teacher-forced revote: round 2, earlier votes kept but ignored
        await v.RevoteAsync(first.Id, "test");
        for (var i = 1; i < 25; i++) await v.CastAsync(ids[i], first.Id, 8, true);
        await v.CloseAsync(first.Id, "test");
        Assert.Equal(8, v.Item(first.Id)!.ResultLevel);
        Assert.Equal(2, v.Item(first.Id)!.Round);
        Assert.Equal(48, h.Db.Q(c => c.ExecuteScalar<int>("SELECT COUNT(*) FROM votes WHERE item_id=@id", new { id = first.Id })));
        // remaining items: one rejected by approval, one below quorum
        var price = items.First(i => i.Measure == "price");
        await v.OpenAsync(price.Id, "test");
        for (var i = 1; i < 25; i++) await v.CastAsync(ids[i], price.Id, 3, i <= 8);   // 8 yes, 16 no → rejected
        await v.CloseAsync(price.Id, "test");
        var other = items.First(i => i.SubjectId == ids[1]);
        await v.OpenAsync(other.Id, "test");
        for (var i = 2; i < 6; i++) await v.CastAsync(ids[i], other.Id, 7, true);        // 4 votes < quorum 5
        await v.CloseAsync(other.Id, "test");
        Assert.Null(v.Item(other.Id)!.ResultLevel);
        var msg = await v.ApplyAsync(sid, "test");
        Assert.Contains("承認 2 件", msg);
        var cat = h.Get<Catalog>();
        Assert.Equal("氷の魔導士", cat.FieldedUnit(ids[0]).Name);
        Assert.Equal(new LevelInfo(8, true), cat.Level(ids[0], "cooldown"));            // provisional (spec 2.4)
        Assert.Null(cat.Approved(ids[0], "item"));                                       // rejected → stays submitted
        Assert.Null(cat.Level(ids[0], "price"));
        Assert.Equal("炎の騎士", cat.FieldedUnit(ids[1]).Name);                          // approved, but 票不足 → no level yet
        Assert.Null(cat.Level(ids[1], "cooldown"));
        var unitPage = await (await h.LoginAsync(ids[0])).GetStringAsync("/unit");
        Assert.Contains("クールダウン Lv.8（仮）", unitPage);
    }

    [Fact]
    public async Task Patch_session_makes_levels_final_and_represent_session_approves_and_rejects_reworks()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(8);
        foreach (var id in ids) TestWorld.ApproveContent(h.Db, id, cooldownLevel: 3, priceLevel: 2, provisional: true);
        var v = h.Get<VoteService>();
        // 調整パッチ回: every approved unit and item, no approval, final values
        var pid = v.CreateSession("patch", null, "test");
        var pitems = v.Items(pid);
        Assert.Equal(16, pitems.Count);
        Assert.All(pitems, i => Assert.Equal(0, i.NeedsApproval));
        foreach (var it in pitems)
        {
            await v.OpenAsync(it.Id, "test");
            foreach (var voter in ids.Where(x => x != it.SubjectId)) await v.CastAsync(voter, it.Id, 6, null);
            await v.CloseAsync(it.Id, "test");
        }
        await v.ApplyAsync(pid, "test");
        Assert.Equal(new LevelInfo(6, false), h.Get<Catalog>().Level(ids[3], "cooldown"));
        // a represent session needs an open request
        Assert.Throws<VoteException>(() => v.CreateSession("represent", null, "test"));
        h.Db.Q(c => c.Execute("INSERT INTO represent_requests(stage_id,opened_at) VALUES('2-5','2027-04-14T12:05:00+09:00'); INSERT OR REPLACE INTO game(id,started_at,current_stage,consecutive_losses,paused,season) VALUES(1,'2027-04-01T00:00:00+09:00','2-5',3,0,'s1');"));
        var goodRework = AddPending(h.Db, ids[0], "unit", "生まれ変わった騎士");     // role change, approved
        var badRework = AddPending(h.Db, ids[1], "unit", "微妙な騎士");               // rejected
        var rid = v.CreateSession("represent", "再発表", "test");
        var ritems = v.Items(rid);
        Assert.Equal(8, ritems.Count);                                                   // everyone re-presents the skill
        Assert.Equal(2, ritems.Count(i => i.NeedsApproval == 1));
        foreach (var it in ritems)
        {
            await v.OpenAsync(it.Id, "test");
            var bad = it.RevisionId == badRework;
            foreach (var voter in ids.Where(x => x != it.SubjectId)) await v.CastAsync(voter, it.Id, bad ? 9 : 4, !bad);
            await v.CloseAsync(it.Id, "test");
        }
        await v.ApplyAsync(rid, "test");
        var cat = h.Get<Catalog>();
        Assert.Equal("生まれ変わった騎士", cat.FieldedUnit(ids[0]).Name);
        Assert.Equal(new LevelInfo(4, false), cat.Level(ids[0], "cooldown"));
        Assert.Equal(ids[1] + "の騎士", cat.FieldedUnit(ids[1]).Name);                  // old revision stays (spec 2.3)
        Assert.Equal(new LevelInfo(6, false), cat.Level(ids[1], "cooldown"));            // and keeps its level
        Assert.Equal("submitted", h.Db.Q(c => c.ExecuteScalar<string>("SELECT status FROM revisions WHERE id=@badRework", new { badRework })));
        Assert.Equal("superseded", h.Db.Q(c => c.ExecuteScalar<string>("SELECT status FROM revisions WHERE student_id=@s AND kind='unit' AND id<>@goodRework", new { s = ids[0], goodRework })));
        Assert.NotNull(h.Db.Q(c => c.ExecuteScalar<string?>("SELECT closed_at FROM represent_requests")));
        Assert.Equal(0, h.Get<Game.GameService>().Get().ConsecutiveLosses);
    }

    [Fact]
    public async Task A_rejected_rework_never_comes_back_after_a_newer_rework_was_approved()
    {
        // regression (REQ-0012 semester simulation): rework A rejected, rework B approved later, then a third session
        // offered A again and approving it rolled the unit back to A.
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(6);
        foreach (var id in ids) TestWorld.ApproveContent(h.Db, id, cooldownLevel: 5, priceLevel: 5, provisional: false);
        var v = h.Get<VoteService>();
        async Task<long> Represent(Func<VoteItemRow, bool> approve)
        {
            h.Db.Q(c => c.Execute("INSERT INTO represent_requests(stage_id,opened_at) VALUES('2-4','2027-05-14T12:05:00+09:00'); INSERT OR REPLACE INTO game(id,started_at,current_stage,consecutive_losses,paused,season) VALUES(1,'2027-04-01T00:00:00+09:00','2-4',3,0,'s1');"));
            var sid = v.CreateSession("represent", null, "test");
            foreach (var it in v.Items(sid))
            {
                await v.OpenAsync(it.Id, "test");
                foreach (var voter in ids.Where(x => x != it.SubjectId)) await v.CastAsync(voter, it.Id, 5, approve(it));
                await v.CloseAsync(it.Id, "test");
            }
            await v.ApplyAsync(sid, "test");
            return sid;
        }
        var a = AddPending(h.Db, ids[0], "unit", "却下される騎士");
        await Represent(it => it.RevisionId != a);                                       // A rejected
        var b = AddPending(h.Db, ids[0], "unit", "強くなった騎士");
        await Represent(_ => true);                                                       // B approved
        Assert.Equal("強くなった騎士", h.Get<Catalog>().FieldedUnit(ids[0]).Name);
        Assert.Null(h.Get<Catalog>().Pending(ids[0], "unit"));                            // A is older than the approved B
        var third = await Represent(_ => true);
        Assert.DoesNotContain(v.Items(third), i => i.RevisionId == a);
        Assert.Equal("強くなった騎士", h.Get<Catalog>().FieldedUnit(ids[0]).Name);          // no roll-back
        Assert.True(b > a);
    }

    [Fact]
    public async Task Calibration_changes_the_counted_value_and_preview_is_blocked_during_a_vote()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(6);
        foreach (var id in ids) TestWorld.ApproveContent(h.Db, id);
        var v = h.Get<VoteService>();
        var sid = v.CreateSession("patch", null, "test");
        var it = v.Items(sid).First(i => i.SubjectId == ids[0] && i.Measure == "cooldown");
        await v.OpenAsync(it.Id, "test");
        Assert.Equal("投票中は使えません", h.Runner.PreviewBlockedReason(h.Get<SettingsService>().Load()));
        Assert.NotNull(h.Get<VoteFeatureState>().Banner(ids[1]));
        // five harsh voters who rated the reference cards 4/7/9 vote 7 → normalised 5
        foreach (var voter in ids.Skip(1))
        {
            v.SetCalibration(sid, voter, "cooldown", "low", 4); v.SetCalibration(sid, voter, "cooldown", "mid", 7); v.SetCalibration(sid, voter, "cooldown", "high", 9);
            await v.CastAsync(voter, it.Id, 7, null);
        }
        await v.CloseAsync(it.Id, "test");
        Assert.Equal(5, v.Item(it.Id)!.ResultLevel);
    }

    [Fact]
    public async Task Vote_api_needs_csrf_and_a_student_and_never_shows_individual_votes()
    {
        using var h = new ServerHarness();
        _ = h.Server;
        var ids = h.SeedStudents(6);
        foreach (var id in ids) TestWorld.ApproveContent(h.Db, id);
        var v = h.Get<VoteService>();
        var sid = v.CreateSession("patch", null, "test");
        var it = v.Items(sid)[0];
        await v.OpenAsync(it.Id, "test");
        var b = await h.LoginAsync(ids[2]);
        var noToken = await b.PostAsync($"/api/vote/{it.Id}", JsonContent.Create(new { level = 3 }));
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Anonymous().GetAsync("/api/vote/state")).StatusCode);
        await v.CastAsync(ids[3], it.Id, 9, null);
        var state = (await b.GetStringAsync("/api/vote/state"));
        Assert.DoesNotContain(ids[3], state);
        Assert.DoesNotContain("\"level\":9", state);
        Assert.DoesNotContain("cooldown_ticks", state);
        var t = await h.LoginTeacherAsync();
        Assert.Equal(HttpStatusCode.OK, (await t.GetAsync($"/admin/sessions/{sid}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await b.GetAsync($"/admin/sessions/{sid}")).StatusCode);
    }
}
