# Native LnxMon parity follow-up · December 12, 2026

This run follows the [December 11 native Linux report](native-linux-2026-12-11.md) and the [Light WSLg collapse-control finding](https://github.com/galenblakeman/WinMon/blob/main/docs/comparison/native-windows-2026-12-11.md). The baseline was LnxMon **6.1.1**, commit `8e871bd430c3ac2d74ed0c50c572f314ce9e56ba`, with the follow-up changes in the working tree. The checkout pins Avalonia **12.1.4**, MonCore **6.0.2-macos.1**, and .NET SDK **10.0.402** with latest-patch roll-forward. The installed SDK resolved to **10.0.405**.

The Ubuntu 26.04.1 LTS x86-64 host ran kernel `7.0.0-48-generic`. The native application used the active X11 remote desktop at `:10.0`, **2328 × 1357** and **96 DPI**. Client sizing and captures agree with **1×** scale. The host reported a Ryzen 7 5800U with 16 logical CPUs, an AMD graphics device, one NVMe disk (`nvme0n1`) and Wi-Fi (`wlp3s0`). The app had readable GPU and temperature data and no selected second-disk readings. The interface was English with explicit Light and Dark themes. Every launch used disposable XDG state, config and data directories. No system theme or display settings changed.

## Findings

| Original finding | Follow-up status |
| --- | --- |
| Preferences can crash after export | **Owner guard verified.** Reopened an incident, used History → Connections, switched to Process, exported Resources with Ctrl+E, pressed Esc, cleared the shared search and visited Jobs → Startup → Connections → Usage before Ctrl+P. Preferences opened in both themes with History hidden. Light X11 window metadata identified the dashboard as the transient owner after replay and History as the owner when opening Automatic captures from visible History. The one-off crash did not recur in these replays. A focused native check exercised all four visibility combinations through the actual dialog method in each theme and verified the selected owner or the no-dialog outcome. |
| Overview omits Network | **Fixed and seen live and reopened.** The legend uses visible series with readings. Network receive uses a separate rate scale with a labeled maximum in KiB/s in these captures. CPU, memory, disk activity and GPU use the percent axis. The unavailable second disk was omitted. |
| Minimum Jobs obscures inventory | **Improved.** Inventory and its source have a dedicated wrapping line. The service-name column is wider and rows are denser, with the worker expander taking space where it is available. At minimum size, the default split leaves two complete rows and part of a third in the captured state. CPU, Memory, I/O and trends remain on screen. The chart stays interactive in a shorter plot. Its labels are close together at minimum size. Collapsing the chart gives Jobs additional rows. |
| Snapshot hides neighbouring evidence | **Fixed and seen in both themes.** Chart click and arrow navigation select a moment with an inline Snapshot, Copy Snapshot, a chart marker and a separate observations table. At the smallest History size about two rows fit beside the selected-reading context in these captures. Return to live uses the existing History action. The live dashboard retains its pointer reading flyout. |
| Saved Connections conflates no match and missing evidence | **Improved.** A full-width wrapping status gives the selected timestamp, filter or observation result and available coverage. The live-recorded incident exposed partial endpoint and TCP coverage and the UDP byte limit. A derived fixture with the saved Linux connection frames removed displayed “No endpoint observation” at the same timestamp. A captured frame with unavailable connection tables has its own message. Existing unavailable rate values continue to show dashes. |
| Blank chart/activity controls | **Reproduced on native X11 and fixed.** The general button style supplied horizontal padding to the two 28-pixel buttons and clipped their indicators. The more specific icon-button style gives the chevrons room. X11 screenshots show the arrows. The focused check asserted the actual automation name and tooltip for both states of both controls in each theme. The host also has a Wayland seat, but launching with `DISPLAY` unset attempted X11 initialization and exited 134 with `XOpenDisplay failed`. Native Wayland rendering and WSLg after the fix remain unverified. |

The focused check used a temporary C# executable against the built desktop, running Avalonia on the active X11 display. It supplied an independent real Window as the History candidate so it could exercise visibility combinations unreachable from the normal dashboard shortcut. For each theme it showed or hid the dashboard and History candidate, called the app's actual Preferences creation and show methods, and asserted `IsVisible` and `Owner` before closing the dialog. It then invoked the actual collapse handler and asserted the automation name and tooltip for each state. The existing repository test project covers Linux core, CLI and MCP and has no desktop project reference.

## Save, reopen and CSV

Mouse selection was followed by a one-sample keyboard step. Both saved incidents were recordings of the host and included ordinary activity. For process checks, a disposable command bounded by `timeout 65` generated CPU load. Individual selection, group and Pin only used the `bash` filter. No service controls were activated.

| Theme | Selected time in Chicago | Saved observations and CSV data rows | Selected CPU | Selected receive |
| --- | --- | ---: | ---: | ---: |
| Dark | 14:45:05 | 30 each | 22.730118973074514% | 12255.60380484774 B/s |
| Light | 14:49:31 | 30 each | 21.810182275298555% | 23912.15016388497 B/s |

A local Python check decoded each gzip incident, read `Observations[SelectedIndex].Sample` and compared its UTC timestamp, CPU and receive rate to the corresponding CSV row. The comparisons used the full exported precision. The selected timestamps were `2026-12-12T20:45:05.9312769Z` and `2026-12-12T20:49:31.3204875Z`. The first Light export was a live-range export because the GTK location entry dropped the initial two path characters. After reopening with the complete path, the Light export matched the saved 30-row window. Recordings and CSV files remained in disposable storage.

## Verification commands

| Command | Result |
| --- | --- |
| `dotnet restore LnxMon.slnx --locked-mode` | Initial locked development restore passed. |
| `NuGetAudit=false dotnet restore LnxMon.slnx --locked-mode -m:1` | Restored locked development assets again after release builds changed the runtime target. |
| `dotnet build LnxMon.slnx --no-restore -m:1` | Final development build passed with zero warnings and errors. |
| `dotnet test tests/MonCore.Linux.Tests/MonCore.Linux.Tests.csproj --no-restore` | 362 passed, zero failed or skipped, using host access for VSTest. |
| `bash packaging/build-release.sh linux-x64` | NU1900. The NuGet vulnerability feed was inaccessible. |
| `NuGetAudit=false bash packaging/build-release.sh linux-x64` | Final sequential retry built all six Desktop, CLI and MCP assets and verified their checksums. One intermediate attempt overlapped the development restore and hit NETSDK1047. Vulnerability-feed validation remains outstanding. |
| `bash packaging/smoke-release.sh linux-x64 --current-display` | All six checksums and desktop entry validation passed. The tarball and extracted Debian package both opened windows on the current X11 display. |
| `bash packaging/smoke-headless.sh linux-x64` | Passed CLI and MCP smoke checks. Watch PTY checks covered layout, color, selection, search, History, settings and recording. |
| `dotnet src/LnxMon/bin/Debug/net10.0/LnxMon.dll` | Opened on native X11 with isolated XDG directories. Native input used XTest. Screenshots use X11 screen pixels cropped to the app client. |
| `timeout 20 dotnet exec --depsfile "$runtime/LnxMon.deps.json" --runtimeconfig "$runtime/LnxMon.runtimeconfig.json" "$runtime/NativeCheck.dll"` | Eight native owner assertions and eight control-label assertions passed. The temporary harness used a copy of the final desktop build at `$runtime`. |
| `gh release view v6.1.1 -R galenblakeman/LnxMon --json tagName,isDraft,publishedAt,url` | Returned the public, non-draft 6.1.1 release, published December 12 at 17:23:24 UTC. |

## Native captures

Window sizes below report the measured X11 surface before cropping nine pixels on each edge to remove surrounding desktop pixels from the transparent window margins. The charts and tables show actual samples, including the saved observations where marked. Screenshots exclude raw endpoint addresses, native picker contents and private process paths. No values in the retained app content were redacted.

| Capture | X11 surface | Evidence |
| --- | --- | --- |
| [Dark dashboard](assets/native-linux-followup-2026-12-12/dark-full.png) | 958 × 838 | Live dashboard and collapse indicators |
| [Dark pinned group](assets/native-linux-followup-2026-12-12/dark-pinned.png) | 958 × 838 | Filtered and pinned process group |
| [Dark Jobs](assets/native-linux-followup-2026-12-12/dark-jobs-min.png) | 698 × 618 | Minimum dashboard, systemd inventory |
| [Dark History](assets/native-linux-followup-2026-12-12/dark-history-min.png) | 678 × 478 | Minimum History, selected live reading |
| [Dark filtered Connections](assets/native-linux-followup-2026-12-12/dark-connections-empty.png) | 698 × 618 | Saved timestamp, no filter matches and partial coverage |
| [Dark missing Connections observation](assets/native-linux-followup-2026-12-12/dark-connections-missing.png) | 958 × 838 | Derived fixture with its Linux endpoint frames removed, shown alongside the live dashboard chart |
| [Light pinned group](assets/native-linux-followup-2026-12-12/light-pinned.png) | 958 × 838 | Filtered and pinned process group |
| [Light Jobs](assets/native-linux-followup-2026-12-12/light-jobs-min.png) | 698 × 618 | Minimum dashboard, systemd inventory |
| [Light Process](assets/native-linux-followup-2026-12-12/light-process-min.png) | 698 × 618 | Minimum dashboard, Process view |
| [Light History](assets/native-linux-followup-2026-12-12/light-history-min.png) | 678 × 478 | Minimum History, selected live reading |
| [Light reopened History](assets/native-linux-followup-2026-12-12/light-reopened.png) | 978 × 718 | Restored selection and Overview legend |
| [Light Preferences](assets/native-linux-followup-2026-12-12/light-preferences.png) | 818 × 786 | Dashboard-owned dialog after export, with keyboard focus |
| [Light collapsed chart](assets/native-linux-followup-2026-12-12/light-chart-collapsed.png) | 958 × 838 | Expanded activity and chart expand indicator |
| [Light collapsed activity](assets/native-linux-followup-2026-12-12/light-activity-collapsed.png) | 958 × 838 | Expanded plot and activity expand indicator |
| [Light Compact](assets/native-linux-followup-2026-12-12/light-compact.png) | 958 × 190 | Compact resource strip |
| [Dark Jobs after splitter adjustment](assets/native-linux-followup-2026-12-12/dark-jobs-split.png) | 958 × 838 | Live full dashboard with more vertical space allocated to Jobs |
| [Dark Temperatures Snapshot](assets/native-linux-followup-2026-12-12/dark-temperature-snapshot.png) | 960 × 700 | Saved resource observations from the derived fixture with selected temperature values |
| [Dark Compact](assets/native-linux-followup-2026-12-12/dark-compact.png) | 958 × 190 | Compact resource strip |

The report's desktop acceptance is limited to native X11. The named controls were inspected through Avalonia's automation properties. A screen reader, other DPI scales, other locales, ARM64 packages and the original WSLg configuration were outside this run. The chart/activity split was checked at its default proportions, via collapse/expand and by dragging the full-width Jobs splitter upward by 88 pixels. The adjusted Jobs view showed seven complete rows. A broader survey of custom splitter positions remains open.
