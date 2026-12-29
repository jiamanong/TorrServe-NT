using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using TorrServe.Core.Services.BackendLog;
using TorrServe.Windows.Composition;
using TorrServe.Windows.Storage;
using Xunit;

namespace TorrServe.Tests;

public sealed class BackendLogTests
{
    private sealed class FaultyFileSystem : IBackendLogFileSystem
    {
        private readonly PhysicalBackendLogFileSystem _inner = new();
        public volatile bool ThrowOnCreateDirectory;
        public volatile bool ThrowOnOpenAppend;
        public volatile bool ThrowOnWrite;
        public volatile bool ThrowOnMove;

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);

        public void CreateDirectory(string path)
        {
            if (ThrowOnCreateDirectory) throw new UnauthorizedAccessException("Access to the log directory was denied.");
            _inner.CreateDirectory(path);
        }

        public bool FileExists(string path) => _inner.FileExists(path);

        public long GetFileLength(string path) => _inner.GetFileLength(path);

        public IEnumerable<string> EnumerateFiles(string directory) => _inner.EnumerateFiles(directory);

        public Stream OpenAppend(string path)
        {
            if (ThrowOnOpenAppend) throw new UnauthorizedAccessException("Access to the log file was denied.");
            var stream = _inner.OpenAppend(path);
            return new FaultyStream(stream, () => ThrowOnWrite);
        }

        public void MoveFile(string sourcePath, string destinationPath, bool overwrite)
        {
            if (ThrowOnMove) throw new IOException("The log rotation move failed.");
            _inner.MoveFile(sourcePath, destinationPath, overwrite);
        }

        public void DeleteFile(string path) => _inner.DeleteFile(path);
    }

    private sealed class FaultyStream : Stream
    {
        private readonly Stream _inner;
        private readonly Func<bool> _throwOnWrite;

        public FaultyStream(Stream inner, Func<bool> throwOnWrite)
        {
            _inner = inner;
            _throwOnWrite = throwOnWrite;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override void Flush()
        {
            if (_throwOnWrite()) throw new IOException("There is not enough space on the disk.");
            _inner.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_throwOnWrite()) throw new IOException("There is not enough space on the disk.");
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_throwOnWrite()) throw new IOException("There is not enough space on the disk.");
            _inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_throwOnWrite()) throw new IOException("There is not enough space on the disk.");
            return _inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_throwOnWrite()) throw new IOException("There is not enough space on the disk.");
            return _inner.WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static BackendLogOptions Options(
        string directory,
        int maxFileBytes = 4096,
        int maxArchiveFiles = 3,
        BackendLogLevel minimumLevel = BackendLogLevel.Trace,
        int queueCapacity = 1024)
        => new()
        {
            DirectoryPath = directory,
            MaxFileBytes = maxFileBytes,
            MaxArchiveFiles = maxArchiveFiles,
            MinimumLevel = minimumLevel,
            MaxTextLength = 1000,
            QueueCapacity = queueCapacity,
            FlushTimeout = TimeSpan.FromSeconds(3),
        };

    private static string[] LogFiles(string directory)
        => Directory.Exists(directory)
            ? Directory.GetFiles(directory).Select(p => Path.GetFileName(p) ?? string.Empty).OrderBy(n => n, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

    [Fact]
    public async Task Write_CreatesLogsDirectoryAndFirstFile_WithHumanReadableFormat()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        await using var logger = new RollingBackendLogger(Options(directory));

        logger.Information("App", "startup version=1.0.0-beta.4");
        logger.Warning("TorrServerProcessManager", "start failed error=Win32Exception", new InvalidOperationException("process could not start"));
        await logger.FlushAsync();

        Assert.True(Directory.Exists(directory));
        var files = LogFiles(directory);
        Assert.Equal(["backend.log"], files);
        var text = await File.ReadAllTextAsync(Path.Combine(directory, "backend.log"));
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length >= 3, text);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z \[Information\] \[App\] startup version=1\.0\.0-beta\.4$", lines[0]);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z \[Warning\] \[TorrServerProcessManager\] start failed error=Win32Exception$", lines[1]);
        Assert.Contains("System.InvalidOperationException: process could not start", text);
        Assert.All(files, f => Assert.False(f.EndsWith(".tmp", StringComparison.Ordinal), f));
    }

    [Fact]
    public async Task Levels_RespectMinimumLevel()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        await using var logger = new RollingBackendLogger(Options(directory, minimumLevel: BackendLogLevel.Warning));

        Assert.False(logger.IsEnabled(BackendLogLevel.Debug));
        Assert.True(logger.IsEnabled(BackendLogLevel.Warning));
        logger.Debug("Test", "debug-secret-message");
        logger.Information("Test", "info-secret-message");
        logger.Warning("Test", "warning-visible");
        await logger.FlushAsync();

        var text = await File.ReadAllTextAsync(Path.Combine(directory, "backend.log"));
        Assert.DoesNotContain("debug-secret-message", text);
        Assert.DoesNotContain("info-secret-message", text);
        Assert.Contains("[Warning] [Test] warning-visible", text);
    }

    [Fact]
    public async Task Rotation_RollsArchivesInOrder_AndEnforcesArchiveCount()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        await using var logger = new RollingBackendLogger(Options(directory, maxFileBytes: 220, maxArchiveFiles: 3));

        for (var i = 0; i < 30; i++)
            logger.Information("Rotation", $"msg-{i:000}");

        await logger.FlushAsync();

        var files = LogFiles(directory);
        Assert.Contains("backend.log", files);
        Assert.Contains("backend.1.log", files);
        Assert.Contains("backend.2.log", files);
        Assert.Contains("backend.3.log", files);
        Assert.DoesNotContain("backend.4.log", files);
        Assert.DoesNotContain("backend.5.log", files);
        Assert.All(files, f => Assert.DoesNotContain(".tmp", f));

        foreach (var file in files)
        {
            var path = Path.Combine(directory, file);
            Assert.InRange(new FileInfo(path).Length, 1, 220);
            var content = await File.ReadAllTextAsync(path);
            foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z \[Information\] \[Rotation\] msg-\d{3}$", line);
        }

        int MaxMessage(string file)
        {
            var content = File.ReadAllText(Path.Combine(directory, file));
            return Regex.Matches(content, @"msg-(\d{3})").Select(m => int.Parse(m.Groups[1].Value)).Max();
        }

        Assert.True(MaxMessage("backend.log") > MaxMessage("backend.1.log"));
        Assert.True(MaxMessage("backend.1.log") > MaxMessage("backend.2.log"));
        Assert.True(MaxMessage("backend.2.log") > MaxMessage("backend.3.log"));
    }

    [Fact]
    public async Task ArchiveCountLimit_IsStrictAndRecoveryRemovesExtraOwnArchives()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        Directory.CreateDirectory(directory);
        var extraArchive = Path.Combine(directory, "backend.7.log");
        await File.WriteAllTextAsync(extraArchive, "old extra archive");
        await using var logger = new RollingBackendLogger(Options(directory, maxFileBytes: 220, maxArchiveFiles: 2));

        for (var i = 0; i < 20; i++)
            logger.Information("Rotation", $"entry-{i:000}");
        await logger.FlushAsync();

        var files = LogFiles(directory);
        Assert.DoesNotContain("backend.7.log", files);
        Assert.DoesNotContain("backend.3.log", files);
        Assert.True(files.Length <= 3, string.Join(", ", files));
        Assert.All(files, f => Assert.True(new FileInfo(Path.Combine(directory, f)).Length <= 220));
    }

    [Fact]
    public async Task Recovery_AfterUnfinishedRotation_CleansOwnTempFilesAndKeepsArchivesAndForeignFiles()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "backend.1.log"), "archived-content");
        await File.WriteAllTextAsync(Path.Combine(directory, "backend.log.tmp"), "partial active");
        await File.WriteAllTextAsync(Path.Combine(directory, "backend.2.log.tmp"), "partial archive");
        await File.WriteAllTextAsync(Path.Combine(directory, "backend.log.rotating"), "partial rotation");
        await File.WriteAllTextAsync(Path.Combine(directory, "notes.txt"), "foreign inside");
        var outsideSentinel = temp.Combine("sentinel.txt");
        await File.WriteAllTextAsync(outsideSentinel, "outside");
        var siblingDirectory = temp.Combine("Logs2");
        Directory.CreateDirectory(siblingDirectory);
        await File.WriteAllTextAsync(Path.Combine(siblingDirectory, "backend.log.tmp"), "sibling temp");

        await using var logger = new RollingBackendLogger(Options(directory));
        logger.Information("Recovery", "after recovery");
        await logger.FlushAsync();

        var files = LogFiles(directory);
        Assert.DoesNotContain("backend.log.tmp", files);
        Assert.DoesNotContain("backend.2.log.tmp", files);
        Assert.DoesNotContain("backend.log.rotating", files);
        Assert.Contains("backend.1.log", files);
        Assert.Contains("backend.log", files);
        Assert.Contains("notes.txt", files);
        Assert.Equal("archived-content", await File.ReadAllTextAsync(Path.Combine(directory, "backend.1.log")));
        Assert.Equal("foreign inside", await File.ReadAllTextAsync(Path.Combine(directory, "notes.txt")));
        Assert.Equal("outside", await File.ReadAllTextAsync(outsideSentinel));
        Assert.Equal("sibling temp", await File.ReadAllTextAsync(Path.Combine(siblingDirectory, "backend.log.tmp")));
        var active = await File.ReadAllTextAsync(Path.Combine(directory, "backend.log"));
        Assert.Contains("after recovery", active);
        Assert.DoesNotContain("archived-content", active);
    }

    [Fact]
    public async Task CorruptArchive_DoesNotBreakStartupOrRotation()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        Directory.CreateDirectory(directory);
        var archivePath = Path.Combine(directory, "backend.1.log");
        var corruptBytes = new byte[] { 0x00, 0xFF, 0x13, 0x37, 0x0A, 0x00, 0xFE };
        await File.WriteAllBytesAsync(archivePath, corruptBytes);
        await using var logger = new RollingBackendLogger(Options(directory, maxFileBytes: 220, maxArchiveFiles: 2));

        for (var i = 0; i < 8; i++)
            logger.Information("CorruptArchive", $"entry-{i:000}");
        await logger.FlushAsync();

        var files = LogFiles(directory);
        Assert.Contains("backend.log", files);
        Assert.Contains("backend.1.log", files);
        Assert.DoesNotContain("backend.3.log", files);
        Assert.All(files, f => Assert.True(new FileInfo(Path.Combine(directory, f)).Length <= 220));
        var active = await File.ReadAllTextAsync(Path.Combine(directory, "backend.log"));
        Assert.Contains("entry-007", active);
    }

    [Fact]
    public async Task ConcurrentWrites_AreSerializedIntoCompleteEntries()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        await using var logger = new RollingBackendLogger(Options(directory, maxFileBytes: 64 * 1024, maxArchiveFiles: 2, queueCapacity: 2048));

        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 50; i++)
                logger.Information($"Worker{worker}", $"entry-{worker}-{i}");
        }));
        await Task.WhenAll(tasks);
        await logger.FlushAsync();

        var content = await File.ReadAllTextAsync(Path.Combine(directory, "backend.log"));
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(400, lines.Length);
        Assert.All(lines, line => Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z \[Information\] \[Worker[0-7]\] entry-[0-7]-\d+$", line));
        var entries = lines.Select(l => l[(l.IndexOf("entry-", StringComparison.Ordinal))..]).ToHashSet();
        Assert.Equal(400, entries.Count);
        Assert.True(new FileInfo(Path.Combine(directory, "backend.log")).Length <= 64 * 1024);
    }

    [Fact]
    public async Task RotationMoveFailure_PreservesActiveLog_AndNextWriteRecovers()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        var fs = new FaultyFileSystem();
        await using var logger = new RollingBackendLogger(Options(directory, maxFileBytes: 220, maxArchiveFiles: 2), fs);

        for (var i = 0; i < 3; i++) logger.Information("Rotate", $"before-{i}");
        await logger.FlushAsync();
        var activePath = Path.Combine(directory, "backend.log");
        var before = await File.ReadAllTextAsync(activePath);
        Assert.Contains("before-0", before);
        Assert.Contains("before-2", before);

        fs.ThrowOnMove = true;
        logger.Information("Rotate", "dropped-during-failed-rotation");
        await logger.FlushAsync();

        Assert.True(File.Exists(activePath));
        Assert.Equal(before, await File.ReadAllTextAsync(activePath));
        Assert.DoesNotContain("dropped-during-failed-rotation", await File.ReadAllTextAsync(activePath));

        fs.ThrowOnMove = false;
        logger.Information("Rotate", "after-recovery");
        await logger.FlushAsync();

        Assert.Contains("before-0", await File.ReadAllTextAsync(Path.Combine(directory, "backend.1.log")));
        Assert.Contains("after-recovery", await File.ReadAllTextAsync(activePath));
    }

    [Fact]
    public async Task AccessDenied_IsContained_AndWriterContinuesWhenAccessReturns()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        var fs = new FaultyFileSystem { ThrowOnCreateDirectory = true };
        await using var logger = new RollingBackendLogger(Options(directory), fs);

        logger.Error("Access", "not written while denied");
        await logger.FlushAsync();
        Assert.False(Directory.Exists(directory));

        fs.ThrowOnCreateDirectory = false;
        fs.ThrowOnOpenAppend = true;
        logger.Warning("Access", "not written while open denied");
        await logger.FlushAsync();

        fs.ThrowOnOpenAppend = false;
        logger.Information("Access", "written after access returned");
        await logger.FlushAsync();

        Assert.True(Directory.Exists(directory));
        var text = await File.ReadAllTextAsync(Path.Combine(directory, "backend.log"));
        Assert.Contains("written after access returned", text);
        Assert.DoesNotContain("not written while denied", text);
    }

    [Fact]
    public async Task DiskFullWriteFailure_IsContained_AndWriterRecovers()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        var fs = new FaultyFileSystem { ThrowOnWrite = true };
        await using var logger = new RollingBackendLogger(Options(directory), fs);

        logger.Error("Disk", "lost while disk was full");
        await logger.FlushAsync();

        fs.ThrowOnWrite = false;
        logger.Information("Disk", "written after disk recovered");
        await logger.FlushAsync();

        var text = await File.ReadAllTextAsync(Path.Combine(directory, "backend.log"));
        Assert.Contains("written after disk recovered", text);
        Assert.DoesNotContain("lost while disk was full", text);
    }

    [Fact]
    public async Task Sanitizer_RemovesSecretsTokensCookiesUrlQueriesMagnetsAndUserProfile()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        await using var logger = new RollingBackendLogger(Options(directory));

        logger.Information("Safe", "host=image.tmdb.org error=SocketException elapsedMs=12");
        logger.Warning("Secrets", "GET https://api.themoviedb.org/3/search/movie?api_key=SECRETKEY123&query=private");
        logger.Warning("Secrets", "Authorization: Bearer BEARERTOKEN123");
        logger.Warning("Secrets", "cookie=SESSIONCOOKIE password=hunter2 token=TOKVALUE");
        logger.Warning("Secrets", "{\"client_secret\":\"JSONSECRET\"}");
        logger.Warning("Secrets", "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Private");
        logger.Warning("Secrets", "file C:\\Users\\Alice\\AppData\\Local\\secret.txt");
        logger.Error("Secrets", "https://example.test/path?access_token=EXCSECRET", new InvalidOperationException("failed https://example.test/x?token=EXCSECRET2"));
        await logger.FlushAsync();

        var text = await File.ReadAllTextAsync(Path.Combine(directory, "backend.log"));
        foreach (var secret in new[]
        {
            "SECRETKEY123", "BEARERTOKEN123", "SESSIONCOOKIE", "hunter2", "TOKVALUE",
            "JSONSECRET", "0123456789abcdef0123456789abcdef01234567", "EXCSECRET", "EXCSECRET2", "Alice",
        })
        {
            Assert.DoesNotContain(secret, text);
        }
        Assert.Contains("host=image.tmdb.org error=SocketException elapsedMs=12", text);
        Assert.Contains("https://api.themoviedb.org/3/search/movie?<redacted>", text);
        Assert.Contains("%USERPROFILE%", text);
    }

    [Fact]
    public async Task FilesOutsideLogsDirectory_AndForeignFiles_AreNeverDeleted()
    {
        using var temp = new TempDirectory();
        var directory = temp.Combine("Logs");
        Directory.CreateDirectory(directory);
        var outsideLog = temp.Combine("backend.log.tmp");
        var outsideSentinel = temp.Combine("sentinel.log");
        var foreignInside = Path.Combine(directory, "foreign.tmp");
        var foreignLog = Path.Combine(directory, "backend.keep.log");
        await File.WriteAllTextAsync(outsideLog, "outside owned-looking file");
        await File.WriteAllTextAsync(outsideSentinel, "outside sentinel");
        await File.WriteAllTextAsync(foreignInside, "foreign temp");
        await File.WriteAllTextAsync(foreignLog, "foreign log");

        await using var logger = new RollingBackendLogger(Options(directory, maxFileBytes: 220, maxArchiveFiles: 1));
        for (var i = 0; i < 12; i++) logger.Information("Bounds", $"entry-{i:000}");
        await logger.FlushAsync();

        Assert.Equal("outside owned-looking file", await File.ReadAllTextAsync(outsideLog));
        Assert.Equal("outside sentinel", await File.ReadAllTextAsync(outsideSentinel));
        Assert.Equal("foreign temp", await File.ReadAllTextAsync(foreignInside));
        Assert.Equal("foreign log", await File.ReadAllTextAsync(foreignLog));
        Assert.DoesNotContain("backend.2.log", LogFiles(directory));
    }

    [Fact]
    public void StoragePaths_LogsDirectory_IsUnderCleanBreakRoot()
    {
        var fakeLocal = Path.Combine(Path.GetTempPath(), "TorrServe.Tests", "FakeLocalAppData", Guid.NewGuid().ToString("N"));
        var layout = StoragePaths.Resolve(fakeLocal);
        var expected = Path.Combine(layout.RootDirectory, "Logs");
        Assert.Equal(expected, layout.LogsDirectory);
        Assert.StartsWith(layout.RootDirectory, layout.LogsDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TorrServe Silicon", layout.LogsDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DiRegistration_WiresSingleRollingLoggerSink()
    {
        var services = new ServiceCollection();
        AppServices.Register(services);

        var rolling = Assert.Single(services, d => d.ServiceType == typeof(RollingBackendLogger));
        Assert.Equal(ServiceLifetime.Singleton, rolling.Lifetime);
        var abstraction = Assert.Single(services, d => d.ServiceType == typeof(IBackendLogger));
        Assert.Equal(ServiceLifetime.Singleton, abstraction.Lifetime);
        Assert.NotNull(abstraction.ImplementationFactory);
        Assert.Single(services, d => d.ServiceType == typeof(RollingBackendLogger));
    }
}
