# LnxMon parity status

Target references: local WinMon 6.0.2 and MacMon 6.0.0 on December 6, 2026. Parity means supported Linux equivalents with explicit availability and native meanings. WinMon's user-facing performance and stress tools are excluded. Internal performance checks remain part of verification.

| Area | Current status | Next work |
| --- | --- | --- |
| Portable core | MonCore 6.0.2-macos.1 pinned locally with package locks; MonitorSession owns sampling and retention | Reconcile a Linux-neutral upstream package after MacMon's current-core validation |
| Resource collector | CPU/logical CPU, memory, two distinct selected block devices, one selected interface, processes and process disk I/O, mounted filesystem capacity, disk latency, link speed and optional hwmon/AMDGPU readings | Physical hardware acceptance and additional drivers |
| Desktop | Live gauges/readouts, disk and interface selectors, process search/sort, exact-path grouping, persistent pins and selected details, searchable Connections, systemd Services and XDG Startup, full retained History chart with resource modes and a moment marker, a compact dashboard and historical gauges, session/today/last-seven-days Usage period-aware Usage CSV and saved theme, device, chart and layout settings | Broader accessibility and localization |
| Linux activity | Process lifetime-aware observations, owned TCP/UDP endpoints with partial-coverage reporting, system and user systemd service inventory, pending jobs, start/stop/restart requests and XDG desktop autostart inventory | Other startup mechanisms and per-app traffic capability review |
| Investigation | Ten-minute bounded in-memory observations, portable saved incident open/save with selected-moment process inspection, 35-day persisted Usage totals, same-boot live-history checkpoints, seven-day resource trends, opt-in ICMP probes and automatic captures | More rule scopes and native edge-case checks |
| Other hosts | None | Standalone CLI and MCP hosts using the shared headless libraries |
| Distribution | Source build only | Self-contained Linux packages, desktop integration, update path and release validation |

The collector has deterministic procfs fixtures for baseline/rates, PID reuse, counter rollback, missing selected devices, two-disk selection and IPv4/IPv6 connection rows. Process presentation tests cover lifetime-aware individual pins and exact-path group pins. The Usage store test covers saved days, observed coverage and changed-boot lifetime reset; the incident test covers a saved Linux process lifetime and selected-moment round trip. XDG startup fixtures cover user override, desktop filtering, `TryExec` and unreadable entries; systemd 249 JSON fixtures cover live and installed unit parsing, templates, failure states and partial responses. Native Ubuntu/WSL checks cover procfs sampling, exact process-lifetime socket attribution and partial coverage. A Linux desktop build and WSLg visual checks covered live Processes, grouped selection/details/pinning, Connections, Services with an installed-only template, Startup and its refresh, device selection, the recent timeline and selected History, and Usage. Broader distribution, hardware, sleep/wake, permission and long-run acceptance remain outstanding.


Native Ubuntu X11 validation on December 7, 2026 used SDK 10.0.402 and the locked packages. At baseline 79f1573 the build had zero warnings and all 20 tests passed. The desktop saved 39 observations, reopened the file using the native picker at the saved moment, then displayed a different selected moment and its historical process details. The checkpoint build passed 21 tests, and a native close and reopen showed both recovered readings and new readings, with a gap at restart.

Live history checkpoints atomically save about every 30 seconds and at normal window close. Startup reloads observations from the current Linux boot within the preceding ten minutes. Recovered samples appear in History and resource/process CSV and do not feed the session Usage ledger. Socket endpoints and process-change events are unavailable for recovered moments. After a periodic checkpoint, a forced exit and relaunch recovered old observations and showed a downtime gap before the new samples. Actual reboot and suspend/recovery still need native acceptance checks.

The pinned DLL exports `MonitorSession.Record`, `LiveSampleRecorded`, `IncidentRecording`, `ResourceTrendArchive`, `CaptureRules`, and the network probe models. Its package metadata declares [WinMon commit a731024](https://github.com/galenblakeman/WinMon/commit/a7310243843cfda59e19a331a1ce2619021f103c). The package hash matches the recorded MacMon pin. Live checkpoint recovery uses the portable incident codec and records compacted observations through `MonitorSession.Record`.


Trends shows one-minute observations for the last hour, 24 hours or seven days. It stores interval-weighted averages, minimums, maximums and observed coverage for CPU, memory, both disks and the selected interface. The plot breaks across missing minutes or device changes. The archive saves each minute and at normal close. The opt-in ICMP probe reports replies, timeouts and unavailable attempts without blocking collection. In native X11, probing `127.0.0.1` yielded two replies at 0 ms, and the saved minute was visible after closing and reopening the app. Seven-day aging, hostname resolution failures, remote ICMP filtering and suspend remain unverified on native hardware.


History can enable one automatic capture rule for CPU, memory, either selected disk or the selected interface. It uses MonCore’s consecutive-sample requirement, hysteresis and five-minute cooldown, saves the peak moment and trigger in a portable incident, and retains up to 20 automatic files in the user state directory. Rules start disabled each launch. In native X11, a one-sample CPU rule at 1% saved an incident with a 17.31% peak, and Open latest showed the saved trigger. Long holds, device changes and cooldown behavior still need native acceptance checks.


In native X11, Services listed 270 system service units and 110 current-user units. A disposable current-user service showed its pending start in Jobs and its activating state in Services. Stop showed an accepted request, and systemd then reported the unit inactive and its queue empty. Start and Restart through the desktop, authorization failures and non-systemd host behavior remain unverified natively.


The native dashboard displayed eight logical CPU readings, `eth0` at 10,000 Mbps, and `sda` with 17.6 GiB available of 38.6 GiB and a measured 0.57 ms read/write interval average during activity. Compact view hid the tabs and device controls and resized the window. In History, switching to Network rendered both directions, and selecting a retained observation froze the dashboard readings at that observation while the live status clock continued. Capacity for mapped devices, filesystem edge cases, and physical disk/link accuracy still need native hardware checks.


Native X11 verification pinned the grouped `/usr/bin/gnome-shell` entry and confirmed it remained at the top of Processes after restart. The last-seven-days usage export produced 312 rows, included the selected calendar bounds and marked coverage incomplete for the partial week. Same-boot individual pin restoration, theme variants, assistive technology, and separate Session and Today picker runs remain unverified on the native desktop.


The package’s NuGet content digest also matches the historical [MacMon lockfile at 1317d0f](https://github.com/galenblakeman/MacMon/blob/1317d0f/src/MacMon/packages.lock.json). MacMon HEAD now uses a different package version. LnxMon remains on its independently verified pin.

Hardware support is limited to Intel `coretemp` package temperature, AMD `k10temp` Tdie, and the first AMDGPU DRM device’s readable busy, VRAM and edge-temperature data. Fixtures exercise readable sensors, invalid values and a runtime-suspended adapter. The Ubuntu VM exposed neither a supported CPU sensor nor an AMDGPU adapter. Native X11 showed unavailable readings for both while resource sampling continued. Physical sensor accuracy, other drivers, CPU/disk fan and temperature coverage, and multi-GPU selection remain open. [Intel coretemp](https://docs.kernel.org/hwmon/coretemp.html) · [AMD k10temp](https://docs.kernel.org/hwmon/k10temp.html) · [AMDGPU monitoring](https://docs.kernel.org/gpu/amdgpu/driver-misc.html)

Owned socket endpoints establish process ownership for the observed endpoints. Process-relative procfs network counters are namespace-wide, so LnxMon cannot use them as per-app byte counts. Per-app traffic attribution still requires an independently validated Linux accounting source. [Linux proc_pid_net(5)](https://man7.org/linux/man-pages/man5/proc_pid_net.5.html)


Trends exports the selected metric and range as minute CSV. Resource exports include coverage and discontinuities, and ICMP exports include per-target replies, timeouts, unavailable attempts and average and peak round-trip time. A native X11 export of the reloaded loopback minute produced the expected row for `127.0.0.1` with two replies and 0 ms average and peak. The resource writer’s locale-independent formatting and spreadsheet escaping are covered by a regression test.
