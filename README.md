# LnxMon

LnxMon is the planned Linux companion to WinMon and MacMon. This repository currently contains a minimal .NET 10 and Avalonia 12.1 desktop shell. It does not collect or display system measurements yet.

## Build

Install the .NET 10 SDK selected by `global.json`, then run:

```sh
dotnet restore LnxMon.slnx
dotnet build LnxMon.slnx --no-restore
```

Run `dotnet run --project src/LnxMon` on a Linux desktop with an X11 or Wayland session. Avalonia uses X11 or XWayland by default.

## Next steps

- Add a Linux sampling adapter that implements MonCore's `IFrameSource`.
- Reference a versioned MonCore package after the MacMon portability patch is reconciled upstream.
- Define Linux-specific measurement and availability semantics before adding dashboard fields.
- Validate on real Linux systems, then add focused tests, packaging, and distribution support.

The initial project intentionally has no MonCore package pin or copied monitoring code.
