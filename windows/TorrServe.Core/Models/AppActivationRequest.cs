namespace TorrServe.Core.Models;

/// <summary>
/// One item extracted from an external activation (magnet URI in a browser,
/// double-clicked .torrent file in Explorer, or a future share-sheet entry).
/// The discriminant is the kind of payload; payload-bearing data is opaque to
/// the domain layer and only the kind decides which TorrServer call to make.
/// </summary>
public enum AppActivationKind
{
    None,
    Magnet,
    Torrent
}

/// <summary>
/// Activation payload produced by <see cref="Abstractions.IAppActivationParser"/>.
/// <see cref="MagnetUri"/> is set when <see cref="Kind"/> is <see cref="AppActivationKind.Magnet"/>;
/// <see cref="TorrentPath"/> is set when <see cref="Kind"/> is <see cref="AppActivationKind.Torrent"/>.
/// Both fields are validated by the parser; the rest of the app may treat them
/// as trusted without re-checking the shape.
/// </summary>
public sealed record AppActivationRequest(
    AppActivationKind Kind,
    string? MagnetUri = null,
    string? TorrentPath = null)
{
    public static AppActivationRequest Magnet(string uri) => new(AppActivationKind.Magnet, MagnetUri: uri);
    public static AppActivationRequest Torrent(string path) => new(AppActivationKind.Torrent, TorrentPath: path);
    public static readonly AppActivationRequest None = new(AppActivationKind.None);
}
