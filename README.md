# Q-Portal Director

Live show control for Windows: run an official presentation on a big screen from a second monitor, the way a small TV gallery would.

Current version: **0.8.1 Beta** · © DeathWalkeR

> The user interface is in Italian.

## What it does

- **Rundown** of items: videos, images, image sequences, photo galleries, title cards, web pages (remote-controlled from the director window), live inputs (webcam / capture card).
- **Program and Preview monitors**, professional transitions, automatic or item-by-item playout, timeline, background music with ducking, per-item cues and director notes.
- **Output on a second screen**, any shape (16:9, portrait, 32:9). Test pattern and draggable guides to calibrate the *visible area* of screens that crop the picture; per-item framing (fit / fill / free) that never distorts, with blurred, glow or fixed-image fill.
- **Recording** of what goes on air and **Q-Portal Receiver**: a network monitor that shows the output on another PC in the same LAN, instead of a long HDMI cable.
- Menu bar, customizable keyboard shortcuts, project files (`.qpd`), built-in diagnostics ("can this PC handle the show?") and update check.

## Requirements

- Windows 10 or 11, 64-bit
- .NET Framework 4.8 and Microsoft Edge WebView2 Runtime (both already present on up-to-date Windows 10/11)
- Recording and the network monitor need `ffmpeg.exe` next to the program (included in the full installer)

## Download

Get the files from the [Releases](https://github.com/deathwalker80/qportal-director/releases) page:

| File | What it is |
|---|---|
| `QPortalDirector_Setup_x.y.z_Beta_leggera.exe` | Light installer (about 2 MB), without ffmpeg. Also used by the in-app updater. |
| `QPortalDirector_Setup_x.y.z_Beta_completa.zip` | Full installer with ffmpeg (about 69 MB). |
| `QPortalDirector_x.y.z_Beta_portatile_senza_ffmpeg.zip` | Portable version: unzip and run, nothing is installed. |

The installer does not need administrator rights: it installs for the current user, adds Start menu and desktop shortcuts and an entry in *Installed apps*.

Silent install: `QPortalDirector_Setup_x.y.z_Beta_leggera.exe /S [/D=folder] [/NODESKTOP] [/NOFFMPEG] [/PULITO]`

`QPortalReceiver.exe` is the same program started in receiver mode.

## Updates

The program checks this repository's releases at startup and on request (*Uscita* tab, *Aggiornamenti*). It never updates by itself and never while on air. Without Internet access nothing happens.

## Build from source

```
cd src
dotnet build -c Release
```

- `src/` – the Windows host (WinForms + WebView2, .NET Framework 4.8)
- `web/index.html` – the director / output page, embedded in the exe
- `setup/` – the installer and uninstaller (one source, built twice: see `Setup.csproj`)

## Third-party software

- [Microsoft Edge WebView2](https://developer.microsoft.com/microsoft-edge/webview2/)
- [NAudio](https://github.com/naudio/NAudio) (MIT)
- [Font Awesome Free](https://fontawesome.com) icons (CC BY 4.0)
- [FFmpeg](https://ffmpeg.org) – the full installer ships an unmodified GPL build from [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds); its license is in `THIRD-PARTY-FFMPEG-LICENSE.txt`, its source code is available from ffmpeg.org. FFmpeg runs as a separate program.

## Status

Beta. Tested by the author in real events; the installer, the network monitor and recording are recent and less tested.
