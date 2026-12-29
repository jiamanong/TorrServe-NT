using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services.AppUpdates;
using TorrServe.Core.Services.BackendLog;
using TorrServe.Windows.Services;
using TorrServe.Windows.Services.AppUpdates;
using TorrServe.Windows.Settings;

namespace TorrServe.Windows.ViewModels;

public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private readonly IAppSettingsStore _store;
    private readonly Uri _defaultEndpoint;
    private readonly DispatcherQueue _dispatcher;
    // S-B: storage snapshot composition + clear-cache. Nullable so the
    // test-friendly secondary ctor can stay a pure-VM constructor; the
    // DI ctor resolves the singleton service via Composition/AppServices.
    private readonly ITorrServerStorageService? _storageService;
    // S-C: TorrServer Settings GET/SET composition. Nullable in the
    // test-friendly secondary ctor; DI wires the singleton ITorrServerClient.
    private readonly ITorrServerClient? _torrServerClient;

    private string _endpointInput;
    private readonly ICredentialStore _credentialStore;
    private readonly IMetadataApiKeyValidator _apiKeyValidator;
    private readonly TorrServe.Windows.ViewModels.LibraryViewModel _libraryViewModel;
    // W09.6: compiled-in developer keys for the "no user override yet" state.
    private readonly TorrServe.Core.Abstractions.IBuiltInMetadataKeys _builtInKeys;
    // S-D-1: optional dependency on TorrServerProcessManager (for executable /
    // process inspection). Nullable so the test-friendly secondary ctor can
    // stay a pure-VM constructor; DI wires the singleton.
    private readonly ITorrServerProcessController? _processManager;
    // S-D-1: optional dependency on TorrServerBinaryManager (for executable
    // version probe and Download latest). Nullable + DI-wired same shape.
    private readonly ITorrServerBinaryManager? _binaryManager;
    private readonly TorrServe.Windows.Services.AppNotifications.INotificationDispatcher? _notificationDispatcher;
    // W09.13: Settings -> Downloads "Downloaded Movies" projection. Nullable so
    // the secondary ctor stays a pure-VM constructor; DI wires the singletons.
    private readonly TorrServe.Windows.Services.OfflineDownloadCoordinator? _offlineDownloadCoordinator;
    private readonly IVideoPlayerLauncher? _videoPlayerLauncher;
    // PM-006: app self-update and What's New. Nullable in the test ctor.
    private readonly TorrServe.Windows.Services.AppUpdates.AppUpdateManager? _appUpdateManager;
    private readonly TorrServe.Windows.Services.AppUpdates.AppUpdateInstaller? _appUpdateInstaller;
    private readonly AppWhatsNewService? _whatsNewService;
    private readonly IBackendLogger _logger;
    private bool _isTesting;
    private bool _isSaving;
    private bool _hasFeedback;
    private InfoBarSeverity _feedbackSeverity = InfoBarSeverity.Informational;
    private string _feedbackTitle = string.Empty;
    private string _feedbackMessage = string.Empty;

    public SettingsViewModel(
        IAppSettingsStore store,
        Uri defaultEndpoint,
        ICredentialStore credentialStore,
        IMetadataApiKeyValidator apiKeyValidator,
        TorrServe.Windows.ViewModels.LibraryViewModel libraryViewModel,
        TorrServe.Core.Abstractions.IBuiltInMetadataKeys builtInKeys,
        ITorrServerStorageService storageService,
        ITorrServerClient torrServerClient,
        ITorrServerProcessController? processManager = null,
        ITorrServerBinaryManager? binaryManager = null,
        TorrServe.Windows.Services.AppNotifications.INotificationDispatcher? notificationDispatcher = null,
        TorrServe.Windows.Services.OfflineDownloadCoordinator? offlineDownloadCoordinator = null,
        IVideoPlayerLauncher? videoPlayerLauncher = null,
        TorrServe.Windows.Services.AppUpdates.AppUpdateManager? appUpdateManager = null,
        TorrServe.Windows.Services.AppUpdates.AppUpdateInstaller? appUpdateInstaller = null,
        AppWhatsNewService? whatsNewService = null,
        IBackendLogger? logger = null)
        : this(store, defaultEndpoint, storageService, torrServerClient)
    {
        _logger = logger ?? NullBackendLogger.Instance;
        _credentialStore = credentialStore;
        _apiKeyValidator = apiKeyValidator;
        _libraryViewModel = libraryViewModel;
        _builtInKeys = builtInKeys;
        _processManager = processManager;
        _binaryManager = binaryManager;
        _notificationDispatcher = notificationDispatcher;
        _offlineDownloadCoordinator = offlineDownloadCoordinator;
        _videoPlayerLauncher = videoPlayerLauncher;
        _appUpdateManager = appUpdateManager;
        _appUpdateInstaller = appUpdateInstaller;
        _whatsNewService = whatsNewService;
        if (_offlineDownloadCoordinator is not null)
        {
            _offlineDownloadCoordinator.SnapshotChanged += OnOfflineDownloadChanged;
            _offlineDownloadCoordinator.Rows.CollectionChanged += OnOfflineRowsChanged;
            RebuildCompletedDownloads();
        }
        // Beta 2: presence flags use HasApiKey so built-in key values are not
        // decoded just to render the status captions.
        _hasBuiltInTmdb = _builtInKeys.HasApiKey(MetadataProvider.Tmdb);
        _hasBuiltInOmdb = _builtInKeys.HasApiKey(MetadataProvider.Omdb);
        _hasBuiltInKinopoisk = _builtInKeys.HasApiKey(MetadataProvider.Kinopoisk);
        _ = RefreshConfiguredKeysAsync();
    }

    public SettingsViewModel(IAppSettingsStore store, Uri defaultEndpoint, ITorrServerStorageService? storageService = null, ITorrServerClient? torrServerClient = null, ITorrServerProcessController? processManager = null, ITorrServerBinaryManager? binaryManager = null)
    {
        _store = store;
        _defaultEndpoint = defaultEndpoint;
        _storageService = storageService;
        _torrServerClient = torrServerClient;
        _processManager = processManager;
        _binaryManager = binaryManager;
        _credentialStore = null!;
        _apiKeyValidator = null!;
        _libraryViewModel = null!;
        _builtInKeys = null!;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        var current = TorrServerEndpointSettings.Get(_store) ?? _defaultEndpoint;
        _endpointInput = current.ToString();
        StoragePath = _store is JsonAppSettingsStore json ? json.StoragePath : Localization.Loc.Get("SettingsPage.StoragePath.Unknown", "(unknown)");
        _offlineDownloadCoordinator = null;
        _videoPlayerLauncher = null;
        _appUpdateManager = null;
        _appUpdateInstaller = null;
        _whatsNewService = null;
        _logger = NullBackendLogger.Instance;
        CompletedDownloads = new ReadOnlyObservableCollection<OfflineDownloadRow>(_completedDownloads);
        // S-E: load configured offline-download folder (synchronous read of
        // local settings.json, mirrors TorrServerEndpointSettings.Get at line 79-80).
        try
        {
            _offlineDownloadDirectory = OfflineDownloadSettings.GetAsync(_store)
                .AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            _offlineDownloadDirectory = null;
        }
        // W10.28-rf6: seed the chip cloud with the default order so the
        // Section order card is never empty before LoadMenuBarPreferencesAsync
        // finishes (or if the read throws). Same call shape as the load path.
        ApplyMenuBarSectionOrder(TorrServe.Windows.Settings.MenuBarSettings.DefaultSectionOrder);
    }

    // Beta 2: detect on construction whether a personal key is persisted for
    // each provider so the Clear buttons and captions are accurate after
    // restart. Reads via ICredentialStore; never exposes the plaintext.
    private async System.Threading.Tasks.Task RefreshConfiguredKeysAsync()
    {
        try
        {
            var key = await _credentialStore
                .GetSecretAsync(TorrServe.Windows.Settings.TmdbSettings.Key, System.Threading.CancellationToken.None)
                .ConfigureAwait(true);
            IsConfiguredTmdb = !string.IsNullOrWhiteSpace(key);
            // Baseline status: a stored key is assumed Valid until the next
            // user-driven Test call proves otherwise.
            TmdbStatus = IsConfiguredTmdb ? MetadataApiKeyValidationResult.Valid : MetadataApiKeyValidationResult.Unavailable;
        }
        catch
        {
            IsConfiguredTmdb = false;
        }
        try
        {
            var key = await _credentialStore
                .GetSecretAsync(TorrServe.Windows.Settings.OmdbSettings.Key, System.Threading.CancellationToken.None)
                .ConfigureAwait(true);
            IsConfiguredOmdb = !string.IsNullOrWhiteSpace(key);
            OmdbStatus = IsConfiguredOmdb ? MetadataApiKeyValidationResult.Valid : MetadataApiKeyValidationResult.Unavailable;
        }
        catch
        {
            IsConfiguredOmdb = false;
        }
        try
        {
            var key = await _credentialStore
                .GetSecretAsync(TorrServe.Windows.Settings.KinopoiskSettings.Key, System.Threading.CancellationToken.None)
                .ConfigureAwait(true);
            IsConfiguredKinopoisk = !string.IsNullOrWhiteSpace(key);
            KinopoiskStatus = IsConfiguredKinopoisk ? MetadataApiKeyValidationResult.Valid : MetadataApiKeyValidationResult.Unavailable;
        }
        catch
        {
            IsConfiguredKinopoisk = false;
        }
    }

    public string EndpointInput
    {
        get => _endpointInput;
        set
        {
            if (_endpointInput == value) return;
            _endpointInput = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CanSave));
            RaisePropertyChanged(nameof(CanTest));
            // Clear stale feedback on edit.
            _hasFeedback = false;
            RaisePropertyChanged(nameof(HasFeedback));
        }
    }

    public bool CanSave => !_isSaving && !_isTesting && TryValidate(_endpointInput, out _, out _);
    public bool CanTest => !_isTesting && !_isSaving && TryValidate(_endpointInput, out _, out _);

    public bool IsTesting { get => _isTesting; private set { _isTesting = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanTest)); RaisePropertyChanged(nameof(CanSave)); } }
    public bool IsSaving { get => _isSaving; private set { _isSaving = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanTest)); RaisePropertyChanged(nameof(CanSave)); } }

    public bool HasFeedback { get => _hasFeedback; private set { _hasFeedback = value; RaisePropertyChanged(); } }
    public InfoBarSeverity FeedbackSeverity { get => _feedbackSeverity; private set { _feedbackSeverity = value; RaisePropertyChanged(); } }
    public string FeedbackTitle { get => _feedbackTitle; private set { _feedbackTitle = value; RaisePropertyChanged(); } }
    public string FeedbackMessage { get => _feedbackMessage; private set { _feedbackMessage = value; RaisePropertyChanged(); } }

    public string StoragePath { get; }

    public string StoragePathDisplay
    {
        get
        {
            // W11-rf1: read the "Settings file: {0}" format on demand so a live
            // language switch is picked up without recreating the singleton VM.
            var format = Localization.Loc.Get("SettingsPage.TorrServer.StoragePath.Text");
            if (string.IsNullOrEmpty(format)) return StoragePath;
            try
            {
                return string.Format(System.Globalization.CultureInfo.InvariantCulture, format, StoragePath);
            }
            catch
            {
                return StoragePath;
            }
        }
    }

    /// <summary>W11-rf1: re-evaluates localized properties after a live language switch.</summary>
    public void RefreshLocalizedStrings()
    {
        RaisePropertyChanged(nameof(StoragePathDisplay));
        RaisePropertyChanged(nameof(HandlerStatus));
        RaisePropertyChanged(nameof(TmdbKeyStatusCaption));
        RaisePropertyChanged(nameof(OmdbKeyStatusCaption));
        RaisePropertyChanged(nameof(KinopoiskKeyStatusCaption));
        RaisePropertyChanged(nameof(TmdbStatusDisplay));
        RaisePropertyChanged(nameof(OmdbStatusDisplay));
        RaisePropertyChanged(nameof(KinopoiskStatusDisplay));
        RaisePropertyChanged(nameof(UpdatesActionLabel));
        RaisePropertyChanged(nameof(CurrentAppVersion));
        RaisePropertyChanged(nameof(AppUpdateStatusText));
        RaisePropertyChanged(nameof(WhatsNewTitle));
        RaisePropertyChanged(nameof(DiskCacheStateDisplay));
        RaisePropertyChanged(nameof(StorageNoteDisplay));
        RaisePropertyChanged(nameof(DraftAllocationBarDisplay));
        RaisePropertyChanged(nameof(PortDiagnosticStatusText));
        RaisePropertyChanged(nameof(ExecutableDiagnosticStatusText));
        RaisePropertyChanged(nameof(MetadataKeysDiagnosticStatusText));
        RaisePropertyChanged(nameof(ProcessDiagnosticStatusText));
        RaisePropertyChanged(nameof(PendingStopExternalProcessDisplay));
        RaisePropertyChanged(nameof(MetadataFooterText));
        RefreshNotificationPermission();
        // W11-rf1: rows and picker options cache their localized label at
        // construction; rebuild/refresh them in place so the Settings page
        // updates on a live language switch without re-navigation.
        if (MenuBarSectionOrder.Count > 0)
        {
            ApplyMenuBarSectionOrder(GetMenuBarSectionOrderKeys());
        }
        if (MetadataProviderOrder.Count > 0)
        {
            var providers = new System.Collections.Generic.List<MetadataProvider>(
                MetadataProviderOrder.Count);
            foreach (var row in MetadataProviderOrder) providers.Add(row.Provider);
            ApplyMetadataProviderOrder(providers);
        }
        foreach (var option in MetadataSourceOptions) option.RefreshLocalizedText();
        foreach (var option in OverviewTranslationModeOptions) option.RefreshLocalizedText();
    }

    public async Task TestConnectionAsync(CancellationToken ct = default)
    {
        if (!TryValidate(_endpointInput, out var uri, out var error))
        {
            ShowFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Endpoint.Invalid.Title", "Invalid"), error ?? Localization.Loc.Get("SettingsPage.Endpoint.InvalidEndpoint.Message", "Invalid endpoint."));
            return;
        }
        IsTesting = true;
        ShowFeedback(InfoBarSeverity.Informational, Localization.Loc.Get("SettingsPage.Endpoint.Testing.Title", "Testing..."), Localization.Loc.Format("SettingsPage.Endpoint.Checking.Message", "Checking {0}.", uri));
        try
        {
            using var http = new HttpClient { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(5) };
            using var response = await http.GetAsync("/echo", ct).ConfigureAwait(true);
            if (response.IsSuccessStatusCode)
            {
                ShowFeedback(InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.Endpoint.Reachable.Title", "Reachable"), Localization.Loc.Format("SettingsPage.Endpoint.Reachable.Message", "TorrServer at {0} responded OK.", uri));
            }
            else
            {
                ShowFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Endpoint.Unreachable.Title", "Unreachable"), Localization.Loc.Format("SettingsPage.Endpoint.HttpStatus.Message", "HTTP {0} {1}.", (int)response.StatusCode, response.ReasonPhrase));
            }
        }
        catch (OperationCanceledException) { ShowFeedback(InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.Endpoint.Cancelled.Title", "Cancelled"), Localization.Loc.Get("SettingsPage.Endpoint.TestCancelled.Message", "Test cancelled.")); throw; }
        catch (Exception ex) { ShowFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Endpoint.Unreachable.Title", "Unreachable"), ex.Message); }
        finally { IsTesting = false; }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (!TryValidate(_endpointInput, out var uri, out var error))
        {
            ShowFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Endpoint.Invalid.Title", "Invalid"), error ?? Localization.Loc.Get("SettingsPage.Endpoint.InvalidEndpoint.Message", "Invalid endpoint."));
            return;
        }
        IsSaving = true;
        try
        {
            await TorrServerEndpointSettings.SetAsync(_store, uri!, ct).ConfigureAwait(true);
            _endpointInput = uri!.ToString();
            RaisePropertyChanged(nameof(EndpointInput));
            ShowFeedback(InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.Endpoint.Saved.Title", "Saved"), Localization.Loc.Get("SettingsPage.Endpoint.Saved.Message", "Endpoint saved. Restart the app to apply."));
        }
        catch (Exception ex)
        {
            // Include inner exception message for diagnostics (JsonException → IOException
            // chains surface the original parse error to the user).
            var msg = ex.InnerException is null ? ex.Message : $"{ex.Message} ({ex.InnerException.Message})";
            ShowFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Endpoint.SaveFailed.Title", "Save failed"), msg);
        }
        finally { IsSaving = false; }
    }

    private void ShowFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackSeverity = severity;
        FeedbackTitle = title;
        FeedbackMessage = message;
        HasFeedback = true;
    }

    /// <summary>
    /// Public surface for code-behind (page handlers) to raise the page-level
    /// InfoBar with a severity / title / message. Mirrors
    /// <see cref="LibraryViewModel.ReportError(string)"/> in shape.
    /// </summary>
    // W09.2: TMDB API-key state. The plaintext key never lives on the VM —
    // the page code-behind reads it from PasswordBox.Password and feeds
    // it directly to ICredentialStore.SetSecretAsync (which DPAPI-encrypts
    // it before persisting). The VM only exposes validation status, busy
    // flags, and computed Can* gates. The key value never round-trips
    // through a public property.
    private MetadataApiKeyValidationResult _tmdbStatus = MetadataApiKeyValidationResult.Unavailable;
    private bool _isTestingTmdb;
    private bool _isSavingTmdb;
    private bool _isConfiguredTmdb;
    // Beta 2: presence flags for the embedded built-in keys. HasApiKey checks
    // presence without decoding values; the embedded data cannot change at
    // runtime, so a one-shot read at composition time is enough.
    private readonly bool _hasBuiltInTmdb;
    private readonly bool _hasBuiltInOmdb;
    private readonly bool _hasBuiltInKinopoisk;
    // W09.2 review-fix: Func<bool> gate. The plaintext TMDB key never lands
    // on the VM; the page code-behind wires this callback in OnPageLoaded
    // to read PasswordBox.Password directly. Cleared in OnPageUnloaded.
    private System.Func<bool>? _isTmdbApiKeyProvided;

    // W09.3: per-provider state for OMDb and Kinopoisk. AniList requires no
    // configuration. Ponytail-minimum: copy the TMDB shape 1:1. Future
    // refactor can extract a ProviderCardState class if a third card lands.
    private MetadataApiKeyValidationResult _omdbStatus = MetadataApiKeyValidationResult.Unavailable;
    private bool _isTestingOmdb;
    private bool _isSavingOmdb;
    private bool _isConfiguredOmdb;
    private System.Func<bool>? _isOmdbApiKeyProvided;

    private MetadataApiKeyValidationResult _kinopoiskStatus = MetadataApiKeyValidationResult.Unavailable;
    private bool _isTestingKinopoisk;
    private bool _isSavingKinopoisk;
    private bool _isConfiguredKinopoisk;
    private System.Func<bool>? _isKinopoiskApiKeyProvided;

    public MetadataApiKeyValidationResult TmdbStatus
    {
        get => _tmdbStatus;
        private set
        {
            _tmdbStatus = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(TmdbStatusVisibility));
            RaisePropertyChanged(nameof(TmdbStatusDisplay));
            RaisePropertyChanged(nameof(TmdbStatusBrush));
        }
    }

    public bool IsTestingTmdb
    {
        get => _isTestingTmdb;
        private set { _isTestingTmdb = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanTestTmdbKey)); RaisePropertyChanged(nameof(CanSaveTmdbKey)); RaisePropertyChanged(nameof(CanClearTmdbKey)); }
    }

    public bool IsSavingTmdb
    {
        get => _isSavingTmdb;
        private set { _isSavingTmdb = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanTestTmdbKey)); RaisePropertyChanged(nameof(CanSaveTmdbKey)); RaisePropertyChanged(nameof(CanClearTmdbKey)); }
    }

    public bool IsConfiguredTmdb
    {
        get => _isConfiguredTmdb;
        private set { _isConfiguredTmdb = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanClearTmdbKey)); RaisePropertyChanged(nameof(TmdbKeyStatusCaption)); RaisePropertyChanged(nameof(MetadataFooterText)); }
    }

    public bool CanTestTmdbKey => !_isTestingTmdb && !_isSavingTmdb
        && _isTmdbApiKeyProvided?.Invoke() == true;
    public bool CanSaveTmdbKey => !_isTestingTmdb && !_isSavingTmdb
        && _isTmdbApiKeyProvided?.Invoke() == true;
    public bool CanClearTmdbKey => !_isTestingTmdb && !_isSavingTmdb && _isConfiguredTmdb;

    // The status indicator is visible only for actionable states; "Valid"
    // and "Unavailable" hide the icon to avoid visual noise (the Save
    // click confirms validity through the InfoBar).
    public Microsoft.UI.Xaml.Visibility TmdbStatusVisibility => _tmdbStatus switch
    {
        MetadataApiKeyValidationResult.Invalid => Microsoft.UI.Xaml.Visibility.Visible,
        MetadataApiKeyValidationResult.RateLimited => Microsoft.UI.Xaml.Visibility.Visible,
        _ => Microsoft.UI.Xaml.Visibility.Collapsed,
    };

    // W09.2 review-fix: localized status text + brush for the inline
    // status row. Resource lookup is deferred to first access so the VM
    // can be constructed during DI bootstrap before Application.Current
    // is fully populated. Falls back to "—" / neutral brush on any error.
    public string TmdbStatusDisplay => ResolveStatusDisplay(_tmdbStatus, "SettingsPage.Tmdb");

    // W09.3: OMDb card state mirrors the TMDB shape (status, busy flags,
    // Can* gates, Func<bool> provider). All access through the VM so the
    // XAML stays one-way bound and can never accidentally carry the
    // plaintext key across the VM boundary.
    public MetadataApiKeyValidationResult OmdbStatus
    {
        get => _omdbStatus;
        private set
        {
            _omdbStatus = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(OmdbStatusVisibility));
            RaisePropertyChanged(nameof(OmdbStatusDisplay));
            RaisePropertyChanged(nameof(OmdbStatusBrush));
        }
    }

    public Microsoft.UI.Xaml.Visibility OmdbStatusVisibility => _omdbStatus switch
    {
        MetadataApiKeyValidationResult.Invalid => Microsoft.UI.Xaml.Visibility.Visible,
        MetadataApiKeyValidationResult.RateLimited => Microsoft.UI.Xaml.Visibility.Visible,
        _ => Microsoft.UI.Xaml.Visibility.Collapsed,
    };

    public string OmdbStatusDisplay => ResolveStatusDisplay(_omdbStatus, "SettingsPage.Omdb");

    public Microsoft.UI.Xaml.Media.Brush OmdbStatusBrush => _omdbStatus switch
    {
        MetadataApiKeyValidationResult.Valid => SafeBrush("SystemFillColorSuccessBrush"),
        MetadataApiKeyValidationResult.RateLimited => SafeBrush("SystemFillColorCautionBrush"),
        MetadataApiKeyValidationResult.Invalid => SafeBrush("SystemFillColorCriticalBrush"),
        _ => SafeBrush("TextFillColorSecondaryBrush"),
    };

    public bool IsTestingOmdb { get => _isTestingOmdb; private set { _isTestingOmdb = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanTestOmdbKey)); RaisePropertyChanged(nameof(CanSaveOmdbKey)); RaisePropertyChanged(nameof(CanClearOmdbKey)); } }
    public bool IsSavingOmdb { get => _isSavingOmdb; private set { _isSavingOmdb = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanTestOmdbKey)); RaisePropertyChanged(nameof(CanSaveOmdbKey)); RaisePropertyChanged(nameof(CanClearOmdbKey)); } }
    public bool IsConfiguredOmdb { get => _isConfiguredOmdb; private set { _isConfiguredOmdb = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanClearOmdbKey)); RaisePropertyChanged(nameof(OmdbKeyStatusCaption)); RaisePropertyChanged(nameof(MetadataFooterText)); } }

    public bool CanTestOmdbKey => !_isTestingOmdb && !_isSavingOmdb && _isOmdbApiKeyProvided?.Invoke() == true;
    public bool CanSaveOmdbKey => !_isTestingOmdb && !_isSavingOmdb && _isOmdbApiKeyProvided?.Invoke() == true;
    public bool CanClearOmdbKey => !_isTestingOmdb && !_isSavingOmdb && _isConfiguredOmdb;

    public MetadataApiKeyValidationResult KinopoiskStatus
    {
        get => _kinopoiskStatus;
        private set
        {
            _kinopoiskStatus = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(KinopoiskStatusVisibility));
            RaisePropertyChanged(nameof(KinopoiskStatusDisplay));
            RaisePropertyChanged(nameof(KinopoiskStatusBrush));
        }
    }

    public Microsoft.UI.Xaml.Visibility KinopoiskStatusVisibility => _kinopoiskStatus switch
    {
        MetadataApiKeyValidationResult.Invalid => Microsoft.UI.Xaml.Visibility.Visible,
        MetadataApiKeyValidationResult.RateLimited => Microsoft.UI.Xaml.Visibility.Visible,
        _ => Microsoft.UI.Xaml.Visibility.Collapsed,
    };

    public string KinopoiskStatusDisplay => ResolveStatusDisplay(_kinopoiskStatus, "SettingsPage.Kinopoisk");

    public Microsoft.UI.Xaml.Media.Brush KinopoiskStatusBrush => _kinopoiskStatus switch
    {
        MetadataApiKeyValidationResult.Valid => SafeBrush("SystemFillColorSuccessBrush"),
        MetadataApiKeyValidationResult.RateLimited => SafeBrush("SystemFillColorCautionBrush"),
        MetadataApiKeyValidationResult.Invalid => SafeBrush("SystemFillColorCriticalBrush"),
        _ => SafeBrush("TextFillColorSecondaryBrush"),
    };

    public bool IsTestingKinopoisk { get => _isTestingKinopoisk; private set { _isTestingKinopoisk = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanTestKinopoiskKey)); RaisePropertyChanged(nameof(CanSaveKinopoiskKey)); RaisePropertyChanged(nameof(CanClearKinopoiskKey)); } }
    public bool IsSavingKinopoisk { get => _isSavingKinopoisk; private set { _isSavingKinopoisk = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanTestKinopoiskKey)); RaisePropertyChanged(nameof(CanSaveKinopoiskKey)); RaisePropertyChanged(nameof(CanClearKinopoiskKey)); } }
    public bool IsConfiguredKinopoisk { get => _isConfiguredKinopoisk; private set { _isConfiguredKinopoisk = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(CanClearKinopoiskKey)); RaisePropertyChanged(nameof(KinopoiskKeyStatusCaption)); RaisePropertyChanged(nameof(MetadataFooterText)); } }

    public bool CanTestKinopoiskKey => !_isTestingKinopoisk && !_isSavingKinopoisk && _isKinopoiskApiKeyProvided?.Invoke() == true;
    public bool CanSaveKinopoiskKey => !_isTestingKinopoisk && !_isSavingKinopoisk && _isKinopoiskApiKeyProvided?.Invoke() == true;
    public bool CanClearKinopoiskKey => !_isTestingKinopoisk && !_isSavingKinopoisk && _isConfiguredKinopoisk;

    // W09.6: one-line status caption shown above each card's password box.
    // Three states: user key present ("Using your key"), built-in fallback
    // ("Using built-in key"), or unconfigured ("No key configured"). English
    // strings; Russian translation is deferred to W11 per
    // WINDOWS_PORTING_PLAN.md:192.
    public string TmdbKeyStatusCaption =>
        IsConfiguredTmdb ? Localization.Loc.Get("SettingsPage.ApiKey.Caption.UsingYourKey", "Using your key")
            : _hasBuiltInTmdb ? Localization.Loc.Get("SettingsPage.ApiKey.Caption.UsingBuiltIn", "Using built-in key")
            : Localization.Loc.Get("SettingsPage.ApiKey.Caption.NotConfigured", "No key configured");

    public string OmdbKeyStatusCaption =>
        IsConfiguredOmdb ? Localization.Loc.Get("SettingsPage.ApiKey.Caption.UsingYourKey", "Using your key")
            : _hasBuiltInOmdb ? Localization.Loc.Get("SettingsPage.ApiKey.Caption.UsingBuiltIn", "Using built-in key")
            : Localization.Loc.Get("SettingsPage.ApiKey.Caption.NotConfigured", "No key configured");

    public string KinopoiskKeyStatusCaption =>
        IsConfiguredKinopoisk ? Localization.Loc.Get("SettingsPage.ApiKey.Caption.UsingYourKey", "Using your key")
            : _hasBuiltInKinopoisk ? Localization.Loc.Get("SettingsPage.ApiKey.Caption.UsingBuiltIn", "Using built-in key")
            : Localization.Loc.Get("SettingsPage.ApiKey.Caption.NotConfigured", "No key configured");

    // W09.3: shared localization + severity helpers. Centralizes the
    // (status → resource key), (status → InfoBar severity), and (status →
    // human message) mapping so each new provider only adds the prefix and
    // resource strings — not a parallel block of switch ladders.
    private static string ResolveStatusDisplay(MetadataApiKeyValidationResult status, string resourcePrefix)
    {
        var key = status switch
        {
            MetadataApiKeyValidationResult.Valid => $"{resourcePrefix}.StatusValid.Text",
            MetadataApiKeyValidationResult.Invalid => $"{resourcePrefix}.StatusInvalid.Text",
            MetadataApiKeyValidationResult.RateLimited => $"{resourcePrefix}.StatusRateLimited.Text",
            _ => $"{resourcePrefix}.StatusUnavailable.Text",
        };
        // W11-rf1: Loc resolves in the active language and tolerates missing
        // keys (the em dash keeps the status line readable).
        return Localization.Loc.Get(key, "—");
    }

    private static Microsoft.UI.Xaml.Controls.InfoBarSeverity StatusToSeverity(MetadataApiKeyValidationResult result) => result switch
    {
        MetadataApiKeyValidationResult.Valid => Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success,
        _ => Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
    };

    private static string StatusToMessage(MetadataApiKeyValidationResult result, string providerName) => result switch
    {
        MetadataApiKeyValidationResult.Valid => Localization.Loc.Format("SettingsPage.ApiKey.Status.Valid", "{0} key is valid.", providerName),
        MetadataApiKeyValidationResult.Invalid => Localization.Loc.Format("SettingsPage.ApiKey.Status.Invalid", "{0} key is invalid.", providerName),
        MetadataApiKeyValidationResult.RateLimited => Localization.Loc.Format("SettingsPage.ApiKey.Status.RateLimited", "{0} rate limit reached. Try again later.", providerName),
        _ => Localization.Loc.Format("SettingsPage.ApiKey.Status.Unreachable", "{0} unreachable. Try again later.", providerName),
    };

    public Microsoft.UI.Xaml.Media.Brush TmdbStatusBrush => _tmdbStatus switch
    {
        MetadataApiKeyValidationResult.Valid => SafeBrush("SystemFillColorSuccessBrush"),
        MetadataApiKeyValidationResult.RateLimited => SafeBrush("SystemFillColorCautionBrush"),
        MetadataApiKeyValidationResult.Invalid => SafeBrush("SystemFillColorCriticalBrush"),
        _ => SafeBrush("TextFillColorSecondaryBrush"),
    };

    // W09.2 review-fix: page wires a callback that reads PasswordBox.Password;
    // the plaintext never enters the VM. Reset on page unload.
    public void SetTmdbApiKeyProvider(System.Func<bool> isApiKeyProvided)
    {
        _isTmdbApiKeyProvided = isApiKeyProvided ?? throw new System.ArgumentNullException(nameof(isApiKeyProvided));
        RaisePropertyChanged(nameof(CanTestTmdbKey));
        RaisePropertyChanged(nameof(CanSaveTmdbKey));
    }

    public void ClearTmdbApiKeyProvider()
    {
        _isTmdbApiKeyProvided = null;
        RaisePropertyChanged(nameof(CanTestTmdbKey));
        RaisePropertyChanged(nameof(CanSaveTmdbKey));
    }

    public void SetOmdbApiKeyProvider(System.Func<bool> isApiKeyProvided)
    {
        _isOmdbApiKeyProvided = isApiKeyProvided ?? throw new System.ArgumentNullException(nameof(isApiKeyProvided));
        RaisePropertyChanged(nameof(CanTestOmdbKey));
        RaisePropertyChanged(nameof(CanSaveOmdbKey));
    }

    public void ClearOmdbApiKeyProvider()
    {
        _isOmdbApiKeyProvided = null;
        RaisePropertyChanged(nameof(CanTestOmdbKey));
        RaisePropertyChanged(nameof(CanSaveOmdbKey));
    }

    public void SetKinopoiskApiKeyProvider(System.Func<bool> isApiKeyProvided)
    {
        _isKinopoiskApiKeyProvided = isApiKeyProvided ?? throw new System.ArgumentNullException(nameof(isApiKeyProvided));
        RaisePropertyChanged(nameof(CanTestKinopoiskKey));
        RaisePropertyChanged(nameof(CanSaveKinopoiskKey));
    }

    public void ClearKinopoiskApiKeyProvider()
    {
        _isKinopoiskApiKeyProvided = null;
        RaisePropertyChanged(nameof(CanTestKinopoiskKey));
        RaisePropertyChanged(nameof(CanSaveKinopoiskKey));
    }

    // W09.2 review-fix: deferred brush lookup. The VM may be built during
    // DI bootstrap before Application.Current.Resources is fully resolved;
    // SafeBrush re-attempts on each access and falls back to the neutral
    // text brush if the keyed brush is missing.
    private static Microsoft.UI.Xaml.Media.Brush SafeBrush(string key)
    {
        try
        {
            var app = Microsoft.UI.Xaml.Application.Current;
            if (app?.Resources.TryGetValue(key, out var v) == true
                && v is Microsoft.UI.Xaml.Media.Brush b)
                return b;
            if (app is not null)
                return (Microsoft.UI.Xaml.Media.Brush)app.Resources["TextFillColorSecondaryBrush"];
        }
        catch { }
        // Last-resort fallback: a freshly-constructed SolidColorBrush is
        // safe to return even if Application.Current is unavailable.
        return new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    // W09.2: validate a candidate TMDB key without persisting it. The
    // plaintext key flows: PasswordBox.Password (page code-behind) -> this
    // method -> IMetadataApiKeyValidator.ValidateAsync. The key never lands
    // on any VM property, never appears in any InfoBar message, never
    // reaches Debug.WriteLine.
    public async Task TestTmdbKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"), Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.PasteBeforeTest", "Paste your TMDB v3 API key before testing."));
            return;
        }
        try
        {
            IsTestingTmdb = true;
            var result = await _apiKeyValidator
                .ValidateAsync(TorrServe.Core.Models.MetadataProvider.Tmdb, apiKey, cancellationToken)
                .ConfigureAwait(true);
            TmdbStatus = result;
            ShowFeedback(StatusToSeverity(result), Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"), StatusToMessage(result, "TMDB"));
        }
        catch (System.OperationCanceledException) { /* swallow */ }
        catch (System.Exception ex)
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.ValidateFailed", "Could not validate {0} key.", "TMDB"));
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] TestTmdbKey failed: {ex.GetType().Name}");
        }
        finally
        {
            IsTestingTmdb = false;
        }
    }

    // W09.2: persist the candidate TMDB key through ICredentialStore
    // (DPAPI-encrypted). Clears the per-provider retry-after entries in
    // LibraryViewModel so a key change takes effect immediately. Never
    // echoes the key into InfoBar / logs.
    public async Task SaveTmdbKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"), Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.PasteBeforeSave", "Paste your TMDB v3 API key before saving."));
            return;
        }
        try
        {
            IsSavingTmdb = true;
            await _credentialStore
                .SetSecretAsync(TorrServe.Windows.Settings.TmdbSettings.Key, apiKey, cancellationToken)
                .ConfigureAwait(true);
            IsConfiguredTmdb = true;
            _libraryViewModel.MetadataConfigurationChanged(TorrServe.Core.Models.MetadataProvider.Tmdb);
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"), Localization.Loc.Get("SettingsPage.ApiKey.Feedback.Saved", "Saved."));
        }
        catch (System.OperationCanceledException) { /* swallow */ }
        catch (System.InvalidOperationException)
        {
            // DpapiCredentialStore throws InvalidOperationException on
            // CryptographicException — surface a fixed message, never the
            // inner ex.
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.ProtectFailed", "Could not protect {0} key (Windows DPAPI unavailable).", "TMDB"));
        }
        catch (System.Exception ex)
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.SaveFailed", "Could not save {0} key.", "TMDB"));
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveTmdbKey failed: {ex.GetType().Name}");
        }
        finally
        {
            IsSavingTmdb = false;
        }
    }

    public async Task ClearTmdbKeyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            IsSavingTmdb = true;
            await _credentialStore
                .RemoveSecretAsync(TorrServe.Windows.Settings.TmdbSettings.Key, cancellationToken)
                .ConfigureAwait(true);
            IsConfiguredTmdb = false;
            TmdbStatus = MetadataApiKeyValidationResult.Unavailable;
            _libraryViewModel.MetadataConfigurationChanged(TorrServe.Core.Models.MetadataProvider.Tmdb);
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"), Localization.Loc.Get("SettingsPage.ApiKey.Feedback.Cleared", "Cleared."));
        }
        catch (System.OperationCanceledException) { /* swallow */ }
        catch (System.Exception ex)
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Tmdb.Title", "TMDB key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.ClearFailed", "Could not clear {0} key.", "TMDB"));
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] ClearTmdbKey failed: {ex.GetType().Name}");
        }
        finally
        {
            IsSavingTmdb = false;
        }
    }

    public async Task TestOmdbKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"), Localization.Loc.Get("SettingsPage.ApiKey.Omdb.PasteBeforeTest", "Paste your OMDb API key before testing."));
            return;
        }
        try
        {
            IsTestingOmdb = true;
            var result = await _apiKeyValidator.ValidateAsync(TorrServe.Core.Models.MetadataProvider.Omdb, apiKey, cancellationToken).ConfigureAwait(true);
            OmdbStatus = result;
            ShowFeedback(StatusToSeverity(result), Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"), StatusToMessage(result, "OMDb"));
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.ValidateFailed", "Could not validate {0} key.", "OMDb"));
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] TestOmdbKey failed: {ex.GetType().Name}");
        }
        finally { IsTestingOmdb = false; }
    }

    public async Task SaveOmdbKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"), Localization.Loc.Get("SettingsPage.ApiKey.Omdb.PasteBeforeSave", "Paste your OMDb API key before saving."));
            return;
        }
        try
        {
            IsSavingOmdb = true;
            await _credentialStore.SetSecretAsync(TorrServe.Windows.Settings.OmdbSettings.Key, apiKey, cancellationToken).ConfigureAwait(true);
            IsConfiguredOmdb = true;
            _libraryViewModel.MetadataConfigurationChanged(TorrServe.Core.Models.MetadataProvider.Omdb);
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"), Localization.Loc.Get("SettingsPage.ApiKey.Feedback.Saved", "Saved."));
        }
        catch (System.OperationCanceledException) { }
        catch (System.InvalidOperationException) { ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.ProtectFailed", "Could not protect {0} key (Windows DPAPI unavailable).", "OMDb")); }
        catch (System.Exception ex) { ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.SaveFailed", "Could not save {0} key.", "OMDb")); System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveOmdbKey failed: {ex.GetType().Name}"); }
        finally { IsSavingOmdb = false; }
    }

    public async Task ClearOmdbKeyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            IsSavingOmdb = true;
            await _credentialStore.RemoveSecretAsync(TorrServe.Windows.Settings.OmdbSettings.Key, cancellationToken).ConfigureAwait(false);
            IsConfiguredOmdb = false;
            OmdbStatus = MetadataApiKeyValidationResult.Unavailable;
            _libraryViewModel.MetadataConfigurationChanged(TorrServe.Core.Models.MetadataProvider.Omdb);
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"), Localization.Loc.Get("SettingsPage.ApiKey.Feedback.Cleared", "Cleared."));
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex) { ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Omdb.Title", "OMDb key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.ClearFailed", "Could not clear {0} key.", "OMDb")); System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] ClearOmdbKey failed: {ex.GetType().Name}"); }
        finally { IsSavingOmdb = false; }
    }

    public async Task TestKinopoiskKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"), Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.PasteBeforeTest", "Paste your Kinopoisk API key before testing."));
            return;
        }
        try
        {
            IsTestingKinopoisk = true;
            var result = await _apiKeyValidator.ValidateAsync(TorrServe.Core.Models.MetadataProvider.Kinopoisk, apiKey, cancellationToken).ConfigureAwait(true);
            KinopoiskStatus = result;
            ShowFeedback(StatusToSeverity(result), Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"), StatusToMessage(result, "Kinopoisk"));
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.ValidateFailed", "Could not validate {0} key.", "Kinopoisk"));
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] TestKinopoiskKey failed: {ex.GetType().Name}");
        }
        finally { IsTestingKinopoisk = false; }
    }

    public async Task SaveKinopoiskKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"), Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.PasteBeforeSave", "Paste your Kinopoisk API key before saving."));
            return;
        }
        try
        {
            IsSavingKinopoisk = true;
            await _credentialStore.SetSecretAsync(TorrServe.Windows.Settings.KinopoiskSettings.Key, apiKey, cancellationToken).ConfigureAwait(true);
            IsConfiguredKinopoisk = true;
            _libraryViewModel.MetadataConfigurationChanged(TorrServe.Core.Models.MetadataProvider.Kinopoisk);
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"), Localization.Loc.Get("SettingsPage.ApiKey.Feedback.Saved", "Saved."));
        }
        catch (System.OperationCanceledException) { }
        catch (System.InvalidOperationException) { ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.ProtectFailed", "Could not protect {0} key (Windows DPAPI unavailable).", "Kinopoisk")); }
        catch (System.Exception ex) { ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.SaveFailed", "Could not save {0} key.", "Kinopoisk")); System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveKinopoiskKey failed: {ex.GetType().Name}"); }
        finally { IsSavingKinopoisk = false; }
    }

    public async Task ClearKinopoiskKeyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            IsSavingKinopoisk = true;
            await _credentialStore.RemoveSecretAsync(TorrServe.Windows.Settings.KinopoiskSettings.Key, cancellationToken).ConfigureAwait(false);
            IsConfiguredKinopoisk = false;
            KinopoiskStatus = MetadataApiKeyValidationResult.Unavailable;
            _libraryViewModel.MetadataConfigurationChanged(TorrServe.Core.Models.MetadataProvider.Kinopoisk);
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"), Localization.Loc.Get("SettingsPage.ApiKey.Feedback.Cleared", "Cleared."));
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex) { ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.ApiKey.Kinopoisk.Title", "Kinopoisk key"), Localization.Loc.Format("SettingsPage.ApiKey.Feedback.ClearFailed", "Could not clear {0} key.", "Kinopoisk")); System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] ClearKinopoiskKey failed: {ex.GetType().Name}"); }
        finally { IsSavingKinopoisk = false; }
    }

    public void ReportFeedback(InfoBarSeverity severity, string title, string message)
        => ShowFeedback(severity, title, message);

    // W10.29-rf7: the page collapses the feedback InfoBar row when HasFeedback is
    // false, so dismissing the bar must clear the flag or the row keeps its margin.
    public void DismissFeedback() => HasFeedback = false;

    // W07.6: status of the per-user shell handler registration (W07.5).
    // Updated from SettingsPage.xaml.cs OnRegister/OnUnregisterHandlerClick.
    // The string is what the user sees on the Default-handler card and is
    // intentionally honest: it shows the resolved EXE path on success,
    // "(not registered)" when the user has not opted in, and any failure
    // reason on a Save-state failure. Never claims a UserChoice change.
    private string? _handlerStatus;
    public string? HandlerStatus
    {
        get => _handlerStatus ?? Localization.Loc.Get("SettingsPage.Handler.Status.NotRegistered", "(not registered)");
        set
        {
            if (_handlerStatus == value) return;
            _handlerStatus = value;
            RaisePropertyChanged();
        }
    }

    // W09.5: metadata-wide preferences the Library VM reads on every
    // snapshot. Persisted via IAppSettingsStore under the keys declared in
    // MetadataSettings (en-US/ru-RU for language, bool for AniList toggle).
    // On change the VM writes through and calls
    // _libraryViewModel.MetadataConfigurationChanged() so the next snapshot
    // re-runs the fan-out against the new configuration (mirrors Swift's
    // restartMetadataResolution at LibraryViewModel.swift:218-234).
    private string _metadataLanguage = TorrServe.Windows.Settings.MetadataSettings.DefaultLanguage;
    public string MetadataLanguage
    {
        get => _metadataLanguage;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? TorrServe.Windows.Settings.MetadataSettings.DefaultLanguage : value.Trim();
            if (_metadataLanguage == normalized) return;
            _metadataLanguage = normalized;
            RaisePropertyChanged();
            _ = SaveMetadataLanguageAsync(normalized);
        }
    }

    public System.Collections.Generic.IReadOnlyList<string> AvailableMetadataLanguages { get; } =
        new[] { "en-US", "ru-RU" };

    private bool _isAniListEnabled = TorrServe.Windows.Settings.MetadataSettings.DefaultAniListEnabled;
    public bool IsAniListEnabled
    {
        get => _isAniListEnabled;
        set
        {
            if (_isAniListEnabled == value) return;
            _isAniListEnabled = value;
            RaisePropertyChanged();
            _ = SaveAniListEnabledAsync(value);
        }
    }

    // W09.5: load the persisted metadata preferences on Settings page mount.
    // Mirrors the LoadPlayerPathAsync pattern at the bottom of OnPageLoaded.
    // A failure leaves the defaults in place (matches Swift: missing keys
    // default to en-US and aniListEnabled=true).
    public async System.Threading.Tasks.Task LoadMetadataPreferencesAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        try
        {
            _metadataLanguage = await TorrServe.Windows.Settings.MetadataSettings
                .GetLanguageAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            RaisePropertyChanged(nameof(MetadataLanguage));
        }
        catch
        {
            // Keep the in-code default on read failure.
        }
        try
        {
            _isAniListEnabled = await TorrServe.Windows.Settings.MetadataSettings
                .GetAniListEnabledAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            RaisePropertyChanged(nameof(IsAniListEnabled));
        }
        catch
        {
            // Keep the in-code default on read failure.
        }
        // W09.9: source mode + combined order. Set the backing field directly so
        // a load does not re-persist or bump the Library revision.
        try
        {
            var mode = await TorrServe.Windows.Settings.MetadataSettings
                .GetSourceModeAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            _selectedMetadataSource = FindMetadataSourceOption(mode);
            RaisePropertyChanged(nameof(SelectedMetadataSource));
            RaisePropertyChanged(nameof(IsCombinedMetadataSource));
            RaisePropertyChanged(nameof(IsMetadataSourceDisabled));
            RaisePropertyChanged(nameof(MetadataSourceSectionsVisibility));
            RaisePropertyChanged(nameof(MetadataFooterText));
        }
        catch
        {
            // Keep the in-code default on read failure.
        }
        try
        {
            ApplyMetadataProviderOrder(await TorrServe.Windows.Settings.MetadataSettings
                .GetProviderOrderAsync(_store, cancellationToken)
                .ConfigureAwait(true));
        }
        catch
        {
            // Fall back to the macOS default order so the panel is never empty.
            ApplyMetadataProviderOrder(TorrServe.Windows.Settings.MetadataSettings.OrderCandidates);
        }
        try
        {
            var translationMode = await TorrServe.Windows.Settings.MetadataSettings
                .GetOverviewTranslationModeAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            _selectedOverviewTranslationMode = FindOverviewTranslationModeOption(translationMode);
            RaisePropertyChanged(nameof(SelectedOverviewTranslationMode));
        }
        catch
        {
            // Keep the in-code default on read failure.
        }
    }

    private async System.Threading.Tasks.Task SaveMetadataLanguageAsync(string language)
    {
        try
        {
            await TorrServe.Windows.Settings.MetadataSettings
                .SetLanguageAsync(_store, language)
                .ConfigureAwait(false);
            _libraryViewModel.MetadataConfigurationChanged();
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveMetadataLanguage failed: {ex.GetType().Name}");
        }
    }

    private async System.Threading.Tasks.Task SaveAniListEnabledAsync(bool enabled)
    {
        try
        {
            await TorrServe.Windows.Settings.MetadataSettings
                .SetAniListEnabledAsync(_store, enabled)
                .ConfigureAwait(false);
            _libraryViewModel.MetadataConfigurationChanged();
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveAniListEnabled failed: {ex.GetType().Name}");
        }
    }

    // W09.10: the Playback category writes PlayerSettings; the Library
    // detail-pane player button reads the same store through the singleton
    // LibraryViewModel, so refresh it here or its label stays stale until the
    // next app start.
    public System.Threading.Tasks.Task RefreshLibraryPlayerAsync()
        => _libraryViewModel.RefreshActivePlayerAsync();

    // W09.9: metadata source mode + combined lookup order. macOS keeps these in
    // MetadataProviderSettings (MetadataSettingsStore.swift:59-92): the mode
    // decides which providers may run, and the order only matters in Combined.
    // Both are read back by MetadataSettings.GetResolutionProvidersAsync, so a
    // change here reaches the next Library snapshot through the same
    // MetadataConfigurationChanged fan-out as the language/AniList rows.
    // Order matters here: the options array is a static field initializer and
    // must exist before the properties below read it.
    private static readonly MetadataSourceOption[] MetadataSourceOptions =
    {
        new(MetadataSourceMode.Disabled,
            MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Disabled.Text", "Off")),
        new(MetadataSourceMode.Omdb,
            MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Omdb.Text", "OMDb")),
        new(MetadataSourceMode.Kinopoisk,
            MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Kinopoisk.Text", "Kinopoisk")),
        new(MetadataSourceMode.Tmdb,
            MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Tmdb.Text", "TMDB")),
        new(MetadataSourceMode.Combined,
            MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Combined.Text", "Combined")),
    };

    // Instance member because x:Bind reaches it through ViewModel.
    public System.Collections.Generic.IReadOnlyList<MetadataSourceOption> AvailableMetadataSources
        => MetadataSourceOptions;

    private MetadataSourceOption _selectedMetadataSource =
        FindMetadataSourceOption(TorrServe.Windows.Settings.MetadataSettings.DefaultSourceMode);

    private static MetadataSourceOption FindMetadataSourceOption(MetadataSourceMode mode)
    {
        foreach (var option in MetadataSourceOptions)
        {
            if (option.Mode == mode) return option;
        }
        return MetadataSourceOptions[0];
    }

    public MetadataSourceOption SelectedMetadataSource
    {
        get => _selectedMetadataSource;
        set
        {
            if (value is null || ReferenceEquals(value, _selectedMetadataSource)) return;
            _selectedMetadataSource = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsCombinedMetadataSource));
            RaisePropertyChanged(nameof(IsMetadataSourceDisabled));
            RaisePropertyChanged(nameof(MetadataSourceSectionsVisibility));
            RaisePropertyChanged(nameof(MetadataFooterText));
            _ = SaveMetadataSourceAsync(value.Mode);
        }
    }

    /// <summary>Drives the visibility of the lookup-order panel.</summary>
    public bool IsCombinedMetadataSource => _selectedMetadataSource.Mode == MetadataSourceMode.Combined;

    /// <summary>W12: macOS hides the Anime section (SettingsView.swift:108) and the provider cards when metadata is Off.</summary>
    public bool IsMetadataSourceDisabled => _selectedMetadataSource.Mode == MetadataSourceMode.Disabled;

    public Microsoft.UI.Xaml.Visibility MetadataSourceSectionsVisibility =>
        IsMetadataSourceDisabled ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>
    /// Footer of the Metadata section. Off keeps stored cards and stops
    /// lookups; otherwise the personal key takes precedence over the built-in
    /// key, with the built-in key as the fallback.
    /// </summary>
    public string MetadataFooterText
    {
        get
        {
            if (IsMetadataSourceDisabled)
            {
                return Localization.Loc.Get(
                    "SettingsPage.Metadata.Footer.Disabled",
                    "New metadata is not fetched. Previously loaded cards are kept.");
            }
            return Localization.Loc.Get(
                "SettingsPage.Metadata.Footer.Keys",
                "Your saved keys are used first; a missing, empty, or cleared key falls back to the built-in key. Keys are stored locally and used only to fetch posters and descriptions.");
        }
    }

    // W12: overview translation mode (macOS SettingsView.swift:655-668).
    private static readonly OverviewTranslationModeOption[] OverviewTranslationModeOptions =
    {
        new(OverviewTranslationMode.Automatic,
            MetadataOrderStrings.Get("SettingsPage.Metadata.OverviewTranslation.ComboAutomatic.Text", "Automatic")),
        new(OverviewTranslationMode.Original,
            MetadataOrderStrings.Get("SettingsPage.Metadata.OverviewTranslation.ComboOriginal.Text", "Original")),
    };

    public System.Collections.Generic.IReadOnlyList<OverviewTranslationModeOption> AvailableOverviewTranslationModes
        => OverviewTranslationModeOptions;

    private OverviewTranslationModeOption _selectedOverviewTranslationMode =
        FindOverviewTranslationModeOption(TorrServe.Windows.Settings.MetadataSettings.DefaultOverviewTranslationMode);

    private static OverviewTranslationModeOption FindOverviewTranslationModeOption(OverviewTranslationMode mode)
    {
        foreach (var option in OverviewTranslationModeOptions)
        {
            if (option.Mode == mode) return option;
        }
        return OverviewTranslationModeOptions[0];
    }

    public OverviewTranslationModeOption SelectedOverviewTranslationMode
    {
        get => _selectedOverviewTranslationMode;
        set
        {
            if (value is null || ReferenceEquals(value, _selectedOverviewTranslationMode)) return;
            _selectedOverviewTranslationMode = value;
            RaisePropertyChanged();
            _ = SaveOverviewTranslationModeAsync(value.Mode);
        }
    }

    private async System.Threading.Tasks.Task SaveOverviewTranslationModeAsync(OverviewTranslationMode mode)
    {
        try
        {
            await TorrServe.Windows.Settings.MetadataSettings
                .SetOverviewTranslationModeAsync(_store, mode)
                .ConfigureAwait(false);
            _libraryViewModel.OverviewTranslationModeChanged(mode);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveOverviewTranslationMode failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Combined lookup order, always a permutation of
    /// <see cref="MetadataSettings.OrderCandidates"/> (macOS normalizedOrder
    /// fills in what a stored value is missing).
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<MetadataProviderOrderItem> MetadataProviderOrder { get; } = new();

    /// <summary>
    /// W12-metadata-order: shared commit path for the chip strip drag drop and
    /// the Alt+Left/Right reorders. The strip already moved the items in
    /// <see cref="MetadataProviderOrder"/>; MetadataSettings normalizes on save.
    /// </summary>
    public void CommitMetadataProviderOrder()
    {
        var current = new System.Collections.Generic.List<MetadataProvider>(MetadataProviderOrder.Count);
        foreach (var row in MetadataProviderOrder) current.Add(row.Provider);
        _ = SaveMetadataProviderOrderAsync(current);
    }

    private void ApplyMetadataProviderOrder(System.Collections.Generic.IEnumerable<MetadataProvider> order)
    {
        MetadataProviderOrder.Clear();
        foreach (var provider in TorrServe.Windows.Settings.MetadataSettings.NormalizeOrder(order))
        {
            MetadataProviderOrder.Add(new MetadataProviderOrderItem(
                provider, MetadataProviderDisplayName(provider)));
        }
    }

    private static string MetadataProviderDisplayName(MetadataProvider provider) => provider switch
    {
        MetadataProvider.Omdb => MetadataOrderStrings.Get("SettingsPage.Metadata.Provider.Omdb.Text", "OMDb"),
        MetadataProvider.Kinopoisk => MetadataOrderStrings.Get("SettingsPage.Metadata.Provider.Kinopoisk.Text", "Kinopoisk"),
        MetadataProvider.Tmdb => MetadataOrderStrings.Get("SettingsPage.Metadata.Provider.Tmdb.Text", "TMDB"),
        MetadataProvider.Anilist => MetadataOrderStrings.Get("SettingsPage.Metadata.Provider.Anilist.Text", "AniList"),
        _ => provider.ToString(),
    };

    private async System.Threading.Tasks.Task SaveMetadataSourceAsync(MetadataSourceMode mode)
    {
        try
        {
            await TorrServe.Windows.Settings.MetadataSettings
                .SetSourceModeAsync(_store, mode)
                .ConfigureAwait(false);
            _libraryViewModel.MetadataConfigurationChanged();
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveMetadataSource failed: {ex.GetType().Name}");
        }
    }

    private async System.Threading.Tasks.Task SaveMetadataProviderOrderAsync(
        System.Collections.Generic.IReadOnlyList<MetadataProvider> order)
    {
        try
        {
            await TorrServe.Windows.Settings.MetadataSettings
                .SetProviderOrderAsync(_store, order)
                .ConfigureAwait(false);
            _libraryViewModel.MetadataConfigurationChanged();
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveMetadataProviderOrder failed: {ex.GetType().Name}");
        }
    }

    // W09.7: General tab startup preferences, macOS parity with the
    // launchAtLogin / autoStartServer rows in SettingsView.swift:120-141.
    // Only auto-start has a settings-file value; launch-at-sign-in state is
    // the HKCU Run entry itself (see StartupRegistration), so its setter
    // writes the registry and reverts on refusal instead of persisting a
    // second copy that could disagree with Windows.
    private bool _autoStartServerOnLaunch = TorrServe.Windows.Settings.AppBehaviorSettings.DefaultAutoStartServer;
    public bool AutoStartServerOnLaunch
    {
        get => _autoStartServerOnLaunch;
        set
        {
            if (_autoStartServerOnLaunch == value) return;
            _autoStartServerOnLaunch = value;
            RaisePropertyChanged();
            _ = SaveAutoStartServerAsync(value);
        }
    }

    private bool _launchAtLogin;
    public bool LaunchAtLogin
    {
        get => _launchAtLogin;
        set
        {
            if (_launchAtLogin == value) return;
            var applied = value
                ? TorrServe.Windows.Services.StartupRegistration.Enable()
                : TorrServe.Windows.Services.StartupRegistration.Disable();
            if (!applied)
            {
                // Re-raise so the rendered switch snaps back to the state
                // Windows actually kept; never report a success we did not get.
                RaisePropertyChanged();
                ShowFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                    Localization.Loc.Get("SettingsPage.Startup.LaunchAtLogin.Feedback.Title", "Launch at sign-in"),
                    Localization.Loc.Get("SettingsPage.Startup.LaunchAtLogin.Feedback.Failed", "Windows did not accept the startup entry change."));
                return;
            }

            _launchAtLogin = value;
            RaisePropertyChanged();
            ShowFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success,
                Localization.Loc.Get("SettingsPage.Startup.LaunchAtLogin.Feedback.Title", "Launch at sign-in"),
                value
                    ? Localization.Loc.Get("SettingsPage.Startup.LaunchAtLogin.Feedback.Enabled", "TorrServe NT will open when you sign in to Windows.")
                    : Localization.Loc.Get("SettingsPage.Startup.LaunchAtLogin.Feedback.Disabled", "The startup entry was removed."));
        }
    }

    /// <summary>
    /// Loads both General-tab startup toggles on Settings mount. Mirrors
    /// LoadMetadataPreferencesAsync: a read failure keeps the in-code default.
    /// </summary>
    public async System.Threading.Tasks.Task LoadBehaviorPreferencesAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        try
        {
            _autoStartServerOnLaunch = await TorrServe.Windows.Settings.AppBehaviorSettings
                .GetAutoStartServerAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            RaisePropertyChanged(nameof(AutoStartServerOnLaunch));
        }
        catch
        {
            // Keep the in-code default on read failure.
        }

        _launchAtLogin = TorrServe.Windows.Services.StartupRegistration.IsEnabled();
        RaisePropertyChanged(nameof(LaunchAtLogin));
    }

    private async System.Threading.Tasks.Task SaveAutoStartServerAsync(bool enabled)
    {
        try
        {
            await TorrServe.Windows.Settings.AppBehaviorSettings
                .SetAutoStartServerAsync(_store, enabled)
                .ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveAutoStartServer failed: {ex.GetType().Name}");
        }
    }

    // W09.12: General tab notifications, macOS parity with the Notifications /
    // Events cards in SettingsView.swift:158-197. The master switch defaults
    // off; sound and all six events default on. Every change persists through
    // IAppSettingsStore and pushes the full preference set to the dispatcher.
    private bool _notificationsEnabled = TorrServe.Windows.Settings.AppNotificationPreferences.Default.Enabled;
    private bool _notificationPlaysSound = TorrServe.Windows.Settings.AppNotificationPreferences.Default.PlaysSound;
    private bool _notifyOfflineDownloadCompleted = TorrServe.Windows.Settings.AppNotificationPreferences.Default.OfflineDownloadCompleted;
    private bool _notifyOfflineDownloadFailed = TorrServe.Windows.Settings.AppNotificationPreferences.Default.OfflineDownloadFailed;
    private bool _notifyServerStarted = TorrServe.Windows.Settings.AppNotificationPreferences.Default.ServerStarted;
    private bool _notifyServerStopped = TorrServe.Windows.Settings.AppNotificationPreferences.Default.ServerStopped;
    private bool _notifyCriticalError = TorrServe.Windows.Settings.AppNotificationPreferences.Default.CriticalError;
    private bool _notifyTorrServerUpdated = TorrServe.Windows.Settings.AppNotificationPreferences.Default.TorrServerUpdated;
    private string _notificationPermissionText =
        Localization.Loc.Get("SettingsPage.Notifications.Permission.Unsupported", "This build cannot read Windows notification permission. Check Windows notification settings.");

    public bool NotificationsEnabled
    {
        get => _notificationsEnabled;
        set => SetNotificationPreference(
            ref _notificationsEnabled, value, nameof(NotificationsEnabled),
            TorrServe.Windows.Settings.AppNotificationPreferences.EnabledKey);
    }

    public bool NotificationPlaysSound
    {
        get => _notificationPlaysSound;
        set => SetNotificationPreference(
            ref _notificationPlaysSound, value, nameof(NotificationPlaysSound),
            TorrServe.Windows.Settings.AppNotificationPreferences.PlaysSoundKey);
    }

    public bool NotifyOfflineDownloadCompleted
    {
        get => _notifyOfflineDownloadCompleted;
        set => SetNotificationPreference(
            ref _notifyOfflineDownloadCompleted, value, nameof(NotifyOfflineDownloadCompleted),
            TorrServe.Windows.Settings.AppNotificationPreferences.OfflineDownloadCompletedKey);
    }

    public bool NotifyOfflineDownloadFailed
    {
        get => _notifyOfflineDownloadFailed;
        set => SetNotificationPreference(
            ref _notifyOfflineDownloadFailed, value, nameof(NotifyOfflineDownloadFailed),
            TorrServe.Windows.Settings.AppNotificationPreferences.OfflineDownloadFailedKey);
    }

    public bool NotifyServerStarted
    {
        get => _notifyServerStarted;
        set => SetNotificationPreference(
            ref _notifyServerStarted, value, nameof(NotifyServerStarted),
            TorrServe.Windows.Settings.AppNotificationPreferences.ServerStartedKey);
    }

    public bool NotifyServerStopped
    {
        get => _notifyServerStopped;
        set => SetNotificationPreference(
            ref _notifyServerStopped, value, nameof(NotifyServerStopped),
            TorrServe.Windows.Settings.AppNotificationPreferences.ServerStoppedKey);
    }

    public bool NotifyCriticalError
    {
        get => _notifyCriticalError;
        set => SetNotificationPreference(
            ref _notifyCriticalError, value, nameof(NotifyCriticalError),
            TorrServe.Windows.Settings.AppNotificationPreferences.CriticalErrorKey);
    }

    public bool NotifyTorrServerUpdated
    {
        get => _notifyTorrServerUpdated;
        set => SetNotificationPreference(
            ref _notifyTorrServerUpdated, value, nameof(NotifyTorrServerUpdated),
            TorrServe.Windows.Settings.AppNotificationPreferences.TorrServerUpdatedKey);
    }

    /// <summary>Windows per-app notification permission, read on demand.</summary>
    public string NotificationPermissionText => _notificationPermissionText;

    public async System.Threading.Tasks.Task LoadNotificationPreferencesAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        var prefs = await TorrServe.Windows.Settings.AppNotificationPreferences
            .LoadAsync(_store, cancellationToken)
            .ConfigureAwait(true);
        _notificationsEnabled = prefs.Enabled;
        _notificationPlaysSound = prefs.PlaysSound;
        _notifyOfflineDownloadCompleted = prefs.OfflineDownloadCompleted;
        _notifyOfflineDownloadFailed = prefs.OfflineDownloadFailed;
        _notifyServerStarted = prefs.ServerStarted;
        _notifyServerStopped = prefs.ServerStopped;
        _notifyCriticalError = prefs.CriticalError;
        _notifyTorrServerUpdated = prefs.TorrServerUpdated;
        _notificationDispatcher?.UpdatePreferences(prefs);
        RaisePropertyChanged(nameof(NotificationsEnabled));
        RaisePropertyChanged(nameof(NotificationPlaysSound));
        RaisePropertyChanged(nameof(NotifyOfflineDownloadCompleted));
        RaisePropertyChanged(nameof(NotifyOfflineDownloadFailed));
        RaisePropertyChanged(nameof(NotifyServerStarted));
        RaisePropertyChanged(nameof(NotifyServerStopped));
        RaisePropertyChanged(nameof(NotifyCriticalError));
        RaisePropertyChanged(nameof(NotifyTorrServerUpdated));
        RefreshNotificationPermission();
    }

    public void RefreshNotificationPermission()
    {
        var state = _notificationDispatcher?.GetPermissionState()
            ?? TorrServe.Windows.Services.AppNotifications.NotificationPermissionState.Unsupported;
        var text = state switch
        {
            TorrServe.Windows.Services.AppNotifications.NotificationPermissionState.Enabled =>
                Localization.Loc.Get("SettingsPage.Notifications.Permission.Enabled", "Windows reports notifications are enabled for TorrServe NT. Banners may still be hidden by Do Not Disturb or Focus."),
            TorrServe.Windows.Services.AppNotifications.NotificationPermissionState.DisabledForApplication =>
                Localization.Loc.Get("SettingsPage.Notifications.Permission.DisabledForApp", "Notifications are turned off for TorrServe NT in Windows Settings."),
            TorrServe.Windows.Services.AppNotifications.NotificationPermissionState.DisabledForUser =>
                Localization.Loc.Get("SettingsPage.Notifications.Permission.DisabledForUser", "Notifications are turned off for your Windows user in Windows Settings."),
            TorrServe.Windows.Services.AppNotifications.NotificationPermissionState.DisabledByGroupPolicy =>
                Localization.Loc.Get("SettingsPage.Notifications.Permission.DisabledByGroupPolicy", "Notifications are disabled by group policy."),
            TorrServe.Windows.Services.AppNotifications.NotificationPermissionState.DisabledByManifest =>
                Localization.Loc.Get("SettingsPage.Notifications.Permission.DisabledByManifest", "Notifications are disabled by the app manifest."),
            _ => Localization.Loc.Get("SettingsPage.Notifications.Permission.Unsupported", "This build cannot read Windows notification permission. Check Windows notification settings."),
        };
        if (_notificationPermissionText == text) return;
        _notificationPermissionText = text;
        RaisePropertyChanged(nameof(NotificationPermissionText));
    }

    private void SetNotificationPreference(ref bool field, bool value, string propertyName, string key)
    {
        if (field == value) return;
        field = value;
        RaisePropertyChanged(propertyName);
        _ = SaveNotificationPreferenceAsync(key, value);
        _notificationDispatcher?.UpdatePreferences(new TorrServe.Windows.Settings.AppNotificationPreferences(
            _notificationsEnabled,
            _notificationPlaysSound,
            _notifyOfflineDownloadCompleted,
            _notifyOfflineDownloadFailed,
            _notifyServerStarted,
            _notifyServerStopped,
            _notifyCriticalError,
            _notifyTorrServerUpdated));
    }

    private async System.Threading.Tasks.Task SaveNotificationPreferenceAsync(string key, bool value)
    {
        try
        {
            await _store.SetAsync<bool>(key, value).ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveNotification {key} failed: {ex.GetType().Name}");
        }
    }

    // W09.8: Settings -> Interface & Search section visibility. macOS
    // counterpart is MainWindowModel.jackettEnabled / showsOfflineSection
    // (MainWindowModel.swift:127-128), written by setJackettEnabled /
    // setShowsOfflineSection (AppDelegate+Actions.swift:522-539), which
    // persist to UserDefaults and then redirect off the page being hidden.
    private bool _showSearchSection = TorrServe.Windows.Settings.NavigationSettings.DefaultShowSearch;
    public bool ShowSearchSection
    {
        get => _showSearchSection;
        set
        {
            if (_showSearchSection == value) return;
            _showSearchSection = value;
            RaisePropertyChanged();
            _ = SaveShowSearchAsync(value);
            NavigationVisibilityChanged?.Invoke(this, System.EventArgs.Empty);
        }
    }

    private bool _showOfflineSection = TorrServe.Windows.Settings.NavigationSettings.DefaultShowOffline;
    public bool ShowOfflineSection
    {
        get => _showOfflineSection;
        set
        {
            if (_showOfflineSection == value) return;
            _showOfflineSection = value;
            RaisePropertyChanged();
            _ = SaveShowOfflineAsync(value);
            NavigationVisibilityChanged?.Invoke(this, System.EventArgs.Empty);
        }
    }

    /// <summary>
    /// Raised after either visibility toggle changes and once at the end of
    /// <see cref="LoadNavigationPreferencesAsync"/>. The shell owns the
    /// NavigationView, so it re-applies item visibility and redirects off a
    /// page whose entry was just hidden.
    /// </summary>
    public event System.EventHandler? NavigationVisibilityChanged;

    /// <summary>
    /// Reads both sidebar visibility preferences on Settings mount. Mirrors
    /// <see cref="LoadBehaviorPreferencesAsync"/>: a read failure keeps the
    /// in-code defaults.
    /// </summary>
    public async System.Threading.Tasks.Task LoadNavigationPreferencesAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        try
        {
            _showSearchSection = await TorrServe.Windows.Settings.NavigationSettings
                .GetShowSearchAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            RaisePropertyChanged(nameof(ShowSearchSection));

            _showOfflineSection = await TorrServe.Windows.Settings.NavigationSettings
                .GetShowOfflineAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            RaisePropertyChanged(nameof(ShowOfflineSection));
        }
        catch
        {
            // Keep the in-code defaults on read failure.
        }

        NavigationVisibilityChanged?.Invoke(this, System.EventArgs.Empty);
    }

    private async System.Threading.Tasks.Task SaveShowSearchAsync(bool visible)
    {
        try
        {
            await TorrServe.Windows.Settings.NavigationSettings
                .SetShowSearchAsync(_store, visible)
                .ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveShowSearch failed: {ex.GetType().Name}");
        }
    }

    private async System.Threading.Tasks.Task SaveShowOfflineAsync(bool visible)
    {
        try
        {
            await TorrServe.Windows.Settings.NavigationSettings
                .SetShowOfflineAsync(_store, visible)
                .ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveShowOffline failed: {ex.GetType().Name}");
        }
    }

    // W10.28: Settings -> Menu Bar (system tray icon + widget sections).
    // Keys and defaults mirror MenuBarPreferences.swift. The tray controller
    // subscribes to MenuBarPreferencesChanged to add/remove the icon and
    // refresh the widget; MainWindow reads MenuBarIconVisible on close.
    private bool _menuBarIconVisible = TorrServe.Windows.Settings.MenuBarSettings.DefaultIconVisible;
    public bool MenuBarIconVisible
    {
        get => _menuBarIconVisible;
        set => UpdateMenuBarFlag(ref _menuBarIconVisible, value, nameof(MenuBarIconVisible), TorrServe.Windows.Settings.MenuBarSettings.IconVisibleKey);
    }

    private bool _menuBarShowSpeed = TorrServe.Windows.Settings.MenuBarSettings.DefaultSpeed;
    public bool MenuBarShowSpeed
    {
        get => _menuBarShowSpeed;
        set => UpdateMenuBarFlag(ref _menuBarShowSpeed, value, nameof(MenuBarShowSpeed), TorrServe.Windows.Settings.MenuBarSettings.SpeedKey);
    }

    // PM-011: speed display unit preference (Settings -> System tray).
    public int SpeedUnitIndex
    {
        get => (int)TorrServe.Windows.Settings.SpeedDisplaySettings.Current;
        set
        {
            var unit = value switch
            {
                1 => TorrServe.Windows.Settings.SpeedDisplayUnit.Megabytes,
                2 => TorrServe.Windows.Settings.SpeedDisplayUnit.Megabits,
                _ => TorrServe.Windows.Settings.SpeedDisplayUnit.Automatic,
            };
            if (TorrServe.Windows.Settings.SpeedDisplaySettings.Current == unit) return;
            TorrServe.Windows.Settings.SpeedDisplaySettings.Apply(unit);
            RaisePropertyChanged();
            _ = SaveSpeedDisplayUnitAsync(unit);
        }
    }

    private async System.Threading.Tasks.Task SaveSpeedDisplayUnitAsync(
        TorrServe.Windows.Settings.SpeedDisplayUnit unit)
    {
        try
        {
            await TorrServe.Windows.Settings.SpeedDisplaySettings
                .SetAsync(_store, unit)
                .ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveSpeedDisplayUnit failed: {ex.GetType().Name}");
        }
    }

    private bool _menuBarShowRecentMaterial = TorrServe.Windows.Settings.MenuBarSettings.DefaultRecentMaterial;
    public bool MenuBarShowRecentMaterial
    {
        get => _menuBarShowRecentMaterial;
        set => UpdateMenuBarFlag(ref _menuBarShowRecentMaterial, value, nameof(MenuBarShowRecentMaterial), TorrServe.Windows.Settings.MenuBarSettings.RecentMaterialKey);
    }

    private bool _menuBarShowQuickActions = TorrServe.Windows.Settings.MenuBarSettings.DefaultQuickActions;
    public bool MenuBarShowQuickActions
    {
        get => _menuBarShowQuickActions;
        set => UpdateMenuBarFlag(ref _menuBarShowQuickActions, value, nameof(MenuBarShowQuickActions), TorrServe.Windows.Settings.MenuBarSettings.QuickActionsKey);
    }

    private bool _menuBarShowServerVersion = TorrServe.Windows.Settings.MenuBarSettings.DefaultServerVersion;
    public bool MenuBarShowServerVersion
    {
        get => _menuBarShowServerVersion;
        set => UpdateMenuBarFlag(ref _menuBarShowServerVersion, value, nameof(MenuBarShowServerVersion), TorrServe.Windows.Settings.MenuBarSettings.ServerVersionKey);
    }

    private bool _menuBarShowUpdateStatus = TorrServe.Windows.Settings.MenuBarSettings.DefaultUpdateStatus;
    public bool MenuBarShowUpdateStatus
    {
        get => _menuBarShowUpdateStatus;
        set => UpdateMenuBarFlag(ref _menuBarShowUpdateStatus, value, nameof(MenuBarShowUpdateStatus), TorrServe.Windows.Settings.MenuBarSettings.UpdateStatusKey);
    }

    private bool _menuBarShowActiveTorrents = TorrServe.Windows.Settings.MenuBarSettings.DefaultActiveTorrents;
    public bool MenuBarShowActiveTorrents
    {
        get => _menuBarShowActiveTorrents;
        set => UpdateMenuBarFlag(ref _menuBarShowActiveTorrents, value, nameof(MenuBarShowActiveTorrents), TorrServe.Windows.Settings.MenuBarSettings.ActiveTorrentsKey);
    }

    private bool _menuBarShowRestart = TorrServe.Windows.Settings.MenuBarSettings.DefaultRestart;
    public bool MenuBarShowRestart
    {
        get => _menuBarShowRestart;
        set => UpdateMenuBarFlag(ref _menuBarShowRestart, value, nameof(MenuBarShowRestart), TorrServe.Windows.Settings.MenuBarSettings.RestartKey);
    }

    private bool _menuBarShowSettings = TorrServe.Windows.Settings.MenuBarSettings.DefaultSettings;
    public bool MenuBarShowSettings
    {
        get => _menuBarShowSettings;
        set => UpdateMenuBarFlag(ref _menuBarShowSettings, value, nameof(MenuBarShowSettings), TorrServe.Windows.Settings.MenuBarSettings.SettingsKey);
    }

    private bool _menuBarShowQRCode = TorrServe.Windows.Settings.MenuBarSettings.DefaultQRCode;
    public bool MenuBarShowQRCode
    {
        get => _menuBarShowQRCode;
        set => UpdateMenuBarFlag(ref _menuBarShowQRCode, value, nameof(MenuBarShowQRCode), TorrServe.Windows.Settings.MenuBarSettings.QRCodeKey);
    }

    private bool _menuBarExpandQRCodeOnOpen = TorrServe.Windows.Settings.MenuBarSettings.DefaultExpandQRCodeOnOpen;
    public bool MenuBarExpandQRCodeOnOpen
    {
        get => _menuBarExpandQRCodeOnOpen;
        set => UpdateMenuBarFlag(ref _menuBarExpandQRCodeOnOpen, value, nameof(MenuBarExpandQRCodeOnOpen), TorrServe.Windows.Settings.MenuBarSettings.ExpandQRCodeOnOpenKey);
    }

    private bool _menuBarShowServerAddress = TorrServe.Windows.Settings.MenuBarSettings.DefaultServerAddress;
    public bool MenuBarShowServerAddress
    {
        get => _menuBarShowServerAddress;
        set => UpdateMenuBarFlag(ref _menuBarShowServerAddress, value, nameof(MenuBarShowServerAddress), TorrServe.Windows.Settings.MenuBarSettings.ServerAddressKey);
    }

    private bool _menuBarShowCopyAddress = TorrServe.Windows.Settings.MenuBarSettings.DefaultCopyAddress;
    public bool MenuBarShowCopyAddress
    {
        get => _menuBarShowCopyAddress;
        set => UpdateMenuBarFlag(ref _menuBarShowCopyAddress, value, nameof(MenuBarShowCopyAddress), TorrServe.Windows.Settings.MenuBarSettings.CopyAddressKey);
    }

    private bool _menuBarShowCache = TorrServe.Windows.Settings.MenuBarSettings.DefaultCache;
    public bool MenuBarShowCache
    {
        get => _menuBarShowCache;
        set => UpdateMenuBarFlag(ref _menuBarShowCache, value, nameof(MenuBarShowCache), TorrServe.Windows.Settings.MenuBarSettings.CacheKey);
    }

    // W10.28-rf1: section order editor (MenuBarPopoverSectionOrder).
    public System.Collections.ObjectModel.ObservableCollection<MenuBarSectionOrderItem> MenuBarSectionOrder { get; } = new();

    public bool IsMenuBarSectionOrderCustomized =>
        !System.Linq.Enumerable.SequenceEqual(
            System.Linq.Enumerable.Select(MenuBarSectionOrder, item => item.Key),
            TorrServe.Windows.Settings.MenuBarSettings.DefaultSectionOrder,
            System.StringComparer.Ordinal);

    public string[] GetMenuBarSectionOrderKeys() =>
        System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(MenuBarSectionOrder, item => item.Key));

    public void MoveMenuBarSection(MenuBarSectionOrderItem item, int offset)
    {
        if (item is null || offset == 0) return;
        var index = MenuBarSectionOrder.IndexOf(item);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= MenuBarSectionOrder.Count) return;
        MenuBarSectionOrder.Move(index, target);
        CommitMenuBarSectionOrder();
    }

    public void ResetMenuBarSectionOrder()
    {
        ApplyMenuBarSectionOrder(TorrServe.Windows.Settings.MenuBarSettings.DefaultSectionOrder);
        CommitMenuBarSectionOrder();
    }

    // W10.28-rf6: shared commit path used by the chip cloud drag drop,
    // the keyboard Alt+Arrow reorders and the Default button. Persists the
    // new order, fires MenuBarPreferencesChanged, and re-raises the
    // IsMenuBarSectionOrderCustomized flag.
    public void CommitMenuBarSectionOrder()
    {
        RaisePropertyChanged(nameof(IsMenuBarSectionOrderCustomized));
        MenuBarPreferencesChanged?.Invoke(this, System.EventArgs.Empty);
        _ = SaveMenuBarSectionOrderAsync(GetMenuBarSectionOrderKeys());
    }

    private void ApplyMenuBarSectionOrder(System.Collections.Generic.IEnumerable<string> order)
    {
        MenuBarSectionOrder.Clear();
        var normalized = TorrServe.Windows.Settings.MenuBarSettings.NormalizeOrder(order);
        for (var i = 0; i < normalized.Length; i++)
        {
            MenuBarSectionOrder.Add(new MenuBarSectionOrderItem(
                normalized[i],
                TorrServe.Windows.Settings.MenuBarSettings.SectionTitleLocalized(normalized[i]))
            {
                IsShown = IsMenuBarSectionShown(normalized[i]),
            });
        }
    }

    private bool IsMenuBarSectionShown(string key) => key switch
    {
        "serverVersion" => MenuBarShowServerVersion || MenuBarShowUpdateStatus,
        "serverAddress" => MenuBarShowServerAddress || MenuBarShowCopyAddress,
        "recentMaterial" => MenuBarShowRecentMaterial,
        "activeTorrents" => MenuBarShowActiveTorrents,
        "cache" => MenuBarShowCache,
        "speed" => MenuBarShowSpeed,
        "quickActions" => MenuBarShowQuickActions,
        "restart" => MenuBarShowRestart,
        "qrCode" => MenuBarShowQRCode,
        "settings" => MenuBarShowSettings,
        _ => false,
    };

    private void SyncMenuBarSectionShown()
    {
        foreach (var item in MenuBarSectionOrder)
            item.IsShown = IsMenuBarSectionShown(item.Key);
    }

    private async System.Threading.Tasks.Task SaveMenuBarSectionOrderAsync(string[] order)
    {
        try
        {
            await TorrServe.Windows.Settings.MenuBarSettings
                .SetSectionOrderAsync(_store, order)
                .ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveMenuBarSectionOrder failed: {ex.GetType().Name}");
        }
    }

    public event System.EventHandler? MenuBarPreferencesChanged;

    public async System.Threading.Tasks.Task LoadMenuBarPreferencesAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        try
        {
            _menuBarIconVisible = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.IconVisibleKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultIconVisible, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowSpeed = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.SpeedKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultSpeed, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowRecentMaterial = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.RecentMaterialKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultRecentMaterial, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowQuickActions = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.QuickActionsKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultQuickActions, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowServerVersion = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.ServerVersionKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultServerVersion, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowUpdateStatus = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.UpdateStatusKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultUpdateStatus, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowActiveTorrents = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.ActiveTorrentsKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultActiveTorrents, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowRestart = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.RestartKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultRestart, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowSettings = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.SettingsKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultSettings, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowQRCode = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.QRCodeKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultQRCode, cancellationToken)
                .ConfigureAwait(true);
            _menuBarExpandQRCodeOnOpen = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.ExpandQRCodeOnOpenKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultExpandQRCodeOnOpen, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowServerAddress = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.ServerAddressKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultServerAddress, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowCopyAddress = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.CopyAddressKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultCopyAddress, cancellationToken)
                .ConfigureAwait(true);
            _menuBarShowCache = await TorrServe.Windows.Settings.MenuBarSettings
                .GetAsync(_store, TorrServe.Windows.Settings.MenuBarSettings.CacheKey, TorrServe.Windows.Settings.MenuBarSettings.DefaultCache, cancellationToken)
                .ConfigureAwait(true);
            var order = await TorrServe.Windows.Settings.MenuBarSettings
                .GetSectionOrderAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            ApplyMenuBarSectionOrder(order);
            var speedUnit = await TorrServe.Windows.Settings.SpeedDisplaySettings
                .GetAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            TorrServe.Windows.Settings.SpeedDisplaySettings.Apply(speedUnit);
        }
        catch
        {
            // Keep the in-code defaults on read failure. The ctor seeds the
            // default order, but guard again in case the VM was constructed
            // before ApplyMenuBarSectionOrder ran.
            if (MenuBarSectionOrder.Count == 0)
                ApplyMenuBarSectionOrder(TorrServe.Windows.Settings.MenuBarSettings.DefaultSectionOrder);
        }

        RaisePropertyChanged(nameof(MenuBarIconVisible));
        RaisePropertyChanged(nameof(MenuBarShowSpeed));
        RaisePropertyChanged(nameof(SpeedUnitIndex));
        RaisePropertyChanged(nameof(MenuBarShowRecentMaterial));
        RaisePropertyChanged(nameof(MenuBarShowQuickActions));
        RaisePropertyChanged(nameof(MenuBarShowServerVersion));
        RaisePropertyChanged(nameof(MenuBarShowUpdateStatus));
        RaisePropertyChanged(nameof(MenuBarShowActiveTorrents));
        RaisePropertyChanged(nameof(MenuBarShowRestart));
        RaisePropertyChanged(nameof(MenuBarShowSettings));
        RaisePropertyChanged(nameof(MenuBarShowQRCode));
        RaisePropertyChanged(nameof(MenuBarExpandQRCodeOnOpen));
        RaisePropertyChanged(nameof(MenuBarShowServerAddress));
        RaisePropertyChanged(nameof(MenuBarShowCopyAddress));
        RaisePropertyChanged(nameof(MenuBarShowCache));
        RaisePropertyChanged(nameof(IsMenuBarSectionOrderCustomized));
        MenuBarPreferencesChanged?.Invoke(this, System.EventArgs.Empty);
    }

    private void UpdateMenuBarFlag(ref bool field, bool value, string propertyName, string key)
    {
        if (field == value) return;
        field = value;
        RaisePropertyChanged(propertyName);
        // W10.28-rf6: refresh the chip cloud dim state. The OR-paired chips
        // (serverVersion, serverAddress) light up as soon as either member
        // of the pair is on, so the sync runs after every flag change.
        SyncMenuBarSectionShown();
        _ = SaveMenuBarFlagAsync(key, value);
        MenuBarPreferencesChanged?.Invoke(this, System.EventArgs.Empty);
    }

    private async System.Threading.Tasks.Task SaveMenuBarFlagAsync(string key, bool value)
    {
        try
        {
            await TorrServe.Windows.Settings.MenuBarSettings
                .SetAsync(_store, key, value)
                .ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveMenuBar {key} failed: {ex.GetType().Name}");
        }
    }

    // S-G: Settings -> Updates. macOS parity: SettingsView.swift:244-285
    // (TorrServer MatriX section). The Windows port has no background update
    // scheduler yet, so automatic updates run on the check triggered here:
    // check -> install when enabled, mirroring AppDelegate+Actions.swift:104-114
    // and setAutoUpdateTorrServer at :408-418.
    private bool _autoUpdateTorrServer = TorrServe.Windows.Settings.TorrServerUpdateSettings.DefaultAutoUpdate;
    // SP-53: mirrors macOS AppDelegate.failedAutomaticTorrServerVersion
    // (AppDelegate.swift:121). In-memory only: a restart retries the release.
    private string? _failedAutomaticTorrServerVersion;
    private int _autoUpdatePreferenceLoaded;
    private int _shutdownRequested;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _updateOperationsLock = new();
    private int _activeUpdateOperations;
    private TaskCompletionSource? _updateOperationsIdle;

    public bool AutoUpdateTorrServer
    {
        get => _autoUpdateTorrServer;
        set
        {
            if (_autoUpdateTorrServer == value) return;
            _autoUpdateTorrServer = value;
            Volatile.Write(ref _autoUpdatePreferenceLoaded, 1);
            RaisePropertyChanged();
            _ = SaveAutoUpdateTorrServerAsync(value);
            if (value && !IsShuttingDown && !_isDowngrading
                && !IsCheckingForTorrServerUpdates && !IsInstallingTorrServerUpdate)
            {
                // Re-run the shared policy check instead of installing the
                // cached availability directly; that path bypassed downgrade
                // test mode and active-task checks.
                _ = CheckForTorrServerUpdatesAsync();
            }
        }
    }

    private string _updatesInstalledVersion = "-";
    public string UpdatesInstalledVersion
    {
        get => _updatesInstalledVersion;
        private set
        {
            if (_updatesInstalledVersion == value) return;
            _updatesInstalledVersion = value;
            RaisePropertyChanged();
        }
    }

    private TorrServerAvailableUpdate? _availableTorrServerUpdate;
    // TSB-2: the sidebar notice reads the same offered update as Settings ->
    // Updates instead of running a second check.
    public TorrServerAvailableUpdate? AvailableTorrServerUpdate => _availableTorrServerUpdate;

    private TorrServerUpdateActivity? _torrServerUpdateActivity;
    public TorrServerUpdateActivity? TorrServerUpdateActivity
    {
        get => _torrServerUpdateActivity;
        private set
        {
            if (Equals(_torrServerUpdateActivity, value)) return;
            _torrServerUpdateActivity = value;
            RaisePropertyChanged();
        }
    }

    // TSB-2 / PM-008: deep links address categories by stable ID, never by
    // ListView position. The page is cached, so the request is both an event
    // (page already alive) and a stored ID (page created by navigation).
    public SettingsCategoryId SelectedCategoryRequest { get; private set; } =
        SettingsCategoryCatalog.DefaultCategory;

    public event System.EventHandler<SettingsCategoryId>? CategoryRequested;

    public void RequestCategory(SettingsCategoryId id)
    {
        var visible = SettingsCategoryCatalog.NormalizeVisible(id);
        SelectedCategoryRequest = visible;
        CategoryRequested?.Invoke(this, visible);
    }

    private bool _isCheckingForTorrServerUpdates;
    public bool IsCheckingForTorrServerUpdates
    {
        get => _isCheckingForTorrServerUpdates;
        private set
        {
            if (_isCheckingForTorrServerUpdates == value) return;
            _isCheckingForTorrServerUpdates = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(ShowCheckForUpdatesButton));
            RaisePropertyChanged(nameof(ShowInstallUpdateButton));
            RaisePropertyChanged(nameof(CanCheckForTorrServerUpdates));
            RaisePropertyChanged(nameof(CanInstallTorrServerUpdate));
            RaisePropertyChanged(nameof(UpdatesActionLabel));
        }
    }

    private bool _isInstallingTorrServerUpdate;
    public bool IsInstallingTorrServerUpdate
    {
        get => _isInstallingTorrServerUpdate;
        private set
        {
            if (_isInstallingTorrServerUpdate == value) return;
            _isInstallingTorrServerUpdate = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(ShowCheckForUpdatesButton));
            RaisePropertyChanged(nameof(ShowInstallUpdateButton));
            RaisePropertyChanged(nameof(CanCheckForTorrServerUpdates));
            RaisePropertyChanged(nameof(CanInstallTorrServerUpdate));
            RaisePropertyChanged(nameof(UpdatesActionLabel));
        }
    }

    private double _torrServerUpdateProgress;
    public double TorrServerUpdateProgress
    {
        get => _torrServerUpdateProgress;
        private set
        {
            if (_torrServerUpdateProgress == value) return;
            _torrServerUpdateProgress = value;
            RaisePropertyChanged();
        }
    }

    private string _torrServerUpdateProgressText = string.Empty;
    public string TorrServerUpdateProgressText
    {
        get => _torrServerUpdateProgressText;
        private set
        {
            if (_torrServerUpdateProgressText == value) return;
            _torrServerUpdateProgressText = value;
            RaisePropertyChanged();
        }
    }

    public bool ShowCheckForUpdatesButton =>
        !_isCheckingForTorrServerUpdates && !_isInstallingTorrServerUpdate && _availableTorrServerUpdate is null;

    public bool ShowInstallUpdateButton =>
        !_isCheckingForTorrServerUpdates && !_isInstallingTorrServerUpdate && _availableTorrServerUpdate is not null;

    public bool CanCheckForTorrServerUpdates =>
        !IsShuttingDown && !_isCheckingForTorrServerUpdates && !_isInstallingTorrServerUpdate && !_isDowngrading && _binaryManager is not null;

    public bool CanInstallTorrServerUpdate =>
        !IsShuttingDown && !_isCheckingForTorrServerUpdates && !_isInstallingTorrServerUpdate && !_isDowngrading && _availableTorrServerUpdate is not null
        && _binaryManager is not null && _processManager is not null && _torrServerClient is not null;

    public bool IsShuttingDown => Volatile.Read(ref _shutdownRequested) == 1;

    /// <summary>
    /// PM-022/023: true while a manual or automatic TorrServer check, update
    /// install or downgrade owns the update/process flow. The scheduler's
    /// busy gate and manual buttons consult this to stay single-flight.
    /// </summary>
    public bool IsTorrServerOperationBusy =>
        IsShuttingDown || _isCheckingForTorrServerUpdates || _isInstallingTorrServerUpdate || _isDowngrading;

    private IDisposable? TryBeginUpdateOperation()
    {
        lock (_updateOperationsLock)
        {
            if (IsShuttingDown) return null;
            _activeUpdateOperations++;
            return new UpdateOperationScope(this);
        }
    }

    private void EndUpdateOperation()
    {
        lock (_updateOperationsLock)
        {
            if (_activeUpdateOperations > 0) _activeUpdateOperations--;
            if (_activeUpdateOperations == 0)
            {
                _updateOperationsIdle?.TrySetResult();
                _updateOperationsIdle = null;
            }
        }
    }

    /// <summary>
    /// RR-007: rejects new update/downgrade work, cancels the active one via
    /// its shutdown-linked token, and waits bounded for rollback/finalization.
    /// </summary>
    public async Task<bool> ShutdownUpdateOperationsAsync(TimeSpan timeout)
    {
        var firstRequest = false;
        Task idle;
        lock (_updateOperationsLock)
        {
            if (Volatile.Read(ref _shutdownRequested) == 0)
            {
                Volatile.Write(ref _shutdownRequested, 1);
                firstRequest = true;
            }
            if (_activeUpdateOperations == 0)
            {
                idle = Task.CompletedTask;
            }
            else
            {
                _updateOperationsIdle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                idle = _updateOperationsIdle.Task;
            }
        }
        if (firstRequest)
        {
            RaisePropertyChanged(nameof(IsShuttingDown));
            RaisePropertyChanged(nameof(IsTorrServerOperationBusy));
            RaisePropertyChanged(nameof(CanCheckForTorrServerUpdates));
            RaisePropertyChanged(nameof(CanInstallTorrServerUpdate));
            try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (idle.IsCompleted) return true;
        try
        {
            await idle.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            _logger.Warning("TorrServerUpdates", $"shutdown wait timed out after {timeout.TotalSeconds:0.#}s");
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warning("TorrServerUpdates", $"shutdown wait failed error={ex.GetType().Name}");
            return false;
        }
    }

    private sealed class UpdateOperationScope : IDisposable
    {
        private SettingsViewModel? _owner;

        public UpdateOperationScope(SettingsViewModel owner) => _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.EndUpdateOperation();
        }
    }

    public string UpdatesActionLabel =>
        _isInstallingTorrServerUpdate ? Localization.Loc.Get("SettingsPage.Updates.Action.Installing", "Installing TorrServer...") :
        _isCheckingForTorrServerUpdates ? Localization.Loc.Get("SettingsPage.Updates.Action.Checking", "Checking for updates...") :
        _availableTorrServerUpdate is not null ? Localization.Loc.Format("SettingsPage.Updates.Action.Available", "Available: {0}", _availableTorrServerUpdate.LatestVersion) :
        Localization.Loc.Get("SettingsPage.Updates.Action.Check", "Check for updates");

    /// <summary>
    /// Raised after the update flow selected and persisted a new executable.
    /// The Settings page and the status VM own the visible path state.
    /// </summary>
    public event System.EventHandler<string>? TorrServerExecutableChanged;

    public async System.Threading.Tasks.Task LoadAutoUpdatePreferenceAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        try
        {
            var value = await TorrServe.Windows.Settings.TorrServerUpdateSettings
                .GetAutoUpdateAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            _autoUpdateTorrServer = value;
            Volatile.Write(ref _autoUpdatePreferenceLoaded, 1);
            RaisePropertyChanged(nameof(AutoUpdateTorrServer));
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            _logger.Warning("TorrServerUpdates", $"load AutoUpdateTorrServer failed error={ex.GetType().Name}");
        }
    }

    private async System.Threading.Tasks.Task EnsureAutoUpdatePreferenceLoadedAsync(
        System.Threading.CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _autoUpdatePreferenceLoaded) == 1) return;
        await LoadAutoUpdatePreferenceAsync(cancellationToken).ConfigureAwait(true);
    }

    public async System.Threading.Tasks.Task LoadUpdatePreferencesAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        await LoadAutoUpdatePreferenceAsync(cancellationToken).ConfigureAwait(true);

        if (_binaryManager is null) return;
        try
        {
            var path = await TorrServe.Windows.Settings.TorrServerBinarySettings
                .GetAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(path))
            {
                UpdatesInstalledVersion = "-";
                return;
            }
            var version = await _binaryManager.GetInstalledVersionAsync(path, cancellationToken).ConfigureAwait(true);
            UpdatesInstalledVersion = version?.DisplayName ?? "-";
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            // A binary that cannot answer --version is a display problem only.
            UpdatesInstalledVersion = "-";
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] Update version probe failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// PM-022: scheduler entry point. Marshals the update check onto the UI
    /// dispatcher when the periodic timer fires on a background thread.
    /// </summary>
    public System.Threading.Tasks.Task CheckForTorrServerUpdatesFromSchedulerAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
            return CheckForTorrServerUpdatesAsync(cancellationToken, automaticScheduled: true);

        var completion = new System.Threading.Tasks.TaskCompletionSource<bool>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(async () =>
        {
            try
            {
                await CheckForTorrServerUpdatesAsync(cancellationToken, automaticScheduled: true).ConfigureAwait(true);
                completion.TrySetResult(true);
            }
            catch (System.Exception ex)
            {
                completion.TrySetException(ex);
            }
        }))
        {
            return System.Threading.Tasks.Task.CompletedTask;
        }

        if (!cancellationToken.CanBeCanceled) return completion.Task;
        return AwaitWithCancellationAsync(completion.Task, cancellationToken);
    }

    private static async System.Threading.Tasks.Task AwaitWithCancellationAsync(
        System.Threading.Tasks.Task task, System.Threading.CancellationToken cancellationToken)
    {
        var cancelled = new System.Threading.Tasks.TaskCompletionSource<bool>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => cancelled.TrySetCanceled(cancellationToken));
        var finished = await System.Threading.Tasks.Task.WhenAny(task, cancelled.Task).ConfigureAwait(false);
        await finished.ConfigureAwait(false);
    }

    public async System.Threading.Tasks.Task CheckForTorrServerUpdatesAsync(
        System.Threading.CancellationToken cancellationToken = default,
        bool automaticScheduled = false)
    {
        if (IsShuttingDown) return;
        using var operation = TryBeginUpdateOperation();
        if (operation is null) return;
        if (_binaryManager is null || IsCheckingForTorrServerUpdates || IsInstallingTorrServerUpdate || _isDowngrading) return;
        IsCheckingForTorrServerUpdates = true;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        var token = linkedCts.Token;
        try
        {
            await EnsureAutoUpdatePreferenceLoadedAsync(token).ConfigureAwait(true);
            var path = await TorrServe.Windows.Settings.TorrServerBinarySettings
                .GetAsync(_store, token)
                .ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
            {
                UpdatesInstalledVersion = "-";
                SetAvailableTorrServerUpdate(null);
                ReportFeedback(InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.Updates.Feedback.Title", "TorrServer updates"),
                    Localization.Loc.Get("SettingsPage.Updates.Feedback.CheckNoExecutable", "Choose a TorrServer executable in Settings > Server before checking for updates."));
                return;
            }

            var installed = await _binaryManager.GetInstalledVersionAsync(path, token).ConfigureAwait(true);
            UpdatesInstalledVersion = installed?.DisplayName ?? "-";
            if (installed is null)
            {
                SetAvailableTorrServerUpdate(null);
                ReportFeedback(InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.Updates.Feedback.Title", "TorrServer updates"),
                    Localization.Loc.Get("SettingsPage.Updates.Feedback.CheckNoVersion", "The configured TorrServer executable did not report a MatriX version."));
                return;
            }

            TorrServerAvailableUpdate? update;
            try
            {
                update = await _binaryManager.GetAvailableUpdateAsync(path, token).ConfigureAwait(true);
            }
            catch (System.OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (System.Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] TorrServer update check failed: {ex.GetType().Name}");
                ReportFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Updates.Feedback.Title", "TorrServer updates"),
                    Localization.Loc.Format("SettingsPage.Updates.Feedback.CheckFailed", "Could not check for updates: {0}", ex.Message));
                return;
            }

            if (update is null)
            {
                SetAvailableTorrServerUpdate(null);
                ReportFeedback(InfoBarSeverity.Informational, Localization.Loc.Get("SettingsPage.Updates.Feedback.Title", "TorrServer updates"),
                    Localization.Loc.Format("SettingsPage.Updates.Feedback.UpToDate", "{0} is up to date.", installed.DisplayName));
                return;
            }

            var hasActiveTasks = await HasActiveTorrServerTasksAsync(token).ConfigureAwait(true);
            if (TorrServe.Windows.Settings.TorrServerUpdatePolicy.ShouldAutomaticallyInstall(
                    _autoUpdateTorrServer, _failedAutomaticTorrServerVersion, update.LatestVersion,
                    _isDowngradeTestMode, hasActiveTasks))
            {
                _logger.Information(
                    "TorrServerUpdates",
                    $"auto-install source={(automaticScheduled ? "scheduler" : "manual")} target={update.LatestVersion}");
                await InstallTorrServerUpdateCoreAsync(update, token).ConfigureAwait(true);
            }
            else
            {
                SetAvailableTorrServerUpdate(update);
                var availableMessage = _isDowngradeTestMode
                    ? Localization.Loc.Format("SettingsPage.Updates.Feedback.AvailableTestMode", "Version {0} is available. Automatic installation is paused in test mode.", update.LatestVersion)
                    : hasActiveTasks
                        ? Localization.Loc.Format("SettingsPage.Updates.Feedback.AvailableActiveTasks", "Version {0} is available. Automatic installation is deferred while TorrServer tasks are active.", update.LatestVersion)
                        : Localization.Loc.Format("SettingsPage.Updates.Feedback.Available", "Version {0} is available.", update.LatestVersion);
                ReportFeedback(InfoBarSeverity.Informational, Localization.Loc.Get("SettingsPage.Updates.Feedback.Title", "TorrServer updates"),
                    availableMessage);
                if (_isDowngradeTestMode || hasActiveTasks)
                {
                    _logger.Information(
                        "TorrServerUpdates",
                        $"auto-install skipped source={(automaticScheduled ? "scheduler" : "manual")} target={update.LatestVersion} reason={(_isDowngradeTestMode ? "test_mode" : "active_tasks")}");
                }
            }
        }
        catch (System.OperationCanceledException) { }
        finally
        {
            IsCheckingForTorrServerUpdates = false;
        }
    }

    public async System.Threading.Tasks.Task InstallAvailableTorrServerUpdateAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (IsShuttingDown || _isDowngrading) return;
        using var operation = TryBeginUpdateOperation();
        if (operation is null) return;
        var update = _availableTorrServerUpdate;
        if (update is null || IsCheckingForTorrServerUpdates || IsInstallingTorrServerUpdate) return;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        await InstallTorrServerUpdateCoreAsync(update, linkedCts.Token).ConfigureAwait(true);
    }

    private async System.Threading.Tasks.Task InstallTorrServerUpdateCoreAsync(
        TorrServerAvailableUpdate update,
        System.Threading.CancellationToken cancellationToken)
    {
        if (IsShuttingDown || _isDowngrading
            || _binaryManager is null || _processManager is null || _torrServerClient is null
            || IsInstallingTorrServerUpdate) return;

        string? previousPath;
        try
        {
            previousPath = await TorrServe.Windows.Settings.TorrServerBinarySettings
                .GetAsync(_store, cancellationToken)
                .ConfigureAwait(true);
        }
        catch (System.OperationCanceledException) { return; }
        if (string.IsNullOrWhiteSpace(previousPath) || !System.IO.File.Exists(previousPath))
        {
            ReportFeedback(InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.Updates.Feedback.Title", "TorrServer updates"),
                Localization.Loc.Get("SettingsPage.Updates.Feedback.InstallNoExecutable", "Choose a TorrServer executable in Settings > Server before installing an update."));
            return;
        }

        IsInstallingTorrServerUpdate = true;
        TorrServerUpdateProgress = 0;
        TorrServerUpdateProgressText = Localization.Loc.Get("SettingsPage.Updates.Progress.Preparing", "Preparing...");
        // TSB-2: clear the sidebar notice for the transfer, as macOS
        // AppDelegate+Actions.swift:153/241 does; failure/cancel restores it.
        SetAvailableTorrServerUpdate(null);
        TorrServerUpdateActivity = new TorrServerUpdateActivity(
            TorrServerUpdateActivityStage.Preparing, 0.03, update.LatestVersion);
        var installerAttempted = false;
        var executableSelectionChanged = false;
        try
        {
            var progress = new System.Progress<double>(value =>
            {
                // S2-DEF-01: quantize to whole percent so sub-percent callbacks
                // do not raise redundant text/progress/activity notifications.
                var percent = Math.Clamp((int)Math.Round(value * 100), 0, 100);
                TorrServerUpdateProgress = percent / 100.0;
                TorrServerUpdateProgressText = Localization.Loc.Format("SettingsPage.Updates.Progress.Downloading", "Downloading {0}%", percent);
                // Progress<T> posts callbacks: ignore one that lands after the
                // download step already moved the activity to installing.
                if (TorrServerUpdateActivity is { Stage: TorrServerUpdateActivityStage.Installing
                    or TorrServerUpdateActivityStage.Restarting
                    or TorrServerUpdateActivityStage.Completed })
                    return;
                var installing = value >= 0.995;
                var nextActivity = new TorrServerUpdateActivity(
                    installing
                        ? TorrServerUpdateActivityStage.Installing
                        : TorrServerUpdateActivityStage.Downloading,
                    installing ? 0.93 : Math.Round(0.06 + ((percent / 100.0) * 0.84), 3),
                    update.LatestVersion);
                if (!Equals(TorrServerUpdateActivity, nextActivity))
                    TorrServerUpdateActivity = nextActivity;
            });
            var downloadedPath = await _binaryManager
                .DownloadLatestAsync(progress, cancellationToken)
                .ConfigureAwait(true);

            TorrServerUpdateProgressText = Localization.Loc.Get("SettingsPage.Updates.Progress.Installing", "Installing...");
            TorrServerUpdateProgress = 1;
            TorrServerUpdateActivity = new TorrServerUpdateActivity(
                TorrServerUpdateActivityStage.Installing, 0.93, update.LatestVersion);
            var coordinator = new TorrServe.Windows.Services.TorrServerUpdateCoordinator(_processManager, _torrServerClient);
            var serverWasRunning = _processManager.IsRunning;
            if (serverWasRunning)
            {
                TorrServerUpdateActivity = new TorrServerUpdateActivity(
                    TorrServerUpdateActivityStage.Restarting, 0.97, update.LatestVersion);
            }
            // W09.12: the install restart is not a user-visible stop/start;
            // only the "Update installed" notification should fire.
            installerAttempted = true;
            _notificationDispatcher?.SetServerLifecycleSuppressed(true);
            await coordinator
                .InstallAsync(downloadedPath, previousPath, serverWasRunning, _ => executableSelectionChanged = true, cancellationToken)
                .ConfigureAwait(true);
            ClearLoadedServerSettings();
            _failedAutomaticTorrServerVersion = null;

            // Persist after a successful apply even if shutdown cancelled the
            // operation during the finalization step; otherwise the restarted
            // binary and the selected path would be inconsistent.
            await TorrServe.Windows.Settings.TorrServerBinarySettings
                .SetAsync(_store, downloadedPath, CancellationToken.None)
                .ConfigureAwait(true);

            SetAvailableTorrServerUpdate(null);
            UpdatesInstalledVersion = update.LatestVersion;
            TorrServerExecutableChanged?.Invoke(this, downloadedPath);
            _notificationDispatcher?.NotifyTorrServerUpdated(update.LatestVersion);
            var completed = new TorrServerUpdateActivity(
                TorrServerUpdateActivityStage.Completed, 1, update.LatestVersion);
            TorrServerUpdateActivity = completed;
            _ = ClearCompletedTorrServerUpdateActivityAsync(completed);
            ReportFeedback(InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.Updates.Feedback.Updated.Title", "TorrServer updated"),
                serverWasRunning
                    ? Localization.Loc.Format("SettingsPage.Updates.Feedback.Updated.Message", "Installed {0} and restarted TorrServer.", update.LatestVersion)
                    : Localization.Loc.Format("SettingsPage.Updates.Feedback.Updated.Standalone", "Installed {0}.", update.LatestVersion));
        }
        catch (System.OperationCanceledException)
        {
            SetAvailableTorrServerUpdate(update);
            TorrServerUpdateActivity = null;
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] TorrServer update failed: {ex.GetType().Name}");
            // SP-53: only an installer failure suppresses automatic retries of
            // this release; a download failure must not (AppDelegate+Actions.swift:173-183,249-260).
            if (installerAttempted)
                _failedAutomaticTorrServerVersion = update.LatestVersion;
            if (executableSelectionChanged)
                ClearLoadedServerSettings();
            SetAvailableTorrServerUpdate(update);
            TorrServerUpdateActivity = null;
            ReportFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Updates.Feedback.InstallFailed.Title", "TorrServer update failed"), ex.Message);
            _notificationDispatcher?.NotifyCriticalError(ex.Message);
        }
        finally
        {
            _notificationDispatcher?.SetServerLifecycleSuppressed(false);
            IsInstallingTorrServerUpdate = false;
            TorrServerUpdateProgress = 0;
            TorrServerUpdateProgressText = string.Empty;
            if (TorrServerUpdateActivity is { IsCompleted: false })
                TorrServerUpdateActivity = null;
        }
    }

    private void SetAvailableTorrServerUpdate(TorrServerAvailableUpdate? update)
    {
        _availableTorrServerUpdate = update;
        RaisePropertyChanged(nameof(AvailableTorrServerUpdate));
        RaisePropertyChanged(nameof(ShowCheckForUpdatesButton));
        RaisePropertyChanged(nameof(ShowInstallUpdateButton));
        RaisePropertyChanged(nameof(CanInstallTorrServerUpdate));
        RaisePropertyChanged(nameof(UpdatesActionLabel));
    }

    // PM-023: Downgrade MatriX UI + session-only downgrade test mode.
    // Test mode is deliberately NOT persisted: it resets on app restart and
    // never rewrites settings.json on its own. A simulated downgrade only
    // validates + reports the plan; no binary, process, version or setting is
    // touched.
    private bool _isDowngradeTestMode;
    private bool _isLoadingOlderMatrixReleases;
    private bool _isDowngrading;
    private string _matrixDowngradeMessage = string.Empty;
    private bool _matrixDowngradeMessageIsSimulated;
    private TorrServerDowngradeRelease? _pendingMatrixDowngrade;
    private TorrServerDowngradeRelease? _selectedMatrixDowngrade;
    private System.Threading.CancellationTokenSource? _downgradeCts;
    private readonly ObservableCollection<TorrServerDowngradeRelease> _olderMatrixReleases = new();

    public ObservableCollection<TorrServerDowngradeRelease> OlderMatrixReleases => _olderMatrixReleases;

    public TorrServerDowngradeRelease? SelectedMatrixDowngrade
    {
        get => _selectedMatrixDowngrade;
        set
        {
            if (Equals(_selectedMatrixDowngrade, value)) return;
            _selectedMatrixDowngrade = value;
            RaisePropertyChanged();
            if (_pendingMatrixDowngrade is not null && !Equals(_pendingMatrixDowngrade, value))
            {
                _pendingMatrixDowngrade = null;
            }
            RaiseMatrixDowngradeState();
        }
    }

    public bool IsMatrixDowngradeTestMode
    {
        get => _isDowngradeTestMode;
        set => SetDowngradeTestModeInternal(value, "manual");
    }

    public bool HasMatrixDowngradeTestMode => _isDowngradeTestMode;

    public string DowngradeTestModeStatusText => _isDowngradeTestMode
        ? Localization.Loc.Get("SettingsPage.Downgrade.TestMode.Status", "Update test mode: automatic installation is paused and downgrade actions are simulated. No files, binaries, versions, or settings are changed.")
        : string.Empty;

    public string MatrixDowngradeActionLabel => _isDowngradeTestMode
        ? Localization.Loc.Get("SettingsPage.Downgrade.Action.Simulate", "Simulate downgrade")
        : Localization.Loc.Get("SettingsPage.Downgrade.Action.Downgrade", "Downgrade");

    public bool IsLoadingOlderMatrixReleases
    {
        get => _isLoadingOlderMatrixReleases;
        private set
        {
            if (_isLoadingOlderMatrixReleases == value) return;
            _isLoadingOlderMatrixReleases = value;
            RaisePropertyChanged();
            RaiseMatrixDowngradeState();
        }
    }

    public bool IsDowngrading => _isDowngrading;

    public string MatrixDowngradeMessage
    {
        get => _matrixDowngradeMessage;
        private set
        {
            if (_matrixDowngradeMessage == value) return;
            _matrixDowngradeMessage = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(HasMatrixDowngradeMessage));
        }
    }

    public bool HasMatrixDowngradeMessage => !string.IsNullOrEmpty(_matrixDowngradeMessage);

    public bool MatrixDowngradeMessageIsSimulated
    {
        get => _matrixDowngradeMessageIsSimulated;
        private set
        {
            if (_matrixDowngradeMessageIsSimulated == value) return;
            _matrixDowngradeMessageIsSimulated = value;
            RaisePropertyChanged();
        }
    }

    public bool ShowMatrixDowngradeConfirm => _pendingMatrixDowngrade is not null && !_isDowngrading;

    public string MatrixDowngradeConfirmMessage => _pendingMatrixDowngrade is null
        ? string.Empty
        : Localization.Loc.Format(
            "SettingsPage.Downgrade.Confirm.Message",
            "Downgrade TorrServer from {0} to {1}? A running server will restart and playback will be interrupted. The older version uses the current server data. If startup fails, the app restores the previous executable. Automatic updates pause in test mode.",
            UpdatesInstalledVersion,
            _pendingMatrixDowngrade.Version);

    public string MatrixDowngradeConfirmLabel => _pendingMatrixDowngrade is null
        ? string.Empty
        : Localization.Loc.Format("SettingsPage.Downgrade.Confirm.Action", "Install {0}", _pendingMatrixDowngrade.Version);

    public bool CanLoadOlderMatrixReleases =>
        !IsTorrServerOperationBusy && !_isLoadingOlderMatrixReleases && _binaryManager is not null;

    public bool CanStartMatrixDowngrade =>
        !IsTorrServerOperationBusy && !_isLoadingOlderMatrixReleases
        && _selectedMatrixDowngrade is not null && _pendingMatrixDowngrade is null
        && _binaryManager is not null && _processManager is not null && _torrServerClient is not null;

    private void SetDowngradeTestModeInternal(bool enabled, string reason)
    {
        if (_isDowngradeTestMode == enabled) return;
        _isDowngradeTestMode = enabled;
        // PM-023: explicit test-mode marker in backend logs; never persisted.
        _logger.Information("TorrServerDowngrade", $"test_mode={(enabled ? "on" : "off")} reason={reason} persisted=false");
        RaisePropertyChanged(nameof(IsMatrixDowngradeTestMode));
        RaisePropertyChanged(nameof(HasMatrixDowngradeTestMode));
        RaisePropertyChanged(nameof(DowngradeTestModeStatusText));
        RaisePropertyChanged(nameof(MatrixDowngradeActionLabel));
        RaiseMatrixDowngradeState();
        if (!enabled && !IsTorrServerOperationBusy && !IsShuttingDown)
        {
            _ = CheckForTorrServerUpdatesAsync();
        }
    }

    private void SetIsDowngrading(bool value)
    {
        if (_isDowngrading == value) return;
        _isDowngrading = value;
        RaisePropertyChanged(nameof(IsDowngrading));
        RaisePropertyChanged(nameof(IsTorrServerOperationBusy));
        RaisePropertyChanged(nameof(CanCheckForTorrServerUpdates));
        RaisePropertyChanged(nameof(CanInstallTorrServerUpdate));
        RaiseMatrixDowngradeState();
    }

    private void RaiseMatrixDowngradeState()
    {
        RaisePropertyChanged(nameof(CanLoadOlderMatrixReleases));
        RaisePropertyChanged(nameof(CanStartMatrixDowngrade));
        RaisePropertyChanged(nameof(ShowMatrixDowngradeConfirm));
        RaisePropertyChanged(nameof(MatrixDowngradeConfirmMessage));
        RaisePropertyChanged(nameof(MatrixDowngradeConfirmLabel));
    }

    private async System.Threading.Tasks.Task<bool> HasActiveTorrServerTasksAsync(
        System.Threading.CancellationToken cancellationToken)
    {
        if (_offlineDownloadCoordinator is not null)
        {
            if (_offlineDownloadCoordinator.HasActiveDownload) return true;
            foreach (var row in _offlineDownloadCoordinator.Rows)
            {
                if (row.Status == OfflineDownloadStatus.Queued) return true;
            }
        }
        if (_torrServerClient is not null)
        {
            try
            {
                var torrents = await _torrServerClient.ListTorrentsAsync(cancellationToken).ConfigureAwait(true);
                foreach (var torrent in torrents)
                {
                    if (torrent.IsActive) return true;
                }
            }
            catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // A probe failure is not proof of active work; do not block
                // manual checks, and the policy gate still requires opt-in.
            }
        }
        return false;
    }

    public async System.Threading.Tasks.Task LoadOlderMatrixReleasesAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (IsShuttingDown || _binaryManager is null || IsTorrServerOperationBusy || _isLoadingOlderMatrixReleases) return;
        IsLoadingOlderMatrixReleases = true;
        MatrixDowngradeMessage = string.Empty;
        MatrixDowngradeMessageIsSimulated = false;
        _olderMatrixReleases.Clear();
        SelectedMatrixDowngrade = null;
        try
        {
            var path = await TorrServe.Windows.Settings.TorrServerBinarySettings
                .GetAsync(_store, cancellationToken)
                .ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
            {
                MatrixDowngradeMessage = Localization.Loc.Get(
                    "SettingsPage.Downgrade.NoExecutable",
                    "Choose a TorrServer executable in Server before looking for older versions.");
                return;
            }
            var installed = await _binaryManager.GetInstalledVersionAsync(path, cancellationToken).ConfigureAwait(true);
            if (installed is null)
            {
                MatrixDowngradeMessage = Localization.Loc.Get(
                    "SettingsPage.Downgrade.VersionUnavailable",
                    "The selected TorrServer executable did not report a MatriX version.");
                return;
            }
            UpdatesInstalledVersion = installed.DisplayName;
            var releases = await _binaryManager.GetDowngradesAsync(path, cancellationToken).ConfigureAwait(true);
            foreach (var release in releases) _olderMatrixReleases.Add(release);
            if (_olderMatrixReleases.Count == 0)
            {
                MatrixDowngradeMessage = Localization.Loc.Get(
                    "SettingsPage.Downgrade.None",
                    "No older stable TorrServer release was found in the latest 100 releases.");
                return;
            }
            SelectedMatrixDowngrade = _olderMatrixReleases[0];
        }
        catch (System.OperationCanceledException)
        {
        }
        catch (System.Exception ex)
        {
            _logger.Warning("TorrServerDowngrade", $"older release discovery failed error={ex.GetType().Name}");
            MatrixDowngradeMessage = Localization.Loc.Format(
                "SettingsPage.Downgrade.LoadFailed",
                "Could not load older versions: {0}",
                ex.Message);
        }
        finally
        {
            IsLoadingOlderMatrixReleases = false;
        }
    }

    /// <summary>Downgrade button click: starts simulation in test mode, or opens the inline confirmation step.</summary>
    public void RequestMatrixDowngrade()
    {
        if (IsShuttingDown || IsTorrServerOperationBusy || _isLoadingOlderMatrixReleases) return;
        var target = _selectedMatrixDowngrade;
        if (target is null) return;
        if (_isDowngradeTestMode)
        {
            _ = ExecuteMatrixDowngradeAsync(target, simulated: true);
            return;
        }
        _pendingMatrixDowngrade = target;
        RaiseMatrixDowngradeState();
    }

    public void CancelMatrixDowngradeConfirm()
    {
        if (_pendingMatrixDowngrade is null) return;
        _pendingMatrixDowngrade = null;
        RaiseMatrixDowngradeState();
    }

    public System.Threading.Tasks.Task ConfirmMatrixDowngradeAsync()
    {
        var target = _pendingMatrixDowngrade;
        if (target is null) return System.Threading.Tasks.Task.CompletedTask;
        _pendingMatrixDowngrade = null;
        RaiseMatrixDowngradeState();
        return ExecuteMatrixDowngradeAsync(target, simulated: false);
    }

    public void CancelMatrixDowngrade()
    {
        try { _downgradeCts?.Cancel(); }
        catch (System.ObjectDisposedException) { }
    }

    private async System.Threading.Tasks.Task ExecuteMatrixDowngradeAsync(
        TorrServerDowngradeRelease target, bool simulated)
    {
        if (IsShuttingDown) return;
        using var operation = TryBeginUpdateOperation();
        if (operation is null) return;
        if (_binaryManager is null || _processManager is null || _torrServerClient is null
            || IsCheckingForTorrServerUpdates || IsInstallingTorrServerUpdate || _isDowngrading)
        {
            return;
        }

        string? path;
        try
        {
            path = await TorrServe.Windows.Settings.TorrServerBinarySettings
                .GetAsync(_store, System.Threading.CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (System.Exception ex)
        {
            _logger.Warning("TorrServerDowngrade", $"settings read failed error={ex.GetType().Name}");
            MatrixDowngradeMessage = Localization.Loc.Format(
                "SettingsPage.Downgrade.Result.Failed", "Downgrade failed: {0}", ex.Message);
            return;
        }
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            MatrixDowngradeMessage = Localization.Loc.Get(
                "SettingsPage.Downgrade.NoExecutable",
                "Choose a TorrServer executable in Server before looking for older versions.");
            return;
        }

        var available = System.Linq.Enumerable.ToArray(_olderMatrixReleases);
        var controller = new TorrServe.Windows.Services.TorrServerDowngradeController(
            _binaryManager, _processManager, _torrServerClient, _store, _logger);

        if (simulated)
        {
            SetIsDowngrading(true);
            MatrixDowngradeMessageIsSimulated = true;
            try
            {
                var outcome = await controller
                    .ExecuteAsync(path, target, available, simulated: true, progress: null, _shutdownCts.Token)
                    .ConfigureAwait(true);
                ApplySimulatedDowngradeOutcome(outcome);
            }
            catch (System.Exception ex)
            {
                _logger.Warning("TorrServerDowngrade", $"simulation failed error={ex.GetType().Name}");
                MatrixDowngradeMessageIsSimulated = true;
                MatrixDowngradeMessage = Localization.Loc.Format(
                    "SettingsPage.Downgrade.Result.SimulatedFailed", "Test mode (simulated): downgrade could not be simulated: {0}", ex.Message);
            }
            finally
            {
                SetIsDowngrading(false);
            }
            return;
        }

        SetIsDowngrading(true);
        _downgradeCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        var token = _downgradeCts.Token;
        var previousAvailable = _availableTorrServerUpdate;
        var executableSelectionChanged = false;
        SetAvailableTorrServerUpdate(null);
        MatrixDowngradeMessage = string.Empty;
        MatrixDowngradeMessageIsSimulated = false;
        TorrServerUpdateProgress = 0;
        TorrServerUpdateProgressText = Localization.Loc.Get("SettingsPage.Downgrade.Progress.Preparing", "Preparing downgrade...");
        TorrServerUpdateActivity = new TorrServerUpdateActivity(
            TorrServerUpdateActivityStage.Preparing, 0.03, target.Version, TorrServerUpdateActivityKind.Downgrade);
        _notificationDispatcher?.SetServerLifecycleSuppressed(true);
        var installed = false;
        try
        {
            var progress = new System.Progress<double>(value =>
            {
                // S2-DEF-01: same percent quantization as the update path.
                var percent = Math.Clamp((int)Math.Round(value * 100), 0, 100);
                TorrServerUpdateProgress = percent / 100.0;
                TorrServerUpdateProgressText = Localization.Loc.Format(
                    "SettingsPage.Downgrade.Progress.Downloading", "Downloading {0}%", percent);
                if (TorrServerUpdateActivity is { Kind: TorrServerUpdateActivityKind.Downgrade, Stage: TorrServerUpdateActivityStage.Preparing or TorrServerUpdateActivityStage.Downloading })
                {
                    var nextActivity = new TorrServerUpdateActivity(
                        TorrServerUpdateActivityStage.Downloading, Math.Round(0.06 + ((percent / 100.0) * 0.84), 3), target.Version, TorrServerUpdateActivityKind.Downgrade);
                    if (!Equals(TorrServerUpdateActivity, nextActivity))
                        TorrServerUpdateActivity = nextActivity;
                }
            });
            var outcome = await controller
                .ExecuteAsync(path, target, available, simulated: false, progress: progress, cancellationToken: token)
                .ConfigureAwait(true);

            switch (outcome.Status)
            {
                case TorrServerDowngradeStatus.Installed:
                    installed = true;
                    executableSelectionChanged = true;
                    ClearLoadedServerSettings();
                    _failedAutomaticTorrServerVersion = null;
                    UpdatesInstalledVersion = outcome.TargetVersion ?? target.Version;
                    if (!string.IsNullOrWhiteSpace(outcome.InstalledExecutablePath))
                        TorrServerExecutableChanged?.Invoke(this, outcome.InstalledExecutablePath!);
                    _olderMatrixReleases.Clear();
                    SelectedMatrixDowngrade = null;
                    SetAvailableTorrServerUpdate(null);
                    MatrixDowngradeMessageIsSimulated = false;
                    MatrixDowngradeMessage = Localization.Loc.Format(
                        "SettingsPage.Downgrade.Result.Installed",
                        "Real downgrade installed {0}. The previous executable was retained. Automatic updates are paused in test mode until you end test mode or restart the app.",
                        target.Version);
                    // Match the reference downgrade test pause without letting
                    // automatic updates immediately re-upgrade.
                    SetDowngradeTestModeInternal(true, "downgrade_completed");
                    _notificationDispatcher?.NotifyTorrServerUpdated(target.Version);
                    var completed = new TorrServerUpdateActivity(
                        TorrServerUpdateActivityStage.Completed, 1, target.Version, TorrServerUpdateActivityKind.Downgrade);
                    TorrServerUpdateActivity = completed;
                    _ = ClearCompletedTorrServerUpdateActivityAsync(completed);
                    ReportFeedback(InfoBarSeverity.Success,
                        Localization.Loc.Get("SettingsPage.Downgrade.Feedback.Title", "TorrServer downgrade"),
                        MatrixDowngradeMessage);
                    break;
                case TorrServerDowngradeStatus.Cancelled:
                    MatrixDowngradeMessage = Localization.Loc.Get(
                        "SettingsPage.Downgrade.Result.Cancelled", "Downgrade cancelled. Nothing was changed.");
                    ReportFeedback(InfoBarSeverity.Informational,
                        Localization.Loc.Get("SettingsPage.Downgrade.Feedback.Title", "TorrServer downgrade"),
                        MatrixDowngradeMessage);
                    break;
                case TorrServerDowngradeStatus.Rejected:
                    MatrixDowngradeMessage = FormatDowngradeRejection(outcome);
                    ReportFeedback(InfoBarSeverity.Warning,
                        Localization.Loc.Get("SettingsPage.Downgrade.Feedback.Title", "TorrServer downgrade"),
                        MatrixDowngradeMessage);
                    break;
                default:
                    MatrixDowngradeMessage = Localization.Loc.Format(
                        "SettingsPage.Downgrade.Result.Failed",
                        "Downgrade failed: {0}",
                        outcome.Error ?? Localization.Loc.Get("SettingsPage.Downgrade.Result.UnknownError", "unknown error"));
                    ReportFeedback(InfoBarSeverity.Error,
                        Localization.Loc.Get("SettingsPage.Downgrade.Feedback.FailedTitle", "TorrServer downgrade failed"),
                        MatrixDowngradeMessage);
                    _notificationDispatcher?.NotifyCriticalError(MatrixDowngradeMessage);
                    break;
            }
        }
        catch (System.OperationCanceledException)
        {
            MatrixDowngradeMessage = Localization.Loc.Get(
                "SettingsPage.Downgrade.Result.Cancelled", "Downgrade cancelled. Nothing was changed.");
            ReportFeedback(InfoBarSeverity.Informational,
                Localization.Loc.Get("SettingsPage.Downgrade.Feedback.Title", "TorrServer downgrade"),
                MatrixDowngradeMessage);
        }
        catch (System.Exception ex)
        {
            _logger.Warning("TorrServerDowngrade", $"downgrade failed error={ex.GetType().Name}");
            MatrixDowngradeMessage = Localization.Loc.Format(
                "SettingsPage.Downgrade.Result.Failed", "Downgrade failed: {0}", ex.Message);
            ReportFeedback(InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Downgrade.Feedback.FailedTitle", "TorrServer downgrade failed"),
                MatrixDowngradeMessage);
            _notificationDispatcher?.NotifyCriticalError(MatrixDowngradeMessage);
        }
        finally
        {
            _notificationDispatcher?.SetServerLifecycleSuppressed(false);
            if (!installed && previousAvailable is not null)
            {
                SetAvailableTorrServerUpdate(previousAvailable);
            }
            if (executableSelectionChanged)
            {
                ClearLoadedServerSettings();
            }
            _downgradeCts?.Dispose();
            _downgradeCts = null;
            SetIsDowngrading(false);
            TorrServerUpdateProgress = 0;
            TorrServerUpdateProgressText = string.Empty;
            if (TorrServerUpdateActivity is { IsCompleted: false })
            {
                TorrServerUpdateActivity = null;
            }
        }
    }

    private void ApplySimulatedDowngradeOutcome(TorrServerDowngradeOutcome outcome)
    {
        MatrixDowngradeMessageIsSimulated = true;
        switch (outcome.Status)
        {
            case TorrServerDowngradeStatus.Simulated:
                MatrixDowngradeMessage = Localization.Loc.Format(
                    "SettingsPage.Downgrade.Result.Simulated",
                    "Test mode (simulated): downgrade from {0} to {1} was NOT applied. No files, binaries, server, version, or settings were changed. Steps that would run: {2}.",
                    outcome.InstalledVersion ?? UpdatesInstalledVersion,
                    outcome.TargetVersion ?? "-",
                    FormatDowngradeSteps(outcome.Steps));
                ReportFeedback(InfoBarSeverity.Informational,
                    Localization.Loc.Get("SettingsPage.Downgrade.Feedback.SimulatedTitle", "Downgrade test mode (simulated)"),
                    MatrixDowngradeMessage);
                break;
            case TorrServerDowngradeStatus.Rejected:
                MatrixDowngradeMessage = Localization.Loc.Format(
                    "SettingsPage.Downgrade.Result.SimulatedRejected",
                    "Test mode (simulated): downgrade rejected: {0}",
                    FormatDowngradeRejection(outcome));
                ReportFeedback(InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.Downgrade.Feedback.SimulatedTitle", "Downgrade test mode (simulated)"),
                    MatrixDowngradeMessage);
                break;
            default:
                MatrixDowngradeMessage = Localization.Loc.Format(
                    "SettingsPage.Downgrade.Result.SimulatedFailed",
                    "Test mode (simulated): downgrade could not be simulated: {0}",
                    outcome.Error ?? Localization.Loc.Get("SettingsPage.Downgrade.Result.UnknownError", "unknown error"));
                ReportFeedback(InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.Downgrade.Feedback.SimulatedTitle", "Downgrade test mode (simulated)"),
                    MatrixDowngradeMessage);
                break;
        }
    }

    private static string FormatDowngradeRejection(TorrServerDowngradeOutcome outcome)
    {
        switch (outcome.Rejection)
        {
            case TorrServerDowngradeRejection.MissingExecutable:
                return Localization.Loc.Get("SettingsPage.Downgrade.Rejection.MissingExecutable", "no TorrServer executable is selected.");
            case TorrServerDowngradeRejection.InstalledVersionUnavailable:
                return Localization.Loc.Get("SettingsPage.Downgrade.Rejection.VersionUnavailable", "the installed version could not be determined.");
            case TorrServerDowngradeRejection.MissingTarget:
                return Localization.Loc.Get("SettingsPage.Downgrade.Rejection.MissingTarget", "no target version was selected.");
            case TorrServerDowngradeRejection.TargetNotInAvailableList:
                return Localization.Loc.Get("SettingsPage.Downgrade.Rejection.NotInList", "the selected version is not in the discovered older-release list.");
            case TorrServerDowngradeRejection.InvalidTargetVersion:
                return Localization.Loc.Get("SettingsPage.Downgrade.Rejection.InvalidVersion", "the selected release has an invalid version tag.");
            case TorrServerDowngradeRejection.TagVersionMismatch:
                return Localization.Loc.Get("SettingsPage.Downgrade.Rejection.TagMismatch", "the release tag and version do not match.");
            case TorrServerDowngradeRejection.TargetNotOlder:
                return Localization.Loc.Get("SettingsPage.Downgrade.Rejection.NotOlder", "the selected version is not older than the installed version.");
            case TorrServerDowngradeRejection.SelectionChanged:
                return Localization.Loc.Get("SettingsPage.Downgrade.Rejection.SelectionChanged", "the selected TorrServer executable changed before the downgrade could be applied.");
            default:
                return Localization.Loc.Get("SettingsPage.Downgrade.Result.UnknownError", "unknown error");
        }
    }

    private static string FormatDowngradeSteps(System.Collections.Generic.IReadOnlyList<TorrServerDowngradeStep> steps)
    {
        if (steps is null || steps.Count == 0) return string.Empty;
        var labels = new System.Collections.Generic.List<string>(steps.Count);
        foreach (var step in steps) labels.Add(FormatDowngradeStep(step));
        return string.Join(" -> ", labels);
    }

    private static string FormatDowngradeStep(TorrServerDowngradeStep step)
    {
        switch (step)
        {
            case TorrServerDowngradeStep.ValidateTarget:
                return Localization.Loc.Get("SettingsPage.Downgrade.Step.Validate", "validate target");
            case TorrServerDowngradeStep.DownloadAndVerify:
                return Localization.Loc.Get("SettingsPage.Downgrade.Step.Download", "download and verify (host allowlist, checksum, PE x64, version)");
            case TorrServerDowngradeStep.RetainPrevious:
                return Localization.Loc.Get("SettingsPage.Downgrade.Step.Retain", "retain previous executable");
            case TorrServerDowngradeStep.StopServer:
                return Localization.Loc.Get("SettingsPage.Downgrade.Step.Stop", "stop TorrServer");
            case TorrServerDowngradeStep.ApplyBinary:
                return Localization.Loc.Get("SettingsPage.Downgrade.Step.Apply", "select older executable");
            case TorrServerDowngradeStep.StartAndHealthCheck:
                return Localization.Loc.Get("SettingsPage.Downgrade.Step.Start", "start and health-check (12 s)");
            case TorrServerDowngradeStep.RestorePreviousOnFailure:
                return Localization.Loc.Get("SettingsPage.Downgrade.Step.Restore", "restore previous on failure");
            case TorrServerDowngradeStep.Complete:
                return Localization.Loc.Get("SettingsPage.Downgrade.Step.Complete", "complete");
            default:
                return step.ToString();
        }
    }

    // PM-006: TorrServe NT application self-update (portable ZIP) and What's New.
    // All network and ZIP work is delegated to AppUpdateManager; applying is
    // performed only after the app exits by the narrow helper. The VM never
    // touches install files itself.
    private AppUpdateRelease? _availableAppUpdate;
    private StagedAppUpdate? _stagedAppUpdate;
    private AppUpdateApplySchedule? _appUpdateApplySchedule;
    private bool _isScoopManagedApp;
    private bool _isCheckingForAppUpdate;
    private bool _isDownloadingAppUpdate;
    private bool _isApplyPending;
    private double _appUpdateProgress;
    private string _appUpdateProgressText = string.Empty;
    private string _appUpdateStatusMessage = string.Empty;
    private string _whatsNewVersion = string.Empty;
    private string _whatsNewBody = string.Empty;
    private bool _hasWhatsNew;
    private bool _hasIncompleteRollback;

    public string CurrentAppVersion
    {
        get
        {
            var current = AppUpdateStartup.CurrentVersion();
            return current is null ? "-" : "v" + current;
        }
    }

    public bool IsScoopManagedApp => _isScoopManagedApp;

    public bool ShowAvailableAppUpdate => _availableAppUpdate is not null;

    public string AvailableAppUpdateVersion =>
        _availableAppUpdate is null ? string.Empty : "v" + _availableAppUpdate.Version;

    public string AvailableAppUpdateNotes => _availableAppUpdate?.ReleaseNotes ?? string.Empty;

    public bool IsCheckingForAppUpdate
    {
        get => _isCheckingForAppUpdate;
        private set
        {
            if (_isCheckingForAppUpdate == value) return;
            _isCheckingForAppUpdate = value;
            RaisePropertyChanged();
            RaiseAppUpdateButtonState();
        }
    }

    public bool IsDownloadingAppUpdate
    {
        get => _isDownloadingAppUpdate;
        private set
        {
            if (_isDownloadingAppUpdate == value) return;
            _isDownloadingAppUpdate = value;
            RaisePropertyChanged();
            RaiseAppUpdateButtonState();
        }
    }

    public bool IsApplyPending
    {
        get => _isApplyPending;
        private set
        {
            if (_isApplyPending == value) return;
            _isApplyPending = value;
            RaisePropertyChanged();
            RaiseAppUpdateButtonState();
        }
    }

    public bool CanCheckForAppUpdate =>
        _appUpdateManager is not null && !_isCheckingForAppUpdate && !_isDownloadingAppUpdate && !_isApplyPending;

    public bool CanInstallAppUpdate =>
        _appUpdateManager is not null && _appUpdateInstaller is not null && _availableAppUpdate is not null
        && !_isCheckingForAppUpdate && !_isDownloadingAppUpdate && !_isApplyPending;

    public bool ShowAppUpdateInstallButton => _availableAppUpdate is not null && !_isApplyPending;

    public bool ShowAppUpdateRestartButton => _isApplyPending;

    public bool CanRestartToApplyAppUpdate => _isApplyPending && !_isDownloadingAppUpdate;

    public bool HasIncompleteRollback
    {
        get => _hasIncompleteRollback;
        private set
        {
            if (_hasIncompleteRollback == value) return;
            _hasIncompleteRollback = value;
            RaisePropertyChanged();
        }
    }

    public double AppUpdateProgress
    {
        get => _appUpdateProgress;
        private set
        {
            if (_appUpdateProgress == value) return;
            _appUpdateProgress = value;
            RaisePropertyChanged();
        }
    }

    public string AppUpdateProgressText
    {
        get => _appUpdateProgressText;
        private set
        {
            if (_appUpdateProgressText == value) return;
            _appUpdateProgressText = value;
            RaisePropertyChanged();
        }
    }

    public string AppUpdateStatusText =>
        string.IsNullOrEmpty(_appUpdateStatusMessage)
            ? Localization.Loc.Get("SettingsPage.AppUpdates.Status.Idle", "Check for a newer release from GitHub.")
            : _appUpdateStatusMessage;

    public bool HasWhatsNew => _hasWhatsNew;

    public string WhatsNewTitle =>
        string.IsNullOrEmpty(_whatsNewVersion)
            ? Localization.Loc.Get("SettingsPage.AppUpdates.WhatsNew.Title", "What's new")
            : Localization.Loc.Format("SettingsPage.AppUpdates.WhatsNew.Title", "What's new in {0}", "v" + _whatsNewVersion);

    public string WhatsNewBody => _whatsNewBody;

    public async System.Threading.Tasks.Task LoadAppUpdateStateAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        try
        {
            var scoop = ScoopInstallDetector.IsScoopManaged(AppContext.BaseDirectory);
            if (_isScoopManagedApp != scoop)
            {
                _isScoopManagedApp = scoop;
                RaisePropertyChanged(nameof(IsScoopManagedApp));
                RaiseAppUpdateButtonState();
            }
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] Scoop detection failed: {ex.GetType().Name}");
        }

        if (_whatsNewService is null) return;
        try
        {
            var updatesDir = _appUpdateInstaller?.UpdatesDirectory ?? TorrServe.Windows.Storage.StoragePaths.UpdatesDirectory;
            var journal = AppUpdateStateStore.ReadJournal(updatesDir);
            HasIncompleteRollback = journal is not null && AppUpdateApplyEngine.IsRollbackIncomplete(journal);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] Update journal state read failed: {ex.GetType().Name}");
        }

        try
        {
            var last = _whatsNewService.GetLastApplyResult();
            if (last is not null && string.IsNullOrEmpty(_appUpdateStatusMessage))
            {
                var message = string.Equals(last.Status, "Success", System.StringComparison.OrdinalIgnoreCase)
                    ? Localization.Loc.Format("SettingsPage.AppUpdates.Status.Installed", "Version {0} was installed.", "v" + last.Version)
                    : last.Message;
                SetAppUpdateStatus(message);
            }
            var pending = await _whatsNewService.GetPendingAsync(cancellationToken).ConfigureAwait(true);
            ApplyWhatsNew(pending);
        }
        catch (System.OperationCanceledException) { }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] What's New load failed: {ex.GetType().Name}");
        }
    }

    public async System.Threading.Tasks.Task CheckForAppUpdateAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (_appUpdateManager is null || _isCheckingForAppUpdate || _isDownloadingAppUpdate) return;
        if (_isScoopManagedApp)
        {
            var guidance = Localization.Loc.Get(
                "SettingsPage.AppUpdates.ScoopGuidance",
                "This installation is managed by Scoop. Update it with 'scoop update torrserve-nt' instead of the in-app updater.");
            SetAppUpdateStatus(guidance);
            ReportFeedback(InfoBarSeverity.Warning, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), guidance);
            return;
        }
        IsCheckingForAppUpdate = true;
        SetAppUpdateStatus(Localization.Loc.Get("SettingsPage.AppUpdates.Status.Checking", "Checking for updates..."));
        try
        {
            var current = AppUpdateStartup.CurrentVersion()
                ?? throw new AppUpdateException(AppUpdateErrorKind.Unknown, "The current application version could not be determined.");
            var update = await _appUpdateManager.CheckForUpdateAsync(current, cancellationToken).ConfigureAwait(true);
            if (update is null)
            {
                SetAvailableAppUpdate(null);
                var upToDate = Localization.Loc.Format("SettingsPage.AppUpdates.Status.UpToDate", "You are running the latest version ({0}).", "v" + current);
                SetAppUpdateStatus(upToDate);
                ReportFeedback(InfoBarSeverity.Informational, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), upToDate);
                return;
            }
            SetAvailableAppUpdate(update);
            var available = Localization.Loc.Format("SettingsPage.AppUpdates.Status.Available", "Version {0} is available.", "v" + update.Version);
            SetAppUpdateStatus(available);
            ReportFeedback(InfoBarSeverity.Informational, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), available);
        }
        catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (AppUpdateException ex)
        {
            var message = DescribeAppUpdateError(ex);
            SetAppUpdateStatus(message);
            ReportFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), message);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] App update check failed: {ex.GetType().Name}");
            var message = Localization.Loc.Get("AppUpdate.Error.Unknown", "The update check failed.");
            SetAppUpdateStatus(message);
            ReportFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), message);
        }
        finally
        {
            IsCheckingForAppUpdate = false;
        }
    }

    public async System.Threading.Tasks.Task DownloadAndInstallAppUpdateAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        var update = _availableAppUpdate;
        if (update is null || _appUpdateManager is null || _appUpdateInstaller is null
            || _isDownloadingAppUpdate || _isApplyPending) return;
        IsDownloadingAppUpdate = true;
        AppUpdateProgress = 0;
        AppUpdateProgressText = Localization.Loc.Format("SettingsPage.AppUpdates.Progress.Downloading", "Downloading {0}%", 0);
        SetAppUpdateStatus(Localization.Loc.Get("SettingsPage.AppUpdates.Status.Downloading", "Downloading and verifying the update..."));
        try
        {
            var progress = new System.Progress<AppUpdateProgress>(value =>
            {
                AppUpdateProgress = value.Fraction;
                AppUpdateProgressText = value.Stage switch
                {
                    AppUpdateStage.Downloading => Localization.Loc.Format(
                        "SettingsPage.AppUpdates.Progress.Downloading", "Downloading {0}%", System.Math.Round(value.Fraction * 100)),
                    AppUpdateStage.Verifying => Localization.Loc.Get(
                        "SettingsPage.AppUpdates.Progress.Verifying", "Verifying SHA-256 checksum..."),
                    _ => Localization.Loc.Get("SettingsPage.AppUpdates.Progress.Extracting", "Validating and extracting the update..."),
                };
            });
            var staged = await _appUpdateManager.DownloadAndStageAsync(update, progress, cancellationToken).ConfigureAwait(true);
            _stagedAppUpdate = staged;
            var current = AppUpdateStartup.CurrentVersion()
                ?? throw new AppUpdateException(AppUpdateErrorKind.Unknown, "The current application version could not be determined.");
            var schedule = await _appUpdateInstaller
                .PrepareApplyAsync(staged, current, AppContext.BaseDirectory, cancellationToken)
                .ConfigureAwait(true);
            _appUpdateApplySchedule = schedule;
            IsApplyPending = true;
            var ready = Localization.Loc.Format(
                "SettingsPage.AppUpdates.Status.ReadyToInstall",
                "Version {0} is downloaded and verified. Restart to install it.",
                "v" + update.Version);
            SetAppUpdateStatus(ready);
            ReportFeedback(InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), ready);
        }
        catch (System.OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (AppUpdateException ex)
        {
            _stagedAppUpdate = null;
            if (ex.Kind == AppUpdateErrorKind.RollbackIncomplete) HasIncompleteRollback = true;
            var message = DescribeAppUpdateError(ex);
            SetAppUpdateStatus(message);
            ReportFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), message);
        }
        catch (System.Exception ex)
        {
            _stagedAppUpdate = null;
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] App update download failed: {ex.GetType().Name}");
            var message = Localization.Loc.Get("AppUpdate.Error.Unknown", "The update could not be downloaded.");
            SetAppUpdateStatus(message);
            ReportFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), message);
        }
        finally
        {
            IsDownloadingAppUpdate = false;
            AppUpdateProgress = 0;
            AppUpdateProgressText = string.Empty;
        }
    }

    public async System.Threading.Tasks.Task ApplyPendingAppUpdateAsync()
    {
        var schedule = _appUpdateApplySchedule;
        if (schedule is null || _appUpdateInstaller is null || _isDownloadingAppUpdate) return;
        if (!_appUpdateInstaller.StartHelper(schedule, System.Environment.ProcessId))
        {
            _appUpdateApplySchedule = null;
            _stagedAppUpdate = null;
            IsApplyPending = false;
            var failed = Localization.Loc.Get(
                "SettingsPage.AppUpdates.Status.HelperFailed",
                "The update helper could not be started. The current version was kept.");
            SetAppUpdateStatus(failed);
            ReportFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), failed);
            return;
        }
        SetAppUpdateStatus(Localization.Loc.Get("SettingsPage.AppUpdates.Status.Restarting", "Restarting to finish the update..."));
        // The helper waits for this process to exit before touching any file.
        if (Microsoft.UI.Xaml.Application.Current is TorrServe.Windows.App)
        {
            await App.ShutdownAsync();
        }
    }

    public async System.Threading.Tasks.Task RetryIncompleteRollbackAsync()
    {
        var updatesDir = _appUpdateInstaller?.UpdatesDirectory ?? TorrServe.Windows.Storage.StoragePaths.UpdatesDirectory;
        if (!AppUpdateStartup.TryRetryRollback(System.Environment.ProcessId, updatesDir))
        {
            var failed = Localization.Loc.Get(
                "SettingsPage.AppUpdates.Status.RetryRollbackFailed",
                "The update helper could not be started to retry the rollback. The backup is still kept.");
            SetAppUpdateStatus(failed);
            ReportFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), failed);
            return;
        }
        SetAppUpdateStatus(Localization.Loc.Get(
            "SettingsPage.AppUpdates.Status.RecoveryRestarting",
            "Restarting to finish recovery..."));
        // The rollback helper waits for this process to exit before touching files.
        if (Microsoft.UI.Xaml.Application.Current is TorrServe.Windows.App)
        {
            await App.ShutdownAsync();
        }
    }

    public void ConfirmManualRollbackRecovery()
    {
        var updatesDir = _appUpdateInstaller?.UpdatesDirectory ?? TorrServe.Windows.Storage.StoragePaths.UpdatesDirectory;
        var result = AppUpdateApplyEngine.ConfirmManualRollbackRecovery(updatesDir);
        if (result is null)
        {
            var failed = Localization.Loc.Get(
                "SettingsPage.AppUpdates.Status.ManualRestoreFailed",
                "The incomplete update state could not be cleared. Close other update actions and try again.");
            SetAppUpdateStatus(failed);
            ReportFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), failed);
            return;
        }
        HasIncompleteRollback = false;
        SetAppUpdateStatus(result.Message);
        ReportFeedback(InfoBarSeverity.Informational, Localization.Loc.Get("SettingsPage.AppUpdates.Feedback.Title", "App updates"), result.Message);
    }

    public async System.Threading.Tasks.Task AcknowledgeWhatsNewAsync(
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (_whatsNewService is null || !_hasWhatsNew) return;
        try
        {
            await _whatsNewService.AcknowledgeAsync(_whatsNewVersion, cancellationToken).ConfigureAwait(true);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] What's New acknowledgement failed: {ex.GetType().Name}");
        }
        _hasWhatsNew = false;
        RaisePropertyChanged(nameof(HasWhatsNew));
    }

    private void ApplyWhatsNew(AppWhatsNewRecord? record)
    {
        if (record is null)
        {
            if (_hasWhatsNew)
            {
                _hasWhatsNew = false;
                RaisePropertyChanged(nameof(HasWhatsNew));
            }
            return;
        }
        _whatsNewVersion = record.Version;
        _whatsNewBody = record.ReleaseNotes ?? string.Empty;
        _hasWhatsNew = true;
        RaisePropertyChanged(nameof(WhatsNewTitle));
        RaisePropertyChanged(nameof(WhatsNewBody));
        RaisePropertyChanged(nameof(HasWhatsNew));
    }

    private void SetAvailableAppUpdate(AppUpdateRelease? update)
    {
        _availableAppUpdate = update;
        RaisePropertyChanged(nameof(ShowAvailableAppUpdate));
        RaisePropertyChanged(nameof(AvailableAppUpdateVersion));
        RaisePropertyChanged(nameof(AvailableAppUpdateNotes));
        RaiseAppUpdateButtonState();
    }

    private void SetAppUpdateStatus(string message)
    {
        _appUpdateStatusMessage = message;
        RaisePropertyChanged(nameof(AppUpdateStatusText));
    }

    private void RaiseAppUpdateButtonState()
    {
        RaisePropertyChanged(nameof(CanCheckForAppUpdate));
        RaisePropertyChanged(nameof(CanInstallAppUpdate));
        RaisePropertyChanged(nameof(ShowAppUpdateInstallButton));
        RaisePropertyChanged(nameof(ShowAppUpdateRestartButton));
        RaisePropertyChanged(nameof(CanRestartToApplyAppUpdate));
    }

    private static string DescribeAppUpdateError(AppUpdateException ex)
        => Localization.Loc.Get("AppUpdate.Error." + ex.Kind, ex.Message);

    // TSB-2: keep the completed checkmark briefly (macOS 1.4 s,
    // AppDelegate+Actions.swift:302-318), then drop the activity.
    private async System.Threading.Tasks.Task ClearCompletedTorrServerUpdateActivityAsync(
        TorrServerUpdateActivity completed)
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(System.TimeSpan.FromMilliseconds(1400)).ConfigureAwait(true);
            if (ReferenceEquals(_torrServerUpdateActivity, completed))
                TorrServerUpdateActivity = null;
        }
        catch
        {
            // Best-effort timer; the next update or exit clears the state.
        }
    }

    private async System.Threading.Tasks.Task SaveAutoUpdateTorrServerAsync(bool enabled)
    {
        try
        {
            await TorrServe.Windows.Settings.TorrServerUpdateSettings
                .SetAutoUpdateAsync(_store, enabled)
                .ConfigureAwait(false);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveAutoUpdateTorrServer failed: {ex.GetType().Name}");
        }
    }

    // S-B (Settings → Server → Storage metrics + Clear cache): mirror of
    // macOS MainWindowView.swift:508-535 storageUsageText/freeSpaceText/diskCacheText
    // formatters. Local copy because the only other byte formatter in the
    // solution lives inside Core.Models.TorrentFile and pulling it into
    // the Settings VM would force a Core → UI dependency that the build
    // does not need today.
    private static string FormatBytes(long bytes)
    {
        const double KB = 1024.0;
        const double MB = KB * 1024.0;
        const double GB = MB * 1024.0;
        const double TB = GB * 1024.0;
        if (bytes <= 0) return "—";
        if (bytes >= TB) return $"{bytes / TB:F2} TB";
        if (bytes >= GB) return $"{bytes / GB:F2} GB";
        if (bytes >= MB) return $"{bytes / MB:F1} MB";
        if (bytes >= KB) return $"{bytes / KB:F1} KB";
        return $"{bytes} B";
    }

    // S-B: storage snapshot state. Mirrors MainWindowModel.storage
    // (TorrServerStorageSnapshot) which feeds the macOS Server card's
    // Buffer / Disk cache / Free space rows.
    private TorrServe.Core.Models.TorrServerStorageSnapshot _storage = TorrServe.Core.Models.TorrServerStorageSnapshot.Empty;
    public TorrServe.Core.Models.TorrServerStorageSnapshot Storage
    {
        get => _storage;
        private set
        {
            if (ReferenceEquals(_storage, value)) return;
            _storage = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(BufferDisplay));
            RaisePropertyChanged(nameof(CacheCapacityDisplay));
            RaisePropertyChanged(nameof(DiskCacheDisplay));
            RaisePropertyChanged(nameof(DiskCacheStateDisplay));
            RaisePropertyChanged(nameof(FreeSpaceDisplay));
            RaisePropertyChanged(nameof(FreeSpaceBrush));
            RaisePropertyChanged(nameof(HasStorageData));
            RaisePropertyChanged(nameof(StorageNoteDisplay));
            RaisePropertyChanged(nameof(HasStorageNote));
            RaisePropertyChanged(nameof(CanBeginClearCache));
        }
    }

    // S-B close-out: a snapshot whose /torrents read failed has no valid used
    // bytes, so show "-" instead of presenting the zero default as a measurement.
    public string BufferDisplay =>
        !Storage.TorrentsAvailable
            ? "-"
            : Storage.CacheCapacity > 0
                ? $"{FormatBytes(Storage.CacheUsed)} / {FormatBytes(Storage.CacheCapacity)}"
                : FormatBytes(Storage.CacheUsed);

    public string CacheCapacityDisplay => FormatBytes(Storage.CacheCapacity);

    // Mirrors macOS MainWindowView.swift:521-528: disk cache shows the size
    // when enabled, "Disabled" when off, and "Unavailable" when /settings
    // failed. The row's second TextBlock carries the caption.
    public string DiskCacheDisplay => Storage.SettingsAvailable && Storage.DiskCacheEnabled
        ? FormatBytes(Storage.DiskCacheSize)
        : "-";

    public string DiskCacheStateDisplay => !Storage.SettingsAvailable
        ? Localization.Loc.Get("SettingsPage.Storage.State.Unavailable", "Unavailable")
        : Storage.DiskCacheEnabled
            ? Localization.Loc.Get("SettingsPage.Storage.State.Enabled", "Enabled")
            : Localization.Loc.Get("SettingsPage.Storage.State.Disabled", "Disabled");

    public string FreeSpaceDisplay => FormatBytes(Storage.FreeDiskSpace);

    // W09.15 4.C: macOS paints the value orange below 10 GiB
    // (MainWindowView.swift:456-476, DiagnosticModels.swift:66-68).
    public Microsoft.UI.Xaml.Media.Brush FreeSpaceBrush => Storage.IsLowOnDiskSpace
        ? new Microsoft.UI.Xaml.Media.SolidColorBrush(global::Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x95, 0x00))
        : SafeBrush("TextFillColorSecondaryBrush");

    // S-B close-out: honest partial/unavailable caption for the Storage card.
    // Empty until the first load finishes so the card does not flash an error
    // while the initial fetch is still running.
    public string StorageNoteDisplay
    {
        get
        {
            if (!_storageLoadAttempted || (IsRefreshingStorage && !_hasStorageData)) return "";
            if (!Storage.SettingsAvailable && !Storage.TorrentsAvailable)
                return Localization.Loc.Get("SettingsPage.Storage.Note.Unavailable", "TorrServer unavailable: storage metrics could not be loaded.");
            if (!Storage.SettingsAvailable)
                return Localization.Loc.Get("SettingsPage.Storage.Note.SettingsUnavailable", "TorrServer settings unavailable: buffer capacity and disk cache are unknown.");
            if (!Storage.TorrentsAvailable)
                return Localization.Loc.Get("SettingsPage.Storage.Note.TorrentsUnavailable", "Torrent list unavailable: buffer usage is incomplete.");
            if (Storage.CacheStateFailures > 0)
                return Localization.Loc.Format("SettingsPage.Storage.Note.CacheStateFailures", "{0} cache request(s) failed: buffer usage is incomplete.", Storage.CacheStateFailures);
            return "";
        }
    }

    public bool HasStorageNote => StorageNoteDisplay.Length > 0;

    // XAML uses HasStorageData to gate the Refresh button: the snapshot
    // is considered "fresh" once the VM has fetched it at least once in
    // the current process. The first load (Page Loaded handler) sets
    // this; subsequent Refreshes preserve it.
    public bool HasStorageData => _hasStorageData;
    private bool _hasStorageData;
    private bool _storageLoadAttempted;

    private bool _isRefreshingStorage;
    public bool IsRefreshingStorage
    {
        get => _isRefreshingStorage;
        private set
        {
            if (_isRefreshingStorage == value) return;
            _isRefreshingStorage = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CanRefreshStorage));
            RaisePropertyChanged(nameof(CanBeginClearCache));
            RaisePropertyChanged(nameof(StorageNoteDisplay));
            RaisePropertyChanged(nameof(HasStorageNote));
        }
    }

    private bool _isClearingCache;
    public bool IsClearingCache
    {
        get => _isClearingCache;
        private set
        {
            if (_isClearingCache == value) return;
            _isClearingCache = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CanBeginClearCache));
            RaisePropertyChanged(nameof(CanConfirmClearCache));
        }
    }

    // Inline confirm stack: cleared-cancel toggle, NOT a ContentDialog
    // (ContentDialog with two buttons is known to crash on unpackaged
    // WinAppSDK per W10.22 review-fix #2 in SearchPage.xaml.cs).
    private bool _isClearCacheConfirmationOpen;
    public bool IsClearCacheConfirmationOpen
    {
        get => _isClearCacheConfirmationOpen;
        private set
        {
            if (_isClearCacheConfirmationOpen == value) return;
            _isClearCacheConfirmationOpen = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CanBeginClearCache));
            RaisePropertyChanged(nameof(CanConfirmClearCache));
        }
    }

    public bool CanRefreshStorage => !_isRefreshingStorage && !_isClearingCache && _storageService is not null;
    // S-B close-out: require a successful torrent-list read before offering
    // Clear cache; with the server unreachable the action could not know which
    // hashes to drop. Mirrors macOS gating Clear Cache on a reachable server.
    public bool CanBeginClearCache => !_isRefreshingStorage && !_isClearingCache && _storageService is not null && !IsClearCacheConfirmationOpen && Storage.TorrentsAvailable;
    public bool CanConfirmClearCache => !_isRefreshingStorage && !_isClearingCache && IsClearCacheConfirmationOpen && _storageService is not null;

    // Wire a CancellationTokenSource per Refresh so a manual Refresh
    // while another Refresh is in flight cancels the in-flight one
    // instead of queuing a stale overwrite. The LoadStorageAsync path
    // uses the linked-shutdown CTS from the page (passed in).
    private System.Threading.CancellationTokenSource? _storageRefreshCts;

    // S-B: load the storage snapshot on demand. The page Loaded
    // handler calls this; the Refresh button calls the same path with
    // its own CTS so a stale result cannot overwrite a fresher one.
    public async System.Threading.Tasks.Task LoadStorageAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        if (_storageService is null) return;
        _storageRefreshCts?.Cancel();
        _storageRefreshCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = _storageRefreshCts.Token;
        _storageLoadAttempted = true;
        IsRefreshingStorage = true;
        try
        {
            var snapshot = await _storageService.GetSnapshotAsync(ct).ConfigureAwait(true);
            Storage = snapshot;
            _hasStorageData = true;
            RaisePropertyChanged(nameof(HasStorageData));
        }
        catch (System.OperationCanceledException) { /* superseded */ }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] LoadStorage failed: {ex.GetType().Name}");
            // S-B close-out: never keep showing the previous numbers as if they
            // were live after a failed refresh; the note/rows switch to unavailable.
            Storage = TorrServe.Core.Models.TorrServerStorageSnapshot.Empty;
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Storage.Title.Text", "Storage"),
                Localization.Loc.Format("SettingsPage.Storage.Feedback.RefreshFailed", "Could not refresh storage metrics: {0}", ex.Message));
        }
        finally
        {
            // A superseded refresh must not clear the busy flag of the newer one.
            if (_storageRefreshCts is null || _storageRefreshCts.Token == ct)
            {
                IsRefreshingStorage = false;
            }
            RaisePropertyChanged(nameof(StorageNoteDisplay));
            RaisePropertyChanged(nameof(HasStorageNote));
        }
    }

    public void BeginClearCache()
    {
        if (!CanBeginClearCache) return;
        IsClearCacheConfirmationOpen = true;
    }

    public void CancelClearCache()
    {
        IsClearCacheConfirmationOpen = false;
    }

    public async System.Threading.Tasks.Task ConfirmClearCacheAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        if (!CanConfirmClearCache) return;
        IsClearingCache = true;
        try
        {
            // S-B review-fix #1: the service returns a per-hash breakdown.
            // Format an honest InfoBar so a partial drop does not look like
            // a blanket success, and downgrade to Warning (not Success)
            // when any hash failed — matches the macOS UX where the user
            // always sees the failure count.
            var result = await _storageService!.ClearCacheAsync(cancellationToken).ConfigureAwait(true);
            var message = FormatClearCacheMessage(result);
            var hasIssues = result.HasFailures || result.SettingsUnavailable;
            var severity = hasIssues
                ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning
                : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success;
            var title = hasIssues
                ? Localization.Loc.Get("SettingsPage.Storage.Clear.PartialTitle", "Cache partially cleared")
                : Localization.Loc.Get("SettingsPage.Storage.Clear.Title", "Cache cleared");
            ShowFeedback(severity, title, message);
            // Refresh so the UI shows the post-clear numbers without
            // waiting for the user to click Refresh.
            IsClearCacheConfirmationOpen = false;
            await LoadStorageAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (System.OperationCanceledException) { /* user-initiated cancel */ }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] ClearCache failed: {ex.GetType().Name}");
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                Localization.Loc.Get("SettingsPage.Storage.Clear.FailedTitle", "Clear cache failed"), ex.Message);
        }
        finally
        {
            IsClearingCache = false;
        }
    }

    // S-B review-fix #1: present per-hash + per-folder counts so a partial
    // drop or a settings-outage path is never hidden behind a blanket
    // "Cleared". Format mirrors the macOS macOS AppDelegate+Diagnostics
    // clearTorrServerCache surface (success / failure alert message),
    // plus the disk-side count the macOS caller never reports because
    // TorrServer Settings always succeeds there.
    private static string FormatClearCacheMessage(TorrServe.Core.Models.TorrServerClearCacheResult result)
    {
        // S-B close-out: clear drops every listed torrent (not only active), so
        // say "no torrents" and always report both the hash and folder outcome.
        var hashes = result.AttemptedHashes == 0
            ? Localization.Loc.Get("SettingsPage.Storage.Clear.NoTorrents", "no torrents to drop")
            : Localization.Loc.Format("SettingsPage.Storage.Clear.HashesDropped", "{0}/{1} torrent hashes dropped", result.DroppedHashes, result.AttemptedHashes);
        var parts = new List<string>
        {
            hashes,
            Localization.Loc.Format("SettingsPage.Storage.Clear.FoldersRemoved", "{0} on-disk cache folder(s) removed", result.DiskFoldersRemoved),
        };
        if (result.FailedHashes.Count > 0)
        {
            parts.Add(Localization.Loc.Format("SettingsPage.Storage.Clear.HashesFailed", "{0} hash drop(s) failed: {1}", result.FailedHashes.Count, string.Join(", ", result.FailedHashes)));
        }
        if (result.FailedDiskFolders.Count > 0)
        {
            parts.Add(Localization.Loc.Format("SettingsPage.Storage.Clear.FoldersFailed", "{0} on-disk cache folder(s) failed: {1}", result.FailedDiskFolders.Count, string.Join(", ", result.FailedDiskFolders)));
        }
        if (result.SettingsUnavailable)
        {
            parts.Add(Localization.Loc.Get("SettingsPage.Storage.Clear.SettingsUnavailable", "disk cache was not checked because TorrServer settings were unavailable"));
        }
        return string.Join("; ", parts) + ".";
    }

    // S-C: Cache Settings (Settings → Server → Cache size / Read-ahead /
    // Preload / Use disk / Cache folder / Remove cache on drop / Save /
    // Defaults). Mirrors macOS Sources/Features/Server/Views/ServerCacheSettingsSection.swift
    // and Sources/App/Application/AppDelegate+ServerSettings.swift loadTorrServerSettings /
    // saveTorrServerSettings / chooseServerCacheFolder. All HTTP I/O goes
    // through the existing ITorrServerClient (GetSettingsAsync /
    // UpdateSettingsAsync); the snapshot preserves unknown fields via
    // TorrServerSettingsSnapshot.SerializeWith (Core/Models/TorrServerModels.cs:307-318).
    private TorrServerSettingsSnapshot? _loadedServerSettings;
    private TorrServerSettingsDraft _draft = new TorrServerSettingsDraft();
    private TorrServerSettingsDraft _savedDraft = new TorrServerSettingsDraft();

    // Has the first GET succeeded? Mirrors macOS
    // MainWindowModel.hasLoadedServerSettings. Until this is true, every
    // cache control is disabled so the user cannot Save a default-shaped
    // draft on top of an unknown server state.
    private bool _hasLoadedServerSettings;
    public bool HasLoadedServerSettings
    {
        get => _hasLoadedServerSettings;
        private set
        {
            if (_hasLoadedServerSettings == value) return;
            _hasLoadedServerSettings = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(CanEditCacheSettings));
            RaisePropertyChanged(nameof(CanResetServerSettings));
            RaisePropertyChanged(nameof(CanSaveServerSettings));
        }
    }

    private bool _isLoadingServerSettings;
    public bool IsLoadingServerSettings
    {
        get => _isLoadingServerSettings;
        private set
        {
            if (_isLoadingServerSettings == value) return;
            _isLoadingServerSettings = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsServerSettingsBusy));
            RaisePropertyChanged(nameof(CanLoadServerSettings));
            RaisePropertyChanged(nameof(CanEditCacheSettings));
            RaisePropertyChanged(nameof(CanResetServerSettings));
            RaisePropertyChanged(nameof(CanSaveServerSettings));
        }
    }

    private bool _isSavingServerSettings;
    public bool IsSavingServerSettings
    {
        get => _isSavingServerSettings;
        private set
        {
            if (_isSavingServerSettings == value) return;
            _isSavingServerSettings = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsServerSettingsBusy));
            RaisePropertyChanged(nameof(CanLoadServerSettings));
            RaisePropertyChanged(nameof(CanEditCacheSettings));
            RaisePropertyChanged(nameof(CanResetServerSettings));
            RaisePropertyChanged(nameof(CanSaveServerSettings));
        }
    }

    // macOS gates the Refresh button on `statusKind == .running`; the
    // Windows-side check is via ITorrServerClient.CheckHealthAsync via
    // the loaded snapshot (any successful GetSettingsAsync implies the
    // server answered). HasLoadedServerSettings is the equivalent gate.
    public bool IsServerSettingsBusy => _isLoadingServerSettings || _isSavingServerSettings;
    public bool CanLoadServerSettings => !IsServerSettingsBusy && _torrServerClient is not null;
    public bool CanEditCacheSettings => HasLoadedServerSettings && !IsServerSettingsBusy;
    public bool CanResetServerSettings => HasLoadedServerSettings && !IsServerSettingsBusy;
    public bool CanSaveServerSettings => HasLoadedServerSettings && !IsServerSettingsBusy && HasUnsavedServerSettings;

    // macOS surface: "Save settings to apply your changes." when the
    // draft diverges from the last persisted snapshot. Diff uses
    // TorrServerSettingsDraft.Equatable which the record already provides.
    public bool HasUnsavedServerSettings => !_draft.Equals(_savedDraft);

    // Per-control draft state. All setters clamp + normalize so the XAML
    // Slider / TextBox cannot push out-of-range values into the next
    // Save. Each setter also nudges CanSaveServerSettings so the button
    // enables immediately on edit (XAML uses OneWay binding on CanSave).
    //
    // S-C rf1: every setter rebuilds `_draft` (the record that feeds
    // HasUnsavedServerSettings and SaveServerSettingsAsync) via `with`.
    // The earlier version mutated only the individual backing fields
    // (_draftCacheSizeMB etc.) and left `_draft` stale, so a 95→94 drag
    // produced no HasUnsavedServerSettings change and Save stayed
    // disabled. The draft record is now the single source of truth.
    public int DraftCacheSizeMB
    {
        get => _draft.CacheSizeMB;
        set
        {
            // Slider step=16; user can drag a fraction of a step. Snap to
            // the nearest 16 MB to match macOS's Int step semantics.
            var clamped = Math.Clamp(value, 16, 4096);
            var snapped = Math.Max(16, (int)Math.Round(clamped / 16d) * 16);
            snapped = Math.Clamp(snapped, 16, 4096);
            if (_draft.CacheSizeMB == snapped) return;
            _draft = _draft with { CacheSizeMB = snapped };
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(DraftCacheSizeDisplay));
            RaisePropertyChanged(nameof(DraftPreloadSizeDisplay));
            RaisePropertyChanged(nameof(HasUnsavedServerSettings));
            RaisePropertyChanged(nameof(CanSaveServerSettings));
        }
    }

    public int DraftReadAhead
    {
        get => _draft.ReaderReadAhead;
        set
        {
            var clamped = Math.Clamp(value, 5, 100);
            if (_draft.ReaderReadAhead == clamped) return;
            _draft = _draft with { ReaderReadAhead = clamped };
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(DraftTrailingCachePercent));
            RaisePropertyChanged(nameof(DraftAllocationBarDisplay));
            RaisePropertyChanged(nameof(HasUnsavedServerSettings));
            RaisePropertyChanged(nameof(CanSaveServerSettings));
        }
    }

    public int DraftPreload
    {
        get => _draft.PreloadCache;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (_draft.PreloadCache == clamped) return;
            _draft = _draft with { PreloadCache = clamped };
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(DraftPreloadSizeDisplay));
            RaisePropertyChanged(nameof(DraftAllocationBarDisplay));
            RaisePropertyChanged(nameof(HasUnsavedServerSettings));
            RaisePropertyChanged(nameof(CanSaveServerSettings));
        }
    }

    public bool DraftUseDisk
    {
        get => _draft.UseDisk;
        set
        {
            if (_draft.UseDisk == value) return;
            _draft = _draft with { UseDisk = value };
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsDiskCachePanelVisible));
            RaisePropertyChanged(nameof(IsMemoryOnlyNoticeVisible));
            RaisePropertyChanged(nameof(HasUnsavedServerSettings));
            RaisePropertyChanged(nameof(CanSaveServerSettings));
        }
    }

    public string DraftCacheFolder
    {
        get => _draft.TorrentsSavePath;
        set
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (_draft.TorrentsSavePath == trimmed) return;
            _draft = _draft with { TorrentsSavePath = trimmed };
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(HasUnsavedServerSettings));
            RaisePropertyChanged(nameof(CanSaveServerSettings));
        }
    }

    public bool DraftRemoveCacheOnDrop
    {
        get => _draft.RemoveCacheOnDrop;
        set
        {
            if (_draft.RemoveCacheOnDrop == value) return;
            _draft = _draft with { RemoveCacheOnDrop = value };
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(HasUnsavedServerSettings));
            RaisePropertyChanged(nameof(CanSaveServerSettings));
        }
    }

    // S-E: offline-download destination folder. Immediate persist (macOS
    // parity: NSOpenPanel cancel is a no-op; setDownloadDirectory is
    // immediate, no separate Save button).
    private string? _offlineDownloadDirectory;

    public string? OfflineDownloadDirectory
    {
        get => _offlineDownloadDirectory;
        private set
        {
            if (string.Equals(_offlineDownloadDirectory, value, StringComparison.OrdinalIgnoreCase)) return;
            _offlineDownloadDirectory = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(HasOfflineDownloadDirectory));
            RaisePropertyChanged(nameof(OfflineDownloadDirectoryDisplay));
            RaisePropertyChanged(nameof(IsOfflineDownloadDirectoryConfigured));
        }
    }

    public bool HasOfflineDownloadDirectory => !string.IsNullOrWhiteSpace(_offlineDownloadDirectory);
    public bool IsOfflineDownloadDirectoryConfigured => HasOfflineDownloadDirectory;

    public string OfflineDownloadDirectoryDisplay =>
        !string.IsNullOrWhiteSpace(_offlineDownloadDirectory)
            ? _offlineDownloadDirectory!
            : GetDefaultOfflineDownloadDirectoryDisplay();

    private static string GetDefaultOfflineDownloadDirectoryDisplay()
        => TorrServe.Windows.Storage.StoragePaths.DownloadsDirectory;

    public async Task ApplyOfflineDownloadDirectoryFromPickerAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var trimmed = path.Trim();
        if (string.Equals(trimmed, _offlineDownloadDirectory, StringComparison.OrdinalIgnoreCase)) return;

        // macOS parity: validation — directory must exist and be writable.
        // OfflineDownloadManager.swift:86-101 throws notDirectory/notWritable.
        if (!System.IO.Directory.Exists(trimmed))
        {
            ShowFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                Localization.Loc.Get("SettingsPage.Downloads.Folder.Header.Text", "Downloads folder"),
                Localization.Loc.Format("SettingsPage.Downloads.Feedback.FolderMissing", "Choose an existing folder. \"{0}\" does not exist.", trimmed));
            return;
        }
        try
        {
            var probe = System.IO.Path.Combine(trimmed, $".torrserve-write-probe-{System.Guid.NewGuid():N}");
            await using (var s = System.IO.File.Create(probe)) { }
            System.IO.File.Delete(probe);
        }
        catch (System.Exception ex)
        {
            ShowFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                Localization.Loc.Get("SettingsPage.Downloads.Folder.Header.Text", "Downloads folder"),
                Localization.Loc.Format("SettingsPage.Downloads.Feedback.FolderNotWritable", "\"{0}\" is not writable: {1}", trimmed, ex.Message));
            return;
        }

        await OfflineDownloadSettings.SetAsync(_store, trimmed, ct).ConfigureAwait(true);
        OfflineDownloadDirectory = trimmed;
        ShowFeedback(
            Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational,
            Localization.Loc.Get("SettingsPage.Downloads.Feedback.Updated.Title", "Downloads folder updated"),
            Localization.Loc.Format("SettingsPage.Downloads.Feedback.Updated.Message", "New downloads will be saved to {0}. Existing files stay where they were saved.", trimmed));
    }

    public async Task ClearOfflineDownloadDirectoryAsync(CancellationToken ct = default)
    {
        if (!HasOfflineDownloadDirectory) return;
        await OfflineDownloadSettings.ClearAsync(_store, ct).ConfigureAwait(true);
        OfflineDownloadDirectory = null;
        ShowFeedback(
            Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational,
            Localization.Loc.Get("SettingsPage.Downloads.Feedback.Reset.Title", "Downloads folder reset"),
            Localization.Loc.Get("SettingsPage.Downloads.Feedback.Reset.Message", "New downloads will use the default location."));
    }

    // W09.13: Settings -> Downloads "Downloaded Movies" list. macOS parity:
    // SettingsView.swift:352-461 reads completedDownloads from the download
    // manager sorted by completedAt descending; Windows projects the shared
    // OfflineDownloadCoordinator.Rows (already deduped and history-backed) so
    // the list stays in lock-step with the Offline page and no second store
    // is introduced.
    private readonly ObservableCollection<OfflineDownloadRow> _completedDownloads = new();
    public ReadOnlyObservableCollection<OfflineDownloadRow> CompletedDownloads { get; }

    private string? _pendingDeleteDownloadPath;
    public bool HasPendingDeleteDownload => !string.IsNullOrEmpty(_pendingDeleteDownloadPath);
    public string PendingDeleteDownloadName => string.IsNullOrEmpty(_pendingDeleteDownloadPath)
        ? string.Empty
        : System.IO.Path.GetFileName(_pendingDeleteDownloadPath);
    public bool HasCompletedDownloads => _completedDownloads.Count > 0;
    public int CompletedDownloadsCount => _completedDownloads.Count;
    public long CompletedDownloadsTotalBytes => _completedDownloads.Sum(r => r.Request?.ExpectedLength ?? 0);

    private void OnOfflineDownloadChanged(object? sender, OfflineDownloadRow e) => ScheduleCompletedDownloadsRebuild();
    private void OnOfflineRowsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleCompletedDownloadsRebuild();

    private void ScheduleCompletedDownloadsRebuild()
    {
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(RebuildCompletedDownloads);
            return;
        }
        RebuildCompletedDownloads();
    }

    public void RefreshCompletedDownloads() => RebuildCompletedDownloads();

    private void RebuildCompletedDownloads()
    {
        if (_offlineDownloadCoordinator is null) return;
        var next = _offlineDownloadCoordinator.Rows
            .Where(r => r.Status == OfflineDownloadStatus.Completed)
            .OrderByDescending(r => r.CompletedAt ?? DateTimeOffset.MinValue)
            .ToList();
        // Skip the collection rewrite when membership and order are unchanged
        // so x:Bind OneWay does not rebuild containers on every progress tick
        // (same guard as OfflineViewModel.RebuildCompletedRows).
        if (_completedDownloads.Count == next.Count)
        {
            var same = true;
            for (var i = 0; i < next.Count; i++)
            {
                if (!ReferenceEquals(_completedDownloads[i], next[i])) { same = false; break; }
            }
            if (same) return;
        }
        _completedDownloads.Clear();
        foreach (var r in next) _completedDownloads.Add(r);
        if (_pendingDeleteDownloadPath is not null
            && !next.Any(r => string.Equals(r.CompletedPath, _pendingDeleteDownloadPath, StringComparison.OrdinalIgnoreCase)))
        {
            _pendingDeleteDownloadPath = null;
            RaisePropertyChanged(nameof(HasPendingDeleteDownload));
            RaisePropertyChanged(nameof(PendingDeleteDownloadName));
        }
        RaisePropertyChanged(nameof(HasCompletedDownloads));
        RaisePropertyChanged(nameof(CompletedDownloadsCount));
        RaisePropertyChanged(nameof(CompletedDownloadsTotalBytes));
    }

    public void RequestDeleteCompletedDownload(string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath)) return;
        _pendingDeleteDownloadPath = destinationPath;
        RaisePropertyChanged(nameof(HasPendingDeleteDownload));
        RaisePropertyChanged(nameof(PendingDeleteDownloadName));
    }

    public void CancelDeleteCompletedDownload()
    {
        if (_pendingDeleteDownloadPath is null) return;
        _pendingDeleteDownloadPath = null;
        RaisePropertyChanged(nameof(HasPendingDeleteDownload));
        RaisePropertyChanged(nameof(PendingDeleteDownloadName));
    }

    public async Task ConfirmDeleteCompletedDownloadAsync(CancellationToken ct = default)
    {
        var path = _pendingDeleteDownloadPath;
        if (string.IsNullOrEmpty(path)) return;
        CancelDeleteCompletedDownload();
        if (_offlineDownloadCoordinator is null) return;
        try
        {
            await _offlineDownloadCoordinator.RemoveAsync(path, ct, confirmed: true).ConfigureAwait(true);
            // RemoveAsync soft-fails a recycle error and keeps the row/file so
            // the user can retry; surface that instead of pretending success.
            if (System.IO.File.Exists(path)
                && _offlineDownloadCoordinator.Rows.Any(r =>
                    r.Status == OfflineDownloadStatus.Completed
                    && string.Equals(r.CompletedPath, path, StringComparison.OrdinalIgnoreCase)))
            {
                ShowFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.Downloads.Completed.Title.Text", "Downloaded movies"),
                    Localization.Loc.Get("SettingsPage.Downloads.Feedback.RecycleFailed", "Could not move the file to the Recycle Bin. It may be open in another app - close it and try again."));
            }
            RebuildCompletedDownloads();
        }
        catch (Exception ex)
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Downloads.Feedback.DeleteFailed.Title", "Could not delete movie"), ex.Message);
        }
    }

    public async Task WatchCompletedDownloadAsync(string destinationPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPath) || !System.IO.File.Exists(destinationPath))
        {
            ShowFeedback(
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                Localization.Loc.Get("SettingsPage.Downloads.Feedback.OpenFailed.Title", "Could not open movie"),
                Localization.Loc.Get("SettingsPage.Downloads.Feedback.FileMissing", "The downloaded file is no longer available at the saved location."));
            return;
        }
        if (_videoPlayerLauncher is null) return;
        Uri uri;
        try { uri = new Uri(destinationPath); }
        catch (UriFormatException)
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Downloads.Feedback.OpenFailed.Title", "Could not open movie"), destinationPath);
            return;
        }
        catch (ArgumentException)
        {
            ShowFeedback(Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.Downloads.Feedback.OpenFailed.Title", "Could not open movie"), destinationPath);
            return;
        }
        var outcome = await _videoPlayerLauncher.LaunchAsync(uri, ct).ConfigureAwait(true);
        switch (outcome)
        {
            case PlaybackOutcome.Launched:
                break;
            case PlaybackOutcome.NoHandler:
                ShowFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
                    Localization.Loc.Get("SettingsPage.Downloads.Feedback.OpenFailed.Title", "Could not open movie"),
                    Localization.Loc.Get("SettingsPage.Downloads.Feedback.NoPlayer", "No video player is configured. Pick a player in Settings -> Playback."));
                break;
            default:
                ShowFeedback(
                    Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
                    Localization.Loc.Get("SettingsPage.Downloads.Feedback.OpenFailed.Title", "Could not open movie"),
                    Localization.Loc.Get("SettingsPage.Downloads.Feedback.PlayerFailed", "The default video player could not open the downloaded file."));
                break;
        }
    }

    // macOS ServerCacheSettingsSection.swift:46-60 cacheAllocationBar:
    // "Behind N% · Ahead N% · Preload N%" — behind = 100 - readAhead.
    public int DraftTrailingCachePercent => Math.Max(0, 100 - DraftReadAhead);
    public string DraftCacheSizeDisplay => $"{DraftCacheSizeMB} MB";
    public int DraftPreloadSizeMB => (int)Math.Round(DraftCacheSizeMB * DraftPreload / 100d);
    public string DraftPreloadSizeDisplay => $"{DraftPreloadSizeMB} MB";
    public string DraftAllocationBarDisplay =>
        Localization.Loc.Format("SettingsPage.CacheAllocation.Bar", "Behind {0}%  ·  Ahead {1}%  ·  Preload {2}%", DraftTrailingCachePercent, DraftReadAhead, DraftPreload);

    // The "Cache folder" / "Remove cache on drop" rows appear only when
    // Use disk is on; otherwise show the macOS-style "Cache is kept in
    // memory only." caption (ServerCacheSettingsSection.swift:194-203).
    public bool IsDiskCachePanelVisible => DraftUseDisk;
    public bool IsMemoryOnlyNoticeVisible => !DraftUseDisk;

    // macOS AppDelegate+ServerSettings.swift:71-79: when useDisk is on,
    // save refuses if the folder is empty / not an existing directory.
    // Exposed so the VM can attach a one-line InfoBar without re-running
    // the check from the page.
    private static bool IsCacheFolderValid(string path, bool useDisk)
        => !useDisk || (!string.IsNullOrWhiteSpace(path) && System.IO.Directory.Exists(path));

    // SP-56: mirrors macOS selectPath (AppDelegate+Actions.swift:232-236).
    // Cached settings belong to the previous executable and must reload.
    private void ClearLoadedServerSettings()
    {
        _loadedServerSettings = null;
        HasLoadedServerSettings = false;
    }

    // SettingsPage executable picker/clear handlers run outside the update flow.
    public void InvalidateLoadedServerSettings() => ClearLoadedServerSettings();

    public System.Threading.Tasks.Task LoadServerSettingsAsync(System.Threading.CancellationToken cancellationToken = default)
        => LoadServerSettingsCoreAsync(cancellationToken);

    // Public so the page OnPageLoaded can drive it on first mount.
    private async System.Threading.Tasks.Task LoadServerSettingsCoreAsync(System.Threading.CancellationToken cancellationToken)
    {
        if (_torrServerClient is null) return;
        if (_isLoadingServerSettings || _isSavingServerSettings) return;
        IsLoadingServerSettings = true;
        try
        {
            var snapshot = await _torrServerClient.GetSettingsAsync(cancellationToken).ConfigureAwait(true);
            _loadedServerSettings = snapshot;
            ApplyDraft(snapshot.Draft);
            _savedDraft = snapshot.Draft;
            HasLoadedServerSettings = true;
            // Clear stale endpoint-test feedback on successful load.
            _hasFeedback = false;
            RaisePropertyChanged(nameof(HasFeedback));
        }
        catch (System.OperationCanceledException) { /* superseded */ }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] LoadServerSettings failed: {ex.GetType().Name}");
            _loadedServerSettings = null;
            HasLoadedServerSettings = false;
            ShowFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.CacheSettings.Title.Text", "Cache settings"), Localization.Loc.Format("SettingsPage.CacheSettings.Feedback.LoadFailed", "Could not load TorrServer settings: {0}", ex.Message));
        }
        finally
        {
            IsLoadingServerSettings = false;
        }
    }

    public System.Threading.Tasks.Task SaveServerSettingsAsync(System.Threading.CancellationToken cancellationToken = default)
        => SaveServerSettingsCoreAsync(cancellationToken);

    private async System.Threading.Tasks.Task SaveServerSettingsCoreAsync(System.Threading.CancellationToken cancellationToken)
    {
        if (_torrServerClient is null) return;
        if (!HasLoadedServerSettings) return;
        if (_isSavingServerSettings) return;
        if (_loadedServerSettings is null)
        {
            // macOS behaviour: no snapshot yet -> reload first so we have
            // a `current` to apply the draft on top of (preserves unknown
            // fields).
            await LoadServerSettingsCoreAsync(cancellationToken).ConfigureAwait(true);
            return;
        }

        if (!IsCacheFolderValid(DraftCacheFolder, DraftUseDisk))
        {
            ShowFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.CacheSettings.Title.Text", "Cache settings"), Localization.Loc.Get("SettingsPage.CacheSettings.Feedback.FolderMissing", "Choose an existing cache folder."));
            return;
        }

        var draft = new TorrServerSettingsDraft(
            CacheSizeMB: DraftCacheSizeMB,
            ReaderReadAhead: DraftReadAhead,
            PreloadCache: DraftPreload,
            UseDisk: DraftUseDisk,
            TorrentsSavePath: DraftCacheFolder,
            RemoveCacheOnDrop: DraftRemoveCacheOnDrop).Normalized;

        // Reflect normalized values back into the bound properties so the
        // XAML never displays a value the next save wouldn't send.
        ApplyDraft(draft);

        IsSavingServerSettings = true;
        try
        {
            await _torrServerClient.UpdateSettingsAsync(_loadedServerSettings, draft, cancellationToken)
                .ConfigureAwait(true);
            // macOS refreshes the snapshot after save so unknown fields
            // stay current and the next save has a fresh `current`.
            var refreshed = await _torrServerClient.GetSettingsAsync(cancellationToken).ConfigureAwait(true);
            _loadedServerSettings = refreshed;
            ApplyDraft(refreshed.Draft);
            _savedDraft = refreshed.Draft;
            HasLoadedServerSettings = true;
            _hasFeedback = false;
            RaisePropertyChanged(nameof(HasFeedback));
            ShowFeedback(InfoBarSeverity.Success, Localization.Loc.Get("SettingsPage.CacheSettings.Title.Text", "Cache settings"), Localization.Loc.Get("SettingsPage.CacheSettings.Feedback.Saved", "Settings saved."));
        }
        catch (System.OperationCanceledException) { /* user cancel */ }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] SaveServerSettings failed: {ex.GetType().Name}");
            ShowFeedback(InfoBarSeverity.Error, Localization.Loc.Get("SettingsPage.CacheSettings.Title.Text", "Cache settings"), Localization.Loc.Format("SettingsPage.CacheSettings.Feedback.SaveFailed", "Could not save TorrServer settings: {0}", ex.Message));
        }
        finally
        {
            IsSavingServerSettings = false;
        }
    }

    public void ResetServerSettingsToDefaults()
    {
        if (!CanResetServerSettings) return;
        ApplyDraft(new TorrServerSettingsDraft());
    }

    // Page-side folder picker drives this. macOS sets
    // torrentsSavePath + useDisk = true on a successful pick.
    public void ApplyCacheFolderFromPicker(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        DraftCacheFolder = path.Trim();
        DraftUseDisk = true;
    }

    // Push a TorrServerSettingsDraft into the bound properties in one
    // shot (no setter-cascade side effects beyond the individual
    // RaisePropertyChanged calls). Backing fields are no longer needed —
    // each getter returns a value from `_draft` directly.
    private void ApplyDraft(TorrServerSettingsDraft draft)
    {
        _draft = draft;
        RaisePropertyChanged(nameof(DraftCacheSizeMB));
        RaisePropertyChanged(nameof(DraftReadAhead));
        RaisePropertyChanged(nameof(DraftPreload));
        RaisePropertyChanged(nameof(DraftUseDisk));
        RaisePropertyChanged(nameof(DraftCacheFolder));
        RaisePropertyChanged(nameof(DraftRemoveCacheOnDrop));
        RaisePropertyChanged(nameof(DraftCacheSizeDisplay));
        RaisePropertyChanged(nameof(DraftTrailingCachePercent));
        RaisePropertyChanged(nameof(DraftPreloadSizeDisplay));
        RaisePropertyChanged(nameof(DraftAllocationBarDisplay));
        RaisePropertyChanged(nameof(IsDiskCachePanelVisible));
        RaisePropertyChanged(nameof(IsMemoryOnlyNoticeVisible));
        RaisePropertyChanged(nameof(HasUnsavedServerSettings));
        RaisePropertyChanged(nameof(CanSaveServerSettings));
    }

    // S-D-1: Diagnostics (Settings → Server → Diagnostics card). Mirrors
    // macOS Sources/Features/Server/Views/ServerDiagnosticsSection.swift and
    // Sources/App/Application/AppDelegate+Diagnostics.swift. This slice
    // implements the five non-destructive actions:
    //   1. Check port 8090 → ITorrServerClient.CheckHealthAsync
    //   2. Check executable → TorrServerBinaryManager.GetInstalledVersionAsync
    //   3. Test all API keys → IMetadataApiKeyValidator.ValidateAsync per
    //      provider (TMDB / OMDb / Kinopoisk; AniList is no-key by design,
    //      matches macOS MetadataApiKeyValidator.swift:14).
    //   4. Find external TorrServer copies → managed PID + System.Diagnostics
    //      scan (matches macOS scanTorrServerProcesses). Stop button is
    //      tracked separately as S-D-2 because it requires a multi-step
    //      user confirmation and process-tree termination.
    //   5. Copy / Save diagnostic report → in-memory text assembled from
    //      the latest known state; Clipboard.SetContent or FileSavePicker
    //      to a user-chosen path.
    //   Plus: "Download latest TorrServer" — calls
    //   TorrServerBinaryManager.DownloadLatestAsync(progress, ct) which only
    //   downloads to the per-user Versions directory and returns the path.
    //   The downloaded binary is NOT started; selection is the user's
    //   explicit step via the existing TorrServer executable picker.
    // Domain types live as private nested types to avoid a new Core contract
    // for a feature-specific shape; they mirror
    // Sources/Features/Server/Models/DiagnosticModels.swift (DiagnosticResult
    // + DiagnosticResultKind) without pulling them into Core.
    public enum DiagnosticsKind { Idle, Checking, Success, Warning, Failure }

    public sealed record DiagnosticResult(DiagnosticsKind Kind, string Message)
    {
        public static readonly DiagnosticResult Idle = new(DiagnosticsKind.Idle, string.Empty);
        public static readonly DiagnosticResult Checking = new(DiagnosticsKind.Checking, string.Empty);
    }


    private DiagnosticResult _portDiagnostic = DiagnosticResult.Idle;
    public DiagnosticResult PortDiagnostic
    {
        get => _portDiagnostic;
        private set { _portDiagnostic = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(PortDiagnosticIcon)); RaisePropertyChanged(nameof(PortDiagnosticBrush)); RaisePropertyChanged(nameof(PortDiagnosticStatusText)); }
    }

    private DiagnosticResult _executableDiagnostic = DiagnosticResult.Idle;
    public DiagnosticResult ExecutableDiagnostic
    {
        get => _executableDiagnostic;
        private set { _executableDiagnostic = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(ExecutableDiagnosticIcon)); RaisePropertyChanged(nameof(ExecutableDiagnosticBrush)); RaisePropertyChanged(nameof(ExecutableDiagnosticStatusText)); }
    }

    private DiagnosticResult _metadataKeysDiagnostic = DiagnosticResult.Idle;
    public DiagnosticResult MetadataKeysDiagnostic
    {
        get => _metadataKeysDiagnostic;
        private set { _metadataKeysDiagnostic = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(MetadataKeysDiagnosticIcon)); RaisePropertyChanged(nameof(MetadataKeysDiagnosticBrush)); RaisePropertyChanged(nameof(MetadataKeysDiagnosticStatusText)); }
    }

    private DiagnosticResult _processDiagnostic = DiagnosticResult.Idle;
    public DiagnosticResult ProcessDiagnostic
    {
        get => _processDiagnostic;
        private set { _processDiagnostic = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(ProcessDiagnosticIcon)); RaisePropertyChanged(nameof(ProcessDiagnosticBrush)); RaisePropertyChanged(nameof(ProcessDiagnosticStatusText)); }
    }

    private DiagnosticResult _latestDiagnostic = DiagnosticResult.Idle;
    public DiagnosticResult LatestDiagnostic
    {
        get => _latestDiagnostic;
        private set
        {
            _latestDiagnostic = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(LatestDiagnosticVisibility));
        }
    }

    // Matches macOS ServerDiagnosticsSection.swift:65-69: no banner for an
    // empty message or while a check is running.
    public Microsoft.UI.Xaml.Visibility LatestDiagnosticVisibility =>
        !string.IsNullOrWhiteSpace(_latestDiagnostic.Message) && _latestDiagnostic.Kind != DiagnosticsKind.Checking
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    // S-D-3 review-fix #2: return real Unicode characters (one-char strings),
    // NOT XML entity text. FontIcon.Glyph takes a string whose FIRST char is
    // treated as the glyph code point - "&#xE73E;" was being passed as the
    // 7-char literal "& # x E 7 3 E ;", whose first char '&' (U+0026) is
    // outside Segoe Fluent and therefore rendered as a square. XML entity
    // decoding only happens in XAML attributes; x:Bind bypasses it.
    // V-15 maps the result glyphs to the Swift SF Symbols
    // (ServerDiagnosticsSection.swift:221-229): EC61 CompletedSolid
    // (checkmark.circle.fill), E7BA Warning (exclamationmark.triangle.fill),
    // EB90 StatusErrorFull (xmark.circle.fill), E916 Stopwatch (hourglass).
    // Idle glyphs follow the per-action SF Symbols: E774 Globe (network),
    // EA18 Shield (checkmark.shield), E8D7 Permissions (key.horizontal),
    // EE95 StopSolid (stop.circle). All verified present in Segoe Fluent Icons.
    public string PortDiagnosticIcon => _portDiagnostic.Kind switch
    {
        DiagnosticsKind.Success => "\uEC61",
        DiagnosticsKind.Warning => "\uE7BA",
        DiagnosticsKind.Failure => "\uEB90",
        DiagnosticsKind.Checking => "\uE916",
        _ => "\uE774",
    };

    public string ExecutableDiagnosticIcon => _executableDiagnostic.Kind switch
    {
        DiagnosticsKind.Success => "\uEC61",
        DiagnosticsKind.Warning => "\uE7BA",
        DiagnosticsKind.Failure => "\uEB90",
        DiagnosticsKind.Checking => "\uE916",
        _ => "\uEA18",
    };

    public string MetadataKeysDiagnosticIcon => _metadataKeysDiagnostic.Kind switch
    {
        DiagnosticsKind.Success => "\uEC61",
        DiagnosticsKind.Warning => "\uE7BA",
        DiagnosticsKind.Failure => "\uEB90",
        DiagnosticsKind.Checking => "\uE916",
        _ => "\uE8D7",
    };

    public string ProcessDiagnosticIcon => _processDiagnostic.Kind switch
    {
        DiagnosticsKind.Success => "\uEC61",
        DiagnosticsKind.Warning => "\uE7BA",
        DiagnosticsKind.Failure => "\uEB90",
        DiagnosticsKind.Checking => "\uE916",
        _ => "\uEE95",
    };

    // S-D-3 review-fix #1: short text caption for each row so the user can
    // tell Success / Warning / Failure / Checking / Idle without relying on
    // colour alone. Mirrors the macOS "Idle / Checking / Healthy / Issue / Failed"
    // labels that the reference screenshots show next to each row.
    // The full message remains in the InfoBar banner and in the per-row
    // AutomationProperties.HelpText — the caption here is intentionally
    // trimmed to one or two words to avoid visual clutter.
    public string PortDiagnosticStatusText => ShortStatusLabel(_portDiagnostic.Kind);
    public string ExecutableDiagnosticStatusText => ShortStatusLabel(_executableDiagnostic.Kind);
    public string MetadataKeysDiagnosticStatusText => ShortStatusLabel(_metadataKeysDiagnostic.Kind);
    public string ProcessDiagnosticStatusText => ShortStatusLabel(_processDiagnostic.Kind);

    private static string ShortStatusLabel(DiagnosticsKind kind) => kind switch
    {
        DiagnosticsKind.Checking => Localization.Loc.Get("SettingsPage.Diagnostics.Status.Checking", "Checking…"),
        DiagnosticsKind.Success => Localization.Loc.Get("SettingsPage.Diagnostics.Status.Healthy", "Healthy"),
        DiagnosticsKind.Warning => Localization.Loc.Get("SettingsPage.Diagnostics.Status.Issue", "Issue"),
        DiagnosticsKind.Failure => Localization.Loc.Get("SettingsPage.Diagnostics.Status.Failed", "Failed"),
        _ => Localization.Loc.Get("SettingsPage.Diagnostics.Status.Idle", "Idle"),
    };

    // Lazy brush lookup so we don't capture the wrong resource dictionary
    // before Application.Current is fully populated.
    public Microsoft.UI.Xaml.Media.Brush PortDiagnosticBrush => ResolveDiagnosticBrush(_portDiagnostic.Kind);
    public Microsoft.UI.Xaml.Media.Brush ExecutableDiagnosticBrush => ResolveDiagnosticBrush(_executableDiagnostic.Kind);
    public Microsoft.UI.Xaml.Media.Brush MetadataKeysDiagnosticBrush => ResolveDiagnosticBrush(_metadataKeysDiagnostic.Kind);
    public Microsoft.UI.Xaml.Media.Brush ProcessDiagnosticBrush => ResolveDiagnosticBrush(_processDiagnostic.Kind);

    private static Microsoft.UI.Xaml.Media.Brush ResolveDiagnosticBrush(DiagnosticsKind kind) => kind switch
    {
        DiagnosticsKind.Success => SafeBrush("SystemFillColorSuccessBrush"),
        DiagnosticsKind.Warning => SafeBrush("SystemFillColorCautionBrush"),
        DiagnosticsKind.Failure => SafeBrush("SystemFillColorCriticalBrush"),
        _ => SafeBrush("TextFillColorSecondaryBrush"),
    };

    private bool _isCheckingPort;
    public bool IsCheckingPort
    {
        get => _isCheckingPort;
        private set
        {
            if (_isCheckingPort == value) return;
            _isCheckingPort = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsAnyDiagnosticsBusy));
            RaisePropertyChanged(nameof(CanRunDiagnostics));
        }
    }

    private bool _isCheckingExecutable;
    public bool IsCheckingExecutable
    {
        get => _isCheckingExecutable;
        private set
        {
            if (_isCheckingExecutable == value) return;
            _isCheckingExecutable = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsAnyDiagnosticsBusy));
            RaisePropertyChanged(nameof(CanRunDiagnostics));
        }
    }

    private bool _isTestingApiKeys;
    public bool IsTestingApiKeys
    {
        get => _isTestingApiKeys;
        private set
        {
            if (_isTestingApiKeys == value) return;
            _isTestingApiKeys = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsAnyDiagnosticsBusy));
            RaisePropertyChanged(nameof(CanRunDiagnostics));
        }
    }

    private bool _isScanningProcesses;
    public bool IsScanningProcesses
    {
        get => _isScanningProcesses;
        private set
        {
            if (_isScanningProcesses == value) return;
            _isScanningProcesses = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsAnyDiagnosticsBusy));
            RaisePropertyChanged(nameof(CanRunDiagnostics));
        }
    }

    private bool _isDownloadingLatest;
    public bool IsDownloadingLatest
    {
        get => _isDownloadingLatest;
        private set
        {
            if (_isDownloadingLatest == value) return;
            _isDownloadingLatest = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsAnyDiagnosticsBusy));
            RaisePropertyChanged(nameof(CanRunDiagnostics));
            RaisePropertyChanged(nameof(CanDownloadLatest));
        }
    }

    public bool IsAnyDiagnosticsBusy =>
        _isCheckingPort || _isCheckingExecutable || _isTestingApiKeys || _isScanningProcesses || _isDownloadingLatest || _isRunningFullDiagnostics;

    public bool CanRunDiagnostics =>
        !IsAnyDiagnosticsBusy && _torrServerClient is not null;

    public bool CanDownloadLatest => !IsAnyDiagnosticsBusy && _binaryManager is not null;

    // S-D-3: counter incremented at the start of every Run-full click
    // and on every per-action "Check …" / "Find …" / "Test API keys"
    // click. Late responses from a superseded run compare the snapshot
    // against the current counter and bail out without mutating state
    // — same shape as macOS AppDelegate.diagnosticsRevision
    // (AppDelegate.swift:128, AppDelegate+Diagnostics.swift:54,74,118).
    // The counter is bumped unconditionally on entry; the early-return
    // guard (revision mismatch) is what actually rejects a stale result.
    private int _diagnosticsRevision;
    private bool _isRunningFullDiagnostics;
    public bool IsRunningFullDiagnostics
    {
        get => _isRunningFullDiagnostics;
        private set
        {
            if (_isRunningFullDiagnostics == value) return;
            _isRunningFullDiagnostics = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(FullCheckIdleVisibility));
            RaisePropertyChanged(nameof(IsAnyDiagnosticsBusy));
            RaisePropertyChanged(nameof(CanRunDiagnostics));
        }
    }

    // V-15: mirrors ServerDiagnosticsSection.swift:119-126 - the primary row
    // shows the trailing chevron when idle and the ProgressRing while the
    // full check runs, never both on top of each other.
    public Microsoft.UI.Xaml.Visibility FullCheckIdleVisibility =>
        _isRunningFullDiagnostics
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;

    // S-D-3: per-run CTS so navigating away mid-run (page Unloaded
    // linked-shutdown CTS) or a superseding click cancels the in-flight
    // fan-out. Mirrors the _storageRefreshCts shape used by
    // LoadStorageAsync (SettingsViewModel.cs:994) and the
    // _browseProbeCts shape in SettingsPage.xaml.cs.
    private System.Threading.CancellationTokenSource? _runFullDiagnosticsCts;

    private double _downloadProgress;
    public double DownloadProgress
    {
        get => _downloadProgress;
        private set
        {
            if (System.Math.Abs(_downloadProgress - value) < double.Epsilon) return;
            _downloadProgress = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(DownloadProgressPercentDisplay));
        }
    }
    public string DownloadProgressPercentDisplay =>
        _isDownloadingLatest ? $"{_downloadProgress * 100:F0}%" : string.Empty;

    private string? _lastDownloadedPath;
    public string? LastDownloadedPath
    {
        get => _lastDownloadedPath;
        private set
        {
            if (_lastDownloadedPath == value) return;
            _lastDownloadedPath = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(LastDownloadedPathDisplayVisibility));
        }
    }

    // W10.28-rf7: tray popover footer surfaces the last download result.
    // Mirrors macOS AppDelegate+Actions.swift:26-69 (success persists the
    // executable path, failure surfaces the message to the popover).
    private string? _downloadError;
    public string? DownloadError
    {
        get => _downloadError;
        private set
        {
            if (string.Equals(_downloadError, value, System.StringComparison.Ordinal)) return;
            _downloadError = value;
            RaisePropertyChanged();
        }
    }

    // S-D-1 rf1: bound to the full-path Border's Visibility. Collapsed when
    // no successful download has been recorded yet so the empty box does
    // not show above the Copy / Save / Download row on first mount.
    public Microsoft.UI.Xaml.Visibility LastDownloadedPathDisplayVisibility =>
        string.IsNullOrWhiteSpace(_lastDownloadedPath)
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;

    // Each "Check …" handler is a thin shell — domain logic lives in the
    // existing Windows services. CancellationToken is owned by the page
    // (linked-shutdown CTS via OnPageLoaded pattern).
    public System.Threading.Tasks.Task CheckPortAsync(System.Threading.CancellationToken cancellationToken = default)
        => CheckPortCoreAsync(cancellationToken);

    private async System.Threading.Tasks.Task CheckPortCoreAsync(System.Threading.CancellationToken cancellationToken)
    {
        if (_torrServerClient is null || IsAnyDiagnosticsBusy) return;
        PortDiagnostic = DiagnosticResult.Checking;
        LatestDiagnostic = DiagnosticResult.Checking;
        IsCheckingPort = true;
        try
        {
            await _torrServerClient.CheckHealthAsync(cancellationToken).ConfigureAwait(true);
            PortDiagnostic = new DiagnosticResult(DiagnosticsKind.Success,
                Localization.Loc.Get("SettingsPage.Diagnostics.Port.Ok", "Port 8090 responds: TorrServer API is available."));
        }
        catch (System.OperationCanceledException) { /* user cancel */ }
        catch (System.Exception ex)
        {
            PortDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Format("SettingsPage.Diagnostics.Port.Failed", "Port 8090 is not responding: {0}", ex.Message));
        }
        finally
        {
            LatestDiagnostic = PortDiagnostic;
            IsCheckingPort = false;
        }
    }

    public System.Threading.Tasks.Task CheckExecutableAsync(System.Threading.CancellationToken cancellationToken = default)
        => CheckExecutableCoreAsync(cancellationToken);

    private async System.Threading.Tasks.Task CheckExecutableCoreAsync(System.Threading.CancellationToken cancellationToken)
    {
        if (_binaryManager is null || IsAnyDiagnosticsBusy) return;
        ExecutableDiagnostic = DiagnosticResult.Checking;
        LatestDiagnostic = DiagnosticResult.Checking;
        IsCheckingExecutable = true;
        try
        {
            var stored = await TorrServe.Windows.Settings.TorrServerBinarySettings
                .GetAsync(_store, cancellationToken).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(stored))
            {
                ExecutableDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                    Localization.Loc.Get("SettingsPage.Diagnostics.Executable.NotSelected", "No TorrServer executable selected."));
                return;
            }
            var version = await _binaryManager
                .GetInstalledVersionAsync(stored!, cancellationToken)
                .ConfigureAwait(true);
            if (version is null)
            {
                // Manager returns null on every known transient (IOException,
                // Win32Exception, timeout). The file exists (Browse picked it),
                // but it cannot answer `--version`. Surface that explicitly
                // rather than the generic "missing" message.
                ExecutableDiagnostic = new DiagnosticResult(DiagnosticsKind.Warning,
                    Localization.Loc.Get("SettingsPage.Diagnostics.Executable.NotMatrixVersion", "The executable was found but did not return a MatriX version. It may not be a TorrServer build."));
                return;
            }
            ExecutableDiagnostic = new DiagnosticResult(DiagnosticsKind.Success,
                Localization.Loc.Format("SettingsPage.Diagnostics.Executable.Valid", "Executable is valid: {0}.", version.DisplayName));
        }
        catch (System.OperationCanceledException) { /* user cancel */ }
        catch (System.Exception ex)
        {
            ExecutableDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Format("SettingsPage.Diagnostics.Executable.InspectFailed", "Could not inspect the executable: {0}", ex.Message));
        }
        finally
        {
            LatestDiagnostic = ExecutableDiagnostic;
            IsCheckingExecutable = false;
        }
    }

    public System.Threading.Tasks.Task TestAllApiKeysAsync(System.Threading.CancellationToken cancellationToken = default)
        => TestAllApiKeysCoreAsync(cancellationToken);

    // macOS AppDelegate+Diagnostics.swift testAllMetadataAPIKeys runs the
    // same validator per provider and aggregates per-provider status into
    // one banner. We do the same — TMDB / OMDb / Kinopoisk. AniList is a
    // no-key provider (matches MetadataApiKeyValidator.swift:14) and is
    // reported as valid without a network call.
    private async System.Threading.Tasks.Task TestAllApiKeysCoreAsync(System.Threading.CancellationToken cancellationToken)
    {
        if (_apiKeyValidator is null || IsAnyDiagnosticsBusy) return;
        MetadataKeysDiagnostic = DiagnosticResult.Checking;
        LatestDiagnostic = DiagnosticResult.Checking;
        IsTestingApiKeys = true;
        try
        {
            var providers = new[]
            {
                (Provider: TorrServe.Core.Models.MetadataProvider.Tmdb, Key: TorrServe.Windows.Settings.TmdbSettings.Key, DisplayName: "TMDB"),
                (Provider: TorrServe.Core.Models.MetadataProvider.Omdb, Key: TorrServe.Windows.Settings.OmdbSettings.Key, DisplayName: "OMDb"),
                (Provider: TorrServe.Core.Models.MetadataProvider.Kinopoisk, Key: TorrServe.Windows.Settings.KinopoiskSettings.Key, DisplayName: "Kinopoisk"),
            };
            int tested = 0;
            int passed = 0;
            var failed = new System.Collections.Generic.List<string>();
            var skipped = new System.Collections.Generic.List<string>();
            foreach (var (provider, keyName, displayName) in providers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var apiKey = await _credentialStore.GetSecretAsync(keyName, cancellationToken).ConfigureAwait(true);
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    skipped.Add(displayName);
                    continue;
                }
                tested++;
                try
                {
                    var result = await _apiKeyValidator.ValidateAsync(provider, apiKey!, cancellationToken).ConfigureAwait(true);
                    if (result == TorrServe.Core.Models.MetadataApiKeyValidationResult.Valid)
                    {
                        passed++;
                    }
                    else
                    {
                        failed.Add(displayName);
                    }
                }
                catch (System.OperationCanceledException) { throw; }
                catch
                {
                    failed.Add(displayName);
                }
            }

            // Build summary. No tested keys at all = Warning (no provider
            // configured). All passed = Success. Mixed = Warning. Any failed
            // = Failure.
            var summary = tested == 0
                ? Localization.Loc.Get("SettingsPage.Diagnostics.ApiKeys.NoKeysConfigured", "No metadata API keys configured.")
                : Localization.Loc.Format("SettingsPage.Diagnostics.ApiKeys.KeysValid", "{0}/{1} keys valid", passed, tested);
            var skipText = skipped.Count > 0
                ? Localization.Loc.Format("SettingsPage.Diagnostics.ApiKeys.Skipped", " (skipped: {0})", string.Join(", ", skipped))
                : string.Empty;
            var failText = failed.Count > 0
                ? Localization.Loc.Format("SettingsPage.Diagnostics.ApiKeys.Failed", "; failed: {0}", string.Join(", ", failed))
                : string.Empty;

            DiagnosticsKind kind;
            if (tested == 0)
            {
                kind = DiagnosticsKind.Warning;
            }
            else if (failed.Count == 0)
            {
                kind = DiagnosticsKind.Success;
            }
            else
            {
                kind = DiagnosticsKind.Failure;
            }
            MetadataKeysDiagnostic = new DiagnosticResult(kind, $"{summary}{skipText}{failText}.");
        }
        catch (System.OperationCanceledException) { /* user cancel */ }
        catch (System.Exception ex)
        {
            MetadataKeysDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Format("SettingsPage.Diagnostics.ApiKeys.ValidateFailed", "Could not validate API keys: {0}", ex.Message));
        }
        finally
        {
            LatestDiagnostic = MetadataKeysDiagnostic;
            IsTestingApiKeys = false;
        }
    }

    public System.Threading.Tasks.Task FindExternalProcessesAsync(System.Threading.CancellationToken cancellationToken = default)
        => FindExternalProcessesCoreAsync(cancellationToken);

    // Mirrors macOS TorrServerDiagnostics.swift:71-127 scanTorrServerProcesses:
    //   - Skip our own process
    //   - Skip the managed TorrServer PID (we own it via TorrServerProcessManager)
    //   - Flag any other TorrServer.exe as an external copy
    //   - Flag port 8090 listeners that are NOT us and NOT the managed PID
    // The scan runs on Task.Run so the UI thread never blocks on
    // Process.GetProcessesByName().
    private async System.Threading.Tasks.Task FindExternalProcessesCoreAsync(System.Threading.CancellationToken cancellationToken)
    {
        if (IsAnyDiagnosticsBusy) return;
        ProcessDiagnostic = DiagnosticResult.Checking;
        LatestDiagnostic = DiagnosticResult.Checking;
        IsScanningProcesses = true;
        try
        {
            var snapshot = await System.Threading.Tasks.Task.Run(() =>
                ScanExternalTorrServerProcesses(_processManager?.ProcessId), cancellationToken).ConfigureAwait(true);
            // S-D-2: also publish the structured list so the Stop button
            // can verify the exact instance at confirmation time.
            _externalProcesses = new System.Collections.Generic.List<ExternalTorrServerProcess>(snapshot.processes);
            RaisePropertyChanged(nameof(ExternalProcesses));
            RaisePropertyChanged(nameof(HasExternalProcesses));
            RaisePropertyChanged(nameof(HasNoExternalProcesses));
            ProcessDiagnostic = snapshot.result;
        }
        catch (System.OperationCanceledException) { /* user cancel */ }
        catch (System.Exception ex)
        {
            ProcessDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Format("SettingsPage.Diagnostics.Processes.InspectFailed", "Could not inspect TorrServer processes: {0}", ex.Message));
        }
        finally
        {
            LatestDiagnostic = ProcessDiagnostic;
            IsScanningProcesses = false;
        }
    }

    // S-D-2 review-fix #1: scan by an allowlist of exact TorrServer image
    // names instead of a single short name. Process.ProcessName returns
    // the kernel snapshot name (without .exe). The official GitHub release
    // asset downloaded by the app (see TorrServerBinaryManager.cs:13,
    // AssetName = "TorrServer-windows-amd64.exe") registers as
    // "TorrServer-windows-amd64" — NOT "TorrServer" — so the prior
    // GetProcessesByName("TorrServer") call missed every external copy
    // launched from the standard release zip. We enumerate each allowlisted
    // name and de-duplicate by PID. We also verify each candidate's
    // MainModule.FileName basename against the same exact-name allowlist
    // so a renamed exe is still caught if its basename matches a known
    // release name. No substring / StartsWith matching is used, so unrelated
    // executables cannot be added by accident.
    //
    // self + managed PID filtering, AccessDenied handling, and the
    // empty-list Success banner are unchanged from the previous revision.
    private static readonly System.Collections.Generic.HashSet<string> TorrServerProcessNames =
        new(System.StringComparer.OrdinalIgnoreCase)
        {
            "TorrServer",
            "TorrServer-windows-amd64",
            "TorrServer-windows-386",
            "TorrServer-windows-arm64",
            "TorrServer-windows-armv7",
        };

    // S-D-2: returns the structured list alongside the user-facing
    // summary banner. The list is filtered against the self PID and the
    // managed TorrServer PID at scan time — the UI never sees those
    // rows, so the Stop button can never be wired to them.
    private static (DiagnosticResult result, IReadOnlyList<ExternalTorrServerProcess> processes) ScanExternalTorrServerProcesses(int? managedPid)
    {
        var currentPid = System.Diagnostics.Process.GetCurrentProcess().Id;
        var rows = new System.Collections.Generic.List<ExternalTorrServerProcess>();
        var seenPids = new System.Collections.Generic.HashSet<int>();
        try
        {
            // shortcut: enumeration failures surface as the global
            // "Could not enumerate" banner; partial enumeration still
            // returns what we got instead of a misleading empty list.
            System.Collections.Generic.IEnumerable<System.Diagnostics.Process>? candidates = null;
            foreach (var name in TorrServerProcessNames)
            {
                try
                {
                    var match = System.Diagnostics.Process.GetProcessesByName(name);
                    candidates = candidates is null
                        ? (System.Collections.Generic.IEnumerable<System.Diagnostics.Process>)match
                        : System.Linq.Enumerable.Concat(candidates, match);
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // A single-name lookup failed — continue with the rest
                    // of the allowlist so one bad name does not blank the
                    // entire scan. Only when every lookup fails do we
                    // surface the global "Could not enumerate" banner.
                }
            }

            if (candidates is null)
            {
                return (new DiagnosticResult(DiagnosticsKind.Failure,
                    Localization.Loc.Get("SettingsPage.Diagnostics.Processes.EnumerateFailed", "Could not enumerate TorrServer processes on this system.")), rows);
            }

            foreach (var row in candidates)
            {
                try
                {
                    // Filter self + managed before we ever expose the row
                    // to the UI. Any process that exits between
                    // GetProcessesByName and the property read below
                    // raises InvalidOperationException / Win32Exception
                    // and is silently skipped — that matches the macOS
                    // intent of not surfacing stale entries.
                    if (row.Id == currentPid) continue;
                    if (managedPid.HasValue && row.Id == managedPid.Value) continue;
                    if (!seenPids.Add(row.Id)) continue;

                    var startedAt = System.DateTime.MinValue;
                    var executablePath = string.Empty;
                    var accessible = true;
                    try { startedAt = row.StartTime.ToUniversalTime(); }
                    catch { accessible = false; }
                    try { executablePath = row.MainModule?.FileName ?? string.Empty; }
                    catch { /* AccessDenied / 32-bit on 64-bit — keep path empty, IsAccessible=false */ }

                    // Path-basename allowlist. GetProcessesByName(name)
                    // already pinned ProcessName to one of the known
                    // exact names; this second gate surfaces the actual
                    // basename when the exe has been renamed (e.g.
                    // "TorrServer-windows-amd64.exe" copied to "ts2.exe"
                    // — ProcessName still matches because the kernel
                    // snapshot was taken at launch). We keep the row but
                    // flag IsAccessible=false so the UI shows "(path
                    // unexpected)" rather than implying an unverified
                    // TorrServer binary. Comparison is exact-equal
                    // (extension stripped) against the allowlist. No
                    // substring / StartsWith matching, so unrelated
                    // executables cannot be added by accident.
                    if (!string.IsNullOrEmpty(executablePath))
                    {
                        var basenameNoExt = System.IO.Path.GetFileNameWithoutExtension(executablePath);
                        if (!TorrServerProcessNames.Contains(basenameNoExt))
                        {
                            accessible = false;
                        }
                    }

                    rows.Add(new ExternalTorrServerProcess(
                        Pid: row.Id,
                        StartedAtUtc: startedAt,
                        ExecutablePath: executablePath,
                        IsAccessible: accessible));
                }
                catch
                {
                    // Access denied / process exited mid-scan — skip.
                }
                finally
                {
                    row.Dispose();
                }
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Get("SettingsPage.Diagnostics.Processes.EnumerateFailed", "Could not enumerate TorrServer processes on this system.")), rows);
        }

        if (rows.Count == 0)
        {
            return (new DiagnosticResult(DiagnosticsKind.Success,
                Localization.Loc.Get("SettingsPage.Diagnostics.Processes.NoneFound", "No external TorrServer copies found.")), rows);
        }

        // Banner text mirrors the S-D-1 format the user already validated,
        // but is rebuilt from the structured list so the same PIDs we
        // surface to the Stop button appear here.
        var summary = string.Join("; ", rows.ConvertAll(p => $"PID {p.Pid}"));
        return (new DiagnosticResult(DiagnosticsKind.Warning,
            Localization.Loc.Format("SettingsPage.Diagnostics.Processes.Found", "External copies found: {0}.", summary)), rows);
    }

    public System.Threading.Tasks.Task CopyDiagnosticReportAsync(System.Threading.CancellationToken cancellationToken = default)
        => CopyDiagnosticReportCoreAsync(cancellationToken);

    private System.Threading.Tasks.Task CopyDiagnosticReportCoreAsync(System.Threading.CancellationToken cancellationToken)
    {
        try
        {
            var report = BuildDiagnosticReport(cancellationToken);
            var pkg = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
            pkg.SetText(report);
            global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
            LatestDiagnostic = new DiagnosticResult(DiagnosticsKind.Success, Localization.Loc.Get("SettingsPage.Diagnostics.Report.Copied", "Diagnostic report copied to clipboard."));
        }
        catch (System.Exception ex)
        {
            LatestDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Format("SettingsPage.Diagnostics.Report.ClipboardFailed", "Could not write the report to the clipboard: {0}", ex.Message));
        }
        return System.Threading.Tasks.Task.CompletedTask;
    }

    // Save flow is driven by the page (it owns FileSavePicker). The VM
    // exposes the text builder and an ApplySavedReport callback.
    public string BuildDiagnosticReport(System.Threading.CancellationToken cancellationToken = default)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(Localization.Loc.Get("SettingsPage.Diagnostics.Report.Header", "TorrServe GUI diagnostics"));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.Generated", "Generated: {0}", System.DateTimeOffset.UtcNow.ToString("O")));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.OS", "OS: {0}", System.Runtime.InteropServices.RuntimeInformation.OSDescription));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.AppPid", "App PID: {0}", System.Diagnostics.Process.GetCurrentProcess().Id));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.Endpoint", "Endpoint: {0}", TorrServe.Windows.Settings.TorrServerEndpointSettings.Get(_store) ?? _defaultEndpoint));
        var storedBinary = TorrServe.Windows.Settings.TorrServerBinarySettings.GetAsync(_store, cancellationToken)
            .GetAwaiter().GetResult();
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.Executable", "Executable: {0}", storedBinary ?? Localization.Loc.Get("SettingsPage.Diagnostics.Report.ExecutableNotSelected", "(not selected)")));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.PortCheck", "Port check: {0} — {1}", _portDiagnostic.Kind, _portDiagnostic.Message));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.ExecutableCheck", "Executable check: {0} — {1}", _executableDiagnostic.Kind, _executableDiagnostic.Message));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.ApiKeysCheck", "API keys check: {0} — {1}", _metadataKeysDiagnostic.Kind, _metadataKeysDiagnostic.Message));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.ProcessCheck", "Process check: {0} - {1}", _processDiagnostic.Kind, _processDiagnostic.Message));
        sb.AppendLine(Localization.Loc.Get("SettingsPage.Diagnostics.Report.ExternalDetails", "External process details:"));
        if (_externalProcesses.Count == 0)
        {
            sb.AppendLine(Localization.Loc.Get("SettingsPage.Diagnostics.Report.None", "- none"));
        }
        else
        {
            foreach (var process in _externalProcesses)
            {
                sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.ProcessDetail", "- PID {0}, started {1}, executable {2}, accessible {3}", process.Pid, process.StartedAtUtc.ToString("O"), process.ExecutablePath, process.IsAccessible));
            }
        }
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.MemoryBuffer", "Memory buffer: {0} / {1} bytes", Storage.CacheUsed, Storage.CacheCapacity));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.DiskCache", "Disk cache: {0} bytes at {1}", Storage.DiskCacheSize, Storage.DiskCachePath));
        sb.AppendLine(Localization.Loc.Format("SettingsPage.Diagnostics.Report.FreeDisk", "Free disk: {0} bytes", Storage.FreeDiskSpace));
        sb.Append(Localization.Loc.Format("SettingsPage.Diagnostics.Report.LastDownloaded", "Last downloaded TorrServer: {0}", _lastDownloadedPath ?? Localization.Loc.Get("SettingsPage.Diagnostics.Report.LastDownloadedNone", "(none)"))).AppendLine();
        return sb.ToString();
    }

    public void ApplySavedReport(string savedPath)
    {
        var name = string.IsNullOrWhiteSpace(savedPath) ? Localization.Loc.Get("SettingsPage.Diagnostics.Report.DefaultName", "report") : System.IO.Path.GetFileName(savedPath);
        LatestDiagnostic = new DiagnosticResult(DiagnosticsKind.Success, Localization.Loc.Format("SettingsPage.Diagnostics.Report.Saved", "Diagnostic report saved: {0}.", name));
    }

    public System.Threading.Tasks.Task DownloadLatestTorrServerAsync(System.Threading.CancellationToken cancellationToken = default)
        => DownloadLatestCoreAsync(cancellationToken);

    private async System.Threading.Tasks.Task DownloadLatestCoreAsync(System.Threading.CancellationToken cancellationToken)
    {
        if (_binaryManager is null || IsAnyDiagnosticsBusy) return;
        IsDownloadingLatest = true;
        DownloadProgress = 0;
        DownloadError = null;
        try
        {
            var progress = new Progress<double>(value =>
            {
                var percent = Math.Clamp((int)Math.Round(value * 100), 0, 100);
                DownloadProgress = percent / 100.0;
            });
            var path = await _binaryManager.DownloadLatestAsync(progress, cancellationToken).ConfigureAwait(true);
            LastDownloadedPath = path;
            await TorrServe.Windows.Settings.TorrServerBinarySettings.SetAsync(_store, path, cancellationToken).ConfigureAwait(true);
            ClearLoadedServerSettings();
            TorrServerExecutableChanged?.Invoke(this, path);
            _notificationDispatcher?.NotifyTorrServerUpdated(null);
            LatestDiagnostic = new DiagnosticResult(DiagnosticsKind.Success,
                Localization.Loc.Format("SettingsPage.Diagnostics.Report.Downloaded", "Latest TorrServer downloaded and selected: {0}.", System.IO.Path.GetFileName(path)));
        }
        catch (System.OperationCanceledException) { /* user cancel */ }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] DownloadLatest failed: {ex.GetType().Name}");
            DownloadError = ex.Message;
            LatestDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Format("SettingsPage.Diagnostics.Report.DownloadFailed", "Could not download the latest TorrServer: {0}", ex.Message));
            // SP-56: download failure notifies but must not mark the version as
            // failed for automatic installs (AppDelegate+Actions.swift:50-66).
            _notificationDispatcher?.NotifyCriticalError(ex.Message);
        }
        finally
        {
            IsDownloadingLatest = false;
            DownloadProgress = 0;
        }
    }

    // S-D-2: per-instance "Stop external TorrServer copies" — the
    // destructive slice deferred from S-D-1. macOS's
    // TorrServerDiagnostics.swift:127-202 stopAllDetectedProcesses does
    // an unconditional SIGTERM/SIGKILL sweep. The user's task brief
    // explicitly diverges from macOS here: per-PID selection with a
    // confirm-before-kill step, no broad-name kill, no auto-stop on
    // scan / page mount / refresh. The protection model:
    //   1. Never call Process.Kill in the scan path — only the explicit
    //      Confirm handler runs it.
    //   2. Never expose the self PID (filtered in
    //      ScanExternalTorrServerProcesses) or the managed PID
    //      (_processManager.ProcessId) as a Stop target.
    //   3. Re-resolve the process by PID + StartTimeUtc before issuing
    //      Kill; if the kernel has already recycled the PID to an
    //      unrelated instance, abort and report.
    //   4. After Kill, re-scan and surface three outcomes: stopped /
    //      already gone / failed (with reason from Win32Exception).
    private System.Collections.Generic.List<ExternalTorrServerProcess> _externalProcesses = new();
    public System.Collections.ObjectModel.ReadOnlyCollection<ExternalTorrServerProcess> ExternalProcesses =>
        new(_externalProcesses);
    public bool HasExternalProcesses => _externalProcesses.Count > 0;
    public bool HasNoExternalProcesses => !HasExternalProcesses;

    // Confirm-stack target. Non-null while a Stop is staged but not yet
    // confirmed. Owned by the VM; the page only flips Visibility on
    // `IsStopExternalProcessConfirmOpen`.
    private ExternalTorrServerProcess? _pendingStopExternalProcess;
    public ExternalTorrServerProcess? PendingStopExternalProcess
    {
        get => _pendingStopExternalProcess;
        private set
        {
            _pendingStopExternalProcess = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsStopExternalProcessConfirmOpen));
            RaisePropertyChanged(nameof(PendingStopExternalProcessDisplay));
        }
    }
    public bool IsStopExternalProcessConfirmOpen => _pendingStopExternalProcess is not null;

    // Pure formatting helper for the confirm InfoBar message. Showing the
    // PID + path here is the user-visible identifier of what will be
    // terminated; the comment in the action button also references it.
    public string PendingStopExternalProcessDisplay
    {
        get
        {
            var p = _pendingStopExternalProcess;
            if (p is null) return string.Empty;
            var path = string.IsNullOrEmpty(p.ExecutablePath)
                ? Localization.Loc.Get("SettingsPage.Diagnostics.External.PathUnavailable", "(path unavailable)")
                : p.ExecutablePath;
            return Localization.Loc.Format("SettingsPage.Diagnostics.External.PendingDisplay", "PID {0} — {1}", p.Pid, path);
        }
    }

    private bool _isStoppingExternalProcess;
    public bool IsStoppingExternalProcess
    {
        get => _isStoppingExternalProcess;
        private set
        {
            if (_isStoppingExternalProcess == value) return;
            _isStoppingExternalProcess = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(IsAnyDiagnosticsBusy));
            RaisePropertyChanged(nameof(CanRunDiagnostics));
        }
    }

    // First click on the per-row Stop button. Idempotent against a
    // double-click (CanRunDiagnostics gate covers it). No Kill yet.
    public void BeginStopExternalProcess(ExternalTorrServerProcess process)
    {
        if (process is null) return;
        if (IsAnyDiagnosticsBusy) return;
        // Defence-in-depth: refuse to even stage a self / managed stop.
        if (IsProtectedProcess(process)) return;
        PendingStopExternalProcess = process;
    }

    public void CancelStopExternalProcess()
    {
        PendingStopExternalProcess = null;
    }

    public System.Threading.Tasks.Task ConfirmStopExternalProcessAsync(System.Threading.CancellationToken cancellationToken = default)
        => ConfirmStopExternalProcessCoreAsync(cancellationToken);

    private async System.Threading.Tasks.Task ConfirmStopExternalProcessCoreAsync(System.Threading.CancellationToken cancellationToken)
    {
        var pending = _pendingStopExternalProcess;
        if (pending is null) return;
        if (IsAnyDiagnosticsBusy) return;
        IsStoppingExternalProcess = true;
        try
        {
            // Identity gate: if the staged row has no StartTime (kernel
            // query denied — IsAccessible=false), we have no way to
            // verify the PID still belongs to the same TorrServer
            // instance after re-scan. Refuse to issue Kill rather than
            // risk terminating an unrelated recycled process.
            if (pending.StartedAtUtc == System.DateTime.MinValue)
            {
                ProcessDiagnostic = new DiagnosticResult(DiagnosticsKind.Warning,
                    Localization.Loc.Format("SettingsPage.Diagnostics.External.NotAccessible", "Could not verify PID {0}: process metadata is not accessible (AccessDenied). No action taken.", pending.Pid));
                LatestDiagnostic = ProcessDiagnostic;
                PendingStopExternalProcess = null;
                return;
            }

            // Re-resolve by PID + StartTime. If the kernel already
            // recycled the PID, abort the kill — matches the user's
            // "process could have ended or PID may no longer correspond"
            // race-protection requirement.
            var rescan = await System.Threading.Tasks.Task.Run(
                () => ScanExternalTorrServerProcesses(_processManager?.ProcessId),
                cancellationToken).ConfigureAwait(true);

            var liveMatch = FindMatch(rescan.processes, pending);
            if (liveMatch is null)
            {
                // The pending PID is no longer a "TorrServer" process
                // (exited OR PID recycled to something else). We do NOT
                // call Kill — that would risk terminating an unrelated
                // process. Surface the situation honestly.
                ProcessDiagnostic = new DiagnosticResult(DiagnosticsKind.Warning,
                    Localization.Loc.Format("SettingsPage.Diagnostics.External.NotTorrServer", "External copy PID {0} is no longer a TorrServer process. No action taken.", pending.Pid));
                LatestDiagnostic = ProcessDiagnostic;
                PendingStopExternalProcess = null;
                // Refresh the visible list so the user sees the current
                // state, not the stale snapshot.
                _externalProcesses = new System.Collections.Generic.List<ExternalTorrServerProcess>(rescan.processes);
                RaisePropertyChanged(nameof(ExternalProcesses));
                RaisePropertyChanged(nameof(HasExternalProcesses));
                RaisePropertyChanged(nameof(HasNoExternalProcesses));
                return;
            }

            // PID + StartTime + ProcessName match the staged row. Issue
            // the kill with the same shape TorrServerProcessManager uses
            // for the managed child: Process.Kill(entireProcessTree: true)
            // because TorrServer forks a Go runtime child on Windows.
            try
            {
                using var target = System.Diagnostics.Process.GetProcessById(liveMatch.Pid);
                try
                {
                    target.Kill(entireProcessTree: true);
                }
                catch (System.InvalidOperationException)
                {
                    // Process exited between GetProcessById and Kill.
                    // Fall through to the post-scan success path.
                }
                catch (System.ComponentModel.Win32Exception killEx)
                {
                    ProcessDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                        Localization.Loc.Format("SettingsPage.Diagnostics.External.StopFailed", "Could not stop PID {0}: Win32 {1}: {2}", liveMatch.Pid, killEx.NativeErrorCode, killEx.Message));
                    LatestDiagnostic = ProcessDiagnostic;
                    PendingStopExternalProcess = null;
                    return;
                }
            }
            catch (System.ArgumentException)
            {
                // Process.GetProcessById throws ArgumentException when the
                // PID is not running. Treat as already gone.
            }

            // Wait briefly for the kernel to release the handle, then
            // re-scan and confirm the process is gone. We bound the
            // wait with the same 3s passive grace TorrServerProcessManager
            // uses (TorrServerProcessManager.cs:94). Anything beyond
            // that is a stuck child the user can recover from via
            // taskkill on the captured PID.
            try
            {
                await System.Threading.Tasks.Task.Delay(
                    TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(true);
            }
            catch (System.OperationCanceledException) { /* user cancel mid-wait — fall through to scan */ }

            var finalScan = await System.Threading.Tasks.Task.Run(
                () => ScanExternalTorrServerProcesses(_processManager?.ProcessId),
                cancellationToken).ConfigureAwait(true);

            // Refresh the visible list regardless of outcome.
            _externalProcesses = new System.Collections.Generic.List<ExternalTorrServerProcess>(finalScan.processes);
            RaisePropertyChanged(nameof(ExternalProcesses));
            RaisePropertyChanged(nameof(HasExternalProcesses));
            RaisePropertyChanged(nameof(HasNoExternalProcesses));

            var stillThere = FindMatch(finalScan.processes, pending);
            if (stillThere is null)
            {
                // PID absent from final scan. Either genuinely stopped or
                // the kernel already reaped before we issued Kill. Both
                // are user-visible success.
                ProcessDiagnostic = new DiagnosticResult(DiagnosticsKind.Success,
                    Localization.Loc.Format("SettingsPage.Diagnostics.External.AlreadyStopped", "External copy PID {0} stopped. Active connections to this instance were terminated.", pending.Pid));
                LatestDiagnostic = ProcessDiagnostic;
            }
            else
            {
                // Kill did not remove the process within the grace window.
                // Surface a Failure with the captured PID so the user can
                // escalate to taskkill.
                ProcessDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                    Localization.Loc.Format("SettingsPage.Diagnostics.External.StillRunning", "Could not stop PID {0}: process is still running after 3s. Use taskkill /pid {0} /T /F.", stillThere.Pid));
                LatestDiagnostic = ProcessDiagnostic;
            }
            PendingStopExternalProcess = null;
        }
        catch (System.OperationCanceledException) { /* user-initiated cancel */ }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] ConfirmStopExternalProcess failed: {ex.GetType().Name}");
            ProcessDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Format("SettingsPage.Diagnostics.External.StopException", "Could not stop the external process: {0}", ex.Message));
            LatestDiagnostic = ProcessDiagnostic;
            PendingStopExternalProcess = null;
        }
        finally
        {
            IsStoppingExternalProcess = false;
        }
    }

    // S-D-3: Run full TorrServer check. Mirrors macOS
    // AppDelegate+Diagnostics.swift:81-87 runFullDiagnostics.
    //
    // - Bumps _diagnosticsRevision up-front so any in-flight per-action
    //   check from a previous click that finishes after we set
    //   IsRunningFullDiagnostics will compare against the new counter
    //   and bail out (macOS AppDelegate+Diagnostics.swift:54,74,118).
    // - Cancels and replaces _runFullDiagnosticsCts so a superseded
    //   click cancels the in-flight fan-out before its awaits finish.
    // - Re-entrancy guard: CanRunFullDiagnostics returns false while
    //   _isRunningFullDiagnostics is set, matching the macOS
    //   `guard !mainWindowModel.isRunningDiagnostics else { return }`
    //   at AppDelegate+Diagnostics.swift:82.
    public bool CanRunFullDiagnostics =>
        !IsAnyDiagnosticsBusy
        && _torrServerClient is not null
        && _binaryManager is not null
        && _storageService is not null;

    public System.Threading.Tasks.Task RunFullDiagnosticsAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        if (!CanRunFullDiagnostics) return System.Threading.Tasks.Task.CompletedTask;
        // Bump the revision counter first so any in-flight per-action
        // check that completes AFTER us sees a stale snapshot and
        // discards its own result. Per-action helpers (CheckPortCoreAsync
        // etc.) do not consult _diagnosticsRevision yet, but the
        // IsRunningFullDiagnostics → IsAnyDiagnosticsBusy=true flag
        // already prevents a fresh click from sneaking in during the
        // fan-out. The revision guard applies to the late-response
        // scenario where a per-action click started just before us.
        System.Threading.Interlocked.Increment(ref _diagnosticsRevision);
        var revision = _diagnosticsRevision;
        _runFullDiagnosticsCts?.Cancel();
        _runFullDiagnosticsCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = _runFullDiagnosticsCts.Token;
        return PerformFullDiagnosticsCoreAsync(revision, ct);
    }

    // S-D-3: fan-out the four checks in parallel, then re-verify the
    // revision guard before writing results to the VM state. Mirrors
    // macOS AppDelegate+Diagnostics.swift:89-131 performFullDiagnostics
    // including the snapshot-before-async-let pattern (language, path,
    // managedPID, torrents are read at L101-104 before any await).
    private async System.Threading.Tasks.Task PerformFullDiagnosticsCoreAsync(int revision, System.Threading.CancellationToken cancellationToken)
    {
        // Re-check the guard in case the user raced two clicks.
        if (revision != _diagnosticsRevision) return;
        if (IsRunningFullDiagnostics) return;

        IsRunningFullDiagnostics = true;
        // macOS sets port/process/executable/latestDiagnostic to .checking
        // at L96-99 BEFORE the fan-out. storage is left alone (it is a
        // snapshot, not a banner). We mirror the same — ProcessDiagnostic
        // gets .checking so the existing process row's icon swaps to a
        // spinner instead of leaving a stale result visible. The per-row
        // CheckPort / CheckExecutable buttons already gate their own
        // .checking transitions; we set the same DiagnosticResult so
        // the user sees one consistent "in flight" caption.
        var checking = DiagnosticResult.Checking;
        PortDiagnostic = checking;
        ExecutableDiagnostic = checking;
        ProcessDiagnostic = checking;
        LatestDiagnostic = checking;

        // Snapshot inputs BEFORE any await, mirroring macOS L101-104.
        // Captured values can no longer change mid-run even if the user
        // updates them in the UI between the fan-out and the await.
        var managedPidSnapshot = _processManager?.ProcessId;

        try
        {
            // Run all four checks in parallel. Each task is wrapped so
            // an inner exception (other than cancellation) becomes a
            // Failure DiagnosticResult instead of tearing down the
            // fan-out. macOS uses async let; Task.WhenAll is the C#
            // equivalent that preserves the same shape for an array
            // of results.
            var portTask = SafeCheckPortAsync(cancellationToken);
            var executableTask = SafeCheckExecutableAsync(cancellationToken);
            var processTask = System.Threading.Tasks.Task.Run(
                () => SafeScanExternalProcesses(managedPidSnapshot),
                cancellationToken);
            var storageTask = SafeGetStorageSnapshotAsync(cancellationToken);

            var all = System.Threading.Tasks.Task.WhenAll(portTask, executableTask, processTask, storageTask);
            try
            {
                await all.ConfigureAwait(true);
            }
            catch (System.OperationCanceledException)
            {
                // Fan-out cancelled (superseded click or page unload).
                // Skip writing — late responses would be discarded by
                // the revision guard anyway, but we exit early to
                // avoid one needless raise.
                return;
            }

            // FINAL revision guard — same as macOS L118 `guard revision
            // == diagnosticsRevision else { return }`. After awaiting,
            // a new click may have bumped the counter. Only the latest
            // run writes to VM state; older runs are no-ops.
            if (revision != _diagnosticsRevision) return;

            var portResult = portTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? portTask.Result : DiagnosticResult.Checking;
            var executableResult = executableTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? executableTask.Result : DiagnosticResult.Checking;
            var processResult = processTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? processTask.Result : DiagnosticResult.Checking;
            var storageSnapshot = storageTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion ? storageTask.Result : _storage;

            // Publish the structured process scan (already filtered
            // against self + managed PID inside ScanExternalTorrServerProcesses,
            // already mutated into _externalProcesses by SafeScanExternalProcesses)
            // so the per-row Stop buttons in the existing UI keep working
            // without any extra plumbing.

            // Update individual diagnostics. Each setter raises its
            // own PropertyChanged so the icon + banner update together.
            PortDiagnostic = portResult;
            ExecutableDiagnostic = executableResult;
            ProcessDiagnostic = processResult;
            Storage = storageSnapshot;

            // Aggregate summary mirrors macOS fullDiagnosticSummary
            // (AppDelegate+Diagnostics.swift:133-162): failures →
            // Failure, warnings → Warning, otherwise Success.
            // Storage is intentionally NOT part of the aggregate so
            // a transient storage hiccup does not mask an otherwise
            // healthy TorrServer — matches the macOS shape.
            LatestDiagnostic = FullDiagnosticSummary(portResult, processResult, executableResult);
        }
        catch (System.OperationCanceledException) { /* superseded */ }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] RunFullDiagnostics failed: {ex.GetType().Name}");
            if (revision == _diagnosticsRevision)
            {
                LatestDiagnostic = new DiagnosticResult(DiagnosticsKind.Failure,
                    Localization.Loc.Format("SettingsPage.Diagnostics.RunFull.Failed", "Run full TorrServer check failed: {0}", ex.Message));
            }
        }
        finally
        {
            // Only the latest run (revision still matches) flips the
            // busy flag off. A stale run that finishes after a newer
            // click leaves the flag in the state set by the newer run.
            if (revision == _diagnosticsRevision)
            {
                IsRunningFullDiagnostics = false;
            }
        }
    }

    // S-D-3: aggregate port + process + executable into a single
    // DiagnosticResult. Mirrors macOS fullDiagnosticSummary
    // (AppDelegate+Diagnostics.swift:133-162). Storage is NOT part of
    // the aggregate; it is a snapshot that drives the buffer / disk /
    // free-space rows and does not map to a pass/fail verdict.
    private static DiagnosticResult FullDiagnosticSummary(
        DiagnosticResult port,
        DiagnosticResult process,
        DiagnosticResult executable)
    {
        var checks = new[] { port, process, executable };
        var failures = new System.Collections.Generic.List<string>();
        var warnings = new System.Collections.Generic.List<string>();
        foreach (var c in checks)
        {
            if (c.Kind == DiagnosticsKind.Failure) failures.Add(c.Message);
            else if (c.Kind == DiagnosticsKind.Warning) warnings.Add(c.Message);
        }
        if (failures.Count == 0 && warnings.Count == 0)
        {
            return new DiagnosticResult(DiagnosticsKind.Success,
                Localization.Loc.Get("SettingsPage.Diagnostics.RunFull.Completed", "Run full TorrServer check completed: port, processes, and executable are healthy."));
        }
        var details = string.Join(" ", failures.Concat(warnings).Where(m => !string.IsNullOrEmpty(m)));
        var kind = failures.Count > 0 ? DiagnosticsKind.Failure : DiagnosticsKind.Warning;
        var prefix = failures.Count > 0
            ? Localization.Loc.Get("SettingsPage.Diagnostics.RunFull.ProblemPrefix", "Run full TorrServer check found a problem. ")
            : Localization.Loc.Get("SettingsPage.Diagnostics.RunFull.IssuePrefix", "Run full TorrServer check noted an issue. ");
        return new DiagnosticResult(kind, prefix + details);
    }

    // S-D-3: quiet variants of the per-action checks that DO NOT touch
    // IsCheckingPort / IsCheckingExecutable / IsScanningProcesses / the
    // individual LatestDiagnostic setters. They run under
    // IsRunningFullDiagnostics (which already gates IsAnyDiagnosticsBusy
    // → CanRunDiagnostics → per-action buttons), so flipping the
    // per-row busy flags inside the fan-out would either be a no-op or
    // cause a feedback loop on the UI. They return DiagnosticResult
    // for the caller to publish atomically after the final revision
    // guard.
    private async System.Threading.Tasks.Task<DiagnosticResult> SafeCheckPortAsync(System.Threading.CancellationToken cancellationToken)
    {
        try
        {
            await _torrServerClient!.CheckHealthAsync(cancellationToken).ConfigureAwait(true);
            return new DiagnosticResult(DiagnosticsKind.Success,
                Localization.Loc.Get("SettingsPage.Diagnostics.Port.Ok", "Port 8090 responds: TorrServer API is available."));
        }
        catch (System.OperationCanceledException) { throw; }
        catch (System.Exception ex)
        {
            return new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Format("SettingsPage.Diagnostics.Port.Failed", "Port 8090 is not responding: {0}", ex.Message));
        }
    }

    private async System.Threading.Tasks.Task<DiagnosticResult> SafeCheckExecutableAsync(System.Threading.CancellationToken cancellationToken)
    {
        try
        {
            var stored = await TorrServe.Windows.Settings.TorrServerBinarySettings
                .GetAsync(_store, cancellationToken).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(stored))
            {
                return new DiagnosticResult(DiagnosticsKind.Failure,
                    Localization.Loc.Get("SettingsPage.Diagnostics.Executable.NotSelected", "No TorrServer executable selected."));
            }
            var version = await _binaryManager!
                .GetInstalledVersionAsync(stored!, cancellationToken)
                .ConfigureAwait(true);
            if (version is null)
            {
                return new DiagnosticResult(DiagnosticsKind.Warning,
                    Localization.Loc.Get("SettingsPage.Diagnostics.Executable.NotMatrixVersion", "The executable was found but did not return a MatriX version. It may not be a TorrServer build."));
            }
            return new DiagnosticResult(DiagnosticsKind.Success,
                Localization.Loc.Format("SettingsPage.Diagnostics.Executable.Valid", "Executable is valid: {0}.", version.DisplayName));
        }
        catch (System.OperationCanceledException) { throw; }
        catch (System.Exception ex)
        {
            return new DiagnosticResult(DiagnosticsKind.Failure,
                Localization.Loc.Format("SettingsPage.Diagnostics.Executable.InspectFailed", "Could not inspect the executable: {0}", ex.Message));
        }
    }

    private DiagnosticResult SafeScanExternalProcesses(int? managedPidSnapshot)
    {
        var snapshot = ScanExternalTorrServerProcesses(managedPidSnapshot);
        // Publish the structured list to the existing field so the
        // per-row Stop buttons keep working without any XAML change.
        _externalProcesses = new System.Collections.Generic.List<ExternalTorrServerProcess>(snapshot.processes);
        RaisePropertyChanged(nameof(ExternalProcesses));
        RaisePropertyChanged(nameof(HasExternalProcesses));
        RaisePropertyChanged(nameof(HasNoExternalProcesses));
        return snapshot.result;
    }

    private async System.Threading.Tasks.Task<TorrServe.Core.Models.TorrServerStorageSnapshot> SafeGetStorageSnapshotAsync(System.Threading.CancellationToken cancellationToken)
    {
        try
        {
            return await _storageService!.GetSnapshotAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (System.OperationCanceledException) { throw; }
        catch
        {
            // Storage errors are intentionally NOT surfaced as a
            // banner — matches macOS where storage is not in the
            // aggregate summary. Return the last known snapshot so the
            // UI continues to show numbers rather than empties.
            return _storage;
        }
    }

    // Cross-scan identity: same PID AND same StartTime AND ProcessName
    // matches the allowlist. Without all three the PID could be a
    // recycled handle to an unrelated process. If the staged target has
    // no StartTime (kernel query was denied — IsAccessible=false),
    // identity is not verifiable and we refuse to match; the caller must
    // surface this to the user instead of issuing Kill.
    private static ExternalTorrServerProcess? FindMatch(
        IReadOnlyList<ExternalTorrServerProcess> snapshot,
        ExternalTorrServerProcess target)
    {
        if (target.StartedAtUtc == System.DateTime.MinValue) return null;
        for (var i = 0; i < snapshot.Count; i++)
        {
            var row = snapshot[i];
            if (row.Pid != target.Pid) continue;
            if (row.StartedAtUtc != target.StartedAtUtc) continue;
            return row;
        }
        return null;
    }

    // Defence-in-depth guard. Never stage a self or managed stop even if
    // a stale row slipped through (e.g. the user opened the page on one
    // machine, the managed PID changed, they scanned on another).
    private bool IsProtectedProcess(ExternalTorrServerProcess process)
    {
        if (process is null) return true;
        var selfPid = System.Diagnostics.Process.GetCurrentProcess().Id;
        if (process.Pid == selfPid) return true;
        var managed = _processManager?.ProcessId;
        if (managed.HasValue && process.Pid == managed.Value) return true;
        return false;
    }

    private static bool TryValidate(string input, out Uri? uri, out string? error)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            uri = null;
            error = Localization.Loc.Get("SettingsPage.Endpoint.Empty.Message", "Endpoint cannot be empty.");
            return false;
        }
        var trimmed = input.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "http://" + trimmed;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var candidate))
        {
            uri = null;
            error = Localization.Loc.Get("SettingsPage.Endpoint.InvalidUrl.Message", "Not a valid URL.");
            return false;
        }
        if (candidate.Scheme != Uri.UriSchemeHttp && candidate.Scheme != Uri.UriSchemeHttps)
        {
            uri = null;
            error = Localization.Loc.Get("SettingsPage.Endpoint.InvalidScheme.Message", "Scheme must be http or https.");
            return false;
        }
        uri = new Uri(candidate.GetLeftPart(UriPartial.Authority) + "/");
        error = null;
        return true;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void RaisePropertyChanged([CallerMemberName] string? name = null)
    {
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        else
            _dispatcher.TryEnqueue(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)));
    }
}
