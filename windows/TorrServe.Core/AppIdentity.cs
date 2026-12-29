namespace TorrServe.Core;

/// <summary>
/// Shared Beta 4 identity constants for the unpackaged Windows application.
/// Product display name and internal assembly/executable identity remain
/// unchanged; only legacy Silicon runtime identifiers were replaced.
/// </summary>
public static class AppIdentity
{
    public const string ProductName = "TorrServe NT";
    public const string Identifier = "TorrServeNT";
    public const string InstanceKey = Identifier;
    public const string StartupValueName = Identifier;
    public const string ProgId = "TorrServeNT.MagnetTorrent";
    public const string SearchUserAgent = "TorrServeNT/2.8 (Windows; native torrent search)";
    public const string DownloadUserAgent = "TorrServeNT-Windows";
}
