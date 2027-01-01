using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// One recorded session end: the probe that runs it, the frames its channel accepted, and the hook calls that returned.
/// </summary>
/// <remarks>
/// The session's loop writes the records from inside its sends and its hooks, so another thread reads them only behind
/// something that orders the two: a delivery that was waited for, or the end of the run.
/// </remarks>
internal sealed class SessionTraceEnd: IDisposable
{
    /// <summary>Creates an end over a probe whose hooks and transport are not set.</summary>
    /// <param name="probe">The probe, which this end disposes.</param>
    /// <param name="channelRefuses">The frames the end's channel cannot carry, or none.</param>
    /// <param name="isDropRefused">Whether the end's host refuses a drop.</param>
    public SessionTraceEnd(ReconciliationSessionProbe probe, SessionTraceChannelRefusesDelegate? channelRefuses, bool isDropRefused)
    {
        Probe = probe;
        ChannelRefuses = channelRefuses;
        probe.ElementsHook = (_, foldContext, _) =>
        {
            Applied++;
            PartialFolds += foldContext.Entries.IsEmpty ? 0 : 1;

            return ValueTask.CompletedTask;
        };

        probe.DropsHook = (_, _) =>
        {
            if(isDropRefused)
            {
                HasRefused = true;

                throw new ReconciliationRefusedException("The host refuses the drop.");
            }

            Drops++;

            return ValueTask.CompletedTask;
        };

        probe.MergeHook = (_, _) =>
        {
            Merges++;

            return ValueTask.CompletedTask;
        };
    }


    /// <summary>The probe that runs the session.</summary>
    public ReconciliationSessionProbe Probe { get; }

    /// <summary>The frames the channel accepted, in order, symbol frames left out.</summary>
    public List<SessionTraceFrame> Said { get; } = [];

    /// <summary>The frames handed to the session so far, symbol frames left out. The driver counts a frame before the session handles it.</summary>
    public int Received { get; set; }

    /// <summary>The frames the end's channel cannot carry, or none.</summary>
    private SessionTraceChannelRefusesDelegate? ChannelRefuses { get; }

    /// <summary>The number of the elements frame that showed each dot to the peer, by the dot's text.</summary>
    private Dictionary<string, int> PartOfDot { get; } = [];

    /// <summary>The elements frames sent so far.</summary>
    private int PartsSent { get; set; }

    /// <summary>The calls of the elements hook that returned.</summary>
    private int Applied { get; set; }

    /// <summary>The calls of the elements hook that returned and carried a context to fold.</summary>
    private int PartialFolds { get; set; }

    /// <summary>The calls of the drop hook that returned.</summary>
    private int Drops { get; set; }

    /// <summary>The calls of the merge hook that returned.</summary>
    private int Merges { get; set; }

    /// <summary>Whether this end refused the exchange.</summary>
    private bool HasRefused { get; set; }

    /// <summary>Whether the run ended on a frame that breaks the protocol.</summary>
    private bool HasRejected { get; set; }


    /// <summary>Offers a frame to the end's channel and records it when the channel accepts it.</summary>
    /// <param name="envelope">The frame.</param>
    /// <param name="peer">The end the frame goes to.</param>
    /// <exception cref="MessageTooLargeException">Thrown when the channel cannot carry the frame.</exception>
    public void Say(ReconciliationEnvelope<string> envelope, SessionTraceEnd peer)
    {
        if(ChannelRefuses?.Invoke(envelope) == true)
        {
            throw new MessageTooLargeException(100, 64);
        }

        if(envelope.Symbols is not null)
        {
            return;
        }

        if(envelope.Elements is { } elements)
        {
            PartsSent++;
            foreach(ReconciliationElementEntry<string> entry in elements.Entries)
            {
                PartOfDot.Add(ReconciliationSessionProbe.Text(ReconciliationSessionProbe.DotOf(Convert.FromHexString(entry.Element))), PartsSent);
            }
        }

        (string kind, int number) = envelope switch
        {
            { Offer: not null } => ("offer", 0),
            { Context: not null } => ("context", 0),
            { Done: not null } => ("done", 0),
            { Continue: not null } => ("continue", 0),
            { Fetch: { } fetch } => ("fetch", fetch.IsLast ? 1 : 0),
            { Elements: { } part } => ("elements", part.IsLast ? 1 : 0),
            { Drop: { } drop } => ("drop", peer.PartThatShowed(drop)),
            { Completion: { } completion } => ("completion", completion.TransferCount),
            { CompletionAnswer: { } answer } => ("answer", answer.IsLanded ? 1 : 0),
            _ => throw new InvalidOperationException("The frame carries no payload the model has a name for.")
        };

        Said.Add(new SessionTraceFrame(kind, number, Received));
    }


    /// <summary>Awaits the end's run and returns what it left. A run that ends otherwise than by a refusal or a rejected frame fails here.</summary>
    /// <param name="run">The run, whose session has been completed.</param>
    /// <returns>What is observed of the end.</returns>
    public async Task<SessionTraceEndState> EndAsync(Task run)
    {
        try
        {
            await run.ConfigureAwait(false);
        }
        catch(ReconciliationTransferTooLargeException)
        {
            HasRefused = true;
        }
        catch(PeerProtocolException)
        {
            HasRejected = true;
        }

        return new SessionTraceEndState(Probe.Session.State, Probe.Session.IsConverged, HasRefused, HasRejected, Applied, PartialFolds, Drops, Merges);
    }


    /// <inheritdoc/>
    public void Dispose()
    {
        Probe.Dispose();
    }


    /// <summary>Returns the number of the elements frame of this end that showed the dots of a drop, which has to be one frame for all of them.</summary>
    private int PartThatShowed(ReconciliationDrop drop)
    {
        return Assert.ContainsSingle(drop.Dots.Select(dot => PartOfDot[ReconciliationSessionProbe.Text(dot)]).Distinct());
    }
}
