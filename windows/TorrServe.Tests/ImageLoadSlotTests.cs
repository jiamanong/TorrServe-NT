using System;
using System.Threading.Tasks;
using TorrServe.Core.Services;
using Xunit;

namespace TorrServe.Tests;

public sealed class ImageLoadSlotTests
{
    [Fact]
    public void Begin_DifferentItem_CancelsPreviousAndRejectsLateTicket()
    {
        var slot = new ImageLoadSlot();

        var first = slot.Begin();
        Assert.True(slot.IsCurrent(first));
        Assert.False(first.Token.IsCancellationRequested);

        var second = slot.Begin();

        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(slot.IsCurrent(first));
        Assert.True(slot.IsCurrent(second));

        slot.Complete(first);
        Assert.True(slot.IsCurrent(second));
        Assert.False(slot.IsCurrent(first));

        slot.Complete(second);
        Assert.False(slot.IsCurrent(second));
    }

    [Fact]
    public void Cancel_OnPageLeave_InvalidatesInFlightTicket()
    {
        var slot = new ImageLoadSlot();
        var ticket = slot.Begin();

        slot.Cancel();

        Assert.True(ticket.Token.IsCancellationRequested);
        Assert.False(slot.IsCurrent(ticket));
        slot.Complete(ticket);
    }

    [Fact]
    public async Task LateResponseAfterNewItem_CannotBecomeCurrent()
    {
        var slot = new ImageLoadSlot();
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = slot.Begin();
        var firstTask = SimulateLoad(slot, first, firstGate.Task);
        var second = slot.Begin();
        var secondTask = SimulateLoad(slot, second, Task.CompletedTask);

        firstGate.SetResult();
        var outcomes = await Task.WhenAll(firstTask, secondTask);

        Assert.False(outcomes[0]);
        Assert.True(outcomes[1]);
    }

    private static async Task<bool> SimulateLoad(ImageLoadSlot slot, ImageLoadTicket ticket, Task wait)
    {
        try
        {
            await wait.WaitAsync(ticket.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        return slot.IsCurrent(ticket);
    }

    [Fact]
    public void Slot_IsThreadSafeUnderConcurrentRestarts()
    {
        var slot = new ImageLoadSlot();
        var tickets = new ImageLoadTicket[32];
        Parallel.For(0, tickets.Length, i => tickets[i] = slot.Begin());

        var current = 0;
        foreach (var ticket in tickets)
        {
            if (slot.IsCurrent(ticket)) current++;
            slot.Complete(ticket);
        }

        Assert.Equal(1, current);
        Assert.False(slot.IsCurrent(tickets[^1]) && slot.IsCurrent(tickets[0]));
    }
}
