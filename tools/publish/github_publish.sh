#!/usr/bin/env bash
# GitHub public snapshot mirror (REQ-0020; docs/guides/publishing-ja.md §5). The work repository is the source of
# truth and is NEVER pushed to GitHub (its history carries the maintainer's e-mail address); GitHub gets one sanitised
# snapshot commit per publication, on top of GitHub's main, with a fixed public identity.
#
#   tools/publish/github_publish.sh scan-head           fresh snapshot export of HEAD of this checkout + every scanner
#                                                       (tools/test_all.sh step `publish-scan`); nothing is written
#   tools/publish/github_publish.sh prepare [REV]       build the snapshot commit of REV (default: main of the main
#                                                       repo) in the publish clone, scan it, verify it → branch snapshot
#   tools/publish/github_publish.sh verify [COMMIT]     every check again on a commit of the publish clone
#   tools/publish/github_publish.sh push-instructions   the Windows-PC steps (fetch exactly that commit, verify, push)
#   tools/publish/github_publish.sh after-push SHA      fresh anonymous clone of GitHub: published = snapshot, every
#                                                       server scanner, only main, no workflow runs/tags/releases
#   tools/publish/github_publish.sh report [SA_DIR] [PC_JSON]  markdown report of the current snapshot
#   (tools/publish/standalone_check.sh: the snapshot builds and tests alone in a clean container)
#
# The publish clone ($CLASS_TENSEI_STATE/publish/github) is cloned anonymously over https and holds only GitHub's
# history plus snapshot commits; its push URL is disabled. The maintainer-private rules (exclusions, replacements,
# needles, allowlist) live in tools/publish/github-site/, which no snapshot contains. Refuses on any finding.
set -euo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/env.sh"
SITE="${CT_PUBLISH_SITE:-$here/tools/publish/github-site/site.json}"
ALLOW="${CT_PUBLISH_ALLOWLIST:-$here/tools/publish/github-site/allowlist.tsv}"
PUB="${CT_PUBLISH_CLONE:-$CLASS_TENSEI_STATE/publish/github}"
REPORTS="$CLASS_TENSEI_STATE/publish/reports"
PY="${CT_PUBLISH_PY:-$CLASS_TENSEI_VENVS/vision/bin/python}"   # has PyYAML (private data) and pypdf (PDF text view)
SECRETS="${CT_SECRETS_DIR:-$HOME/secrets/class_tensei}"
S="$here/tools/publish"
[ -f "$SITE" ] || { echo "no site rules at $SITE (maintainer-private; not part of a snapshot)" >&2; exit 2; }
site() { "$PY" -c 'import json,sys; d=json.load(open(sys.argv[1]))
for k in sys.argv[2].split("."): d=d[k]
print(d)' "$SITE" "$1"; }
IDENT="$(site identity.name) <$(site identity.email)>"
scan_server=(--site "$SITE" --allowlist "$ALLOW" --profile server --secrets-dir "$SECRETS" --host-needles
  --history-repo "$CLASS_TENSEI_MAIN" --history-repo "$here" --private "$CLASS_TENSEI_STATE/private"
  --avatar-stores "$CLASS_TENSEI_STATE/server/avatars" "$CLASS_TENSEI_STATE/avatars-private"
  "$CLASS_TENSEI_STATE/cache/prism" "$CLASS_TENSEI_STATE/server/prism" "$CLASS_TENSEI_STATE/printables/prism"
  "$CLASS_TENSEI_STATE/avatars-samples")
# GitHub's own history is public already, but its author addresses must not spread into the snapshot's files either
[ -d "$PUB/.git" ] && scan_server+=(--history-repo "$PUB")

export_tree() {  # export_tree <repo> <rev> <tmp>   → <tmp>/tree, <tmp>/manifest.json
  local keep=()
  if [ -d "$PUB/.git" ] && git -C "$PUB" cat-file -e refs/remotes/origin/main:LICENSE 2>/dev/null; then
    git -C "$PUB" show refs/remotes/origin/main:LICENSE > "$3/LICENSE.github"; keep=(--keep "LICENSE=$3/LICENSE.github")
  fi
  "$PY" "$S/snapshot.py" export --repo "$1" --rev "$2" --site "$SITE" --dest "$3/tree" --manifest "$3/manifest.json" \
    "${keep[@]}"
}

docs_check() {  # docs_check <tree>: the snapshot's own link + named-path checks (excluded paths must be marked)
  local made=0 rc=0
  [ -d "$1/core/artifacts~" ] || { mkdir "$1/core/artifacts~"; made=1; }   # .NET build output named by a design doc
  (cd "$1" && "$PY" tools/docs/check_links.py && "$PY" tools/docs/check_paths.py) || rc=1
  [ "$made" = 1 ] && rmdir "$1/core/artifacts~"
  return "$rc"
}

clone_pub() {
  local url; url="$(site github.https)"
  mkdir -p "$(dirname "$PUB")"; chmod 700 "$(dirname "$PUB")"
  [ -d "$PUB/.git" ] || git clone -q --no-tags --single-branch -b "$(site github.branch)" "$url" "$PUB"
  git -C "$PUB" config remote.origin.url "$url"
  git -C "$PUB" config remote.origin.pushurl "no-push-from-the-server.invalid:refused"
  git -C "$PUB" config remote.origin.tagOpt --no-tags
  git -C "$PUB" fetch -q --no-tags origin "+refs/heads/$(site github.branch):refs/remotes/origin/main"
}

verify() {  # verify <commit> → report json + md under $REPORTS
  local c="$1" out; mkdir -p "$REPORTS"; chmod 700 "$CLASS_TENSEI_STATE/publish"
  out="$REPORTS/$(git -C "$PUB" rev-parse --short=12 "$c")"
  "$PY" "$S/scan_snapshot.py" --git "$PUB" --rev "$c" --base refs/remotes/origin/main --identity "$IDENT" \
    "${scan_server[@]}" --report "$out.verify.json"
}

report() {  # report <commit> [standalone dir] [pc verify json]
  local short extra=(); short="$(git -C "$PUB" rev-parse --short=12 "$1")"
  [ -n "${2:-}" ] && extra+=(--standalone "$2"); [ -n "${3:-}" ] && extra+=(--pc-verify "$3")
  "$PY" "$S/report_md.py" --git "$PUB" --rev "$1" --manifest "$REPORTS/$short.manifest.json" \
    --scan "$REPORTS/$short.scan.json" --verify "$REPORTS/$short.verify.json" --site "$SITE" --allowlist "$ALLOW" \
    "${extra[@]}" > "$REPORTS/$short.md"
  echo "report: $REPORTS/$short.md"
}

cmd="${1:-}"; shift || true
case "$cmd" in
  scan-head)
    tmp="$(mktemp -d /tmp/ct_pubscan.XXXXXX)"; trap 'rm -rf "$tmp"' EXIT
    export_tree "$here" HEAD "$tmp"
    rc=0
    docs_check "$tmp/tree" || rc=1
    "$PY" "$S/scan_snapshot.py" --dir "$tmp/tree" "${scan_server[@]}" --report "$tmp/report.json" || rc=1
    exit "$rc"
    ;;
  prepare)
    rev="${1:-main}"
    src="$(git -C "$CLASS_TENSEI_MAIN" rev-parse --verify "$rev^{commit}")"
    clone_pub
    [[ " ${scan_server[*]} " == *" $PUB "* ]] || scan_server+=(--history-repo "$PUB")   # a fresh clone: now it exists
    tmp="$(mktemp -d /tmp/ct_pubprep.XXXXXX)"; trap 'rm -rf "$tmp"' EXIT
    export_tree "$CLASS_TENSEI_MAIN" "$src" "$tmp"
    docs_check "$tmp/tree"
    "$PY" "$S/scan_snapshot.py" --dir "$tmp/tree" "${scan_server[@]}" --report "$tmp/scan.json"
    msg="publish: snapshot of ${src:0:12} ($(date -u +%F))

Sanitised snapshot of the project's working repository (tools/publish/github_publish.sh, REQ-0020):
one commit per publication; operational documents, work items and maintainer-specific details are left out.

Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
    sha="$("$PY" "$S/snapshot.py" commit --dir "$tmp/tree" --into "$PUB" --parent refs/remotes/origin/main \
      --message "$msg" --name "$(site identity.name)" --email "$(site identity.email)")"
    if [ "$(git -C "$PUB" rev-parse "$sha^{tree}")" = "$(git -C "$PUB" rev-parse refs/remotes/origin/main^{tree})" ]; then
      echo "nothing to publish: the snapshot equals GitHub main"; exit 0
    fi
    git -C "$PUB" update-ref refs/heads/snapshot "$sha"
    verify "$sha"
    mkdir -p "$REPORTS"; short="$(git -C "$PUB" rev-parse --short=12 "$sha")"
    cp "$tmp/manifest.json" "$REPORTS/$short.manifest.json"; cp "$tmp/scan.json" "$REPORTS/$short.scan.json"
    report "$sha"
    echo "snapshot $sha (parent $(git -C "$PUB" rev-parse refs/remotes/origin/main), source $src) — branch snapshot in $PUB"
    echo "reports: $REPORTS/$short.*"
    ;;
  verify)
    verify "${1:-refs/heads/snapshot}"
    ;;
  report)   # report [STANDALONE_OUT_DIR] [PC_VERIFY_JSON] → $REPORTS/<sha>.md for the current snapshot
    report "$(git -C "$PUB" rev-parse refs/heads/snapshot)" "${1:-}" "${2:-}"
    ;;
  push-instructions)
    sha="$(git -C "$PUB" rev-parse refs/heads/snapshot)"; parent="$(git -C "$PUB" rev-parse "$sha^")"
    https="$(site github.https)"; u=git
    ssh_url="${u}@github.com:${https#https://github.com/}"     # SSH form of the https URL (the PC's key pushes)
    cat <<EOF
# Windows PC, Git Bash, in the folder that holds the project's _work directory. Nothing is pushed before step 4.
# 1. clone of the GitHub repository (once)
[ -d _work/clones/github-publish/.git ] || git clone -q $ssh_url _work/clones/github-publish
cd _work/clones/github-publish && git fetch -q --no-tags origin +refs/heads/main:refs/remotes/origin/main
# 2. exactly the snapshot commit from the publish clone (it holds GitHub's history + this commit, nothing else)
GIT_SSH_COMMAND="ssh -F ~/.ssh/class_tensei.config" git fetch -q --no-tags devserver:${PUB#$HOME/} +refs/heads/snapshot:refs/heads/snapshot
test "\$(git rev-parse refs/heads/snapshot)" = $sha && echo "commit ok"
# 3. PC-side verification: needles of this PC, the values in .keys, the PC's private-avatar folders, object closure
mkdir -p ../../publish_tools/publish ../../publish_tools/secrecy
scp -q -F ~/.ssh/class_tensei.config -r 'devserver:class_tensei/tools/publish/*' ../../publish_tools/publish/
scp -q -F ~/.ssh/class_tensei.config devserver:class_tensei/tools/secrecy/avatar_leaks.py ../../publish_tools/secrecy/
[ -x ../../publish_venv/Scripts/python ] || { python -m venv ../../publish_venv && ../../publish_venv/Scripts/python -m pip install -q pypdf; }
../../publish_venv/Scripts/python ../../publish_tools/publish/scan_snapshot.py --git . --rev refs/heads/snapshot --base refs/remotes/origin/main \\
  --site ../../publish_tools/publish/github-site/site.json --allowlist ../../publish_tools/publish/github-site/allowlist.tsv \\
  --profile pc --pc-needles --secrets-dir ../../../.keys --identity "$IDENT" \\
  --avatar-stores ../../vrm ../../vrm_out ../../prism_out ../../avatars-samples
# 4. push (only after the go): GitHub must still be at the snapshot's parent; exactly this commit, only main, no tags
git fetch -q --no-tags origin +refs/heads/main:refs/remotes/origin/main
test "\$(git rev-parse refs/remotes/origin/main)" = $parent || { echo "GitHub main moved: STOP"; exit 1; }
git push origin $sha:refs/heads/main
# 5. after the push: on the server  tools/publish/github_publish.sh after-push $sha
#    and here the PC scan of a fresh anonymous clone (same command as step 3 with --git <fresh clone> --rev $sha)
EOF
    ;;
  after-push)   # after-push <sha>: fresh anonymous clone of GitHub, published = snapshot, all server scanners, no extras
    sha="${1:?usage: after-push <published sha>}"; https="$(site github.https)"; repo="${https#https://github.com/}"
    repo="${repo%.git}"; w="$(mktemp -d /tmp/ct_pubcheck.XXXXXX)"; trap 'rm -rf "$w"' EXIT; rc=0
    git clone -q --no-tags "$https" "$w/clone"
    c="$w/clone"; head="$(git -C "$c" rev-parse HEAD)"
    [ "$head" = "$sha" ] && echo "ok   GitHub main = $sha" || { echo "FAIL GitHub main is $head"; rc=1; }
    [ "$(git -C "$c" rev-parse "$sha^{tree}")" = "$(git -C "$PUB" rev-parse "$sha^{tree}")" ] \
      && echo "ok   tree equals the snapshot's" || { echo "FAIL tree differs"; rc=1; }
    echo "     commits on GitHub main: $(git -C "$c" rev-list --count HEAD)"
    echo "     author/committer: $(git -C "$c" log -n1 --format='%an <%ae> / %cn <%ce>' "$sha")"
    refs="$(git ls-remote "$https" | awk '{print $2}' | sort | tr '\n' ' ')"
    [ "$refs" = "HEAD refs/heads/main " ] && echo "ok   remote refs: $refs" || { echo "FAIL remote refs: $refs"; rc=1; }
    api() { curl -fsS -H "Accept: application/vnd.github+json" "https://api.github.com/repos/$repo/$1"; }
    "$PY" - "$(api actions/runs)" "$(api branches)" "$(api tags)" "$(api releases)" <<'PYEOF' || rc=1
import json, sys
runs, branches, tags, releases = (json.loads(x) for x in sys.argv[1:5])
ok = runs.get("total_count", 0) == 0 and [b["name"] for b in branches] == ["main"] and not tags and not releases
print(f"{'ok  ' if ok else 'FAIL'} GitHub API (anonymous): workflow runs {runs.get('total_count')}, branches "
      f"{[b['name'] for b in branches]}, tags {len(tags)}, releases {len(releases)}")
sys.exit(0 if ok else 1)
PYEOF
    base="$(git -C "$c" rev-parse "$sha^")"
    "$PY" "$S/scan_snapshot.py" --git "$c" --rev "$sha" --base "$base" --identity "$IDENT" "${scan_server[@]}" \
      --report "$REPORTS/$(git -C "$PUB" rev-parse --short=12 "$sha").published.json" | grep -v '^ALLOWED' || rc=1
    exit "$rc"
    ;;
  *) sed -n "2,17p" "$0"; exit 2 ;;
esac
