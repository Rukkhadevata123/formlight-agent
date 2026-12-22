#!/usr/bin/env bash
# Run from the repository root after a Release build. Keep verified downloads under artifacts/.
set -euo pipefail

version=v2.0.1
case "$(uname -s)" in
  Linux)
    archive=minimcp-linux-x64.tar.gz
    digest=d835103b125ff16f39ac267e62d1f61b7fb8bcdc91f1beb00d7481b9ab4b0483
    extractor=tar
    ;;
  MINGW*|MSYS*)
    archive=minimcp-win-x64.zip
    digest=3e84c32e58a65d63fd778ba0c0c829c2324e2b44494299ee935317b1ae1eb5d9
    # Windows bsdtar reads zip files. Git Bash's GNU tar does not.
    extractor="$SYSTEMROOT/System32/tar.exe"
    ;;
  *) echo "Use Linux x64 or Git Bash on Windows x64." >&2; exit 2 ;;
esac

dir="artifacts/$version/$archive.files"
file="artifacts/$version/$archive"
mkdir -p "$dir"
if [[ ! -f "$file" ]]; then
  curl -fLsS --retry 2 --remove-on-error -o "$file" \
    "https://github.com/Rukkhadevata123/formlight-minimcp/releases/download/$version/$archive"
fi
echo "$digest  $file" | sha256sum -c -
"$extractor" -xf "$file" -C "$dir" cli
dotnet run --project tests/Formlight.Agent.Checks -c Release --no-build -- --minimcp "$dir/cli/minimcp.dll"
