using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;
using TorrServe.Windows.Security;
using TorrServe.Windows.Services;
using TorrServe.Windows.Settings;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// Beta 2: embedded metadata keys, personal &gt; embedded &gt; none precedence,
/// provider isolation, legacy Beta 1 settings compatibility, and secret-leak
/// guards. No test asserts or prints real provider key values; exact-value and
/// plaintext-scan checks run when the local plist is supplied through
/// TORRSERVE_TEST_METADATA_PLIST and only report provider names/paths.
/// </summary>
public sealed class MetadataKeyResolutionTests
{
    private const string PlistEnv = "TORRSERVE_TEST_METADATA_PLIST";
    private const string RepoRootEnv = "TORRSERVE_REPO_ROOT";

    private static readonly MetadataProvider[] KeyedProviders =
    {
        MetadataProvider.Tmdb,
        MetadataProvider.Omdb,
        MetadataProvider.Kinopoisk,
    };

    private static string PersonalKeyFor(MetadataProvider provider)
        => "personal-test-key-" + provider.ToString().ToLowerInvariant();

    private static string EmbeddedKeyFor(MetadataProvider provider)
        => "embedded-test-key-" + provider.ToString().ToLowerInvariant();

    private static string CredentialKeyFor(MetadataProvider provider) => provider switch
    {
        MetadataProvider.Tmdb => TmdbSettings.Key,
        MetadataProvider.Omdb => OmdbSettings.Key,
        MetadataProvider.Kinopoisk => KinopoiskSettings.Key,
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    private static string PlistKeyFor(MetadataProvider provider) => provider switch
    {
        MetadataProvider.Tmdb => "TMDB",
        MetadataProvider.Omdb => "OMDB",
        MetadataProvider.Kinopoisk => "Kinopoisk",
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    private static Uri ExpectedBaseUri(MetadataProvider provider) => provider switch
    {
        MetadataProvider.Tmdb => new Uri("https://api.themoviedb.org/3/"),
        MetadataProvider.Omdb => new Uri("https://www.omdbapi.com/"),
        MetadataProvider.Kinopoisk => new Uri("https://kinopoiskapiunofficial.tech/api/v2.2/"),
        MetadataProvider.Anilist => new Uri("https://graphql.anilist.co"),
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    private static bool IsHex(string value)
        => value.Length > 0 && value.All(c => Uri.IsHexDigit(c));

    private static bool IsUuid(string value)
        => value.Length == 36
            && value[8] == '-' && value[13] == '-' && value[18] == '-' && value[23] == '-'
            && value.Count(c => c == '-') == 4
            && IsHex(value.Replace("-", string.Empty, StringComparison.Ordinal));

    [Fact]
    public void EmbeddedMetadataKeyProvider_ProvidesKeyedProviders_AndIsolatesKeys()
    {
        var provider = new EmbeddedMetadataKeyProvider();

        foreach (var metadataProvider in KeyedProviders)
        {
            Assert.True(provider.HasApiKey(metadataProvider), $"HasApiKey returned false for {metadataProvider}.");

            var key = provider.GetApiKey(metadataProvider);
            Assert.False(string.IsNullOrWhiteSpace(key), $"Embedded key is missing for {metadataProvider}.");

            var validShape = metadataProvider switch
            {
                MetadataProvider.Tmdb => key!.Length == 32 && IsHex(key),
                MetadataProvider.Omdb => key!.Length == 8 && IsHex(key),
                MetadataProvider.Kinopoisk => IsUuid(key!),
                _ => false,
            };
            Assert.True(validShape, $"Embedded key has an unexpected shape for {metadataProvider}.");

            var secondRead = provider.GetApiKey(metadataProvider);
            Assert.True(string.Equals(key, secondRead, StringComparison.Ordinal),
                $"Repeated embedded key reads differ for {metadataProvider}.");
        }

        var tmdb = provider.GetApiKey(MetadataProvider.Tmdb);
        var omdb = provider.GetApiKey(MetadataProvider.Omdb);
        var kinopoisk = provider.GetApiKey(MetadataProvider.Kinopoisk);
        Assert.False(string.Equals(tmdb, omdb, StringComparison.Ordinal), "TMDB and OMDb embedded keys must differ.");
        Assert.False(string.Equals(tmdb, kinopoisk, StringComparison.Ordinal), "TMDB and Kinopoisk embedded keys must differ.");
        Assert.False(string.Equals(omdb, kinopoisk, StringComparison.Ordinal), "OMDb and Kinopoisk embedded keys must differ.");

        Assert.False(provider.HasApiKey(MetadataProvider.Anilist), "AniList must not report a built-in key.");
        Assert.Null(provider.GetApiKey(MetadataProvider.Anilist));
        Assert.False(provider.HasApiKey(MetadataProvider.None), "None must not report a built-in key.");
        Assert.Null(provider.GetApiKey(MetadataProvider.None));
    }

    [Fact]
    public void EmbeddedMetadataKeyProvider_MatchesOriginalPlist_WhenLocalPlistProvided()
    {
        var plistKeys = LoadLocalPlistKeys();
        if (plistKeys is null) return;

        var provider = new EmbeddedMetadataKeyProvider();
        foreach (var metadataProvider in KeyedProviders)
        {
            var plistKey = PlistKeyFor(metadataProvider);
            Assert.True(plistKeys.TryGetValue(plistKey, out var expected) && !string.IsNullOrWhiteSpace(expected),
                $"Plist entry is missing for {metadataProvider}.");
            var actual = provider.GetApiKey(metadataProvider);
            Assert.True(actual is not null && string.Equals(expected, actual, StringComparison.Ordinal),
                $"Embedded key does not match the original plist for {metadataProvider}.");
        }
    }

    [Theory]
    [InlineData(MetadataProvider.Tmdb)]
    [InlineData(MetadataProvider.Omdb)]
    [InlineData(MetadataProvider.Kinopoisk)]
    public async Task PersonalKey_OverridesEmbeddedKey(MetadataProvider provider)
    {
        var credentials = new InMemoryCredentialStore();
        credentials.SetInitial(CredentialKeyFor(provider), PersonalKeyFor(provider));
        var embedded = StubBuiltInKeys.ForAll();
        var sut = new AppSettingsMetadataConfigurationProvider(credentials, embedded);

        var config = await sut.GetConfigurationAsync(provider);

        Assert.NotNull(config);
        Assert.Equal(ExpectedBaseUri(provider), config!.ApiBaseUri);
        Assert.Equal(PersonalKeyFor(provider), config.ApiKey);
        Assert.Equal(0, embedded.GetApiKeyCalls);
    }

    [Theory]
    [InlineData(MetadataProvider.Tmdb)]
    [InlineData(MetadataProvider.Omdb)]
    [InlineData(MetadataProvider.Kinopoisk)]
    public async Task MissingPersonalKey_FallsBackToEmbeddedKey(MetadataProvider provider)
    {
        var credentials = new InMemoryCredentialStore();
        var embedded = StubBuiltInKeys.ForAll();
        var sut = new AppSettingsMetadataConfigurationProvider(credentials, embedded);

        var config = await sut.GetConfigurationAsync(provider);

        Assert.NotNull(config);
        Assert.Equal(ExpectedBaseUri(provider), config!.ApiBaseUri);
        Assert.Equal(EmbeddedKeyFor(provider), config.ApiKey);
        Assert.True(embedded.GetApiKeyCalls == 1, "Embedded key should be decoded once when falling back.");
    }

    [Theory]
    [InlineData(MetadataProvider.Tmdb, "")]
    [InlineData(MetadataProvider.Omdb, " ")]
    [InlineData(MetadataProvider.Kinopoisk, "\t\r\n")]
    public async Task EmptyOrWhitespacePersonalKey_FallsBackToEmbeddedKey(MetadataProvider provider, string blank)
    {
        var credentials = new InMemoryCredentialStore();
        credentials.SetInitial(CredentialKeyFor(provider), blank);
        var embedded = StubBuiltInKeys.ForAll();
        var sut = new AppSettingsMetadataConfigurationProvider(credentials, embedded);

        var config = await sut.GetConfigurationAsync(provider);

        Assert.NotNull(config);
        Assert.Equal(EmbeddedKeyFor(provider), config!.ApiKey);
    }

    [Theory]
    [InlineData(MetadataProvider.Tmdb)]
    [InlineData(MetadataProvider.Omdb)]
    [InlineData(MetadataProvider.Kinopoisk)]
    public async Task DeletingPersonalKey_RestoresEmbeddedKey(MetadataProvider provider)
    {
        var credentials = new InMemoryCredentialStore();
        var credentialKey = CredentialKeyFor(provider);
        credentials.SetInitial(credentialKey, PersonalKeyFor(provider));
        var embedded = StubBuiltInKeys.ForAll();
        var sut = new AppSettingsMetadataConfigurationProvider(credentials, embedded);

        var before = await sut.GetConfigurationAsync(provider);
        Assert.NotNull(before);
        Assert.Equal(PersonalKeyFor(provider), before!.ApiKey);

        await credentials.RemoveSecretAsync(credentialKey);
        var after = await sut.GetConfigurationAsync(provider);
        Assert.NotNull(after);
        Assert.Equal(EmbeddedKeyFor(provider), after!.ApiKey);
    }

    [Fact]
    public async Task MissingEmbeddedKey_IsHandledSafely()
    {
        var credentials = new InMemoryCredentialStore();
        var sut = new AppSettingsMetadataConfigurationProvider(credentials, new StubBuiltInKeys());

        foreach (var provider in KeyedProviders)
        {
            var config = await sut.GetConfigurationAsync(provider);
            Assert.Null(config);
        }

        var partial = new AppSettingsMetadataConfigurationProvider(
            credentials,
            new StubBuiltInKeys((MetadataProvider.Tmdb, EmbeddedKeyFor(MetadataProvider.Tmdb))));
        Assert.NotNull(await partial.GetConfigurationAsync(MetadataProvider.Tmdb));
        Assert.Null(await partial.GetConfigurationAsync(MetadataProvider.Omdb));
        Assert.Null(await partial.GetConfigurationAsync(MetadataProvider.Kinopoisk));
    }

    [Fact]
    public async Task ProviderKeys_AreIsolated()
    {
        var credentials = new InMemoryCredentialStore();
        credentials.SetInitial(TmdbSettings.Key, "personal-tmdb-only");
        var embedded = StubBuiltInKeys.ForAll();
        var sut = new AppSettingsMetadataConfigurationProvider(credentials, embedded);

        var tmdb = await sut.GetConfigurationAsync(MetadataProvider.Tmdb);
        var omdb = await sut.GetConfigurationAsync(MetadataProvider.Omdb);
        var kinopoisk = await sut.GetConfigurationAsync(MetadataProvider.Kinopoisk);

        Assert.NotNull(tmdb);
        Assert.NotNull(omdb);
        Assert.NotNull(kinopoisk);
        Assert.Equal("personal-tmdb-only", tmdb!.ApiKey);
        Assert.Equal(EmbeddedKeyFor(MetadataProvider.Omdb), omdb!.ApiKey);
        Assert.Equal(EmbeddedKeyFor(MetadataProvider.Kinopoisk), kinopoisk!.ApiKey);
        Assert.NotEqual(tmdb.ApiKey, omdb.ApiKey);
        Assert.NotEqual(tmdb.ApiKey, kinopoisk.ApiKey);
        Assert.NotEqual(omdb.ApiKey, kinopoisk.ApiKey);
    }

    [Fact]
    public async Task AniList_IsKeyless_AndNoneReturnsNull()
    {
        var credentials = new InMemoryCredentialStore();
        credentials.SetInitial(TmdbSettings.Key, "ignored-for-anilist");
        var embedded = StubBuiltInKeys.ForAll();
        var sut = new AppSettingsMetadataConfigurationProvider(credentials, embedded);

        var aniList = await sut.GetConfigurationAsync(MetadataProvider.Anilist);
        Assert.NotNull(aniList);
        Assert.Equal(ExpectedBaseUri(MetadataProvider.Anilist), aniList!.ApiBaseUri);
        Assert.Equal(string.Empty, aniList.ApiKey);
        Assert.Null(await sut.GetConfigurationAsync(MetadataProvider.None));
    }

    [Fact]
    public async Task LegacyBeta1Settings_AreIgnoredForPrecedence_AndLeftUnmodified()
    {
        using var dir = new TempDirectory();
        var settingsPath = dir.Combine("settings.json");
        const string beta1Settings =
            "{\"metadata.language\":\"ru-RU\",\"metadata.sourceMode\":\"combined\"," +
            "\"metadata.providerOrder\":[\"tmdb\",\"omdb\",\"kinopoisk\"]," +
            "\"metadata.apiKeyMode\":\"custom\"," +
            "\"metadata.apiKey.tmdb\":\"not-a-valid-dpapi-blob\"," +
            "\"metadata.apiKey.legacyMarker\":\"keep-me\"}";
        File.WriteAllText(settingsPath, beta1Settings, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        var before = File.ReadAllBytes(settingsPath);

        var store = new JsonAppSettingsStore(settingsPath);
        var credentials = new DpapiCredentialStore(store);
        var sut = new AppSettingsMetadataConfigurationProvider(credentials, new EmbeddedMetadataKeyProvider());

        foreach (var provider in KeyedProviders)
        {
            var config = await sut.GetConfigurationAsync(provider);
            Assert.NotNull(config);
            Assert.False(string.IsNullOrWhiteSpace(config!.ApiKey),
                $"Embedded fallback missing for {provider} despite legacy custom mode.");
        }

        var after = File.ReadAllBytes(settingsPath);
        Assert.True(before.AsSpan().SequenceEqual(after), "Provider resolution must not modify legacy settings.json.");
        var text = Encoding.UTF8.GetString(after);
        Assert.True(text.Contains("\"metadata.apiKeyMode\":\"custom\"", StringComparison.Ordinal),
            "Legacy metadata.apiKeyMode must remain untouched.");
    }

    [Fact]
    public async Task PersonalKey_IsStoredEncrypted_ReReadAfterRestart_AndFallsBackAfterDelete()
    {
        using var dir = new TempDirectory();
        var settingsPath = dir.Combine("settings.json");

        var store = new JsonAppSettingsStore(settingsPath);
        var credentials = new DpapiCredentialStore(store);
        await credentials.SetSecretAsync(TmdbSettings.Key, "personal-dpapi-test-key");

        var storedText = File.ReadAllText(settingsPath, Encoding.UTF8);
        Assert.False(storedText.Contains("personal-dpapi-test-key", StringComparison.Ordinal),
            "Personal API key must not be stored in plaintext.");

        var restartedStore = new JsonAppSettingsStore(settingsPath);
        var restartedCredentials = new DpapiCredentialStore(restartedStore);
        var sut = new AppSettingsMetadataConfigurationProvider(restartedCredentials, new EmbeddedMetadataKeyProvider());

        var tmdb = await sut.GetConfigurationAsync(MetadataProvider.Tmdb);
        Assert.NotNull(tmdb);
        Assert.Equal("personal-dpapi-test-key", tmdb!.ApiKey);

        var omdb = await sut.GetConfigurationAsync(MetadataProvider.Omdb);
        Assert.NotNull(omdb);
        Assert.False(string.IsNullOrWhiteSpace(omdb!.ApiKey), "OMDb should use its embedded fallback.");

        await restartedCredentials.RemoveSecretAsync(TmdbSettings.Key);
        var afterDeleteStore = new JsonAppSettingsStore(settingsPath);
        var afterDeleteCredentials = new DpapiCredentialStore(afterDeleteStore);
        var afterDelete = new AppSettingsMetadataConfigurationProvider(afterDeleteCredentials, new EmbeddedMetadataKeyProvider());
        var tmdbAfterDelete = await afterDelete.GetConfigurationAsync(MetadataProvider.Tmdb);
        Assert.NotNull(tmdbAfterDelete);
        Assert.False(string.IsNullOrWhiteSpace(tmdbAfterDelete!.ApiKey), "TMDB should fall back to embedded after delete.");
        Assert.False(string.Equals("personal-dpapi-test-key", tmdbAfterDelete.ApiKey, StringComparison.Ordinal),
            "Deleted personal key must not be returned.");
    }

    [Fact]
    public async Task EmbeddedKeys_AreNeverWrittenToSettings()
    {
        using var dir = new TempDirectory();
        var settingsPath = dir.Combine("settings.json");
        File.WriteAllText(settingsPath, "{\"metadata.language\":\"en-US\",\"metadata.apiKeyMode\":\"builtIn\"}",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        var before = File.ReadAllBytes(settingsPath);

        var store = new JsonAppSettingsStore(settingsPath);
        var sut = new AppSettingsMetadataConfigurationProvider(
            new DpapiCredentialStore(store), new EmbeddedMetadataKeyProvider());

        foreach (var provider in KeyedProviders)
        {
            var config = await sut.GetConfigurationAsync(provider);
            Assert.NotNull(config);
        }

        var after = File.ReadAllBytes(settingsPath);
        Assert.True(before.AsSpan().SequenceEqual(after), "Resolving embedded keys must not write settings.json.");

        var text = Encoding.UTF8.GetString(after);
        var embeddedProvider = new EmbeddedMetadataKeyProvider();
        foreach (var provider in KeyedProviders)
        {
            var key = embeddedProvider.GetApiKey(provider);
            Assert.NotNull(key);
            Assert.False(text.Contains(key!, StringComparison.Ordinal),
                $"Settings file unexpectedly contains the built-in key for {provider}.");
        }

    }

    [Fact]
    public void Security_AssemblyDoesNotEmbedLegacyMetadataKeysResource()
    {
        var resources = typeof(EmbeddedMetadataKeyProvider).Assembly.GetManifestResourceNames();
        Assert.DoesNotContain("TorrServe.Windows.BuiltIn.MetadataKeys.json", resources);
    }

    [Fact]
    public void Security_NoPlaintextKeysInSourceConfigsAssemblyOrReports_WhenLocalPlistProvided()
    {
        var plistKeys = LoadLocalPlistKeys();
        if (plistKeys is null) return;

        var repoRoot = FindRepoRoot();
        Assert.True(repoRoot is not null, "Repository root was not found for plaintext-key scan.");

        foreach (var provider in KeyedProviders)
        {
            var plistKey = PlistKeyFor(provider);
            Assert.True(plistKeys.TryGetValue(plistKey, out var secret) && !string.IsNullOrEmpty(secret),
                $"Plist entry is missing for {provider}.");

            foreach (var file in EnumerateFilesSkipping(repoRoot!, ".git", "bin", "obj", "artifacts", "reports", "publish"))
            {
                var bytes = File.ReadAllBytes(file);
                Assert.False(ContainsSecret(bytes, secret!),
                    $"Plaintext {provider} key found in repository file: {Path.GetRelativePath(repoRoot!, file)}");
            }

            var assemblyPath = typeof(EmbeddedMetadataKeyProvider).Assembly.Location;
            if (!string.IsNullOrEmpty(assemblyPath) && File.Exists(assemblyPath))
            {
                Assert.False(ContainsSecret(File.ReadAllBytes(assemblyPath), secret!),
                    $"Plaintext {provider} key found in compiled assembly.");
            }

            var workspaceRoot = Directory.GetParent(repoRoot!)?.FullName;
            var reportsDir = workspaceRoot is null ? null : Path.Combine(workspaceRoot, "reports");
            if (reportsDir is not null && Directory.Exists(reportsDir))
            {
                foreach (var file in EnumerateFilesSkipping(reportsDir, ".git", "bin", "obj"))
                {
                    if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                        || file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                        || file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                        || file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        continue;
                    Assert.False(ContainsSecret(File.ReadAllBytes(file), secret!),
                        $"Plaintext {provider} key found in report/log file: {Path.GetRelativePath(workspaceRoot!, file)}");
                }
            }
        }
    }

    private static Dictionary<string, string>? LoadLocalPlistKeys()
    {
        var path = Environment.GetEnvironmentVariable(PlistEnv);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var doc = XDocument.Load(path);
        var topDict = doc.Root?.Element("dict");
        if (topDict is null) return null;
        var children = topDict.Elements().ToList();
        for (var i = 0; i + 1 < children.Count; i += 2)
        {
            if (children[i].Name.LocalName != "key" || children[i].Value != "TorrServeMetadataAPIKeys") continue;
            var section = children[i + 1];
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var entries = section.Elements().ToList();
            for (var j = 0; j + 1 < entries.Count; j += 2)
            {
                if (entries[j].Name.LocalName == "key")
                    result[entries[j].Value] = entries[j + 1].Value;
            }
            return result;
        }
        return null;
    }

    private static string? FindRepoRoot()
    {
        var env = Environment.GetEnvironmentVariable(RepoRootEnv);
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return env;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "windows", "TorrServe.Windows.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private static IEnumerable<string> EnumerateFilesSkipping(string root, params string[] skippedDirNames)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var file in Directory.EnumerateFiles(current)) yield return file;
            foreach (var sub in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(sub);
                if (skippedDirNames.Any(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase))) continue;
                stack.Push(sub);
            }
        }
    }

    private static bool ContainsSecret(byte[] haystack, string secret)
    {
        if (haystack.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) >= 0) return true;
        return haystack.AsSpan().IndexOf(Encoding.Unicode.GetBytes(secret)) >= 0;
    }

    private sealed class InMemoryCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);

        public void SetInitial(string key, string value) => _secrets[key] = value;

        public ValueTask<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<string?>(_secrets.TryGetValue(key, out var value) ? value : null);
        }

        public ValueTask SetSecretAsync(string key, string secret, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _secrets[key] = secret;
            return default;
        }

        public ValueTask RemoveSecretAsync(string key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _secrets.Remove(key);
            return default;
        }
    }

    private sealed class StubBuiltInKeys : IBuiltInMetadataKeys
    {
        private readonly Dictionary<MetadataProvider, string> _keys = new();

        public StubBuiltInKeys(params (MetadataProvider Provider, string? Key)[] entries)
        {
            foreach (var (provider, key) in entries)
            {
                if (!string.IsNullOrWhiteSpace(key)) _keys[provider] = key!;
            }
        }

        public int GetApiKeyCalls { get; private set; }

        public static StubBuiltInKeys ForAll() => new(
            (MetadataProvider.Tmdb, EmbeddedKeyFor(MetadataProvider.Tmdb)),
            (MetadataProvider.Omdb, EmbeddedKeyFor(MetadataProvider.Omdb)),
            (MetadataProvider.Kinopoisk, EmbeddedKeyFor(MetadataProvider.Kinopoisk)));

        public string? GetApiKey(MetadataProvider provider)
        {
            GetApiKeyCalls++;
            return _keys.TryGetValue(provider, out var key) ? key : null;
        }

        public bool HasApiKey(MetadataProvider provider) => _keys.ContainsKey(provider);
    }
}
