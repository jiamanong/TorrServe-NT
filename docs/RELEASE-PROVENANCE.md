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
- Legacy data paths are preserved intentionally:
  - `%LOCALAPPDATA%\TorrServe Silicon\TorrServer`
  - `%LOCALAPPDATA%\TorrServe\settings.json`
- No automatic migration of user data is performed.
- Windows release packaging uses the verified `dotnet build` output because `dotnet publish` for this unpackaged WinUI configuration omits runtime XAML (`.xbf`) assets.
- Built-in metadata provider keys for TMDB, OMDb, and Kinopoisk are embedded in the app binary as obfuscated fragments. The obfuscation only deters casual inspection of source and binary strings; it is not cryptographic protection. Personal keys saved in Settings are DPAPI-encrypted and take precedence over built-in keys.

## What is not included

The public source tree excludes internal porting material, private reports, audit results, release candidate artifacts, build outputs, test fixtures, local settings, plaintext metadata keys, user data, and TorrServer binaries. The Windows app does not include telemetry or analytics.

## Dependencies

NuGet packages and their versions are listed in `THIRD-PARTY-NOTICES.md`. Runtime prerequisites are documented in `README.md` and are installed separately by the user.

## Versioning

Beta 3 uses Semantic Versioning with the tag and package version `1.0.0-beta.3`. The version is set in `windows/Directory.Build.props`, and the release workflow additionally passes the version derived from the release tag when building the package. Project files, assembly metadata, the Windows package metadata, README, CHANGELOG, and the Scoop manifest are kept on the same `1.0.0-beta.3` version for the release. The earlier `1.0.0-beta.1` and `1.0.0-beta.2` tags and releases remain unchanged.
