# Release provenance

TorrServe NT is an independent Windows 11 port of the workflows and behavior of [TorrServe-Silicon](https://github.com/HolyMayhem/TorrServe-Silicon). The macOS application remains the behavioral reference; the Windows codebase is C#/.NET with WinUI 3 and Windows App SDK.

## Upstream and attribution

- **TorrServe-Silicon** (`https://github.com/HolyMayhem/TorrServe-Silicon`): reference application for feature behavior, settings semantics, legacy data paths, and UI workflows. The upstream repository does not declare a license; TorrServe NT is an independent Windows port released by its author under the MIT License (see `LICENSE`).
- **YouROK/TorrServer** (`https://github.com/YouROK/TorrServer`): the media server. TorrServer is GPL-3.0 and is not bundled. TorrServe NT starts a user-selected executable and can download official Windows release assets from `YouROK/TorrServer` releases at the user's request.
- **TorrentSearch** (`https://github.com/prajwalch/TorrentSearch`, MIT): source for the provider request/response mappings and magnet construction approach used by the built-in torrent search. The MIT notice is reproduced in `THIRD-PARTY-NOTICES.md`.
- Other services and players (TMDB, OMDb, Kinopoisk, AniList, Knaben, TorrentsCSV, Rutor, Nyaa, YTS, Jackett, MPC-BE, MPC-HC, VLC, PotPlayer, SMPlayer) are external and not bundled.

## Windows-specific choices

- UI is WinUI 3 on Windows App SDK 2.6.5, targeting x64 and `net10.0-windows10.0.22000.0`.
- Unpackaged deployment (`WindowsPackageType=None`): the distributed artifact is the framework-dependent Release build output packaged as a ZIP, not an MSIX.
- Beta 4 uses the Clean Break storage contract (`docs/adr/0001-clean-break-storage.md`):
  - Data root: `%LOCALAPPDATA%\TorrServe NT`
  - TorrServer working directory and data: `%LOCALAPPDATA%\TorrServe NT\TorrServer`
  - Settings: `%LOCALAPPDATA%\TorrServe NT\settings.json`
- Beta 4 does not read, migrate, copy, delete or fall back to Beta 1/2/3 storage at `%LOCALAPPDATA%\TorrServe` or `%LOCALAPPDATA%\TorrServe Silicon`. Those folders remain untouched for the user to back up, retain or remove. Manual transfer guidance is documented in `README.md`; unsupported transfers are not promised.
- Runtime identifiers use the `TorrServeNT` namespace (`TorrServeNT` startup value and single-instance key, `TorrServeNT.MagnetTorrent` handler ProgID, and `TorrServeNT` User-Agent tokens). Legacy Beta 3 `TorrServeSilicon` registry and shell entries are not modified by normal operation or cleanup; Windows `UserChoice` is never changed.
- Windows release packaging uses the verified `dotnet build` output because `dotnet publish` for this unpackaged WinUI configuration omits runtime XAML (`.xbf`) assets.
- Built-in metadata provider keys for TMDB, OMDb, and Kinopoisk are embedded in the app binary as obfuscated fragments. The obfuscation only deters casual inspection of source and binary strings; it is not cryptographic protection. Personal keys saved in Settings are DPAPI-encrypted and take precedence over built-in keys.

## What is not included

The public source tree excludes internal porting material, private reports, audit results, release candidate artifacts, build outputs, test fixtures, local settings, plaintext metadata keys, user data, and TorrServer binaries. The Windows app does not include telemetry or analytics.

## Dependencies

NuGet packages and their versions are listed in `THIRD-PARTY-NOTICES.md`. Runtime prerequisites are documented in `README.md` and are installed separately by the user.

## Versioning

Beta 4.3 continues Semantic Versioning with the target tag and package version `1.0.0-beta.4.3`. The release stage updates `windows/Directory.Build.props`, and the release workflow passes the version derived from the release tag when building the package. Project files, assembly metadata, Windows package metadata, README, CHANGELOG and the Scoop manifest must match `1.0.0-beta.4.3` for that release. The published `1.0.0-beta.1`, `1.0.0-beta.2`, `1.0.0-beta.3`, `1.0.0-beta.4`, `1.0.0-beta.4.1` and `1.0.0-beta.4.2` tags, releases, notes and assets remain unchanged.
