using System;

namespace TorrServe.Windows.Storage;

/// <summary>
/// Single source of truth for app-owned paths under the Beta 4 Clean Break
/// root <c>%LOCALAPPDATA%\TorrServe NT</c>. Legacy Beta 1/2/3 roots are never
/// read, created, deleted or used as fallbacks. Directory creation stays with
/// the owning writer; only the settings-store constructor creates its parent.
/// </summary>
internal static class StoragePaths
{
    public const string AppFolderName = "TorrServe NT";
    public const string DataRootEnvironmentVariable = "TORRSERVE_DATA_ROOT";
    public const string SettingsPathEnvironmentVariable = "TORRSERVE_SETTINGS_PATH";
    public const string LibraryDirectoryEnvironmentVariable = "TORRSERVE_LIBRARY_DIR";
    public const string TranslationCachePathEnvironmentVariable = "TORRSERVE_TRANSLATION_CACHE_PATH";

    private const string TorrServerFolderName = "TorrServer";
    private const string VersionsFolderName = "Versions";
    private const string LibraryFolderName = "Library";
    private const string DownloadsFolderName = "Downloads";
    private const string CacheFolderName = "Cache";
    private const string DiagnosticsFolderName = "Diagnostics";
    private const string UpdatesFolderName = "Updates";
    private const string ImagesFolderName = "Images";
    private const string LogsFolderName = "Logs";
    private const string SettingsFileName = "settings.json";
    private const string TranslationCacheFileName = "overview-translations.json";
    private const string BackendLogFileName = "backend.jsonl";

    public static string RootDirectory
    {
        get
        {
            var overrideRoot = Environment.GetEnvironmentVariable(DataRootEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(overrideRoot)) return Path.GetFullPath(overrideRoot.Trim());
            return Resolve(GetLocalApplicationData()).RootDirectory;
        }
    }

    public static string SettingsFilePath
    {
        get
        {
            var probePath = Environment.GetEnvironmentVariable(SettingsPathEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(probePath)) return Path.GetFullPath(probePath.Trim());
            return Path.Combine(RootDirectory, SettingsFileName);
        }
    }

    public static string TorrServerRoot => Path.Combine(RootDirectory, TorrServerFolderName);

    public static string VersionsDirectory => Path.Combine(TorrServerRoot, VersionsFolderName);

    public static string LibraryDirectory
    {
        get
        {
            var probeDir = Environment.GetEnvironmentVariable(LibraryDirectoryEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(probeDir)) return Path.GetFullPath(probeDir.Trim());
            return Path.Combine(TorrServerRoot, LibraryFolderName);
        }
    }

    public static string DownloadsDirectory => Path.Combine(LibraryDirectory, DownloadsFolderName);

    public static string CacheDirectory => Path.Combine(LibraryDirectory, CacheFolderName);

    /// <summary>PM-043: app-owned poster/image disk cache root.</summary>
    public static string ImagesCacheDirectory => Path.Combine(CacheDirectory, ImagesFolderName);

    /// <summary>PM-016: app-owned rolling backend log directory.</summary>
    public static string LogsDirectory => Path.Combine(RootDirectory, LogsFolderName);

    public static string DiagnosticsDirectory => Path.Combine(TorrServerRoot, DiagnosticsFolderName);

    /// <summary>
    /// R-25 / PM-006: staged app updates, backups and apply journals live
    /// outside the running install directory under the Clean Break root.
    /// </summary>
    public static string UpdatesDirectory => Path.Combine(RootDirectory, UpdatesFolderName);

    public static string BackendLogFile => Path.Combine(DiagnosticsDirectory, BackendLogFileName);

    public static string TranslationCacheFile
    {
        get
        {
            var probePath = Environment.GetEnvironmentVariable(TranslationCachePathEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(probePath)) return Path.GetFullPath(probePath.Trim());
            return Path.Combine(CacheDirectory, TranslationCacheFileName);
        }
    }

    public static string LibraryFile(string fileName)
        => Path.Combine(LibraryDirectory, fileName);

    /// <summary>
    /// Pure base-path overload for tests: derives the Clean Break layout from
    /// a supplied LocalApplicationData directory without reading process
    /// environment overrides or touching the file system.
    /// </summary>
    public static StorageLayout Resolve(string localAppData)
    {
        if (string.IsNullOrWhiteSpace(localAppData))
            throw new ArgumentException("A LocalApplicationData path is required.", nameof(localAppData));

        var root = Path.Combine(Path.GetFullPath(localAppData), AppFolderName);
        var torrServer = Path.Combine(root, TorrServerFolderName);
        var library = Path.Combine(torrServer, LibraryFolderName);
        var cache = Path.Combine(library, CacheFolderName);
        var diagnostics = Path.Combine(torrServer, DiagnosticsFolderName);
        return new StorageLayout(
            RootDirectory: root,
            SettingsFilePath: Path.Combine(root, SettingsFileName),
            TorrServerRoot: torrServer,
            VersionsDirectory: Path.Combine(torrServer, VersionsFolderName),
            LibraryDirectory: library,
            DownloadsDirectory: Path.Combine(library, DownloadsFolderName),
            CacheDirectory: cache,
            DiagnosticsDirectory: diagnostics,
            BackendLogFile: Path.Combine(diagnostics, BackendLogFileName),
            TranslationCacheFile: Path.Combine(cache, TranslationCacheFileName),
            UpdatesDirectory: Path.Combine(root, UpdatesFolderName),
            ImagesCacheDirectory: Path.Combine(cache, ImagesFolderName),
            LogsDirectory: Path.Combine(root, LogsFolderName));
    }

    private static string GetLocalApplicationData()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local)) return local;
        var envLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(envLocal)) return envLocal.Trim();
        throw new InvalidOperationException("LocalApplicationData could not be resolved; refusing to use a relative storage path.");
    }
}

internal sealed record StorageLayout(
    string RootDirectory,
    string SettingsFilePath,
    string TorrServerRoot,
    string VersionsDirectory,
    string LibraryDirectory,
    string DownloadsDirectory,
    string CacheDirectory,
    string DiagnosticsDirectory,
    string BackendLogFile,
    string TranslationCacheFile,
    string UpdatesDirectory,
    string ImagesCacheDirectory,
    string LogsDirectory)
{
    public string LibraryFile(string fileName) => Path.Combine(LibraryDirectory, fileName);
}
