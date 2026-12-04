#!/usr/bin/env bash
# Build core/Plugins/MoonSharp.Interpreter.dll from the vendored, patched MoonSharp sources (REQ-0031).
#   tools/moonsharp/build.sh          build and replace the DLL (then commit it together with the sources)
#   tools/moonsharp/build.sh --check  only check that the committed DLL was built from the sources as they are
# The DLL carries the SHA-256 digest of its sources (AssemblyMetadata "TenseiSourceDigest"); Tensei.Library.Tests
# (MoonSharpBuildTests) recomputes it, so a source change without a rebuilt DLL fails the tests. The same DLL is loaded
# by the dotnet builds and by Unity (the cabinet player): both runtimes execute the same IL.
set -euo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
ms="$here/core/MoonSharp~"
dll="$here/core/Plugins/MoonSharp.Interpreter.dll"
DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/class_tensei_state/toolchains/dotnet/dotnet")}"

digest() {   # sha256 over "<path>\n<sha256 of content>\n" of every source file, sorted by path (LF line endings in git)
  (cd "$ms" && find src -type f -name '*.cs' | LC_ALL=C sort | while read -r f; do printf '%s\n%s\n' "$f" "$(sha256sum "$f" | cut -d' ' -f1)"; done; \
   printf '%s\n%s\n' "MoonSharp.Interpreter.csproj" "$(sha256sum MoonSharp.Interpreter.csproj | cut -d' ' -f1)") | sha256sum | cut -d' ' -f1
}

d="$(digest)"
if [ "${1:-}" = "--check" ]; then
  have="$(strings "$dll" | grep -o '[0-9a-f]\{64\}' | head -n 1 || true)"
  [ "$have" = "$d" ] && { echo "MoonSharp.Interpreter.dll matches its sources ($d)"; exit 0; }
  echo "MoonSharp.Interpreter.dll was not built from these sources (dll $have, sources $d): run tools/moonsharp/build.sh"; exit 1
fi
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT
"$DOTNET" build "$ms/MoonSharp.Interpreter.csproj" -c Release -nologo -v q -nodeReuse:false -p:UseSharedCompilation=false \
  -p:TenseiSourceDigest="$d" -o "$out" >/dev/null
cp "$out/MoonSharp.Interpreter.dll" "$dll"
rm -rf "$here/core/artifacts~/obj/MoonSharp.Interpreter" "$here/core/artifacts~/bin/MoonSharp.Interpreter"
echo "built $dll ($(stat -c %s "$dll") bytes, sources $d)"
