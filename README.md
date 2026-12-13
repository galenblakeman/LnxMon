# LnxMon

Find out what is slowing down your Linux system. LnxMon puts CPU, memory, disk, network and GPU activity on one timeline, alongside processes, systemd services and network connections. Inspect a spike while it is fresh, or save the evidence for later.

[Releases](https://github.com/galenblakeman/LnxMon/releases) · [Examples](docs/example/README.md) · [User guides](docs/USER-GUIDE.md) · [Build and release](docs/DEVELOPMENT.md)

![LnxMon dashboard showing resource gauges, recent activity and a ranked demonstration process](docs/example/dashboard.png)

## What’s new in 6.1.0

- The desktop adds Small multiples and Compact layouts, an optional ICMP probe in Trends, and automatic capture rules for applications and systemd services.
- The terminal Connections view combines owned endpoints and TCP traffic. Press R to show observed byte totals for the accounting run or the last 1, 5 or 30 minutes.
- The MCP server adds performance buckets with per-metric coverage, calendar usage queries, and centered paging around the selected moment of a saved incident.
- Hardware monitoring adds fan channel selection and shows supported AMD CPU temperatures and GPU clocks.

## Other platforms

[WinMon for Windows](https://github.com/galenblakeman/WinMon) · [MacMon for macOS](https://github.com/galenblakeman/MacMon)

## Get started

Choose Linux x64 (amd64) or ARM64 (aarch64). Self-contained packages include the .NET runtime. Check GitHub Releases for published versions.

| Host | Portable tarball | Debian package | Guide |
| --- | --- | --- | --- |
| Desktop | Extract the `LnxMon` bundle and run `./LnxMon` in an X11 or Wayland session. | Install the desktop package, then open LnxMon from the app launcher or run `lnxmon`. | [Desktop](docs/APP.md) |
| CLI | Extract the `LnxMon-Cli` bundle and run `./lnxmon-cli`. | Install the `lnxmon-cli` package and run `lnxmon-cli`. | [Terminal](docs/CLI.md) |
| MCP | Extract the `LnxMon-Mcp` bundle and register the absolute path to `lnxmon-mcp` with your client. | Install the `lnxmon-mcp` package and register `/usr/bin/lnxmon-mcp`. | [Coding agents](docs/MCP.md) |

Install a downloaded Debian package with `sudo apt install ./<downloaded-file>.deb`. Each release tarball contains one executable that can be moved after extraction. Verify the archive or package using its [signed build provenance](docs/DEVELOPMENT.md#verify-release-assets). CLI and MCP run headlessly with the permissions of the current user. The tarball executables unpack bundled native libraries under `~/.net` by default. Set `DOTNET_BUNDLE_EXTRACT_BASE_DIR` to a writable private directory if the process has no writable home.

## Monitor the machine

- **Follow apps and services.** Rank and pin processes, expand observed systemd workers in **Jobs**, and inspect owned connections. Optional per-app TCP accounting shows observed rates and totals with coverage.
- **See what ran earlier.** Pick a date in **Usage** to review observed activity for a day or the seven days ending on that date, even after a process exits.
- **Catch the next slowdown.** Set automatic captures for a system resource, an executable, or a systemd service. Reopen the recording in **History → Saved Incidents**. Use **Trends** for longer context and optional ICMP latency probes.
- **Choose a layout.** Use Small multiples to align resources on one timeline, focus on network send and receive, or switch to Compact view for a gauge strip.

[Desktop walkthroughs](docs/example/README.md) · [Desktop guide](docs/APP.md)

## Investigate a slowdown

- **Desktop.** Open **History** with F7, choose a point on the chart and check its process readings. Save an incident to keep the evidence or open **Trends** for longer-term context.
- **Terminal.** Run `lnxmon-cli watch` for a keyboard-driven dashboard or `lnxmon-cli snapshot --format json` for a scriptable report. Record an incident and export the saved readings as CSV.
- **Coding agent.** Register the local MCP server, then ask for a five-second sample, a diagnosis near a timestamp or a comparison of two saved incidents. Ask for the timestamp and observed coverage behind each finding.

![LnxMon terminal monitor with resource graphs and per-app connections and TCP traffic](docs/example/terminal.png)

See the [incident walkthrough](docs/example/README.md#record-inspect-and-export-an-incident) for commands that record, inspect and export one incident.

LnxMon uses Linux-native observations. CPU is percent of machine capacity, process memory is resident memory, and disk activity describes I/O. Missing counters and gaps remain unavailable. The [desktop guide](docs/APP.md#linux-measurements) explains Linux-specific limits.

## Source and release status

LnxMon uses C#, .NET 10, Avalonia and MonCore. The [build and release guide](docs/DEVELOPMENT.md) covers locked restores, package smoke tests and dependency provenance. The [parity status](docs/PARITY.md) tracks verified behavior and platform-specific gaps.
