#!/usr/bin/env bash
set -euo pipefail
destination=${1:?Provide a fresh source directory}
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
revision=7c26f1012c2951441233dce4ef309753fc76165d
frontend_sha=4e137046ef350ca847bff145824ed2ffe9948a05c39a6e269b80c69eb13fc636

git clone --quiet --depth 1 --branch v4.2.10 https://github.com/OpenListTeam/OpenList.git "$destination"
test "$(git -C "$destination" rev-parse HEAD)" = "$revision"
git -C "$destination" apply "$here/windows-google-proxy.patch"

asset=$(mktemp)
trap 'rm -f "$asset"' EXIT
curl -qfsSL --retry 2 --max-time 120 --proto '=https' \
  https://github.com/OpenListTeam/OpenList-Frontend/releases/download/v4.2.10/openlist-frontend-dist-v4.2.10.tar.gz -o "$asset"
printf '%s  %s\n' "$frontend_sha" "$asset" | sha256sum -c
tar -xzf "$asset" -C "$destination/public/dist"
