# LnxMon MCP guide

[All guides](USER-GUIDE.md) · [Examples](example/README.md) · [Desktop](APP.md) · [CLI](CLI.md)

## Install and register

Use the x64 or ARM64 `LnxMon-Mcp` tarball or `lnxmon-mcp` Debian package from [GitHub Releases](https://github.com/galenblakeman/LnxMon/releases). Extract the complete tarball into a stable directory, or install the Debian package. Register its absolute executable path with a local stdio client.

```sh
codex mcp add lnxmon -- /absolute/path/to/lnxmon-mcp
codex mcp list
```

```sh
claude mcp add --scope user --transport stdio lnxmon -- /absolute/path/to/lnxmon-mcp
claude mcp list
```

Start a new client session after registration. For a source build, use `dotnet` as the command and the absolute path to `src/LnxMon.Mcp/bin/Debug/net10.0/lnxmon-mcp.dll` as its argument. Use the .NET version selected by [global.json](../global.json). A packaged host includes the runtime. To upgrade a portable server, replace the complete bundle and reconnect the client.

A client using the common `mcpServers` layout can configure:

```json
{
  "mcpServers": {
    "lnxmon": {
      "command": "/absolute/path/to/lnxmon-mcp",
      "args": []
    }
  }
}
```

## Start with a symptom

| Ask your agent | Evidence to request |
| --- | --- |
| “Use LnxMon to check why this machine is slow right now.” | `diagnose_system` with `symptom: slow`. Ask for the peak readings, timestamps, observed coverage and any leading observed process. |
| “What was happening at 7:15 p.m. local time?” | Provide the date and UTC offset. Use saved detail and nearby captures, then trends for minute context. A minute peak can occur outside the detailed window. |
| “Did this app crash or stop responding?” | Use `diagnose_system` with `symptom: crash` or `symptom: freeze` and an optional app or systemd service name. Check journal coverage before interpreting an empty result. |
| “Compare these two recordings.” | `compare_incident_bundles` with two absolute paths. Check peaks and the observed time in each bundle. |
| “Keep the next sustained CPU spike.” | Agree on a new incident path or existing watch folder and an explicit threshold, hold and deadline. |

## Live tools

| Tool | Inputs and bounds |
| --- | --- |
| `get_system_snapshot` | Current CPU, memory, selected disks, interface and GPU readings. |
| `get_hardware_info`, `get_monitored_devices` | CPU, memory and system inventory, or candidate device identifiers and current selections. `includeIdentifiers: true` requests a readable DMI board serial. |
| `list_processes` | Sort by cpu, memory, io, gpu, threads or handles, filter by name/PID, cap rows with `limit` 1–200. |
| `get_process_details` | Positive `pid`. Optionally require the pair `expectedStartToken` and `expectedDomain` from a prior process result. Tokens accept the existing integer form or an exact decimal string. |
| `sample_performance` | `durationSeconds` 1–60. `outputIntervalSeconds` 1–10 must divide the duration. Optional PID and lifetime identity. Each bucket adds per-metric minimum, weighted average, maximum and coverage. |
| `get_performance_history` | Up to 120 seconds from the current MCP connection. `top` 1–20. Exact PID filtering requires both identity fields. Reads existing observations. |
| `list_services` | System manager by default or `user: true` for the current user. Filter and limit the inventory. Sort by cpu, memory, io or name. Resource sorts or an explicit `includeWorkers` option request live service evidence. |
| `get_usage` | Observed app totals from a fresh sample window of 1–60 seconds (default 5), or use `scope: session` for accumulated observations. |
| `get_network_connections` | Observed TCP/UDP endpoints and scan coverage. `includeEndpoints: true` includes addresses and ports. |
| `get_process_network_traffic` | Observed attributable TCP bytes and rates over 1–60 seconds. Optional lifetime filter. Sort by receive, send, received or sent. |

The `system` and `process` fields in each performance bucket still show its last observation. Use the bucket's `metrics` and the response's `summary` for statistics across observations. Coverage is a fraction from 0 to 1. Gaps and unavailable readings contribute no observed time. A metric whose device changes reports `targetsChanged` and a null average.

Usage accepts `sort` values `cpu-time`, `io`, `gpu-time`, `processes` and `last-active`. Session scope reads completed live observations in the current MCP connection, without starting another sample. Its totals cover observed intervals and skip overlapping intervals from concurrent requests.

## Saved evidence

| Tool | Inputs and bounds |
| --- | --- |
| `get_recorder_status` | Saved trend archive bounds, recency and CPU coverage over the preceding completed hour. |
| `get_resource_trend_summary` | 1–16 distinct metric names and UTC-minute-aligned bounds up to seven days. Returns observed seconds, averages and peaks where available. |
| `get_detailed_history` | Up to one hour from the desktop checkpoint. `offset` and `nextOffset` page observations, `limit` 1–30 and `top` 1–5. An optional resource `metric` adds its per-observation value. |
| `get_usage_history` | Up to 35 inclusive calendar days in the desktop archive's time zone. Accepts the same name filter and sort options as live usage. |
| `list_incident_bundles` | Default desktop capture folder or an explicit existing absolute folder. |
| `read_incident_bundle` | Absolute `.lnxincident` path. `offset` or `startIndex` pages samples, with `limit` 1–120 and `top` 1–10. Continue with `nextStartIndex` when present. Set `centerOnSelection: true` to start near the saved selection. |
| `compare_incident_bundles` | Two absolute incident paths. Reports coverage and peak differences. An explicit common `metric`, or matching saved metrics, also returns before/during/after windows and metric changes. |
| `list_crashes` | Group retained coredump and service watchdog records. `days` 1–90 (default 30), optional public-name `filter`, and `limit` 1–100 (default 50). |
| `diagnose_system` | `symptom` accepts `slow` (default), `crash`, or `freeze`. Crash and freeze queries accept an optional `application` filter and use 30 days of journal records or ±15 seconds around `incidentUtc`. Timestamp diagnosis can search a `captureFolder` and include retained MCP observations. Use `includeNames: false` to withhold application, unit, contributor, and device names. |

Timestamp bounds include an explicit UTC offset or Z. Saved history and trends use an inclusive start and exclusive end. Archive tools with a `filePath` parameter accept an absolute local path. They use standard desktop files by default. The detailed checkpoint is current-boot evidence.

## Crash and hang evidence

Crash groups use structured systemd-coredump metadata and group by executable and signal. Freeze diagnosis uses explicit systemd service watchdog failures. A generic timeout or an app that silently stops responding can leave the diagnosis undetermined. Resource history near the event is context for the investigation.

Coverage reports the visible system and user journal bounds, access or query failures, scan limits, and the currently configured core-dump handler. An empty result with readable evidence is `notObserved`. If the requested window has no readable evidence, or crash diagnosis finds no retained coredump evidence and the host uses another handler, it is `unavailable`. Both leave the finding undetermined. Results omit dump files, raw messages, executable paths, and process IDs. Saved Linux bundles provide resource evidence. Journal diagnosis of a bundle requires a future recording format that can carry journal evidence from the originating host.

## Record and watch

| Tool | Inputs and bounds |
| --- | --- |
| `record_incident` | New absolute `.lnxincident` path in an existing folder. Fixed recording of 1–300 seconds, or threshold deadline of 1–3600 seconds. |
| `start_incident_watch` | Existing absolute folder, resource metric and threshold. Hold 1–300 consecutive samples, deadline 1–3600 seconds, capture count 1–20. |
| `get_incident_watch_status` | Active state, saved count, last filename and stop reason for this MCP connection. |
| `stop_incident_watch` | Cancel and wait for the watcher. Completed files remain. |

Only one background watch runs per connection. Closing the connection stops it. Threshold captures need a valid hold and 15 follow-up samples within the deadline. Thresholds use Mbps for network, milliseconds for disk latency, Celsius for temperature, and percent for utilization. Recording creates new files and preserves existing destinations.

## WinMon compatibility

The shared tool contract was checked against [WinMon at dc84935](https://github.com/galenblakeman/WinMon/tree/dc849352642191c756e4e03bce82d225074450e8/src/WinMon.Mcp). Successful Linux responses include `schemaVersion` and `status` alongside the existing fields. Responses fit within 256 KiB across text and structured content. `truncated` indicates omitted rows, and page cursors advance past the rows actually returned.

- Linux process handle counts are open file descriptors visible through procfs. Resident memory is reported in bytes. Counters that require unavailable access remain null.
- Systemd service ranking uses the verified main process and, when readable and requested, the currently observed members of its cgroup v2 unit. These are process measurements with partial coverage and may include shared resident pages. Linux keeps the inventory-only default response path.
- Prior Linux callers retain fresh-window usage, observed TCP window totals, and incident paging from offset zero as defaults. Use `scope: session` for usage totals and `centerOnSelection: true` for selection-centered incident paging.
- Bundles use Linux paths and metrics. Incident calls accept `eventOffset` and `eventLimit` for portable inputs and report `eventsAvailable: false`. Saved process changes and traffic are available when present in the bundle.
- Linux crash and hang diagnosis uses systemd evidence. App/service-targeted capture rules and expanded hardware inventory remain separate Linux capability work.

## Privacy and troubleshooting

Run the server as the current user. Normal diagnostics read data; explicit recording creates local evidence. Incident files can contain process names and executable paths. Endpoint disclosure is opt-in. Review any report or file before sharing it.

If a client cannot discover tools, verify the executable path and architecture, select local stdio transport and restart the client session. If the client connects but readings are unavailable, check access to Linux counters and managers and inspect the returned coverage. For empty historical results, check the saved archive's bounds with `get_recorder_status` and confirm the timestamp offset. Codex runtime integration has been verified. Claude Code registration examples are provided and runtime validation remains pending.
