using System;
using System.ComponentModel;
using TorrServe.Core.Models;

namespace TorrServe.Windows.ViewModels;

/// <summary>
/// W09.9: one entry of the "Metadata source" picker. macOS renders the same
/// five cases through a SwiftUI <c>Picker</c> over
/// <c>MetadataSourceMode.allCases</c> (SettingsView.swift:605-609); the port
/// binds the ComboBox to these objects and <see cref="ToString"/> supplies the
/// label, so no ItemTemplate or converter is needed.
/// </summary>
public sealed class MetadataSourceOption : INotifyPropertyChanged
{
    private string _label;

    public MetadataSourceOption(MetadataSourceMode mode, string label)
    {
        Mode = mode;
        _label = label;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MetadataSourceMode Mode { get; }

    public string Label => _label;

    /// <summary>W11-rf1: re-reads the label for the active UI language.</summary>
    public void RefreshLocalizedText()
    {
        var label = Mode switch
        {
            MetadataSourceMode.Disabled => MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Disabled.Text", "Off"),
            MetadataSourceMode.Omdb => MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Omdb.Text", "OMDb"),
            MetadataSourceMode.Kinopoisk => MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Kinopoisk.Text", "Kinopoisk"),
            MetadataSourceMode.Tmdb => MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Tmdb.Text", "TMDB"),
            MetadataSourceMode.Combined => MetadataOrderStrings.Get("SettingsPage.Metadata.Source.Combined.Text", "Combined"),
            _ => _label,
        };
        if (_label == label) return;
        _label = label;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
    }

    public override string ToString() => Label;
}

/// <summary>
/// W12: one entry of the "API keys" picker (macOS
/// SettingsView.swift:628-643, MetadataAPIKeyMode.builtIn / .custom).
/// </summary>
public sealed class MetadataApiKeyOption : INotifyPropertyChanged
{
    private string _label;

    public MetadataApiKeyOption(MetadataApiKeyMode mode, string label)
    {
        Mode = mode;
        _label = label;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public MetadataApiKeyMode Mode { get; }

    public string Label => _label;

    public void RefreshLocalizedText()
    {
        var label = Mode switch
        {
            MetadataApiKeyMode.BuiltIn => MetadataOrderStrings.Get("SettingsPage.Metadata.ApiKeys.ComboBuiltIn.Text", "Built-in"),
            MetadataApiKeyMode.Custom => MetadataOrderStrings.Get("SettingsPage.Metadata.ApiKeys.ComboCustom.Text", "Custom"),
            _ => _label,
        };
        if (_label == label) return;
        _label = label;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
    }

    public override string ToString() => Label;
}

/// <summary>
/// W12: one entry of the "Overview translation" picker (macOS
/// SettingsView.swift:655-668, OverviewTranslationMode.automatic / .original).
/// </summary>
public sealed class OverviewTranslationModeOption : INotifyPropertyChanged
{
    private string _label;

    public OverviewTranslationModeOption(OverviewTranslationMode mode, string label)
    {
        Mode = mode;
        _label = label;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public OverviewTranslationMode Mode { get; }

    public string Label => _label;

    public void RefreshLocalizedText()
    {
        var label = Mode switch
        {
            OverviewTranslationMode.Automatic => MetadataOrderStrings.Get("SettingsPage.Metadata.OverviewTranslation.ComboAutomatic.Text", "Automatic"),
            OverviewTranslationMode.Original => MetadataOrderStrings.Get("SettingsPage.Metadata.OverviewTranslation.ComboOriginal.Text", "Original"),
            _ => _label,
        };
        if (_label == label) return;
        _label = label;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
    }

    public override string ToString() => Label;
}

/// <summary>
/// W12-metadata-order: one chip of the Combined lookup order strip
/// (<c>MetadataProviderOrderStrip</c>, port of macOS
/// <c>MetadataProviderOrderView.swift</c>).
/// </summary>
public sealed class MetadataProviderOrderItem
{
    public MetadataProviderOrderItem(MetadataProvider provider, string displayName)
    {
        Provider = provider;
        DisplayName = displayName;
    }

    public MetadataProvider Provider { get; }

    public string DisplayName { get; }
}

/// <summary>
/// W09.9: tiny ResourceLoader shim for strings composed in code. Mirrors the
/// pattern used by <c>SettingsViewModel.ResolveStatusDisplay</c> and
/// <c>TorrentStatusKindToTextConverter</c>; the fallback keeps the control
/// readable when the .pri is unavailable.
/// </summary>
internal static class MetadataOrderStrings
{
    internal static string Get(string key, string fallback)
        => TorrServe.Windows.Localization.Loc.Get(key, fallback);
}
