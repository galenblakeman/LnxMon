# LnxMon CLI guide

[All guides](USER-GUIDE.md) · [Examples](example/README.md) · [Desktop](APP.md) · [MCP](MCP.md)

## Install and run

Extract the matching `LnxMon-Cli` tarball from [GitHub Releases](https://github.com/galenblakeman/LnxMon/releases) and run `./lnxmon-cli` from the extracted directory. With the Debian package installed, run `lnxmon-cli` from PATH. The CLI runs independently on Linux with access to `/proc` and `/sys`. Source builds use the SDK in `global.json`.

```sh
dotnet run --project src/LnxMon.Cli --no-build -- snapshot --format json
```

Use `--help` for command syntax and `--version` to identify the executable. Examples below assume `lnxmon-cli` is on PATH.

## Interactive monitor

Run `lnxmon-cli` or `lnxmon-cli watch` in an ANSI terminal. The minimum terminal size is 48 × 13. At 120 × 24 or larger, the top panels show color-coded gauges, secondary readings, and chart ranges for the last 60 seconds. Where available, the secondary readings show CPU frequency, used/total RAM, disk throughput, network upload, and GPU memory. Memory zooms to the observed range. Network RX and TX share an automatically scaled rate axis. Medium terminals show compact gauges with inline readings, including disk read/write rates and the network interface. Short or narrow terminals show numeric summaries. The secondary disk gets its own panel when selected. Network graphs show receive and send separately. Blank graph cells represent gaps, unavailable readings or a previous device.

```sh
lnxmon-cli watch --group --sort memory --top 20
lnxmon-cli watch --tab connections --traffic
lnxmon-cli watch --no-color --ascii
```

The resource palette follows WinMon: orange CPU, blue memory, yellow disks, violet network and teal GPU. The monitor uses RGB colors when the terminal advertises `COLORTERM=truecolor` or `24bit`, and indexed colors otherwise. Use `--no-color` or `NO_COLOR=1` for monochrome. Use `--ascii` for ASCII gauges and graphs. Watch retains up to 1,800 observations or 30 minutes and drops the oldest observations earlier on systems with more than 500,000 retained process, socket and traffic rows.

| Key | Action |
| --- | --- |
| Tab, Shift+Tab or F1–F5 | Switch among Processes, Services, Connections, Usage, and Hardware |
| R in Connections | Cycle TCP byte totals through Accounting run, 1 min, 5 min, and 30 min |
| 1–6 | Select a sort on the current view. The active header has an arrow (an asterisk in ASCII). Processes uses CPU, resident memory, GPU, I/O, threads, and open file descriptors (FDs). Other views show their available numbered sorts. |
| S / T | Cycle sort or Top. In Services, S cycles status instead. Top All includes every matching row. |
| A | Toggle App Only for the current Processes, Connections, or Usage tab |
| `/` | Search the active view. Enter applies the filter and Esc cancels editing. |
| G / P / N | In Processes, group by executable, pin the displayed row or show only pinned entries. |
| Up / Down, Page Up / Down, Home / End | Move the row selection or scroll an open details pane |
| Enter / Left / Right | Open frozen details or pan tables and details horizontally. H and L also pan. |
| S / W / U / R in Services | Cycle status, toggle worker totals, change systemd manager, or refresh inventory |
| U in Usage | Cycle the historical Usage window |
| B | Turn this watch session's TCP accounting on or off |
| `[` / `]` | Browse earlier or later observations. Alt+Left or Alt+Right moves 60 observations. |
| Space | Pause the displayed sample or return to Live |
| ? / Q / Esc | Open keyboard help, quit, or close an open panel / clear the current filter |

Each tab remembers its selected row and scroll position while Watch is open. A marker at the left of a table header shows when there are more columns to either side. Numbered sorts bring their column into view.

### Filter apps and services

**App Only** matches executable paths against installed freedesktop desktop launchers using the same rules as the desktop app. The filter is independent on each supported tab and combines with text search. Use `--apps-only` to enable it on the starting tab. Socket and traffic rows require an observed owner with an executable match.

In **Services**, S cycles All states, Running, Not running, and Failed. W includes the verified main process and its observed descendant processes in the CPU, resident memory, and I/O totals. A unit marked `(+N)` includes N observed workers. Enter lists their PIDs and readings. These are observed process totals and can be partial. Summed resident memory can include shared pages more than once. Use numbered column shortcuts to sort Services.

### Read Usage totals

**Usage** shows CPU time, share of observed machine busy time, disk I/O, GPU time, share of observed app GPU time, process lifetimes, and last activity in local time. Session lifetimes show the running count in parentheses. Historical windows show the number observed in the selected period. Shares use the full observation before search, App Only, or Top filters are applied. A dash marks an unavailable share or reading.

### Browse retained observations

Use Space to hold the current observation and `[` or `]` to move through retained samples. Read the selected time before comparing rows across views. Press Space again to return to Live. Historical Services shows a recent retained systemd inventory from the selected time. A service's resource readings require a verified main-process lifetime. Usage shows live session totals or the observed coverage of the selected historical window. Start with `--sensors` to include supported hardware sensor readings. [Terminal example](example/README.md#watch-from-a-terminal)

### Watch preferences

Watch saves the selected tab, sorts, search and App Only filters, service status and worker settings, TCP traffic period, Top, grouping, and pins under `$XDG_STATE_HOME/lnxmon/cli/preferences.json` (default `~/.local/state`). Use `--settings PATH` for a separate profile, `--no-save` to load without saving, or `--no-settings` to run with defaults. Group pins follow executable identity. Individual pins require the same boot and process lifetime.

### Monitor connections and TCP traffic

**Connections** groups observed socket owners by exact executable path. Each app row shows TCP and UDP endpoint counts alongside observed TCP receive and send rates and byte totals. Owners with unreadable paths stay separate by process lifetime. Enter opens the selected app’s endpoint list with owner PIDs, protocols, and TCP states. Launch with `--include-endpoints` to display and search addresses and ports.

In Connections, press 1 to sort by TCP receive rate. Use B or `--traffic` to enable accounting. The existing `--tab traffic` option opens Connections sorted by receive rate with accounting enabled. Watch shows endpoint counts when accounting is off. Check endpoint and traffic coverage before comparing apps. Short-lived or unreadable sockets can be missed. UDP and QUIC are outside TCP byte accounting. For a scriptable report, run `lnxmon-cli traffic --duration 5 --sort sent --format json`. [Linux TCP measurement details](APP.md#enable-per-app-tcp-accounting)

Press **R** to change the period for **Received** and **Sent**. **Accounting run** shows observed totals since TCP accounting was enabled. The minute periods sum attributable byte deltas from retained intervals ending at the displayed observation. **RX/s** and **TX/s** still show that observation’s rates. Intervals that cross the window start, a collection gap, or an accounting reset contribute no bytes. The period label shows observed seconds and flags partial coverage. A dash means the app had no usable delta in the period. Retention limits can shorten coverage, especially for the 30-minute window. To compare apps during a brief burst, choose **1 min**, sort by received or sent bytes, and check the period label before comparing totals.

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
- For upgrades, install the new Debian package or replace the portable executable with the one from the new archive. See [build and release](DEVELOPMENT.md) for local package checks.

## Background collection

Choose one collector per state directory.

- **Desktop Debian package.** Enable the [background service](APP.md#background-collection) in Preferences or run `systemctl --user enable --now lnxmon-collector.service`. Check it with `systemctl --user status lnxmon-collector.service`. To stop it and disable future starts, run `systemctl --user disable --now lnxmon-collector.service`.
- **CLI only.** Run `lnxmon-cli collect` in the foreground. Leave it running for a few minutes, then press Ctrl+C to save and stop. This works without the desktop package.

Read CPU and memory for the last hour of completed UTC minutes. Use the same `XDG_STATE_HOME` as the collector. If you customized it, check that the systemd user manager and your shell agree.

```sh
archive="${XDG_STATE_HOME:-$HOME/.local/state}/lnxmon/background/trends.json.gz"
lnxmon-cli history trends --hours 1 --metrics Cpu,MemoryPercent --file "$archive" --format json
```

Check each metric’s `observedSeconds` and `coverage` before comparing averages or peaks. A new recording may have no completed minutes yet. Omit `--file` to query regular desktop trends. Use [watch recording](#keep-watch-history-and-trends) if you need process samples too.
