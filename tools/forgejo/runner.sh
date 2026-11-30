#!/usr/bin/env bash
# class_tensei Forgejo Actions runner (REQ-0009, DG-2). Run by class-tensei-runner.service (Restart=always).
# Each invocation starts ONE fresh container (`docker run --rm`) that waits for one job, runs it with the
# `host` executor inside the container, and exits — so no state (files, processes) survives between jobs.
# The container: no docker socket, not privileged, no-new-privileges, capped CPU/RAM/pids, the host dotnet SDK
# read-only, a NuGet cache volume, and only the runner credential (tmpfs, read-only). No other secret.
#   runner.sh            run one job (blocking)
#   runner.sh build      build the image class-tensei-ci:1
#   runner.sh prune      trim the runner NuGet cache (> 3 GB); never prunes docker objects
#   runner.sh probe CMD  run CMD in a job container configured exactly like a real job (isolation tests)
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
state="${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}"
runtime="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}/class-tensei/runner"
image="class-tensei-ci:1"
secret_file="$HOME/secrets/class_tensei/forgejo_runner_token"

case "${1:-run}" in
  build)
    # Rebuild and remove OUR previous image by id (never a global prune: the docker daemon is shared).
    old_id=$(docker image inspect -f "{{.Id}}" "$image" 2>/dev/null || true)
    docker build -q -t "$image" "$repo/tools/ci"
    new_id=$(docker image inspect -f "{{.Id}}" "$image")
    if [[ -n "$old_id" && "$old_id" != "$new_id" ]]; then docker rmi "$old_id" >/dev/null 2>&1 || true; fi
    exit 0 ;;
  prune)
    # Trims only our NuGet cache. No docker prune of any kind (shared daemon).
    size=$(du -sm "$state/forgejo/runner-cache/nuget" 2>/dev/null | cut -f1 || echo 0)
    if [[ "${size:-0}" -gt 3072 ]]; then rm -rf "$state/forgejo/runner-cache/nuget"; fi
    exit 0 ;;
  run|probe) ;;
  *) echo "usage: $0 [run|build|prune|probe CMD]" >&2; exit 2 ;;
esac

[[ -f "$secret_file" ]] || { echo "runner secret missing (run provision.py)" >&2; exit 1; }
docker image inspect "$image" >/dev/null 2>&1 || docker build -q -t "$image" "$repo/tools/ci" >/dev/null

# Runner credential: uuid = the first 16 chars of the shared secret as bytes; token = the whole secret.
umask 077
mkdir -p "$runtime" "$state/forgejo/runner-cache/nuget"
python3 - "$secret_file" "$runtime" <<'PY'
import sys, pathlib
sec = pathlib.Path(sys.argv[1]).read_text().strip()
out = pathlib.Path(sys.argv[2])
h = sec[:16].encode().hex()
uuid = f"{h[0:8]}-{h[8:12]}-{h[12:16]}-{h[16:20]}-{h[20:32]}"
(out / "token").write_text(sec)
(out / "config.yaml").write_text(f"""log: {{level: warn, job_level: info}}
runner:
  capacity: 1
  timeout: 30m
  shutdown_timeout: 30s
  fetch_timeout: 30s
  fetch_interval: 3s
  report_interval: 2s
  labels: ["tensei:host"]
  envs: {{CLASS_TENSEI_CI: "1"}}
cache: {{enabled: false}}
host: {{workdir_parent: /home/runner/work}}
server:
  connections:
    class:
      url: http://forgejo:3000/
      uuid: {uuid}
      token_url: file:/run/runner/token
      labels: ["tensei:host"]
""")
PY

docker_args=(--rm
  --network class-tensei-git --add-host forgejo:172.31.240.10 --add-host reviewer:172.31.240.20
  --cpus 2 --memory 3g --memory-swap 3g --pids-limit 512 --security-opt no-new-privileges:true
  --cap-drop ALL --read-only --tmpfs /tmp:size=512m,exec --tmpfs /home/runner:size=2g,exec,uid=1000,gid=1000
  -v "$state/toolchains/dotnet:/opt/dotnet:ro"
  -v "$state/forgejo/runner-cache/nuget:/cache/nuget"
  -v "$runtime:/run/runner:ro")
if [[ "${1:-run}" == probe ]]; then
  shift
  exec docker run "${docker_args[@]}" --name "class-tensei-runner-probe" "$image" "$@"
fi
exec docker run "${docker_args[@]}" --name "class-tensei-runner-job" "$image"   forgejo-runner one-job --config /run/runner/config.yaml --wait
