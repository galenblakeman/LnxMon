# Build and release LnxMon

[User guides](USER-GUIDE.md) · [Parity status](PARITY.md)

## Build and run

Install the .NET 10 SDK selected by `global.json`. On Linux, run:

```sh
dotnet restore LnxMon.slnx --locked-mode -m:1
dotnet build LnxMon.slnx --no-restore -m:1
dotnet test tests/MonCore.Linux.Tests/MonCore.Linux.Tests.csproj --no-restore
dotnet run --project src/LnxMon --no-restore
```

Desktop checks use Linux X11. Native Wayland remains unverified. The collector requires mounted `/proc` and `/sys` filesystems. A Windows build is useful for compilation, but the desktop deliberately does not start Linux sampling there. Network access may be needed for the initial Avalonia and test-package restore. The pinned MonCore package is in `dependencies/packages`.

The desktop release builds an architecture-specific Vulkan worker with a C11 compiler, `libvulkan-dev` and `glslang-tools`. For local testing, build it into the desktop output folder and then start the desktop:

```sh
bash src/LnxMon/PerformanceTests/Vulkan/build.sh src/LnxMon/bin/Debug/net10.0
dotnet run --project src/LnxMon --no-restore
```

A local Linux build embeds the disk worker automatically when `cc` is available. The release embeds both workers so the portable archive still contains one executable. The Vulkan worker needs the Vulkan loader and a hardware Vulkan 1.3 graphics driver. For a smoke check, run the Vulkan worker with `--list` and confirm that software devices are excluded. From the desktop, verify that CPU and GPU samples continue when you switch to another test, that Stop owns the run slot through cleanup, and that Stop and close closes the window after the worker exits.

Collect line and branch coverage for the Linux core, CLI, and MCP server with
the test suite. The Cobertura report lists `MonCore.Linux`, `lnxmon-cli`, and
`lnxmon-mcp` separately.

```sh
dotnet test tests/MonCore.Linux.Tests/MonCore.Linux.Tests.csproj --no-restore \
  --collect "Code Coverage;Format=Cobertura"
```

## Desktop regression checks

Run the [Avalonia harness](../tests/DesktopChecks/Program.cs) on an X11 desktop, before packaging. It opens real windows with temporary XDG directories. The standalone project is separate from the solution and the Linux core, CLI and MCP test count.

```sh
dotnet restore tests/DesktopChecks --locked-mode
timeout 30s dotnet run --project tests/DesktopChecks --no-restore
```

In Dark and Light it checks both collapse buttons on first display, after collapse and after expansion. It also checks Preferences ownership with every combination of dashboard and History visibility. An independent window stands in for History so the dashboard can be hidden. The harness calls private dialog methods by reflection. Update the bindings when those methods change. Inspect rendered icons and plot labels separately on the desktop.

## Cut a release

1. Set the stable version in `Directory.Build.props` and run the **Linux release**
   workflow on the branch to rehearse the build. It runs tests and builds, checksums
   and smoke-tests both package formats on native Linux x64 and ARM64 runners.
2. Once the release commit is on GitHub, push its matching tag, such as `v6.1.0`.
   The workflow signs build provenance for all assets with GitHub Artifact
   Attestations and verifies it before creating the draft. A mismatch
   between the tag and the project version fails validation.
3. Review the draft notes, download the fourteen assets and verify them before
   publishing the draft on GitHub.
   The public Updates feed picks up the published stable release.

Run `bash packaging/build-release.sh linux-x64` or substitute `linux-arm64` to
build locally. Assets go under `artifacts/releases/<runtime>`. Use a matching
Linux desktop or Xvfb for `bash packaging/smoke-release.sh linux-x64`. Run
`bash packaging/smoke-headless.sh linux-x64` to check the CLI and MCP tarballs
and extracted Debian packages without a display. The release dependency locks
under `src` cover both Linux runtimes.

Forks can set `-p:LnxMonUpdateRepository=OWNER/REPO` when building. Other
package maintainers can set `-p:LnxMonPackageManager=<tool>` to route update
instructions to their manager. Flatpak and Snap are detected at runtime.

## Verify release assets

In a directory containing the downloaded release assets, use an authenticated
GitHub CLI to verify the build provenance and both checksum manifests.

```sh
repo=galenblakeman/LnxMon
tag=v6.1.0
(
    set -e
    for asset in ./*.tar.gz ./*.deb ./SHA256SUMS-*.txt; do
        gh attestation verify "$asset" --repo "$repo" \
            --signer-workflow "$repo/.github/workflows/release.yml" \
            --source-ref "refs/tags/$tag"
    done
    sha256sum --strict -c SHA256SUMS-linux-x64.txt
    sha256sum --strict -c SHA256SUMS-linux-arm64.txt
)
```

To check an individual download, run the same `gh attestation verify` command
with its filename and the matching release tag.

## Dependency provenance

`MonCore 6.0.2-macos.1` was copied from the sibling MacMon pinned local feed. Its package SHA-256 is `DC5F7A8BDA37D0E11172ED96CA99ADF29172AEE8FFAC5DF1411A0BA2CB116437`. MacMon's new-core handoff was still awaiting complete native validation when this pin was made. Replace this package only with a separately versioned, validated shared build; do not reuse its identity for different bytes.
