using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Core.Services;

/// <summary>
/// Transport factories for PM-042. The pinned handlers connect TCP directly
/// to an already-resolved IP while leaving TLS entirely to SocketsHttpHandler:
/// SNI and certificate hostname validation therefore still use the original
/// request host (api.themoviedb.org / image.tmdb.org / dns.google).
///
/// System proxy settings are preserved: SocketsHttpHandler uses
/// HttpClient.DefaultProxy, and when a proxy is active the ConnectCallback
/// receives the proxy endpoint (which is connected normally) instead of the
/// TMDB/dns.google endpoint, so the fallback never bypasses a user proxy.
/// </summary>
public static class TmdbSecureDnsTransport
{
    private static readonly TimeSpan ConnectAttemptTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProxyOrHostConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Pinned transport for a TMDB fallback attempt.</summary>
    public static SocketsHttpHandler CreatePinnedHandler(IReadOnlyList<IPAddress> addresses)
    {
        if (addresses is null || addresses.Count == 0)
            throw new ArgumentException("At least one resolved address is required.", nameof(addresses));
        var ipv4 = new List<IPAddress>();
        foreach (var address in addresses)
            if (address is not null && address.AddressFamily == AddressFamily.InterNetwork)
                ipv4.Add(address);
        if (ipv4.Count == 0)
            throw new ArgumentException("At least one IPv4 address is required.", nameof(addresses));

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TmdbSecureDnsPolicy.FallbackConnectTimeout,
            Proxy = HttpClient.DefaultProxy,
            UseProxy = true,
            ConnectCallback = async (context, cancellationToken) =>
            {
                if (TmdbSecureDnsPolicy.IsEligibleHost(context.DnsEndPoint.Host))
                    return await ConnectToAddressesAsync(ipv4, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                return await ConnectToHostAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
            },
        };
    }

    /// <summary>
    /// DoH transport pinned to 8.8.8.8 / 8.8.4.4 for dns.google. TLS SNI and
    /// certificate validation still use the dns.google hostname. If a system
    /// proxy is active, the callback receives the proxy endpoint and the DoH
    /// request goes through the proxy instead of bypassing it.
    /// </summary>
    public static SocketsHttpHandler CreateDohHandler()
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = ConnectAttemptTimeout,
            Proxy = HttpClient.DefaultProxy,
            UseProxy = true,
            ConnectCallback = async (context, cancellationToken) =>
            {
                if (string.Equals(context.DnsEndPoint.Host, TmdbSecureDnsPolicy.DohHost, StringComparison.OrdinalIgnoreCase))
                    return await ConnectToAddressesAsync(TmdbSecureDnsPolicy.DohPinnedAddresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                return await ConnectToHostAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
            },
        };
    }

    public static HttpClient CreateDohClient()
        => new(CreateDohHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    private static async Task<Stream> ConnectToAddressesAsync(
        IReadOnlyList<IPAddress> addresses,
        int port,
        CancellationToken cancellationToken)
    {
        Exception? last = null;
        foreach (var address in addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(ConnectAttemptTimeout);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), attempt.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                throw;
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                last = new SocketException((int)SocketError.TimedOut);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                last = ex;
            }
        }
        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static async Task<Stream> ConnectToHostAsync(DnsEndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(ProxyOrHostConnectTimeout);
        try
        {
            await socket.ConnectAsync(endpoint, attempt.Token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
