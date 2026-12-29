# ADR 0001: Clean Break storage and Beta 4 identifiers

- Status: accepted (owner decision D-01)
- Date: 2026-12-28
- Scope: TorrServe NT Beta 4 Phase 0

## Context

Beta 1 to Beta 3 stored settings at `%LOCALAPPDATA%\TorrServe\settings.json` and TorrServer/library data at `%LOCALAPPDATA%\TorrServe Silicon\TorrServer`. The layout came from the macOS Silicon application, and runtime identifiers still used the `TorrServeSilicon` name even though the visible product is TorrServe NT. Beta 4 also adds Windows-native storage and diagnostics paths.

The owner chose a clean break over migration or compatibility layouts. Beta 1/2/3 releases stay published and immutable, and their data must remain usable if the user rolls back.

## Decision

Beta 4 uses one application root:

```text
%LOCALAPPDATA%\TorrServe NT\
|-- settings.json
|-- Logs\
|   |-- backend.log   (active human-readable rolling log, up to 1 MiB)
|   `-- backend.1.log ... backend.3.log   (rotated archives)
`-- TorrServer\
    |-- <TorrServer runtime files>
    |-- Versions\<version>-<guid>\TorrServer-windows-amd64.exe
    |-- Library\
    |   |-- library-metadata.json
    |   |-- metadata-cache.json
    |   |-- offline-queue.json
    |   |-- offline-checkpoint.json
    |   |-- offline-history.json
    |   |-- Downloads\<hash>\<id>_<name> (+ .torrserve-part)
    |   `-- Cache\overview-translations.json
    `-- Diagnostics\   (reserved; the backend log is written under Logs\)
```

All application-owned paths resolve through `windows/TorrServe.Windows/Storage/StoragePaths.cs`. Writers create their own directories lazily; the settings store creates the root directory on construction. Test-only environment overrides (`TORRSERVE_DATA_ROOT`, `TORRSERVE_SETTINGS_PATH`, `TORRSERVE_LIBRARY_DIR`, `TORRSERVE_TRANSLATION_CACHE_PATH`) are explicit seams, never fallbacks.

Runtime identifiers live in `windows/TorrServe.Core/AppIdentity.cs`:

| Concern | Beta 4 value |
| --- | --- |
| Single-instance key | `TorrServeNT` |
| Startup Run value | `TorrServeNT` |
| Shell handler ProgID | `TorrServeNT.MagnetTorrent` |
| Search User-Agent | `TorrServeNT/2.8 (Windows; native torrent search)` |
| TorrServer download User-Agent | `TorrServeNT-Windows` |

The assembly, namespace, manifest identity and executable name remain `TorrServe.Windows.exe` / `TorrServe.Windows`. Resource keys for the placeholder Updates UI stay unchanged until the Phase 1 self-update work replaces that UI.

## Consequences

- Beta 4 never reads, creates, modifies, migrates, synchronizes or deletes `%LOCALAPPDATA%\TorrServe` or `%LOCALAPPDATA%\TorrServe Silicon`. There is no migration UI or CLI, no import code and no cleanup API for those folders.
- Beta 4 starts with fresh settings after an in-place ZIP or Scoop update. Users reselect the TorrServer executable and configure player, downloads, search sources and personal API keys again.
- Manual transfer is limited and documented in `README.md`. `library-metadata.json` is format-compatible when torrent hashes match; completed media and a TorrServer executable can be reused manually. Offline queue/checkpoint/history, `.torrserve-part` files, the old TorrServer data root and cross-user DPAPI values are not transferable.
- Settings keep the existing JSON schema and DPAPI CurrentUser protection. Existing atomic-write, corrupt-quarantine, D1 offline validation, safe-filename and Recycle Bin behavior stays unchanged.
- Startup and shell handler cleanup uses the pure ownership parser in `windows/TorrServe.Windows/Services/IntegrationOwnership.cs`. It removes only entries whose command targets the current TorrServe NT executable. Foreign entries, legacy Beta 3 entries and Windows `UserChoice` are left untouched; an entry whose ownership cannot be proven stays in place and is reported.
- The shell handler uses explicit per-user registry entries under `TorrServeNT.MagnetTorrent` rather than the WinAppSDK `ActivationRegistrationManager` API. That API derives an opaque ProgID from the executable path, which could collide with Beta 3 entries at the same path, and cannot carry the approved ProgID.
- New code must obtain application-owned paths through `StoragePaths`. A source grep gate rejects legacy path literals in production code, while docs and explicit isolation tests may mention them.
