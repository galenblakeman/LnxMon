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
| “Compare these two recordings.” | `compare_incident_bundles` with two absolute paths. Check peaks and the observed time in each bundle. |
| “Keep the next sustained CPU spike.” | Agree on a new incident path or existing watch folder and an explicit threshold, hold and deadline. |

## Live tools

| Tool | Inputs and bounds |
| --- | --- |
| `get_system_snapshot` | Current CPU, memory, selected disks, interface and GPU readings. |
| `get_hardware_info`, `get_monitored_devices` | CPU, memory and system inventory, or candidate device identifiers and current selections. |
| `list_processes` | Sort by cpu, memory, io, gpu or threads, filter by name/PID, cap rows with `limit` 1–200. |
| `get_process_details` | Positive `pid`. Optionally require the pair `expectedStartToken` and `expectedDomain` from a prior process result. |
| `sample_performance` | `durationSeconds` 1–60. `outputIntervalSeconds` 1–10 must divide the duration. Optional PID and lifetime identity. |
| `get_performance_history` | Up to 120 seconds from the current MCP connection. `top` 1–20. Exact PID filtering requires both identity fields. Reads existing observations. |
| `list_services` | System manager by default or `user: true` for the current user. Filter and limit the inventory. |
| `get_usage` | Observed app totals from a fresh sample window of 1–60 seconds. |
| `get_network_connections` | Observed TCP/UDP endpoints and scan coverage. `includeEndpoints: true` includes addresses and ports. |
| `get_process_network_traffic` | Observed attributable TCP bytes and rates over 1–60 seconds. Optional lifetime filter. Sort by receive, send, received or sent. |

## Saved evidence

| Tool | Inputs and bounds |
| --- | --- |
| `get_recorder_status` | Saved trend archive recency and CPU coverage. Recent observations report saved evidence. |
| `get_resource_trend_summary` | 1–16 distinct metric names and UTC-minute-aligned bounds up to seven days. Returns observed seconds, averages and peaks where available. |
| `get_detailed_history` | Up to one hour from the desktop checkpoint. `offset` pages observations, `limit` 1–30 and `top` 1–5. |
| `get_usage_history` | Up to 35 inclusive calendar days in the desktop archive's time zone. |
| `list_incident_bundles` | Default desktop capture folder or an explicit existing absolute folder. |
| `read_incident_bundle` | Absolute `.lnxincident` path. `offset` pages samples, with `limit` 1–30 and `top` 1–5. |
| `compare_incident_bundles` | Two absolute incident paths. Returns per-incident coverage, selected readings, peaks and peak differences. |
| `diagnose_system` | Live slowdown by default. Supply `incidentUtc` or `incidentPath` for saved evidence. Use `includeNames: false` to withhold contributor and device names. |

Timestamp bounds include an explicit UTC offset or Z. Saved history and trends use an inclusive start and exclusive end. Archive tools with a `filePath` parameter accept an absolute local path. They use standard desktop files by default. The detailed checkpoint is current-boot evidence.

## Record and watch

| Tool | Inputs and bounds |
| --- | --- |
| `record_incident` | New absolute `.lnxincident` path in an existing folder. Fixed sample of 1–60 seconds, or threshold deadline of 1–3600 seconds. |
| `start_incident_watch` | Existing absolute folder, resource metric and threshold. Hold 1–300 consecutive samples, deadline 1–3600 seconds, capture count 1–20. |
| `get_incident_watch_status` | Active state, saved count, last filename and stop reason for this MCP connection. |
| `stop_incident_watch` | Cancel and wait for the watcher. Completed files remain. |

Only one background watch runs per connection. Closing the connection stops it. Threshold captures need a valid hold and 15 follow-up samples within the deadline. Network thresholds use Mbps. Other supported thresholds use percentages. Recording creates new files and preserves existing destinations.

## Privacy and troubleshooting

Run the server as the current user. Normal diagnostics read data; explicit recording creates local evidence. Incident files can contain process names and executable paths. Endpoint disclosure is opt-in. Review any report or file before sharing it.

If a client cannot discover tools, verify the executable path and architecture, select local stdio transport and restart the client session. If the client connects but readings are unavailable, check access to Linux counters and managers and inspect the returned coverage. For empty historical results, check the saved archive's bounds with `get_recorder_status` and confirm the timestamp offset. Codex runtime integration has been verified. Claude Code registration examples are provided and runtime validation remains pending.
