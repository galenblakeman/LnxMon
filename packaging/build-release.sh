#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."
runtime=${1:?Usage: bash packaging/build-release.sh linux-x64|linux-arm64}
case "$runtime" in
    linux-x64) architecture=amd64 ;;
    linux-arm64) architecture=arm64 ;;
    *) echo "Unsupported runtime: $runtime" >&2; exit 1 ;;
esac

project=src/LnxMon/LnxMon.csproj
version=$(dotnet msbuild "$project" -getProperty:Version -nologo)
if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo "Expected a stable MAJOR.MINOR.PATCH version, got: $version" >&2
    exit 1
fi
if [[ ${GITHUB_REF_TYPE:-} == tag && ${GITHUB_REF_NAME:-} != "v$version" ]]; then
    echo "Release tag must match v$version." >&2
    exit 1
fi

output="$PWD/artifacts/releases/$runtime"
mkdir -p "$output"
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT

release_properties=(-p:LnxMonReleaseBuild=true -p:SelfContained=true)
bash src/LnxMon/PerformanceTests/Vulkan/build.sh "$stage/vulkan"
"${CC:-cc}" -std=c11 -O2 -Wall -Wextra -Werror src/LnxMon/PerformanceTests/Disk/worker.c \
    -o "$stage/lnxmon-disk-worker"
desktop_properties=(-p:LnxMonVulkanWorker="$stage/vulkan/lnxmon-vulkan-worker"
    -p:LnxMonDiskWorker="$stage/lnxmon-disk-worker")
# Keep the same locked restore for folder and single-file publishes.
portable_properties=(-p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
    -p:EnableCompressionInSingleFile=false -p:DebugType=embedded -p:EnableSingleFileAnalyzer=false)
dotnet restore "$project" --locked-mode "${release_properties[@]}"
bundle="LnxMon-$version-$runtime"
dotnet publish "$project" --no-restore -c Release -r "$runtime" "${release_properties[@]}" \
    "${portable_properties[@]}" "${desktop_properties[@]}" -o "$stage/$bundle"
tar -C "$stage" -czf "$output/$bundle.tar.gz" "$bundle"

package="$stage/deb"
desktop_id=io.github.galenblakeman.LnxMon
install -d "$package/DEBIAN" "$package/usr/lib/lnxmon" "$package/usr/bin"
dotnet publish "$project" --no-restore -c Release -r "$runtime" "${release_properties[@]}" \
    "${desktop_properties[@]}" -p:LnxMonPackageManager=APT -o "$package/usr/lib/lnxmon"
ln -s ../lib/lnxmon/LnxMon "$package/usr/bin/lnxmon"
install -Dm644 "packaging/$desktop_id.desktop" "$package/usr/share/applications/$desktop_id.desktop"
install -Dm644 src/LnxMon/Assets/LnxMon.png "$package/usr/share/icons/hicolor/256x256/apps/$desktop_id.png"
cat > "$package/DEBIAN/control" <<CONTROL
Package: lnxmon
Version: $version
Architecture: $architecture
Maintainer: Galen Blakeman
Section: utils
Priority: optional
Depends: libc6 (>= 2.35), libgcc-s1, libstdc++6, zlib1g, libssl3t64 | libssl3, libicu78 | libicu77 | libicu76 | libicu74 | libicu72 | libicu70, libfontconfig1, libx11-6, libx11-xcb1, libxcb1, libice6, libsm6, libxext6
Recommends: libvulkan1
Homepage: https://github.com/galenblakeman/LnxMon
Description: Linux resource monitor
 Monitor CPU, memory, disks, networking and GPU activity in a desktop dashboard.
CONTROL
deb="LnxMon-${version}_${architecture}.deb"
dpkg-deb --root-owner-group --build "$package" "$output/$deb"
headless_assets=()
for host in Cli Mcp; do
    binary="lnxmon-${host,,}"
    project="src/LnxMon.$host/LnxMon.$host.csproj"
    headless_bundle="LnxMon-$host-$version-$runtime"
    headless_deb="LnxMon-$host-${version}_${architecture}.deb"
    headless_package="$stage/deb-$host"
    install -d "$headless_package/DEBIAN" "$headless_package/usr/lib/$binary" "$headless_package/usr/bin"
    dotnet restore "$project" --locked-mode "${release_properties[@]}"
    dotnet publish "$project" --no-restore -c Release -r "$runtime" "${release_properties[@]}" \
        "${portable_properties[@]}" -o "$stage/$headless_bundle"
    tar -C "$stage" -czf "$output/$headless_bundle.tar.gz" "$headless_bundle"
    dotnet publish "$project" --no-restore -c Release -r "$runtime" "${release_properties[@]}" \
        -o "$headless_package/usr/lib/$binary"
    ln -s "../lib/$binary/$binary" "$headless_package/usr/bin/$binary"
    if [[ $host == Cli ]]; then
        install -Dm644 packaging/lnxmon-collector.service "$headless_package/usr/lib/systemd/user/lnxmon-collector.service"
    fi
    cat > "$headless_package/DEBIAN/control" <<CONTROL
Package: $binary
Version: $version
Architecture: $architecture
Maintainer: Galen Blakeman
Section: utils
Priority: optional
Depends: libc6 (>= 2.35), libgcc-s1, libstdc++6, zlib1g, libssl3t64 | libssl3, libicu78 | libicu77 | libicu76 | libicu74 | libicu72 | libicu70
Homepage: https://github.com/galenblakeman/LnxMon
Description: LnxMon $host for headless Linux resource monitoring
CONTROL
    dpkg-deb --root-owner-group --build "$headless_package" "$output/$headless_deb"
    headless_assets+=("$headless_bundle.tar.gz" "$headless_deb")
done
(
    cd "$output"
    sha256sum "$bundle.tar.gz" "$deb" "${headless_assets[@]}" > "SHA256SUMS-$runtime.txt"
    sha256sum -c "SHA256SUMS-$runtime.txt"
)
