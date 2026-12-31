#!/usr/bin/env bash
# Cross-platform build, test, and Windows release archive packager for CS2M.
set -euo pipefail

VERSION="${1:-1.7.0}"
CONFIG="${2:-Release}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
STAGE_ROOT="$REPO_ROOT/artifacts/release-stage"
MOD_DIR="$STAGE_ROOT/Mods/CS2M"
DIST_DIR="$REPO_ROOT/dist"

node "$REPO_ROOT/scripts/check-release-version.cjs" "$VERSION"
rm -rf "$STAGE_ROOT"
mkdir -p "$MOD_DIR" "$DIST_DIR"

BUILD_ARGS=(-c "$CONFIG" -p:SkipUIBuild=true)
if [[ -n "${CSII_MANAGED_PATH:-}" ]]; then
    BUILD_ARGS+=(-p:CSII_MANAGED_PATH="$CSII_MANAGED_PATH")
fi

echo "[1/4] Building CS2M solution ($CONFIG)..."
dotnet build "$REPO_ROOT/CS2M.sln" "${BUILD_ARGS[@]}"

if [[ "${SKIP_TESTS:-0}" != "1" ]]; then
    echo "[2/4] Running NUnit test suite (net8.0)..."
    dotnet test "$REPO_ROOT/CS2M.Test/CS2M.Test.csproj" -c "$CONFIG" -f net8.0 --no-build --logger "console;verbosity=normal"
else
    echo "[2/4] Skipping unit tests (SKIP_TESTS=1)."
fi

echo "[3/4] Building CS2M.UI (production bundle)..."
(
    cd "$REPO_ROOT/CS2M.UI"
    if [[ ! -d node_modules ]]; then
        npm ci
    fi
    CSII_USERDATAPATH="$STAGE_ROOT" npm run build
)

echo "[4/4] Packaging Windows release archive..."
BIN_DIR="$REPO_ROOT/CS2M/bin/$CONFIG/net472"
cp -f "$REPO_ROOT/CS2M.Updater/bin/$CONFIG/net472/CS2M.Updater.exe" "$MOD_DIR/"
cp -f "$BIN_DIR/CS2M.dll" "$BIN_DIR/CS2M.API.dll" "$BIN_DIR/CS2M.BaseGame.dll" "$MOD_DIR/"
cp -rf "$BIN_DIR/lang" "$MOD_DIR/"
cp -f "$REPO_ROOT/LICENSE" "$REPO_ROOT/README.md" "$MOD_DIR/"

for req in CS2M.dll CS2M.API.dll CS2M.BaseGame.dll CS2M.mjs CS2M.css; do
    if [[ ! -f "$MOD_DIR/$req" ]]; then
        echo "ERROR: missing required release artifact: $MOD_DIR/$req" >&2
        exit 1
    fi
done

ZIP_NAME="CS2M-${VERSION}-win-x64.zip"
ZIP_PATH="$DIST_DIR/$ZIP_NAME"
rm -f "$ZIP_PATH"
if command -v zip >/dev/null 2>&1; then
    (cd "$STAGE_ROOT/Mods" && zip -rq "$ZIP_PATH" CS2M)
else
    (cd "$STAGE_ROOT/Mods" && python3 -m zipfile -c "$ZIP_PATH" CS2M)
fi

(cd "$DIST_DIR" && sha256sum "$ZIP_NAME" > SHA256SUMS.txt)
echo "Release archive ready: $ZIP_PATH"
cat "$DIST_DIR/SHA256SUMS.txt"
