using System.IO.Pipelines;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// A pipe reader over another one that counts the reads and the advances made through it. It refuses a read issued
/// after it has handed out the end of the channel, so a reader that reads on fails at once instead of looping.
/// </summary>
/// <param name="inner">The pipe reader that supplies the bytes.</param>
internal sealed class ObservingPipeReader(PipeReader inner): PipeReader
{
    /// <summary>Whether a result carrying the end of the channel has been handed out.</summary>
    private bool hasHandedOutTheEnd;


    /// <summary>The number of reads issued.</summary>
    public int Reads { get; private set; }


    /// <summary>The number of advances made.</summary>
    public int Advances { get; private set; }


    /// <summary>The completion handed to the caller of <see cref="CompleteAsync"/>, or null to complete at once.</summary>
    public TaskCompletionSource? PendingCompletion { get; init; }


    /// <inheritdoc/>
    public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        if(hasHandedOutTheEnd)
        {
            throw new InvalidOperationException("Read past the end.");
        }

        Reads++;
        ReadResult result = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        hasHandedOutTheEnd = result.IsCompleted;

        return result;
    }


    /// <inheritdoc/>
    public override bool TryRead(out ReadResult result) => inner.TryRead(out result);


    /// <inheritdoc/>
    public override void AdvanceTo(SequencePosition consumed)
    {
        Advances++;
        inner.AdvanceTo(consumed);
    }


    /// <inheritdoc/>
    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        Advances++;
        inner.AdvanceTo(consumed, examined);
    }


    /// <inheritdoc/>
    public override void CancelPendingRead() => inner.CancelPendingRead();


    /// <inheritdoc/>
    public override void Complete(Exception? exception = null) => inner.Complete(exception);


    /// <inheritdoc/>
    public override ValueTask CompleteAsync(Exception? exception = null)
    {
        inner.Complete(exception);

        return PendingCompletion is { } pending ? new ValueTask(pending.Task) : ValueTask.CompletedTask;
    }
}
