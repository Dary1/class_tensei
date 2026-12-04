#!/usr/bin/env python3
"""Supervised runs: nothing a driver starts can outlive it (REQ-0025).

A driver (semester.py, chain.py, a Unity runner script …) runs as the main process of its own transient systemd user
service `ct-run-<name>-<pid>.service` (KillMode=control-group). Every process it starts — setsid'd, double-forked,
ignoring SIGTERM — stays in that unit's cgroup, and systemd kills the whole cgroup when the unit ends. The unit ends
when the driver exits (success, failure, exception, SIGKILL of the driver), when RuntimeMaxSec runs out (timeout), when
the launching client is signalled (SIGINT/SIGTERM/SIGHUP → `systemctl --user stop`) and when the client itself is killed
with SIGKILL (the in-unit shim polls it once a second and stops the driver). Afterwards the client verifies that no
process tagged with the unit (env CT_SUPERVISED_UNIT) survives and fails with a list of survivors otherwise.

  supervise.py run --name NAME [--max-sec S] [--grace S] [--cpu-quota PCT] -- CMD [ARG …]
                                                                           run CMD supervised (exit code = CMD's);
                                                                           --cpu-quota 100% caps the whole run at one
                                                                           core (systemd CPUQuota; REQ-0029 throttled runs)
  supervise.py stop NAME|UNIT                                              stop supervised runs (all their processes)
  supervise.py ps                                                          supervised runs of this user
  supervise.py leftovers [--older-than-h H] [--exclude-tree PID] [--json F] report class_tensei simulation processes
                                                                             that outlived their run (never kills)
Python drivers call `ensure_supervised(name)` first, shell runners source `tools/proc/supervised.sh <name> "$@"`.
`CT_UNSUPERVISED=1` disables the wrapping (hosts without a systemd user manager); the leak guarantee is then gone.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
from pathlib import Path

HERE = Path(__file__).resolve()
PREFIX = "ct-run-"
TAG = "CT_SUPERVISED_UNIT"
SHIM_TAG = "CT_SUPERVISED_SHIM_PID"
DEFAULT_MAX_SEC = 12 * 3600       # hard upper bound for any supervised run (a hung driver cannot live forever)
CLK = os.sysconf("SC_CLK_TCK") if hasattr(os, "sysconf") else 100


def log(msg: str) -> None:
    print(f"[supervise] {msg}", file=sys.stderr, flush=True)


# ------------------------------------------------------------------------------------------------------- /proc helpers

def _read(p: str, mode: str = "r"):
    try:
        with open(p, mode) as f:
            return f.read()
    except OSError:
        return None


def start_ticks(pid: int) -> int | None:
    s = _read(f"/proc/{pid}/stat")
    if not s:
        return None
    return int(s.rsplit(")", 1)[1].split()[19])


def proc_alive(pid: int, ticks: int | None) -> bool:
    """True while the process with this PID *and* this start time exists (PID reuse safe); zombies count as gone."""
    s = _read(f"/proc/{pid}/stat")
    if not s:
        return False
    f = s.rsplit(")", 1)[1].split()
    return f[0] != "Z" and (ticks is None or int(f[19]) == ticks)


def environ(pid: int) -> dict[str, str]:
    raw = _read(f"/proc/{pid}/environ", "rb")
    if not raw:
        return {}
    out = {}
    for kv in raw.split(b"\0"):
        k, sep, v = kv.partition(b"=")
        if sep:
            out[k.decode(errors="replace")] = v.decode(errors="replace")
    return out


def cmdline(pid: int) -> str:
    raw = _read(f"/proc/{pid}/cmdline", "rb")
    return raw.replace(b"\0", b" ").decode(errors="replace").strip() if raw else ""


def cgroup_unit(pid: int) -> str:
    """The innermost systemd unit (…service / …scope) of a process, '' if none."""
    cg = _read(f"/proc/{pid}/cgroup") or ""
    path = cg.strip().splitlines()[-1].split(":", 2)[-1] if cg.strip() else ""
    units = [c for c in path.split("/") if c.endswith((".service", ".scope"))]
    return units[-1] if units else ""


def my_pids() -> list[int]:
    uid = os.getuid()
    out = []
    for d in os.listdir("/proc"):
        if d.isdigit():
            try:
                if os.stat(f"/proc/{d}").st_uid == uid:
                    out.append(int(d))
            except OSError:
                pass
    return out


def tagged(key: str, value: str) -> list[int]:
    """Live processes of this user whose environment carries key=value (the supervision / instance tag)."""
    me = os.getpid()
    return [p for p in my_pids() if p != me and proc_alive(p, None) and environ(p).get(key) == value]


def describe(pid: int) -> str:
    s = _read(f"/proc/{pid}/stat") or ""
    f = s.rsplit(")", 1)[1].split() if s else []
    ppid = f[1] if f else "?"
    return f"pid {pid} ppid {ppid} unit {cgroup_unit(pid) or '-'}: {cmdline(pid)[:200]}"


def systemctl(*args: str, timeout: float = 90) -> subprocess.CompletedProcess:
    return subprocess.run(["systemctl", "--user", *args], capture_output=True, text=True, timeout=timeout)


def unit_active(unit: str) -> bool:
    r = systemctl("show", unit, "-p", "ActiveState", "--value", timeout=20)
    return r.stdout.strip() in ("active", "activating", "deactivating", "reloading")


# ------------------------------------------------------------------------------------------------------------- run

def _sanitize(name: str) -> str:
    return re.sub(r"[^A-Za-z0-9_]+", "_", name).strip("_")[:40] or "run"


def run(name: str, cmd: list[str], max_sec: int, grace: int, cpu_quota: str = "") -> int:
    if not cmd:
        log("no command")
        return 2
    if os.environ.get("CT_UNSUPERVISED") == "1":
        log("CT_UNSUPERVISED=1: running WITHOUT supervision (no leak guarantee)")
        return subprocess.call(cmd)
    if not shutil.which("systemd-run"):
        log("systemd-run not found: cannot supervise (set CT_UNSUPERVISED=1 to run without the leak guarantee)")
        return 3
    unit = f"{PREFIX}{_sanitize(name)}-{os.getpid()}"
    outer = os.environ.get(TAG)
    env = {k: v for k, v in os.environ.items() if k not in (TAG, SHIM_TAG)}
    env[TAG] = unit
    env["CT_SUPERVISED_NAME"] = name
    fd, envfile = tempfile.mkstemp(prefix=f"{unit}.", suffix=".env.json")
    with os.fdopen(fd, "w") as fh:   # mkstemp: mode 600
        json.dump(env, fh)
    rcfile = envfile[:-len(".env.json")] + ".rc"
    sd = ["systemd-run", "--user", "--quiet", "--collect", "--wait", "--pipe", "--unit", unit,
          "--working-directory", os.getcwd(), "-p", "KillMode=control-group", "-p", f"TimeoutStopSec={grace}",
          "-p", f"RuntimeMaxSec={max_sec}", "--description", f"class_tensei supervised run {name} (REQ-0025)"]
    if outer:   # nested: also stop when the enclosing supervised run stops
        sd += ["-p", f"BindsTo={outer}.service", "-p", f"After={outer}.service"]
    if cpu_quota:   # the whole cgroup (driver + everything it starts) shares this CPU budget
        sd += ["-p", f"CPUQuota={cpu_quota}"]
    sd += ["--", sys.executable, str(HERE), "_shim", "--env-file", envfile, "--rc-file", rcfile, "--client-pid", str(os.getpid()),
           "--client-start", str(start_ticks(os.getpid()) or 0), "--grace", str(grace), "--", *cmd]
    stopped = {"sig": 0}

    def on_signal(signum, _frame):
        if stopped["sig"]:
            return
        stopped["sig"] = signum
        log(f"signal {signum}: stopping {unit}")
        try:
            systemctl("stop", unit, timeout=grace + 60)
        except subprocess.TimeoutExpired:
            systemctl("kill", "--signal=SIGKILL", unit, timeout=30)

    old = {s: signal.signal(s, on_signal) for s in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP)}
    try:
        p = subprocess.Popen(sd, start_new_session=False)
        while True:
            try:
                rc = p.wait()
                break
            except KeyboardInterrupt:
                continue
    finally:
        for s, h in old.items():
            signal.signal(s, h)
        for f in (envfile,):
            try:
                os.unlink(f)
            except OSError:
                pass
    # the driver's own exit code (systemd-run reports the unit's result, which is a failure whenever systemd had to
    # kill processes left behind after the driver exited — those are gone, that is the point)
    try:
        drc = int(Path(rcfile).read_text())
        os.unlink(rcfile)
        if drc != rc:
            log(f"{unit}: driver exit {drc}; systemd stopped what it left behind (unit result {rc})")
        rc = drc
    except (OSError, ValueError):
        pass
    left = verify(unit, timeout=grace + 15)
    if left:
        log(f"LEAK: {len(left)} process(es) of {unit} survived the run:")
        for d in left:
            log("  " + d)
        return 70
    if stopped["sig"]:
        return 128 + stopped["sig"]
    return rc


def verify(unit: str, timeout: float = 30) -> list[str]:
    """Wait (bounded) until the unit is gone and no process carries its tag; return the survivors."""
    end = time.time() + timeout
    while True:
        left = tagged(TAG, unit)
        active = unit_active(unit)
        if not left and not active:
            return []
        if time.time() >= end:
            return [describe(p) for p in left] + ([f"unit {unit} still active"] if active else [])
        time.sleep(0.5)


def shim(envfile: str, rcfile: str, client_pid: int, client_start: int, grace: int, cmd: list[str]) -> int:
    """Main process of the unit: runs the driver, stops it when the client disappears, exits with its code."""
    with open(envfile) as fh:
        env = json.load(fh)
    os.unlink(envfile)
    env[SHIM_TAG] = str(os.getpid())
    child = subprocess.Popen(cmd, env=env)
    fwd = {"sig": 0}

    def forward(signum, _frame):
        fwd["sig"] = signum
        try:
            child.send_signal(signum)
        except ProcessLookupError:
            pass

    for s in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
        signal.signal(s, forward)
    deadline = None
    while True:
        try:
            rc = child.wait(timeout=1.0)
            break
        except subprocess.TimeoutExpired:
            pass
        if deadline is None and not proc_alive(client_pid, client_start or None):
            print(f"[supervise] client {client_pid} is gone: stopping the driver", file=sys.stderr, flush=True)
            child.send_signal(signal.SIGTERM)
            deadline = time.time() + grace
        if deadline is not None and time.time() > deadline:
            child.kill()
    rc = 128 - rc if rc < 0 else rc
    if proc_alive(client_pid, client_start or None):   # nobody would read (and remove) it otherwise
        try:
            Path(rcfile).write_text(str(rc))
        except OSError:
            pass
    return rc


# -------------------------------------------------------------------------------------------- python driver helper

def ensure_supervised(name: str) -> None:
    """Re-exec the calling Python driver under `supervise.py run` unless it already is the driver of a unit."""
    if os.environ.get("CT_UNSUPERVISED") == "1":
        return
    if os.environ.get(SHIM_TAG) == str(os.getppid()):
        return
    lim = [f"--{k}={os.environ[v]}" for k, v in (("max-sec", "CT_SUPERVISE_MAX_SEC"), ("grace", "CT_SUPERVISE_GRACE"))
           if os.environ.get(v)]
    argv = [sys.executable, str(HERE), "run", "--name", name, *lim, "--", sys.executable, os.path.abspath(sys.argv[0]),
            *sys.argv[1:]]
    sys.stdout.flush()
    sys.stderr.flush()
    os.execv(sys.executable, argv)


def raise_on_signals() -> None:
    """SIGTERM/SIGHUP (and SIGINT) raise KeyboardInterrupt ONCE, so the driver's `finally` teardown runs; a repeated
    signal (systemd and the shim may both send one) is ignored instead of breaking that teardown."""
    fired = {"n": 0}

    def handler(signum, _frame):
        fired["n"] += 1
        if fired["n"] == 1:
            raise KeyboardInterrupt(f"signal {signum}")

    for s in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
        signal.signal(s, handler)


# ------------------------------------------------------------------------------------------------------ stop / ps

def list_units() -> list[dict]:
    r = systemctl("list-units", "--all", "--plain", "--no-legend", "--output=json", f"{PREFIX}*", timeout=20)
    try:
        return json.loads(r.stdout or "[]")
    except ValueError:
        return [{"unit": ln.split()[0], "active": ln.split()[2]} for ln in r.stdout.splitlines() if ln.strip()]


def stop(target: str) -> int:
    units = [u["unit"] for u in list_units() if u["unit"].startswith(PREFIX + _sanitize(target).rstrip("_") + "-")
             or u["unit"] in (target, target + ".service")]
    if not units:
        print(f"no supervised run matches {target}")
        return 0
    rc = 0
    for u in units:
        systemctl("stop", u, timeout=120)
        left = verify(u.removesuffix(".service"), timeout=30)
        print(f"{u}: " + ("stopped, nothing left" if not left else "SURVIVORS: " + "; ".join(left)))
        rc |= bool(left)
    return rc


# ----------------------------------------------------------------------------------------------------- leftovers

# what a class_tensei simulation/test run starts (cmdline); Xvfb/ffmpeg/xvfb-run only with our environment
PATTERN = re.compile(r"tensei_vision|Tensei\.(Server|FakeVision|FakeCabinet|Cli)\b|Tensei\.x86_64|protocol_double\.py|"
                     r"tools/semester/|tools/secrecy/full_run|tools/unity/|tools/proc/supervise")
HELPERS = re.compile(r"(^|/)(Xvfb|Xorg|ffmpeg|xvfb-run)( |$)")
MANAGED = re.compile(r"^class-tensei-[A-Za-z0-9_.-]+\.(service|scope)$")   # the project's systemd services and their jobs


def leftovers(older_than_h: float, exclude_tree: list[int], run_tag: str = "") -> list[dict]:
    """class_tensei simulation/test processes of this user that outlived their run: (a) older than `older_than_h` and
    not part of a project systemd service (class-tensei-*.service and its jobs), or (b) — any age — still carrying
    CT_TEST_ALL_RUN=<run_tag>, i.e. left behind by the test run that is checking."""
    now_ticks = None
    up = _read("/proc/uptime")
    if up:
        now_ticks = float(up.split()[0]) * CLK
    trees = set(exclude_tree)   # --exclude-tree: these processes and everything below them
    excl = set()                # the checker and its ancestors (exactly these)
    pids = my_pids()
    parent = {}
    for p in pids:
        s = _read(f"/proc/{p}/stat")
        if s:
            parent[p] = int(s.rsplit(")", 1)[1].split()[1])
    def under(p: int) -> bool:
        seen = 0
        while p > 1 and seen < 64:
            if p in trees:
                return True
            p = parent.get(p, 1)
            seen += 1
        return False
    a = os.getpid()
    while a > 1:   # our own ancestors (the shell that runs the check)
        excl.add(a)
        a = parent.get(a, 1)
    found = []
    for p in pids:
        if p in excl or under(p):
            continue
        cl = cmdline(p)
        s = _read(f"/proc/{p}/stat")
        if not cl or not s:
            continue
        f = s.rsplit(")", 1)[1].split()
        if f[0] == "Z":
            continue
        env = environ(p)
        unit = cgroup_unit(p)
        age_s = (now_ticks - int(f[19])) / CLK if now_ticks else 0.0
        mine = bool(run_tag) and env.get("CT_TEST_ALL_RUN") == run_tag
        if not mine:
            tag = env.get("CT_SIM_INSTANCE") or env.get(TAG)
            ours = bool(PATTERN.search(cl)) and ("class_tensei" in cl or "CLASS_TENSEI_STATE" in env or bool(tag) or "Tensei" in cl)
            if not ours and HELPERS.search(cl) and ("CLASS_TENSEI_STATE" in env or tag):
                ours = True
            if not ours or MANAGED.match(unit) or age_s < older_than_h * 3600:
                continue
        cpu_s = (int(f[11]) + int(f[12])) / CLK
        sup = unit.startswith(PREFIX)
        found.append({"pid": p, "ppid": int(f[1]), "age_h": round(age_s / 3600, 1), "cpu_avg_pct": round(100 * cpu_s / max(age_s, 1), 1),
                      "unit": unit, "supervised": sup, "instance": env.get("CT_SIM_INSTANCE", ""),
                      "cmd": cl[:220], "why": ("left behind by this test run" if mine else
                                               "supervised run older than the limit" if sup else
                                               "orphan (no supervising unit" + (", parent PID 1)" if f[1] == "1" else ")"))})
    return sorted(found, key=lambda d: d["pid"])


def _quota(v: str) -> str:
    if v and not re.fullmatch(r"[1-9][0-9]{0,3}%", v):   # "" = no quota (the default)
        raise argparse.ArgumentTypeError("CPU quota like 50% or 100% (1–9999 %)")
    return v


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    r = sub.add_parser("run")
    r.add_argument("--name", required=True)
    r.add_argument("--max-sec", type=int, default=int(os.environ.get("CT_SUPERVISE_MAX_SEC") or DEFAULT_MAX_SEC))
    r.add_argument("--grace", type=int, default=int(os.environ.get("CT_SUPERVISE_GRACE") or 20),
                   help="seconds the driver gets to tear down before SIGKILL")
    r.add_argument("--cpu-quota", default="", type=_quota,
                   help="systemd CPUQuota of the run's unit, e.g. 100%% = one core for everything it starts")
    r.add_argument("command", nargs=argparse.REMAINDER)
    s = sub.add_parser("_shim")
    s.add_argument("--env-file", required=True)
    s.add_argument("--rc-file", required=True)
    s.add_argument("--client-pid", type=int, required=True)
    s.add_argument("--client-start", type=int, default=0)
    s.add_argument("--grace", type=int, default=20)
    s.add_argument("command", nargs=argparse.REMAINDER)
    st = sub.add_parser("stop")
    st.add_argument("target")
    sub.add_parser("ps")
    lo = sub.add_parser("leftovers")
    lo.add_argument("--older-than-h", type=float, default=float(os.environ.get("CT_LEFTOVER_HOURS", "6")))
    lo.add_argument("--exclude-tree", type=int, action="append", default=[])
    lo.add_argument("--run-tag", default="", help="also report any process still carrying CT_TEST_ALL_RUN=<tag>")
    lo.add_argument("--json", default="")
    a = ap.parse_args()
    strip = lambda c: c[1:] if c and c[0] == "--" else c  # noqa: E731
    if a.cmd == "run":
        return run(a.name, strip(a.command), a.max_sec, a.grace, a.cpu_quota)
    if a.cmd == "_shim":
        return shim(a.env_file, a.rc_file, a.client_pid, a.client_start, a.grace, strip(a.command))
    if a.cmd == "stop":
        return stop(a.target)
    if a.cmd == "ps":
        for u in list_units():
            print(u.get("unit"), u.get("active"), u.get("sub", ""), u.get("description", ""))
        return 0
    found = leftovers(a.older_than_h, a.exclude_tree, a.run_tag)
    if a.json:
        Path(a.json).write_text(json.dumps(found, ensure_ascii=False, indent=1))
    if not found:
        print(f"no leftover class_tensei simulation processes older than {a.older_than_h:g} h")
        return 0
    print(f"LEFTOVER class_tensei simulation processes older than {a.older_than_h:g} h: {len(found)} "
          "(reported, not killed — stop them by hand after checking)")
    for d in found:
        print(f"  pid {d['pid']} ppid {d['ppid']} age {d['age_h']} h cpu(avg) {d['cpu_avg_pct']} % {d['why']}"
              f"{' unit ' + d['unit'] if d['unit'] else ''}{' instance ' + d['instance'] if d['instance'] else ''}: {d['cmd']}")
    return 1


if __name__ == "__main__":
    sys.exit(main())
