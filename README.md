<p align="center">
  <img src="windows/TorrServe.Windows/Assets/app-icon-48.png" width="96" height="96" alt="TorrServe NT">
</p>

<h1 align="center">TorrServe NT</h1>

<p align="center">
  <strong>A native Windows 11 client for TorrServer, based on the TorrServe-Silicon project.</strong><br>
  Your media library, torrent search, offline downloads, and playback launching in one app.
</p>

<p align="center">
  <a href="https://github.com/jiamanong/TorrServe-NT/releases">Releases</a>
  &nbsp;·&nbsp;
  <a href="https://github.com/jiamanong/TorrServe-NT/blob/main/CHANGELOG.md">Changelog</a>
  &nbsp;·&nbsp;
  <a href="https://github.com/jiamanong/TorrServe-NT/issues">Issues</a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows_11-x64-0078D4?style=flat-square" alt="Windows 11 x64">
  <img src="https://img.shields.io/badge/status-Beta_3-orange?style=flat-square" alt="Beta 3">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?style=flat-square" alt=".NET 10">
  <img src="https://img.shields.io/badge/WinUI_3-Windows_App_SDK_2.6.5-0078D4?style=flat-square" alt="WinUI 3">
</p>

<p align="center">
  <a href="https://github.com/jiamanong/TorrServe-NT/actions/workflows/release.yml">
    <img src="https://github.com/jiamanong/TorrServe-NT/actions/workflows/release.yml/badge.svg" alt="Release">
  </a>
</p>

---

TorrServe NT is an independent Windows 11 desktop client for [YouROK/TorrServer](https://github.com/YouROK/TorrServer), written in C# and WinUI 3. It follows the behavior and workflows of [TorrServe-Silicon](https://github.com/HolyMayhem/TorrServe-Silicon) on macOS.

Add a magnet link or a `.torrent` file, let the app identify the movie or series and load metadata, then play it through TorrServer or download it for offline viewing. Manage the TorrServer process, your library, search sources, metadata providers, and playback preferences without switching constantly to a terminal or the TorrServer Web UI.

## Project status: Beta 3

This is the third public beta of the Windows port, following the Beta 1 and Beta 2 releases.

- The core flows are implemented and were verified on Windows 11 x64: TorrServer lifecycle (start/stop/update), Library, Search, metadata, playback launching, offline downloads, and legacy history compatibility.
- Beta 3 improves compatibility with Jackett-compatible search APIs and external search source diagnostics, makes the Search button an accent Primary Action, and unifies Empty State typography across both Search columns. The Beta 2 built-in metadata keys, rounded library posters, and tray widget highlights remain included. See [CHANGELOG.md](CHANGELOG.md) for the full list.
- Some areas will keep changing before 1.0. Review [Known limitations](#known-limitations) before installing.
- The app is unsigned at this stage. Windows SmartScreen may warn on first launch; verify the downloaded file against the published SHA-256 checksum.
- The TorrServer binary is **not bundled** with the app. It is a separate GPL-3.0 project and must be downloaded or selected by the user. See [Requirements](#requirements) and [First launch and quick start](#first-launch-and-quick-start).

## Screenshots

<p align="center">
  <img src="docs/screenshots/library-offline-download.png" width="820" alt="TorrServe NT Library with a completed offline download">
</p>

<p align="center"><em>Library view with a selected torrent and completed offline download.</em></p>

<p align="center">
  <img src="docs/screenshots/library-sample-torrent.png" width="820" alt="TorrServe NT Library with a ready sample torrent">
</p>

<p align="center"><em>Library view with a ready torrent and the detail pane open.</em></p>

## Features

| | What you can do |
| --- | --- |
| **TorrServer lifecycle** | Start and stop a local TorrServer executable from the sidebar or tray, watch its status, and let the app stop a server it owns when you quit. An externally started TorrServer is detected but not owned by the app. |
| **TorrServer updates** | Check for and install newer TorrServer MatriX releases from `YouROK/TorrServer`; the working version is kept as a rollback. Optional automatic update checks. |
| **Visual media library** | Add magnet links and `.torrent` files, browse with list, posters, or cards, search/filter, inspect files, edit metadata, and remove torrents or cached data. |
| **Smart metadata** | Identify movies, series, and anime; load titles, descriptions, posters, genres, years, and ratings through TMDB, OMDb, Kinopoisk, and AniList. Built-in provider keys are used automatically, while personal API keys are stored locally with Windows DPAPI and take precedence. |
| **Torrent search** | Search public sources through the built-in TorrentSearch integration (Knaben, TorrentsCSV, Rutor, Nyaa, YTS) or connect an optional Jackett or Jackett-compatible server. Base URLs, full API endpoints, reverse-proxy paths, API keys, and anonymous access where supported are handled by the search source settings. Results can be added to the library. |
| **Offline downloads** | Download files for offline viewing from the Library, track progress, keep completed downloads and history under Offline, and watch them from the app. |
| **Your preferred player** | Choose Windows' system handler, a detected player such as MPC-BE, or any `.exe`. MPC-BE is the preferred Windows player when installed. |
| **Three interface languages** | Use the app in English, Russian, or Chinese (system language is followed by default). |
| **System tray** | Optional notification-area icon with status and quick actions. |
| **No telemetry** | The app does not include telemetry or analytics. |

mpv is not included in the current beta scope.

## Metadata providers and API keys

Metadata lookup uses TMDB, OMDb, Kinopoisk, and AniList:

- **Built-in keys:** the release includes built-in provider keys for **TMDB**, **OMDb**, and **Kinopoisk**. They are used automatically when you have not saved a personal key, so metadata works without any additional setup.
- **Personal keys have priority:** a personal key saved under **Settings → Metadata** overrides the built-in key. If a personal key is missing, empty, or cleared, the app falls back to the built-in key.
- **Own keys still work:** you can keep using your own TMDB, OMDb, or Kinopoisk keys; AniList works without a key. Personal keys are stored locally with Windows DPAPI encryption.
- **Not a guarantee:** built-in keys do not guarantee that a provider will be reachable. Metadata lookups still require network access and depend on the provider's availability in your region (see [Metadata service availability](#metadata-service-availability)).
- **Protection note:** built-in keys are included in the app binary in obfuscated form to prevent casual string discovery. Obfuscation is not cryptographic protection.

The app never writes built-in keys into `settings.json`; existing Beta 1 settings continue to work without migration.

## Requirements

- **OS:** Windows 11 x64, build 22000 or later (`net10.0-windows10.0.22000.0`). Verified on Windows 11 x64.
- **Architecture:** x64 only.
- **Runtime:** the release ZIP is framework-dependent and requires the **.NET 10 runtime** (`Microsoft.NETCore.App 10.0.x`).
- **Windows App Runtime:** **Windows App Runtime 2.6.5 (x64)** from the Windows App SDK, matching the `Microsoft.WindowsAppSDK` version used by the app.
- **TorrServer:** a Windows x64 TorrServer executable (a MatriX build from [YouROK/TorrServer Releases](https://github.com/YouROK/TorrServer/releases)). TorrServer is not bundled and is licensed separately under GPL-3.0.
- **Network:** an internet connection is needed for TorrServer downloads and updates, metadata lookups, built-in torrent search, and optional Jackett.

## Installation

There are three ways to install TorrServe NT:

| Option | Intended for | What you need |
| --- | --- | --- |
| **[1. Download the release ZIP](#option-1-download-the-release-zip)** | Most users — the simplest, friendliest route | Windows 11 x64, .NET 10 runtime, Windows App Runtime 2.6.5 |
| **[2. Install with Scoop](#option-2-install-with-scoop)** | Advanced users who already use Scoop | Scoop, plus the same runtimes |
| **[3. Build from source](#option-3-build-from-source)** | Experienced users and developers | .NET SDK 10.0.405, Git, network access to nuget.org |

The release ZIP and Scoop package are framework-dependent: install the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0) and [Windows App Runtime 2.6.5 (x64)](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads) first.

### Option 1: Download the release ZIP

This is the most user-friendly way: download the archive from the **Assets** section of the latest [GitHub Release](https://github.com/jiamanong/TorrServe-NT/releases), extract it, and run the app. No build tools or package manager are required.

1. Install the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0) if it is missing.
2. Install the [Windows App Runtime 2.6.5 (x64)](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads) if it is missing.
3. Open the latest [Release](https://github.com/jiamanong/TorrServe-NT/releases) page (for Beta 3: [`v1.0.0-beta.3`](https://github.com/jiamanong/TorrServe-NT/releases/tag/v1.0.0-beta.3)) and expand **Assets**.
4. Download `TorrServe-NT-1.0.0-beta.3-win-x64.zip` and `TorrServe-NT-1.0.0-beta.3-win-x64.zip.sha256` from Assets. The published `.sha256` asset contains the SHA-256 checksum for that ZIP.
5. Optional: verify the download before extracting:

   ```powershell
   $expected = (Get-Content .\TorrServe-NT-1.0.0-beta.3-win-x64.zip.sha256).Split(' ')[0]
   (Get-FileHash .\TorrServe-NT-1.0.0-beta.3-win-x64.zip -Algorithm SHA256).Hash -eq $expected
   ```

   This prints `True` when the ZIP matches the published checksum.
6. Extract the archive to any folder (the ZIP contains a `TorrServe-NT-<version>-win-x64` folder) and run `TorrServe.Windows.exe` from it.

### Option 2: Install with Scoop

This option is for advanced users who already manage Windows tools with [Scoop](https://scoop.sh/). Scoop downloads the release ZIP, verifies its SHA-256, creates the Start Menu shortcut, and updates the app with `scoop update`.

```powershell
scoop bucket add jiamanong https://github.com/jiamanong/scoop-bucket
scoop install torrserve-nt
```

The Scoop package installs the app files only. Install the .NET 10 runtime and Windows App Runtime 2.6.5 (x64) separately; they are not installed automatically by the manifest.

### Option 3: Build from source

This option is for experienced users and developers who want to compile the application locally. A minimal build looks like this:

```powershell
git clone https://github.com/jiamanong/TorrServe-NT.git
cd TorrServe-NT

dotnet restore windows/TorrServe.Windows.sln
dotnet build windows/TorrServe.Windows.sln --configuration Release --no-restore --verbosity minimal
```

Building requires Windows 11 x64, the .NET SDK 10.0.405 pinned in [`global.json`](global.json), Git, and network access to `nuget.org` for the first restore. Install Windows App Runtime 2.6.5 (x64) before running the built app or the tests. The built executable is written to `windows\TorrServe.Windows\bin\x64\Release\net10.0-windows10.0.22000.0\TorrServe.Windows.exe`. See [Build from source](#build-from-source) below for the complete guide: Debug and Release builds, running the tests, versioned builds, and packaging the release ZIP.

## Upgrade

- **ZIP:** stop the app, replace the extracted folder with the new release folder, and start the app again.
- **Scoop:** run `scoop update torrserve-nt`.
- **In-app application updates:** the app does not yet include in-app application self-update. Application updates come through GitHub Releases or Scoop. TorrServer binary updates are handled inside the app under Settings → Updates.

Settings, offline history, and downloads are stored in `%LOCALAPPDATA%` and stay in place during an upgrade. No automatic data migration is performed.

## Uninstall

- **ZIP:** close the app and delete the extracted folder.
- **Scoop:** run `scoop uninstall torrserve-nt`.

Neither method deletes your TorrServe data or downloads. They remain in:

- `%LOCALAPPDATA%\TorrServe\`
- `%LOCALAPPDATA%\TorrServe Silicon\TorrServer\`

Delete those folders manually only if you want to remove settings, the TorrServer database, offline history, and downloaded files. The app and its Scoop manifest do not include destructive uninstall scripts.

## First launch and quick start

1. Start `TorrServe.Windows.exe`. The app opens on the Library page. If no TorrServer executable is selected yet, the sidebar shows that a binary is needed.
2. Open **Settings → Server**.
3. Under **TorrServer executable**, select a Windows x64 TorrServer `.exe` (a MatriX build). You can download one from [YouROK/TorrServer Releases](https://github.com/YouROK/TorrServer/releases). The app rejects files that are not MatriX builds.
4. Optional: under **Settings → Updates**, check for a newer TorrServer release and install it. The app keeps the working version for rollback.
5. Click the **Start TorrServer** button in the sidebar (or use the tray). When TorrServer reports `Running`, click **Refresh library** or add a torrent.
6. To add content, use **+** in the Library toolbar:
   - paste a magnet link, or
   - choose a `.torrent` file, or
   - drag and drop `.torrent` files onto the Library.
7. Optional configuration:
   - **Settings → Playback:** choose System default, a detected player (MPC-BE is preferred when present), or another `.exe`.
   - **Settings → Metadata:** enter API keys for TMDB, OMDb, or Kinopoisk; AniList works without a key. A personal key overrides the built-in key, and clearing it falls back to the built-in key.
   - **Settings → Interface & Search:** toggle sidebar sections and built-in search providers, or configure Jackett.
   - **Settings → Downloads:** change the downloads folder and view completed downloads.

The default TorrServer endpoint is `http://127.0.0.1:8090/`. You can change it under Settings → Server; saving the endpoint requires an app restart to apply. The app and the TorrServer Web UI can run side by side.

## TorrServer lifecycle

- The app starts the configured TorrServer executable with its working directory set to `%LOCALAPPDATA%\TorrServe Silicon\TorrServer`.
- TorrServer listens on its default local port (`8090`). The app verifies availability through the `/echo` endpoint and shows Running/Stopped states.
- **Stop TorrServer** terminates the server process owned by the app. Because TorrServer on Windows has no catchable shutdown signal in the supported MatriX builds, the app waits briefly for a passive exit and then terminates the process tree.
- Closing the main window normally or quitting from the tray stops an app-owned TorrServer and releases port 8090.
- If a TorrServer instance is already running externally (for example started by you or another tool), the app detects it and marks it as external; it does not take ownership and does not stop it on exit.
- TorrServer updates download the Windows amd64 asset from the official `YouROK/TorrServer` GitHub releases. A working version is kept as a rollback if a new version fails to start.

## Library and Offline downloads

- **Library:** manages torrents already added to TorrServer. Adding a magnet link or `.torrent` uploads it to TorrServer and refreshes the list. The detail pane shows title, size, seeds/peers, status, metadata, and files. Use the context menu and toolbar to play, copy the stream URL, open the source, refresh metadata, download for offline viewing, or remove a torrent.
- **Playback:** clicking **Watch** opens the TorrServer stream URL in the configured player. If no player is configured, the app reports that no player is available and asks you to choose one in Settings → Playback.
- **Offline downloads:** use **Download for offline viewing** on a torrent or file. Progress and completed items are tracked in the queue and history under `%LOCALAPPDATA%\TorrServe Silicon\TorrServer\Library\`. Completed downloads appear on the Offline page and can be watched or revealed in Explorer. Changing the downloads folder in Settings → Downloads affects new downloads only; existing files stay where they were saved.
- **Legacy compatibility:** existing data paths from earlier builds are kept:
  - `%LOCALAPPDATA%\TorrServe Silicon\TorrServer`
  - `%LOCALAPPDATA%\TorrServe\settings.json`

  No automatic migration is performed. Offline history has legacy compatibility limits: a legacy record without `expectedLength` is accepted only when its file is non-empty; missing files, zero-byte files, explicit `expectedLength: 0`, and known-length mismatches are treated as unavailable/stale; when a positive expected length is known, the file size must match exactly. Stale records can be removed with Purge; removed payloads go to the Recycle Bin.

## Network access and LAN security

TorrServe is a local media server, and the Windows app preserves TorrServer's original LAN behavior. By default TorrServer listens on port `8090` on all network interfaces, so other devices on your local network may be able to reach its API and stream URLs if Windows Firewall allows the connection.

- TorrServe NT does not add authentication in front of TorrServer.
- Do not expose port `8090` to untrusted networks or the public internet.
- If you need LAN access, restrict it with Windows Firewall rules and review TorrServer's own bind-address and HTTP authentication settings.
- LAN behavior is intentionally kept compatible with the original project.

## Settings and paths

| Item | Default path |
| --- | --- |
| Application settings (language, endpoint, player, metadata/Jackett credentials) | `%LOCALAPPDATA%\TorrServe\settings.json` |
| TorrServer data directory (database, settings, versions) | `%LOCALAPPDATA%\TorrServe Silicon\TorrServer` |
| Offline history and queue | `%LOCALAPPDATA%\TorrServe Silicon\TorrServer\Library\offline-history.json`, `offline-queue.json` |
| Default offline downloads | `%LOCALAPPDATA%\TorrServe Silicon\TorrServer\Library\Downloads` |
| Downloaded TorrServer versions | `%LOCALAPPDATA%\TorrServe Silicon\TorrServer\Versions` |
| Application files (ZIP) | Folder where you extracted the release |
| Application files (Scoop) | `%USERPROFILE%\scoop\apps\torrserve-nt\<version>` |

Personal API keys and Jackett credentials are stored in `settings.json` only as DPAPI-encrypted values scoped to the current Windows user. These paths are legacy-compatible and are intentionally outside the installation folder; the app is not fully portable and Scoop does not remove them on uninstall.

## Known limitations

### Metadata service availability

Metadata service availability may vary by country and network. In some regions, including Russia, China, and Iran, external metadata providers or their APIs may be inaccessible or unreliable because of regional restrictions, network filtering, traffic interception, or provider-side limitations. Availability depends on the specific provider, region, internet service provider, and current network conditions. The app does not guarantee access to these external services. Using a built-in API key or a personal API key does not bypass network-level restrictions. This does not mean that the application itself is necessarily blocked in those countries.

- **Library layout clipping at 520×720:** at the smallest tested window size (520×720 DIP), the Library empty-state heading and the toolbar **Add** button are clipped on the right edge. Wider sizes (640×720 and above) are unaffected. A workaround is to keep the window at 640×720 or wider.
- **External search sources:** availability and response format depend on the configured search server or provider, which remain independent services with their own policies and network availability.
- **Not included in Beta 3:** in-app application self-update, macOS settings migration, and mpv-specific integration.
- **TorrServer is required separately:** the app cannot start TorrServer until a valid Windows x64 TorrServer executable is selected in Settings → Server.
- The app is currently unsigned, so Windows may show SmartScreen warnings.

## Build from source

### Requirements

- **Windows 11 x64**, build 22000 or later. The build runs on Windows and targets `net10.0-windows10.0.22000.0` with WinUI 3.
- **.NET SDK 10.0.405** — the version pinned in [`global.json`](global.json). `rollForward` is set to `latestFeature`, so a newer 10.0 feature band also works.
- **Windows App Runtime 2.6.5 (x64)** — required to run the app and the test suite. Restore downloads `Microsoft.WindowsAppSDK.Runtime 2.6.5`; if the runtime is not installed on the machine, install the MSIX packages from `%USERPROFILE%\.nuget\packages\microsoft.windowsappsdk.runtime\2.6.5\tools\MSIX\win10-x64\` (the same packages CI installs) or use the official Windows App SDK 2.6.5 runtime installer. Without it, an unpackaged build shows the Windows App SDK runtime prompt.
- **Git** and network access to `nuget.org` for the first restore.

### Clone and build

```powershell
git clone https://github.com/jiamanong/TorrServe-NT.git
cd TorrServe-NT

dotnet restore windows/TorrServe.Windows.sln
dotnet build windows/TorrServe.Windows.sln --configuration Debug --no-restore --verbosity minimal
dotnet build windows/TorrServe.Windows.sln --configuration Release --no-restore --verbosity minimal
```

To stamp a specific version, as the release workflow does from a tag:

```powershell
dotnet build windows/TorrServe.Windows.sln --configuration Release --no-restore --verbosity minimal -p:Version=1.0.0-beta.3
```

The solution contains three projects under `windows/`:

| Project | Contents |
| --- | --- |
| `TorrServe.Core` | Models, torrent search/metadata providers, and core services |
| `TorrServe.Windows` | WinUI 3 app (unpackaged, `WindowsPackageType=None`, x64) |
| `TorrServe.Tests` | xUnit test suite (199 tests at Beta 3) |

The built executable is written to `windows\TorrServe.Windows\bin\x64\<Configuration>\net10.0-windows10.0.22000.0\TorrServe.Windows.exe` and can be started directly.

### Tests

The tests load `TorrServe.Windows`, whose Windows App SDK bootstrap initializer expects Windows App Runtime 2.6.5 (x64) to be installed; without it the test host can block on the runtime prompt. Install the runtime first (see Requirements), then run:

```powershell
dotnet test windows/TorrServe.Windows.sln --configuration Debug --no-build --verbosity minimal
dotnet test windows/TorrServe.Windows.sln --configuration Release --no-build --verbosity minimal
```

The test suite includes core unit tests, download coordinator and HTTP contract checks, single-instance and store construction tests, legacy offline history compatibility tests, metadata key resolution and precedence tests, Kinopoisk request-path regression tests, and Jackett-compatible endpoint resolution, JSON fallback, error mapping, redirect, timeout, anonymous access, and key-redaction tests. At Beta 3 the suite has 199 tests; both Debug and Release configurations pass. GitHub Actions CI runs both configurations on every push to `main` and every pull request. To diagnose a hung test locally, add `--blame-hang --blame-hang-timeout 3m` to the test command.

### Package the release ZIP

TorrServe NT is distributed as a framework-dependent ZIP, not MSIX and not self-contained.

1. Build Release, optionally with `-p:Version=<version>` as shown above.
2. Copy everything from `windows\TorrServe.Windows\bin\x64\Release\net10.0-windows10.0.22000.0\` into a folder named `TorrServe-NT-<version>-win-x64\`.
3. Remove `*.pdb` files and copy `README.md`, `LICENSE`, and `THIRD-PARTY-NOTICES.md` into that folder.
4. Compress the folder so the archive has `TorrServe-NT-<version>-win-x64\` at its root, then publish the ZIP together with its SHA-256 checksum.

`dotnet publish` was tested for this unpackaged WinUI configuration and does not produce the required runtime XAML assets (`.xbf`), so the release package is assembled from the verified `dotnet build` output instead. The ZIP requires the .NET 10 runtime and Windows App Runtime 2.6.5 (x64) on the target machine; those runtimes are not bundled.

The app ships with built-in metadata provider keys for TMDB, OMDb, and Kinopoisk compiled into the binary in obfuscated form; personal keys saved in Settings are stored locally with Windows DPAPI and take precedence over them. See [Metadata providers and API keys](#metadata-providers-and-api-keys). GitHub Actions workflows ([`ci.yml`](.github/workflows/ci.yml) and [`release.yml`](.github/workflows/release.yml)) run the same restore, build, and test steps on `windows-latest` for pull requests, pushes to `main`, and release tags.

## Contributing

Pull requests and issue reports are welcome.

- Keep changes focused and preserve the existing WinUI 3 / C# architecture under `windows/`.
- Do not commit API keys, credentials, personal paths, user data, downloaded TorrServer binaries, `bin/`, `obj/`, or release archives.
- Run the build and both test configurations before opening a pull request; CI must pass.
- For user-visible changes, update documentation and mention any effect on legacy data paths or offline history compatibility.

## Credits and upstream

- [TorrServe-Silicon](https://github.com/HolyMayhem/TorrServe-Silicon) — the macOS application whose behavior and workflows this Windows port follows.
- [YouROK/TorrServer](https://github.com/YouROK/TorrServer) — the media server itself, distributed separately under GPL-3.0. TorrServe NT downloads or launches a user-selected TorrServer executable and is not a TorrServer fork.
- [TorrentSearch](https://github.com/prajwalch/TorrentSearch) by Prajwal Chapagain (MIT) — reference for the provider request/response mappings used by built-in torrent search. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- [Jackett](https://github.com/Jackett/Jackett) — optional torrent indexer proxy.
- Metadata and search providers: TMDB, OMDb, Kinopoisk, AniList, Knaben, TorrentsCSV, Rutor, Nyaa, YTS. These are independent services with their own terms and availability.
- Windows media players (MPC-BE, MPC-HC, VLC, PotPlayer, SMPlayer and others) are independent applications and are not bundled.

## License

TorrServe NT is released under the [MIT License](LICENSE). Copyright (c) 2026 jiamanong.

TorrServer is a separate GPL-3.0 project and is not bundled with this app. Third-party packages, the TorrentSearch MIT attribution, and external services are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
