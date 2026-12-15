# LnxMon user guides

[Overview](../README.md) · [Releases](https://github.com/galenblakeman/LnxMon/releases) · [Examples](example/README.md) · [Build and release](DEVELOPMENT.md)

| Host | Use it for |
| --- | --- |
| [Desktop app](APP.md) | Compare live resources, processes and systemd activity. Inspect history, configure captures, export CSV and adjust preferences. |
| [CLI](CLI.md) | Monitor from a terminal, script reports and capture or export incidents on a headless machine. |
| [MCP](MCP.md) | Give a local coding agent access to live readings and saved evidence, and ask it to record a bounded incident. |

## Choose a workflow

| Task | Desktop | CLI | MCP |
| --- | --- | --- | --- |
| Check a slowdown now | [Review live activity](APP.md#check-current-activity) | [Snapshot or diagnose](CLI.md#query-live-activity) | [Ask for a diagnosis](MCP.md#start-with-a-symptom) |
| Look back at a spike | [History and Trends](APP.md#inspect-history-and-trends) | [Query saved evidence](CLI.md#query-saved-evidence) | [Check recorder coverage and history](MCP.md#saved-evidence) |
| Review resources while the desktop was closed | [Enable background collection](APP.md#background-collection) | [Query the background archive](CLI.md#background-collection) | [Check background coverage](MCP.md#background-trends) |
| Benchmark this machine | [Run performance tests](APP.md#run-performance-tests) · [Compare disk passes](example/README.md#compare-disk-passes) | — | — |
| Keep the next occurrence | [Automatic captures](APP.md#capture-and-export-evidence) | [Record or watch](CLI.md#record-and-watch) | [Record or watch](MCP.md#record-and-watch) |
| Find who is sending data | [Enable per-app TCP accounting](APP.md#enable-per-app-tcp-accounting) | [Monitor connections and traffic](CLI.md#monitor-connections-and-tcp-traffic) | [Request TCP evidence](MCP.md#live-tools) |
| Compare intermittent network lag | [Run an ICMP probe in Trends](APP.md#inspect-history-and-trends) | [Compare TCP traffic windows](CLI.md#monitor-connections-and-tcp-traffic) | [Check saved resource trends](MCP.md#saved-evidence) |
| Investigate a crash or watchdog failure | — | — | [Investigate a journal event](MCP.md#investigate-a-journal-event) |
| Investigate an existing incident | [Reopen or export](APP.md#capture-and-export-evidence) | [Inspect, compare or export](CLI.md#query-saved-evidence) | [Read or compare](MCP.md#saved-evidence) |

Each host owns its sampling session. The CLI and MCP can read saved desktop files while the desktop is closed. See [Linux measurements](APP.md#linux-measurements) for the meaning and coverage of readings.
