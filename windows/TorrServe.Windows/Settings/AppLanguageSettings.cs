using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;
using TorrServe.Windows.Localization;

namespace TorrServe.Windows.Settings;

/// <summary>
/// W11-rf1: persisted interface language. Stored in settings.json under the
/// macOS-compatible key <c>AppLanguage</c> with values <c>system</c>
/// (default), <c>en-US</c>, <c>ru-RU</c> or <c>zh-CN</c>. Mirrors the macOS
/// <c>AppLanguage</c> picker (AppLocalization.swift:3-10 and
/// SettingsView.swift:559-571): "system" resolves to the Windows display
/// language (ru → ru-RU, zh → zh-CN, anything else → en-US).
/// </summary>
public static class AppLanguageSettings
{
    public const string SettingsKey = "AppLanguage";
    public const string SystemPreference = "system";
    public const string EnglishUs = "en-US";
    public const string RussianRu = "ru-RU";
    public const string ChineseCn = "zh-CN";

    private static string _preference = SystemPreference;
    private static string _resolved = ResolvePreference(SystemPreference);

    /// <summary>Stored preference: one of system / en-US / ru-RU / zh-CN.</summary>
    public static string Preference => _preference;

    /// <summary>Concrete BCP-47 tag actually applied (en-US / ru-RU / zh-CN).</summary>
    public static string ResolvedLanguage => _resolved;

    /// <summary>Raised on the app UI thread after <see cref="Apply"/> switched the language.</summary>
    public static event EventHandler? Changed;

    public static string Normalize(string? preference)
    {
        if (string.IsNullOrWhiteSpace(preference)) return SystemPreference;
        var text = preference.Trim();
        if (string.Equals(text, EnglishUs, StringComparison.OrdinalIgnoreCase)) return EnglishUs;
        if (string.Equals(text, RussianRu, StringComparison.OrdinalIgnoreCase)) return RussianRu;
        if (string.Equals(text, ChineseCn, StringComparison.OrdinalIgnoreCase)) return ChineseCn;
        if (string.Equals(text, SystemPreference, StringComparison.OrdinalIgnoreCase)) return SystemPreference;
        return SystemPreference;
    }

    public static string ResolvePreference(string? preference)
    {
        var pref = Normalize(preference);
        if (pref != SystemPreference) return pref;
        var ui = CultureInfo.CurrentUICulture.Name;
        if (string.IsNullOrEmpty(ui)) ui = CultureInfo.InstalledUICulture.Name;
        if (ui.StartsWith("ru", StringComparison.OrdinalIgnoreCase)) return RussianRu;
        if (ui.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return ChineseCn;
        return EnglishUs;
    }

    /// <summary>Synchronous startup read; tolerates a missing/corrupt settings file.</summary>
    public static string LoadPreference(IAppSettingsStore store)
    {
        try
        {
            return Normalize(store.GetAsync<string>(SettingsKey).AsTask().GetAwaiter().GetResult());
        }
        catch (Exception)
        {
            return SystemPreference;
        }
    }

    /// <summary>
    /// Applies the language before Application.Start (Program.cs) or live from
    /// the Settings picker: sets the WinAppSDK primary language override for
    /// framework strings, the .NET cultures (byte-size formatting), the Loc
    /// lookup language and re-applies every attached XAML string.
    /// </summary>
    public static void Apply(string? preference)
    {
        _preference = Normalize(preference);
        _resolved = ResolvePreference(_preference);
        try { Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = _resolved; }
        catch (Exception) { /* locale not in the PRI: Loc's explicit context still applies */ }
        try
        {
            var culture = CultureInfo.GetCultureInfo(_resolved);
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        catch (Exception) { /* unknown culture tag: keep the system culture */ }
        Loc.SetLanguage(_resolved);
        Loc.Refresh();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static async ValueTask SetAsync(IAppSettingsStore store, string? preference, CancellationToken cancellationToken = default)
    {
        var normalized = Normalize(preference);
        // Persist first: a failed write must leave the running UI on the
        // language that is still on disk (the picker reverts its selection).
        await store.SetAsync(SettingsKey, normalized, cancellationToken).ConfigureAwait(true);
        Apply(normalized);
    }
}
