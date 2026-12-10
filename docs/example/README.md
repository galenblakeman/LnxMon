# LnxMon examples

[Overview](../../README.md) · [All guides](../USER-GUIDE.md) · [Desktop](../APP.md) · [CLI](../CLI.md) · [MCP](../MCP.md)

## Find the process behind recent activity

![LnxMon desktop dashboard filtered to the example-load process](dashboard.png)

1. Open **Process** and sort by CPU.
2. Compare the live CPU gauge with the chart and the process's recent history.
3. Search for a process name or PID to narrow the list. Select the row to inspect its readings, or pin it to keep it visible as rankings change.

## Look back at a spike

![LnxMon History window with resource traces and retained observations](history.png)

Press **F7** to open **History**. Select a row in the retained observations or move the slider to inspect a moment. Use the incident metric when choosing which resource to emphasize, and **Save incident** to keep the recording. If detailed history has aged out, use **Trends** for minute summaries. [History and capture guide](../APP.md#inspect-history-and-trends)

## Check connection coverage

![Connections filtered to a loopback workload, with partial TCP and endpoint coverage shown](connections.png)

In **Connections**, search for the process or executable and select the matching summary to inspect owned endpoints. In this example, a local loopback workload produces three observed TCP socket rows. The status bar reports partial coverage, which limits conclusions about overall traffic. [Desktop connection measurements](../APP.md#linux-measurements)

## Watch from a terminal

![LnxMon terminal monitor with colored resource gauges, 60-second graphs, and CPU-ranked processes](terminal.png)

In an interactive terminal, start on Connections with endpoint details enabled.

```sh
lnxmon-cli watch --no-settings --tab connections --include-endpoints
```

Press `/`, enter `example-load`, and press Enter to filter for the optional loopback workload described below. Press Enter again on a selected row to inspect its frozen details. Use Tab or 1–6 to switch views, S to cycle the process sort, and Left or Right to inspect retained observations. Space toggles between the held observation and the live view. [Terminal keyboard reference](../CLI.md#interactive-monitor)

## Record, inspect and export an incident

Use a directory created for this walkthrough. It can stay on your machine as long as you need the evidence.

```sh
evidence=$(mktemp -d)
lnxmon-cli record --output "$evidence/sample.lnxincident" --duration 5
lnxmon-cli incident inspect "$evidence/sample.lnxincident" --format json
lnxmon-cli export --file "$evidence/sample.lnxincident" --kind resources \
  --output "$evidence/resources.csv"
printf '%s\n' "$evidence/sample.lnxincident"
```

The inspection result identifies the selected observation, observed time and peak CPU. A five-second collection normally contains a baseline and five subsequent observations. If a measurement is unavailable, check coverage and the individual samples before drawing a conclusion.

Open the printed incident path from **History → Open incident** to see the selected moment in the desktop. With [MCP configured](../MCP.md#install-and-register), ask your agent to call `diagnose_system` with the same absolute path as `incidentPath` and `symptom: slow`. Ask for timestamps, observed coverage and the leading process where available. Set `includeNames: false` to withhold contributor and device names in the diagnostic response.

A saved incident and its CSV may contain private process names or executable paths. The example commands create new files and preserve existing destinations.

## Check for recorded crashes or watchdog failures

With MCP registered, ask your agent to call `diagnose_system` with `symptom: crash` for coredump records or `symptom: freeze` for systemd watchdog failures. Provide the application or unit name when known. Ask which journal records were available and when they were recorded. A freeze finding requires observed systemd watchdog evidence. See the [MCP diagnosis guide](../MCP.md#saved-evidence) for coverage and timestamp options.

## Regenerate the screenshots

The gallery shows LnxMon 5.0.0 on Linux x64 in an isolated X11 display. The activity was sampled from a real test host with a short demonstration workload. Screenshot readings and background process names vary by host. The screenshots illustrate the interface and workflow. Use [native verification](../PARITY.md#native-verification) for hardware acceptance results.

1. Build or extract the desktop and CLI programs. Open the desktop in a test Linux graphical session. Set `XDG_STATE_HOME` to a fresh temporary directory for the app launch if you want an empty history and default preferences.
2. From the repository root, start the example workload under a recognizable process name. The script runs for 150 seconds by default and sends only loopback TCP traffic.

   ```sh
   demo_dir=$(mktemp -d)
   ln -s "$(command -v python3)" "$demo_dir/example-load"
   "$demo_dir/example-load" docs/example/workload.py
   ```

3. In **Process**, filter for `example-load`. Let readings accumulate, then capture the application window. Switch to **Connections**, keep or re-enter the same filter, and capture the window with the coverage line visible.
4. Open **History**, select an observation near a visible change, and capture that window. For the terminal example, open `lnxmon-cli watch` in a terminal at least 120 columns by 24 rows and let the resource graphs accumulate.
5. Save window-only PNGs using the filenames above. Inspect them before sharing and keep unrelated desktop content and private paths out of the screenshots.
