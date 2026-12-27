using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TorrServe.Core.Models;
using TorrServe.Windows.Services;
using TorrServe.Windows.Storage;
using TorrServe.Windows.ViewModels;
using Xunit;

namespace TorrServe.Tests;

/// <summary>
/// OD-1 legacy offline history compatibility and zero-byte rejection.
/// Covers the shared CompletedDownloadFile predicate, the row eligibility
/// used by Watch/Reveal, and the history store round-trip (absence of
/// expectedLength stays absent; explicit 0 stays 0). All files live in a
/// per-test temp directory.
/// </summary>
public sealed class LegacyOfflineHistoryTests
{
    private static readonly Uri Source = new("http://127.0.0.1:8090/stream/video.mp4?link=" + new string('1', 40));

    private static string WriteFile(string dir, string name, int length)
    {
        var path = Path.Combine(dir, name);
        var bytes = new byte[length];
        for (var i = 0; i < length; i++) bytes[i] = (byte)(i % 251 + 1);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static OfflineDownloadRequest LegacyRequest(string path)
        => new(Source, path, ExpectedLength: 0, Media: null, HasExpectedLength: false);

    private static OfflineDownloadRequest KnownRequest(string path, long expectedLength)
        => new(Source, path, expectedLength, Media: null, HasExpectedLength: true);

    private static OfflineDownloadRow Row(string path, OfflineDownloadRequest request)
        => new(new OfflineDownloadSnapshot(
            OfflineDownloadStatus.Completed,
            Request: request,
            CompletedPath: path,
            CompletedAt: DateTimeOffset.UtcNow));

    private static OfflineMediaInfo Media(string title)
        => new("1111111111111111111111111111111111111111", title, null, false, new string('1', 40));

    private static JsonOfflineDownloadStore NewStore(string dir)
        => new(Path.Combine(dir, "offline-queue.json"), Path.Combine(dir, "offline-checkpoint.json"), Path.Combine(dir, "offline-history.json"));

    // ---- CompletedDownloadFile predicate ----

    [Fact]
    public void LegacyRecord_WithNonEmptyFile_IsValid_AndRowCanWatch()
    {
        using var dir = new TempDirectory();
        var path = WriteFile(dir.Path, "1_legacy.mp4", 64);
        var request = LegacyRequest(path);

        Assert.True(CompletedDownloadFile.IsValid(path, request));
        Assert.True(CompletedDownloadFile.IsValid(path, 0, expectedLengthKnown: false));

        var row = Row(path, request);
        Assert.True(row.IsFileAvailable);
        Assert.True(row.CanWatch);
    }

    [Fact]
    public void LegacyRecord_WithZeroByteFile_IsInvalid_AndRowCannotWatch()
    {
        using var dir = new TempDirectory();
        var path = WriteFile(dir.Path, "1_legacy-zero.mp4", 0);
        var request = LegacyRequest(path);

        Assert.False(CompletedDownloadFile.IsValid(path, request));
        Assert.False(CompletedDownloadFile.IsValid(path, 0, expectedLengthKnown: false));

        var row = Row(path, request);
        Assert.False(row.IsFileAvailable);
        Assert.False(row.CanWatch);
    }

    [Fact]
    public void LegacyRecord_WithMissingFile_IsInvalid_AndRowCannotWatch()
    {
        using var dir = new TempDirectory();
        var path = Path.Combine(dir.Path, "1_missing.mp4");
        var request = LegacyRequest(path);

        Assert.False(CompletedDownloadFile.IsValid(path, request));

        var row = Row(path, request);
        Assert.False(row.IsFileAvailable);
        Assert.False(row.CanWatch);
    }

    [Fact]
    public void LegacyRecord_WithAbsentExpectedLength_IsNotRejectedAsExplicitZero()
    {
        using var dir = new TempDirectory();
        var path = WriteFile(dir.Path, "1_legacy.mp4", 32);

        // Explicit zero (known) is a declared zero-byte completion: invalid even
        // when the file is non-empty. Absent metadata (legacy request) accepts
        // the non-empty file. The two must not collapse into one state.
        Assert.False(CompletedDownloadFile.IsValid(path, 0, expectedLengthKnown: true));
        Assert.True(CompletedDownloadFile.IsValid(path, LegacyRequest(path)));
        Assert.False(CompletedDownloadFile.IsValid(path, KnownRequest(path, 0)));
    }

    [Theory]
    [InlineData(64, 128L, false)]   // truncated
    [InlineData(256, 128L, false)]  // oversized (D1-03)
    [InlineData(128, 128L, true)]   // exact match
    [InlineData(0, 128L, false)]    // zero-byte file
    [InlineData(0, 0L, false)]      // explicit zero + empty file is never valid
    [InlineData(64, 0L, false)]     // explicit zero + non-empty file is invalid
    public void KnownExpectedLength_KeepsExactLengthRule_AndRejectsZeroByteFiles(int fileLength, long expectedLength, bool expectedValid)
    {
        using var dir = new TempDirectory();
        var path = WriteFile(dir.Path, "1_known.mp4", fileLength);
        var request = KnownRequest(path, expectedLength);

        Assert.Equal(expectedValid, CompletedDownloadFile.IsValid(path, request));
        Assert.Equal(expectedValid, CompletedDownloadFile.IsValid(path, expectedLength, expectedLengthKnown: true));

        var row = Row(path, request);
        Assert.Equal(expectedValid, row.IsFileAvailable);
        Assert.Equal(expectedValid, row.CanWatch);
    }

    [Fact]
    public void KnownExpectedLength_WithMissingFile_IsInvalid()
    {
        using var dir = new TempDirectory();
        var path = Path.Combine(dir.Path, "1_missing.mp4");
        var request = KnownRequest(path, 128);

        Assert.False(CompletedDownloadFile.IsValid(path, request));
        var row = Row(path, request);
        Assert.False(row.IsFileAvailable);
        Assert.False(row.CanWatch);
    }

    [Fact]
    public void NullRequest_WithNonEmptyFile_UsesLegacyRule_WithZeroByteRejected()
    {
        using var dir = new TempDirectory();
        var nonEmpty = WriteFile(dir.Path, "1_nonempty.mp4", 16);
        var empty = WriteFile(dir.Path, "1_empty.mp4", 0);

        Assert.True(CompletedDownloadFile.IsValid(nonEmpty, null));
        Assert.False(CompletedDownloadFile.IsValid(empty, null));
    }

    [Fact]
    public void Row_RefreshFileAvailability_RaisesComputedPropertyNotifications()
    {
        using var dir = new TempDirectory();
        var path = WriteFile(dir.Path, "1_legacy.mp4", 32);
        var row = Row(path, LegacyRequest(path));
        var changed = new List<string>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? "");

        File.Delete(path);
        row.RefreshFileAvailability();

        Assert.Contains(nameof(OfflineDownloadRow.IsFileAvailable), changed);
        Assert.Contains(nameof(OfflineDownloadRow.CanWatch), changed);
        Assert.Contains(nameof(OfflineDownloadRow.StatusText), changed);
        Assert.False(row.IsFileAvailable);
        Assert.False(row.CanWatch);
    }

    [Fact]
    public void StalePredicate_LegacyNonEmptyIsNotStale_ZeroByteAndMissingAreStale()
    {
        using var dir = new TempDirectory();
        var legacyOk = WriteFile(dir.Path, "1_legacy.mp4", 32);
        var legacyZero = WriteFile(dir.Path, "1_legacy-zero.mp4", 0);
        var legacyMissing = Path.Combine(dir.Path, "1_legacy-missing.mp4");
        var knownTruncated = WriteFile(dir.Path, "1_known.mp4", 16);

        Assert.False(IsStale(legacyOk, LegacyRequest(legacyOk)));
        Assert.True(IsStale(legacyZero, LegacyRequest(legacyZero)));
        Assert.True(IsStale(legacyMissing, LegacyRequest(legacyMissing)));
        Assert.True(IsStale(knownTruncated, KnownRequest(knownTruncated, 128)));

        static bool IsStale(string path, OfflineDownloadRequest request)
            => !CompletedDownloadFile.IsValid(path, request);
    }

    // ---- History store: absent vs explicit zero, no silent rewrite ----

    [Fact]
    public async Task LoadHistory_KeepsAbsentExpectedLengthNull_AndLeavesBytesUntouched()
    {
        using var dir = new TempDirectory();
        var store = NewStore(dir.Path);
        var legacyPath = Path.Combine(dir.Path, "1_legacy.mp4");
        var modernPath = Path.Combine(dir.Path, "2_modern.mp4");
        var raw = "{\"items\":["
            + "{\"sourceUrl\":\"" + Source + "\",\"destinationPath\":\"" + JsonEscape(legacyPath) + "\",\"completedAt\":\"2026-12-20T12:00:00+00:00\",\"media\":{\"id\":\"a\",\"title\":\"Legacy\",\"isSeries\":false}},"
            + "{\"sourceUrl\":\"" + Source + "\",\"destinationPath\":\"" + JsonEscape(modernPath) + "\",\"expectedLength\":65536,\"completedAt\":\"2026-12-20T12:00:00+00:00\",\"media\":{\"id\":\"b\",\"title\":\"Modern\",\"isSeries\":false}}"
            + "]}";
        var historyPath = Path.Combine(dir.Path, "offline-history.json");
        File.WriteAllText(historyPath, raw);
        var bytesBefore = File.ReadAllBytes(historyPath);

        var records = await store.LoadHistoryAsync();

        Assert.Equal(2, records.Count);
        Assert.Null(records[0].ExpectedLength);
        Assert.Equal(65536, records[1].ExpectedLength);
        Assert.Equal(bytesBefore, File.ReadAllBytes(historyPath));
    }

    [Fact]
    public async Task LoadAndSaveHistory_DistinguishesAbsentFromExplicitZero()
    {
        using var dir = new TempDirectory();
        var store = NewStore(dir.Path);
        var legacyPath = Path.Combine(dir.Path, "1_legacy.mp4");
        var zeroPath = Path.Combine(dir.Path, "2_explicit-zero.mp4");
        var raw = "{\"items\":["
            + "{\"sourceUrl\":\"" + Source + "\",\"destinationPath\":\"" + JsonEscape(legacyPath) + "\",\"completedAt\":\"2026-12-20T12:00:00+00:00\"},"
            + "{\"sourceUrl\":\"" + Source + "\",\"destinationPath\":\"" + JsonEscape(zeroPath) + "\",\"expectedLength\":0,\"completedAt\":\"2026-12-20T12:00:00+00:00\"}"
            + "]}";
        var historyPath = Path.Combine(dir.Path, "offline-history.json");
        File.WriteAllText(historyPath, raw);

        var loaded = await store.LoadHistoryAsync();
        Assert.Null(loaded[0].ExpectedLength);
        Assert.Equal(0, loaded[1].ExpectedLength);

        await store.SaveHistoryAsync(loaded);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(historyPath));
        var items = doc.RootElement.GetProperty("items");
        Assert.False(items[0].TryGetProperty("expectedLength", out _));
        Assert.True(items[1].TryGetProperty("expectedLength", out var zeroProp));
        Assert.Equal(0, zeroProp.GetInt64());

        var reloaded = await store.LoadHistoryAsync();
        Assert.Null(reloaded[0].ExpectedLength);
        Assert.Equal(0, reloaded[1].ExpectedLength);
    }

    [Fact]
    public async Task AppendHistory_DoesNotInventExpectedLengthForLegacyRecord()
    {
        using var dir = new TempDirectory();
        var store = NewStore(dir.Path);
        var legacyPath = Path.Combine(dir.Path, "1_legacy.mp4");
        var newPath = Path.Combine(dir.Path, "2_new.mp4");
        var historyPath = Path.Combine(dir.Path, "offline-history.json");
        var raw = "{\"items\":["
            + "{\"sourceUrl\":\"" + Source + "\",\"destinationPath\":\"" + JsonEscape(legacyPath) + "\",\"completedAt\":\"2026-12-20T12:00:00+00:00\"}"
            + "]}";
        File.WriteAllText(historyPath, raw);

        var newRecord = new OfflineDownloadRecord(Source, newPath, 4096, DateTimeOffset.UtcNow, Media("New"));
        await store.AppendHistoryAsync(newRecord);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(historyPath));
        var items = doc.RootElement.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        var legacy = items[0];
        Assert.False(legacy.TryGetProperty("expectedLength", out _));
        Assert.Equal(4096, items[1].GetProperty("expectedLength").GetInt64());

        var reloaded = await store.LoadHistoryAsync();
        Assert.Null(reloaded.Single(r => r.DestinationPath.EndsWith("1_legacy.mp4", StringComparison.OrdinalIgnoreCase)).ExpectedLength);
        Assert.Equal(4096, reloaded.Single(r => r.DestinationPath.EndsWith("2_new.mp4", StringComparison.OrdinalIgnoreCase)).ExpectedLength);
    }

    [Fact]
    public async Task SaveHistory_ModernAndLegacyRecords_RoundTrip()
    {
        using var dir = new TempDirectory();
        var store = NewStore(dir.Path);
        var legacyPath = Path.Combine(dir.Path, "1_legacy.mp4");
        var modernPath = Path.Combine(dir.Path, "2_modern.mp4");
        var records = new List<OfflineDownloadRecord>
        {
            new(Source, legacyPath, null, new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero), Media("Legacy")),
            new(Source, modernPath, 8192, new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero), Media("Modern")),
        };

        await store.SaveHistoryAsync(records);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir.Path, "offline-history.json")));
        var items = doc.RootElement.GetProperty("items");
        Assert.False(items[0].TryGetProperty("expectedLength", out _));
        Assert.Equal(8192, items[1].GetProperty("expectedLength").GetInt64());

        var reloaded = await store.LoadHistoryAsync();
        Assert.Null(reloaded[0].ExpectedLength);
        Assert.Equal(8192, reloaded[1].ExpectedLength);
    }

    private static string JsonEscape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
