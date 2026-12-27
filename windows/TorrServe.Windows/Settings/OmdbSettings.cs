using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Static facade for OMDb API-key storage in <see cref="ICredentialStore"/>
/// (DPAPI-encrypted per-provider blob). Mirrors <see cref="TmdbSettings"/> shape.
/// </summary>
public static class OmdbSettings
{
    public const string Key = "omdb";
}
