# Native Mon comparison · Linux · December 11, 2026

LnxMon completed the native investigation from CPU ranking through saved incident and CSV export. The highest-impact issue was a one-off crash when opening Preferences after export. The compact layout remained usable in both themes. At minimum dashboard size, Jobs lost most of its visible inventory and truncated its status. WinMon and MacMon were compared from their local source and illustrative galleries. Their runtime behavior was outside this Linux run.

[December 12 follow-up](native-linux-followup-2026-12-12.md) records the status of these findings on LnxMon 6.1.1.

## Environment and reference drift

Repository root `/home/galen/Projects/LnxMon`. The working tree was initially clean. Ubuntu 26.04.1 LTS x86-64, kernel `7.0.0-48-generic`, X11 remote display `:10.0` at **2960 × 1332**, 96 × 96 DPI, effective **100% (1×)**, system text scale 1.0. English UI, host locale `en_US.UTF-8`. The report date is America/Chicago. Native screenshots show the local session clock. No changes to system display or theme settings were required.

| App | Starting reference | Local code examined | Drift and SDK |
| --- | --- | --- | --- |
| LnxMon | 6.1.0 | 6.1.0 · `1595ed18441853753821da155e22c71503786c69` | Version matches. SDK pin 10.0.402, resolved 10.0.405 via latest-patch roll-forward. Avalonia 12.1.4 and MonCore 6.0.2-macos.1. |
| WinMon | 6.0.3 | 6.0.3 · `dc849352642191c756e4e03bce82d225074450e8` | Version matches. Local `v6.0.3` points to `1427dfabbb7efaa9cf97ff4d722c93d8c3b111b4`, distinct from HEAD. SDK pin 10.0.402. |
| MacMon | 6.0.3 | 6.0.2 · `82d5a0757ed681815b96ced681b0fb925ef897e6` | Local metadata is one patch behind the requested reference. Latest locally available release tag was `v6.0.2` at `7ec6b2dff8dabc34684c14156df5f69ef76aef37`. HEAD includes the Startup tab. SDK pin 10.0.401 and MonCore 6.0.2-macos.3. |

The sibling versions describe the checked-out source. Published 6.0.3 MacMon availability could not be established from the available evidence. The December 6 targets in [LnxMon parity notes](../PARITY.md) were WinMon 6.0.2 and MacMon 6.0.0. The dated native runs, test counts and gap lists in those notes are historical. Current checks used [LnxMon's desktop guide](../APP.md), [current Linux source](../../src/LnxMon), and the pinned sibling guides and code. [WinMon guide](https://github.com/galenblakeman/WinMon/blob/dc849352642191c756e4e03bce82d225074450e8/docs/APP.md) · [MacMon guide](https://github.com/galenblakeman/MacMon/blob/82d5a0757ed681815b96ced681b0fb925ef897e6/docs/APP.md)

## Native verification

Commands ran from the repository root.

| Command | Result |
| --- | --- |
| `dotnet restore LnxMon.slnx --locked-mode -m:1` | Passed with cached locked dependencies. |
| `dotnet build LnxMon.slnx --no-restore -m:1` | Passed, zero warnings and errors. |
| `dotnet test tests/MonCore.Linux.Tests/MonCore.Linux.Tests.csproj --no-restore` | Initial sandboxed run aborted when VSTest couldn't open a local socket. On the native host the same command passed 250/250, zero skipped. |
| `dotnet run --project src/LnxMon --no-restore` | Initial launch hit NU1900 after the release restore regenerated assets. An attempted direct apphost launch also exited 131 because it could not discover the user-installed .NET runtime. |
| `dotnet restore LnxMon.slnx --locked-mode -m:1 -p:NuGetAudit=false` | Recovered the locked development assets from the cache. Repeated the build and tests successfully. |
| `dotnet src/LnxMon/bin/Debug/net10.0/LnxMon.dll` | Opened on native X11 and produced the initial and dark captures. |
| `dotnet run --project src/LnxMon --no-build --no-restore` | Reopened the compiled project on native X11 and produced the explicit Light captures. |
| `bash packaging/build-release.sh linux-x64` | Initial attempt failed on NU1900 because the NuGet vulnerability feed was inaccessible. |
| `NuGetAudit=false bash packaging/build-release.sh linux-x64` | Built Desktop, CLI and MCP tarballs and Debian packages. All six checksums passed. Vulnerability-feed validation remained outstanding. |
| `bash packaging/smoke-release.sh linux-x64 --current-display` | Passed. All six checksums, desktop entry validation and window appearance from both the tarball and extracted Debian package passed. |
| `bash packaging/smoke-headless.sh linux-x64` | Passed for CLI/MCP package checks. The Watch PTY checks passed for layout, color, selection, search, history, settings and recording. |

Both capture launches used `XDG_STATE_HOME=/tmp/mon-native-dec11/state`, `XDG_CONFIG_HOME=/tmp/mon-native-dec11/config` and `XDG_DATA_HOME=/tmp/mon-native-dec11/data`. The tests and graphical commands needed native host access for local sockets or X11. Package smoke used its own temporary state.

## Investigation walkthrough

1. **Find a CPU contributor.** Ran a disposable, time-limited `timeout 420 bash -c 'while :; do :; done'` workload. In Process, sorted by CPU, searched `bash` and selected the busy individual row. Group combined two bash lifetimes, and Pin only kept the selected executable group visible at 6.3% machine CPU. [Individual](assets/native-linux-2026-12-11/08-dark-individual.png) · [Grouped](assets/native-linux-2026-12-11/09-dark-grouped.png) · [Pinned](assets/native-linux-2026-12-11/10-dark-pinned.png)
2. **Inspect related activity.** Checked Jobs inventory and Connections, including Connections at the reopened moment. With the bash filter carried over, no matching endpoint was shown and the inventory stated partial TCP coverage. Clearing the search exposed the broader live endpoint inventory. Bash was also visible at the top of Session Usage, giving cumulative context for the controlled CPU load. The workload did no network work. No service mutations or process controls were invoked. [Saved-moment Connections](assets/native-linux-2026-12-11/17-dark-incident-connections.png) · [Session Usage](assets/native-linux-2026-12-11/14-dark-usage.png)
3. **Select an observation.** Pressed F7, clicked an interval in Detailed history, and saw the marker, selected row, snapshot and “live recording continues.” The preserved example moment was **20:16:00**, at 5.6% CPU and 27.0% memory. This was a manually chosen comparison moment, separate from the live busy-row observation. The explicit Light pass also selected 20:16:47 from retained history. [Dark snapshot](assets/native-linux-2026-12-11/15-dark-history-selected.png) · [Light snapshot](assets/native-linux-2026-12-11/31-light-history-selected.png)
4. **Save and reopen.** Used History → Save incident and the native picker to write `audit.lnxincident` (about 970 KiB). Open incident restored 20:16:00, its selected row and saved-incident label in both themes. [Dark reopened](assets/native-linux-2026-12-11/16-dark-reopened.png) · [Light reopened](assets/native-linux-2026-12-11/32-light-reopened.png)
5. **Export.** From the dashboard with the incident open, pressed Ctrl+E, chose Resources and saved `audit.csv` through the native picker. Parsed **104 data rows** with UTC timestamps from `2026-12-12T02:15:27.1972391Z` through `2026-12-12T02:17:10.1897942Z`, consistent with the saved timeline. The header included gap, interval, resource, selected-device and rate fields. The incident and CSV stayed in the disposable output directory. [Export options](assets/native-linux-2026-12-11/18-dark-export-options.png) · [Native picker](assets/native-linux-2026-12-11/19-native-export-picker.png)

## Feature matrix

**Present** covers the named task, **Partial** indicates a material scope or workflow limitation, **Unavailable** indicates no equivalent found for the named surface, and **Intentionally platform specific** describes an OS-specific source or tool. **N** is observed on native Linux. **D** is supported by current code or documentation. **F** is visual evidence from an illustrative gallery. Results for dependent measurements assume a supported collector and permissions.

| User task and measurement meaning | LnxMon 6.1.0 | WinMon 6.0.3 | MacMon local 6.0.2 |
| --- | --- | --- | --- |
| Monitor live resources, switch layouts, keep a compact strip | **Present · N/D**. Overlay, compact and resize observed. Other layouts in source/guide. | **Present · D/F**. Narrow and Compact examples, resource focus and logical processors. | **Present · D/F**. Similar compact/full hierarchy, native menu-bar integration documented. |
| Identify a CPU contributor and keep it visible | **Present · N**. Individual, exact-path grouping and pins. Dashboard CPU uses whole-machine capacity. | **Present · D/F**. Whole-machine CPU in dashboard, one-logical-processor CPU for scoped capture rules. | **Present · D/F**. Executable grouping and app-bundle filtering, with native process readings. |
| Interpret memory and pressure | **Present · N/D**. Host use is MemTotal minus MemAvailable, process memory is resident. PSI measures stalled time. | **Present · D/F**. Physical RAM, committed bytes against commit limit, and paging reads describe different resources. | **Present · D/F**. Physical use, memory pressure and compression, with unified GPU memory semantics. |
| Correlate disk or interface activity | **Present · N/D**. Diskstats utilization and completed-I/O latency, binary KiB/s on network, device reported by selector. | **Present · D/F**. Disk activity, read/write throughput and response time. Decimal network byte rates and reported link speed. | **Present · D/F**. Estimated I/O activity, completed-I/O latency and decimal network rates. Data volume can substitute for unavailable device-specific free space with an explicit label. |
| Attribute work to a managed background service | **Present · N/D**. System/user systemd services, pending jobs, and observed descendants. Enablement and runtime state are separate. | **Present · D/F**. Windows services and observed workers, with shared-host totals. | **Present · D/F**. Loaded jobs in the current launchd bootstrap context, with verified host and observed descendants. |
| Find startup configuration | **Partial · N/D**. Effective XDG entries and installed systemd enablement. Cron and shell initialization are outside inventory. | **Present · D**. Startup Apps view in current WPF code. Windows startup inventory has its own source and scope. | **Partial · D**. Configured launchd plists and legacy login items. Modern SMAppService registrations and approval state require macOS settings. |
| Trace an app's endpoints and observed byte volume | **Partial · N/D**. Owned TCP/UDP endpoints. Optional owner-matched TCP counters. UDP byte attribution unavailable. | **Present · D/F**. Endpoints plus optional TCP/UDP traffic service, with delayed provisional rates and coverage. | **Partial · D**. Descriptor visibility and observed traffic constrained by permissions and sampling coverage. |
| Attribute accumulated resource use after exit | **Present · N/D**. Observed CPU time and I/O by executable, Session/Day/7 days, 35-day calendar archive. Session visually checked. | **Present · D/F**. Session and daily/weekly observed CPU, I/O and GPU, including unattributed CPU. | **Present · D/F**. Session and daily/weekly observed CPU and I/O, with explicit observed seconds. |
| Review a moment, reopen an incident and export | **Present · N**. Selected moment, native picker, saved-moment reopen and resource CSV exercised. | **Present · D/F**. Retained moment, incident spans and CSV. | **Present · D**. Recorded moment, incident capture and window/range CSV. |
| Compare per-process behavior before, during and after a spike in desktop History | **Unavailable · N/D**. Detailed History shows the selected sample. MCP provides metric windows for suitable saved incidents. | **Present · D/F**. Compare periods table beside the selected timeline. | **Present · D**. Comparison table and separate At this moment view. |
| Diagnose crashes using platform events | **Intentionally platform specific · D**. Journal-backed evidence through MCP. | **Intentionally platform specific · D/F**. Windows events and crash history in desktop investigation. | **Intentionally platform specific · D**. macOS crash reports and native diagnostics. |
| Read GPU and thermal sensors | **Partial · N/D**. CPU/disk temperature and an AMD GPU read on this host. Per-process GPU fields had unavailable entries. Driver support governs coverage. | **Partial · D/F**. Sensor service and supported devices determine available channels. | **Partial · D/F**. Supported Apple hardware governs thermal and IOReport readings. Fanless can be explicit. |
| Adapt appearance and language | **Partial · N/D**. Preferences, Light/Dark, palettes and previews exercised. English strings observed and broader localization remains open. | **Present · D/F**. Theme, palettes, gauge styles and documented language choice. | **Present · D/F** for appearance. Avalonia previews and native integration documented. Language breadth was outside review. |
| Run WinMon benchmark and stress tools | **Unavailable · D**. No equivalent desktop suite found. | **Intentionally platform specific · D**. WinMon performance, network speed and stress tooling. | **Unavailable · D**. No equivalent desktop suite found. |

## Visual comparison

The three galleries share a gauge strip, resource timeline and activity-table hierarchy. The WinMon narrow fixture preserves several process rows in the pictured layout, while the Linux minimum-size Jobs capture leaves one complete row. The comparison mixes different table types and window sizes, so it identifies a Linux layout constraint, with no cross-platform pixel or density threshold inferred. WinMon's fixture includes Windows-composed caption buttons. The MacMon fixture uses headless Avalonia Skia at 1000 × 900 for Full and 1000 × 166 for Compact and omits macOS window decorations. Linux's actual main window uses an app-drawn title strip and border-only native decorations. The GTK export picker capture includes native X11 window-manager chrome. [WinMon fixture provenance](https://github.com/galenblakeman/WinMon/blob/dc849352642191c756e4e03bce82d225074450e8/docs/example/README.md) · [MacMon fixture provenance](https://github.com/galenblakeman/MacMon/blob/82d5a0757ed681815b96ced681b0fb925ef897e6/docs/example/README.md)

Overlay aligns intervals across resources in all three examples. For throughput comparisons, read the stated network maximum and the app's rate units. Linux's displayed network ceiling varied between 50 and 500 KiB/s across the captures, and the reopen showed the earlier recording's 50 KiB/s scale. A similar-height network spike can therefore describe a different rate. Linux kept plot and table headers aligned in the sampled full windows, and Compact kept all five active gauges visible without exposing a second disk that lacked readings. [Linux full](assets/native-linux-2026-12-11/21-light-full.png) · [WinMon narrow fixture](https://github.com/galenblakeman/WinMon/blob/dc849352642191c756e4e03bce82d225074450e8/docs/example/example_narrow.png) · [MacMon Network focus fixture](https://github.com/galenblakeman/MacMon/blob/82d5a0757ed681815b96ced681b0fb925ef897e6/docs/example/example_focus_network.png)

## Ranked findings

| Rank and severity | Reproduction | Expected | Actual and evidence |
| --- | --- | --- | --- |
| 1 · High · Preferences can terminate the app after incident export | Reopen an incident, use History → Connections, switch to Process, open Ctrl+E, export Resources. Dismiss the dashboard selection with Esc, clear the search, visit Jobs → Startup → Connections → Usage, then press Ctrl+P. | Preferences opens attached to a visible dashboard and the investigation remains available. | Observed once. .NET exited 134 with `InvalidOperationException: Cannot show window with non-visible owner` at `MainWindow.ShowPreferencesDialogAsync` in `MainWindow.Preferences.cs:67`. The app launched again and Preferences opened normally in the new session. The screenshot shows the last visible state before the crashing shortcut. Deterministic reproduction is unverified. [Usage before crash](assets/native-linux-2026-12-11/14-dark-usage.png) |
| 2 · Medium · History Overview omits a plotted resource from its legend | F7 → Detailed history → Overview with network samples present. Compare the resource list with the trajectories and scale labels. | Every plotted resource is named and its scale is identifiable. | The legend reads “CPU · Memory · Disk activity · GPU” while the purple throughput trace and “Network: 50 KiB/s” ceiling are visible. The percentage axis reads correctly for percentage metrics, but reading the purple trace against it gives the wrong unit. [Saved Overview](assets/native-linux-2026-12-11/16-dark-reopened.png) |
| 3 · Medium · Minimum-size Jobs view obscures inventory context | Choose Jobs in Full and resize to the 698 × 618 X11 surface without changing the splitters. | Users can read the inventory count and identify multiple visible service rows at the supported minimum. | Status ends in an ellipsis, the service name is shortened and only one full row fits. Restoring 958 × 838 recovers the space. Process at the same minimum fits several shorter rows. [Narrow Jobs](assets/native-linux-2026-12-11/06-dark-narrow.png) · [Full Jobs](assets/native-linux-2026-12-11/11-dark-jobs.png) · [Narrow Process](assets/native-linux-2026-12-11/22-light-narrow.png) |
| 4 · Medium · Selecting a History point masks neighbouring evidence | F7, click near the middle of the chart in either theme. | Selected values and neighbouring observation columns remain simultaneously readable. | The Snapshot card covers the center of the observations, including CPU and memory readings behind it. The moment marker and selected row remain visible outside the card and reopening without the card exposes the columns. [Dark selected](assets/native-linux-2026-12-11/15-dark-history-selected.png) · [Light selected](assets/native-linux-2026-12-11/31-light-history-selected.png) |
| 5 · Low · Historical empty list and incomplete coverage are hard to distinguish | Filter Process by `bash`, select a moment, then open its Connections view. | Show why no rows match while keeping the historical timestamp and coverage explanation readable. | The list is blank, the bottom says “Select a connection,” and the crowded status shows “TCP partial” and “0 shown” but cuts off its final coverage clause. Clearing search exposes observed rows. Dashes in the populated views correctly differentiate unavailable values from numerical zero. [Filtered saved moment](assets/native-linux-2026-12-11/17-dark-incident-connections.png) · [Populated Connections](assets/native-linux-2026-12-11/13-dark-connections.png) |

Keyboard checks exercised F7, Ctrl+P, Ctrl+E, Ctrl+Alt+M, Esc from Compact and Ctrl+Tab between activity views. Tab moved from the theme selector to Chart palette in Dark Preferences and produced a visible blue focus highlight. Native save/open and explicit Light/Dark transitions worked with the stated crash exception. This sampling did not cover every tab stop, screen readers or high-contrast themes. [Preferences focus](assets/native-linux-2026-12-11/04-dark-preferences-focus.png)

## Capture register

Every row below inherits **English**, **100% (1×)** and the same saved **Automatic** device selection: primary `nvme0n1`, secondary Automatic with no readings in the captured device panel, network `wlp3s0` via default route, and AMD GPU `0000:05:00.0`. These were the effective devices observed in Preferences. Sizes are measured X11 app surfaces in pixels, including the client-drawn border area. The native picker frame is measured separately. The main app chart plots actual samples, including ordinary host activity and the controlled bash load. The chart inside Appearance Preferences uses illustrative preview data.

| Capture | Window size | Theme | Data |
| --- | --- | --- | --- |
| [01 · Full dashboard, first launch](assets/native-linux-2026-12-11/01-light-full.png) | 958 × 838 | System → Light | Live |
| [02 · Preferences · General](assets/native-linux-2026-12-11/02-light-preferences.png) | 818 × 786 | System → Light | Settings |
| [03 · Preferences · Monitored devices](assets/native-linux-2026-12-11/03-light-devices.png) | 818 × 786 | System → Light | Live device status |
| [04 · Preferences · Appearance, Tab focus](assets/native-linux-2026-12-11/04-dark-preferences-focus.png) | 818 × 786 | Dark | Illustrative preview |
| [05 · Full dashboard](assets/native-linux-2026-12-11/05-dark-full.png) | 958 × 838 | Dark | Live |
| [06 · Narrow dashboard · Jobs](assets/native-linux-2026-12-11/06-dark-narrow.png) | 698 × 618 | Dark | Live |
| [07 · Compact](assets/native-linux-2026-12-11/07-dark-compact.png) | 958 × 190 | Dark | Live |
| [08 · Process · individual, selected](assets/native-linux-2026-12-11/08-dark-individual.png) | 958 × 838 | Dark | Live |
| [09 · Process · grouped](assets/native-linux-2026-12-11/09-dark-grouped.png) | 958 × 838 | Dark | Live |
| [10 · Process · pinned only](assets/native-linux-2026-12-11/10-dark-pinned.png) | 958 × 838 | Dark | Live |
| [11 · Jobs](assets/native-linux-2026-12-11/11-dark-jobs.png) | 958 × 838 | Dark | Live |
| [12 · Startup](assets/native-linux-2026-12-11/12-dark-startup.png) | 958 × 838 | Dark | Live configuration |
| [13 · Connections](assets/native-linux-2026-12-11/13-dark-connections.png) | 958 × 838 | Dark | Live, partial coverage |
| [14 · Usage](assets/native-linux-2026-12-11/14-dark-usage.png) | 958 × 838 | Dark | Live session totals |
| [15 · History · selected moment](assets/native-linux-2026-12-11/15-dark-history-selected.png) | 978 × 718 | Dark | Retained live samples |
| [16 · History · reopened incident](assets/native-linux-2026-12-11/16-dark-reopened.png) | 978 × 718 | Dark | Saved live samples |
| [17 · Connections · filtered saved moment](assets/native-linux-2026-12-11/17-dark-incident-connections.png) | 958 × 838 | Dark | Saved live endpoint observations |
| [18 · Resource export dialog](assets/native-linux-2026-12-11/18-dark-export-options.png) | 358 × 186 | Dark | Saved incident scoped |
| [19 · Export file picker · native chrome](assets/native-linux-2026-12-11/19-native-export-picker.png) | 1096 × 822 client, 1106 × 856 framed | GTK Light, invoked from Dark | File picker |
| [20 · Preferences · Appearance](assets/native-linux-2026-12-11/20-light-preferences-appearance.png) | 818 × 786 | Light | Illustrative preview |
| [21 · Full dashboard](assets/native-linux-2026-12-11/21-light-full.png) | 958 × 838 | Light | Live plus recovered samples before restart gap |
| [22 · Narrow dashboard · Process](assets/native-linux-2026-12-11/22-light-narrow.png) | 698 × 618 | Light | Live plus recovered samples |
| [23 · Compact](assets/native-linux-2026-12-11/23-light-compact.png) | 958 × 190 | Light | Live |
| [24 · Process · individual](assets/native-linux-2026-12-11/24-light-individual.png) | 958 × 838 | Light | Live |
| [25 · Process · grouped](assets/native-linux-2026-12-11/25-light-grouped.png) | 958 × 838 | Light | Live |
| [26 · Process · pinned only](assets/native-linux-2026-12-11/26-light-pinned.png) | 958 × 838 | Light | Live |
| [27 · Jobs](assets/native-linux-2026-12-11/27-light-jobs.png) | 958 × 838 | Light | Live |
| [28 · Startup](assets/native-linux-2026-12-11/28-light-startup.png) | 958 × 838 | Light | Live configuration |
| [29 · Connections](assets/native-linux-2026-12-11/29-light-connections.png) | 958 × 838 | Light | Live, partial coverage |
| [30 · Usage](assets/native-linux-2026-12-11/30-light-usage.png) | 958 × 838 | Light | Live session totals |
| [31 · History · selected moment](assets/native-linux-2026-12-11/31-light-history-selected.png) | 978 × 718 | Light | Retained live samples |
| [32 · History · reopened incident](assets/native-linux-2026-12-11/32-light-reopened.png) | 978 × 718 | Light | Saved live samples |
| [33 · Connections · unfiltered saved moment](assets/native-linux-2026-12-11/33-light-incident-connections.png) | 958 × 838 | Light | Saved live endpoint observations |
| [34 · Usage · after Ctrl+Tab](assets/native-linux-2026-12-11/34-light-keyboard-usage.png) | 958 × 838 | Light | Live session totals |

## Verification limits

No native Windows or macOS session was available. Sibling fixtures establish layout and control placement only. Current sibling documentation and source establish supported behavior, with no runtime validation of shortcut behavior, native chrome differences, performance or sensor accuracy in those apps. Additional Linux limits include Wayland, fractional and mixed-DPI displays, other locales, assistive technology, physical sensor calibration, a readable second disk, calendar-period exports, process and service mutations, automatic captures, seven-day retention and cross-host incident compatibility. Package smoke covered Linux x64. ARM64, signed release provenance, published updates, the NuGet vulnerability feed and actual suspend/reboot were outside the verified set.

The capture register covers 34 screenshots. Every relative image link was checked against the repository, and the commit scope was restricted to this report and its PNG assets.
