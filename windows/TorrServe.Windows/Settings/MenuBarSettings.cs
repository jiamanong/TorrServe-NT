using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// W10.28 / W10.28-rf1: persists the Settings -> Menu Bar preferences (system
/// tray icon and widget sections). Key strings and defaults mirror the macOS
/// <c>MenuBarPreferencesStore</c> (Sources/Features/MenuBar/Models/MenuBarPreferences.swift)
/// so a settings file carried over keeps its meaning.
/// </summary>
public static class MenuBarSettings
{
    public const string IconVisibleKey = "MenuBarIconVisible";
    public const string SpeedKey = "ShowSpeedInMenuBar";
    public const string RecentMaterialKey = "MenuBarShowRecentMaterial";
    public const string QuickActionsKey = "MenuBarShowQuickActions";
    public const string ServerVersionKey = "MenuBarShowServerVersion";
    public const string UpdateStatusKey = "MenuBarShowUpdateStatus";
    public const string ActiveTorrentsKey = "MenuBarShowActiveTorrents";
    public const string RestartKey = "MenuBarShowRestart";
    public const string SettingsKey = "MenuBarShowSettings";
    public const string QRCodeKey = "MenuBarShowQRCode";
    public const string ExpandQRCodeOnOpenKey = "MenuBarExpandQRCodeOnOpen";
    public const string ServerAddressKey = "MenuBarShowServerAddress";
    public const string CopyAddressKey = "MenuBarShowCopyAddress";
    public const string CacheKey = "MenuBarShowCache";
    public const string SectionOrderKey = "MenuBarPopoverSectionOrder";

    public const bool DefaultIconVisible = true;
    public const bool DefaultSpeed = true;
    public const bool DefaultRecentMaterial = true;
    public const bool DefaultQuickActions = true;
    public const bool DefaultServerVersion = false;
    public const bool DefaultUpdateStatus = false;
    public const bool DefaultActiveTorrents = false;
    public const bool DefaultRestart = false;
    public const bool DefaultSettings = false;
    public const bool DefaultQRCode = true;
    public const bool DefaultExpandQRCodeOnOpen = false;
    public const bool DefaultServerAddress = false;
    public const bool DefaultCopyAddress = false;
    public const bool DefaultCache = false;

    // macOS MenuBarPopoverSection.allCases order.
    public static readonly string[] DefaultSectionOrder =
    {
        "serverVersion",
        "serverAddress",
        "recentMaterial",
        "activeTorrents",
        "cache",
        "speed",
        "quickActions",
        "restart",
        "qrCode",
        "settings",
    };

    public static string[] NormalizeOrder(IEnumerable<string>? saved)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(DefaultSectionOrder.Length);
        if (saved is not null)
        {
            foreach (var raw in saved)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                if (!DefaultSectionOrder.Contains(raw, StringComparer.Ordinal)) continue;
                if (seen.Add(raw)) result.Add(raw);
            }
        }
        foreach (var fallback in DefaultSectionOrder)
        {
            if (seen.Add(fallback)) result.Add(fallback);
        }
        return result.ToArray();
    }

    public static string SectionTitle(string key) => key switch
    {
        "serverVersion" => "MatriX & updates",
        "serverAddress" => "Server address",
        "recentMaterial" => "Latest material",
        "activeTorrents" => "Active torrents",
        "cache" => "Cache usage",
        "speed" => "Speed",
        "quickActions" => "Quick actions",
        "restart" => "Restart server",
        "qrCode" => "QR code",
        "settings" => "Settings",
        _ => key,
    };

    /// <summary>
    /// W10.28-rf6: localized section title via Loc (active language, path-form
    /// lookup); falls back to the English-only <see cref="SectionTitle"/>.
    /// </summary>
    public static string SectionTitleLocalized(string key)
    {
        var value = TorrServe.Windows.Localization.Loc.Get($"MenuBar.Section.{key}.Text");
        return string.IsNullOrEmpty(value) ? SectionTitle(key) : value;
    }

    public static async ValueTask<bool> GetAsync(
        IAppSettingsStore store,
        string key,
        bool fallback,
        CancellationToken cancellationToken = default)
    {
        var value = await store.GetAsync<bool?>(key, cancellationToken).ConfigureAwait(false);
        return value ?? fallback;
    }

    public static ValueTask SetAsync(
        IAppSettingsStore store,
        string key,
        bool value,
        CancellationToken cancellationToken = default)
        => store.SetAsync(key, value, cancellationToken);

    public static async ValueTask<string[]> GetSectionOrderAsync(
        IAppSettingsStore store,
        CancellationToken cancellationToken = default)
    {
        var saved = await store.GetAsync<string[]?>(SectionOrderKey, cancellationToken).ConfigureAwait(false);
        return NormalizeOrder(saved);
    }

    public static ValueTask SetSectionOrderAsync(
        IAppSettingsStore store,
        IReadOnlyList<string> order,
        CancellationToken cancellationToken = default)
        => store.SetAsync(SectionOrderKey, NormalizeOrder(order), cancellationToken);
}
