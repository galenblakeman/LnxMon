# LnxMon

LnxMon is a Linux desktop resource monitor built with .NET 10, Avalonia 12.1.4 and the portable MonCore library. It monitors CPU, memory, two selected block devices, one network interface, accessible processes and process-owned network endpoints. The desktop includes process grouping and persistent pins, systemd service control and jobs, startup inventory, and Usage for the session, today and the last seven days.

History supports selected-moment inspection, portable incidents, automatic captures and same-boot restart recovery. Trends retains seven days of minute summaries, including opt-in ICMP probes. The desktop can export retained resources, processes, connections, Usage and trend minutes as CSV. See [parity status](docs/PARITY.md) for verification and remaining work. User-facing performance and stress tools are outside LnxMon’s scope.

## Build and run

Install the .NET 10 SDK selected by `global.json`. On Linux, run:

```sh
dotnet restore LnxMon.slnx --locked-mode -m:1
dotnet build LnxMon.slnx --no-restore -m:1
dotnet test tests/MonCore.Linux.Tests/MonCore.Linux.Tests.csproj --no-restore
dotnet run --project src/LnxMon --no-restore
```

The desktop needs a Linux X11 or Wayland session. The collector requires mounted `/proc` and `/sys` filesystems. A Windows build is useful for compilation, but the desktop deliberately does not start Linux sampling there. Network access may be needed for the initial Avalonia and test-package restore. The pinned MonCore package is in `dependencies/packages`.

## Current measurement semantics

- System and logical CPU use adjacent `/proc/stat` counter observations. Process CPU is its share of the whole machine, not a percentage of one core. The first interval and reset/gap intervals are unavailable.
- Memory uses `MemTotal` and `MemAvailable` from `/proc/meminfo`; used memory is their difference. This is a host reading, not a container memory-limit reading.
- Disk rates and activity use `/proc/diskstats`. Automatic selection takes the first two distinct non-loop block devices present in `/sys/block`; the desktop can select either disk by ID and refresh its device list. A changed device needs a fresh interval before rates appear. Disk latency is mean elapsed time per completed read or write in the interval. Queue depth uses weighted I/O time. The dashboard shows available and total space for one directly matched mounted filesystem per selected disk, preferring the shortest mount path. It does not combine partitions or infer mapped and stacked filesystems. Linux diskstats sector counters are interpreted in 512-byte units.
- Network rates use `/proc/net/dev`, choosing the first non-loop interface unless an exact interface ID is selected. The desktop can refresh the interface list. These are interface totals. When the driver publishes a positive sysfs link speed, the dashboard displays it in Mbps.
- Connections use `/proc/net/{tcp,udp,tcp6,udp6}` and match socket inodes to readable `/proc/<pid>/fd` links. Only endpoints with a verified process owner are listed. The view reports unmatched sockets, unreadable processes and scan limits as partial coverage; it does not measure per-app traffic.
- Startup shows the effective XDG desktop autostart entries for the current user and desktop session. The user's `.desktop` file takes priority over a system file with the same name. Hidden entries, desktop filters and missing `TryExec` programs are shown as disabled. Startup also lists read-only systemd enablement for installed system and current-user services, sockets, timers, paths and targets. Enablement describes the unit file’s configuration. Actual activation depends on the manager, target, dependencies or triggers.
- Services merges the selected systemd manager's loaded service units with installed service unit files, including inactive units and templates. Runtime state and enablement state are shown separately; an installed unit without a runtime entry is marked `not loaded`. Choose the system manager or current user manager. Jobs shows the manager’s pending queue at refresh. Start, Stop and Restart submit requests for the selected unit using the current account’s systemd permissions. An accepted request indicates submission, and the refreshed job and service states show subsequent progress.
- Accessible processes use `/proc/<pid>/stat`, `/proc/<pid>/io` and the `exe` link. Resident bytes are physical resident pages. A process's start time distinguishes PID reuse; denied I/O or path readings remain unavailable. A process that exits during enumeration is counted as unavailable.
- Process groups use exact executable paths. Processes without a readable path remain separate by lifetime. Individual pins follow one process lifetime; group pins follow the executable path. Executable-path pins persist across launches. Individual pins survive an app restart on the same Linux boot. Selected or pinned processes are retained in history when possible.
- Rates require two observations from the same process or device. A missing source, counter rollback or interval longer than ten seconds breaks the rate. A dash means unavailable rather than zero.

Startup precedence and filters follow the [Desktop Application Autostart Specification](https://specifications.freedesktop.org/autostart/latest/); directory defaults follow the [XDG Base Directory Specification](https://specifications.freedesktop.org/basedir/). The Services inventory uses the [systemd 249 `systemctl list-units` and `list-unit-files` interfaces](https://www.freedesktop.org/software/systemd/man/249/systemctl.html), which is the version checked in the Ubuntu/WSL environment.

The desktop currently samples once per second. MonCore bounds retained history to ten minutes by default. History inspection does not stop live collection. The History tab can save a portable `.lnxincident` file containing its retained observations and reopen it later for process and resource inspection. Linux connection endpoints are not stored in this incident format. While an incident is open, resource and process CSV exports use its saved observations; Usage and Connections CSV require the live session. Live-session and incident CSV files are written through MonCore’s atomic writer. Usage CSV follows the selected Session, Today or Last 7 days view.

Daily Usage stores observed intervals for up to 35 local calendar days in `$XDG_STATE_HOME/lnxmon/usage.json`, or `~/.local/state/lnxmon/usage.json` when `XDG_STATE_HOME` is unset. It saves each minute and when the window closes. Today and Last 7 days exclude time when LnxMon was not monitoring; Session starts at launch. A changed Linux boot ID clears remembered process lifetimes while preserving saved totals.

Device selection, process grouping and sort, theme, compact mode, chart mode and pins save in `$XDG_STATE_HOME/lnxmon/preferences/settings.json` (defaulting to `~/.local/state`).

Hardware readings are optional. CPU temperature uses Intel `coretemp` package readings and AMD `k10temp` Tdie readings. GPU utilization, VRAM and edge temperature use the first AMDGPU DRM adapter with the corresponding readable interfaces. Runtime-suspended devices show unavailable readings. [Linux coretemp](https://docs.kernel.org/hwmon/coretemp.html) · [Linux k10temp](https://docs.kernel.org/hwmon/k10temp.html) · [Linux AMDGPU](https://docs.kernel.org/gpu/amdgpu/driver-misc.html)

## Dependency provenance

`MonCore 6.0.2-macos.1` was copied from the sibling MacMon pinned local feed. Its package SHA-256 is `DC5F7A8BDA37D0E11172ED96CA99ADF29172AEE8FFAC5DF1411A0BA2CB116437`. MacMon's new-core handoff was still awaiting complete native validation when this pin was made. Replace this package only with a separately versioned, validated shared build; do not reuse its identity for different bytes.
