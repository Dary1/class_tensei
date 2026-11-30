using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using Tensei.Server.Infra;

namespace Tensei.Server.Data;

/// <summary>SQLite access (`<StateDir>/tensei.db`, WAL). Migrations are ordered SQL scripts; version = PRAGMA user_version.</summary>
public sealed class Db
{
    readonly string _cs;
    public string FilePath { get; }

    public Db(TenseiOptions o)
    {
        Directory.CreateDirectory(o.StatePath);
        FilePath = Path.Combine(o.StatePath, "tensei.db");
        _cs = new SqliteConnectionStringBuilder { DataSource = FilePath, Cache = SqliteCacheMode.Shared, Pooling = true }.ToString();
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        c.Execute("PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
        return c;
    }

    public void Migrate()
    {
        using var c = Open();
        c.Execute("PRAGMA journal_mode=WAL;");
        var v = c.ExecuteScalar<long>("PRAGMA user_version;");
        for (var i = (int)v; i < Schema.Migrations.Length; i++)
        {
            using var tx = c.BeginTransaction();
            c.Execute(Schema.Migrations[i], transaction: tx);
            c.Execute($"PRAGMA user_version={i + 1};", transaction: tx);
            tx.Commit();
        }
    }

    public T Tx<T>(Func<SqliteConnection, IDbTransaction, T> f)
    {
        using var c = Open();
        using var tx = c.BeginTransaction(IsolationLevel.Serializable);
        var r = f(c, tx);
        tx.Commit();
        return r;
    }

    public void Tx(Action<SqliteConnection, IDbTransaction> f) => Tx<int>((c, t) => { f(c, t); return 0; });

    public T Q<T>(Func<SqliteConnection, T> f) { using var c = Open(); return f(c); }
}

public static class Schema
{
    /// <summary>Migration 1 = the tables of 40-server §3 exactly, plus the "(proposed) additive" columns marked below.</summary>
    public static readonly string[] Migrations =
    [
        """
        CREATE TABLE students(id TEXT PRIMARY KEY, nickname TEXT NOT NULL, nickname_reading TEXT, marker_id INTEGER UNIQUE NOT NULL,
          login_code_hash TEXT NOT NULL, login_code_index TEXT UNIQUE NOT NULL, name_public INTEGER NOT NULL DEFAULT 1,
          avatar_consent INTEGER NOT NULL DEFAULT 0, seat_label TEXT, seat_x REAL, seat_y REAL,
          active INTEGER NOT NULL DEFAULT 1, created_at TEXT NOT NULL,
          auth_epoch INTEGER NOT NULL DEFAULT 0);                                  -- additive: invalidates cookies on code reset
        CREATE TABLE teacher(id INTEGER PRIMARY KEY CHECK(id=1), display_name TEXT, password_hash TEXT NOT NULL);
        CREATE TABLE revisions(id INTEGER PRIMARY KEY, student_id TEXT NOT NULL, kind TEXT CHECK(kind IN('unit','item')), commit_sha TEXT,
          tree_id TEXT, status TEXT CHECK(status IN('submitted','approved','superseded','invalid')), ingested_at TEXT,
          approved_at TEXT, session_id INTEGER, error TEXT,
          spec_json TEXT,                                                          -- additive: parsed yaml + lua + card template
          UNIQUE(student_id, kind, tree_id));
        CREATE TABLE levels(student_id TEXT, measure TEXT CHECK(measure IN('cooldown','price')), level INTEGER CHECK(level BETWEEN 1 AND 10),
          provisional INTEGER, session_id INTEGER, set_at TEXT, PRIMARY KEY(student_id, measure));
        CREATE TABLE vote_sessions(id INTEGER PRIMARY KEY, kind TEXT CHECK(kind IN('presentation','patch','represent')), title TEXT,
          status TEXT CHECK(status IN('draft','open','applied','cancelled')), provisional INTEGER, created_at TEXT,
          applied_at TEXT, represent_request_id INTEGER);
        CREATE TABLE vote_items(id INTEGER PRIMARY KEY, session_id INTEGER, ord INTEGER, subject_id TEXT, measure TEXT, revision_id INTEGER,
          needs_approval INTEGER, status TEXT CHECK(status IN('pending','open','closed')), round INTEGER DEFAULT 1,
          result_level INTEGER, result_approved INTEGER, votes_counted INTEGER, opened_at TEXT, closed_at TEXT);
        CREATE TABLE votes(item_id INTEGER, round INTEGER, voter_id TEXT, level INTEGER, approve INTEGER, cast_at TEXT,
          PRIMARY KEY(item_id, round, voter_id));
        CREATE TABLE calibrations(session_id INTEGER, voter_id TEXT, measure TEXT, anchor TEXT CHECK(anchor IN('low','mid','high')),
          level INTEGER, PRIMARY KEY(session_id, voter_id, measure, anchor));
        CREATE TABLE game(id INTEGER PRIMARY KEY CHECK(id=1), started_at TEXT, current_stage TEXT, consecutive_losses INTEGER, cleared_at TEXT,
          paused INTEGER, season TEXT);
        CREATE TABLE days(date TEXT PRIMARY KEY, status TEXT, stage_id TEXT, wave_id INTEGER, note TEXT,
          phase TEXT, attempts INTEGER NOT NULL DEFAULT 0, first_attempt_at TEXT, next_attempt_at TEXT,   -- additive: state machine
          deadline TEXT, scan_id TEXT, error_code TEXT, updated_at TEXT);                                 -- additive
        CREATE TABLE scans(id INTEGER PRIMARY KEY, date TEXT, reason TEXT CHECK(reason IN('daily','preview','manual')), started_at TEXT,
          finished_at TEXT, ok INTEGER, error_code TEXT, result_json TEXT,
          scan_id TEXT);                                                           -- additive: protocol scan id
        CREATE TABLE waves(id INTEGER PRIMARY KEY, date TEXT, stage_id TEXT, stage_sha256 TEXT, bundle_sha256 TEXT, outcome TEXT, temple_hp INTEGER,
          end_tick INTEGER, final_hash TEXT, sim_ms INTEGER, mvp_id TEXT, created_at TEXT, published_at TEXT,
          unity_hash_ok INTEGER, fallback_used INTEGER);
        CREATE TABLE wave_unit_stats(wave_id INTEGER, student_id TEXT, damage INTEGER, healing INTEGER, shield INTEGER, taken INTEGER,
          kills INTEGER, downs INTEGER, casts INTEGER, lua_errors INTEGER, mvp_score INTEGER, PRIMARY KEY(wave_id, student_id));
        CREATE TABLE gold_ledger(id INTEGER PRIMARY KEY, student_id TEXT, delta INTEGER, reason TEXT CHECK(reason IN('start','wave','purchase','admin')),
          ref TEXT, created_at TEXT);
        CREATE TABLE inventory(student_id TEXT, item_id TEXT, price_paid INTEGER, bought_at TEXT, PRIMARY KEY(student_id, item_id));
        CREATE TABLE equipment(student_id TEXT, slot INTEGER CHECK(slot BETWEEN 1 AND 3), item_id TEXT, PRIMARY KEY(student_id, slot),
          UNIQUE(student_id, item_id));
        CREATE TABLE announcements(id INTEGER PRIMARY KEY, kind TEXT, title TEXT, body TEXT, payload_json TEXT, created_at TEXT, show_until TEXT);
        CREATE TABLE represent_requests(id INTEGER PRIMARY KEY, stage_id TEXT, opened_at TEXT, session_id INTEGER, closed_at TEXT);
        CREATE TABLE test_runs(id INTEGER PRIMARY KEY, student_id TEXT, created_at TEXT, status TEXT, request_json TEXT, result_path TEXT, error TEXT);
        CREATE TABLE settings(key TEXT PRIMARY KEY, value_json TEXT);
        CREATE TABLE audit(id INTEGER PRIMARY KEY, at TEXT, actor TEXT, action TEXT, detail_json TEXT);
        CREATE INDEX ix_ledger_student ON gold_ledger(student_id);
        CREATE INDEX ix_rev_student ON revisions(student_id, kind, status);
        CREATE INDEX ix_votes_item ON votes(item_id, round);
        CREATE INDEX ix_scans_date ON scans(date);
        """,
        // REQ-0019: extra pieces outside the class roster (spare/test pieces), printed from /admin/prism only
        """
        CREATE TABLE prism_units(id TEXT PRIMARY KEY, display_name TEXT NOT NULL, marker_id INTEGER UNIQUE NOT NULL,
            note TEXT, created_at TEXT NOT NULL);
        """,
    ];
}
