using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Models;

/// <summary>
/// One TorrentSearch provider row in the Search Sources flyout: title,
/// subtitle and the enable/disable switch. The switch writes straight
/// through to <c>SearchViewModel.SetProviderEnabled</c>, mirroring macOS
/// <c>SearchSourcesSettingsView.swift:52-62</c>.
/// </summary>
public sealed class ProviderToggleRow : INotifyPropertyChanged
{
    private readonly Action<TorrentSearchProvider, bool> _onChanged;
    private bool _isEnabled;

    public ProviderToggleRow(TorrentSearchProvider provider, bool isEnabled, Action<TorrentSearchProvider, bool> onChanged)
    {
        Provider = provider;
        _isEnabled = isEnabled;
        _onChanged = onChanged;
    }

    public TorrentSearchProvider Provider { get; }
    public string Title => SearchSourceDisplay.ProviderTitle(Provider);
    public string Detail => SearchSourceDisplay.ProviderDetail(Provider);

    /// <summary>Re-raises the localized text after a live language switch.</summary>
    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Detail));
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            OnPropertyChanged();
            _onChanged(Provider, value);
        }
    }

    /// <summary>Reflects a value loaded from settings without re-persisting it.</summary>
    public void SetEnabledSilently(bool value)
    {
        if (_isEnabled == value) return;
        _isEnabled = value;
        OnPropertyChanged(nameof(IsEnabled));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
