using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// W12: storage for the single Jackett server configured in Settings ->
/// Interface &amp; Search. The address lives in <see cref="IAppSettingsStore"/>
/// (plain, like macOS <c>JackettServerURL</c>); the API key goes through
/// <see cref="ICredentialStore"/> (DPAPI, key <see cref="Key"/>), the same
/// ciphertext store the metadata provider keys use. Mirrors macOS
/// <c>SearchViewModel.swift:154-167</c>.
/// </summary>
public static class JackettSettings
{
    public const string ServerUrlKey = "search.jackett.serverUrl";
    public const string AllowUnauthenticatedKey = "search.jackett.allowUnauthenticated";
    public const string AllowHttpKey = "search.jackett.allowHttp";
    public const string Key = "jackett";

    public static async ValueTask<string> GetServerUrlAsync(
        IAppSettingsStore store, CancellationToken cancellationToken = default)
        => (await store.GetAsync<string>(ServerUrlKey, cancellationToken).ConfigureAwait(false))?.Trim() ?? string.Empty;

    public static ValueTask SetServerUrlAsync(
        IAppSettingsStore store, string? url, CancellationToken cancellationToken = default)
        => store.SetAsync(ServerUrlKey, (url ?? string.Empty).Trim(), cancellationToken);

    public static async ValueTask<bool> GetAllowUnauthenticatedAsync(
        IAppSettingsStore store, CancellationToken cancellationToken = default)
        => await store.GetAsync<bool?>(AllowUnauthenticatedKey, cancellationToken).ConfigureAwait(false) ?? false;

    public static ValueTask SetAllowUnauthenticatedAsync(
        IAppSettingsStore store, bool allow, CancellationToken cancellationToken = default)
        => store.SetAsync(AllowUnauthenticatedKey, allow, cancellationToken);

    public static async ValueTask<bool> GetAllowHttpAsync(
        IAppSettingsStore store, CancellationToken cancellationToken = default)
        => await store.GetAsync<bool?>(AllowHttpKey, cancellationToken).ConfigureAwait(false) ?? true;

    public static ValueTask SetAllowHttpAsync(
        IAppSettingsStore store, bool allow, CancellationToken cancellationToken = default)
        => store.SetAsync(AllowHttpKey, allow, cancellationToken);

    public static async ValueTask ClearAsync(
        IAppSettingsStore store,
        ICredentialStore credentials,
        CancellationToken cancellationToken = default)
    {
        await store.RemoveAsync(ServerUrlKey, cancellationToken).ConfigureAwait(false);
        await store.RemoveAsync(AllowUnauthenticatedKey, cancellationToken).ConfigureAwait(false);
        await store.RemoveAsync(AllowHttpKey, cancellationToken).ConfigureAwait(false);
        await credentials.RemoveSecretAsync(Key, cancellationToken).ConfigureAwait(false);
    }
}
