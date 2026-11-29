# Packaging Cadence Studio

Cadence Studio uses `dotnet publish` for application deployment and Inno Setup 6 for the Windows installer.

## User-data boundary

Installed program files live under `%LOCALAPPDATA%\Programs\Cadence Studio`.
Persistent data lives under `%LOCALAPPDATA%\CadenceStudio` and is never included in the installer directory. This prevents an update or uninstall from removing the library index, playlists, settings, cache, logs, diagnostics, tag backups, or session state.

## Quick release

```powershell
.\packaging\New-Release.ps1
```

Outputs:

- self-contained portable ZIP
- framework-dependent portable ZIP
- per-user installer
- SHA-256 checksum files
- release manifest inside each published application folder

## Portable-only release

```powershell
.\packaging\New-Release.ps1 -SkipInstaller
```

## Other architectures

```powershell
.\packaging\New-Release.ps1 -Runtime win-arm64
```

## Upgrade test

1. Install an older build.
2. Add a music root, create a playlist, select a theme, and close Cadence Studio.
3. Install the new setup over the existing installation.
4. Confirm the library root, playlist, theme, visualizer settings, queue/session, and caches remain.
5. Uninstall Cadence Studio.
6. Confirm `%LOCALAPPDATA%\CadenceStudio` remains.
7. Reinstall and confirm the preserved data is restored automatically.

## WebView2 Runtime

The optional embedded Amazon Music workspace uses
Microsoft.Web.WebView2 SDK version 1.0.4370.26.

The Microsoft Edge WebView2 Evergreen Runtime is a separate
system dependency. It is not supplied by the .NET self-contained
publish and is not bundled by the current packaging workflow.

If the Runtime is unavailable, Amazon Music presents a dedicated
fallback screen with an official Microsoft download link and
a Retry action.

Local music playback, library management, playlists and queue
functionality do not require the WebView2 Runtime.

Official download:
https://developer.microsoft.com/en-us/microsoft-edge/webview2/

Release validation must verify the published presence of:

- Microsoft.Web.WebView2.Core.dll
- Microsoft.Web.WebView2.Wpf.dll
- WebView2Loader.dll

Missing-Runtime behavior must be validated in an isolated Windows
test environment. Do not uninstall the Runtime from a production PC.

## Amazon Music browser recovery qualification

The embedded browser is optional and isolated from local playback.

A fatal browser-process failure displays persistent restart guidance,
disables unavailable Amazon controls, and restores local playback
ownership. Restart Cadence normally to reconnect using the existing
browser profile.

Before publishing a release:

- Verify the three WebView2 SDK/loader files in both portable variants
  and the installed application.
- Verify normal local playback without opening Amazon Music.
- Verify Amazon Music startup and playback with an available Runtime.
- Confirm the browser profile is excluded from all release artifacts.
- Verify upgrade and uninstall preserve the application user-data boundary.
- Record any unexecuted Runtime-free, renderer-specific, or live
  negative browser-event qualification cases explicitly.
- Keep stable automatic-update discovery unpublished.

Never uninstall the WebView2 Runtime from the production workstation
merely to test the missing-Runtime fallback.
