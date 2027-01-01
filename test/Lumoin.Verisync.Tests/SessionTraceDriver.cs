using Lumoin.Verisync.Core;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Runs a scenario between two real session ends and records what they say to each other.
/// </summary>
/// <remarks>
/// A session is one loop over one queue, and what it sends follows from the order of its input alone. Handing over one
/// frame at a time, the oldest first, and waiting until it is handled therefore makes a recording that every run repeats.
/// </remarks>
internal static class SessionTraceDriver
{
    /// <summary>Records a scenario one delivered frame at a time.</summary>
    /// <param name="scenario">The scenario.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The recording.</returns>
    [SuppressMessage("Usage", "CA2025:Ensure tasks using IDisposable instances complete before the instances are disposed", Justification = "Both runs are awaited before the sessions leave their scope.")]
    public static async Task<SessionTraceRecording> RecordAsync(SessionTraceScenario scenario, CancellationToken cancellationToken)
    {
        (SessionTraceEnd initiator, SessionTraceEnd responder) = CreateEnds(scenario);
        using(initiator)
        using(responder)
        {
            int batches = ReconciliationPacing.BatchesToDecode(ReconciliationSessionProbe.Contract, initiator.Probe.Items, responder.Probe.Items, ReconciliationSessionProbe.BatchSize);
            int batchesSent = 0;
            TaskCompletionSource symbolsSent = new(TaskCreationOptions.RunContinuationsAsynchronously);

            //Every delivery is waited for before the next one, so one loop at a time adds to the wire and to the records.
            Queue<(SessionTraceEnd Receiver, ReconciliationEnvelope<string> Envelope)> wire = [];
            initiator.Probe.Transport = (envelope, _) =>
            {
                initiator.Say(envelope, responder);
                wire.Enqueue((responder, envelope));

                return ValueTask.CompletedTask;
            };

            responder.Probe.Transport = (envelope, _) =>
            {
                responder.Say(envelope, initiator);
                wire.Enqueue((initiator, envelope));
                if(envelope.Symbols is not null && ++batchesSent == batches)
                {
                    symbolsSent.SetResult();
                }

                return ValueTask.CompletedTask;
            };

            //Each run sends its opening before it returns its task.
            Task responderRun = responder.Probe.RunAsync(cancellationToken);
            Task initiatorRun = initiator.Probe.RunAsync(cancellationToken);
            int openingLength = initiator.Said.Count;
            int delivered = 0;
            while(wire.TryDequeue(out (SessionTraceEnd Receiver, ReconciliationEnvelope<string> Envelope) next))
            {
                bool isCounted = next.Envelope.Symbols is null;
                if(isCounted && delivered == scenario.DeliveriesBeforeCut)
                {
                    break;
                }

                if(isCounted)
                {
                    delivered++;
                    next.Receiver.Received++;
                }

                try
                {
                    await next.Receiver.Probe.Session.SubmitAndWaitAsync(next.Envelope, cancellationToken).ConfigureAwait(false);
                }
                catch(ChannelClosedException)
                {
                    //The receiver has ended, so the frame is lost as it is on a socket. How the run ended is read below.
                }

                //A trigger has no wait of its own, so the symbols are waited for by the frames they leave as.
                if(isCounted && next.Receiver == responder && responder.Received == openingLength)
                {
                    await ReconciliationPacing.TriggerAsync(responder.Probe.Session, batches, ReconciliationSessionProbe.BatchSize, cancellationToken).ConfigureAwait(false);
                    await RunEnds.SignalledAsync(symbolsSent.Task, responderRun, cancellationToken).ConfigureAwait(false);
                }
            }

            initiator.Probe.Session.Complete();
            responder.Probe.Session.Complete();

            return await EndAsync(scenario, initiator, initiatorRun, responder, responderRun).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Runs a scenario that lands with each end submitting straight to the other, so the two loops overlap as the
    /// scheduler has it. What a sender had received at a send is not known then, and every frame's count is zero.
    /// </summary>
    /// <param name="scenario">The scenario.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The recording.</returns>
    public static async Task<SessionTraceRecording> RunFreelyAsync(SessionTraceScenario scenario, CancellationToken cancellationToken)
    {
        (SessionTraceEnd initiator, SessionTraceEnd responder) = CreateEnds(scenario);
        using(initiator)
        using(responder)
        {
            initiator.Probe.Transport = (envelope, _) =>
            {
                initiator.Say(envelope, responder);

                return ValueTask.CompletedTask;
            };

            responder.Probe.Transport = (envelope, _) =>
            {
                responder.Say(envelope, initiator);

                return ValueTask.CompletedTask;
            };

            await ReconciliationSessionProbe.RunPairAsync(initiator.Probe, responder.Probe, cancellationToken).ConfigureAwait(false);

            return await EndAsync(scenario, initiator, Task.CompletedTask, responder, Task.CompletedTask).ConfigureAwait(false);
        }
    }


    /// <summary>Creates the two ends of a scenario, which are not connected yet.</summary>
    private static (SessionTraceEnd Initiator, SessionTraceEnd Responder) CreateEnds(SessionTraceScenario scenario)
    {
        (ReconciliationSessionProbe initiator, ReconciliationSessionProbe responder) = ReconciliationSessionProbe.CreatePair(
            scenario.IsRemoveAware,
            scenario.InitiatorItems,
            scenario.InitiatorRemoved,
            scenario.ResponderItems,
            scenario.ResponderRemoved,
            scenario.MaxTransferPartEntries);

        return (
            new SessionTraceEnd(initiator, scenario.InitiatorChannelRefuses, isDropRefused: false),
            new SessionTraceEnd(responder, channelRefuses: null, scenario.IsDropRefused));
    }


    /// <summary>Awaits both runs and gathers the recording.</summary>
    private static async Task<SessionTraceRecording> EndAsync(SessionTraceScenario scenario, SessionTraceEnd initiator, Task initiatorRun, SessionTraceEnd responder, Task responderRun)
    {
        SessionTraceEndState initiatorState = await initiator.EndAsync(initiatorRun).ConfigureAwait(false);
        SessionTraceEndState responderState = await responder.EndAsync(responderRun).ConfigureAwait(false);

        return new SessionTraceRecording(scenario, [.. initiator.Said], [.. responder.Said], initiatorState, responderState);
    }
}
