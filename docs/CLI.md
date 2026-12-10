# LnxMon CLI guide

[All guides](USER-GUIDE.md) · [Examples](example/README.md) · [Desktop](APP.md) · [MCP](MCP.md)

## Install and run

Extract the matching `LnxMon-Cli` tarball from [GitHub Releases](https://github.com/galenblakeman/LnxMon/releases) and run `./lnxmon-cli` from the extracted directory. With the Debian package installed, run `lnxmon-cli` from PATH. The CLI runs independently on Linux with access to `/proc` and `/sys`. Source builds use the SDK in `global.json`.

```sh
dotnet run --project src/LnxMon.Cli --no-build -- snapshot --format json
```

Use `--help` for command syntax and `--version` to identify the executable. Examples below assume `lnxmon-cli` is on PATH.

## Interactive monitor

Run `lnxmon-cli` or `lnxmon-cli watch` in an ANSI terminal. Resources and live time appear above the activity tabs. The dashboard retains up to 120 recent observations.

| Key | Action |
| --- | --- |
| Tab or 1–5 | Switch among Processes, Services, Connections, Usage and Hardware |
| S | Cycle the process sort |
| U or R on Services | Change systemd manager or refresh its inventory |
| Up / Down | Scroll the active table |
| Left / Right or `[` / `]` | Browse earlier or later observations |
| Space | Return to the latest sample |
| Q or Esc | Quit |

Services shows current inventory. Usage shows totals since the terminal session started. The Connections tab displays observed endpoints. [Terminal example](example/README.md#watch-from-a-terminal)

## Query live activity

```sh
lnxmon-cli snapshot --duration 3 --sort cpu --top 10 --format json
lnxmon-cli processes --filter python --sort memory --top 10
lnxmon-cli devices --format json
lnxmon-cli services --user --format json
lnxmon-cli connections --top 20 --include-endpoints
lnxmon-cli traffic --duration 5 --sort sent --format json
lnxmon-cli usage --duration 10 --format json
lnxmon-cli diagnose --symptom slow --format json
```

| Command | Options and output |
| --- | --- |
| `snapshot`, `processes` | `--duration` 1–60 seconds, `--top` 1–200, `--sort` cpu, memory, io, gpu or threads. `processes` accepts `--filter`. |
| `devices`, `hardware` | Device identifiers and selection state, or system and monitored hardware inventory. Use identifiers with snapshot's `--disk`, `--secondary-disk` (alias `--disk2`), `--interface` and `--gpu`. |
| `services` | Default system manager or `--user` for the caller's manager. Check the result's availability and error fields if a manager is unreachable. |
| `connections` | TCP and UDP socket observations with coverage. `--include-endpoints` includes addresses and ports. |
| `traffic` | Scoped TCP accounting. `--duration` 1–60 seconds. Sort by receive/send rate or received/sent bytes. |
| `usage` | App totals over this command's observed window. `--duration` 1–60 seconds and `--top` 1–200. |
| `diagnose` | Evidence summary for a slowdown. Add `--at` with an offset-bearing timestamp or `--file` with a saved incident. |

Every report command supports `--format table` and `--format json`. JSON uses `null` for unavailable readings. Rates need collector warm-up. Check partial coverage on socket and traffic results before interpreting totals.

## Record and watch

```sh
lnxmon-cli record --output /absolute/path/sample.lnxincident --duration 10
lnxmon-cli incident record --output /absolute/path/spike.lnxincident \
  --metric cpu --threshold 85 --for 5 --duration 120
lnxmon-cli incident watch /absolute/existing/folder \
  --metric memory --threshold 90 --hold-seconds 3 --maximum-seconds 120 --max-captures 2
```

Use a new filename in an existing directory. Fixed recordings accept 1–60 seconds. Threshold recordings and watches accept deadlines up to 3600 seconds, holds up to 300 samples, and 1–20 captures per watch. The deadline includes 15 follow-up samples. An unfinished threshold capture leaves no recording. Choose cpu, memory, primary-disk, secondary-disk, network or gpu. Network thresholds use Mbps and the others use percentages. The [incident example](example/README.md#record-inspect-and-export-an-incident) uses a temporary directory and shows the full workflow.

## Query saved evidence

```sh
lnxmon-cli incident inspect /absolute/path/sample.lnxincident --format json
lnxmon-cli incident compare /absolute/path/first.lnxincident /absolute/path/second.lnxincident
lnxmon-cli export --file /absolute/path/sample.lnxincident \
  --kind processes --output /absolute/path/processes.csv
lnxmon-cli usage-history --start 2026-12-07 --end 2026-12-09
lnxmon-cli history --start 2026-12-09T18:00:00Z --end 2026-12-09T18:10:00Z
lnxmon-cli trends --start 2026-12-09T18:00:00Z --end 2026-12-09T19:00:00Z \
  --metrics Cpu,MemoryPercent --format json
```

Replace the example dates with a period covered by the recordings. Usage dates are inclusive calendar days in the archive's time zone, with up to 35 days per query. History and trends use inclusive start and exclusive end timestamps with an explicit UTC offset or Z. Detailed history supports up to one hour and pages with `--offset`. Trends use UTC-minute boundaries and span up to seven days. Use `--file` to select an archive explicitly. Otherwise, saved queries read the standard desktop files.

Export kinds are `resources` and `processes`. Export writes the full saved incident to a new CSV. Recordings and CSVs can contain process names and paths.

## Troubleshooting

- If live readings are unavailable, check access to `/proc` and `/sys` and give counter-based rates time to warm up.
- If `services --user` returns unavailable, check that the current user has a reachable systemd user manager.
- If an archive query is empty, verify the range, time zone and state directory of the desktop that recorded it.
- For upgrades, install the new Debian package or extract a complete new portable bundle. See [build and release](DEVELOPMENT.md) for local package checks.
