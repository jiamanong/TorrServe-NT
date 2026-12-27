using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServe.Core.Services;

/// <summary>
/// Mirrors Foundation's URLSession timeout semantics for Windows HTTP clients without
/// mutating shared <see cref="HttpClient"/> state.
/// <list type="bullet">
/// <item><c>idleTimeout</c> matches <c>URLRequest.timeoutInterval</c> /
///   <c>timeoutIntervalForRequest</c>: the request fails if no bytes are read for the given
///   interval. The timer is reset on each <see cref="ResetIdle"/> call. Use
///   <see cref="WrapStream"/> to make body reads reset the timer automatically.</item>
/// <item><c>resourceTimeout</c> matches <c>timeoutIntervalForResource</c>: the overall deadline for
///   the entire transfer; pass <see cref="Timeout.InfiniteTimeSpan"/> to disable.</item>
/// </list>
/// Callers must construct their <see cref="HttpClient"/> with
/// <c>Timeout = Timeout.InfiniteTimeSpan</c>. For finite resource deadlines that value is still
/// accepted; otherwise the supplied timeout must be at least as long as the requested
/// <c>resourceTimeout</c>. <see cref="EnsureClient"/> throws <see cref="InvalidOperationException"/>
/// if a caller-supplied <see cref="HttpClient"/> violates the contract, so the failure is surfaced
/// loudly during composition instead of silently shortening the Swift parity contract on later
/// requests. Use <see cref="CreateMetadataClient"/> / <see cref="CreateTorrentSearchClient"/> (or
/// the generic <see cref="CreateClient"/>) when wiring composition.
/// </summary>
internal sealed class HttpTimeoutPolicy : System.IDisposable
{
    public CancellationTokenSource IdleCts { get; }
    public CancellationTokenSource? ResourceCts { get; }
    public CancellationTokenSource UserCts { get; }
    public CancellationTokenSource LinkedCts { get; }
    public CancellationToken Token => LinkedCts.Token;
    public System.TimeSpan IdleTimeout => _idleTimeout;

    private readonly Timer _idleTimer;
    private readonly System.TimeSpan _idleTimeout;
    private readonly object _gate = new();
    private int _disposed;

    private HttpTimeoutPolicy(
        CancellationTokenSource idle,
        CancellationTokenSource? resource,
        CancellationTokenSource user,
        CancellationTokenSource linked,
        Timer timer,
        System.TimeSpan idleTimeout)
    {
        IdleCts = idle;
        ResourceCts = resource;
        UserCts = user;
        LinkedCts = linked;
        _idleTimer = timer;
        _idleTimeout = idleTimeout;
    }

    /// <summary>
    /// Validates that the supplied client allows requests to run longer than the longest
    /// <c>resourceTimeout</c> the caller might use, then starts an idle timer and an optional
    /// resource deadline linked to <paramref name="userToken"/>. Does not mutate
    /// <see cref="HttpClient.Timeout"/>.
    /// </summary>
    public static HttpTimeoutPolicy Start(
        HttpClient client,
        System.TimeSpan idleTimeout,
        System.TimeSpan resourceTimeout,
        CancellationToken userToken)
    {
        if (client is null) throw new System.ArgumentNullException(nameof(client));
        EnsureClient(client, resourceTimeout);

        var idle = new CancellationTokenSource();
        CancellationTokenSource? resource = null;
        if (resourceTimeout != Timeout.InfiniteTimeSpan)
            resource = new CancellationTokenSource(resourceTimeout);

        // Link idle + resource + user cancellation into a single token callers await on.
        var user = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(
            idle.Token,
            resource?.Token ?? CancellationToken.None,
            user.Token);

        var timer = new Timer(static state =>
        {
            var cts = (CancellationTokenSource)state!;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }, idle, idleTimeout, Timeout.InfiniteTimeSpan);

        return new HttpTimeoutPolicy(idle, resource, user, linked, timer, idleTimeout);
    }

    /// <summary>
    /// Builds a fresh <see cref="HttpClient"/> with <see cref="HttpClient.Timeout"/> set to
    /// <see cref="Timeout.InfiniteTimeSpan"/>. Use this in composition code so the Swift
    /// parity contract is satisfied without mutating a shared instance.
    /// </summary>
    public static HttpClient CreateClient()
        => new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Builds a fresh <see cref="HttpClient"/> suitable for use with the metadata clients
    /// (TMDB/OMDb/Kinopoisk/AniList). The Swift sources set only an idle timeout for these
    /// requests, so the .NET client must disable its built-in total deadline.
    /// </summary>
    public static HttpClient CreateMetadataClient() => CreateClient();

    /// <summary>
    /// Builds a fresh <see cref="HttpClient"/> suitable for use with <see cref="TorrentSearchClient"/>.
    /// TorrentSearch keeps a 25 s resource deadline inside <see cref="HttpTimeoutPolicy"/>, so the
    /// .NET client must disable its built-in total deadline.
    /// </summary>
    public static HttpClient CreateTorrentSearchClient() => CreateClient();

    /// <summary>
    /// Verifies that <paramref name="client"/> will not shorten the Swift parity contract.
    /// When <paramref name="resourceTimeout"/> is <see cref="Timeout.InfiniteTimeSpan"/> (Swift
    /// sets only an idle timeout for metadata clients) the client must also have
    /// <see cref="HttpClient.Timeout"/> set to <see cref="Timeout.InfiniteTimeSpan"/>; any finite
    /// <see cref="HttpClient.Timeout"/> — including the .NET default 100 s — would otherwise cap
    /// a slow-but-steady response. When <paramref name="resourceTimeout"/> is finite the client
    /// may use either <see cref="Timeout.InfiniteTimeSpan"/> or a value greater than or equal to
    /// <paramref name="resourceTimeout"/>. Throws <see cref="InvalidOperationException"/> with
    /// guidance pointing at the right factory otherwise.
    /// </summary>
    public static void EnsureClient(HttpClient client, System.TimeSpan resourceTimeout)
    {
        if (resourceTimeout == Timeout.InfiniteTimeSpan)
        {
            // Note: Timeout.InfiniteTimeSpan is TimeSpan.FromMilliseconds(-1), not MaxValue, so
            // a naive `client.Timeout >= resourceTimeout` would accept the 100s default.
            if (client.Timeout == Timeout.InfiniteTimeSpan) return;
            throw new InvalidOperationException(
                $"HttpClient.Timeout ({client.Timeout}) is finite but the call requires no " +
                $"overall deadline (resourceTimeout = Timeout.InfiniteTimeSpan, matching the " +
                $"Swift idle-only metadata contract). Construct the client with Timeout = " +
                $"Timeout.InfiniteTimeSpan via HttpTimeoutPolicy.CreateMetadataClient() (or " +
                $"CreateClient()). Mutating HttpClient.Timeout after the first request is " +
                $"unsupported, so this must be set at composition time.");
        }

        if (client.Timeout == Timeout.InfiniteTimeSpan) return;
        if (client.Timeout >= resourceTimeout) return;
        throw new InvalidOperationException(
            $"HttpClient.Timeout ({client.Timeout}) is shorter than the requested resource " +
            $"timeout ({resourceTimeout}). Construct the client with Timeout = " +
            $"Timeout.InfiniteTimeSpan via HttpTimeoutPolicy.CreateTorrentSearchClient() (or " +
            $"CreateClient()) or with a value >= {resourceTimeout}. Mutating " +
            $"HttpClient.Timeout after the first request is unsupported, so this must be set " +
            $"at composition time.");
    }

    /// <summary>Resets the idle timer; call after each successful read or when headers arrive.</summary>
    public void ResetIdle()
    {
        lock (_gate)
        {
            try { _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Wraps <paramref name="inner"/> so every successful read resets the idle timer.</summary>
    public Stream WrapStream(Stream inner) => new IdleResettingStream(inner, this);

    /// <summary>True when the caller-supplied token triggered cancellation, not the timers.</summary>
    public bool IsUserCancellation => UserCts.IsCancellationRequested
        && !IdleCts.IsCancellationRequested
        && !(ResourceCts?.IsCancellationRequested ?? false);

    /// <summary>True when the idle timer triggered cancellation.</summary>
    public bool IsIdleTimeout => IdleCts.IsCancellationRequested;

    /// <summary>True when the overall resource deadline triggered cancellation.</summary>
    public bool IsResourceTimeout => ResourceCts?.IsCancellationRequested ?? false;

    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            try { _idleTimer.Dispose(); } catch { }
            try { IdleCts.Dispose(); } catch { }
            ResourceCts?.Dispose();
            try { UserCts.Dispose(); } catch { }
            try { LinkedCts.Dispose(); } catch { }
        }
    }

    private sealed class IdleResettingStream : Stream
    {
        private readonly Stream _inner;
        private readonly HttpTimeoutPolicy _owner;

        public IdleResettingStream(Stream inner, HttpTimeoutPolicy owner)
        {
            _inner = inner;
            _owner = owner;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }
        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read > 0) _owner.ResetIdle();
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0) _owner.ResetIdle();
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            if (read > 0) _owner.ResetIdle();
            return read;
        }

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(bufferSize <= 0 ? 81920 : bufferSize);
            try
            {
                while (true)
                {
                    var read = await _inner.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    _owner.ResetIdle();
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
