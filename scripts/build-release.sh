#!/usr/bin/env bash
set -euo pipefail

# Cross-platform unified build script for Filer (builds frontend + publishes win-x64 desktop host + portable zip + SHA256SUMS).
# Note: Building the Inno Setup .exe installer requires Windows (use scripts/build-release.ps1 on Windows).

VERSION="${1:-1.0.0}"
VERSION="${VERSION#v}"
VERSION="${VERSION#V}"
CONFIGURATION="${CONFIGURATION:-Release}"
RUNTIME="${RUNTIME:-win-x64}"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
FRONTEND_DIR="${REPO_ROOT}/frontend"
DESKTOP_PROJECT="${REPO_ROOT}/backend/src/Filer.Desktop/Filer.Desktop.csproj"
PUBLISH_DIR="${REPO_ROOT}/artifacts/publish/${RUNTIME}"
STAGING_DIR="${REPO_ROOT}/artifacts/staging/Filer-${VERSION}-${RUNTIME}"
RELEASE_DIR="${OUTPUT_DIR:-${REPO_ROOT}/artifacts/release}"

echo "=== Filer Release Build (Version=${VERSION}, Configuration=${CONFIGURATION}, Runtime=${RUNTIME}) ==="

# 1. Build frontend
pushd "${FRONTEND_DIR}" >/dev/null
if [[ -f package-lock.json ]]; then
  npm --prefix . ci
else
  npm --prefix . install
fi
npm --prefix . run build
popd >/dev/null

test -f "${FRONTEND_DIR}/dist/index.html"

# 2. Publish .NET desktop host (win-x64 self-contained)
rm -rf "${PUBLISH_DIR}"
mkdir -p "${PUBLISH_DIR}" "${RELEASE_DIR}"

dotnet publish "${DESKTOP_PROJECT}" \
  --configuration "${CONFIGURATION}" \
  --runtime "${RUNTIME}" \
  --self-contained true \
  -p:Version="${VERSION}" \
  -p:DebugSymbols=false \
  -p:DebugType=none \
  --output "${PUBLISH_DIR}"

# 3. Verify frontend dist and executable
if [[ ! -f "${PUBLISH_DIR}/dist/index.html" ]]; then
  mkdir -p "${PUBLISH_DIR}/dist"
  cp -R "${FRONTEND_DIR}/dist/." "${PUBLISH_DIR}/dist/"
fi

test -f "${PUBLISH_DIR}/Filer.Desktop.exe"
test -f "${PUBLISH_DIR}/dist/index.html"

for doc in LICENSE README.md README.zh-CN.md; do
  if [[ -f "${REPO_ROOT}/${doc}" ]]; then
    cp "${REPO_ROOT}/${doc}" "${PUBLISH_DIR}/${doc}"
  fi
done

# 4. Package portable ZIP
rm -rf "${STAGING_DIR}"
mkdir -p "${STAGING_DIR}"
cp -R "${PUBLISH_DIR}/." "${STAGING_DIR}/"

PORTABLE_ZIP="${RELEASE_DIR}/Filer-${VERSION}-${RUNTIME}-portable.zip"
rm -f "${PORTABLE_ZIP}"

python3 - "${STAGING_DIR}" "${PORTABLE_ZIP}" <<'PYEOF'
import os
import sys
import zipfile

staging_dir = os.path.abspath(sys.argv[1])
zip_path = os.path.abspath(sys.argv[2])
parent_dir = os.path.dirname(staging_dir)

with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for root, _, files in os.walk(staging_dir):
        for fname in sorted(files):
            full_path = os.path.join(root, fname)
            rel_path = os.path.relpath(full_path, parent_dir)
            zf.write(full_path, rel_path)
PYEOF

# 5. Generate SHA256SUMS.txt
pushd "${RELEASE_DIR}" >/dev/null
sha256sum "$(basename "${PORTABLE_ZIP}")" > SHA256SUMS.txt
popd >/dev/null

echo "=== Release artifacts ready in: ${RELEASE_DIR} ==="
cat "${RELEASE_DIR}/SHA256SUMS.txt"
