using TorrServe.Core.Abstractions;
using TorrServe.Core.Models;

namespace TorrServe.Windows.Platform;

/// <summary>
/// Windows implementation of <see cref="IAppActivationParser"/> that reads
/// raw command-line arguments (the form an unpackaged WinUI 3 app receives
/// when launched via <c>shell\open\command</c> with <c>"%1"</c> quoted) and
/// turns them into <see cref="AppActivationRequest"/> items.
///
/// Validation matches the Swift reference in <c>LibraryViewModel</c> and
/// <c>LibraryPasteboard</c> byte for byte: the activation-time check is
/// purely a trust-boundary gate, not a spec gate. Anything that looks like
/// a magnet URI or a path that ends in <c>.torrent</c> is forwarded to the
/// TorrServer pipeline, which already speaks magnet v1/v2 and bencoded
/// torrents and returns 4xx on malformed payloads.
///
/// Specifically:
///   - Magnet: must start with <c>magnet:?</c> (case-insensitive). No
///     length cap, no BTIH extraction, no Uri re-parsing. The raw string
///     is forwarded as-is so <see cref="TorrentSearchIdentity.Merge"/>
///     and any future dedupe that needs a hash can still run BTIH
///     validation at its own layer.
///   - Torrent: extension must be <c>.torrent</c>; path is normalized via
///     <see cref="Path.GetFullPath(string)"/> and returned. No
///     <c>File.Exists</c>, no <c>FileInfo</c>, no size probe. If the file
///     has been deleted, renamed, or is on a disconnected share between
///     parse and upload, the upload pipeline (<c>File.OpenRead</c>) raises
///     a typed <c>FileNotFoundException</c> / <c>IOException</c> that the
///     W08 caller catches and surfaces to the user. We never want the
///     parser to silently swallow a missing file the user just selected.
///
/// Path length follows the OS: .NET 8 honours long paths when the
/// application manifest opts into longPathAware (default since Windows 10
/// 1607); <see cref="Path.GetFullPath(string)"/> throws
/// <see cref="PathTooLongException"/> only when both are off, which we
/// catch and treat as a non-activation.
/// </summary>
public sealed class WindowsCommandLineAppActivationParser : IAppActivationParser
{
    public IReadOnlyList<AppActivationRequest> Parse(IEnumerable<string> commandLineArgs)
    {
        ArgumentNullException.ThrowIfNull(commandLineArgs);
        var results = new List<AppActivationRequest>();
        foreach (var raw in commandLineArgs)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (TryParseMagnet(raw, out var magnet))
            {
                results.Add(magnet);
                continue;
            }
            if (TryParseTorrent(raw, out var torrent))
            {
                results.Add(torrent);
                continue;
            }
            // Unknown / rejected args are dropped on purpose; we never
            // forward untrusted command-line input to TorrServer.
        }
        return results;
    }

    private static bool TryParseMagnet(string raw, out AppActivationRequest request)
    {
        request = AppActivationRequest.None;
        // Mirror Swift's only check (LibraryViewModel.swift:246 +
        // LibraryPasteboard.magnetLink at LibraryView.swift:674):
        //   guard value.lowercased().hasPrefix("magnet:?") else { return }
        // BTIH / BTMH / ed2k / sha1 / tree / kzhash / multi-xt / long
        // tracker lists are all valid BEP-9 magnets. The TorrServer
        // pipeline accepts them; we do not pre-validate here.
        if (!raw.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) return false;
        request = AppActivationRequest.Magnet(raw);
        return true;
    }

    private static bool TryParseTorrent(string raw, out AppActivationRequest request)
    {
        request = AppActivationRequest.None;
        // Swift (LibraryViewModel.swift:279) checks only the extension and
        // then forwards the URL directly to uploadTorrent, which reads it
        // via Data(contentsOf:). Any missing-file or read error surfaces
        // through Data(contentsOf:) and the LibraryViewModel catch at
        // LibraryViewModel.swift:286-289 routes it to the UI. The Windows
        // port follows the same shape: extension check, then return the
        // path; the upload pipeline (File.OpenRead) is the right place
        // for I/O errors.
        if (!raw.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)) return false;

        string fullPath;
        try { fullPath = Path.GetFullPath(raw); }
        catch (ArgumentException)    { return false; } // null chars / invalid chars
        catch (PathTooLongException) { return false; } // longPathAware off and path > MAX_PATH
        catch (NotSupportedException){ return false; } // contains ':' mid-path
        catch (UnauthorizedAccessException) { return false; } // caller lacks path-discovery permission

        request = AppActivationRequest.Torrent(fullPath);
        return true;
    }
}
