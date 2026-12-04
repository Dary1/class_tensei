#!/usr/bin/env bash
# Prove that a public snapshot stands alone (REQ-0020): a clone of the publish clone at REF (default: branch snapshot)
# is built and its own non-infrastructure tests run inside the CI job image (class-tensei-ci, tools/ci/Dockerfile) with
# NOTHING of the work environment mounted — no private repo, no secrets, no state dir, no work repository; only the
# tree, the vanilla .NET 8 SDK (read-only) and the uv binary (read-only). NuGet and PyPI packages and Python 3.12 are
# downloaded fresh into throwaway directories.
#   tools/publish/standalone_check.sh [REF [OUT_DIR]]          exit = number of failed steps (logs in OUT_DIR)
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/env.sh"
ref="${1:-snapshot}"
PUB="${CT_PUBLISH_CLONE:-$CLASS_TENSEI_STATE/publish/github}"
out="${2:-/tmp/ct_standalone_out}"
w="$(mktemp -d /tmp/ct_standalone.XXXXXX)"
trap 'docker rm -f ct-standalone-$$ >/dev/null 2>&1; rm -rf "$w"' EXIT
mkdir -p "$out" "$w/nuget"
git clone -q --no-tags --branch "$ref" "$PUB" "$w/src" || exit 99
git -C "$w/src" log --format='%h %an <%ae> %s' -n 2 > "$out/commits.txt"
uv_bin="$(readlink -f "$CLASS_TENSEI_STATE/toolchains/bin/uv")"
cat > "$w/run.sh" <<'EOS'
set -uo pipefail
cd /home/runner/src
fail=0
step() { local n="$1"; shift; echo "=== $n"; if "$@" > "/out/$n.log" 2>&1; then echo "PASS $n"; else echo "FAIL $n"; fail=$((fail+1)); fi; tail -n 4 "/out/$n.log"; }
step python uv venv -q -p 3.12 /tmp/venv
step python-deps uv pip install -q -p /tmp/venv -e "vision[test]"
export PRISM_PY=/tmp/venv/bin/python VISION_PY=/tmp/venv/bin/python     # the server's prism tests run the vision code
step dotnet-build dotnet build Tensei.sln -c Release --nologo -warnaserror
step dotnet-test dotnet test Tensei.sln -c Release --nologo --no-build --filter "Category!=Perf"   # perf checks: not in a CPU-limited container (REQ-0029)
step server-build dotnet build server/Tensei.Server.sln -c Release --nologo
step server-test dotnet test server/tests/Tensei.Server.Tests -c Release --no-build --nologo \
  --filter "Category=Unit|Category=Integration|Category=Security" -- RunConfiguration.MaxCpuCount=1
# every vision test, the service end-to-end and prism suites included (REQ-0024; tests that need pdftoppm skip with a reason)
step vision-tests bash -c 'cd vision && /tmp/venv/bin/python -m pytest -q -p no:cacheprovider -rs'
# every other Python test of the snapshot, discovered (tools/py_tests.py, REQ-0024): a test file that yields no result
# fails the step; tests that need the work environment skip with a stated reason (count and reasons below)
step tools-tests /tmp/venv/bin/python tools/py_tests.py --elsewhere vision/tests=vision-tests --json /out/tools-tests.json
sed -n '/^SKIPPED [0-9]/,/^\(ok\|FAIL\)/p' /out/tools-tests.log
step docs-checks bash -c '/tmp/venv/bin/python tools/docs/check_links.py && /tmp/venv/bin/python tools/docs/check_paths.py'
echo "FAILED_STEPS $fail"
exit "$fail"
EOS
docker run --rm --name "ct-standalone-$$" --cpus 4 --memory 8g --pids-limit 4096 \
  -v "$DOTNET_ROOT:/opt/dotnet:ro" -v "$uv_bin:/usr/local/bin/uv:ro" \
  -v "$w/src:/home/runner/src" -v "$w/nuget:/cache/nuget" -v "$out:/out" -v "$w/run.sh:/run.sh:ro" \
  -e UV_CACHE_DIR=/tmp/uv-cache -e UV_PYTHON_INSTALL_DIR=/tmp/uv-python -e UV_PYTHON_PREFERENCE=only-managed \
  --tmpfs /tmp:size=8g,exec \
  class-tensei-ci:1 bash /run.sh 2>&1 | tee "$out/summary.log"
exit "${PIPESTATUS[0]}"
