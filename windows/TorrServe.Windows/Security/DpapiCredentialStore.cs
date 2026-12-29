using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Abstractions;

namespace TorrServe.Windows.Security;

/// <summary>
/// Windows DPAPI-backed <see cref="ICredentialStore"/> for unpackaged WinUI 3 desktop apps.
/// <para>
/// Uses <see cref="ProtectedData.Protect(byte[], byte[], DataProtectionScope)"/> with
/// <see cref="DataProtectionScope.CurrentUser"/> scope, so the ciphertext can only be
/// decrypted by a process running under the same Windows user account. Threat model:
/// offline disk inspection. Ciphertext is unreadable to other users on the same machine
/// and to other machines under the same account.
/// </para>
/// <para>
/// Each provider key lives under its own <c>IAppSettingsStore</c> key
/// <c>metadata.apiKey.&lt;provider&gt;</c> (e.g. <c>metadata.apiKey.tmdb</c>) inside the
/// existing settings file at <c>%LOCALAPPDATA%\TorrServe NT\settings.json</c>. The
/// pre-W09.2-revision legacy container key <c>metadata.apiKey.ciphertexts</c> is
/// auto-migrated on first read.
/// </para>
/// <para>
/// Caveats (documented, not mitigated):
/// (a) Any user-mode process running AS the same Windows user can decrypt.
/// (b) DPAPI master key regeneration on user password change or profile reset
///     makes prior ciphertexts unreadable; the caller treats this as "key not
///     configured" and the user re-enters.
/// (c) Cross-machine portability: ciphertext is bound to the machine + user;
///     moving the settings file yields no recovery.
/// </para>
/// <para>
/// <b>shortcut</b>: no <c>optionalEntropy</c>; current scope is sufficient for W09.2.
/// Plaintext byte[] scrubbed in <c>finally</c> on every Protect/Unprotect path;
/// the managed-string output is interned and not scrubbable — callers must
/// minimize string lifetime.
/// </para>
/// </summary>
public sealed class DpapiCredentialStore : ICredentialStore
{
    private const string KeyPrefix = "metadata.apiKey.";
    private const string LegacyContainerKey = "metadata.apiKey.ciphertexts";
    private const string LegacyCorruptKey = "metadata.apiKey.ciphertexts.corrupt";

    private static readonly SemaphoreSlim MigrationGate = new(1, 1);

    private readonly TorrServe.Core.Abstractions.IAppSettingsStore _store;

    public DpapiCredentialStore(TorrServe.Core.Abstractions.IAppSettingsStore store)
    {
        _store = store;
    }

    public async ValueTask<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(key)) return null;

        var stored = await _store.GetAsync<string>(KeyPrefix + key, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(stored))
            return TryDecodeAndUnprotect(stored);

        // One-time migration from the W09.2 legacy container blob.
        return await MigrateLegacyIfPresentAsync(key, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask SetSecretAsync(string key, string secret, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Key must be non-empty.", nameof(key));
        if (secret is null) throw new ArgumentNullException(nameof(secret));

        var plaintext = Encoding.UTF8.GetBytes(secret);
        try
        {
            var ciphertext = ProtectedData.Protect(plaintext, optionalEntropy: null, DataProtectionScope.CurrentUser);
            var b64 = Convert.ToBase64String(ciphertext);
            // S4: serialize with legacy migration so its check-then-set cannot overwrite
            // a concurrently saved key (migration holds MigrationGate across its loop).
            await MigrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _store.SetAsync(KeyPrefix + key, b64, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                MigrationGate.Release();
            }
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("Could not protect API key (Windows DPAPI unavailable).", ex);
        }
        finally
        {
            // Best-effort: managed strings interned, byte[] best-effort against GC compaction.
            Array.Clear(plaintext, 0, plaintext.Length);
        }
    }

    public async ValueTask RemoveSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(key)) return;

        // S4: same gate as migration, and drop the legacy entry too, so a later
        // migration cannot restore a removed key.
        await MigrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _store.RemoveAsync(KeyPrefix + key, cancellationToken).ConfigureAwait(false);
            var legacy = await _store.GetAsync<string>(LegacyContainerKey, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(legacy))
            {
                System.Collections.Generic.Dictionary<string, string>? dict;
                try
                {
                    dict = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, string>>(legacy);
                }
                catch (System.Text.Json.JsonException)
                {
                    // Corrupt legacy blob: migration quarantines it; the remove itself still succeeds.
                    dict = null;
                }
                if (dict is not null && dict.Remove(key))
                {
                    if (dict.Count == 0)
                        await _store.RemoveAsync(LegacyContainerKey, cancellationToken).ConfigureAwait(false);
                    else
                        await _store.SetAsync(LegacyContainerKey, System.Text.Json.JsonSerializer.Serialize(dict), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            MigrationGate.Release();
        }
    }

    private string? TryDecodeAndUnprotect(string base64Ciphertext)
    {
        try
        {
            var ciphertext = Convert.FromBase64String(base64Ciphertext);
            var plaintext = ProtectedData.Unprotect(ciphertext, optionalEntropy: null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plaintext); }
            finally { Array.Clear(plaintext, 0, plaintext.Length); }
        }
        catch (CryptographicException ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DpapiCredentialStore] Decrypt failed: {ex.GetType().Name}");
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private async ValueTask<string?> MigrateLegacyIfPresentAsync(string key, CancellationToken ct)
    {
        // Fast path outside the gate: nothing to migrate.
        var legacyPeek = await _store.GetAsync<string>(LegacyContainerKey, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(legacyPeek)) return null;

        await MigrationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-check the per-provider key inside the gate (another caller may have migrated already).
            var stored = await _store.GetAsync<string>(KeyPrefix + key, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(stored))
                return TryDecodeAndUnprotect(stored);

            // Re-read the legacy container inside the gate (may have been removed by another caller).
            var legacy = await _store.GetAsync<string>(LegacyContainerKey, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(legacy)) return null;

            try
            {
                var dict = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, string>>(legacy);
                if (dict is null || dict.Count == 0)
                {
                    await _store.RemoveAsync(LegacyContainerKey, ct).ConfigureAwait(false);
                    return null;
                }

                // Migrate ALL entries; newer-format per-provider keys already present win.
                foreach (var pair in dict)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key)) continue;
                    if (string.IsNullOrEmpty(pair.Value)) continue;
                    var existing = await _store.GetAsync<string>(KeyPrefix + pair.Key, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(existing)) continue;
                    await _store.SetAsync(KeyPrefix + pair.Key, pair.Value, ct).ConfigureAwait(false);
                }

                // Only drop the legacy container once the whole write pass completed without error.
                await _store.RemoveAsync(LegacyContainerKey, ct).ConfigureAwait(false);

                return dict.TryGetValue(key, out var b64) && !string.IsNullOrEmpty(b64)
                    ? TryDecodeAndUnprotect(b64)
                    : null;
            }
            catch (System.Text.Json.JsonException ex)
            {
                // Corrupt legacy blob — quarantine and only drop it if the quarantine write succeeds.
                System.Diagnostics.Debug.WriteLine($"[DpapiCredentialStore] Legacy container corrupt: {ex.GetType().Name}");
                await _store.SetAsync(LegacyCorruptKey, legacy, ct).ConfigureAwait(false);
                await _store.RemoveAsync(LegacyContainerKey, ct).ConfigureAwait(false);
                return null;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Non-cancellation storage failure: leave the legacy container in place for a later retry.
            System.Diagnostics.Debug.WriteLine($"[DpapiCredentialStore] Migration failed: {ex.GetType().Name}");
            return null;
        }
        finally
        {
            MigrationGate.Release();
        }
    }
}
