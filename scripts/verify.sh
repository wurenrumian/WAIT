#!/usr/bin/env bash
# WAIT (w8) Unix verification: tests, NativeAOT publish (zero non-Jint IL warnings), CLI smoke checks.
# Usage: ./scripts/verify.sh [rid] [version]
#   rid     defaults to linux-x64 on Linux (or linux-arm64 on aarch64) and osx-arm64 on macOS arm64.
#   version optional SemVer override (e.g. 0.2.0); defaults to Directory.Build.props <Version>.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

detect_rid() {
  local os arch
  os="$(uname -s)"
  arch="$(uname -m)"
  case "$os" in
    Linux)
      case "$arch" in
        x86_64)  echo "linux-x64" ;;
        aarch64|arm64) echo "linux-arm64" ;;
        *) echo "Unsupported Linux arch: $arch" >&2; exit 1 ;;
      esac
      ;;
    Darwin)
      case "$arch" in
        arm64)  echo "osx-arm64" ;;
        x86_64) echo "osx-x64" ;;
        *) echo "Unsupported macOS arch: $arch" >&2; exit 1 ;;
      esac
      ;;
    *)
      echo "Unsupported OS: $os" >&2
      exit 1
      ;;
  esac
}

RID="${1:-$(detect_rid)}"
VERSION_OVERRIDE="${2:-}"
PUBLISH_DIR="out/verify/${RID}"

echo "== dotnet test (${RID})"
dotnet test WAIT.slnx -v q --nologo --logger "console;verbosity=minimal"

echo "== dotnet publish (NativeAOT ${RID})"
PUBLISH_ARGS=(
  publish src/Wait.Cli/Wait.Cli.csproj
  -c Release
  -r "$RID"
  -o "$PUBLISH_DIR"
  --nologo
)
if [[ -n "$VERSION_OVERRIDE" ]]; then
  PUBLISH_ARGS+=("-p:Version=${VERSION_OVERRIDE}")
fi

PUBLISH_LOG="$(mktemp)"
trap 'rm -f "$PUBLISH_LOG"' EXIT

if ! dotnet "${PUBLISH_ARGS[@]}" 2>&1 | tee "$PUBLISH_LOG"; then
  echo "dotnet publish failed" >&2
  exit 1
fi

# IL2xxx/IL3xxx are failures unless they originate from Jint's own internals.
if grep -E '\b(IL2|IL3)[0-9]{3}\b' "$PUBLISH_LOG" > /dev/null; then
  BLOCKING="$(grep -E '\b(IL2|IL3)[0-9]{3}\b' "$PUBLISH_LOG" | grep -Eiv '(jint\.dll[[:space:]]*:[[:space:]]*warning[[:space:]]+IL(2104|3053|2026)|ILC[[:space:]]*:.*IL2026:[[:space:]]*Jint\.)' || true)"
  if [[ -n "$BLOCKING" ]]; then
    echo "NativeAOT/trimming warnings found:" >&2
    echo "$BLOCKING" >&2
    exit 1
  fi
  ALLOWED_COUNT="$(grep -Ec '\b(IL2|IL3)[0-9]{3}\b' "$PUBLISH_LOG" || true)"
  echo "allowed Jint-internal IL warnings: ${ALLOWED_COUNT}"
fi

BIN="${REPO_ROOT}/${PUBLISH_DIR}/w8"
if [[ ! -x "$BIN" ]]; then
  echo "missing executable: $BIN" >&2
  exit 1
fi

if [[ "$(uname -s)" == "Darwin" ]]; then
  echo "== codesign (ad-hoc verify)"
  if ! codesign --verify --strict "$BIN" 2>/dev/null; then
    codesign --force --sign - "$BIN"
  fi
  codesign --verify --strict "$BIN"
fi

echo "== smoke: --version"
"$BIN" --version

echo "== smoke: doctor"
"$BIN" doctor

echo "== smoke: memory --json"
MEM_JSON="$("$BIN" memory --json)"
echo "$MEM_JSON"
echo "$MEM_JSON" | grep -q '"pid"'

echo "== smoke: config schema"
SCHEMA_JSON="$("$BIN" config schema)"
echo "$SCHEMA_JSON" | grep -q '"\$schema"'

echo "verify (${RID}): OK"
