using System;

namespace TorrServe.Windows.ViewModels;

public enum TorrServerUpdateActivityStage
{
    Preparing,
    Downloading,
    Installing,
    Restarting,
    Completed,
}

/// <summary>
/// Sidebar projection of an in-flight TorrServer update. Mirrors the
/// update-kind branch of macOS <c>TorrServerUpdateActivity</c>
/// (MainWindowModel.swift:12-83); progress is mapped into the same
/// 0.03 / 0.06-0.90 / 0.93 / 0.97 / 1 bands so the sidebar bar and
/// percentage read the same as the reference.
/// </summary>
public sealed record TorrServerUpdateActivity(
    TorrServerUpdateActivityStage Stage,
    double Progress,
    string? TargetVersion)
{
    public double ClampedProgress => Math.Clamp(Progress, 0, 1);

    public bool IsCompleted => Stage == TorrServerUpdateActivityStage.Completed;

    public string Title =>
        IsCompleted
            ? Localization.Loc.Get("UpdateActivity.Title.Complete", "Complete")
            : Localization.Loc.Get("UpdateActivity.Title.Updating", "Updating");

    public string Detail
    {
        get
        {
            var version = string.IsNullOrEmpty(TargetVersion) ? string.Empty : " " + TargetVersion;
            switch (Stage)
            {
                case TorrServerUpdateActivityStage.Preparing:
                    return Localization.Loc.Format("UpdateActivity.Detail.Preparing", "Preparing{0}…", version);
                case TorrServerUpdateActivityStage.Downloading:
                    var percentage = (int)Math.Round(
                        ClampedProgress * 100,
                        MidpointRounding.AwayFromZero);
                    return Localization.Loc.Format("UpdateActivity.Detail.Downloading", "Downloading{0} · {1}%", version, percentage);
                case TorrServerUpdateActivityStage.Installing:
                    return Localization.Loc.Format("UpdateActivity.Detail.Installing", "Installing{0}…", version);
                case TorrServerUpdateActivityStage.Restarting:
                    return Localization.Loc.Get("UpdateActivity.Detail.Restarting", "Restarting TorrServer…");
                default:
                    return string.IsNullOrEmpty(TargetVersion)
                        ? Localization.Loc.Get("UpdateActivity.Detail.Installed", "TorrServer installed")
                        : Localization.Loc.Format("UpdateActivity.Detail.InstalledVersion", "{0} installed", TargetVersion);
            }
        }
    }
}
