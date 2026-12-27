using System;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

public static class TorrServerEndpointSettings
{
    public const string Key = "TorrServerBaseUri";

    public static Uri? Get(IAppSettingsStore store)
        => store.GetAsync<Uri>(Key).AsTask().GetAwaiter().GetResult();

    public static ValueTask SetAsync(IAppSettingsStore store, Uri value, CancellationToken ct = default)
        => store.SetAsync(Key, value, ct);

    public static Uri Fallback => new("http://127.0.0.1:8090/");
}
