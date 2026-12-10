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
| Keep the next occurrence | [Automatic captures](APP.md#capture-and-export-evidence) | [Record or watch](CLI.md#record-and-watch) | [Record or watch](MCP.md#record-and-watch) |
| Investigate an existing incident | [Reopen or export](APP.md#capture-and-export-evidence) | [Inspect, compare or export](CLI.md#query-saved-evidence) | [Read or compare](MCP.md#saved-evidence) |

Each host owns its sampling session. The CLI and MCP can read saved desktop files while the desktop is closed. See [Linux measurements](APP.md#linux-measurements) for the meaning and coverage of readings.
