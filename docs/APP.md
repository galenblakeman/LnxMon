# LnxMon desktop guide

[All guides](USER-GUIDE.md) · [Examples](example/README.md) · [CLI](CLI.md) · [MCP](MCP.md)

## Get started

Choose the desktop x64 or ARM64 build from [GitHub Releases](https://github.com/galenblakeman/LnxMon/releases). Extract the portable archive and run `./LnxMon`, or install the downloaded Debian package with `sudo apt install ./<file>.deb` and open LnxMon from the desktop launcher. The desktop requires an X11 or Wayland session and access to `/proc` and `/sys`.

Portable and source builds can check the stable GitHub feed under **Preferences → Updates**. The Debian package points to APT. Download the new Debian package and install it with APT to upgrade. See the [build guide](DEVELOPMENT.md) for source and release builds.

## Check current activity

Gauges show the latest resource readings above the chart. Choose Overlay, Small multiples, Heatmap, Logical processors, Temperatures or a resource focus from **Chart**. Use the cog to select resources and the 2m, 10m, 30m and 60m chips to change the live chart window. Longer windows fill as observations arrive. [Background collection](#background-collection) can fill gaps from earlier in the same boot. **Pause** holds the displayed chart while collection continues.

Left-click a recorded interval in any resource chart layout to open a snapshot. On the live chart, the dashboard holds the selected readings while sampling continues. In **Logical processors**, click within a processor's plot to include its individual reading. Use **Copy Snapshot** to copy the timestamp and readings, or **Return to live** to resume the dashboard.

- **Process** shows accessible processes. Sort by CPU, memory, I/O or another visible column, search by name or PID, and select a row to inspect it. **Group** groups by exact executable path. Pins follow a process lifetime or executable group. A group pin survives restart, and an individual pin is valid on the same Linux boot.
- **Jobs** shows systemd activity. Select the system or current-user manager. The service list combines loaded units, installed unit files and templates, and shows runtime state separately from enablement. The jobs view shows pending work. Start, Stop and Restart submit requests under the current user's systemd permissions. Check the refreshed state to see the result. Enable **Workers** and expand a service to see observed descendants of its verified main process. With Workers enabled, the service row includes those descendants in its resource totals. Inspect individual worker rows when you need attribution.
- **Connections** shows TCP and UDP endpoints with verified owners. Group by process or executable and open a group to inspect its endpoints. Optional TCP byte readings depend on kernel socket diagnostics and consecutive owner-matched observations. Check coverage when reading the list or traffic totals.
- **Usage** shows observed totals for Session, Day, or 7 days. Pick an ending date for either calendar period. A seven-day period includes the selected date and the preceding six days. The calendar totals omit periods when LnxMon was closed. Use them to inspect activity from an app that has already exited.
- **Startup** shows effective XDG autostart entries and installed systemd unit enablement. A user desktop entry takes precedence over the system entry with the same name. An enabled unit file can still be inactive.

## Inspect history and trends

1. Press **F7** or select **History** above the chart.
2. Choose an observation on the timeline. Compare the resource readings and process table for that moment. Check gaps and unavailable values before interpreting a spike.
3. Select **Connections** to see endpoints and available TCP traffic, or **Jobs** for the most recent systemd observation at or before that moment. Press **F7** to return to the timeline. The Jobs view shows when the inventory was read. LnxMon polls systemd about every 15 seconds and shows unavailable when it has no recent observation for the selected moment.
4. Switch to **Trends** for minute summaries. Choose a resource and a range to compare averages and peaks. A minute summary can describe a spike after detailed process observations have aged out.

For intermittent network lag, enable **Keep 7-day resource trends** under **File → Preferences → History** if needed. Then enter a hostname or IP you want to probe under **History → Trends → ICMP probe** and choose **Start probe**. Try `127.0.0.1` to verify local replies. Use an affected destination when investigating a network path. Select **ICMP latency ms** and compare its minute readings and timeouts with network activity over the same time range. Unavailable attempts can reflect name resolution or local access problems. Stop the probe when finished.

Detailed history is bounded and defaults to ten minutes. When **Keep history across restarts** is enabled under **File → Preferences → History**, the desktop reads recent checkpoints from the current boot. Trends retain up to seven days of observed minutes. Gaps can reflect missing or changed sources as well as time when LnxMon was closed.

### Enable per-app TCP accounting

In **File → Preferences → Process Traffic**, select **Observe per-app network traffic** and save. In **Connections**, use the observed send and receive rates and totals together with the coverage indicator. Accounting uses consecutive TCP socket observations with verified owners. Short-lived or unreadable sockets can be missed. UDP and QUIC traffic are outside byte accounting, though UDP endpoints can appear. Totals start fresh when you re-enable monitoring. To change the terminal dashboard’s TCP byte totals to a recent window, use the [CLI Connections view](CLI.md#monitor-connections-and-tcp-traffic).

## Capture and export evidence

- Use **Save incident** in History to keep observed samples and the selected moment in a `.lnxincident` file. Use **Open incident** to return to that moment. Desktop incidents include available endpoint, TCP traffic, and systemd observations. Older incidents and recordings from the terminal or MCP may have fewer activity details. A missing observation shows as unavailable. TCP totals reflect bytes observed through that moment, and systemd controls are disabled while reviewing.
- In **File → Preferences → Automatic captures**, enable capture and configure a threshold and hold under **Built-in triggers** or **Apps and jobs**. Built-in temperature rules use Celsius and require a readable sensor. Disk latency rules use milliseconds. For a scoped rule, enter an absolute executable path or a systemd service name. Service rules measure the verified main process. Scoped network rules use observed TCP traffic.
- In **Report options**, choose the save location and cooldown. After saving the preferences and triggering a rule, use **History → Saved Incidents** to find and open the recording. This list also includes recently saved or opened incident files. Use **Open incident** to browse directly to another file.
- Use **Export CSV** for the active view. Resource and process exports use the open incident when one is selected. Usage exports follow the selected period and date. Connections can export endpoints from an open incident when it contains endpoint observations. Trends exports the selected metric and range.

## Run performance tests

Open **Tools → Performance Tests…**. The sidebar uses **CPU/GPU**, **Memory**, **Disk**, and **Network**. Page headings, sidebar tooltips, and the active-test footer use the full test titles. One test runs at a time. Switch pages while it runs, and use the named **Stop** button or **F5** to stop it from any page. Results stay in the window and **Copy result** copies the selected test's readings. Closing during a run offers **Stop and close**, which waits for cleanup.

| Test | What it measures |
| --- | --- |
| CPU/GPU | CPU arithmetic throughput and optional offscreen Vulkan shader, geometry and texture throughput on one hardware Vulkan 1.3 adapter. The CPU preview shows utilization by logical processor, and the GPU preview shows frames from the selected adapter. The chart overlays available temperatures and any configured stop limits. CPU is the default. Optional temperature limits require an available sensor for the processor being tested. |
| Memory | Single-threaded read, write and copy bandwidth and dependent-load latency. Two 256 MiB buffers require at least 2 GiB available to the process. |
| Disk | Sequential direct reads and writes to a private temporary file in a writable folder on the filesystem you want to test. The plot shows read and write throughput from each phase’s start. Overlay all passes, follow the latest pass, or choose a specific pass. Highlight a pass from the legend to compare it with the others. Write timing includes the flush. Defaults are 256 MiB and three passes. |
| Network | Download, upload and latency using M-Lab NDT7 or Cloudflare HTTPS after you accept the selected provider's disclosure. Read each provider’s Privacy and Terms links before consenting. Download and upload use independent chart scales, and the two providers measure latency differently. |

For comparable results, keep the workload settings and power profile the same between runs. Save the readings with **Copy result** before closing the window. See [Compare disk passes](example/README.md#compare-disk-passes) for a worked example.

If the GPU option is unavailable, check for a hardware Vulkan 1.3 device, its driver and the Vulkan loader. Software adapters are excluded. For source builds, check that the [Vulkan worker was built](DEVELOPMENT.md).

## Customize the monitor

Open **File → Preferences** to preview themes, chart palettes and gauge styles. **Custom palettes** can import and export MacMon and WinMon palette JSON. **Monitored devices** selects disks, network interface and supported graphics devices. Set the secondary disk to **None** to monitor one disk. **Hardware sensors** enables sensor sampling and lets you choose exposed CPU and GPU fan channels. Automatic uses an identified CPU fan or the monitored GPU’s default fan reading. A driver may report a target percentage or RPM. Open **Tools → Hardware Info** for a refreshable, copyable inventory.

For the network interface, **Automatic** prefers a usable IPv4 or IPv6 default route. When neither is visible, it uses recent traffic on available interfaces. The network gauge tooltip and **Monitored devices** show the current interface and why Automatic chose it.

Use **View → Compact view** or Ctrl+Alt+M to keep a small gauge strip on screen. Esc returns to the full dashboard. General preferences include startup view and always-on-top.

On X11, Ctrl+Shift+M shows or hides LnxMon while it runs, provided the key combination is available. On Wayland, LnxMon requests Ctrl+Shift+M through the desktop shortcut portal. If the portal is unavailable or you prefer to assign the shortcut yourself, bind `lnxmon --toggle` in your desktop’s shortcut settings.

| Shortcut | Action |
| --- | --- |
| F1 / F7 / F8 | Open Guide / open History / pause or resume the chart |
| Ctrl+F / Ctrl+P | Search the active table / open Preferences |
| Ctrl+O / Ctrl+S | Open an incident / save an incident from History |
| Ctrl+E / Ctrl+Shift+I | Export CSV / open Hardware Info |
| Ctrl+Tab / Ctrl+Shift+Tab | Cycle activity tabs or Preferences sections |
| Esc | Clear focused activity search, return to Live, or exit Compact view |
| Left / Right / Home / End | Step samples, jump to the earliest visible sample, or return to Live on the focused chart |
| Ctrl+Left / Ctrl+Right | Step capture markers or focused History timeline events |
| Up and Down / Shift+F10 | Select an activity row / open its context menu |

## Linux measurements

| Reading | Interpretation |
| --- | --- |
| CPU | System and process percentages use whole-machine capacity. Rates need adjacent counter samples. |
| Memory | System used bytes are `MemTotal` minus `MemAvailable`. The reading describes the host counters. Process memory is resident bytes, so grouped totals can count shared pages more than once. The memory gauge tooltip shows **Pressure (10 s)** when Linux PSI is available. It reports the share of time at least one task stalled on memory over the kernel’s 10-second averaging window. Compare it with RAM use when investigating memory contention. |
| Disk | Activity comes from diskstats. Response time is the mean over completed operations in the interval. Capacity describes one directly matched mounted filesystem per selected disk. |
| Network | Gauges show selected-interface totals. Observed TCP bytes require matched socket ownership and continuity. UDP endpoints can be listed. |
| Sensors and GPU | Availability depends on the hardware, driver and read permissions. Inspect Hardware Info before interpreting a missing sensor. Process GPU engine percentages can exceed 100% when parallel engines are counted. |
| Usage | Observed CPU time, disk I/O and available GPU time are aggregated by executable. The daily archive retains up to 35 local calendar days. |

A dash represents an unavailable reading. Warm-up, a counter reset, a device change or a gap can make an interval unavailable. Desktop state lives under `$XDG_STATE_HOME/lnxmon` or `~/.local/state/lnxmon` by default.

### Sharing recordings

Incident files and CSV exports can include process names, executable paths, socket endpoints, systemd unit names and probe targets, depending on what was recorded and exported. Review the files before sharing. For journal-backed crash or watchdog evidence on the originating host, use the [MCP investigation workflow](MCP.md#investigate-a-journal-event).

### Counter sources and state

System and logical CPU use `/proc/stat`. Disk rates use 512-byte Linux diskstats sectors. Interface totals come from `/proc/net/dev`, with link speed from sysfs when published by the driver. Process CPU, memory and I/O use readable `/proc/<pid>` entries. Unreadable paths leave a process outside exact-path grouping. Socket coverage depends on the TCP/UDP tables and readable process file-descriptor links. TCP byte attribution additionally needs kernel socket diagnostic counters.

XDG Startup follows the [Desktop Application Autostart Specification](https://specifications.freedesktop.org/autostart/latest/). State placement follows the [XDG Base Directory Specification](https://specifications.freedesktop.org/basedir/). Preferences live in `preferences/settings.json` and daily Usage in `usage.json` under the LnxMon state directory. Usage is saved periodically and on normal close. A reboot clears remembered process lifetimes while preserving daily totals.

## Background collection

The desktop Debian package installs a systemd user service. In **File → Preferences → Background Collection**, enable **Collect resource history when LnxMon is closed** and click **Save**. Check for **Collecting** and a recent reading. The service samples every two seconds. Collection after sign-out depends on whether your user service manager keeps running. For a portable installation, you can [run the collector from a terminal](CLI.md#background-collection).

| Where to look | What you can recover |
| --- | --- |
| Live chart | Up to one hour of recent resource readings from the same boot. The last few seconds may appear after the next checkpoint. |
| **Open background trends** or **Trends → Background** | Up to seven days of saved minute summaries. Sleep and collection interruptions leave gaps. Hardware readings depend on the service’s access to sensors. |

Background samples do not include process details or add to daily Usage totals. Keep the desktop open for [automatic captures](#capture-and-export-evidence) with process evidence.

Turning collection off preserves both background archives. **Clear background history** deletes both and restarts collection if it was running.
