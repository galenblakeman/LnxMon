# LnxMon examples

[Overview](../../README.md) · [All guides](../USER-GUIDE.md) · [Desktop](../APP.md) · [CLI](../CLI.md) · [MCP](../MCP.md)

- [Find the process behind recent activity](#find-the-process-behind-recent-activity)
- [Look back at a spike](#look-back-at-a-spike)
- [Review activity while the desktop was closed](#review-activity-while-the-desktop-was-closed)
- [Compare disk passes](#compare-disk-passes)
- [Capture the next spike](#capture-the-next-spike)
- [Check connection coverage](#check-connection-coverage)
- [Review activity after an app exits](#review-activity-after-an-app-exits)
- [Inspect a service and its workers](#inspect-a-service-and-its-workers)
- [Compare RAM use and memory pressure](#compare-ram-use-and-memory-pressure)
- [Choose a fan reading](#choose-a-fan-reading)
- [Choose a dashboard layout](#choose-a-dashboard-layout)
- [Watch from a terminal](#watch-from-a-terminal)
- [Record, inspect and export an incident](#record-inspect-and-export-an-incident)
- [Check for recorded crashes or watchdog failures](#check-for-recorded-crashes-or-watchdog-failures)

## Find the process behind recent activity

![LnxMon desktop dashboard filtered to the example-load process](dashboard.png)

1. Open **Process** and sort by CPU.
2. Compare the live CPU gauge with the chart and the process's recent history.
3. Search for a process name or PID to narrow the list. Select the row to inspect its readings, or pin it to keep it visible as rankings change.

## Look back at a spike

![LnxMon History with a selected observation and its resource snapshot](history.png)

Press **F7** to open **History**. Select a row in the retained observations or move the slider to inspect a moment. Use the incident metric when choosing which resource to emphasize, and **Save incident** to keep the recording. If detailed history has aged out, use **Trends** for minute summaries. [History and capture guide](../APP.md#inspect-history-and-trends)

## Review activity while the desktop was closed

1. On a systemd desktop with the LnxMon Debian package, open **File → Preferences → Background Collection**. Enable **Collect resource history when LnxMon is closed** and save. Reopen preferences and check for **Collecting** and a recent reading.
2. Close LnxMon for a few minutes while you run a familiar workload, such as a project build. Stay signed in. Reopen LnxMon and select **10m** on the live chart to see the interval.
3. In **Trends**, choose **Background**. Compare the CPU peak with the minute average and check how much of the interval was observed. A short burst can raise the peak with little effect on the average.

The collector records machine resources. To identify a process next time, leave the desktop open and [set a capture rule](#capture-the-next-spike). You can also read the background archive from the [CLI](../CLI.md#background-collection) or [MCP](../MCP.md#background-trends).

## Compare disk passes

1. Open **Tools → Performance Tests… → Disk**. Choose a writable folder on the filesystem you want to measure. Check free space and planned writes. The default three passes write 768 MiB in total using a 256 MiB temporary file.
2. Choose **Start test**. Follow **Latest pass** during the run, then switch to **All passes** and highlight a pass in the legend. Each read or write curve starts at zero seconds for that phase.
3. Compare **Median read** and **Median write** with the individual rates in **Copy result**. If one pass is much slower, repeat with the same settings when other disk activity is low.

The test uses direct I/O and includes the flush in write timing. If the filesystem rejects direct I/O, choose another supported filesystem. [Performance test guide](../APP.md#run-performance-tests)

## Capture the next spike

1. Open **File → Preferences → Automatic captures** and select **Save a capture when a resource stays high**.
2. In **Built-in triggers**, enable CPU and set a threshold and hold time appropriate to the slowdown. To follow one program instead, use **Apps and jobs → Add rule**, choose an executable target, and enter its absolute executable path. Choose **Apply rule**.
3. In **Report options**, confirm the save location and cooldown. Save preferences. After a trigger, open **History → Saved Incidents**, select the automatic capture, and open it to review the saved moment and nearby samples.

For two saved recordings, use [CLI incident comparison](../CLI.md#query-saved-evidence) to compare observed coverage and peaks. Ask MCP for [before, during and after windows](../MCP.md#saved-evidence) when the recordings share a metric.

[Capture settings and measurement units](../APP.md#capture-and-export-evidence)

## Check connection coverage

![Connections filtered to a loopback workload, with partial TCP and endpoint coverage shown](connections.png)

To include per-app byte rates and totals, enable **Observe per-app network traffic** in **File → Preferences → Process Traffic** and save. In **Connections**, search for the process or executable and select the matching summary to inspect owned endpoints. In this example, a local loopback workload produces owned TCP socket rows. The status bar reports partial coverage, which limits conclusions about overall traffic. [Desktop connection measurements](../APP.md#linux-measurements)

## Review activity after an app exits

1. Let LnxMon observe an app while it runs, then close the app.
2. In **Usage**, choose **Day** or **7 days** and select an ending date. Search for the app and check its observed CPU time and disk I/O.
3. Check coverage before comparing dates. The calendar totals reflect periods LnxMon observed. With Usage active, use **Export CSV** to keep the selected period.

## Inspect a service and its workers

1. Open **Jobs**, select the system or current-user manager, and search the service list for the unit.
2. Enable **Workers** and expand a service with a worker count. The service row includes its observed workers in the resource totals. Select a worker to see its own readings.
3. In History, use **Jobs** at a selected moment to review the nearest available inventory at or before that time. Check the inventory timestamp before relating service state to a spike.

## Compare RAM use and memory pressure

Hover over the memory gauge during a slowdown. Compare used RAM with **Pressure (10 s)** when available. High RAM use with little observed stall time is different evidence from tasks spending time stalled on memory. Check the **Process** table for resident memory and inspect History around the same interval. [Linux memory measurements](../APP.md#linux-measurements)

## Choose a fan reading

Open **File → Preferences → Hardware sensors**, enable monitoring, and select an available channel under **CPU fan** or **GPU fan**. Save, then hover over the corresponding gauge to check the reading. The choices depend on what the driver exposes. GPU fan targets are percentages, and measured speed is shown in RPM where available.

## Choose a dashboard layout

- Choose **Small multiples** from **Chart** to compare resources on aligned timelines with separate scales.
- Choose **Focus · Network** to read receive and send for the selected interface. Inspect the live network gauge tooltip to confirm which interface is in use.
- Use **View → Compact view** for a gauge strip and press Esc to return to the full dashboard. Enable always-on-top in General preferences to keep the strip visible.

![Small multiples with separate scales for CPU, memory, disk, network and GPU](small-multiples.png)

![Compact view with live resource gauges](compact.png)

## Watch from a terminal

![LnxMon terminal monitor showing resource graphs and the example app’s connections and TCP traffic](terminal.png)

In an interactive terminal, start on Connections with endpoint details enabled.

```sh
lnxmon-cli watch --no-settings --tab connections --include-endpoints
```

Press `/`, enter `example-load`, and press Enter to filter for the optional loopback workload described below. Press Enter again on the selected app to see its TCP and UDP endpoints. Press B to enable TCP accounting and 1 to sort Connections by receive rate. Press R to select **1 min**. Compare **Received** and **Sent** with the period’s observed seconds while the workload runs. The rate columns still describe the displayed observation. Use Tab or F1–F5 to switch views, 1–6 to select a sort, and `[` or `]` to inspect retained observations. Space toggles between the held observation and the live view. [Terminal keyboard reference](../CLI.md#interactive-monitor)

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

With MCP registered, ask your agent to call `diagnose_system` with `symptom: crash` for coredump records or `symptom: freeze` for systemd watchdog failures. Provide the application or unit name when known. Ask which journal records were available and when they were recorded. A freeze finding requires observed systemd watchdog evidence. See the [MCP diagnosis guide](../MCP.md#investigate-a-journal-event) for coverage and timestamp options.

## Regenerate the screenshots

The gallery was captured on Linux x64 in an isolated X11 display. The activity was sampled from a real test host with a short demonstration workload. Screenshot readings and background process names vary by host. The screenshots illustrate the interface and workflow. Use [native verification](../PARITY.md#historical-native-verification--december-7) for hardware acceptance results.

1. Build or extract the desktop and CLI programs. Open the desktop in a test Linux graphical session. Set `XDG_STATE_HOME` to a fresh temporary directory for the app launch if you want an empty history and default preferences.
2. From the repository root, start the example workload under a recognizable process name. The script runs for 150 seconds by default and sends only loopback TCP traffic.

   ```sh
   demo_dir=$(mktemp -d)
   cp -L "$(command -v python3)" "$demo_dir/example-load"
   "$demo_dir/example-load" docs/example/workload.py
   ```

3. In **Process**, filter for `example-load`. Let readings accumulate, then capture the application window. Enable **Observe per-app network traffic** in **Process Traffic**. Switch to **Connections**, keep or re-enter the same filter, and capture the window with the coverage line visible.
4. Open **History**, click near a visible change on the chart to show a snapshot, and capture that window. For the layout examples, capture Small multiples and then Compact view. For the terminal example, run `lnxmon-cli watch --no-settings --tab traffic --filter example-load` in a color-capable terminal at least 120 columns by 24 rows. Let the resource graphs accumulate and press R to show the 1-minute totals. Leave `NO_COLOR` unset for this capture.
5. Save window-only PNGs using the filenames above. Inspect them before sharing and keep unrelated desktop content and private paths out of the screenshots.
