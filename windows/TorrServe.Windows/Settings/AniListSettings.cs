using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Static facade marker for the AniList metadata provider. AniList's public
/// GraphQL API requires no API key, so no value is persisted today; the
/// constant is reserved so future per-provider configuration (rate-limit
/// budget, override endpoint) has a stable key namespace.
/// </summary>
public static class AniListSettings
{
    public const string Key = "anilist";
}
