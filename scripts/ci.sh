#!/usr/bin/env bash
# Usage:  bash scripts/ci.sh             (PR checks)
#         bash scripts/ci.sh --shell     (Rust tests and both desktop build variants)
#         bash scripts/ci.sh --release   (Release tests, engine pins and installer)
#         SKIP_SHELL=1 bash scripts/ci.sh  (PR checks without Rust)
set -euo pipefail
cd "$(dirname "$0")/.."

mode=${1:-}
if [[ $# -gt 1 || ( -n "$mode" && "$mode" != --shell && "$mode" != --release ) ]]; then
  echo "Usage: bash scripts/ci.sh [--shell|--release]" >&2
  exit 2
fi

if [ -z "${DOTNET:-}" ]; then
  if command -v dotnet >/dev/null 2>&1; then
    DOTNET=dotnet
  elif command -v dotnet.exe >/dev/null 2>&1; then
    # Under WSL the Windows SDK is reachable through interop, but only with the .exe suffix.
    DOTNET=dotnet.exe
  else
    echo "dotnet not found on PATH (tried 'dotnet' and 'dotnet.exe')" >&2
    exit 127
  fi
fi

if [ -z "${NPM:-}" ]; then
  if command -v npm >/dev/null 2>&1; then
    NPM=npm
  elif command -v npm.cmd >/dev/null 2>&1; then
    NPM=npm.cmd
  else
    echo "npm not found on PATH" >&2
    exit 127
  fi
fi

check_shell() {
  echo "== publish the API sidecar =="
  "$DOTNET" publish src/Partner.Api -c Release -r win-x64 --self-contained true \
    -o src/Partner.Api/bin/Release/net10.0/win-x64/publish -v q --nologo

  echo "== pet-disabled frontend and shell =="
  PARTNER_PET=0 "$NPM" --prefix ui run build
  PARTNER_PET=0 node scripts/check-live2d-bundle.mjs
  PARTNER_PET=0 cargo build --manifest-path src-tauri/Cargo.toml

  echo "== default frontend and Rust tests =="
  PARTNER_PET=1 "$NPM" --prefix ui run build
  PARTNER_PET=1 node scripts/check-live2d-bundle.mjs
  PARTNER_PET=1 cargo test --manifest-path src-tauri/Cargo.toml
}

if [[ "$mode" == --shell ]]; then
  if [[ ${GITHUB_ACTIONS:-} == true || ! -d ui/node_modules ]]; then
    "$NPM" --prefix ui ci
  fi
  check_shell
  echo "Shell checks OK"
  exit 0
fi

echo "== docs (design-doc references still resolve) =="
# Cheap and first: source comments and docs pin documents by name and section, and a renamed section reads
# exactly like a valid one. See the script header for what it does and does not check.
node scripts/check-docs.mjs

echo "== css (scoped classes not inheriting a global box model) =="
# Same reasoning, one layer down: Vue scoped styles are additive, not isolating. Caught the thinking row
# inheriting the shell's grid. See the script header.
node scripts/check-css-names.mjs

echo "== color tokens (no literal values outside the token sheet) =="
node scripts/check-color-literals.mjs

echo "== shell build entrypoints =="
bash scripts/test-build-shell.sh

echo "== Live2D assets are untracked =="
tracked=$(git ls-files '*.moc3' '*live2dcubismcore*' '*.model3.json')
if [ -n "$tracked" ]; then
  echo "Live2D binaries must not be tracked:" >&2
  echo "$tracked" >&2
  exit 1
fi

configuration=Debug
if [[ "$mode" == --release ]]; then
  configuration=Release
  echo "== published engine pins =="
  node scripts/check-engine-pins.mjs
fi

echo "== build =="
"$DOTNET" build Partner.sln -c "$configuration" -v q --nologo

echo "== .NET tests =="
"$DOTNET" test Partner.sln -c "$configuration" --no-build --nologo -v q --logger "console;verbosity=normal"

echo "== smoke + capability gate =="
# PARTNER_DESKTOP_LIVE=1 runs the two desktop checks that take the reader's focus (minimize a real window,
# focus it back). Without it those two are reported as skipped, and the gate names desktop.minimized_window
# as *not verified* rather than regressed — a gate that goes red because someone's desktop was busy is a gate
# people learn to ignore. Set it on a quiet desktop to prove the full capability.
"$DOTNET" run --project src/Partner.Smoke -c "$configuration" --no-build -- \
  --verify-baseline capabilities/manifest.baseline.json

# The frontend's contract test starts the API binary, so it runs after the .NET build above.
echo "== frontend unit and contract tests =="
if [[ ${GITHUB_ACTIONS:-} == true || ! -d ui/node_modules ]]; then
  "$NPM" --prefix ui ci
fi
PARTNER_API_TEST_CONFIGURATION="$configuration" "$NPM" --prefix ui run test

if [[ "$mode" == --release ]]; then
  DOTNET="$DOTNET" NPM="$NPM" PARTNER_PET=1 env -u SKIP_INSTALLER bash scripts/build-shell.sh
  PARTNER_PET=1 node scripts/check-live2d-bundle.mjs
elif [[ -z ${SKIP_SHELL:-} ]] && command -v cargo >/dev/null 2>&1; then
  check_shell
else
  if [[ -z ${SKIP_SHELL:-} ]]; then
    echo "cargo not found on PATH — skipping the shell checks" >&2
  fi
  echo "== frontend typecheck and build =="
  "$NPM" --prefix ui run build
  node scripts/check-live2d-bundle.mjs
fi

echo "CI OK"
