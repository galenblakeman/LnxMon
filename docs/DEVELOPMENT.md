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

The desktop needs a Linux X11 or Wayland session. The collector requires mounted `/proc` and `/sys` filesystems. A Windows build is useful for compilation, but the desktop deliberately does not start Linux sampling there. Network access may be needed for the initial Avalonia and test-package restore. The pinned MonCore package is in `dependencies/packages`.

Collect line and branch coverage for the Linux core, CLI, and MCP server with
the test suite. The Cobertura report lists `MonCore.Linux`, `lnxmon-cli`, and
`lnxmon-mcp` separately.

```sh
dotnet test tests/MonCore.Linux.Tests/MonCore.Linux.Tests.csproj --no-restore \
  --collect "Code Coverage;Format=Cobertura"
```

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

The active pin is `MonCore 6.1.1-shared.2` from WinMon commit `37d859f77c6311060f4e56adca882ec7a80b1cb9`. The vendored canonical archive has SHA-256 `569f6580af69c21dca4bb5c3bc3da212c8777d39d3bf6c9ff26ad6f1e74e5623` and NuGet content hash `p2Teo8VefcmEGvkw0eNrFx/6iPLwyFTFoIexHmPKQuRMqxUK/r+ELgbApBc3OfUlTFsBEZAMYSGbqDn1qOrChA==`. Refresh the regular and Linux release locks together when updating the archive. LnxMon continues to use its native CLI and MCP hosts.
