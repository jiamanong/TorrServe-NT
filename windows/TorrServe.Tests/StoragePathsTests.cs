using System;
using System.Collections.Generic;
using System.IO;
using TorrServe.Windows.Composition;
using TorrServe.Windows.Storage;
using Xunit;

namespace TorrServe.Tests;

[CollectionDefinition("StoragePathsEnvironment", DisableParallelization = true)]
public sealed class StoragePathsEnvironmentCollection
{
}

internal sealed class EnvVarScope : IDisposable
{
    private readonly Dictionary<string, string?> _previous = new(StringComparer.OrdinalIgnoreCase);

    public EnvVarScope(params string[] names)
    {
        foreach (var name in names)
        {
            _previous[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    public void Set(string name, string? value)
    {
        if (!_previous.ContainsKey(name)) _previous[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Clear(string name) => Set(name, null);

    public void Dispose()
    {
        foreach (var pair in _previous)
        {
            Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }
}

[Collection("StoragePathsEnvironment")]
public sealed class StoragePathsTests
{
    private static EnvVarScope CleanEnvironment() => new(
        StoragePaths.DataRootEnvironmentVariable,
        StoragePaths.SettingsPathEnvironmentVariable,
        StoragePaths.LibraryDirectoryEnvironmentVariable,
        StoragePaths.TranslationCachePathEnvironmentVariable);

    [Fact]
    public void Resolve_BuildsCleanBreakLayoutUnderNewRoot()
    {
        var fakeLocal = Path.Combine(Path.GetTempPath(), "TorrServe.Tests", "FakeLocalAppData", Guid.NewGuid().ToString("N"));
        var layout = StoragePaths.Resolve(fakeLocal);

        var root = Path.Combine(Path.GetFullPath(fakeLocal), "TorrServe NT");
        Assert.Equal(root, layout.RootDirectory);
        Assert.Equal(Path.Combine(root, "settings.json"), layout.SettingsFilePath);
        Assert.Equal(Path.Combine(root, "TorrServer"), layout.TorrServerRoot);
        Assert.Equal(Path.Combine(root, "TorrServer", "Versions"), layout.VersionsDirectory);
        Assert.Equal(Path.Combine(root, "TorrServer", "Library"), layout.LibraryDirectory);
        Assert.Equal(Path.Combine(root, "TorrServer", "Library", "Downloads"), layout.DownloadsDirectory);
        Assert.Equal(Path.Combine(root, "TorrServer", "Library", "Cache"), layout.CacheDirectory);
        Assert.Equal(Path.Combine(root, "TorrServer", "Diagnostics"), layout.DiagnosticsDirectory);
        Assert.Equal(Path.Combine(root, "TorrServer", "Diagnostics", "backend.jsonl"), layout.BackendLogFile);
        Assert.Equal(Path.Combine(root, "TorrServer", "Library", "Cache", "overview-translations.json"), layout.TranslationCacheFile);
        Assert.Equal(Path.Combine(root, "Updates"), layout.UpdatesDirectory);
        Assert.Equal(Path.Combine(root, "TorrServer", "Library", "offline-queue.json"), layout.LibraryFile("offline-queue.json"));
    }

    [Fact]
    public void Resolve_DoesNotReturnLegacyStorageRoots()
    {
        var fakeLocal = Path.Combine(Path.GetTempPath(), "TorrServe.Tests", "FakeLocalAppData", Guid.NewGuid().ToString("N"));
        var layout = StoragePaths.Resolve(fakeLocal);
        var paths = new[]
        {
            layout.RootDirectory,
            layout.SettingsFilePath,
            layout.TorrServerRoot,
            layout.VersionsDirectory,
            layout.LibraryDirectory,
            layout.DownloadsDirectory,
            layout.CacheDirectory,
            layout.DiagnosticsDirectory,
            layout.BackendLogFile,
            layout.TranslationCacheFile,
            layout.UpdatesDirectory,
        };
        var oldSettingsRoot = Path.GetFullPath(Path.Combine(fakeLocal, "TorrServe"));
        var oldDataRoot = Path.GetFullPath(Path.Combine(fakeLocal, "TorrServe Silicon"));
        var separator = Path.DirectorySeparatorChar;

        foreach (var path in paths)
        {
            Assert.False(path.StartsWith(oldSettingsRoot + separator, StringComparison.OrdinalIgnoreCase), path);
            Assert.False(path.StartsWith(oldDataRoot + separator, StringComparison.OrdinalIgnoreCase), path);
            Assert.NotEqual(oldSettingsRoot, path);
            Assert.NotEqual(oldDataRoot, path);
        }
    }

    [Fact]
    public void Resolve_IgnoresProcessEnvironmentOverrides()
    {
        using var env = CleanEnvironment();
        var fakeLocal = Path.Combine(Path.GetTempPath(), "TorrServe.Tests", "FakeLocalAppData", Guid.NewGuid().ToString("N"));
        env.Set(StoragePaths.DataRootEnvironmentVariable, Path.Combine(Path.GetTempPath(), "override-root"));
        env.Set(StoragePaths.SettingsPathEnvironmentVariable, Path.Combine(Path.GetTempPath(), "override-settings.json"));
        env.Set(StoragePaths.LibraryDirectoryEnvironmentVariable, Path.Combine(Path.GetTempPath(), "override-library"));
        env.Set(StoragePaths.TranslationCachePathEnvironmentVariable, Path.Combine(Path.GetTempPath(), "override-cache.json"));

        var layout = StoragePaths.Resolve(fakeLocal);

        Assert.Equal(Path.Combine(Path.GetFullPath(fakeLocal), "TorrServe NT"), layout.RootDirectory);
        Assert.Equal(Path.Combine(layout.RootDirectory, "settings.json"), layout.SettingsFilePath);
        Assert.Equal(Path.Combine(layout.RootDirectory, "TorrServer", "Library"), layout.LibraryDirectory);
    }

    [Fact]
    public void DataRootOverride_ReplacesRootAndAllDerivedPaths()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        var overrideRoot = dir.Combine("Isolated Root");
        env.Set(StoragePaths.DataRootEnvironmentVariable, overrideRoot);

        Assert.Equal(Path.GetFullPath(overrideRoot), StoragePaths.RootDirectory);
        Assert.Equal(Path.Combine(overrideRoot, "settings.json"), StoragePaths.SettingsFilePath);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer"), StoragePaths.TorrServerRoot);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer", "Versions"), StoragePaths.VersionsDirectory);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer", "Library"), StoragePaths.LibraryDirectory);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer", "Library", "Downloads"), StoragePaths.DownloadsDirectory);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer", "Library", "Cache"), StoragePaths.CacheDirectory);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer", "Diagnostics"), StoragePaths.DiagnosticsDirectory);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer", "Diagnostics", "backend.jsonl"), StoragePaths.BackendLogFile);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer", "Library", "Cache", "overview-translations.json"), StoragePaths.TranslationCacheFile);
    }

    [Fact]
    public void IndividualOverrides_TakePrecedenceOverDataRoot()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        var overrideRoot = dir.Combine("root");
        var settingsPath = dir.Combine("custom", "settings.json");
        var libraryDir = dir.Combine("custom-library");
        var translationPath = dir.Combine("custom-cache", "translations.json");
        env.Set(StoragePaths.DataRootEnvironmentVariable, overrideRoot);
        env.Set(StoragePaths.SettingsPathEnvironmentVariable, settingsPath);
        env.Set(StoragePaths.LibraryDirectoryEnvironmentVariable, libraryDir);
        env.Set(StoragePaths.TranslationCachePathEnvironmentVariable, translationPath);

        Assert.Equal(Path.GetFullPath(settingsPath), StoragePaths.SettingsFilePath);
        Assert.Equal(Path.GetFullPath(libraryDir), StoragePaths.LibraryDirectory);
        Assert.Equal(Path.Combine(libraryDir, "Downloads"), StoragePaths.DownloadsDirectory);
        Assert.Equal(Path.Combine(libraryDir, "Cache"), StoragePaths.CacheDirectory);
        Assert.Equal(Path.Combine(libraryDir, "library-metadata.json"), StoragePaths.LibraryFile("library-metadata.json"));
        Assert.Equal(Path.GetFullPath(translationPath), StoragePaths.TranslationCacheFile);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer"), StoragePaths.TorrServerRoot);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer", "Diagnostics"), StoragePaths.DiagnosticsDirectory);
        Assert.Equal(Path.Combine(overrideRoot, "TorrServer", "Versions"), StoragePaths.VersionsDirectory);
    }

    [Fact]
    public void DefaultsWithoutOverrides_UseLocalApplicationDataCleanBreakRoot()
    {
        using var env = CleanEnvironment();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) local = Environment.GetEnvironmentVariable("LOCALAPPDATA")!;
        var expectedRoot = Path.Combine(Path.GetFullPath(local), "TorrServe NT");

        Assert.Equal(expectedRoot, StoragePaths.RootDirectory);
        Assert.Equal(Path.Combine(expectedRoot, "settings.json"), StoragePaths.SettingsFilePath);
        Assert.Equal(Path.Combine(expectedRoot, "TorrServer", "Library"), StoragePaths.LibraryDirectory);
        Assert.Equal(Path.Combine(expectedRoot, "TorrServer", "Library", "Downloads"), StoragePaths.DownloadsDirectory);
    }

    [Fact]
    public void AppServices_GetAppDataFilePath_UsesCleanBreakLibraryRoot()
    {
        using var env = CleanEnvironment();
        using var dir = new TempDirectory();
        env.Set(StoragePaths.DataRootEnvironmentVariable, dir.Combine("root"));

        foreach (var fileName in new[]
                 {
                     "library-metadata.json",
                     "metadata-cache.json",
                     "offline-queue.json",
                     "offline-checkpoint.json",
                     "offline-history.json",
                 })
        {
            Assert.Equal(
                Path.Combine(dir.Path, "root", "TorrServer", "Library", fileName),
                AppServices.GetAppDataFilePath(fileName));
        }
    }
}
