#!/usr/bin/env bash
# Run from the repository root after a Release build. Keep verified downloads under artifacts/.
set -euo pipefail

version=v2.2.0
case "$(uname -s)" in
  Linux)
    archive=minimcp-linux-x64.tar.gz
    digest=e8d189eb4891489e9fb658e88820671fe40ea6ce3650bd1dcf787c07c4c0cb13
    extractor=tar
    ;;
  MINGW*|MSYS*)
    archive=minimcp-win-x64.zip
    digest=2192321b1e8c4bffed5a56c764dac7c913fd5980076dee46bf4ed7d0f6be7c6c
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
