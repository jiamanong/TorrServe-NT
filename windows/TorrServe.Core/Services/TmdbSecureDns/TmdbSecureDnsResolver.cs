using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Core.Services;

public enum TmdbSecureDnsFailure
{
    NotEligible,
    NxDomain,
    ServerFailure,
    Refused,
    Truncated,
    TooLarge,
    StatusError,
    Timeout,
    Network,
    MalformedResponse,
    NoPublicAddress,
}

public sealed class TmdbSecureDnsException : Exception
{
    public TmdbSecureDnsException(TmdbSecureDnsFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }

    public TmdbSecureDnsFailure Failure { get; }
}

public sealed record TmdbDnsResolution(
    string Host,
    IReadOnlyList<IPAddress> Addresses,
    int TtlSeconds,
    DateTimeOffset ExpiresAtUtc);

public interface ITmdbSecureDnsResolver
{
    ValueTask<TmdbDnsResolution> ResolveAsync(string host, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves the two fixed TMDB hosts through dns.google JSON-over-HTTPS.
/// Responses are validated strictly (status, truncation, CNAME chain,
/// public IPv4 only, TTL cap) and cached per host with TTL; concurrent
/// lookups for the same host share one DoH request. The resolver never
/// accepts arbitrary hostnames and is never used by the DoH client itself.
/// </summary>
public sealed class TmdbSecureDnsResolver : ITmdbSecureDnsResolver
{
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 16 };
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly HttpClient _dohClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _dohTimeout;
    private readonly ConcurrentDictionary<string, TmdbDnsResolution> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<TmdbDnsResolution>>> _inflight = new(StringComparer.Ordinal);

    public TmdbSecureDnsResolver(
        HttpClient dohClient,
        TimeProvider? timeProvider = null,
        TimeSpan? dohTimeout = null)
    {
        _dohClient = dohClient ?? throw new ArgumentNullException(nameof(dohClient));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _dohTimeout = dohTimeout ?? TmdbSecureDnsPolicy.DohTimeout;
        if (_dohTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(dohTimeout));
    }

    public async ValueTask<TmdbDnsResolution> ResolveAsync(string host, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = TmdbSecureDnsPolicy.NormalizeDnsName(host);
        if (normalized is null || !TmdbSecureDnsPolicy.IsEligibleHost(normalized))
            throw new TmdbSecureDnsException(TmdbSecureDnsFailure.NotEligible, "Host is not eligible for TMDB Secure DNS.");

        var now = _timeProvider.GetUtcNow();
        if (_cache.TryGetValue(normalized, out var cached))
        {
            if (cached.ExpiresAtUtc > now) return cached;
            _cache.TryRemove(new KeyValuePair<string, TmdbDnsResolution>(normalized, cached));
        }

        var lazy = _inflight.GetOrAdd(
            normalized,
            key => new Lazy<Task<TmdbDnsResolution>>(() => ResolveAndEvictAsync(key), LazyThreadSafetyMode.ExecutionAndPublication));
        var task = lazy.Value;
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
    }

    private async Task<TmdbDnsResolution> ResolveAndEvictAsync(string host)
    {
        try
        {
            return await ResolveCoreAsync(host).ConfigureAwait(false);
        }
        finally
        {
            _inflight.TryRemove(host, out _);
        }
    }

    private async Task<TmdbDnsResolution> ResolveCoreAsync(string host)
    {
        var uri = new UriBuilder(TmdbSecureDnsPolicy.DohEndpoint)
        {
            Query = $"name={Uri.EscapeDataString(host)}&type=A&edns_client_subnet={Uri.EscapeDataString("0.0.0.0/0")}",
        }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/dns-json");
        request.Headers.UserAgent.ParseAdd("TorrServeNT-Windows");

        using var timeout = new CancellationTokenSource(_dohTimeout);
        try
        {
            using var response = await _dohClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new TmdbSecureDnsException(TmdbSecureDnsFailure.StatusError, "The DoH server returned an unexpected HTTP status.");
            if (response.Content.Headers.ContentLength is long declared && declared > TmdbSecureDnsPolicy.MaxDohResponseBytes)
                throw new TmdbSecureDnsException(TmdbSecureDnsFailure.TooLarge, "The DoH response exceeded the allowed size.");

            var payload = await ReadBoundedStringAsync(response.Content, timeout.Token).ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            var resolution = ParseDohResponse(payload, host, now);
            if (resolution.TtlSeconds > 0)
            {
                CacheResolution(resolution);
            }
            return resolution;
        }
        catch (TmdbSecureDnsException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            throw new TmdbSecureDnsException(TmdbSecureDnsFailure.Timeout, "The TMDB Secure DNS lookup timed out.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new TmdbSecureDnsException(TmdbSecureDnsFailure.Network, "The TMDB Secure DNS lookup was cancelled.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new TmdbSecureDnsException(TmdbSecureDnsFailure.Network, "The DoH server could not be reached.", ex);
        }
    }

    private void CacheResolution(TmdbDnsResolution resolution)
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var pair in _cache)
        {
            if (pair.Value.ExpiresAtUtc <= now)
                _cache.TryRemove(new KeyValuePair<string, TmdbDnsResolution>(pair.Key, pair.Value));
        }
        // Only two hosts are eligible; this bound is defensive if the policy grows.
        if (_cache.Count >= 32 && !_cache.ContainsKey(resolution.Host))
            _cache.Clear();
        _cache[resolution.Host] = resolution;
    }

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[2048];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > TmdbSecureDnsPolicy.MaxDohResponseBytes)
                throw new TmdbSecureDnsException(TmdbSecureDnsFailure.TooLarge, "The DoH response exceeded the allowed size.");
            buffer.Write(chunk, 0, read);
        }
        try
        {
            return StrictUtf8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (DecoderFallbackException ex)
        {
            throw new TmdbSecureDnsException(TmdbSecureDnsFailure.MalformedResponse, "The DoH response was not valid UTF-8.", ex);
        }
    }

    private static TmdbDnsResolution ParseDohResponse(string json, string host, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw Malformed("The DoH response was empty.");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw Malformed("The DoH response was not valid JSON.", ex);
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Malformed("The DoH response was not a JSON object.");
            if (!root.TryGetProperty("Status", out var statusElement) || !statusElement.TryGetInt32(out var status))
                throw Malformed("The DoH response did not contain a DNS status.");
            if (status == 3) throw new TmdbSecureDnsException(TmdbSecureDnsFailure.NxDomain, "The DoH server reported NXDOMAIN.");
            if (status == 2) throw new TmdbSecureDnsException(TmdbSecureDnsFailure.ServerFailure, "The DoH server reported SERVFAIL.");
            if (status == 5) throw new TmdbSecureDnsException(TmdbSecureDnsFailure.Refused, "The DoH server refused the query.");
            if (status != 0)
                throw new TmdbSecureDnsException(TmdbSecureDnsFailure.ServerFailure, $"The DoH server returned DNS status {status}.");

            if (root.TryGetProperty("TC", out var tcElement) && tcElement.ValueKind == JsonValueKind.True)
                throw new TmdbSecureDnsException(TmdbSecureDnsFailure.Truncated, "The DoH response was truncated.");
            if (!root.TryGetProperty("Answer", out var answerElement) || answerElement.ValueKind == JsonValueKind.Null)
                throw new TmdbSecureDnsException(TmdbSecureDnsFailure.NoPublicAddress, "The DoH response contained no answers.");
            if (answerElement.ValueKind != JsonValueKind.Array)
                throw Malformed("The DoH answer section was not an array.");

            var cnames = new Dictionary<string, string>(StringComparer.Ordinal);
            var aRecords = new List<(string Owner, IPAddress Address, int Ttl)>();
            foreach (var item in answerElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw Malformed("The DoH answer contained a non-object entry.");
                if (!item.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
                    throw Malformed("A DoH answer was missing its owner name.");
                var owner = TmdbSecureDnsPolicy.NormalizeDnsName(nameElement.GetString());
                if (owner is null) throw Malformed("A DoH answer had an invalid owner name.");
                if (!item.TryGetProperty("type", out var typeElement) || !typeElement.TryGetInt32(out var type))
                    throw Malformed("A DoH answer was missing its record type.");
                if (!item.TryGetProperty("TTL", out var ttlElement) || !ttlElement.TryGetInt32(out var ttl) || ttl < 0)
                    throw Malformed("A DoH answer had an invalid TTL.");
                if (type != 1 && type != 5) continue;
                if (!item.TryGetProperty("data", out var dataElement) || dataElement.ValueKind != JsonValueKind.String)
                    throw Malformed("A DoH answer was missing its record data.");
                var data = dataElement.GetString();
                if (type == 5)
                {
                    var target = TmdbSecureDnsPolicy.NormalizeDnsName(data);
                    if (target is null) throw Malformed("A CNAME target was invalid.");
                    if (!cnames.TryAdd(owner, target)) throw Malformed("The DoH answer contained duplicate CNAME records.");
                }
                else
                {
                    if (!TmdbSecureDnsPolicy.TryParseCanonicalIPv4(data, out var address) || address is null)
                        throw Malformed("An A record did not contain a canonical IPv4 address.");
                    aRecords.Add((owner, address, ttl));
                }
            }

            // Follow the CNAME chain from the queried host and reject records
            // that are disconnected from that chain (response poisoning).
            var current = host;
            var chain = new HashSet<string>(StringComparer.Ordinal) { current };
            var depth = 0;
            while (cnames.TryGetValue(current, out var target))
            {
                if (!chain.Add(target)) throw Malformed("The DoH answer contained a CNAME loop.");
                if (++depth > TmdbSecureDnsPolicy.MaxCnameDepth) throw Malformed("The DoH answer contained a CNAME chain that is too long.");
                current = target;
            }
            if (cnames.Keys.Any(owner => !chain.Contains(owner)))
                throw Malformed("The DoH answer contained a CNAME outside the queried chain.");

            var addresses = new List<IPAddress>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var minTtl = int.MaxValue;
            foreach (var record in aRecords)
            {
                if (!string.Equals(record.Owner, current, StringComparison.Ordinal))
                    throw Malformed("The DoH answer contained an A record for an unrelated name.");
                if (!TmdbSecureDnsPolicy.IsPublicIPv4Address(record.Address)) continue;
                if (seen.Add(record.Address.ToString()))
                {
                    addresses.Add(record.Address);
                    minTtl = Math.Min(minTtl, TmdbSecureDnsPolicy.ClampTtl(record.Ttl));
                }
            }
            if (addresses.Count == 0)
                throw new TmdbSecureDnsException(TmdbSecureDnsFailure.NoPublicAddress, "The DoH answer contained no public IPv4 address.");

            var ttlSeconds = minTtl == int.MaxValue ? 0 : minTtl;
            return new TmdbDnsResolution(host, addresses, ttlSeconds, now + TimeSpan.FromSeconds(ttlSeconds));
        }
    }

    private static TmdbSecureDnsException Malformed(string message, Exception? inner = null)
        => new(TmdbSecureDnsFailure.MalformedResponse, message, inner);
}
