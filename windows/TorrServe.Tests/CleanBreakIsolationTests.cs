using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using TorrServe.Core.Models;
using TorrServe.Windows.Services;
using TorrServe.Windows.Settings;
using TorrServe.Windows.Storage;
using Xunit;

namespace TorrServe.Tests;

[Collection("StoragePathsEnvironment")]
public sealed class CleanBreakIsolationTests
{
    private sealed record FileSnapshot(string Path, bool Exists, long Length, string? Sha256, long LastWriteUtcTicks);

    private static EnvVarScope CleanEnvironment() => new(
        StoragePaths.DataRootEnvironmentVariable,
        StoragePaths.SettingsPathEnvironmentVariable,
        StoragePaths.LibraryDirectoryEnvironmentVariable,
        StoragePaths.TranslationCachePathEnvironmentVariable);

    private static FileSnapshot Snapshot(string path)
    {
        if (!File.Exists(path)) return new FileSnapshot(path, false, 0, null, 0);
        var info = new FileInfo(path);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        return new FileSnapshot(path, true, info.Length, hash, info.LastWriteTimeUtc.Ticks);
    }

    private static void WriteSentinel(string path, string content, DateTime lastWriteUtc)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
    }

    private static string[] RelativeFiles(string root)
    {
        return Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : Array.Empty<string>();
    }

    [Fact]
    public async Task FreshStore_WritesOnlyNewRoot_AndLeavesSyntheticLegacySentinelsUntouched()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        var fakeLocal = dir.Combine("LocalAppData");
        var legacySettingsDir = Path.Combine(fakeLocal, "TorrServe");
        var legacyDataDir = Path.Combine(fakeLocal, "TorrServe Silicon", "TorrServer");
        var legacySettingsSentinel = Path.Combine(legacySettingsDir, "settings.json");
        var legacyDataSentinel = Path.Combine(legacyDataDir, "Library", "offline-history.json");
        var stamp = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        WriteSentinel(legacySettingsSentinel, "{\"legacy\":true}", stamp);
        WriteSentinel(legacyDataSentinel, "[{\"legacy\":true}]", stamp);
        var oldSettingsBefore = Snapshot(legacySettingsSentinel);
        var oldDataBefore = Snapshot(legacyDataSentinel);
        var oldSettingsFilesBefore = RelativeFiles(legacySettingsDir);
        var oldDataFilesBefore = RelativeFiles(legacyDataDir);

        var layout = StoragePaths.Resolve(fakeLocal);
        Assert.False(Directory.Exists(layout.RootDirectory));
        env.Set(StoragePaths.DataRootEnvironmentVariable, layout.RootDirectory);

        var store = new JsonAppSettingsStore();
        Assert.Equal(layout.SettingsFilePath, store.StoragePath);
        Assert.True(Directory.Exists(layout.RootDirectory));
        Assert.Null(await store.GetAsync<string>("AppLanguage"));
        await store.SetAsync("AppLanguage", "ru-RU");
        Assert.Equal("ru-RU", await store.GetAsync<string>("AppLanguage"));
        Assert.True(File.Exists(layout.SettingsFilePath));
        Assert.False(File.Exists(Path.Combine(legacySettingsDir, "settings.json.tmp")));

        var translationCache = new OverviewTranslationCacheStore();
        await translationCache.SaveAsync(MetadataProvider.Tmdb, "123", "Source", "Translation");
        Assert.True(File.Exists(layout.TranslationCacheFile));

        Assert.Equal(oldSettingsBefore, Snapshot(legacySettingsSentinel));
        Assert.Equal(oldDataBefore, Snapshot(legacyDataSentinel));
        Assert.Equal(oldSettingsFilesBefore, RelativeFiles(legacySettingsDir));
        Assert.Equal(oldDataFilesBefore, RelativeFiles(legacyDataDir));
    }

    [Fact]
    public async Task CorruptSettingsAtNewPath_QuarantinesThere_AndLeavesLegacySentinelsUntouched()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        var fakeLocal = dir.Combine("LocalAppData");
        var legacySettingsSentinel = Path.Combine(fakeLocal, "TorrServe", "settings.json");
        var legacyDataSentinel = Path.Combine(fakeLocal, "TorrServe Silicon", "TorrServer", "sentinel.bin");
        var stamp = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        WriteSentinel(legacySettingsSentinel, "{\"old\":\"keep\"}", stamp);
        WriteSentinel(legacyDataSentinel, "keep", stamp);
        var oldSettingsBefore = Snapshot(legacySettingsSentinel);
        var oldDataBefore = Snapshot(legacyDataSentinel);

        var layout = StoragePaths.Resolve(fakeLocal);
        env.Set(StoragePaths.DataRootEnvironmentVariable, layout.RootDirectory);
        Directory.CreateDirectory(layout.RootDirectory);
        const string corrupt = "{ not valid json";
        File.WriteAllText(layout.SettingsFilePath, corrupt, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var store = new JsonAppSettingsStore();
        await Assert.ThrowsAsync<JsonException>(async () => await store.SetAsync("Probe", "value"));

        Assert.False(File.Exists(layout.SettingsFilePath));
        var quarantined = Directory.GetFiles(layout.RootDirectory, "settings.json.corrupt-*");
        Assert.Single(quarantined);
        Assert.Equal(corrupt, File.ReadAllText(quarantined[0]));
        Assert.Equal(oldSettingsBefore, Snapshot(legacySettingsSentinel));
        Assert.Equal(oldDataBefore, Snapshot(legacyDataSentinel));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(legacySettingsSentinel)!, "settings.json.corrupt-*"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(legacyDataSentinel)!, "*corrupt*"));
    }
}
