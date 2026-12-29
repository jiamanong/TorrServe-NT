using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using TorrServe.Core.Services;
using Windows.Storage.Streams;

namespace TorrServe.Windows.Controls;

/// <summary>
/// PM-043 attached property for poster Image elements. It loads image.tmdb.org
/// (and other allowlisted metadata image hosts) through the disk cache and
/// displays the cached bytes with BitmapImage.SetSourceAsync. Non-cacheable
/// hosts keep the previous direct BitmapImage(uri) behavior. Starting a new
/// URL or unloading the element cancels the previous load and invalidates its
/// ticket, so a late response can never paint over another item.
/// </summary>
public static class ImageCacheBehavior
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
        "Url",
        typeof(string),
        typeof(ImageCacheBehavior),
        new PropertyMetadata(null, OnUrlChanged));

    private static readonly ConditionalWeakTable<Image, LoadState> States = new();

    public static string? GetUrl(DependencyObject obj)
        => obj?.GetValue(UrlProperty) as string;

    public static void SetUrl(DependencyObject obj, string? value)
        => obj?.SetValue(UrlProperty, value);

    private static void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image) return;
        var state = States.GetOrCreateValue(image);
        if (!state.EventsAttached)
        {
            image.Loaded += OnImageLoaded;
            image.Unloaded += OnImageUnloaded;
            state.EventsAttached = true;
            state.IsLoaded = image.IsLoaded;
        }

        var normalized = NormalizeUrl(e.NewValue as string);
        if (string.Equals(state.Url, normalized, StringComparison.Ordinal))
        {
            if (normalized is not null && state.IsLoaded && image.Source is null
                && !string.Equals(state.AppliedUrl, normalized, StringComparison.Ordinal))
            {
                StartLoad(image, state);
            }
            return;
        }

        state.Url = normalized;
        state.AppliedUrl = null;
        state.Slot.Cancel();
        image.Source = null;
        if (normalized is not null && state.IsLoaded)
            StartLoad(image, state);
    }

    private static void OnImageLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image || !States.TryGetValue(image, out var state)) return;
        state.IsLoaded = true;
        if (state.Url is not null && image.Source is null
            && !string.Equals(state.AppliedUrl, state.Url, StringComparison.Ordinal))
        {
            StartLoad(image, state);
        }
    }

    private static void OnImageUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image || !States.TryGetValue(image, out var state)) return;
        state.IsLoaded = false;
        state.Slot.Cancel();
    }

    private static string? NormalizeUrl(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void StartLoad(Image image, LoadState state)
    {
        var url = state.Url;
        if (string.IsNullOrWhiteSpace(url)) return;
        var ticket = state.Slot.Begin();
        _ = LoadAsync(image, state, url, ticket);
    }

    private static async Task LoadAsync(Image image, LoadState state, string url, ImageLoadTicket ticket)
    {
        try
        {
            IImageCache? cache = null;
            try { cache = App.Services?.GetService(typeof(IImageCache)) as IImageCache; }
            catch (Exception ex) { Debug.WriteLine($"[ImageCache] service unavailable error={ex.GetType().Name}"); }

            if (cache is null || !ImageCachePolicy.TryCreateRequest(url, out var request))
            {
                ApplyDirect(image, state, url, ticket);
                return;
            }

            // Keep directory recovery, hashing, disk I/O and network I/O off
            // the UI thread; only BitmapImage creation resumes on the UI thread.
            var result = await Task.Run(() => cache.GetImageAsync(url, ticket.Token), ticket.Token).ConfigureAwait(true);
            if (!state.Slot.IsCurrent(ticket)) return;

            if (result.Status == ImageCacheStatus.NotEligible)
            {
                ApplyDirect(image, state, url, ticket);
                return;
            }

            var bytes = result.Bytes;
            if ((bytes is null || bytes.Length == 0) && !string.IsNullOrEmpty(result.FilePath))
            {
                var path = result.FilePath!;
                bytes = await Task.Run(() => File.ReadAllBytesAsync(path, ticket.Token), ticket.Token).ConfigureAwait(true);
            }
            if (bytes is null || bytes.Length == 0) return;
            if (!state.Slot.IsCurrent(ticket)) return;

            await ApplyBytesAsync(image, state, url, bytes, ticket).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "invalid";
            Debug.WriteLine($"[ImageCache] load failed host={host} error={ex.GetType().Name}");
        }
        finally
        {
            state.Slot.Complete(ticket);
        }
    }

    private static void ApplyDirect(Image image, LoadState state, string url, ImageLoadTicket ticket)
    {
        if (!state.Slot.IsCurrent(ticket)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;
        try
        {
            image.Source = new BitmapImage(uri);
            state.AppliedUrl = url;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ImageCache] direct image failed host={uri.Host} error={ex.GetType().Name}");
        }
    }

    private static async Task ApplyBytesAsync(Image image, LoadState state, string url, byte[] bytes, ImageLoadTicket ticket)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync().AsTask().ConfigureAwait(true);
            await writer.FlushAsync().AsTask().ConfigureAwait(true);
            writer.DetachStream();
        }
        stream.Seek(0);

        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream).AsTask().ConfigureAwait(true);
        if (!state.Slot.IsCurrent(ticket)) return;
        if (!string.Equals(state.Url, url, StringComparison.Ordinal)) return;
        image.Source = bitmap;
        state.AppliedUrl = url;
    }

    private sealed class LoadState
    {
        public ImageLoadSlot Slot { get; } = new();
        public string? Url;
        public string? AppliedUrl;
        public bool IsLoaded;
        public bool EventsAttached;
    }
}
