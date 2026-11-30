# class_tensei toolchain environment for devserver. Source it, do not execute it:
#   . ~/class_tensei/tools/env.sh
# Gives: dotnet (8 SDK), uv/uvx (Python 3.12 managed by uv), dashboard helpers (ct_event, ct_publish_test,
# ct_usage). Everything lives under ~/class_tensei_state; nothing else in $HOME is used or changed.

CLASS_TENSEI_STATE="${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}"
CLASS_TENSEI_MAIN="${CLASS_TENSEI_MAIN:-$HOME/class_tensei}"
export CLASS_TENSEI_STATE CLASS_TENSEI_MAIN
export CLASS_TENSEI_DASH_DATA="${CLASS_TENSEI_DASH_DATA:-$CLASS_TENSEI_STATE/dashboard/data}"
export CLASS_TENSEI_VENVS="$CLASS_TENSEI_STATE/venvs"

# .NET 8 SDK (dotnet-install, no sudo). CLI home and NuGet cache are ours, not ~/.dotnet / ~/.nuget.
export DOTNET_ROOT="$CLASS_TENSEI_STATE/toolchains/dotnet"
export DOTNET_CLI_HOME="$CLASS_TENSEI_STATE/toolchains/dotnet-home"
export NUGET_PACKAGES="$CLASS_TENSEI_STATE/cache/nuget"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
# Shared server: no lingering MSBuild / compiler server processes after a build.
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false

# uv-managed Python 3.12 (interpreters and cache under our state dir).
export UV_PYTHON_INSTALL_DIR="$CLASS_TENSEI_STATE/toolchains/uv-python"
export UV_CACHE_DIR="$CLASS_TENSEI_STATE/cache/uv"
export UV_PYTHON_PREFERENCE=only-managed
export UV_PYTHON=3.12

_ct_path_prepend() { case ":$PATH:" in *":$1:"*) ;; *) PATH="$1:$PATH" ;; esac; }
_ct_path_prepend "$DOTNET_CLI_HOME/.dotnet/tools"
_ct_path_prepend "$CLASS_TENSEI_STATE/toolchains/bin"
_ct_path_prepend "$DOTNET_ROOT"
export PATH
unset -f _ct_path_prepend

# Dashboard helpers (always the main checkout's copy, so every worktree logs the same way).
ct_event()        { "$CLASS_TENSEI_MAIN/tools/dash/event.sh" "$@"; }
ct_publish_test() { python3 "$CLASS_TENSEI_MAIN/tools/dash/publish_test.py" "$@"; }
ct_usage()        { "$CLASS_TENSEI_MAIN/tools/dash/usage.sh" "$@"; }
