using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.Windows.ApplicationModel.Resources;
using TorrServe.Windows.Controls;

namespace TorrServe.Windows.Localization;

/// <summary>
/// W11-rf1: runtime localization for the unpackaged WinAppSDK build.
/// <para>
/// x:Uid never resolves against Resources.resw here (V-08 probe: the PRI
/// lookup only answers path-form keys), so XAML elements carry the attached
/// property <c>loc:Loc.Uid="&lt;resw key base&gt;"</c> instead. Loc resolves
/// the uid's resw leaves for the active language and applies them to the
/// same properties x:Uid would have mapped: Text, Content, PlaceholderText,
/// AutomationName / AutomationProperties.Name, ToolTipService.ToolTip,
/// SettingsToggleRow Header/Description/OnContent/OffContent and InfoBar
/// Title/Message.
/// </para>
/// <para>
/// Loaded elements are held in a strong set (removed on Unloaded) and
/// re-applied by <see cref="Refresh"/> when the language changes, which gives
/// the macOS-style live switch without restarting the app.
/// </para>
/// </summary>
public static class Loc
{
    private const string SubtreeName = "Resources";

    // Resw leaf suffixes produced by the x:Uid vocabulary of this repo
    // (see Strings/en-US/Resources.resw). Every uid is tried against each.
    private static readonly string[] Suffixes =
    {
        "Text",
        "Content",
        "PlaceholderText",
        "AutomationName",
        "AutomationProperties.Name",
        "[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        "[using:Windows.UI.Xaml.Automation]AutomationProperties.Name",
        "Toggle.AutomationProperties.Name",
        "ToolTipService.ToolTip",
        "[using:Windows.UI.Xaml.Controls]ToolTipService.ToolTip",
        // Resw holds both spellings for these leaves: the older SettingsPage
        // rows use ".Header" / ".Description" while the Interface & Search
        // rows use ".Header.Text" / ".Description.Text". Try both.
        "Header",
        "Header.Text",
        "Description",
        "Description.Text",
        "OnContent",
        "OffContent",
        "Title",
        "Title.Text",
        "Message",
        "Message.Text",
    };

    // Strong refs to the currently loaded elements that carry a uid. Strong
    // on purpose: a weak registry let the WinRT wrapper die, and the Loaded
    // `sender` then arrived as a fresh wrapper object missing from the table.
    // Unloaded removes the entry, so template rows and pages do not leak.
    private static readonly HashSet<DependencyObject> LoadedElements = new();

    private static ResourceManager? _manager;
    private static ResourceMap? _resources;
    private static ResourceContext? _context;
    private static bool _initialized;
    private static string _language = "en-US";

    public static readonly DependencyProperty UidProperty = DependencyProperty.RegisterAttached(
        "Uid",
        typeof(string),
        typeof(Loc),
        new PropertyMetadata(null, OnUidChanged));

    /// <summary>Concrete BCP-47 tag used for resource lookups ("en-US", "ru-RU", "zh-CN").</summary>
    public static string Language => _language;

    public static string? GetUid(DependencyObject obj) => (string?)obj.GetValue(UidProperty);

    public static void SetUid(DependencyObject obj, string? value) => obj.SetValue(UidProperty, value);

    /// <summary>
    /// Looks up a dotted resw key (e.g. <c>OfflinePage.Group.OpenFiles</c>) in
    /// the active language. Returns <paramref name="fallback"/> (or "") when
    /// the key cannot be resolved.
    /// </summary>
    public static string Get(string key, string? fallback = null)
        => TryLookup(key, out var value) ? value : fallback ?? string.Empty;

    /// <summary>Looks up a key and formats it with the current culture.</summary>
    public static string Format(string key, string? fallback, params object?[] args)
        => string.Format(System.Globalization.CultureInfo.CurrentCulture, Get(key, fallback), args);

    /// <summary>Switches the language tag; no MRT object is created before first use.</summary>
    public static void SetLanguage(string? languageTag)
    {
        if (string.IsNullOrWhiteSpace(languageTag)) return;
        _language = languageTag;
        if (_initialized && _context is not null)
        {
            try { _context.QualifierValues[KnownResourceQualifierName.Language] = languageTag; }
            catch (Exception) { /* qualifier override unsupported: default context applies */ }
        }
    }

    /// <summary>Re-applies every loaded element in the current language.</summary>
    public static void Refresh()
    {
        if (LoadedElements.Count == 0) return;
        var snapshot = new DependencyObject[LoadedElements.Count];
        LoadedElements.CopyTo(snapshot);
        foreach (var element in snapshot)
        {
            if (string.IsNullOrEmpty(GetUid(element))) continue;
            if (element is FrameworkElement fe && !fe.IsLoaded) continue;
            ApplyUid(element, GetUid(element)!);
        }
    }

    private static void OnUidChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not string uid || uid.Length == 0)
        {
            if (d is FrameworkElement cleared)
            {
                cleared.Loaded -= OnElementLoaded;
                cleared.Unloaded -= OnElementUnloaded;
            }
            LoadedElements.Remove(d);
            return;
        }
        if (d is FrameworkElement fe)
        {
            // Apply after the parser has finished setting the element's own
            // attributes (otherwise literal Text="..." overwrites us).
            fe.Loaded -= OnElementLoaded;
            fe.Loaded += OnElementLoaded;
            fe.Unloaded -= OnElementUnloaded;
            fe.Unloaded += OnElementUnloaded;
            if (fe.IsLoaded)
            {
                LoadedElements.Add(d);
                ApplyUid(d, uid);
            }
        }
        else
        {
            // Non-FrameworkElement targets (e.g. Run inside a TextBlock) have no
            // Loaded event; track them so Refresh re-applies the new language.
            LoadedElements.Add(d);
            ApplyUid(d, uid);
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DependencyObject d) return;
        var uid = GetUid(d);
        if (string.IsNullOrEmpty(uid)) return;
        LoadedElements.Add(d);
        ApplyUid(d, uid!);
    }

    private static void OnElementUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is DependencyObject d) LoadedElements.Remove(d);
    }

    private static void ApplyUid(DependencyObject element, string uid)
    {
        foreach (var suffix in Suffixes)
        {
            if (TryLookup(uid + "." + suffix, out var value))
            {
                ApplyValue(element, suffix, value);
            }
        }
        // Some uids are self-keyed (uid already ends with the property name,
        // e.g. LibraryPage.DetailPane.FilesEmpty.Text).
        if (TryLookup(uid, out var self))
        {
            var lastDot = uid.LastIndexOf('.');
            if (lastDot >= 0) ApplyValue(element, uid[(lastDot + 1)..], self);
        }
    }

    private static void ApplyValue(DependencyObject element, string suffix, string value)
    {
        if (suffix is "AutomationName" or "AutomationProperties.Name"
            || suffix.EndsWith("]AutomationProperties.Name", StringComparison.Ordinal)
            || suffix.EndsWith(".AutomationProperties.Name", StringComparison.Ordinal))
        {
            AutomationProperties.SetName(element, value);
            return;
        }
        if (suffix is "ToolTipService.ToolTip"
            || suffix.EndsWith("]ToolTipService.ToolTip", StringComparison.Ordinal))
        {
            ToolTipService.SetToolTip(element, value);
            return;
        }
        switch (suffix)
        {
            case "Text":
                if (element is TextBlock textBlock) textBlock.Text = value;
                else if (element is MenuFlyoutItem menuItem) menuItem.Text = value;
                else if (element is Run run) run.Text = value;
                break;
            case "Content":
                // Never clobber an icon/complex content tree (e.g. the Library
                // Add DropDownButton whose Content is a SymbolIcon).
                if (element is ContentControl content && (content.Content is null || content.Content is string))
                    content.Content = value;
                break;
            case "PlaceholderText":
                if (element is TextBox textBox) textBox.PlaceholderText = value;
                else if (element is AutoSuggestBox suggestBox) suggestBox.PlaceholderText = value;
                else if (element is PasswordBox passwordBox) passwordBox.PlaceholderText = value;
                break;
            case "Header":
            case "Header.Text":
                if (element is SettingsToggleRow headerRow) headerRow.Header = value;
                break;
            case "Description":
            case "Description.Text":
                if (element is SettingsToggleRow descriptionRow) descriptionRow.Description = value;
                break;
            case "OnContent":
                if (element is SettingsToggleRow onRow) onRow.OnContent = value;
                break;
            case "OffContent":
                if (element is SettingsToggleRow offRow) offRow.OffContent = value;
                break;
            case "Title":
            case "Title.Text":
                if (element is InfoBar titleBar) titleBar.Title = value;
                break;
            case "Message":
            case "Message.Text":
                if (element is InfoBar messageBar) messageBar.Message = value;
                break;
        }
    }

    private static void EnsureReady()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            _manager = new ResourceManager();
            _resources = _manager.MainResourceMap.GetSubtree(SubtreeName);
            _context = _manager.CreateResourceContext();
            _context.QualifierValues[KnownResourceQualifierName.Language] = _language;
        }
        catch (Exception)
        {
            _resources = null;
            _context = null;
        }
    }

    private static bool TryLookup(string key, out string value)
    {
        value = string.Empty;
        EnsureReady();
        if (_resources is null) return false;
        try
        {
            // MRT Core indexes Resources.resw entries by path form ("A/B/C");
            // the dotted resw name throws (V-08). Try path form first, then
            // the dotted name in case a future PRI indexes it directly.
            var candidate = _resources.TryGetValue(ToResourcePath(key), _context);
            if (candidate is null) candidate = _resources.TryGetValue(key, _context);
            var text = candidate?.ValueAsString;
            if (string.IsNullOrEmpty(text)) return false;
            value = text!;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // PRI path conversion: dots become slashes except inside the "[using:...]"
    // qualifier prefix (e.g. "X.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name"
    // maps to "X/[using:Microsoft.UI.Xaml.Automation]AutomationProperties/Name").
    private static string ToResourcePath(string key)
    {
        var builder = new StringBuilder(key.Length + 4);
        var inBracket = false;
        foreach (var ch in key)
        {
            if (ch == '[') inBracket = true;
            else if (ch == ']') inBracket = false;
            builder.Append(ch == '.' && !inBracket ? '/' : ch);
        }
        return builder.ToString();
    }
}
