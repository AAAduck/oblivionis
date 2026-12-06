#!/usr/bin/env bash
set -euo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
args=()
case "${1:-}" in
    --sync-desktop) args+=(-SyncDesktop); shift ;;
    -h|--help) echo 'Usage: ./build.sh [--sync-desktop]'; exit 0 ;;
esac
if (($#)); then echo "Unknown argument: $1" >&2; exit 2; fi

ps1="$script_dir/build.ps1"
if command -v cygpath >/dev/null 2>&1; then ps1="$(cygpath -w "$ps1")"; fi
for shell in pwsh.exe pwsh powershell.exe powershell; do
    if command -v "$shell" >/dev/null 2>&1; then
        exec "$shell" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "$ps1" "${args[@]}"
    fi
done
echo 'PowerShell is required.' >&2
exit 127
