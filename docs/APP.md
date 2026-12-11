# LnxMon desktop guide

[All guides](USER-GUIDE.md) · [Examples](example/README.md) · [CLI](CLI.md) · [MCP](MCP.md)

## Get started

Choose the desktop x64 or ARM64 build from [GitHub Releases](https://github.com/galenblakeman/LnxMon/releases). Extract the portable archive and run `./LnxMon`, or install the downloaded Debian package with `sudo apt install ./<file>.deb` and open LnxMon from the desktop launcher. The desktop requires an X11 or Wayland session and access to `/proc` and `/sys`.

Portable and source builds can check the stable GitHub feed under **Preferences → Updates**. The Debian package points to APT. Download the new Debian package and install it with APT to upgrade. See the [build guide](DEVELOPMENT.md) for source and release builds.

## Check current activity

Gauges show the latest resource readings above the chart. Choose Overlay, Small multiples, Heatmap, Logical processors, Temperatures or a resource focus from **Chart**. Use the cog to select resources and the 2m, 10m, 30m and 60m chips to change the live chart window. Longer windows fill as observations arrive. **Pause** holds the displayed chart while collection continues.

- **Process** shows accessible processes. Sort by CPU, memory, I/O or another visible column, search by name or PID, and select a row to inspect it. **Group** groups by exact executable path. Pins follow a process lifetime or executable group. A group pin survives restart, and an individual pin is valid on the same Linux boot.
- **Jobs** shows systemd activity. Select the system or current-user manager. The service list combines loaded units, installed unit files and templates, and shows runtime state separately from enablement. The jobs view shows pending work. Start, Stop and Restart submit requests under the current user's systemd permissions. Check the refreshed state to see the result.
- **Connections** shows TCP and UDP endpoints with verified owners. Group by process or executable and open a group to inspect its endpoints. Optional TCP byte readings depend on kernel socket diagnostics and consecutive owner-matched observations. Check coverage when reading the list or traffic totals.
- **Usage** shows observed totals for Session, Day, or 7 days. Pick an ending date for either calendar period. A seven-day period includes the selected date and the preceding six days. The calendar totals omit periods when LnxMon was closed. Use them to inspect activity from an app that has already exited.
- **Startup** shows effective XDG autostart entries and installed systemd unit enablement. A user desktop entry takes precedence over the system entry with the same name. An enabled unit file can still be inactive.

## Inspect history and trends

1. Press **F7** or select **History** above the chart.
2. Choose an observation on the timeline. Compare the resource readings and process table for that moment. Check gaps and unavailable values before interpreting a spike.
3. Select **Connections** to see endpoints and available TCP traffic, or **Jobs** for the most recent systemd observation at or before that moment. Press **F7** to return to the timeline. The Jobs view shows when the inventory was read. LnxMon polls systemd about every 15 seconds and shows unavailable when it has no recent observation for the selected moment.
4. Switch to **Trends** for minute summaries. Choose a resource and a range to compare averages and peaks. A minute summary can describe a spike after detailed process observations have aged out.

Detailed history is bounded and defaults to ten minutes. When restart recovery is enabled, the desktop reads recent checkpoints from the current boot. Trends retain up to seven days of observed minutes. Gaps can reflect missing or changed sources as well as time when LnxMon was closed.

## Capture and export evidence

- Use **Save incident** in History to keep observed samples and the selected moment in a `.lnxincident` file. Use **Open incident** to return to that moment. Desktop incidents include available endpoint, TCP traffic, and systemd observations. Older incidents and recordings from the terminal or MCP may have fewer activity details. A missing observation shows as unavailable. TCP totals reflect bytes observed through that moment, and systemd controls are disabled while reviewing.
- Use **Automatic captures** to configure resource rules with a threshold and a consecutive-sample hold. Use an existing output location or the default capture directory. After a trigger, open the saved incident from History.
- Use **Export CSV** for the active view. Resource and process exports use the open incident when one is selected. Usage exports follow the selected period and date. Connections can export endpoints from an open incident when it contains endpoint observations. Trends exports the selected metric and range.

## Customize the monitor

Open **File → Preferences** to preview themes, chart palettes and gauge styles. **Custom palettes** can import and export MacMon and WinMon palette JSON. **Devices** selects disks, network interface and supported graphics devices. Set the secondary disk to **None** to monitor one disk. **Hardware sensors** lets you configure available readings. Open **Tools → Hardware Info** for a refreshable, copyable inventory.

For the network interface, **Automatic** prefers a usable IPv4 or IPv6 default route. When neither is visible, it uses recent traffic on available interfaces. The network gauge tooltip and Devices preferences show the current interface and why Automatic chose it.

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
| Memory | System used bytes are `MemTotal` minus `MemAvailable`. The reading describes the host counters. Process memory is resident bytes, so grouped totals can count shared pages more than once. |
| Disk | Activity comes from diskstats. Response time is the mean over completed operations in the interval. Capacity describes one directly matched mounted filesystem per selected disk. |
| Network | Gauges show selected-interface totals. Observed TCP bytes require matched socket ownership and continuity. UDP endpoints can be listed. |
| Sensors and GPU | Availability depends on the hardware, driver and read permissions. Inspect Hardware Info before interpreting a missing sensor. Process GPU engine percentages can exceed 100% when parallel engines are counted. |
| Usage | Observed CPU time, disk I/O and available GPU time are aggregated by executable. The daily archive retains up to 35 local calendar days. |

A dash represents an unavailable reading. Warm-up, a counter reset, a device change or a gap can make an interval unavailable. Desktop state lives under `$XDG_STATE_HOME/lnxmon` or `~/.local/state/lnxmon` by default.

### Counter sources and state

System and logical CPU use `/proc/stat`. Disk rates use 512-byte Linux diskstats sectors. Interface totals come from `/proc/net/dev`, with link speed from sysfs when published by the driver. Process CPU, memory and I/O use readable `/proc/<pid>` entries. Unreadable paths leave a process outside exact-path grouping. Socket coverage depends on the TCP/UDP tables and readable process file-descriptor links. TCP byte attribution additionally needs kernel socket diagnostic counters.

XDG Startup follows the [Desktop Application Autostart Specification](https://specifications.freedesktop.org/autostart/latest/). State placement follows the [XDG Base Directory Specification](https://specifications.freedesktop.org/basedir/). Preferences live in `preferences/settings.json` and daily Usage in `usage.json` under the LnxMon state directory. Usage is saved periodically and on normal close. A reboot clears remembered process lifetimes while preserving daily totals.
