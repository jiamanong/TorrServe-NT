using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Core.Services.BackendLog;

public sealed class BackendLogOptions
{
    public string DirectoryPath { get; init; } = string.Empty;
    public int MaxFileBytes { get; init; } = 1024 * 1024;
    public int MaxArchiveFiles { get; init; } = 3;
    public BackendLogLevel MinimumLevel { get; init; } = BackendLogLevel.Information;
    public int MaxTextLength { get; init; } = 4000;
    public int QueueCapacity { get; init; } = 2048;
    public TimeSpan FlushTimeout { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Local rolling file logger. Entries are formatted as timestamp + level +
/// category + message and written by one background writer thread. Rotation
/// keeps backend.log active and bounded archives backend.1.log ...
/// backend.N.log. All failures are contained: logging never throws into the
/// backend and never deletes files outside its own Logs directory.
/// </summary>
public sealed class RollingBackendLogger : IBackendLogger, IAsyncDisposable
{
    private const string ActiveFileName = "backend.log";
    private const string ArchivePrefix = "backend.";
    private const string ArchiveSuffix = ".log";
    private static readonly Regex TempFileRegex = new(
        @"^backend(?:\.\d+)?\.log\.(?:tmp|rotating)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ArchiveFileRegex = new(
        @"^backend\.(\d+)\.log$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly BackendLogOptions _options;
    private readonly IBackendLogFileSystem _fileSystem;
    private readonly TimeProvider _timeProvider;
    private readonly string _root;
    private readonly string _activePath;
    private readonly object _queueGate = new();
    private readonly Queue<QueueItem> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Task _writerTask;
    private bool _completed;

    public RollingBackendLogger(
        BackendLogOptions options,
        IBackendLogFileSystem? fileSystem = null,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(_options.DirectoryPath))
            throw new ArgumentException("A log directory is required.", nameof(options));
        if (_options.MaxFileBytes < 128) throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.MaxArchiveFiles < 1) throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.MaxTextLength < 32) throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.QueueCapacity < 1) throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.FlushTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));

        _root = Path.GetFullPath(_options.DirectoryPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _activePath = Path.Combine(_root, ActiveFileName);
        _fileSystem = fileSystem ?? new PhysicalBackendLogFileSystem();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _writerTask = Task.Run(WriterLoopAsync);
    }

    public string DirectoryPath => _root;

    public string ActiveLogPath => _activePath;

    public bool IsEnabled(BackendLogLevel level) => level >= _options.MinimumLevel;

    public void Log(BackendLogLevel level, string category, string message, Exception? exception = null)
    {
        try
        {
            if (level < _options.MinimumLevel) return;
            var entry = new BackendLogEntry(
                _timeProvider.GetUtcNow(),
                level,
                string.IsNullOrWhiteSpace(category) ? "General" : category,
                message ?? string.Empty,
                exception);
            Enqueue(new QueueItem(entry, null), allowDrop: true);
        }
        catch
        {
            // Logging must never affect the backend.
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        bool completed;
        lock (_queueGate) completed = _completed;
        if (completed) return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new QueueItem(null, completion), allowDrop: false);
        try
        {
            await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_queueGate)
        {
            if (_completed) return;
            _completed = true;
        }
        try { _signal.Release(); } catch (SemaphoreFullException) { }
        try
        {
            await _writerTask.WaitAsync(_options.FlushTimeout).ConfigureAwait(false);
        }
        catch
        {
            // Process shutdown must continue even if the final flush times out.
        }
    }

    private void Enqueue(QueueItem item, bool allowDrop)
    {
        lock (_queueGate)
        {
            if (_completed)
            {
                item.Completion?.TrySetResult();
                return;
            }
            if (allowDrop && _queue.Count >= _options.QueueCapacity)
            {
                // Never drop a flush marker; a temporary capacity overshoot is
                // safer than a shutdown waiting forever for its completion.
                if (_queue.Count > 0 && _queue.Peek().Completion is null) _queue.Dequeue();
            }
            _queue.Enqueue(item);
        }
        try { _signal.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task WriterLoopAsync()
    {
        try { RecoverFromPreviousRun(); }
        catch { }

        while (true)
        {
            QueueItem? item = null;
            lock (_queueGate)
            {
                if (_queue.Count > 0) item = _queue.Dequeue();
                else if (_completed) break;
            }
            if (item is null)
            {
                try { await _signal.WaitAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { break; }
                continue;
            }
            if (item.Completion is not null)
            {
                item.Completion.TrySetResult();
                continue;
            }
            try { WriteEntry(item.Entry!); }
            catch
            {
                // A failed write or rotation drops this entry only; the
                // writer stays alive and the active log file is preserved.
            }
        }
    }

    private void RecoverFromPreviousRun()
    {
        try
        {
            if (!_fileSystem.DirectoryExists(_root)) return;
            foreach (var path in _fileSystem.EnumerateFiles(_root))
            {
                var name = Path.GetFileName(path);
                if (name.Length == 0) continue;
                if (TempFileRegex.IsMatch(name))
                {
                    TryDeleteOwned(path);
                    continue;
                }
                var match = ArchiveFileRegex.Match(name);
                if (match.Success
                    && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    && index > _options.MaxArchiveFiles)
                {
                    TryDeleteOwned(path);
                }
            }
        }
        catch
        {
            // Recovery is best effort.
        }
    }

    private void WriteEntry(BackendLogEntry entry)
    {
        var bytes = FormatEntryBytes(entry);
        if (bytes.Length == 0 || bytes.Length > _options.MaxFileBytes) return;

        try
        {
            if (!_fileSystem.DirectoryExists(_root)) _fileSystem.CreateDirectory(_root);
            long length = _fileSystem.FileExists(_activePath) ? _fileSystem.GetFileLength(_activePath) : 0;
            if (length > 0 && length + bytes.Length > _options.MaxFileBytes)
            {
                if (!TryRotate()) return;
                length = 0;
            }
            if (length + bytes.Length > _options.MaxFileBytes) return;
            using var stream = _fileSystem.OpenAppend(_activePath);
            stream.Write(bytes, 0, bytes.Length);
            if (stream is FileStream fileStream) fileStream.Flush(flushToDisk: true);
            else stream.Flush();
        }
        catch
        {
            // Access denied, disk full and other I/O failures never propagate.
        }
    }

    private byte[] FormatEntryBytes(BackendLogEntry entry)
    {
        var maxText = _options.MaxTextLength;
        while (true)
        {
            var text = BackendLogFormatter.Format(entry, maxText) + "\n";
            var bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length <= _options.MaxFileBytes) return bytes;
            if (maxText <= 32) break;
            maxText = Math.Max(32, maxText / 2);
        }
        var fallback = Encoding.UTF8.GetBytes(BackendLogFormatter.Format(entry, 32) + "\n");
        if (fallback.Length <= _options.MaxFileBytes) return fallback;
        return fallback[.._options.MaxFileBytes];
    }

    private bool TryRotate()
    {
        try
        {
            for (var i = _options.MaxArchiveFiles - 1; i >= 1; i--)
            {
                var source = ArchivePath(i);
                if (!_fileSystem.FileExists(source)) continue;
                _fileSystem.MoveFile(source, ArchivePath(i + 1), overwrite: true);
            }
            if (_fileSystem.FileExists(_activePath))
                _fileSystem.MoveFile(_activePath, ArchivePath(1), overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private string ArchivePath(int index) => Path.Combine(_root, $"{ArchivePrefix}{index}{ArchiveSuffix}");

    private void TryDeleteOwned(string path)
    {
        try
        {
            if (!IsOwnedPath(path)) return;
            var name = Path.GetFileName(path);
            if (!TempFileRegex.IsMatch(name) && !ArchiveFileRegex.IsMatch(name)) return;
            _fileSystem.DeleteFile(path);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private bool IsOwnedPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var prefix = _root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var name = Path.GetFileName(full);
            return string.Equals(full, Path.Combine(_root, name), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private sealed record QueueItem(BackendLogEntry? Entry, TaskCompletionSource? Completion);
}
