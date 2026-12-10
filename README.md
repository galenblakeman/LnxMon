# LnxMon

LnxMon is a Linux desktop resource monitor built with .NET 10, Avalonia 12.1.4 and the portable MonCore library. It monitors CPU, memory, two selected block devices, one network interface, accessible processes and process-owned network endpoints. The desktop includes process grouping and persistent pins, systemd service control and jobs, startup inventory, and Usage for the session, today and the last seven days.

The activity tabs share a dropdown and search field, with filters and counts below. Right-click a row or select it to use its action bar. Jobs shows resource readings for verified systemd main processes. Connections can group observed endpoints by process or executable and drill down to endpoints. Per-process network byte counters are currently unavailable on Linux.

History supports selected-moment inspection, portable incidents, automatic captures and same-boot restart recovery. The Trends tab in History retains seven days of minute summaries, including opt-in ICMP probes. The desktop can export retained resources, processes, connections, Usage and trend minutes as CSV. See [parity status](docs/PARITY.md) for verification and remaining work. User-facing performance and stress tools are outside LnxMon’s scope.

## Build and run

Install the .NET 10 SDK selected by `global.json`. On Linux, run:

```sh
dotnet restore LnxMon.slnx --locked-mode -m:1
dotnet build LnxMon.slnx --no-restore -m:1
dotnet test tests/MonCore.Linux.Tests/MonCore.Linux.Tests.csproj --no-restore
dotnet run --project src/LnxMon --no-restore
```

The desktop needs a Linux X11 or Wayland session. The collector requires mounted `/proc` and `/sys` filesystems. A Windows build is useful for compilation, but the desktop deliberately does not start Linux sampling there. Network access may be needed for the initial Avalonia and test-package restore. The pinned MonCore package is in `dependencies/packages`.

## Downloads and updates

Download a self-contained build from [GitHub Releases](https://github.com/galenblakeman/LnxMon/releases)
when a stable release is available. Choose Linux x64 (amd64) or ARM64 (aarch64).
The portable archive runs by extracting it and opening `./LnxMon`. On Debian and
Ubuntu, install the corresponding `.deb` with `sudo apt install ./<downloaded-file>.deb`.
The package installs a desktop launcher and the `lnxmon` command. Both formats
require a Linux desktop session and the system libraries used by .NET and Avalonia.

Portable and source builds can check the stable GitHub feed in Preferences → Updates,
with an optional daily check at launch. A newer version opens its release page
for download. The Debian package points to APT. GitHub provides the downloadable
Debian packages, and there is currently no LnxMon APT repository. To upgrade the
Debian package, download the newer file and install it with APT.

## Cut a release

1. Set the stable version in `Directory.Build.props` and run the **Linux release**
   workflow on the branch to rehearse the build. It runs tests and builds, checksums
   and smoke-tests both package formats on native Linux x64 and ARM64 runners.
2. Once the release commit is on GitHub, push its matching tag, such as `v5.0.0`.
   The same workflow creates a GitHub draft after both builds pass. A mismatch
   between the tag and the project version fails validation.
3. Review the draft notes and the six assets, then publish the draft on GitHub.
   The public Updates feed picks up the published stable release.

Run `bash packaging/build-release.sh linux-x64` or substitute `linux-arm64` to
build locally. Assets go under `artifacts/releases/<runtime>`. Use a matching
Linux desktop or Xvfb to smoke-test the packages. The release dependency locks
under `src` cover both Linux runtimes.

Forks can set `-p:LnxMonUpdateRepository=OWNER/REPO` when building. Other
package maintainers can set `-p:LnxMonPackageManager=<tool>` to route update
instructions to their manager. Flatpak and Snap are detected at runtime.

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
- Processes can rank GPU activity for the monitored AMDGPU device when its DRM engine counters are readable. A fully busy engine contributes 100%, and parallel engines can contribute more. Usage reports observed GPU engine-seconds and each executable's share of the time attributed to all apps in the selected period. Newly observed clients need a baseline. Unreadable clients, clients found under multiple processes, and work entirely between samples can leave gaps.
- Rates require two observations from the same process or device. A missing source, counter rollback or interval longer than ten seconds breaks the rate. A dash means unavailable rather than zero.

Startup precedence and filters follow the [Desktop Application Autostart Specification](https://specifications.freedesktop.org/autostart/latest/); directory defaults follow the [XDG Base Directory Specification](https://specifications.freedesktop.org/basedir/). The Services inventory uses the [systemd 249 `systemctl list-units` and `list-unit-files` interfaces](https://www.freedesktop.org/software/systemd/man/249/systemctl.html), which is the version checked in the Ubuntu/WSL environment.

The dashboard chart supports Overlay, Small multiples, Heatmap, Logical processors, Temperatures, and resource focus views. Use the chart cog to choose which resources to plot. Pause holds the displayed chart while monitoring continues. The 2m, 10m, 30m, and 60m chips set the display window. Longer views fill as the chart collects samples during the session.

The desktop currently samples once per second. MonCore bounds retained history to ten minutes by default. History inspection does not stop live collection. The separate History window, available through View → History, can save a portable `.lnxincident` file containing its retained observations and reopen it later for process and resource inspection. Linux connection endpoints are not stored in this incident format. While an incident is open, resource and process CSV exports use its saved observations; Usage and Connections CSV require the live session. Live-session and incident CSV files are written through MonCore’s atomic writer. Usage CSV follows the selected Session, Today or Last 7 days view.

Daily Usage stores observed intervals for up to 35 local calendar days in `$XDG_STATE_HOME/lnxmon/usage.json`, or `~/.local/state/lnxmon/usage.json` when `XDG_STATE_HOME` is unset. It saves each minute and when the window closes. Today and Last 7 days exclude time when LnxMon was not monitoring; Session starts at launch. A changed Linux boot ID clears remembered process lifetimes while preserving saved totals.

Open **File → Preferences** to preview a theme, chart palette, and gauge style before saving. The **Custom palettes** tab lets you create, edit, duplicate, and remove named palettes, and import or export MacMon/WinMon palette JSON. Each custom palette stores CPU, memory, Disk 1, network, GPU, Disk 2, and temperature colors. Under **Devices**, choose the primary and optional second disk and network interface. **Hardware sensors** shows the available live temperature, GPU memory, and logical CPU readings. **General** sets the startup view and always-on-top behavior, and **History** sets the live and retained chart views. The **Automatic captures** page supports separate rules for CPU, memory, both disks, and network, and links to the latest saved capture in History.

**Help → Guide** explains the dashboard and opens the relevant controls. **Help → Keyboard shortcuts** lists the shortcuts available in LnxMon.

**Tools → Hardware Info** shows a refreshable, copyable snapshot of the system, processor, memory, graphics, monitored disks, and network interface.

Device selection, process grouping and sort, appearance, automatic capture rules, compact mode, chart mode and pins save in `$XDG_STATE_HOME/lnxmon/preferences/settings.json` (defaulting to `~/.local/state`).

Hardware readings are optional. CPU temperature uses Intel `coretemp` package readings and AMD `k10temp` Tdie readings. GPU utilization, VRAM and edge temperature use the first AMDGPU DRM adapter with the corresponding readable interfaces. Runtime-suspended devices show unavailable readings. [Linux coretemp](https://docs.kernel.org/hwmon/coretemp.html) · [Linux k10temp](https://docs.kernel.org/hwmon/k10temp.html) · [Linux AMDGPU](https://docs.kernel.org/gpu/amdgpu/driver-misc.html)

## Dependency provenance

`MonCore 6.0.2-macos.1` was copied from the sibling MacMon pinned local feed. Its package SHA-256 is `DC5F7A8BDA37D0E11172ED96CA99ADF29172AEE8FFAC5DF1411A0BA2CB116437`. MacMon's new-core handoff was still awaiting complete native validation when this pin was made. Replace this package only with a separately versioned, validated shared build; do not reuse its identity for different bytes.
