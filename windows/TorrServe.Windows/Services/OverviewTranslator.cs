using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TorrServe.Core.Services.BackendLog;

namespace TorrServe.Windows.Services;

/// <summary>
/// Free overview translation through MyMemory (api.mymemory.translated.net),
/// the keyless engine used on Windows in place of macOS's on-device Apple
/// Translation. MyMemory caps one query, so longer overviews are split into
/// 400-UTF-8-byte chunks along sentences, then whitespace-separated words, and
/// finally individual Unicode runes (never splitting a UTF-16 surrogate pair).
/// Translated pieces are joined with single spaces and validated as a whole.
/// </summary>
public sealed class OverviewTranslator
{
    private const int MaxChunkBytes = 400;
    private const string Endpoint = "https://api.mymemory.translated.net/get?langpair=en|ru&q=";

    private readonly HttpClient _http;
    private readonly IBackendLogger _logger;

    public OverviewTranslator(HttpClient http, IBackendLogger? logger = null)
    {
        _http = http;
        _logger = logger ?? NullBackendLogger.Instance;
    }

    public async Task<string?> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var builder = new StringBuilder();
        foreach (var chunk in SplitChunks(text.Trim()))
        {
            var translated = await TranslateChunkAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(translated)) return null;
            if (builder.Length > 0) builder.Append(' ');
            builder.Append(translated);
        }
        if (builder.Length == 0) return null;
        var joined = builder.ToString();
        if (!IsPlausibleRussian(joined, text.Trim())) return null;
        return joined;
    }

    private async Task<string?> TranslateChunkAsync(string chunk, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            response = await _http
                .GetAsync(Endpoint + Uri.EscapeDataString(chunk), timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.Warning("OverviewTranslator", $"provider=MyMemory reason=HttpStatus status={(int)response.StatusCode}");
                return null;
            }
            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            var root = json.RootElement;
            var status = root.TryGetProperty("responseStatus", out var statusElement)
                ? statusElement.ToString()
                : string.Empty;
            if (status != "200")
            {
                _logger.Warning("OverviewTranslator", $"provider=MyMemory reason=ResponseStatus status={status}");
                return null;
            }
            if (!root.TryGetProperty("responseData", out var data)
                || !data.TryGetProperty("translatedText", out var translatedElement)
                || translatedElement.ValueKind != JsonValueKind.String)
            {
                _logger.Debug("OverviewTranslator", "provider=MyMemory reason=MissingTranslatedText");
                return null;
            }
            var raw = translatedElement.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                _logger.Debug("OverviewTranslator", "provider=MyMemory reason=EmptyTranslatedText");
                return null;
            }
            var translated = System.Net.WebUtility.HtmlDecode(raw).Trim();
            if (string.IsNullOrWhiteSpace(translated))
            {
                _logger.Debug("OverviewTranslator", "provider=MyMemory reason=EmptyAfterDecode");
                return null;
            }
            if (translated.StartsWith("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
            {
                _logger.Warning("OverviewTranslator", "provider=MyMemory reason=ProviderWarning");
                return null;
            }
            return translated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.Warning("OverviewTranslator", "provider=MyMemory reason=Timeout");
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warning("OverviewTranslator", $"provider=MyMemory reason={ex.GetType().Name}", ex);
            return null;
        }
        finally
        {
            response?.Dispose();
        }
    }

    private static IEnumerable<string> SplitChunks(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= MaxChunkBytes)
        {
            yield return text;
            yield break;
        }

        foreach (var sentence in SplitSentences(text))
        {
            foreach (var piece in PackBy(sentence, MaxChunkBytes, separator: " "))
            {
                yield return piece;
            }
        }
    }

    // Sentence split on '.', '!', '?', '…' plus newline boundaries; trailing
    // punctuation stays attached to its sentence. Abbreviations are not
    // handled — best-effort is fine.
    private static IEnumerable<string> SplitSentences(string text)
    {
        var current = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            current.Append(c);
            if (c == '.' || c == '!' || c == '?' || c == '\n' || c == '\r')
            {
                // Greedily pull together runs of sentence terminators and
                // immediate whitespace so we don't emit tiny fragments.
                while (i + 1 < text.Length)
                {
                    var next = text[i + 1];
                    if (next == '.' || next == '!' || next == '?' || next == '\n' || next == '\r'
                        || char.IsWhiteSpace(next))
                    {
                        current.Append(next);
                        i++;
                        continue;
                    }
                    break;
                }
                yield return current.ToString();
                current.Clear();
            }
        }
        if (current.Length > 0) yield return current.ToString();
    }

    // Packs an atom (a sentence) into chunks whose UTF-8 byte length never
    // exceeds maxBytes, joined by `separator`. If a single word still exceeds
    // the cap, falls back to splitting it into rune-sized pieces (never
    // breaks a surrogate pair).
    private static IEnumerable<string> PackBy(string atom, int maxBytes, string separator)
    {
        if (Encoding.UTF8.GetByteCount(atom) <= maxBytes)
        {
            yield return atom;
            yield break;
        }

        var current = new StringBuilder();
        int currentBytes = 0;
        int sepBytes = Encoding.UTF8.GetByteCount(separator);

        foreach (var piece in atom.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            int pieceBytes = Encoding.UTF8.GetByteCount(piece);
            if (pieceBytes > maxBytes)
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                    currentBytes = 0;
                }
                foreach (var tiny in SplitRuneChunks(piece, maxBytes))
                {
                    yield return tiny;
                }
                continue;
            }
            int needed = current.Length == 0 ? pieceBytes : currentBytes + sepBytes + pieceBytes;
            if (current.Length > 0 && needed > maxBytes)
            {
                yield return current.ToString();
                current.Clear();
                currentBytes = 0;
            }
            if (current.Length > 0) current.Append(separator);
            current.Append(piece);
            currentBytes = Encoding.UTF8.GetByteCount(current.ToString());
        }
        if (current.Length > 0) yield return current.ToString();
    }

    // Splits a token (already known to exceed maxBytes) into <=maxBytes
    // chunks at Unicode rune boundaries so a UTF-16 surrogate pair is
    // never split.
    private static IEnumerable<string> SplitRuneChunks(string token, int maxBytes)
    {
        var current = new StringBuilder();
        int currentBytes = 0;
        foreach (var rune in token.EnumerateRunes())
        {
            var s = rune.ToString();
            int sBytes = Encoding.UTF8.GetByteCount(s);
            if (current.Length > 0 && currentBytes + sBytes > maxBytes)
            {
                yield return current.ToString();
                current.Clear();
                currentBytes = 0;
            }
            current.Append(s);
            currentBytes += sBytes;
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static bool IsPlausibleRussian(string joined, string originalSource)
    {
        if (string.IsNullOrWhiteSpace(joined)) return false;
        bool hasCyrillic = false;
        foreach (var r in joined.EnumerateRunes())
        {
            if (r.Value >= 0x0400 && r.Value <= 0x04FF)
            {
                hasCyrillic = true;
                break;
            }
        }
        if (!hasCyrillic) return false;

        var strippedJoined = StripWhitespace(joined);
        var strippedSource = StripWhitespace(originalSource);
        if (strippedJoined.Equals(strippedSource, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static string StripWhitespace(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var r in s.EnumerateRunes())
        {
            if (!Rune.IsWhiteSpace(r)) sb.Append(r);
        }
        return sb.ToString();
    }
}
