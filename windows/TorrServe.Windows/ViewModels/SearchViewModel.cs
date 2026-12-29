using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Core.Services;
using TorrServe.Core.Services.BackendLog;
using TorrServe.Core.Services.TorrentMetainfo;
using TorrServe.Windows.Models;
using TorrServe.Windows.Settings;

namespace TorrServe.Windows.ViewModels;

/// <summary>
/// W10.22 integration: sort field for the results list. Mirrors macOS
/// <c>SearchSortField</c> in v2.10.1 (<c>Sources/Features/Search/Models</c>).
/// Only runtime-only persistence this slice (no LocalSettings) per the
/// user's earlier direction. Added on top of the h15 W10.20-rf1
/// SearchViewModel so the sort menu wires into the existing
/// <see cref="SearchViewModel.Results"/> without disturbing the
/// Add / Remove flow.
/// </summary>
public enum SearchSortField
{
    Seeders = 0,
    Peers = 1,
    Size = 2,
}

/// <summary>
/// ViewModel for the W08 Search page. Drives the <c>ITorrentSearchClient</c>
/// against one of the 5 provider enum values and pipes matches into an
/// <see cref="ObservableCollection{SearchResultRow}"/> for the ListView.
///
/// W10.22 integration: combines
///   (a) W10.20-rf1 (h15) — 4-state Add + Remove from Library via
///       <see cref="SearchAddStatus"/>, LastAddError surface,
///       server-hash cache, SelectedCanRemove, AttachServerHashToRow,
///       RemoveSelectedFromLibraryAsync, OnTorrentRemoved event;
///   (b) v2.10.1 parity (h16) — SortField/SortAscending/SortedResults
///       projection, source-status counters (TotalSourceCount /
///       CompletedSourceCount / SourceErrorsCount / HasSourceStatus /
///       SourceStatusCaption);
///   (c) Windows-only extras — SelectedCanWatch, WatchSelectedAsync,
///       SelectedCanRemove, RemoveSelectedFromLibraryAsync (no macOS
///       search side equivalent in Silicon v2.10.1).
///
/// Lifetime: registered singleton. The <see cref="CancellationTokenSource"/>
/// is cancelled on <see cref="Dispose"/> so any in-flight search returns
/// promptly when the app shuts down. <see cref="Dispose"/> is wired by the
/// composition root on process exit, NOT by per-navigation page Unloaded
/// events (the SearchPage no longer disposes the VM).
/// W10.22-rf3: also bumps <c>_searchGeneration</c> and swaps
/// <c>_searchCts</c> per invocation so a late-arriving response cannot
/// repopulate Results after the user clears the Query (or after a newer
/// SearchAsync takes over).
/// </summary>
public sealed class SearchViewModel : INotifyPropertyChanged, IDisposable
{
    // macOS UserDefaults keys: TorrentSearchMode / TorrentSearchEnabledProviders
    // (SearchViewModel.swift:76-80). Windows stores them in settings.json.
    private const string TorrentSearchModeKey = "search.torrentSearch.mode";
    private const string TorrentSearchEnabledProvidersKey = "search.torrentSearch.enabledProviders";
    private const string JackettSourceName = "Jackett";

    private readonly ITorrentSearchClient _searchClient;
    private readonly ITorrServerClient _torrClient;
    private readonly IVideoPlayerLauncher? _playerLauncher;
    private readonly TorrServerStatusViewModel _statusVm;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ICredentialStore _credentialStore;
    private readonly IJackettClient? _jackettClient;
    private readonly IBackendLogger? _logger;
    private readonly CancellationTokenSource _shutdownCts = new();
    private bool _disposed;

    // W10.22-rf3: per-search cancellation + generation guard. Mirrors
    // macOS SearchViewModel.swift `searchRevision` + `searchTask?.cancel()`
    // (Sources/Features/Search/ViewModels/SearchViewModel.swift:110-123,
    // 205-217, 258, 269). Each SearchAsync invocation increments
    // _searchGeneration and swaps _searchCts so a late-arriving response
    // cannot repopulate Results after the user cleared Query (or after a
    // newer SearchAsync took over). Lifetime: disposed in Dispose().
    private int _searchGeneration;
    private CancellationTokenSource? _searchCts;
    // N-3: trimmed query of the in-flight search so only exact re-entry is skipped.
    private string? _activeSearchQuery;

    private readonly TorrentSearchProvider[] _providers = Enum.GetValues<TorrentSearchProvider>();

    /// <summary>
    /// Set of normalized identifiers for rows that were successfully
    /// added to TorrServer this session. Keyed by the lower-cased info
    /// hash when extractable from the magnet, otherwise the magnet URL
    /// itself (which already normalizes via Uri.ToString). The SearchPage
    /// DataTemplate binds <c>IsAdded</c> on each row against this set.
    /// </summary>
    public HashSet<string> AddedRowIDs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Fires AFTER a successful TorrServer add. The argument is the
    /// SERVER'S RAW HASH as returned by <c>NativeTorrent.Hash</c> in the
    /// TorrServer add response — whatever encoding TorrServer chose to
    /// store the new torrent under (hex or Base32 BTIH).
    ///
    /// Distinct from the canonical row identity used in
    /// <see cref="AddedRowIDs"/>: that one is always normalized to
    /// lowercase hex via <c>NormalizeHash</c> so re-search membership
    /// checks against <c>HashFromMagnet(magnet)</c> always match. The
    /// refresh argument here must mirror the encoding TorrServer used in
    /// its DB so <c>LibraryViewModel.RefreshImmediatelyAsync</c> can find
    /// the new torrent in the live list.
    ///
    /// Mirrors Swift's deliberate separation
    /// (Sources/Features/Search/ViewModels/SearchViewModel.swift:317-319):
    /// <c>addedResultIDs.insert(result.id)</c> uses canonical
    /// "btih:&lt;hex&gt;", while <c>onTorrentAdded?(hash)</c> passes the
    /// server's raw hash. Does NOT fire on the error path.
    /// </summary>
    public event Action<string>? OnTorrentAdded;

    /// <summary>
    /// Returns <c>true</c> when <paramref name="rowKey"/> matches a hash
    /// (or magnet URL) that was successfully added to TorrServer in this
    /// session. The row template computes <c>rowKey</c> the same way as
    /// <see cref="AddResultAsync"/> (via <see cref="TorrentSearchIdentity.HashFromMagnet"/>)
    /// and binds <c>IsAdded</c> to this helper.
    /// </summary>
    public bool IsAdded(string rowKey) => AddedRowIDs.Contains(rowKey);

    // ===== Search sources (W12 search-sources slice) =====
    // Mirrors macOS SearchViewModel.swift:13-14, 76-108: one mode
    // (TorrentSearch / Jackett / Combined) plus a per-provider enable set,
    // both persisted, replacing the W10.22 single-provider ComboBox.

    private TorrentSearchMode _mode = TorrentSearchMode.TorrentSearch;
    public TorrentSearchMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            _ = PersistModeAsync(value);
            InvalidateSearch();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ModeIndex));
            OnPropertyChanged(nameof(ModeDetail));
            NotifyConfigurationChanged();
        }
    }

    /// <summary>TwoWay ComboBox.SelectedIndex binding for the toolbar mode picker.</summary>
    public int ModeIndex
    {
        get => (int)_mode;
        set
        {
            if (value >= (int)TorrentSearchMode.TorrentSearch && value <= (int)TorrentSearchMode.Combined)
            {
                Mode = (TorrentSearchMode)value;
            }
        }
    }

    public string ModeDetail => SearchSourceDisplay.ModeDetail(_mode);

    /// <summary>ComboBox items for the toolbar mode picker; updated in place on language switch.</summary>
    public ObservableCollection<string> ModeTitles { get; } = new();

    private void RefreshModeTitles()
    {
        var titles = new[]
        {
            SearchSourceDisplay.ModeTitle(TorrentSearchMode.TorrentSearch),
            SearchSourceDisplay.ModeTitle(TorrentSearchMode.Jackett),
            SearchSourceDisplay.ModeTitle(TorrentSearchMode.Combined),
        };
        if (ModeTitles.Count != titles.Length)
        {
            ModeTitles.Clear();
            foreach (var title in titles) ModeTitles.Add(title);
            return;
        }
        for (var i = 0; i < titles.Length; i++)
        {
            if (ModeTitles[i] != titles[i]) ModeTitles[i] = titles[i];
        }
    }

    private readonly HashSet<TorrentSearchProvider> _enabledProviders = new(Enum.GetValues<TorrentSearchProvider>());

    public ObservableCollection<ProviderToggleRow> ProviderToggles { get; } = new();

    public void SetProviderEnabled(TorrentSearchProvider provider, bool enabled)
    {
        var changed = enabled ? _enabledProviders.Add(provider) : _enabledProviders.Remove(provider);
        if (!changed) return;
        _ = PersistEnabledProvidersAsync();
        InvalidateSearch();
        NotifyConfigurationChanged();
    }

    private async Task PersistModeAsync(TorrentSearchMode mode)
    {
        try { await _settingsStore.SetAsync(TorrentSearchModeKey, ModeKeyValue(mode)).ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[SearchViewModel] persist mode failed: {ex.GetType().Name}"); }
    }

    private async Task PersistEnabledProvidersAsync()
    {
        try
        {
            var names = _providers.Where(_enabledProviders.Contains).Select(provider => provider.ToString()).ToArray();
            await _settingsStore.SetAsync(TorrentSearchEnabledProvidersKey, names).ConfigureAwait(false);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[SearchViewModel] persist sources failed: {ex.GetType().Name}"); }
    }

    private static string ModeKeyValue(TorrentSearchMode mode) => mode switch
    {
        TorrentSearchMode.Jackett => "jackett",
        TorrentSearchMode.Combined => "combined",
        _ => "torrentSearch",
    };

    private static bool TryParseMode(string? value, out TorrentSearchMode mode)
    {
        switch ((value ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "torrentsearch": mode = TorrentSearchMode.TorrentSearch; return true;
            case "jackett": mode = TorrentSearchMode.Jackett; return true;
            case "combined": mode = TorrentSearchMode.Combined; return true;
            default: mode = TorrentSearchMode.TorrentSearch; return false;
        }
    }

    /// <summary>
    /// Loads persisted mode + enabled providers + the saved Jackett server
    /// on page load. Mode defaults to Jackett when a complete Jackett
    /// configuration is already stored, otherwise TorrentSearch (macOS
    /// SearchViewModel.swift:76-80).
    /// </summary>
    public async Task LoadPreferencesAsync(CancellationToken ct = default, bool clearSnapshot = true)
    {
        try
        {
            var storedMode = await _settingsStore.GetAsync<string>(TorrentSearchModeKey, ct).ConfigureAwait(true);
            var storedProviders = await _settingsStore.GetAsync<string[]>(TorrentSearchEnabledProvidersKey, ct).ConfigureAwait(true);
            await LoadJackettConfigurationAsync(ct).ConfigureAwait(true);
            if (storedProviders is not null)
            {
                _enabledProviders.Clear();
                foreach (var name in storedProviders)
                {
                    if (Enum.TryParse<TorrentSearchProvider>(name, ignoreCase: true, out var provider))
                        _enabledProviders.Add(provider);
                }
                SyncProviderToggles();
            }
            var mode = TryParseMode(storedMode, out var parsed)
                ? parsed
                : (JackettIsConfigured ? TorrentSearchMode.Jackett : TorrentSearchMode.TorrentSearch);
            if (_mode != mode)
            {
                _mode = mode;
                OnPropertyChanged(nameof(Mode));
                OnPropertyChanged(nameof(ModeIndex));
                OnPropertyChanged(nameof(ModeDetail));
            }
            if (clearSnapshot) ClearSearchSnapshot(cancelInFlight: true);
            NotifyConfigurationChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SearchViewModel] load preferences failed: {ex.GetType().Name}");
        }
    }

    private void SyncProviderToggles()
    {
        foreach (var row in ProviderToggles)
        {
            row.SetEnabledSilently(_enabledProviders.Contains(row.Provider));
        }
    }

    // ===== Jackett server form (mirrors SearchSourcesSettingsView.swift:73-103) =====

    private JackettConfiguration? _savedJackettConfiguration;
    public bool JackettIsConfigured => _savedJackettConfiguration is not null;

    private string _jackettServerUrlInput = string.Empty;
    public string JackettServerUrlInput
    {
        get => _jackettServerUrlInput;
        set
        {
            if (_jackettServerUrlInput == value) return;
            _jackettServerUrlInput = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanOpenJackett));
            OnPropertyChanged(nameof(CanSaveJackett));
        }
    }

    private string _jackettApiKeyInput = string.Empty;
    public string JackettApiKeyInput
    {
        get => _jackettApiKeyInput;
        set
        {
            if (_jackettApiKeyInput == value) return;
            _jackettApiKeyInput = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSaveJackett));
        }
    }

    private bool _jackettAllowUnauthenticated;
    public bool JackettAllowUnauthenticated
    {
        get => _jackettAllowUnauthenticated;
        set
        {
            if (_jackettAllowUnauthenticated == value) return;
            _jackettAllowUnauthenticated = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSaveJackett));
            OnPropertyChanged(nameof(CanOpenJackett));
        }
    }

    private bool _jackettAllowHttp = true;
    public bool JackettAllowHttp
    {
        get => _jackettAllowHttp;
        set
        {
            if (_jackettAllowHttp == value) return;
            _jackettAllowHttp = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSaveJackett));
            OnPropertyChanged(nameof(CanOpenJackett));
        }
    }

    public JackettConfiguration JackettInput => new(
        JackettServerUrlInput ?? string.Empty,
        JackettApiKeyInput ?? string.Empty,
        JackettAllowUnauthenticated,
        JackettAllowHttp);

    public bool CanSaveJackett => !IsTestingJackett && JackettInput.IsComplete;

    public bool CanOpenJackett => JackettInput.NormalizedServerUri is { UserInfo: "" };

    private bool _isTestingJackett;
    public bool IsTestingJackett
    {
        get => _isTestingJackett;
        private set
        {
            if (_isTestingJackett == value) return;
            _isTestingJackett = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanSaveJackett));
            OnPropertyChanged(nameof(CanOpenJackett));
        }
    }

    private string _jackettConnectionMessage = string.Empty;
    public string JackettConnectionMessage
    {
        get => _jackettConnectionMessage;
        private set
        {
            if (_jackettConnectionMessage == value) return;
            _jackettConnectionMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowsJackettConnectionMessage));
            OnPropertyChanged(nameof(ShowsJackettConnectionHealthy));
            OnPropertyChanged(nameof(ShowsJackettConnectionWarning));
        }
    }

    private bool _jackettConnectionHealthy;
    public bool JackettConnectionHealthy
    {
        get => _jackettConnectionHealthy;
        private set
        {
            if (_jackettConnectionHealthy == value) return;
            _jackettConnectionHealthy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowsJackettConnectionHealthy));
            OnPropertyChanged(nameof(ShowsJackettConnectionWarning));
        }
    }

    public bool ShowsJackettConnectionMessage => !string.IsNullOrEmpty(_jackettConnectionMessage);
    public bool ShowsJackettConnectionHealthy => ShowsJackettConnectionMessage && _jackettConnectionHealthy;
    public bool ShowsJackettConnectionWarning => ShowsJackettConnectionMessage && !_jackettConnectionHealthy;

    public bool ShowsTorrentSearchSection => SearchSourceDisplay.UsesTorrentSearch(_mode);
    public bool ShowsJackettSection => SearchSourceDisplay.UsesJackett(_mode);
    public bool ShowsNoProviderWarning => SearchSourceDisplay.UsesTorrentSearch(_mode) && _enabledProviders.Count == 0;
    public bool ShowsCombinedJackettHint => _mode == TorrentSearchMode.Combined && !JackettIsConfigured;
    public bool ShowsUseTorrentSearchFallback => _mode == TorrentSearchMode.Jackett;

    public bool IsConfigured =>
        (SearchSourceDisplay.UsesTorrentSearch(_mode) && _enabledProviders.Count > 0)
        || (SearchSourceDisplay.UsesJackett(_mode) && JackettIsConfigured);

    public async Task LoadJackettConfigurationAsync(CancellationToken ct = default)
    {
        var url = await JackettSettings.GetServerUrlAsync(_settingsStore, ct).ConfigureAwait(true);
        var key = await _credentialStore.GetSecretAsync(JackettSettings.Key, ct).ConfigureAwait(true) ?? string.Empty;
        var allowUnauthenticated = await JackettSettings.GetAllowUnauthenticatedAsync(_settingsStore, ct).ConfigureAwait(true);
        var allowHttp = await JackettSettings.GetAllowHttpAsync(_settingsStore, ct).ConfigureAwait(true);
        JackettAllowUnauthenticated = allowUnauthenticated;
        JackettAllowHttp = allowHttp;
        var configuration = new JackettConfiguration(
            url,
            key,
            allowUnauthenticated,
            allowHttp);
        var saved = configuration.IsComplete ? configuration : null;
        var jackettChanged = _savedJackettConfiguration != saved;
        _savedJackettConfiguration = saved;
        JackettServerUrlInput = url;
        JackettApiKeyInput = key;
        if (jackettChanged)
        {
            OnPropertyChanged(nameof(JackettIsConfigured));
            NotifyConfigurationChanged();
        }
    }

    public void ResetJackettConnectionStatus() => SetJackettConnection(false, string.Empty);

    private void SetJackettConnection(bool healthy, string message)
    {
        JackettConnectionHealthy = healthy;
        JackettConnectionMessage = message;
    }

    /// <summary>
    /// Save &amp; Test from the Search Sources flyout. Same contract as
    /// Settings -> Interface &amp; Search (SettingsViewModel.SaveJackettAsync):
    /// persist the URL + API key only after IJackettClient.CheckAsync succeeds.
    /// </summary>
    public async Task SaveJackettAsync(CancellationToken ct = default)
    {
        var candidate = JackettInput;
        if (candidate.NormalizedServerUri is null)
        {
            var message = candidate.UsesHttpScheme
                ? Localization.Loc.Get("SettingsPage.Jackett.Error.HttpsRequired", "Jackett address must use HTTPS. Turn on Allow HTTP to use a plain address.")
                : Localization.Loc.Get("SettingsPage.Jackett.Error.InvalidAddress", "Enter a valid Jackett address.");
            SetJackettConnection(false, message);
            return;
        }
        if (!candidate.AllowUnauthenticated && !candidate.HasApiKey)
        {
            SetJackettConnection(false, Localization.Loc.Get("SettingsPage.Jackett.Error.MissingKey", "Enter the Jackett API key."));
            return;
        }
        if (_jackettClient is null) return;
        try
        {
            IsTestingJackett = true;
            SetJackettConnection(false, string.Empty);
            await _jackettClient.CheckAsync(candidate, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;
            var normalizedUrl = candidate.NormalizedServerUri!.AbsoluteUri.TrimEnd('/');
            var normalizedKey = candidate.ApiKey.Trim();
            // Secret first: a DPAPI failure leaves the previously saved pair intact.
            if (normalizedKey.Length == 0)
                await _credentialStore.RemoveSecretAsync(JackettSettings.Key, ct).ConfigureAwait(true);
            else
                await _credentialStore.SetSecretAsync(JackettSettings.Key, normalizedKey, ct).ConfigureAwait(true);
            await JackettSettings.SetServerUrlAsync(_settingsStore, normalizedUrl, ct).ConfigureAwait(true);
            await JackettSettings.SetAllowUnauthenticatedAsync(_settingsStore, candidate.AllowUnauthenticated, ct).ConfigureAwait(true);
            await JackettSettings.SetAllowHttpAsync(_settingsStore, candidate.AllowHttp, ct).ConfigureAwait(true);
            _savedJackettConfiguration = new JackettConfiguration(
                normalizedUrl, normalizedKey, candidate.AllowUnauthenticated, candidate.AllowHttp);
            JackettServerUrlInput = normalizedUrl;
            JackettApiKeyInput = normalizedKey;
            OnPropertyChanged(nameof(JackettIsConfigured));
            SetJackettConnection(true, Localization.Loc.Get("SettingsPage.Jackett.Message.Ready", "Jackett is connected and ready."));
            if (SearchSourceDisplay.UsesJackett(_mode)) InvalidateSearch();
            NotifyConfigurationChanged();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            SetJackettConnection(false, Localization.Loc.Get("SettingsPage.Jackett.Error.Timeout", "Jackett did not respond in time. Check the address and try again."));
        }
        catch (HttpRequestException ex) when (ex.StatusCode is not null)
        {
            SetJackettConnection(false, ex.Message);
        }
        catch (HttpRequestException ex) when (TorrentAddDiagnostics.TryGet(ex, out var diagnostic) && diagnostic.Error == TorrentAddError.Timeout)
        {
            SetJackettConnection(false, Localization.Loc.Get("SettingsPage.Jackett.Error.Timeout", "Jackett did not respond in time. Check the address and try again."));
        }
        catch (HttpRequestException ex)
        {
            SetJackettConnection(false, string.IsNullOrWhiteSpace(ex.Message)
                ? Localization.Loc.Get("SettingsPage.Jackett.Error.Unreachable", "Could not contact Jackett. Check the address and try again.")
                : ex.Message);
        }
        catch (InvalidDataException ex)
        {
            SetJackettConnection(false, ex.Message);
        }
        catch (ArgumentException ex)
        {
            SetJackettConnection(false, ex.Message);
        }
        catch (InvalidOperationException)
        {
            SetJackettConnection(false, Localization.Loc.Get("SettingsPage.Jackett.Error.SaveFailed", "Could not save the Jackett server. Windows DPAPI unavailable."));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SearchViewModel] SaveJackett failed: {ex.GetType().Name}");
            SetJackettConnection(false, Localization.Loc.Get("SettingsPage.Jackett.Error.SaveFailed", "Could not save the Jackett server. Windows DPAPI unavailable."));
        }
        finally
        {
            IsTestingJackett = false;
        }
    }

    public void OpenJackett()
    {
        var uri = JackettInput.NormalizedServerUri;
        if (uri is null || !string.IsNullOrEmpty(uri.UserInfo)) return;
        try { _ = global::Windows.System.Launcher.LaunchUriAsync(uri); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[SearchViewModel] open Jackett failed: {ex.GetType().Name}"); }
    }

    private void NotifyConfigurationChanged()
    {
        OnPropertyChanged(nameof(IsConfigured));
        OnPropertyChanged(nameof(ShowsSetup));
        OnPropertyChanged(nameof(ShowsEmptyQuery));
        OnPropertyChanged(nameof(ShowsLoading));
        OnPropertyChanged(nameof(ShowsNoResults));
        OnPropertyChanged(nameof(NoResultsTitle));
        OnPropertyChanged(nameof(NoResultsBody));
        OnPropertyChanged(nameof(CanSearch));
        OnPropertyChanged(nameof(ShowsTorrentSearchSection));
        OnPropertyChanged(nameof(ShowsJackettSection));
        OnPropertyChanged(nameof(ShowsNoProviderWarning));
        OnPropertyChanged(nameof(ShowsCombinedJackettHint));
        OnPropertyChanged(nameof(ShowsUseTorrentSearchFallback));
        OnPropertyChanged(nameof(SetupBody));
    }

    /// <summary>W11-style live language switch: re-read every localized string.</summary>
    public void RefreshLocalizedStrings()
    {
        RefreshModeTitles();
        OnPropertyChanged(nameof(ModeDetail));
        OnPropertyChanged(nameof(SetupBody));
        OnPropertyChanged(nameof(NoResultsTitle));
        OnPropertyChanged(nameof(NoResultsBody));
        foreach (var row in ProviderToggles) row.RefreshLocalizedText();
        // Ready message is the only connection message with a resx key; keep it
        // in the new language, error details from the network stay as delivered.
        if (_jackettConnectionHealthy && ShowsJackettConnectionMessage)
            JackettConnectionMessage = Localization.Loc.Get("SettingsPage.Jackett.Message.Ready", "Jackett is connected and ready.");
    }

    /// <summary>Raised when the user starts a search without any configured source.</summary>
    public event Action? SourcesConfigurationRequested;

    private string _query = "";
    public string Query
    {
        get => _query;
        set
        {
            if (_query == value) return;
            _query = value;
            OnPropertyChanged();
            // W08 H11: CanSearch depends on Query; raise it here so the
            // Search button enables/disables as the user types.
            OnPropertyChanged(nameof(CanSearch));
            // W10.22-rf3: clearing the query must drop the current search
            // snapshot immediately. Without this, an empty field still
            // shows the previous Results, SelectedResult, source-status
            // counters, and HasSearched=true — the user is staring at
            // stale data while the field reads blank. Mirrors macOS
            // SearchViewModel.invalidateSearch() (SearchViewModel.swift:110-123)
            // which Swift fires from provider changes; the W10.22-rf3
            // Windows port also fires it when Query becomes blank/whitespace
            // so the Search page resets to "enter a query" without
            // requiring a provider switch. Persists AddedRowIDs and
            // TorrServer state — only the search snapshot is dropped.
            if (string.IsNullOrWhiteSpace(_query))
            {
                ClearSearchSnapshot(cancelInFlight: true);
            }
        }
    }

    public ObservableCollection<SearchResultRow> Results { get; } = new();

    public SearchViewModel(
        ITorrentSearchClient searchClient,
        ITorrServerClient torrClient,
        TorrServerStatusViewModel statusVm,
        IVideoPlayerLauncher? playerLauncher,
        IAppSettingsStore settingsStore,
        ICredentialStore credentialStore,
        IJackettClient? jackettClient,
        IBackendLogger? logger = null)
    {
        _searchClient = searchClient;
        _torrClient = torrClient;
        _playerLauncher = playerLauncher;
        _statusVm = statusVm;
        _settingsStore = settingsStore;
        _credentialStore = credentialStore;
        _jackettClient = jackettClient;
        _logger = logger;
        // H11 review-fix #1: forward TorrServerStatusViewModel.Status
        // changes as ServerIsRunning notifications. Status VM is a
        // singleton with the same lifetime as the process, so no
        // unsubscribe is needed (Dispose() never runs in this app's
        // AppServices shutdown wiring).
        _statusVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TorrServerStatusViewModel.Status))
            {
                OnPropertyChanged(nameof(ServerIsRunning));
                // W10.22 integration: SelectedCanWatch depends on
                // ServerIsRunning - raise it on every Status flip so the
                // Watch button enables/disables alongside the
                // Server-offline InfoBar.
                OnPropertyChanged(nameof(SelectedCanWatch));
            }
        };
        RefreshModeTitles();
        foreach (var provider in _providers)
        {
            ProviderToggles.Add(new ProviderToggleRow(provider, _enabledProviders.Contains(provider), SetProviderEnabled));
        }
        StatusText = Localization.Loc.Get("SearchViewModel.EnterQuery", "Enter a search query.");
        // ShowsNoResults depends on Results.Count, but
        // ObservableCollection<T>.Count does not raise a property
        // change on the VM. Forward CollectionChanged as
        // ShowsNoResults notifications so the overlay flips when
        // the search lands.
        Results.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ShowsNoResults));
            OnPropertyChanged(nameof(SortedResults));
        };
        _sortField = SearchSortField.Seeders;
        _sortAscending = false;
    }

    private bool _isSearching;
    // W10.22-rf4: setter widened from `private` to `internal` so the
    // private ClearSearchSnapshot helper can flip the loading flag off
    // when the user empties the Query field while a search is in
    // flight. Without this, the EmptyQuery overlay was hidden behind
    // the still-active `IsSearching` flag (ShowsEmptyQuery depends on
    // !IsSearching), the Search button stayed disabled (CanSearch
    // depends on !IsSearching), and the next typed query could not
    // start until the in-flight provider responded and its finally
    // block turned the flag off.
    public bool IsSearching
    {
        get => _isSearching;
        internal set
        {
            if (_isSearching == value) return;
            _isSearching = value;
            OnPropertyChanged();
            // W08 H11: CanSearch depends on IsSearching; raise it here
            // so the Search button disables while the query is in
            // flight and re-enables when it lands.
            OnPropertyChanged(nameof(CanSearch));
            // H11 review-fix #3: Shows* overlays depend on IsSearching;
            // explicit raises are required for OneWay x:Bind on
            // computed properties (the leaf name must match
            // PropertyChangedEventArgs.PropertyName).
            OnPropertyChanged(nameof(ShowsLoading));
            OnPropertyChanged(nameof(ShowsEmptyQuery));
            OnPropertyChanged(nameof(ShowsNoResults));
        }
    }

    private string _statusText = "";
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText == value) return;
            _statusText = value;
            OnPropertyChanged();
        }
    }

    // W08 H11: distinguishes "first time, user has not searched yet"
    // (shows EmptyQuery overlay) from "searched but no results"
    // (shows NoResults overlay). Flipped true after the first
    // successful SearchAsync and back to false when the user picks a
    // different provider.
    private bool _hasSearched;
    public bool HasSearched
    {
        get => _hasSearched;
        private set
        {
            if (_hasSearched == value) return;
            _hasSearched = value;
            OnPropertyChanged();
            // H11 review-fix #3: ShowsEmptyQuery and ShowsNoResults
            // depend on HasSearched; raise both.
            OnPropertyChanged(nameof(ShowsEmptyQuery));
            OnPropertyChanged(nameof(ShowsNoResults));
            OnPropertyChanged(nameof(NoResultsTitle));
            OnPropertyChanged(nameof(NoResultsBody));
            OnPropertyChanged(nameof(HasSourceStatus));
        }
    }

    // W08 H11: re-search guard that disables the toolbar Search
    // button while a query is in flight AND when the query is blank.
    // Mirrors LibraryViewModel.CanSubmitMagnet (NOT IsSearching AND
    // input non-empty) so both toolbar surfaces share the same enable
    // semantics. Replaces the raw IsSearching-inverse binding that the
    // previous SearchPage used (which let the user click Search on an
    // empty query and silently no-op).
    public bool CanSearch => !IsSearching && !string.IsNullOrWhiteSpace(Query) && IsConfigured;

    // W08 H11: master/detail selection. Bound TwoWay from the
    // ListView.SelectedItem. The setter raises every derived
    // projection the detail pane binds against, matching the
    // LibraryViewModel.SelectedTorrent pattern at LibraryViewModel.cs
    // lines 192-219.
    private SearchResultRow? _selectedResult;
    public SearchResultRow? SelectedResult
    {
        get => _selectedResult;
        set
        {
            if (ReferenceEquals(_selectedResult, value)) return;
            _selectedResult = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(SelectedTitle));
            OnPropertyChanged(nameof(SelectedTracker));
            OnPropertyChanged(nameof(SelectedSizeString));
            OnPropertyChanged(nameof(SelectedSeeders));
            OnPropertyChanged(nameof(SelectedPeers));
            OnPropertyChanged(nameof(SelectedIsAdded));
            OnPropertyChanged(nameof(SelectedIsAdding));
            OnPropertyChanged(nameof(SelectedCanAdd));
            OnPropertyChanged(nameof(SelectedHasTracker));
            // W10.20: detail-pane fields wired through the same proxy.
            OnPropertyChanged(nameof(SelectedSummary));
            OnPropertyChanged(nameof(SelectedHasSummary));
            OnPropertyChanged(nameof(SelectedPosterUrl));
            OnPropertyChanged(nameof(SelectedHasPoster));
            OnPropertyChanged(nameof(SelectedDetailsUrl));
            OnPropertyChanged(nameof(SelectedHasDetails));
            OnPropertyChanged(nameof(SelectedYear));
            OnPropertyChanged(nameof(SelectedHasYear));
            OnPropertyChanged(nameof(SelectedCategoryLine));
            OnPropertyChanged(nameof(SelectedAddStatus));
            OnPropertyChanged(nameof(SelectedCanRemove));
            // W10.22 integration: v2.10.1 detail-pane Watch button — the
            // enable predicate depends on ServerIsRunning + SelectedIsAdding
            // so the property change must be raised on every selection flip
            // AND on every Status flip (we forward the latter via the
            // _statusVm subscription above).
            OnPropertyChanged(nameof(SelectedCanWatch));
            // Clearing selection also clears the per-selection Add error.
            LastAddError = null;
            // W10.20: switching selection drops any pending Adding /
            // Failed status. Added is sticky (the row itself carries
            // IsAdded so a re-select will report Added again).
            if (_selectedAddStatus != SearchAddStatus.Adding)
            {
                SetSelectedAddStatus(SearchAddStatus.Idle);
            }
        }
    }

    /// <summary>
    /// W12 streaming merge: a row refreshed in place (see
    /// <see cref="SearchResultRow.Apply"/>) keeps the same instance, so
    /// the SelectedResult setter does not run and the detail-pane
    /// projections must be re-raised by hand.
    /// </summary>
    private void NotifySelectedResultFieldsChanged()
    {
        OnPropertyChanged(nameof(SelectedTitle));
        OnPropertyChanged(nameof(SelectedTracker));
        OnPropertyChanged(nameof(SelectedHasTracker));
        OnPropertyChanged(nameof(SelectedSizeString));
        OnPropertyChanged(nameof(SelectedSeeders));
        OnPropertyChanged(nameof(SelectedPeers));
        OnPropertyChanged(nameof(SelectedSummary));
        OnPropertyChanged(nameof(SelectedHasSummary));
        OnPropertyChanged(nameof(SelectedPosterUrl));
        OnPropertyChanged(nameof(SelectedHasPoster));
        OnPropertyChanged(nameof(SelectedDetailsUrl));
        OnPropertyChanged(nameof(SelectedHasDetails));
        OnPropertyChanged(nameof(SelectedYear));
        OnPropertyChanged(nameof(SelectedHasYear));
        OnPropertyChanged(nameof(SelectedCategoryLine));
    }

    public bool HasSelection => _selectedResult is not null;
    public string SelectedTitle => _selectedResult?.Title ?? string.Empty;
    public string SelectedTracker => _selectedResult?.Tracker ?? string.Empty;
    public bool SelectedHasTracker => _selectedResult?.HasTracker ?? false;
    public string SelectedSizeString => _selectedResult?.SizeString ?? string.Empty;
    public int SelectedSeeders => _selectedResult?.Seeders ?? 0;
    public int SelectedPeers => _selectedResult?.Peers ?? 0;
    public bool SelectedIsAdded => _selectedResult?.IsAdded ?? false;
    public bool SelectedIsAdding => _selectedResult is not null && _addingRowKey == _selectedResult.HashKey;
    public bool SelectedCanAdd => _selectedResult is not null
        && !_selectedResult.IsAdded
        && !SelectedIsAdding;
    // W10.22 integration: detail-pane Watch button (borderedProminent).
    // Windows-only extra; the macOS search detail has no Watch button.
    // Gated on SelectedIsAdding + ServerIsRunning (same guards as the
    // macOS SearchViewModel.add(_:language:serverIsRunning:) flow).
    // Deliberately not gated on the "Added" state: an already-added row
    // can still be watched (the flow re-fetches the torrent by hash and
    // re-launches the player), so the Watch path is available once a
    // row is selected and TorrServer is reachable.
    public bool SelectedCanWatch =>
        _selectedResult is not null && !SelectedIsAdding && ServerIsRunning;
    // W10.20: detail-pane rich fields. Computed projections on the
    // selected row, matching the SelectedTitle / SelectedTracker pattern
    // above, so the XAML binds to plain properties (no nested
    // x:Bind path through a record type).
    public string SelectedSummary => _selectedResult?.Summary ?? string.Empty;
    public bool SelectedHasSummary => _selectedResult?.HasSummary ?? false;
    public string SelectedPosterUrl => _selectedResult?.PosterUrl ?? string.Empty;
    public bool SelectedHasPoster => _selectedResult?.HasPoster ?? false;
    public string SelectedDetailsUrl => _selectedResult?.DetailsUrl ?? string.Empty;
    public bool SelectedHasDetails => _selectedResult?.HasDetails ?? false;
    public string SelectedYear => _selectedResult?.Year ?? string.Empty;
    public bool SelectedHasYear => _selectedResult?.HasYear ?? false;
    public string SelectedCategoryLine => _selectedResult?.CategoryLine ?? string.Empty;

    // ===== W10.22 integration: source-status counters (v2.10.1 parity) =====

    private int _totalSourceCount;
    /// <summary>
    /// Number of providers that were asked to respond to the current
    /// query. Mirrors macOS <c>SearchViewModel.totalSourceCount</c>
    /// (<c>SearchViewModel.swift:22</c>). The W10.22 Windows
    /// implementation is single-source (the ComboBox picker drives one
    /// provider per query); the counter is sized to 1 and flips to 1
    /// as soon as the provider returns. The v2.10.1 multi-source fan-out
    /// is a future iteration; the VM API is already shaped for it.
    /// </summary>
    public int TotalSourceCount
    {
        get => _totalSourceCount;
        private set
        {
            if (_totalSourceCount == value) return;
            _totalSourceCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SourceStatusCaption));
            OnPropertyChanged(nameof(HasSourceStatus));
        }
    }

    private int _completedSourceCount;
    /// <summary>
    /// Number of providers that have already returned for the current
    /// query. Mirrors macOS <c>completedSourceCount</c>
    /// (<c>SearchViewModel.swift:23,112</c>). The XAML binds the
    /// "Responded {X} of {Y}" caption against this counter.
    /// </summary>
    public int CompletedSourceCount
    {
        get => _completedSourceCount;
        private set
        {
            if (_completedSourceCount == value) return;
            _completedSourceCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SourceStatusCaption));
            OnPropertyChanged(nameof(HasSourceStatus));
        }
    }

    private int _sourceErrorsCount;
    /// <summary>
    /// Number of providers that returned an error for the current
    /// query. Drives the "Unavailable" chip next to the source-status
    /// caption — macOS <c>SearchView.swift:368</c> ("Unavailable: ...").
    /// </summary>
    public int SourceErrorsCount
    {
        get => _sourceErrorsCount;
        private set
        {
            if (_sourceErrorsCount == value) return;
            _sourceErrorsCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSourceStatus));
        }
    }

    /// <summary>
    /// Whether the source-status bar is visible. Mirrors macOS
    /// <c>SearchView.swift:94</c> (<c>if model.hasSearched {
    /// sourceStatus }</c>) — visible after the user has issued at least
    /// one query, until the next provider switch clears the counter.
    /// </summary>
    public bool HasSourceStatus => HasSearched && (TotalSourceCount > 0 || IsSearching);

    /// <summary>
    /// Localized caption for the source-status line. Emits the
    /// human-readable "Responded X of Y" string the XAML binds against;
    /// ru / zh-CN localization in W11 will replace the whole string
    /// via the resw key bound to the TextBlock (this VM only formats
    /// the numeric argument shape).
    /// </summary>
    public string SourceStatusCaption
    {
        get
        {
            var total = TotalSourceCount <= 0 ? 1 : TotalSourceCount;
            return Localization.Loc.Format("SearchViewModel.SourceStatus.Responded", "Responded {0} of {1}", CompletedSourceCount, total);
        }
    }

    private int _successfulSourceCount;
    /// <summary>Number of sources that answered without error for the current query.</summary>
    public int SuccessfulSourceCount
    {
        get => _successfulSourceCount;
        private set
        {
            if (_successfulSourceCount == value) return;
            _successfulSourceCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(NoResultsTitle));
            OnPropertyChanged(nameof(NoResultsBody));
        }
    }

    private readonly HashSet<string> _pendingSources = new(StringComparer.Ordinal);
    /// <summary>Source names still in flight for the current query.</summary>
    public IReadOnlyCollection<string> PendingSources => _pendingSources;

    private void ResetSourceStatus()
    {
        TotalSourceCount = 0;
        CompletedSourceCount = 0;
        SourceErrorsCount = 0;
        SuccessfulSourceCount = 0;
        _pendingSources.Clear();
    }

    private void InvalidateSearch() => ClearSearchSnapshot(cancelInFlight: true);

    /// <summary>
    /// W10.22-rf3: drop the current search snapshot (Results,
    /// SelectedResult, HasSearched, source-status counters, status,
    /// last error) without touching <see cref="AddedRowIDs"/> or the
    /// TorrServer client. Called from <see cref="Query"/> when the
    /// user empties the query box and from <see cref="SearchAsync"/>
    /// when the new search starts.
    /// Mirrors macOS <c>invalidateSearch()</c> in
    /// <c>SearchViewModel.swift:110-123</c>.
    /// <paramref name="cancelInFlight"/> also bumps the per-search
    /// generation and cancels <see cref="_searchCts"/> so any late
    /// response from a previous query cannot repopulate Results.
    /// W10.22-rf4: also flips <see cref="IsSearching"/> off so the
    /// EmptyQuery overlay returns and CanSearch re-enables for the
    /// next typed query. The in-flight provider's finally is gated
    /// on the generation guard, so it cannot later flip the flag
    /// back (or off for a newer search).
    /// </summary>
    private void ClearSearchSnapshot(bool cancelInFlight)
    {
        if (cancelInFlight)
        {
            // Bump the generation FIRST so the in-flight task's
            // post-await checks short-circuit even if Cancel() races
            // with the awaited response.
            _searchGeneration++;
            var cts = _searchCts;
            _searchCts = null;
            if (cts is not null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                cts.Dispose();
            }
        }
        // SelectedProvider setter already does exactly this reset
        // (SelectedResult=null, Results.Clear, HasSearched=false,
        // StatusText=Enter a search query., LastErrorMessage=null,
        // ResetSourceStatus). Reuse it so both entry points share
        // one clear path. Guard against re-entrancy from the
        // SelectedProvider property setter by setting the backing
        // field directly — Query's TwoWay binding never sets
        // SelectedProvider.
        SelectedResult = null;
        Results.Clear();
        HasSearched = false;
        StatusText = Localization.Loc.Get("SearchViewModel.EnterQuery", "Enter a search query.");
        LastErrorMessage = null;
        ResetSourceStatus();
        // W10.22-rf4: drop the in-flight loading flag so the EmptyQuery
        // overlay returns and CanSearch re-enables. The setter raises
        // PropertyChanged for CanSearch / ShowsLoading / ShowsEmptyQuery
        // / ShowsNoResults, which is the only state that depends on
        // IsSearching. The late-arriving finally of the cancelled
        // search will NOT touch IsSearching because it is now gated
        // on `generation == _searchGeneration`.
        IsSearching = false;
        _activeSearchQuery = null;
    }

    // ===== W10.22 integration: sort field / direction + SortedResults =====

    private SearchSortField _sortField;
    /// <summary>
    /// Active sort field. Mirrors macOS <c>SearchViewModel.sortField</c>
    /// (<c>SearchViewModel.swift:39-52</c>). Defaults to Seeders.
    /// Switching the field re-sorts the bound
    /// <see cref="SortedResults"/> projection; the underlying
    /// <see cref="Results"/> collection is left untouched so the Add /
    /// selection state stays coherent. Runtime-only — no LocalSettings
    /// persistence in this slice per user direction.
    /// </summary>
    public SearchSortField SortField
    {
        get => _sortField;
        set
        {
            if (_sortField == value) return;
            _sortField = value;
            OnPropertyChanged();
            ResortPreservingSelection();
            OnPropertyChanged(nameof(SortFieldLabel));
        }
    }

    // V-03: active sort field name for the results-header menu label
    // (macOS SearchView.swift:266-268 sortTitle(for:)). English literals
    // follow the existing W10.22 SortField enum; ru-RU stays W11.
    public string SortFieldLabel => _sortField switch
    {
        SearchSortField.Peers => Localization.Loc.Get("SearchPage.DetailPane.Peers.Label.Text", "Peers"),
        SearchSortField.Size => Localization.Loc.Get("SearchPage.DetailPane.Size.Label.Text", "Size"),
        _ => Localization.Loc.Get("SearchPage.DetailPane.Seeders.Label.Text", "Seeders"),
    };

    private bool _sortAscending;
    /// <summary>
    /// Sort direction. Mirrors macOS <c>SearchViewModel.sortAscending</c>
    /// (<c>SearchViewModel.swift:46-52</c>). Default false (descending
    /// — biggest first, matching macOS).
    /// </summary>
    public bool SortAscending
    {
        get => _sortAscending;
        set
        {
            if (_sortAscending == value) return;
            _sortAscending = value;
            OnPropertyChanged();
            ResortPreservingSelection();
        }
    }

    /// <summary>
    /// Re-binds <see cref="SortedResults"/> after a sort change without
    /// dropping the selected row: the fresh array resets the ListView
    /// selection, so the same row instance is put back (macOS
    /// SearchViewModel keeps <c>selectedResultID</c> across re-sorts).
    /// </summary>
    private void ResortPreservingSelection()
    {
        var selectedRow = SelectedResult;
        OnPropertyChanged(nameof(SortedResults));
        if (selectedRow is not null && SelectedResult is null && Results.Contains(selectedRow))
            SelectedResult = selectedRow;
    }

    /// <summary>
    /// Sort projection exposed to the XAML. Mirrors macOS
    /// <c>SearchViewModel.sortedResults</c>
    /// (<c>SearchViewModel.swift:27,147-169</c>): sort by the active
    /// field, with a tie-break on a secondary field then title so the
    /// order is deterministic across re-sorts. Returning a fresh array
    /// each call keeps the binding simple (no
    /// ObservableCollection copying); the ListView re-renders on every
    /// sort change which is acceptable for the W10.22 row count.
    /// </summary>
    public IReadOnlyList<SearchResultRow> SortedResults
    {
        get
        {
            IEnumerable<SearchResultRow> source = Results;
            source = _sortAscending
                ? (_sortField switch
                {
                    SearchSortField.Seeders => source.OrderBy(r => r.Seeders)
                                                      .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
                    SearchSortField.Peers => source.OrderBy(r => r.Peers)
                                                   .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
                    SearchSortField.Size => source.OrderBy(r => r.Size)
                                                  .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
                    _ => source,
                })
                : (_sortField switch
                {
                    SearchSortField.Seeders => source.OrderByDescending(r => r.Seeders)
                                                      .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
                    SearchSortField.Peers => source.OrderByDescending(r => r.Peers)
                                                   .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
                    SearchSortField.Size => source.OrderByDescending(r => r.Size)
                                                  .ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
                    _ => source,
                });
            return source.ToArray();
        }
    }

    // W08 H11: per-row "add in flight" state. Mirrors Swift's
    // SearchViewModel.swift:30 addingResultID: String? — the row whose
    // Add button was clicked, identified by the same canonical row
    // key (magnet-derived via TorrentSearchIdentity.RowKey) used by
    // AddedRowIDs so the IsAdding / IsAdded transitions are coherent.
    private string? _addingRowKey;
    public string? AddingRowKey
    {
        get => _addingRowKey;
        private set
        {
            if (_addingRowKey == value) return;
            _addingRowKey = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAnyAddInFlight));
            OnPropertyChanged(nameof(SelectedIsAdding));
            OnPropertyChanged(nameof(SelectedCanAdd));
            // W10.22 integration: Watch is gated on !SelectedIsAdding
            // (Windows-only extra; see SelectedCanWatch).
            OnPropertyChanged(nameof(SelectedCanWatch));
        }
    }
    public bool IsAnyAddInFlight => _addingRowKey is not null;

    // H11 review-fix #1: search-error surface. Distinct from
    // StatusText so a failed search can drive a Severity=Error
    // InfoBar in the left column instead of masquerading as the
    // "Enter a search query" or "No results found" overlays. Cleared
    // optimistically at the top of SearchAsync (so the bar hides as
    // soon as the next attempt starts) and in the SelectedProvider
    // setter. Set in SearchAsync's catch (Exception) path; cancelled
    // searches (OperationCanceledException) leave it untouched so a
    // navigation-away does not surface a stale red bar.
    private string? _lastErrorMessage;
    public string? LastErrorMessage
    {
        get => _lastErrorMessage;
        private set
        {
            if (_lastErrorMessage == value) return;
            _lastErrorMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsInErrorState));
            // H11 review-fix #3: Search error must hide EmptyQuery /
            // NoResults overlays so the InfoBar is the sole error
            // surface. Both shows depend on IsInErrorState via the
            // !IsInErrorState predicate guard.
            OnPropertyChanged(nameof(ShowsEmptyQuery));
            OnPropertyChanged(nameof(ShowsNoResults));
        }
    }
    public bool IsInErrorState => !string.IsNullOrEmpty(_lastErrorMessage);

    // W10.20: per-selection Add status. Mirrors Swift's
    // SearchViewModel.searchAddStatus (idle / downloading / downloaded /
    // failed) but kept scoped to the current selection rather than the
    // global search flow because the detail pane is the only place
    // that needs the failed-state error message.
    public enum SearchAddStatus { Idle, Adding, Added, Failed }
    private SearchAddStatus _selectedAddStatus = SearchAddStatus.Idle;
    public SearchAddStatus SelectedAddStatus => _selectedResult is null
        ? SearchAddStatus.Idle
        : _selectedAddStatus;

    private string? _lastAddError;
    public string? LastAddError
    {
        get => _lastAddError;
        private set
        {
            if (_lastAddError == value) return;
            _lastAddError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedAddStatus));
            OnPropertyChanged(nameof(SelectedCanAdd));
        }
    }

    private void SetSelectedAddStatus(SearchAddStatus status, string? error = null)
    {
        if (_selectedAddStatus == status && _lastAddError == error) return;
        _selectedAddStatus = status;
        LastAddError = status == SearchAddStatus.Failed ? error : null;
        OnPropertyChanged(nameof(SelectedAddStatus));
        OnPropertyChanged(nameof(SelectedCanAdd));
    }

    /// <summary>
    /// W10.22 integration: clear the per-selection Add error so the
    /// Add-failed InfoBar can re-surface on the next failed add. Called
    /// from the page's OnAddFailedBarClosed handler when the user
    /// dismisses the bar. Setting LastAddError to null also drops the
    /// per-selection Failed status back to Idle, so the Add button
    /// resumes its "Add to Library" label.
    /// </summary>
    public void ClearLastAddError()
    {
        if (_lastAddError is null && _selectedAddStatus != SearchAddStatus.Failed) return;
        _lastAddError = null;
        if (_selectedAddStatus == SearchAddStatus.Failed)
        {
            _selectedAddStatus = SearchAddStatus.Idle;
            OnPropertyChanged(nameof(SelectedAddStatus));
            OnPropertyChanged(nameof(SelectedCanAdd));
        }
        OnPropertyChanged(nameof(LastAddError));
    }

    // H11 review-fix #1: server-reachability flag for the detail
    // pane's InfoBar. Derives from the injected
    // TorrServerStatusViewModel.Status singleton (AppServices.cs:139)
    // so the InfoBar actually appears when TorrServer is unreachable.
    // The `!= Unreachable` mapping suppresses flicker during the
    // initial Checking state (matches Swift: the offline warning
    // only surfaces when the probe has confirmed the server is down).
    public bool ServerIsRunning => _statusVm.Status != TorrServerHealthState.Unreachable;

    // W12 search-sources slice: overlay shows when the active mode has no
    // usable source (macOS SearchViewModel.isConfigured, SearchView.swift:371).
    public bool ShowsSetup => !IsConfigured;

    // W08 H11: mutually-exclusive overlay flags used by the left
    // column to drive EmptyQuery / Loading / NoResults / Setup.
    // Priority: Setup > Loading > NoResults > EmptyQuery > nothing.
    // The visible overlay wins; ListView sits behind them and remains
    // interactive in the empty state.
    public bool ShowsEmptyQuery => !IsInErrorState && !IsSearching && !HasSearched && !ShowsSetup;
    public bool ShowsLoading => IsSearching && !ShowsSetup;
    public bool ShowsNoResults => !IsInErrorState && !IsSearching && HasSearched && Results.Count == 0 && !ShowsSetup;

    public string SetupBody => _mode == TorrentSearchMode.Jackett
        ? Localization.Loc.Get("SearchPage.Setup.JackettBody.Text",
            "Enter the address and API key from Jackett. Search will then work directly inside TorrServer.")
        : Localization.Loc.Get("SearchPage.Setup.Body.Text",
            "Enable at least one provider or connect Jackett.");

    // macOS SearchView.swift:352-360 distinguishes "Sources Unavailable"
    // (all sources failed) from "No releases found" (at least one answered).
    public string NoResultsTitle => HasSearched && SuccessfulSourceCount == 0
        ? Localization.Loc.Get("SearchPage.NoResults.SourcesUnavailable.Title.Text", "Sources Unavailable")
        : Localization.Loc.Get("SearchPage.NoResults.Title.Text", "No releases found");

    public string NoResultsBody => HasSearched && SuccessfulSourceCount == 0
        ? Localization.Loc.Get("SearchPage.NoResults.UnavailableBody.Text",
            "Try another query or different sources. Unavailable sources are listed above.")
        : Localization.Loc.Get("SearchPage.NoResults.Body.Text",
            "Try another query or different sources.");

    public async Task SearchAsync(CancellationToken ct = default)
    {
        var query = Query.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            StatusText = Localization.Loc.Get("SearchViewModel.EnterQuery", "Enter a search query.");
            return;
        }
        if (!IsConfigured)
        {
            // macOS SearchViewModel.swift:204 - opening the sources sheet
            // instead of searching with no usable source.
            SourcesConfigurationRequested?.Invoke();
            return;
        }
        // N-3: only skip exact re-entry of the in-flight query; a changed
        // query cancels and replaces it (matches macOS SearchViewModel.swift:205).
        if (IsSearching && string.Equals(_activeSearchQuery, query, StringComparison.Ordinal)) return;
        _activeSearchQuery = query;
        // W10.22-rf3: bump the per-search generation and swap in a fresh
        // CTS so a previous SearchAsync (or a query the user just
        // cleared) cannot land late and repopulate Results. Mirrors
        // macOS SearchViewModel.swift:207-208 `searchTask?.cancel();
        // searchRevision += 1`. Cancelling the prior CTS also nudges
        // any in-flight HTTP read to abort, which is the Swift
        // contract ("cancel the in-flight task first, then start a
        // new one").
        var generation = ++_searchGeneration;
        var priorCts = _searchCts;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        _searchCts = linked;
        if (priorCts is not null)
        {
            try { priorCts.Cancel(); } catch (ObjectDisposedException) { }
            priorCts.Dispose();
        }
        IsSearching = true;
        SelectedResult = null;
        Results.Clear();
        StatusText = Localization.Loc.Get("SearchViewModel.Searching", "Searching...");
        // H11 review-fix #1: optimistic clear - hide any stale red
        // InfoBar as soon as the new attempt starts.
        LastErrorMessage = null;
        // W12 search-sources slice: fan out across every enabled
        // TorrentSearch provider plus Jackett when the mode uses it,
        // mirroring macOS SearchViewModel.swift:201-271.
        var providers = SearchSourceDisplay.UsesTorrentSearch(_mode)
            ? _providers.Where(_enabledProviders.Contains).ToArray()
            : Array.Empty<TorrentSearchProvider>();
        var jackettConfiguration = SearchSourceDisplay.UsesJackett(_mode) ? _savedJackettConfiguration : null;
        ResetSourceStatus();
        HasSearched = true;
        foreach (var provider in providers) _pendingSources.Add(SearchSourceDisplay.ProviderTitle(provider));
        if (jackettConfiguration is not null) _pendingSources.Add(JackettSourceName);
        TotalSourceCount = _pendingSources.Count;
        if (SearchSourceDisplay.UsesJackett(_mode) && jackettConfiguration is null)
        {
            // macOS SearchViewModel.swift:221-223 records a Jackett error
            // when Combined mode has no saved server yet.
            SourceErrorsCount = 1;
        }
        try
        {
            var tasks = new List<Task<TorrentSearchSourceOutcome>>();
            // B-NEW-02: remember which provider (or Jackett, null) each task came from.
            var taskProviders = new Dictionary<Task<TorrentSearchSourceOutcome>, TorrentSearchProvider?>();
            foreach (var provider in providers)
            {
                var captured = provider;
                var task = RunProviderAsync(captured);
                tasks.Add(task);
                taskProviders[task] = captured;
            }
            if (jackettConfiguration is not null)
            {
                Task<TorrentSearchSourceOutcome> jackettTask;
                if (_jackettClient is not null)
                {
                    var configuration = jackettConfiguration;
                    jackettTask = RunJackettAsync(configuration);
                }
                else
                {
                    jackettTask = Task.FromResult(new TorrentSearchSourceOutcome(
                        JackettSourceName, Array.Empty<TorrentSearchResult>(), "Jackett client unavailable."));
                }
                tasks.Add(jackettTask);
                taskProviders[jackettTask] = null;
            }

            async Task<TorrentSearchSourceOutcome> RunProviderAsync(TorrentSearchProvider provider)
            {
                var name = SearchSourceDisplay.ProviderTitle(provider);
                try
                {
                    var results = await _searchClient.SearchAsync(query, provider, linked.Token).ConfigureAwait(true);
                    return new TorrentSearchSourceOutcome(name, results, null);
                }
                catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return new TorrentSearchSourceOutcome(name, Array.Empty<TorrentSearchResult>(), ex.Message);
                }
            }

            async Task<TorrentSearchSourceOutcome> RunJackettAsync(JackettConfiguration configuration)
            {
                try
                {
                    var results = await _jackettClient!.SearchAsync(configuration, query, linked.Token).ConfigureAwait(true);
                    return new TorrentSearchSourceOutcome(JackettSourceName, results, null);
                }
                catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var diagnostic = TorrentAddDiagnostics.GetTorrentAddDiagnostic(ex, TorrentAddStage.Request);
                    return new TorrentSearchSourceOutcome(JackettSourceName, Array.Empty<TorrentSearchResult>(), diagnostic.Message);
                }
            }

            // W12 streaming merge (macOS SearchViewModel.swift:236-271):
            // process each source as soon as it answers, re-merge the
            // accumulated results and update the list in place so fast
            // sources show up while slow ones are still in flight.
            var remaining = new List<Task<TorrentSearchSourceOutcome>>(tasks);
            var combined = new List<TorrentSearchResult>();
            var rowsByKey = new Dictionary<string, SearchResultRow>(StringComparer.Ordinal);
            var successful = 0;
            var errors = SourceErrorsCount;
            while (remaining.Count > 0)
            {
                var finished = await Task.WhenAny(remaining).ConfigureAwait(true);
                // W10.22-rf3: generation guard. If a newer SearchAsync has
                // taken over (or Query/mode/sources changed, which bumped the
                // generation in ClearSearchSnapshot), drop this response
                // without touching Results/HasSearched/source-status.
                if (generation != _searchGeneration) return;
                remaining.Remove(finished);
                var outcome = await finished.ConfigureAwait(true);
                if (generation != _searchGeneration) return;
                taskProviders.TryGetValue(finished, out var outcomeProvider);
                _pendingSources.Remove(outcome.Name);
                if (outcome.Error is not null)
                {
                    errors++;
                }
                else
                {
                    successful++;
                    if (outcome.Results is not null) combined.AddRange(outcome.Results);
                }
                SourceErrorsCount = errors;
                CompletedSourceCount = TotalSourceCount - _pendingSources.Count;

                if (outcome.Error is null && outcome.Results is { Count: > 0 })
                {
                    var selectedRow = SelectedResult;
                    var updatedExisting = false;
                    var merged = TorrentSearchIdentity.Merge(combined);
                    foreach (var result in merged)
                    {
                        // Merge keeps the first occurrence's Id as the group
                        // key (btih:<hash>, else download URL, else Id).
                        var key = string.IsNullOrEmpty(result.Id)
                            ? TorrentSearchIdentity.RowKey(result.InfoHash, result.MagnetUrl?.ToString())
                            : result.Id;
                        if (rowsByKey.TryGetValue(key, out var existing))
                        {
                            // Refresh in place: same row instance keeps
                            // selection and IsAdded/IsAdding state.
                            existing.Apply(result);
                            updatedExisting = true;
                        }
                        else
                        {
                            var row = SearchResultRow.From(result, outcomeProvider, outcome.Name);
                            if (AddedRowIDs.Contains(row.HashKey)) row.IsAdded = true;
                            rowsByKey[key] = row;
                            Results.Add(row);
                        }
                    }
                    if (updatedExisting)
                    {
                        OnPropertyChanged(nameof(SortedResults));
                    }
                    // The ItemsSource reset above may clear the ListView
                    // selection; restore it on the same row.
                    if (selectedRow is not null && SelectedResult is null && Results.Contains(selectedRow))
                        SelectedResult = selectedRow;
                    // Visual polish (search selection): macOS
                    // SearchViewModel.swift:265 auto-selects the first sorted
                    // row when nothing is selected yet; do the same so the
                    // results list anchors its selection like Library/Offline.
                    if (SelectedResult is null && Results.Count > 0)
                        SelectedResult = SortedResults.FirstOrDefault();
                    if (SelectedResult is not null) NotifySelectedResultFieldsChanged();
                }
                StatusText = Results.Count == 0
                    ? Localization.Loc.Get("SearchViewModel.Searching", "Searching...")
                    : Localization.Loc.Format("SearchViewModel.FoundResults", "Found {0} results.", Results.Count);
            }
            // Re-check so a generation bump that landed mid-loop still wins.
            if (generation != _searchGeneration) return;
            SuccessfulSourceCount = successful;
            StatusText = Results.Count == 0
                ? Localization.Loc.Get("SearchViewModel.NoResults", "No results.")
                : Localization.Loc.Format("SearchViewModel.FoundResults", "Found {0} results.", Results.Count);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is normal: navigation away, VM shutdown, or
            // a newer search / cleared query bumped _searchGeneration.
            // Leave StatusText and LastErrorMessage alone - the user
            // did not initiate this state.
            throw;
        }
        catch (Exception ex)
        {
            // H11 review-fix #1: surface the failure as a distinct
            // Severity=Error InfoBar (driven by IsInErrorState) rather
            // than masquerading as "No results." or as the
            // EmptyQuery overlay.
            if (generation != _searchGeneration) return;
            LastErrorMessage = Localization.Loc.Format("SearchViewModel.SearchFailed", "Search failed: {0}", ex.Message);
            StatusText = LastErrorMessage;
            CompletedSourceCount = TotalSourceCount;
            SourceErrorsCount = Math.Max(SourceErrorsCount, 1);
        }
        finally
        {
            // W10.22-rf4: gate IsSearching on the generation so a stale
            // finally cannot flip the loading flag for a newer search.
            if (generation == _searchGeneration)
            {
                IsSearching = false;
                _pendingSources.Clear();
                _activeSearchQuery = null;
            }
            if (ReferenceEquals(_searchCts, linked))
            {
                _searchCts = null;
            }
            linked.Dispose();
        }
    }

    /// <summary>
    /// Add a single search result row to TorrServer. Magnet rows go straight
    /// to <see cref="ITorrServerClient.AddMagnetAsync"/>; HTTP-only rows are
    /// resolved through <see cref="IJackettClient.DownloadAsync"/> (magnet
    /// body -> AddMagnetAsync, .torrent payload -> UploadTorrentAsync).
    /// Mirrors macOS SearchViewModel.swift:282-338: a row with neither link
    /// fails explicitly instead of returning silently. Poster and category
    /// are forwarded on both add paths (SP-12). On success the row is marked
    /// added, the server hash is captured, and <see cref="OnTorrentAdded"/>
    /// fires; the event does NOT fire on the error path.
    /// </summary>
    public async Task AddResultAsync(SearchResultRow row, CancellationToken ct = default)
    {
        if (row is null) return;
        // H11 review-fix #1: single-flight guard (global, matching Swift
        // `guard addingResultID == nil else { return }`).
        if (_addingRowKey is not null) return;
        var rowKey = row.HashKey;
        AddingRowKey = rowKey;
        SetSelectedAddStatus(SearchAddStatus.Adding);
        foreach (var candidate in Results)
        {
            if (string.Equals(candidate.HashKey, rowKey, StringComparison.OrdinalIgnoreCase))
            {
                candidate.IsAdding = true;
                break;
            }
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
            var title = row.Title;
            var poster = row.PosterUrl;
            var category = row.TorrServerCategory;
            NativeTorrent torrent;
            if (!string.IsNullOrWhiteSpace(row.MagnetUrl))
            {
                torrent = await _torrClient.AddMagnetAsync(row.MagnetUrl, title: title, poster: poster, category: category, cancellationToken: linked.Token).ConfigureAwait(true);
            }
            else
            {
                var source = row.Source;
                if (source?.BestDownloadUrl is null)
                    throw TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                        TorrentAddError.InvalidMetadata, TorrentAddStage.Prepare, "missing-download-link",
                        "The search source did not provide a torrent or magnet link."));
                var jackettConfiguration = _savedJackettConfiguration;
                if (_jackettClient is null || jackettConfiguration is null)
                    throw TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                        TorrentAddError.InvalidConfiguration, TorrentAddStage.Prepare, "jackett-unavailable",
                        "Search downloads are not available."));
                var payload = await _jackettClient.DownloadAsync(jackettConfiguration, source, linked.Token).ConfigureAwait(true);
                if (payload.IsMagnet)
                {
                    torrent = await _torrClient.AddMagnetAsync(payload.Magnet!, title: title, poster: poster, category: category, cancellationToken: linked.Token).ConfigureAwait(true);
                }
                else
                {
                    var data = payload.Torrent ?? throw TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                        TorrentAddError.MalformedBencode, TorrentAddStage.Validate, "empty-torrent",
                        "The search source returned an empty torrent file."));
                    // Torrent Resolver-Validation layer validates again before the
                    // TorrServer Engine sees the payload; the validator never throws.
                    var validation = TorrentFileValidator.Validate(data);
                    if (!validation.IsValid)
                        throw TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                            validation.Error!.Value, TorrentAddStage.Validate, validation.Code, validation.Message));
                    using var stream = new MemoryStream(data);
                    var uploaded = await _torrClient.UploadTorrentAsync(stream, payload.FileName ?? "download.torrent", title: title, poster: poster, category: category, cancellationToken: linked.Token).ConfigureAwait(true);
                    torrent = uploaded.FirstOrDefault() ?? throw TorrentAddDiagnostics.InvalidData(new TorrentDiagnostic(
                        TorrentAddError.InvalidMetadata, TorrentAddStage.Upload, "empty-upload-response",
                        "TorrServer did not return the added torrent."));
                }
            }
            // Canonical identity for re-search membership: TorrServer can echo
            // its stored BTIH in either hex or Base32, so normalize it.
            var canonicalKey = TorrentSearchIdentity.NormalizeHash(torrent.Hash) ?? rowKey;
            AddedRowIDs.Add(canonicalKey);
            AddedRowIDs.Add(rowKey);
            MarkRowAdded(rowKey);
            StatusText = Localization.Loc.Format("SearchViewModel.Added", "Added: {0}", title);
            // Library refresh needs the SERVER's hash form (the encoding TorrServer
            // stored in its DB) so the case-insensitive lookup hits. Matches Swift's
            // split (SearchViewModel.swift:328-330): addedResultIDs uses canonical,
            // onTorrentAdded passes the server's hash.
            OnTorrentAdded?.Invoke(torrent.Hash);
            AttachServerHashToRow(rowKey, torrent.Hash);
            SetSelectedAddStatus(SearchAddStatus.Added);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is never a server error; let the caller decide.
            throw;
        }
        catch (Exception ex)
        {
            var diagnostic = TorrentAddDiagnostics.GetTorrentAddDiagnostic(ex, TorrentAddStage.Add);
            _logger?.Warning("Search", diagnostic.DescribeForLog());
            var summary = LocalizeAddError(diagnostic);
            var detail = TorrentAddDiagnostics.RedactSecrets(diagnostic.Message, 200);
            var display = detail.Length > 0
                && !string.Equals(detail, summary, StringComparison.OrdinalIgnoreCase)
                && !summary.Contains(detail, StringComparison.OrdinalIgnoreCase)
                ? $"{summary} ({detail})"
                : summary;
            var message = Localization.Loc.Format("SearchViewModel.AddFailed", "Add failed: {0}", display);
            StatusText = message;
            // SP-13: surface the message in the detail-pane InfoBar (LastAddError).
            // SP-14: Failed does not disable SelectedCanAdd, so Retry stays enabled.
            SetSelectedAddStatus(SearchAddStatus.Failed, message);
        }
        finally
        {
            AddingRowKey = null;
            foreach (var candidate in Results) candidate.IsAdding = false;
            if (_selectedAddStatus == SearchAddStatus.Adding)
            {
                SetSelectedAddStatus(SearchAddStatus.Idle);
            }
        }
    }

    private static string LocalizeAddError(TorrentDiagnostic diagnostic)
    {
        var (key, fallback) = diagnostic.Error switch
        {
            TorrentAddError.InvalidConfiguration => ("SearchViewModel.AddError.InvalidConfiguration", "Check the server address and API key in settings."),
            TorrentAddError.InvalidEndpoint => ("SearchViewModel.AddError.InvalidEndpoint", "The server endpoint was not found. Check the server address."),
            TorrentAddError.OriginPolicy => ("SearchViewModel.AddError.OriginPolicy", "The download link points to a different server and was blocked."),
            TorrentAddError.Dns => ("SearchViewModel.AddError.Dns", "The server address could not be resolved."),
            TorrentAddError.Connect => ("SearchViewModel.AddError.Connect", "Could not connect to the server."),
            TorrentAddError.Timeout => ("SearchViewModel.AddError.Timeout", "The server did not respond in time."),
            TorrentAddError.Http => ("SearchViewModel.AddError.Http", "The server returned an error response."),
            TorrentAddError.Authentication => ("SearchViewModel.AddError.Authentication", "Authentication failed. Check the server credentials."),
            TorrentAddError.MalformedBencode => ("SearchViewModel.AddError.MalformedBencode", "The server returned an invalid torrent file."),
            TorrentAddError.Unsupported => ("SearchViewModel.AddError.Unsupported", "This torrent format is not supported."),
            TorrentAddError.InvalidMetadata => ("SearchViewModel.AddError.InvalidMetadata", "The torrent metadata is invalid."),
            TorrentAddError.ResourceLimit => ("SearchViewModel.AddError.ResourceLimit", "The torrent file exceeds the size or complexity limit."),
            TorrentAddError.Cancelled => ("SearchViewModel.AddError.Cancelled", "The operation was cancelled."),
            _ => ("SearchViewModel.AddError.Unexpected", "Could not add the torrent."),
        };
        return Localization.Loc.Get(key, fallback);
    }

    /// <summary>
    /// Find the row in <see cref="Results"/> whose <see cref="SearchResultRow.HashKey"/>
    /// matches <paramref name="rowKey"/> and set its <c>IsAdded = true</c>. Add and
    /// Mark both use the row's HashKey, so they can never disagree on what counts
    /// as "the same row" (including HTTP-only rows without a magnet).
    ///
    /// H11 review-fix #1: when the mutated row IS the currently
    /// selected row, the detail-pane projections
    /// <see cref="SelectedIsAdded"/> / <see cref="SelectedCanAdd"/>
    /// must be re-raised. The <see cref="SelectedResult"/> setter
    /// short-circuits on ReferenceEquals, so mutating the inner row's
    /// <c>IsAdded</c> does not propagate to the VM by itself; the
    /// per-row DataTemplate picks up the row's INPC, but the detail
    /// pane reads the projections.
    /// </summary>
    private void MarkRowAdded(string rowKey)
    {
        SearchResultRow? mutatedRow = null;
        foreach (var row in Results)
        {
            if (string.Equals(row.HashKey, rowKey, StringComparison.OrdinalIgnoreCase))
            {
                row.IsAdded = true;
                mutatedRow = row;
                break;
            }
        }
        if (mutatedRow is not null && ReferenceEquals(mutatedRow, _selectedResult))
        {
            OnPropertyChanged(nameof(SelectedIsAdded));
            OnPropertyChanged(nameof(SelectedCanAdd));
            // W10.20: detail-pane status must follow the row's IsAdded
            // flip — otherwise the Add button would stay on "Add" while
            // the row already shows the checkmark.
            SetSelectedAddStatus(SearchAddStatus.Added);
            // W10.22 integration: Watch button enable predicate does not
            // depend on IsAdded, but we still raise so the XAML flips
            // cleanly when selection toggles.
            OnPropertyChanged(nameof(SelectedCanWatch));
        }
    }

    // W10.20-rf1: capture TorrServer's echoed hash on the row so the
    // detail-pane "Remove from Library" button can call
    // ITorrServerClient.RemoveTorrentAsync(hash) without re-extracting
    // the BTIH from the magnet. Called from the AddResultAsync success path
    // AFTER TorrServer echoed the canonical hash back; the
    // row is looked up via the canonical rowKey (magnet-derived) the
    // same way MarkRowAdded does, so the lookups stay consistent.
    private void AttachServerHashToRow(string rowKey, string serverHash)
    {
        if (string.IsNullOrEmpty(serverHash)) return;
        foreach (var row in Results)
        {
            if (string.Equals(row.HashKey, rowKey, StringComparison.OrdinalIgnoreCase))
            {
                // SearchResultRow.InfoHash is a get-only property (the
                // row is treated as immutable per torrent); for the
                // remove path we expose the server hash through a small
                // mutable cache so the detail-pane Remove button can
                // resolve it. The cache is keyed by the canonical
                // rowKey so a re-search with the same magnet still hits.
                _rowServerHashes[rowKey] = serverHash;
                OnPropertyChanged(nameof(SelectedCanRemove));
                break;
            }
        }
    }

    private readonly System.Collections.Generic.Dictionary<string, string> _rowServerHashes
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when the selected result is currently in TorrServer AND
    /// we have captured the server-echoed hash so the detail-pane
    /// Remove button can route to ITorrServerClient.RemoveTorrentAsync.
    /// Gated on InfoHash presence because a torrent can be in
    /// <see cref="AddedRowIDs"/> for a session (added in a previous
    /// app run) without this in-memory cache having seen the hash.
    /// </summary>
    public bool SelectedCanRemove
    {
        get
        {
            if (_selectedResult is null || !_selectedResult.IsAdded) return false;
            var key = _selectedResult.HashKey;
            return _rowServerHashes.TryGetValue(key, out var hash) && !string.IsNullOrEmpty(hash);
        }
    }

    /// <summary>
    /// Remove the selected torrent from TorrServer. Uses the
    /// server-echoed hash captured by
    /// <see cref="AttachServerHashToRow"/>; on success the row's
    /// <see cref="SearchResultRow.IsAdded"/> flips back to false and
    /// the row is removed from <see cref="AddedRowIDs"/> so a future
    /// add attempt is allowed again. The Library VM observes the
    /// TorrServer change via the same shared ITorrServerClient; this
    /// method only mutates the Search side and signals the result via
    /// <see cref="OnTorrentRemoved"/>.
    /// </summary>
    public async Task<bool> RemoveSelectedFromLibraryAsync(CancellationToken ct = default)
    {
        if (_selectedResult is null || !_selectedResult.IsAdded) return false;
        var key = _selectedResult.HashKey;
        if (!_rowServerHashes.TryGetValue(key, out var serverHash) || string.IsNullOrEmpty(serverHash))
        {
            StatusText = Localization.Loc.Get("SearchViewModel.CannotRemove", "Cannot remove: server hash not captured for this row.");
            return false;
        }
        try
        {
            await _torrClient.RemoveTorrentAsync(serverHash, ct).ConfigureAwait(true);
            AddedRowIDs.Remove(key);
            AddedRowIDs.Remove(TorrentSearchIdentity.NormalizeHash(serverHash) ?? key);
            _rowServerHashes.Remove(key);
            // Flip IsAdded on every matching row (defensive: there
            // should be only one, but re-searches can produce dupes).
            foreach (var row in Results)
            {
                if (string.Equals(row.HashKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    row.IsAdded = false;
                }
            }
            // Clear the per-selection error so a future add can re-trigger.
            SetSelectedAddStatus(SearchAddStatus.Idle);
            OnPropertyChanged(nameof(SelectedIsAdded));
            OnPropertyChanged(nameof(SelectedCanAdd));
            OnPropertyChanged(nameof(SelectedCanRemove));
            // W10.22 integration: Watch button enable predicate does not
            // depend on IsAdded, but the row flip also clears the
            // server-hash cache so SelectedCanWatch must re-evaluate.
            OnPropertyChanged(nameof(SelectedCanWatch));
            StatusText = Localization.Loc.Format("SearchViewModel.Removed", "Removed: {0}", _selectedResult.Title);
            OnTorrentRemoved?.Invoke(serverHash);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            StatusText = Localization.Loc.Format("SearchViewModel.RemoveFailed", "Remove failed: {0}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Fires AFTER a successful TorrServer remove. Argument is the
    /// server's hash form. Distinct from <see cref="OnTorrentAdded"/>
    /// so LibraryPage can refresh its list without subscribing to
    /// both edges through one handler.
    /// </summary>
    public event Action<string>? OnTorrentRemoved;

    /// <summary>
    /// W10.22 integration: Watch flow. Windows-only extra; the macOS
    /// v2.10.1 SearchViewModel has no watch mode. If the torrent is
    /// already in TorrServer, fetch it and play the first playable file;
    /// otherwise add-then-play. The single button click handles both
    /// cases so the user does not have to add separately from
    /// watching.
    ///
    /// Implementation mirrors the playback steps from
    /// <c>LibraryViewModel.PlayFileAsync(NativeTorrent, TorrentFile, ct)</c>:
    /// resolve a playable file + stream URI via
    /// <see cref="ITorrServerClient.GetStreamUri"/>, then hand the URI
    /// to <see cref="IVideoPlayerLauncher"/> (same shell-adapter the
    /// Library uses). SearchViewModel does not cache the preload
    /// outcome — the player starts streaming regardless, so a preload
    /// failure is acceptable here.
    ///
    /// When the row's <see cref="SearchResultRow.InfoHash"/> is empty
    /// (the tracker did not surface a BTIH), the call falls back to
    /// Add then GetTorrentAsync.
    /// </summary>
    public async Task WatchSelectedAsync(CancellationToken ct = default)
    {
        var row = _selectedResult;
        if (row is null) return;
        if (!ServerIsRunning)
        {
            StatusText = Localization.Loc.Get("SearchViewModel.CannotWatch.NoServer", "Cannot watch: TorrServer is not running.");
            return;
        }
        if (_addingRowKey is not null)
        {
            // Another add is in flight — let it finish first (same
            // single-in-flight add guard as the macOS add flow).
            return;
        }
        if (_playerLauncher is null)
        {
            // Test path: launcher is optional so the W08 H11 unit tests
            // can still drive the VM. Surface the failure rather than
            // throw — the page code-behind calls this through
            // RunSafelyAsync which already traps.
            StatusText = Localization.Loc.Get("SearchViewModel.CannotWatch.NoLauncher", "Watch is not available in this build (no player launcher).");
            return;
        }
        var magnet = row.MagnetUrl;
        if (string.IsNullOrWhiteSpace(magnet))
        {
            StatusText = Localization.Loc.Get("SearchViewModel.CannotWatch.NoMagnet", "Cannot watch: this result has no magnet link.");
            return;
        }
        var title = row.Title;
        var poster = row.PosterUrl;
        var category = row.TorrServerCategory;
        StatusText = Localization.Loc.Format("SearchViewModel.Watching", "Watching: {0}", title);
        try
        {
            // Branch 1: row already carries an InfoHash, ask TorrServer
            // first.
            NativeTorrent torrent;
            if (!string.IsNullOrWhiteSpace(row.InfoHash))
            {
                try
                {
                    torrent = await _torrClient.GetTorrentAsync(row.InfoHash, ct).ConfigureAwait(true);
                    OnTorrentAdded?.Invoke(torrent.Hash);
                }
                catch (Exception)
                {
                    // Fall through to the Add path: the row may carry
                    // a stale hash from a previous session that no
                    // longer exists on this TorrServer instance.
                    torrent = await _torrClient.AddMagnetAsync(magnet, title: title, poster: poster, category: category, cancellationToken: ct).ConfigureAwait(true);
                    MarkRowAdded(row.HashKey);
                    OnTorrentAdded?.Invoke(torrent.Hash);
                }
            }
            else
            {
                // Branch 2: add fresh, then fetch the canonical record.
                torrent = await _torrClient.AddMagnetAsync(magnet, title: title, poster: poster, category: category, cancellationToken: ct).ConfigureAwait(true);
                MarkRowAdded(row.HashKey);
                OnTorrentAdded?.Invoke(torrent.Hash);
            }
            // Find a playable file and hand the stream URI to the
            // shell.
            var file = torrent.PlayableFiles.FirstOrDefault();
            if (file is null)
            {
                StatusText = Localization.Loc.Get("SearchViewModel.WatchFailed.NoPlayableFile", "Watch failed: no playable file in this torrent.");
                return;
            }
            var uri = _torrClient.GetStreamUri(torrent, file);
            if (uri is null)
            {
                StatusText = Localization.Loc.Get("SearchViewModel.WatchFailed.NoStreamUri", "Watch failed: could not resolve the stream URI.");
                return;
            }
            var outcome = await _playerLauncher.LaunchAsync(uri, ct).ConfigureAwait(true);
            StatusText = outcome == PlaybackOutcome.Launched
                ? Localization.Loc.Format("SearchViewModel.Watching", "Watching: {0}", title)
                : Localization.Loc.Format("SearchViewModel.WatchFailed.Outcome", "Watch failed: {0}", outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            StatusText = Localization.Loc.Format("SearchViewModel.WatchFailed.Error", "Watch failed: {0}", ex.Message);
        }
    }

    /// <summary>
    /// Reports an error to the user via <see cref="StatusText"/>. Called
    /// by the page's async-void event handlers so that an exception
    /// escaping the VM's internal try/catch does not crash the WinUI
    /// dispatcher.
    /// </summary>
    public void ReportError(string message) => StatusText = message;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
        _shutdownCts.Dispose();
        // W10.22-rf3: cancel + dispose the per-search CTS so a still-
        // in-flight SearchAsync releases its HTTP read on process exit.
        var searchCts = _searchCts;
        _searchCts = null;
        if (searchCts is not null)
        {
            try { searchCts.Cancel(); } catch (ObjectDisposedException) { }
            searchCts.Dispose();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
