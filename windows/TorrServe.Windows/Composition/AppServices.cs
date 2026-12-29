using System;
using System.IO;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Services;
using TorrServe.Core.Services.BackendLog;
using TorrServe.Core.Services.TorrentMetainfo;
using TorrServe.Windows.Services;
using TorrServe.Windows.Services.AppUpdates;
using TorrServe.Windows.Settings;
using TorrServe.Windows.Storage;
using TorrServe.Windows.ViewModels;

namespace TorrServe.Windows.Composition;

/// <summary>
/// Composition root for the W08 Library + W09.1 Settings slices. Wires
/// the Core contracts (<see cref="ITorrServerClient"/>,
/// <see cref="ILibraryMetadataStore"/>, <see cref="IMetadataCache"/>,
/// <see cref="IAppSettingsStore"/>) to their Windows-platform adapters
/// and registers the per-page <see cref="TorrServe.Windows.ViewModels.LibraryViewModel"/>,
/// <see cref="TorrServe.Windows.ViewModels.SearchViewModel"/>, and
/// <see cref="TorrServe.Windows.ViewModels.SettingsViewModel"/> as
/// singletons.
///
/// Lifetime policy:
/// <list type="bullet">
///   <item><see cref="HttpClient"/> is a singleton — required for connection
///     pool reuse per Microsoft Learn guidance. The base URI is resolved
///     from <see cref="IAppSettingsStore"/> at composition time via
///     <see cref="GetDefaultTorrServerBaseUri"/>; the typed client is
///     rebuilt on the next app launch when the Settings page writes a
///     new endpoint.</item>
///   <item><see cref="LibraryMetadataStore"/> and <see cref="MetadataCacheStore"/>
///     are singletons — file-backed adapters with internal
///     <see cref="SemaphoreSlim"/>(1, 1) gates; multiple instances against
///     the same file would race on disk I/O.</item>
///   <item><see cref="MetadataResolver"/> is a singleton — stateless after
///     its constructor caches the client dictionary.</item>
///   <item><see cref="TorrServe.Windows.ViewModels.LibraryViewModel"/>,
///     <see cref="TorrServe.Windows.ViewModels.SearchViewModel"/>, and
///     <see cref="TorrServe.Windows.ViewModels.SettingsViewModel"/> are
///     singletons — matches Swift AppDelegate's `lazy var libraryModel`
///     / `lazy var searchModel` (single long-lived instance per app)
///     and is required for the cross-VM OnTorrentAdded signal wired
///     in <see cref="Build"/>. Disposal happens at process exit, not
///     on navigation.</item>
/// </list>
/// </summary>
public static class AppServices
{
    /// <summary>
    /// Resolve the TorrServer base URI at composition time. Reads the
    /// persisted value from <see cref="IAppSettingsStore"/> when present
    /// (W09.1 Settings page writes it) and falls back to the W08 literal
    /// <c>http://127.0.0.1:8090/</c>. Used by both the typed-client
    /// <c>AddHttpClient</c> lambda (so <c>HttpClient.BaseAddress</c> matches
    /// the configured endpoint) and the <see cref="TorrServe.Windows.ViewModels.TorrServerStatusViewModel"/>
    /// factory (so the sidebar label stays in sync with the actual probe
    /// target).
    /// </summary>
    public static Uri GetDefaultTorrServerBaseUri(IServiceProvider services)
    {
        var store = services.GetRequiredService<IAppSettingsStore>();
        return TorrServerEndpointSettings.Get(store) ?? TorrServerEndpointSettings.Fallback;
    }

    /// <summary>
    /// Build a Windows path under
    /// <c>%LOCALAPPDATA%\TorrServe NT\TorrServer\Library\</c> via the central
    /// Clean Break resolver. All app-owned metadata files live here.
    /// </summary>
    public static string GetAppDataFilePath(string fileName)
        => StoragePaths.LibraryFile(fileName);

    /// <summary>
    /// Build the per-torrent downloads directory. Reads the user-configured
    /// root from settings.json key "OfflineDownloadConfiguredDirectory" via
    /// OfflineDownloadSettings; falls back to the new default
    /// <c>%LOCALAPPDATA%\TorrServe NT\TorrServer\Library\Downloads</c> when no
    /// override is set. The Library page's EnqueueOfflineDownloadAsync uses
    /// this helper so all destinations share one root. macOS parity: changing
    /// the configured directory does NOT migrate active downloads; in-flight
    /// requests and persisted checkpoints keep the previously-configured
    /// DestinationPath (see OfflineDownloadCoordinator.ReconcileCheckpointAsync).
    /// </summary>
    public static string GetDownloadsDirectory(string hash, IAppSettingsStore store)
    {
        var configured = OfflineDownloadSettings.GetAsync(store)
            .AsTask().GetAwaiter().GetResult();
        var root = !string.IsNullOrWhiteSpace(configured)
            ? configured
            : StoragePaths.DownloadsDirectory;
        return Path.Combine(root, hash.ToLowerInvariant());
    }

    /// <summary>
    /// Register all services required by the W08 Library slice. Called
    /// once from <see cref="App.OnLaunched"/>; the resulting
    /// <see cref="IServiceProvider"/> lives on
    /// <see cref="App.Services"/>.
    /// </summary>
    public static IServiceProvider Build()
    {
        var services = new ServiceCollection();
        Register(services);
        var provider = services.BuildServiceProvider();
        // Wire the cross-VM Search → Library signal. Mirrors Swift
        // AppDelegate+Window.swift:206-208 (`searchModel.onTorrentAdded =
        // { [weak self] hash in self?.libraryModel.refresh(selectingHash: hash) }`).
        // Both VMs are registered as singletons above so this resolves
        // the same instances that the SearchPage / LibraryPage DI
        // resolves — a transient VM would resolve a new instance per
        // GetRequiredService call and the signal would land on a
        // phantom VM the UI is not bound to.
        provider.GetRequiredService<TorrServe.Windows.ViewModels.SearchViewModel>().OnTorrentAdded += hash =>
            _ = provider.GetRequiredService<TorrServe.Windows.ViewModels.LibraryViewModel>()
                .RefreshImmediatelyAsync(hash, CancellationToken.None);
        return provider;
    }

    public static IServiceCollection Register(IServiceCollection services)
    {
        // PM-016: one app-owned rolling log writer under the Clean Break root.
        // TORRSERVE_LOG_LEVEL is an optional diagnostic override; the default
        // level is Information so Debug/Trace stays off unless requested.
        var minimumLogLevel = BackendLogLevelParser.ParseOrDefault(
            Environment.GetEnvironmentVariable("TORRSERVE_LOG_LEVEL"));
        services.AddSingleton(_ => new RollingBackendLogger(new BackendLogOptions
        {
            DirectoryPath = StoragePaths.LogsDirectory,
            MinimumLevel = minimumLogLevel,
        }));
        services.AddSingleton<IBackendLogger>(sp => sp.GetRequiredService<RollingBackendLogger>());

        // Singleton HttpClient + ITorrServerClient. Base URI is read from
        // IAppSettingsStore at composition time so the W09.1 Settings
        // page can change it (the change applies on the next launch — the
        // typed-client BaseAddress is fixed at factory time).
        services.AddHttpClient<ITorrServerClient, TorrServerHttpClient>((sp, http) =>
        {
            http.BaseAddress = GetDefaultTorrServerBaseUri(sp);
            // Timeout must equal Timeout.InfiniteTimeSpan exactly (-1 ms) for
            // HttpTimeoutPolicy.EnsureClient to accept the client on the
            // /echo health probe (CheckHealthAsync passes resourceTimeout =
            // Timeout.InfiniteTimeSpan; EnsureClient rejects any finite
            // HttpClient.Timeout including the .NET default 100s and the
            // int.MaxValue-ms workaround previously used here). Setting it
            // here is composition-time and persists into the typed client
            // that reaches TorrServerHttpClient's constructor because
            // IHttpClientFactory does not mutate HttpClient.Timeout.
            http.Timeout = Timeout.InfiniteTimeSpan;
        });

        // S-B (Settings → Server → Storage metrics + Clear cache): composition
        // of macOS TorrServerDiagnostics.storageSnapshot + clearCache. Singleton
        // so every Settings reload + every Library refresh observes the same
        // snapshot contract; the wrapped ITorrServerClient is already a
        // singleton, so this is a free composition.
        services.AddSingleton<ITorrServerStorageService, TorrServe.Core.Services.TorrServerStorageService>();

        // File-backed stores. Singleton for connection / handle reuse.
        // W09.5-r5: register the metadata configuration gate BEFORE the store so
        // the store's factory can resolve it. The gate serializes the
        // settings-change revision bump against the store's atomic File.Move.
        services.AddSingleton<TorrServe.Core.Abstractions.IMetadataConfigurationGate,
                              TorrServe.Windows.Composition.MetadataConfigurationGate>();
        services.AddSingleton<TorrServe.Core.Abstractions.ILibraryMetadataStore>(sp =>
            new TorrServe.Windows.Storage.LibraryMetadataStore(
                GetAppDataFilePath("library-metadata.json"),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IMetadataConfigurationGate>()));
        services.AddSingleton<IMetadataCache>(_ =>
            new MetadataCacheStore(GetAppDataFilePath("metadata-cache.json")));

        // W06.2: offline-download state files (queue / checkpoint / history).
        // Lives alongside the W09.x metadata cache + W09.2 metadata-provider
        // fan-out; the three-file shape mirrors the Swift OfflineDownloadStore
        // trio.
        services.AddSingleton<IOfflineDownloadStore>(_ =>
            new JsonOfflineDownloadStore(
                GetAppDataFilePath("offline-queue.json"),
                GetAppDataFilePath("offline-checkpoint.json"),
                GetAppDataFilePath("offline-history.json")));

        // R-25 A0: raw .torrent capture store under the app-owned Library
        // root; consumed by TorrServerHttpClient (upload capture) and the
        // offline coordinator (piece-hash verification).
        services.AddSingleton(_ =>
            new TorrentMetadataStore(Path.Combine(StoragePaths.LibraryDirectory, "Torrents")));

        // W06.2: dedicated HttpClient for the offline-download stream.
        // Distinct from the typed ITorrServerClient HttpClient above;
        // InfiniteTimeSpan matches the W06.1/06.2 review-fix policy (W09 +
        // W10.5).
        services.AddSingleton(_ => new HttpClient { Timeout = Timeout.InfiniteTimeSpan });

        // W06.2: singleton state machine owns the in-flight Task and
        // persists state on every transition. Lifetime = process.
        services.AddSingleton<OfflineDownloadCoordinator>();

        // W06.2: thin IOfflineDownloader wrapper for LibraryViewModel injection.
        services.AddSingleton<IOfflineDownloader, OfflineDownloader>();

        // W09.2: TMDB metadata provider end-to-end. The configuration
        // provider reads the ciphertext-backed API key from
        // DpapiCredentialStore on every GetConfiguration call (no cache)
        // so a Save in Settings is picked up by the resolver on the next
        // torrent refresh. The validator is registered as a typed
        // HttpClient so its 12s timeout policy mirrors the W03 metadata
        // path. TmdbClient is the only IMetadataProviderClient wired today;
        // OMDb / Kinopoisk / AniList follow in W09.x.
        services.AddSingleton<TorrServe.Core.Abstractions.ICredentialStore, TorrServe.Windows.Security.DpapiCredentialStore>();
        // Beta 2: built-in API keys embedded as obfuscated fragments.
        // Resolved after the personal DPAPI key by the configuration provider.
        services.AddSingleton<TorrServe.Core.Abstractions.IBuiltInMetadataKeys, TorrServe.Windows.Services.EmbeddedMetadataKeyProvider>();
        services.AddSingleton<TorrServe.Core.Abstractions.IMetadataConfigurationProvider, TorrServe.Windows.Services.AppSettingsMetadataConfigurationProvider>();
        services.AddHttpClient<TorrServe.Core.Abstractions.IMetadataApiKeyValidator, TorrServe.Core.Services.MetadataApiKeyValidator>();
        // W09.9: every metadata client manages its own deadlines through
        // HttpTimeoutPolicy (15 s idle, no overall deadline - the Swift
        // URLSession contract), and that policy refuses a client whose
        // HttpClient.Timeout is finite. The IHttpClientFactory default of 100 s
        // made every provider throw InvalidOperationException before the
        // request left the process and resolve as Unavailable, so no metadata
        // ever resolved. The policy's own message asks for this exact setting,
        // and it cannot be mutated after the first request.
        // PM-042: TMDB metadata gets the Secure DNS fallback pipeline. Only
        // TmdbClient is wired through TmdbSecureDnsHttpHandler; OMDb, Kinopoisk,
        // AniList, Jackett, TorrentSearch, TorrServer and the updater keep their
        // existing clients. The DoH resolver uses its own pinned transport and
        // never calls this handler.
        services.AddSingleton(sp =>
            new TorrServe.Core.Services.TmdbSecureDnsResolver(TorrServe.Core.Services.TmdbSecureDnsTransport.CreateDohClient()));
        services.AddHttpClient<TorrServe.Core.Services.TmdbClient>(
                (_, http) => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
            })
            .AddHttpMessageHandler(sp =>
                new TorrServe.Core.Services.TmdbSecureDnsHttpHandler(
                    sp.GetRequiredService<TorrServe.Core.Services.TmdbSecureDnsResolver>(),
                    logger: sp.GetRequiredService<IBackendLogger>()));
        services.AddTransient<TorrServe.Core.Abstractions.IMetadataProviderClient>(sp =>
            sp.GetRequiredService<TorrServe.Core.Services.TmdbClient>());
        // PM-043: TMDB poster/image requests use their own typed client wired
        // to the same PM-042 Secure DNS fallback. Other image hosts use a
        // stock HTTPS client below; the handler is not registered globally.
        services.AddHttpClient<TmdbImageClient>(
                (_, http) => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
            })
            .AddHttpMessageHandler(sp =>
                new TmdbSecureDnsHttpHandler(
                    sp.GetRequiredService<TmdbSecureDnsResolver>(),
                    logger: sp.GetRequiredService<IBackendLogger>()));
        services.AddSingleton<IImageDownloader>(sp =>
        {
            var otherImageClient = new HttpClient(new System.Net.Http.SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
            })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            return new ImageHttpDownloader(sp.GetRequiredService<TmdbImageClient>(), otherImageClient);
        });
        services.AddSingleton(sp =>
            new ImageDiskCache(
                StoragePaths.ImagesCacheDirectory,
                sp.GetRequiredService<IImageDownloader>(),
                logger: sp.GetRequiredService<IBackendLogger>()));
        services.AddSingleton<IImageCache>(sp => sp.GetRequiredService<ImageDiskCache>());
        services.AddHttpClient<TorrServe.Core.Abstractions.IMetadataProviderClient, TorrServe.Core.Services.OmdbClient>(
            (_, http) => http.Timeout = Timeout.InfiniteTimeSpan);
        services.AddHttpClient<TorrServe.Core.Abstractions.IMetadataProviderClient, TorrServe.Core.Services.KinopoiskClient>(
            (_, http) => http.Timeout = Timeout.InfiniteTimeSpan);
        services.AddHttpClient<TorrServe.Core.Abstractions.IMetadataProviderClient, TorrServe.Core.Services.AniListClient>(
            (_, http) => http.Timeout = Timeout.InfiniteTimeSpan);

        // Resolver is stateless after construction; singleton.
        services.AddSingleton<MetadataResolver>();

        // W12: overview translation through MyMemory (free, keyless). The
        // cache store writes under the Clean Break Library\Cache directory.
        services.AddSingleton<TorrServe.Windows.Services.OverviewTranslator>();
        services.AddSingleton(_ => new TorrServe.Windows.Services.OverviewTranslationCacheStore());

        // W10.5: register TorrServerProcessManager + TorrServerBinaryManager for
        // the sidebar Start/Stop button. S-G: SettingsViewModel constructs
        // TorrServerUpdateCoordinator from these singletons for Settings ->
        // Updates, so it is not separately registered here.
        services.AddSingleton<TorrServe.Windows.Services.TorrServerProcessManager>();
        // S1.3: redirects are followed manually in TorrServerBinaryManager so each
        // hop is checked against the download-host allowlist.
        services.AddHttpClient<TorrServe.Windows.Services.TorrServerBinaryManager>()
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false });

        // PM-006: app self-update feed/download. Redirects are followed manually
        // so every hop is checked against the download host allowlist; the
        // client has no overall timeout because AppUpdateManager owns bounded
        // per-request deadlines.
        services.AddHttpClient<AppUpdateManager>()
            .ConfigureHttpClient(http => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<AppUpdateInstaller>();
        services.AddSingleton(sp => new AppWhatsNewService(sp.GetRequiredService<IAppSettingsStore>()));

        // Per-page VMs. Both LibraryViewModel and SearchViewModel are
        // singletons matching Swift AppDelegate's `lazy var libraryModel`
        // / `lazy var searchModel` — single long-lived instance per app.
        // Required for the cross-VM signal in Build(): a transient VM
        // would resolve a fresh instance per GetRequiredService call and
        // the OnTorrentAdded subscription would target a phantom VM the
        // UI is not bound to. Page-level Dispose() must NOT be called on
        // every navigation away (SearchPage is fixed accordingly); VM
        // disposal happens at process exit.
        // IVideoPlayerLauncher resolves the user-picked player path per call
        // inside ExplicitPathVideoPlayerLauncher, so a Settings change applies
        // on the next Play click without restarting the app. The launcher
        // depends only on IAppSettingsStore, which DI auto-resolves.
        services.AddSingleton<TorrServe.Core.Abstractions.IVideoPlayerLauncher, TorrServe.Windows.Services.ExplicitPathVideoPlayerLauncher>();
        // W07.4 vertical slice: file/protocol activation adapters. The
        // parser is platform-neutral (Domain-pure Core contract); the
        // implementation lives in the Windows project because it depends
        // on the W07.3 magnet/torrent prefix checks. Singleton because
        // the same instance is reused across cold launch and reactivation
        // and has no per-call state.
        services.AddSingleton<TorrServe.Core.Abstractions.IAppActivationParser, TorrServe.Windows.Platform.WindowsCommandLineAppActivationParser>();
        // W07.4 router: forwards parsed activation into the existing
        // Library VM magnet / .torrent file workflows. Singleton so the
        // activation service can re-resolve it after the Library page has
        // been instantiated.
        services.AddSingleton<TorrServe.Core.Abstractions.IAppActivationRouter, TorrServe.Windows.AppLifecycle.LibraryAppActivationRouter>();
        services.AddSingleton<TorrServe.Windows.AppLifecycle.WindowsAppActivationService>();
        // W09.x: LibraryViewModel now takes IAppSettingsStore so the
        // in-page player picker can read/write the preferred player path
        // without routing through Settings. IAppSettingsStore is the
        // FIRST ctor parameter (LibraryViewModel.cs). Explicit factory
        // preserves the spec'd parameter order and documents the
        // dependency graph.
        services.AddSingleton<TorrServe.Windows.ViewModels.LibraryViewModel>(sp =>
            new TorrServe.Windows.ViewModels.LibraryViewModel(
                sp.GetRequiredService<IAppSettingsStore>(),
                sp.GetRequiredService<ITorrServerClient>(),
                sp.GetRequiredService<ILibraryMetadataStore>(),
                sp.GetRequiredService<MetadataResolver>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IMetadataConfigurationProvider>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IVideoPlayerLauncher>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IMetadataConfigurationGate>(),
                sp.GetRequiredService<IOfflineDownloader>(),
                sp.GetRequiredService<TorrServe.Windows.Services.OverviewTranslator>(),
                sp.GetRequiredService<TorrServe.Windows.Services.OverviewTranslationCacheStore>()));
        services.AddSingleton<TorrServe.Windows.ViewModels.SearchViewModel>(sp =>
            new TorrServe.Windows.ViewModels.SearchViewModel(
                sp.GetRequiredService<ITorrentSearchClient>(),
                sp.GetRequiredService<ITorrServerClient>(),
                sp.GetRequiredService<TorrServe.Windows.ViewModels.TorrServerStatusViewModel>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IVideoPlayerLauncher>(),
                sp.GetRequiredService<IAppSettingsStore>(),
                sp.GetRequiredService<ICredentialStore>(),
                sp.GetRequiredService<IJackettClient>(),
                sp.GetRequiredService<IBackendLogger>()));
        // S-F: OfflineViewModel ctor grew IVideoPlayerLauncher for the
        // Watch affordance on completed rows. IVideoPlayerLauncher is a
        // singleton (L240) so DI auto-resolves; status VM + coordinator
        // already singletons.
        // S-F.5: ctor gained IAppSettingsStore so the picker mode can
        // persist to JsonAppSettingsStore (same precedent as the
        // TorrServerStatusViewModel factory below at L293-299).
        services.AddSingleton<TorrServe.Windows.ViewModels.OfflineViewModel>(sp =>
            new TorrServe.Windows.ViewModels.OfflineViewModel(
                sp.GetRequiredService<TorrServe.Windows.Services.OfflineDownloadCoordinator>(),
                sp.GetRequiredService<TorrServe.Windows.ViewModels.TorrServerStatusViewModel>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IVideoPlayerLauncher>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.ILibraryMetadataStore>()));

        // Singleton status VM. The 15-second probe loop starts in the
        // constructor and is shared by the sidebar PaneFooter + Offline
        // placeholder so we don't open multiple /echo probes.
        services.AddSingleton<TorrServe.Windows.ViewModels.TorrServerStatusViewModel>(sp =>
            new TorrServe.Windows.ViewModels.TorrServerStatusViewModel(
                sp.GetRequiredService<ITorrServerClient>(),
                sp.GetRequiredService<TorrServe.Windows.Services.TorrServerProcessManager>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IAppSettingsStore>(),
                sp.GetRequiredService<TorrServe.Windows.Services.TorrServerBinaryManager>(),
                sp.GetRequiredService<TorrServe.Windows.ViewModels.SettingsViewModel>()));

        // Torrent search over HTTP. TorrentSearchClient builds full URLs
        // (provider-specific bases are hard-coded in
        // TorrentSearchClient.CreateRequest), so we deliberately do NOT
        // set BaseAddress here — the base URI in DI for ITorrServerClient
        // is the TorrServer endpoint and applying it to search would route
        // every search to the local TorrServer.
        // SP-16: TorrentSearchClient enforces the contract through HttpTimeoutPolicy
        // (15 s idle / 25 s overall), so pin off the default 100 s HttpClient cap.
        services.AddHttpClient<ITorrentSearchClient, TorrentSearchClient>(
            (_, http) => http.Timeout = Timeout.InfiniteTimeSpan);
        // W12: Jackett t=caps check for Settings -> Interface & Search.
        // JackettClient.CheckAsync owns its 12 s idle deadline through
        // HttpTimeoutPolicy, which requires HttpClient.Timeout to be
        // InfiniteTimeSpan at composition time. S1.4: JackettClient follows
        // redirects manually (same-origin only), so the handler must not
        // follow them itself.
        // PM-036: no ambient cookie jar; every redirect hop is validated against
        // the configured Jackett origin by JackettClient.
        services.AddHttpClient<TorrServe.Core.Abstractions.IJackettClient, TorrServe.Core.Services.JackettClient>(
            (_, http) => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });

        // W09.1: Settings persistence. JsonAppSettingsStore writes to
        // %LOCALAPPDATA%\TorrServe NT\settings.json. Singleton so all readers
        // (the typed-client factory and the SettingsViewModel) hit one
        // gated file-backed store. SettingsViewModel is also a singleton
        // so the endpoint input survives navigation away/back (the page
        // is NavigationCacheMode=Required but the VM must hold the
        // in-progress edits independently).
        services.AddSingleton<IAppSettingsStore>(_ => new JsonAppSettingsStore());
        // W09.12: General tab notifications. Singleton so App.OnLaunched can
        // register/unregister the OS notification manager once per process.
        services.AddSingleton<TorrServe.Windows.Services.AppNotifications.INotificationDispatcher>(sp =>
            new TorrServe.Windows.Services.AppNotifications.NotificationDispatcher(
                sp.GetRequiredService<IAppSettingsStore>(),
                sp.GetRequiredService<TorrServe.Windows.Services.TorrServerProcessManager>(),
                sp.GetRequiredService<TorrServe.Windows.Services.OfflineDownloadCoordinator>()));
        services.AddSingleton<TorrServe.Windows.ViewModels.SettingsViewModel>(sp =>
            new TorrServe.Windows.ViewModels.SettingsViewModel(
                sp.GetRequiredService<IAppSettingsStore>(),
                GetDefaultTorrServerBaseUri(sp),
                sp.GetRequiredService<ICredentialStore>(),
                sp.GetRequiredService<IMetadataApiKeyValidator>(),
                sp.GetRequiredService<TorrServe.Windows.ViewModels.LibraryViewModel>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IBuiltInMetadataKeys>(),
                sp.GetRequiredService<ITorrServerStorageService>(),
                sp.GetRequiredService<ITorrServerClient>(),
                sp.GetRequiredService<TorrServe.Windows.Services.TorrServerProcessManager>(),
                sp.GetRequiredService<TorrServe.Windows.Services.TorrServerBinaryManager>(),
                sp.GetRequiredService<TorrServe.Windows.Services.AppNotifications.INotificationDispatcher>(),
                sp.GetRequiredService<TorrServe.Windows.Services.OfflineDownloadCoordinator>(),
                sp.GetRequiredService<TorrServe.Core.Abstractions.IVideoPlayerLauncher>(),
                sp.GetRequiredService<AppUpdateManager>(),
                sp.GetRequiredService<AppUpdateInstaller>(),
                sp.GetRequiredService<AppWhatsNewService>(),
                sp.GetRequiredService<IBackendLogger>()));

        // PM-022: 6 h TorrServer update scheduler + launch/activation triggers.
        // Registered after both VMs; execution callbacks resolve them lazily so
        // no construction cycle exists.
        services.AddSingleton(sp => new TorrServe.Windows.Services.TorrServerUpdateScheduler(
            checkAsync: cancellationToken => sp.GetRequiredService<TorrServe.Windows.ViewModels.SettingsViewModel>()
                .CheckForTorrServerUpdatesFromSchedulerAsync(cancellationToken),
            canRun: () => !sp.GetRequiredService<TorrServe.Windows.ViewModels.SettingsViewModel>().IsTorrServerOperationBusy
                         && !sp.GetRequiredService<TorrServe.Windows.ViewModels.TorrServerStatusViewModel>().IsLifecycleBusy,
            logger: sp.GetRequiredService<IBackendLogger>()));

        return services;
    }
}
