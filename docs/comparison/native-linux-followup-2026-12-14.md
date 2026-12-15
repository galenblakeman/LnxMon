# Native Linux parity follow-up · December 14, 2026

The [December 12 report](native-linux-followup-2026-12-12.md) left audit connectivity and short chart labels open. This run used local main, initially `6ce59548c1c4bb1791d8c2f3385dd8b824ab42e1`, then `76514b201499b35532b310e0361e77879f74584b` after Performance Tests labels changed. Both were ahead of the local `origin/main` reference `ecdcdb6`. Validation used a Git archive with the dashboard, chart and harness changes in this follow-up, excluding unrelated working edits. The first Dark recording and minimum captures used the initial build. Final validation, the Dark splitter replay, Light and terminal checks used the second.

Product 6.1.2, Avalonia 12.1.4 and MonCore 6.0.2-macos.1 were unchanged. SDK 10.0.402 with latestPatch resolved to 10.0.405. Ubuntu 26.04.1 LTS x86-64 ran kernel 7.0.0-48-generic on X11 `:10.0`, 2328 × 1357. Desktop runs used temporary XDG state, config and data directories. Local GCC, Vulkan headers and glslang tools were added to the build environment.

## Validation

`gh release view --json tagName,isDraft,publishedAt,url` returned [v6.1.2](https://github.com/galenblakeman/LnxMon/releases/tag/v6.1.2), non-draft, published 2026-12-12 22:25:48 UTC. The local tag resolves to `944a946`. `gh run list --limit 4` showed the [successful tag run](https://github.com/galenblakeman/LnxMon/actions/runs/49033620302). That status alone does not establish vulnerability feed access.

**Audit closed for the configured feeds.** `dotnet msbuild src/LnxMon -getProperty:NuGetAudit,NuGetAuditMode` returned true and all. With an empty NuGet HTTP cache, normal verbosity recorded GET and OK for the nuget.org vulnerability index, base (2026-12-12 05:31:20 UTC) and update (2026-12-14 17:31:30 UTC). No NU1900 or dependency advisories appeared. The earlier NU1900 was a connectivity error. This check covers known advisories available through NuGet, with MonCore sourced from the repository.

Commands ran sequentially. The extra forced restore used a new cache, retained for the remaining commands.

```sh
dotnet restore tests/DesktopChecks --locked-mode
timeout 30s dotnet run --project tests/DesktopChecks --no-restore
export NUGET_HTTP_CACHE_PATH=$PWD/finalhttp
dotnet restore LnxMon.slnx --locked-mode -m:1 --force -v normal
dotnet restore LnxMon.slnx --locked-mode -m:1
dotnet build LnxMon.slnx --no-restore -m:1
dotnet test tests/MonCore.Linux.Tests/MonCore.Linux.Tests.csproj --no-restore
bash packaging/build-release.sh linux-x64
bash packaging/smoke-release.sh linux-x64 --current-display
bash packaging/smoke-headless.sh linux-x64
```

- The [desktop harness](../../tests/DesktopChecks/Program.cs) passed Dark and Light. Each theme covered dashboard only, History only, both (History owns), and neither (no dialog). Both buttons had content, matching automation names and tooltips before collapse, while collapsed and after re-expansion.
- Both locked solution restores passed. Build had zero warnings and errors. Linux core, CLI and MCP passed 380 tests, zero failed or skipped. These counts exclude desktop assertions.
- Six x64 assets built and passed checksums. Desktop entry validation, display-free Debian collector checkpointing and both X11 launches passed. Portable and Debian CLI/MCP checks passed, including traffic, collection, saved evidence and watches. Two long shell sessions ended with status 143, first during packaging and later during headless smoke. Packaging restarted from its build script and the entire headless script ran separately to completion.
- `dotnet src/LnxMon.Cli/bin/Debug/net10.0/lnxmon-cli.dll watch --no-settings --top 10` in Xfce Terminal at 128 × 28 showed [five tabs, secondary readings, separate RX/TX graphs and numbered sort columns](assets/native-linux-followup-2026-12-14/watch.png). The capture omits the host line. The packaged PTY checks also exercised resizing, color, ASCII, History, search, selection, settings and recording.

## Jobs and controls

`dotnet src/LnxMon/bin/Debug/net10.0/LnxMon.dll` ran on the active X11 desktop. XTest supplied input. Client captures omit nine pixels of transparent margin per side. The [fresh-profile baseline](assets/native-linux-followup-2026-12-14/before.png) showed stacked 0/50/100% labels, traces crossing the rate label and empty toggle buttons until first use.

Short plots now keep the endpoint ticks and move the Overview network maximum beside the traces when width permits. The plotted width also drives pointer selection. Initial dashboard setup populates both chevrons before any preferences are restored. The minimum stays 680 × 600 (698 × 618 X11 surface). Both themes showed two full rows, inventory source and counts, CPU, memory, I/O and trends. The five available gauges remained visible. No second disk was selected.

| State | Dark | Light |
| --- | --- | --- |
| Minimum, default split | [Jobs](assets/native-linux-followup-2026-12-14/dark-min.png) | [Jobs](assets/native-linux-followup-2026-12-14/light-min.png) |
| 940 × 820, adjusted | [More rows](assets/native-linux-followup-2026-12-14/dark-split.png) | [Taller chart](assets/native-linux-followup-2026-12-14/light-split.png) |
| Return to minimum after adjustment | [Jobs](assets/native-linux-followup-2026-12-14/dark-return.png) | [Jobs](assets/native-linux-followup-2026-12-14/light-return.png) |
| Chart collapsed | [Inventory](assets/native-linux-followup-2026-12-14/dark-chart.png) | [Inventory](assets/native-linux-followup-2026-12-14/light-chart.png) |
| Activity collapsed | [Plot](assets/native-linux-followup-2026-12-14/dark-activity.png) | [Plot](assets/native-linux-followup-2026-12-14/light-activity.png) |

At minimum the Jobs chart panel is constrained to 140 pixels. Dragging downward there left the plot constrained. From [normal size](assets/native-linux-followup-2026-12-14/dark-normal.png) the Dark drag moved up 67 pixels. The Light drag moved down 70 pixels. Returning to minimum preserved the compact scale.

## History and export

Clicked a chart moment, stepped right, saved with Ctrl+S, then reopened with Ctrl+O. With History still open, activated the dashboard and used Ctrl+E → Resources. Closing History first returns to live and produced a live CSV on the initial Dark attempt. The table uses the repeated saved-range export. Python decoded the gzip JSON and compared the row count and selected index against the CSV, including UTC timestamp, CPU and receive bytes/s at exported precision.

| Reopened incident | Observations and CSV rows | Index (zero-based) | UTC | CPU % | Receive B/s |
| --- | ---: | ---: | --- | ---: | ---: |
| [Dark](assets/native-linux-followup-2026-12-14/dark-reopened.png) | 44 | 23 | 2026-12-15T02:18:29.4692239Z | 5.078369905956113 | 6569.1832675668875 |
| [Light](assets/native-linux-followup-2026-12-14/light-reopened.png) | 19 | 10 | 2026-12-15T02:21:57.9751346Z | 12.280701754385966 | 5153.539889992416 |

Ctrl+P opened Preferences after export with History closed in both themes. The Dark check followed the live export. The [Light check](assets/native-linux-followup-2026-12-14/light-pref.png) followed the saved export. X11 WM_TRANSIENT_FOR matched the dashboard in each case.

## Limits

With WAYLAND_DISPLAY present, `env -u DISPLAY XDG_STATE_HOME=$PWD/wstate XDG_CONFIG_HOME=$PWD/wconfig XDG_DATA_HOME=$PWD/wdata timeout 6s dotnet src/LnxMon/bin/Debug/net10.0/LnxMon.dll` exited 134 at Avalonia X11 initialization with `XOpenDisplay failed`. Native Wayland remains unverified. This run did not cover WSLg, a screen reader, additional scales or locales, ARM64, physical sensor accuracy, hardware benchmarks, suspend or long-duration behavior.
