#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."
runtime=${1:?Usage: bash packaging/smoke-release.sh linux-x64|linux-arm64}
case "$runtime" in
    linux-x64) architecture=amd64 ;;
    linux-arm64) architecture=arm64 ;;
    *) echo "Unsupported runtime: $runtime" >&2; exit 1 ;;
esac
if [[ ${2:-} != --current-display ]]; then
    exec xvfb-run -a bash "$0" "$runtime" --current-display
fi

version=$(dotnet msbuild src/LnxMon/LnxMon.csproj -getProperty:Version -nologo)
bundle="LnxMon-$version-$runtime"
assets="$PWD/artifacts/releases/$runtime"
stage=$(mktemp -d)
app=
cleanup() {
    if [[ -n "$app" ]]; then
        kill "$app" 2>/dev/null || true
        wait "$app" 2>/dev/null || true
    fi
    rm -rf -- "$stage"
}
trap cleanup EXIT
cd "$assets"
sha256sum --strict -c "SHA256SUMS-$runtime.txt"
tar -xf "$bundle.tar.gz" -C "$stage"
test "$(find "$stage/$bundle" -mindepth 1 ! -path "$stage/$bundle/LnxMon" -print -quit)" = ""
dpkg-deb -x "LnxMon-${version}_${architecture}.deb" "$stage/package"
desktop-file-validate "$stage"/package/usr/share/applications/*.desktop

export XDG_STATE_HOME="$stage/state" XDG_CONFIG_HOME="$stage/config" XDG_DATA_HOME="$stage/data"
export DOTNET_BUNDLE_EXTRACT_BASE_DIR="$stage/dotnet"
collector_unit="$stage/package/usr/lib/systemd/user/lnxmon-collector.service"
grep -Fxq 'ExecStart=/usr/bin/lnxmon --collect' "$collector_unit"
env -u DISPLAY -u WAYLAND_DISPLAY "$stage/package/usr/bin/lnxmon" --collect &
app=$!
archive="$XDG_STATE_HOME/lnxmon/background/trends.json.gz"
for attempt in {1..40}; do
    kill -0 "$app" 2>/dev/null || break
    [[ ! -s "$archive" ]] || break
    sleep .25
done
test -s "$archive"
kill -TERM "$app"
wait "$app"
app=
gzip -t "$archive"
recent="$XDG_STATE_HOME/lnxmon/background/recent-$(cat /proc/sys/kernel/random/boot_id).lnxincident"
test -s "$recent"
gzip -t "$recent"
echo "Desktop Debian collector checkpointed without a display or CLI package"

for exe in "$stage/$bundle/LnxMon" "$stage/package/usr/bin/lnxmon"; do
    "$exe" &
    app=$!
    window=
    for attempt in {1..100}; do
        kill -0 "$app" 2>/dev/null || break
        while read -r id; do
            if [[ "$(xprop -id "$id" _NET_WM_PID 2>/dev/null || true)" == *" = $app" ]] &&
               xwininfo -id "$id" | grep -q IsViewable; then
                window=$id
                break
            fi
        done < <(xwininfo -root -tree | awk '/"LnxMon"/ { print $1 }')
        [[ -z "$window" ]] || break
        sleep .25
    done
    if [[ -z "$window" ]]; then
        echo "LnxMon did not open a window from $exe" >&2
        exit 1
    fi
    echo "LnxMon opened from $exe"
    kill "$app"
    wait "$app" 2>/dev/null || true
    app=
done
