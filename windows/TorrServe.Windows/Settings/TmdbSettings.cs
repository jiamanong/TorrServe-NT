using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Settings;

/// <summary>
/// Static facade for TMDB API-key storage in <see cref="ICredentialStore"/>
/// (DPAPI-encrypted). Mirrors the <see cref="PlayerSettings"/> shape so the
/// Settings VM has a single import surface for all persisted values.
/// <para>
/// <b>shortcut</b>: the underlying ICredentialStore persists ciphertext under
/// a single container key (see <c>DpapiCredentialStore.ContainerKey</c>) and
/// uses the per-provider name as the inner map key. This constant is the
/// only public surface for that inner key.
/// </para>
/// </summary>
public static class TmdbSettings
{
    public const string Key = "tmdb";
}
