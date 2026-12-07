# LnxMon parity status

Target references: local WinMon 6.0.2 and MacMon 6.0.0 on December 6, 2026. Parity means supported Linux equivalents with explicit availability and native meanings. WinMon's user-facing performance and stress tools are excluded. Internal performance checks remain part of verification.

| Area | Current status | Next work |
| --- | --- | --- |
| Portable core | MonCore 6.0.2-macos.1 pinned locally with package locks; MonitorSession owns sampling and retention | Reconcile a Linux-neutral upstream package after MacMon's current-core validation |
| Resource collector | CPU/logical CPU, memory, two distinct selected block devices, one selected interface, processes and process disk I/O | Filesystem capacity, link speed, native sensor and GPU capability review |
| Desktop | Live gauges/readouts, disk and interface selectors, process search/sort, exact-path grouping, session pins and selected details, searchable Connections, systemd Services and XDG Startup, three-series recent History timeline and moment selection, session Usage and CSV export | Full chart modes, compact view, persistent pins, settings, accessibility and localization |
| Linux activity | Process lifetime-aware observations, owned TCP/UDP endpoints with partial-coverage reporting, read-only loaded and installed systemd service-unit inventory and XDG desktop autostart inventory | Service jobs and controls, user-manager services, other startup mechanisms and per-app traffic capability review |
| Investigation | Ten-minute bounded in-memory observations and selected-moment process inspection | Saved incidents, restart recovery, daily/weekly Usage, longer trends, automatic captures and latency probes |
| Other hosts | None | Standalone CLI and MCP hosts using the shared headless libraries |
| Distribution | Source build only | Self-contained Linux packages, desktop integration, update path and release validation |

The collector has deterministic procfs fixtures for baseline/rates, PID reuse, counter rollback, missing selected devices, two-disk selection and IPv4/IPv6 connection rows. Process presentation tests cover lifetime-aware individual pins and exact-path group pins. XDG startup fixtures cover user override, desktop filtering, `TryExec` and unreadable entries; systemd 249 JSON fixtures cover live and installed unit parsing, templates, failure states and partial responses. Native Ubuntu/WSL checks cover procfs sampling, exact process-lifetime socket attribution and partial coverage. A Linux desktop build and WSLg visual checks covered live Processes, grouped selection/details/pinning, Connections, Services with an installed-only template, Startup and its refresh, device selection, the recent timeline and selected History, and Usage. Broader distribution, hardware, sleep/wake, permission and long-run acceptance remain outstanding.
