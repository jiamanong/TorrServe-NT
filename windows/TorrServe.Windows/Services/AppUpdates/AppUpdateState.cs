using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace TorrServe.Windows.Services.AppUpdates;

public enum AppUpdateApplyPhase
{
    Pending,
    BackingUp,
    Applying,
    Verifying,
    AwaitingLaunch,
    Completed,
    RolledBack,
    RollbackIncomplete,
}

public sealed record AppUpdateApplyOperation(string RelativePath, bool Existed);

public sealed class AppUpdateJournal
{
    public string NewVersion { get; set; } = "";
    public string OldVersion { get; set; } = "";
    public string InstallDirectory { get; set; } = "";
    public string StagingDirectory { get; set; } = "";
    public string PayloadDirectory { get; set; } = "";
    public string BackupDirectory { get; set; } = "";
    public string HelperDirectory { get; set; } = "";
    public string ReleaseTitle { get; set; } = "";
    public string ReleaseTag { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string ReleaseUrl { get; set; } = "";
    public List<AppUpdateApplyOperation> Operations { get; set; } = new();
    public AppUpdateApplyPhase Phase { get; set; } = AppUpdateApplyPhase.Pending;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string? FailureReason { get; set; }
}

public sealed record AppUpdateLastResult(
    string Status,
    string Version,
    string Message,
    DateTimeOffset TimestampUtc);

public sealed record AppWhatsNewRecord(
    string Version,
    string Title,
    string ReleaseNotes,
    string ReleaseUrl,
    DateTimeOffset AppliedAtUtc);

public sealed record AppUpdateLaunchConfirmation(string Version, DateTimeOffset ConfirmedAtUtc);

/// <summary>
/// Small JSON state files under %LOCALAPPDATA%\TorrServe NT\Updates. All
/// writes are atomic; reads are tolerant and never throw for missing or
/// corrupt state (corrupt state fails closed as "no update applied").
/// </summary>
public static class AppUpdateStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string PendingDirectory(string updatesDirectory) => Path.Combine(updatesDirectory, "pending");
    public static string JournalPath(string updatesDirectory) => Path.Combine(PendingDirectory(updatesDirectory), "apply-journal.json");
    public static string ConfirmationPath(string updatesDirectory) => Path.Combine(PendingDirectory(updatesDirectory), "launch-confirmed.json");
    public static string StateDirectory(string updatesDirectory) => Path.Combine(updatesDirectory, "state");
    public static string LastResultPath(string updatesDirectory) => Path.Combine(StateDirectory(updatesDirectory), "last-apply-result.json");
    public static string WhatsNewPath(string updatesDirectory) => Path.Combine(StateDirectory(updatesDirectory), "whats-new.json");

    public static AppUpdateJournal? ReadJournal(string updatesDirectory)
        => ReadJson<AppUpdateJournal>(JournalPath(updatesDirectory));

    public static void WriteJournal(string updatesDirectory, AppUpdateJournal journal)
    {
        journal.UpdatedAtUtc = DateTimeOffset.UtcNow;
        WriteJson(JournalPath(updatesDirectory), journal);
    }

    public static AppUpdateLastResult? ReadLastResult(string updatesDirectory)
        => ReadJson<AppUpdateLastResult>(LastResultPath(updatesDirectory));

    public static void WriteLastResult(string updatesDirectory, AppUpdateLastResult result)
        => WriteJson(LastResultPath(updatesDirectory), result);

    public static AppWhatsNewRecord? ReadWhatsNew(string updatesDirectory)
        => ReadJson<AppWhatsNewRecord>(WhatsNewPath(updatesDirectory));

    public static void WriteWhatsNew(string updatesDirectory, AppWhatsNewRecord record)
        => WriteJson(WhatsNewPath(updatesDirectory), record);

    public static AppUpdateLaunchConfirmation? ReadConfirmation(string updatesDirectory)
        => ReadJson<AppUpdateLaunchConfirmation>(ConfirmationPath(updatesDirectory));

    public static void WriteConfirmation(string updatesDirectory, AppUpdateLaunchConfirmation confirmation)
        => WriteJson(ConfirmationPath(updatesDirectory), confirmation);

    public static void DeleteConfirmation(string updatesDirectory)
    {
        try { File.Delete(ConfirmationPath(updatesDirectory)); } catch (Exception) { }
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WriteJson<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var tempPath = path + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (Exception) { }
        }
    }
}
