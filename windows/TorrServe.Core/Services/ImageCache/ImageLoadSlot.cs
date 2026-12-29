using System;
using System.Threading;

namespace TorrServe.Core.Services;

public sealed class ImageLoadTicket
{
    internal ImageLoadTicket(int generation, CancellationTokenSource source)
    {
        Generation = generation;
        Source = source;
    }

    public int Generation { get; }
    internal CancellationTokenSource Source { get; }
    public CancellationToken Token => Source.Token;
}

/// <summary>
/// Per-Image load generation gate. Starting a new load or cancelling the slot
/// invalidates every older ticket, so a late async response can never replace
/// the image for a different item or a page that already left the tree.
/// </summary>
public sealed class ImageLoadSlot
{
    private readonly object _gate = new();
    private int _generation;
    private CancellationTokenSource? _current;

    public ImageLoadTicket Begin()
    {
        lock (_gate)
        {
            _current?.Cancel();
            _generation++;
            var source = new CancellationTokenSource();
            _current = source;
            return new ImageLoadTicket(_generation, source);
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _generation++;
            _current?.Cancel();
            _current = null;
        }
    }

    public bool IsCurrent(ImageLoadTicket ticket)
    {
        lock (_gate)
            return ReferenceEquals(_current, ticket.Source)
                   && ticket.Generation == _generation
                   && !ticket.Token.IsCancellationRequested;
    }

    public void Complete(ImageLoadTicket ticket)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_current, ticket.Source)) _current = null;
        }
        ticket.Source.Dispose();
    }
}
