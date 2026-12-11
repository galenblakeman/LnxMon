# LnxMon CLI guide

[All guides](USER-GUIDE.md) · [Examples](example/README.md) · [Desktop](APP.md) · [MCP](MCP.md)

## Install and run

Extract the matching `LnxMon-Cli` tarball from [GitHub Releases](https://github.com/galenblakeman/LnxMon/releases) and run `./lnxmon-cli` from the extracted directory. With the Debian package installed, run `lnxmon-cli` from PATH. The CLI runs independently on Linux with access to `/proc` and `/sys`. Source builds use the SDK in `global.json`.

```sh
dotnet run --project src/LnxMon.Cli --no-build -- snapshot --format json
```

Use `--help` for command syntax and `--version` to identify the executable. Examples below assume `lnxmon-cli` is on PATH.

## Interactive monitor

Run `lnxmon-cli` or `lnxmon-cli watch` in an ANSI terminal. The minimum terminal size is 48 × 13. At 120 × 24 or larger, the top panels show color-coded gauges and the last 60 seconds of observations. Medium terminals show compact gauges. Short or narrow terminals show numeric summaries. The secondary disk gets its own panel when selected. Network graphs show receive and send separately. Blank graph cells represent gaps, unavailable readings or a previous device.

```sh
lnxmon-cli watch --group --sort memory --top 20
lnxmon-cli watch --tab traffic
lnxmon-cli watch --no-color --ascii
```

Use `--no-color` or `NO_COLOR=1` for monochrome. Use `--ascii` for ASCII gauges and graphs. Watch retains up to 1,800 observations or 30 minutes and drops the oldest observations earlier on systems with more than 500,000 retained process, socket and traffic rows.

| Key | Action |
| --- | --- |
| Tab, Shift+Tab or F1–F6 | Switch among Processes, Services, Connections, Usage, Hardware and Traffic |
| 1–6 | Select a sort on the current view. Processes uses CPU, memory, GPU, I/O, threads and handles. Other views show their available numbered sorts. |
| S / T | Cycle the active table's sort or Top limit. Top All includes every matching row. |
| `/` | Search the active view. Enter applies the filter and Esc cancels editing. |
| G / P / N | In Processes, group by executable, pin the displayed row or show only pinned entries. |
| Up / Down, Page Up / Down, Home / End | Move the row selection |
| Enter / Left / Right | Open frozen details or pan table columns. H and L also pan. |
| U / R in Services | Change systemd manager or refresh its inventory |
| U in Usage | Cycle the historical Usage window |
| B | Turn this watch session's TCP accounting on or off |
| `[` / `]` | Browse earlier or later observations. Alt+Left or Alt+Right moves 60 observations. |
| Space | Pause the displayed sample or return to Live |
| ? / Q / Esc | Open keyboard help, quit, or close an open panel / clear the current filter |

Historical Services shows a recent retained systemd inventory from the selected time. A service's resource readings require a verified main-process lifetime. Usage shows live session totals or the observed coverage of the selected historical window. Connections includes socket addresses and ports when launched with `--include-endpoints`. TCP accounting starts with `--traffic`, an explicit `--tab traffic` or B. Start with `--sensors` to include supported hardware sensor readings. [Terminal example](example/README.md#watch-from-a-terminal)

### Watch preferences

Watch saves the selected tab, sorts, search filters, Top setting, grouping and pins under `$XDG_STATE_HOME/lnxmon/cli/preferences.json` (default `~/.local/state`). Use `--settings PATH` for a separate profile, `--no-save` to load without saving, or `--no-settings` to run with defaults. Group pins follow executable identity. Individual pins require the same boot and process lifetime.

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
| `snapshot`, `processes` | `--duration` 1–60 seconds, `--top` 0–1000 (0 is All), `--sort` cpu, memory, io, gpu or threads. Both accept `--filter` and `--group`. Grouped rows include a member count. |
| `devices`, `hardware` | Device identifiers and selection state, or system and monitored hardware inventory. Use identifiers with snapshot's `--disk`, `--secondary-disk` (alias `--disk2`), `--interface` and `--gpu`. |
| `services` | Default system manager or `--user` for the caller's manager. Check the result's availability and error fields if a manager is unreachable. |
| `connections` | TCP and UDP socket observations with coverage. `--include-endpoints` includes addresses and ports. |
| `traffic` | Scoped TCP accounting. `--duration` 1–60 seconds. Sort by receive/send rate or received/sent bytes. |
| `usage` | App totals over this command's observed window. `--duration` 1–60 seconds and `--top` 0–1000 (0 is All). |
| `diagnose` | Evidence summary for a slowdown. Add `--at` with an offset-bearing timestamp or `--file` with a saved incident. |

Every report command supports `--format table`, `--format json` and `--format csv`. CSV uses dotted headings for nested fields and table metadata. JSON uses `null` for unavailable readings. Rates need collector warm-up. Check partial coverage on socket and traffic results before interpreting totals.

## Record and watch

```sh
lnxmon-cli record --output /absolute/path/sample.lnxincident --duration 10
lnxmon-cli incident record --output /absolute/path/spike.lnxincident \
  --metric cpu --threshold 85 --for 5 --duration 120
lnxmon-cli incident watch /absolute/existing/folder \
  --metric memory --threshold 90 --hold-seconds 3 --maximum-seconds 120 --max-captures 2
```

Use a new filename in an existing directory. Fixed recordings accept 1–60 seconds. Threshold recordings and watches accept deadlines up to 3600 seconds, holds up to 300 samples, and 1–20 captures per watch. The deadline includes 15 follow-up samples. An unfinished threshold capture leaves no recording. Choose cpu, memory, primary-disk, secondary-disk, network or gpu. Network thresholds use Mbps and the others use percentages. The [incident example](example/README.md#record-inspect-and-export-an-incident) uses a temporary directory and shows the full workflow.

### Keep watch history and trends

Use a dedicated empty directory or a previous CLI recording directory. Watch saves recent resource/process observations to the current boot's `cli-history-<boot-id>.lnxincident` and minute trends to `cli-trends.json.gz`. A second recording writer to the same directory is refused. Watch saves periodically and on normal exit or Ctrl+C.

```sh
lnxmon-cli watch --record-directory /absolute/cli-recordings \
  --record-retention 1800 --checkpoint-interval 30
lnxmon-cli history trends --cli --record-directory /absolute/cli-recordings \
  --metric Cpu --hours 24 --format json
lnxmon-cli export --cli --record-directory /absolute/cli-recordings \
  --kind resources --output /absolute/path/resources.csv
```

`--record-retention` accepts 60–3600 seconds and `--checkpoint-interval` accepts 5–300 seconds. Same-boot checkpoints can reopen in Watch. Trends retain up to seven days. Saved CLI history covers resource and process samples; service and socket views are retained in memory.

## Query saved evidence

```sh
lnxmon-cli incident inspect /absolute/path/sample.lnxincident --peak --format json
lnxmon-cli incident compare /absolute/path/first.lnxincident /absolute/path/second.lnxincident
lnxmon-cli export --file /absolute/path/sample.lnxincident \
  --kind processes --output /absolute/path/processes.csv
lnxmon-cli usage-history --start 2026-12-07 --end 2026-12-09
lnxmon-cli history --start 2026-12-09T18:00:00Z --end 2026-12-09T18:10:00Z
lnxmon-cli trends --start 2026-12-09T18:00:00Z --end 2026-12-09T19:00:00Z \
  --metrics Cpu,MemoryPercent --format json
```

Replace the example dates with a period covered by the recordings. Usage dates are inclusive calendar days in the archive's time zone, with up to 35 days per query. History and trends use inclusive start and exclusive end timestamps with an explicit UTC offset or Z. Detailed history supports up to one hour and pages with `--offset`. Incident inspection can focus on `--peak`, `--index N` or the nearest observation within two seconds of `--at TIMESTAMP`. Trends use UTC-minute boundaries and span up to seven days. Use `--file` to select an archive explicitly. Otherwise, saved queries read the standard desktop files.

Export kinds are `resources` and `processes`. Export writes the full saved incident to a new CSV. Recordings and CSVs can contain process names and paths.

## Troubleshooting

- If live readings are unavailable, check access to `/proc` and `/sys` and give counter-based rates time to warm up.
- If `services --user` returns unavailable, check that the current user has a reachable systemd user manager.
- If an archive query is empty, verify the range, time zone and state directory of the desktop that recorded it.
- For upgrades, install the new Debian package or extract a complete new portable bundle. See [build and release](DEVELOPMENT.md) for local package checks.
