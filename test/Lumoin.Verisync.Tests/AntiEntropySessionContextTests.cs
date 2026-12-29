using Lumoin.Base;
using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// A session never resumes on a synchronization context: not on its caller's, and not on one a synchronous part of a
/// host call left current on the session's own thread.
/// </summary>
[TestClass]
internal sealed class AntiEntropySessionContextTests
{
    /// <summary>The test context supplying cancellation.</summary>
    public TestContext TestContext { get; set; } = null!;


    /// <summary>
    /// A host call leaves a context current and the same or a later host call stays unfinished; finishing it posts
    /// nothing to that context.
    /// </summary>
    /// <param name="shape">Which call leaves the context and which one stays unfinished.</param>
    [TestMethod]
    [DataRow("resolver, then the push")]
    [DataRow("resolver, then the fetch")]
    [DataRow("resolver, then the completion frame")]
    [DataRow("resolver, then the completion frame after a push")]
    [DataRow("push of two entries")]
    [DataRow("local drops of the decode")]
    [DataRow("context merge of the initiator")]
    [DataRow("item dot reader, then the continue frame")]
    [DataRow("item dot reader, then the answer")]
    [DataRow("applied push")]
    [DataRow("applied answer, then the drop")]
    [DataRow("applied answer, then the continue frame")]
    [DataRow("applied answer, then the completion frame")]
    [DataRow("applied push, then the continue frame")]
    [DataRow("refused push, then the refusal")]
    [DataRow("applied drop")]
    [DataRow("refused drop, then the refusal")]
    [DataRow("context merge of the responder")]
    [DataRow("refused merge, then the refusal")]
    [DataRow("context merge, then the landed answer")]
    [DataRow("refusal that does not fit, then the second one")]
    public async Task AHandlerDoesNotResumeOnAContextAHostCallLeftCurrent(string shape)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        HeldHostCall held = new();
        using ReconciliationSessionProbe probe = await ArrangeAsync(shape, held, cancellationToken).ConfigureAwait(false);
        probe.Session.Complete();

        held.Follow();
        Task run = probe.RunAsync(cancellationToken);
        await RunEnds.SignalledAsync(held.Suspended, run, cancellationToken).ConfigureAwait(false);
        held.Release(run);
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Type? expected = shape == "refusal that does not fit, then the second one" ? typeof(ReconciliationTransferTooLargeException) : null;
        Assert.AreEqual(expected, run.Exception?.InnerException?.GetType());
        Assert.AreEqual(0, held.Context.Posts);
    }


    /// <summary>
    /// The enumeration of a pinned snapshot leaves a context current and the frame that follows it stays unfinished;
    /// finishing it posts nothing to that context.
    /// </summary>
    /// <param name="role">The side that enumerates: an initiator ahead of its done signal, a responder ahead of its symbols.</param>
    [TestMethod]
    [DataRow(AntiEntropyRole.Initiator)]
    [DataRow(AntiEntropyRole.Responder)]
    public async Task AHandlerDoesNotResumeOnAContextAnEnumerationLeftCurrent(AntiEntropyRole role)
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        HeldHostCall held = new();
        ReadOnlyMemory<byte>[] items = [ReconciliationSessionProbe.SharedItem];
        EnumerateReconciliationItemsDelegate enumerate = (visit, _) =>
        {
            visit(items[0].Span);
            held.LeaveContext();
        };
        using AntiEntropySession<string> session = new(role, ReconciliationSessionProbe.Contract, enumerate, ReconciliationSessionProbe.BatchSize, ReconciliationTestLimits.MaxAbsorbedSymbols, ReconciliationTestLimits.MaxCounterAdvance, ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared);
        await session.SubmitAsync(ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract)), cancellationToken).ConfigureAwait(false);
        if(role == AntiEntropyRole.Initiator)
        {
            await ReconciliationPacing.SubmitSymbolsToDecodeAsync(session, ReconciliationSessionProbe.Contract, items, items, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await session.TriggerBatchAsync(ReconciliationSessionProbe.BatchSize, cancellationToken).ConfigureAwait(false);
        }

        session.Complete();
        SendReconciliationEnvelopeDelegate<string> send = (envelope, _) => envelope.Done is not null || envelope.Symbols is not null ? held.Hold() : ValueTask.CompletedTask;

        held.Follow();
        Task run = session.RunAsync(send, (_, _) => ReconciliationDifferenceResolution.Empty, _ => [], cancellationToken: cancellationToken);
        await RunEnds.SignalledAsync(held.Suspended, run, cancellationToken).ConfigureAwait(false);
        held.Release(run);
        await run.ConfigureAwait(false);

        Assert.AreEqual(0, held.Context.Posts);
    }


    /// <summary>A submission that waits for its handling does not resume on the context it was made from.</summary>
    [TestMethod]
    public async Task AnAwaitedSubmissionDoesNotResumeOnTheCallersContext()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        PostCountingSynchronizationContext context = new();
        using ReconciliationSessionProbe responder = new(AntiEntropyRole.Responder, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        ReconciliationEnvelope<string> offer = ReconciliationEnvelope<string>.ForOffer(ReconciliationOffer.FromContract(ReconciliationSessionProbe.Contract));

        Task wait = context.Start(() => responder.Session.SubmitAndWaitAsync(offer, cancellationToken).AsTask());
        Assert.IsFalse(wait.IsCompleted);
        responder.Session.Complete();
        await responder.RunAsync(cancellationToken).ConfigureAwait(false);
        await wait.ConfigureAwait(false);

        Assert.AreEqual(0, context.Posts);
    }


    /// <summary>
    /// An offer that does not fit is refused to the peer from the caller's thread, and nothing that awaits the unfinished
    /// send of the refusal resumes on the caller's context.
    /// </summary>
    [TestMethod]
    public async Task ARefusalOfAnOfferThatDoesNotFitDoesNotResumeOnTheCallersContext()
    {
        CancellationToken cancellationToken = TestContext.CancellationToken;
        PostCountingSynchronizationContext context = new();
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ReconciliationSessionProbe initiator = new(AntiEntropyRole.Initiator, isRemoveAware: false, ReconciliationSessionProbe.SharedItem);
        initiator.Transport = (envelope, _) => envelope.Offer is not null
            ? ValueTask.FromException(new MessageTooLargeException(100, 64))
            : new ValueTask(gate.Task);

        Task run = context.Start(() => initiator.RunAsync(cancellationToken));
        Assert.IsFalse(run.IsCompleted, "The refusal has to be unfinished for this test to reach its case.");
        gate.SetResult();
        _ = await Assert.ThrowsExactlyAsync<ReconciliationTransferTooLargeException>(() => run).ConfigureAwait(false);

        Assert.HasCount(1, initiator.Answers);
        Assert.AreEqual(0, context.Posts);
    }


    /// <summary>Creates the session of a shape with its host calls arranged and its frames queued.</summary>
    /// <param name="shape">The shape.</param>
    /// <param name="held">The call that leaves the context and stays unfinished.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The probe.</returns>
    private static async Task<ReconciliationSessionProbe> ArrangeAsync(string shape, HeldHostCall held, CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> shared = ReconciliationSessionProbe.SharedItem;
        ReadOnlyMemory<byte> first = ReconciliationSessionProbe.InitiatorItem;
        ReadOnlyMemory<byte> second = ReconciliationSessionProbe.ResponderItem;
        switch(shape)
        {
            case "resolver, then the push":
            {
                ReconciliationSessionProbe probe = Initiator(isRemoveAware: false, fetch: [], push: [shared]);
                probe.ResolverEntry = held.LeaveContext;
                probe.Transport = (envelope, _) => envelope.Elements is not null ? held.Hold() : ValueTask.CompletedTask;
                await probe.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);

                return probe;
            }
            case "resolver, then the fetch":
            {
                ReconciliationSessionProbe probe = Initiator(isRemoveAware: false, fetch: [second], push: []);
                probe.ResolverEntry = held.LeaveContext;
                probe.Transport = (envelope, _) => envelope.Fetch is not null ? held.Hold() : ValueTask.CompletedTask;
                await probe.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);

                return probe;
            }
            case "resolver, then the completion frame":
            case "resolver, then the completion frame after a push":
            {
                ReconciliationSessionProbe probe = Initiator(isRemoveAware: false, fetch: [], push: shape.EndsWith("push", StringComparison.Ordinal) ? [shared] : []);
                probe.ResolverEntry = held.LeaveContext;
                probe.Transport = (envelope, _) => envelope.Completion is not null ? held.Hold() : ValueTask.CompletedTask;
                await probe.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);

                return probe;
            }
            case "push of two entries":
            {
                ReconciliationSessionProbe probe = new(AntiEntropyRole.Initiator, isRemoveAware: false, shared, first);
                probe.Resolution = new ReconciliationDifferenceResolution([], [shared, first], []);
                probe.Transport = (envelope, _) =>
                {
                    if(envelope.Elements is null)
                    {
                        return ValueTask.CompletedTask;
                    }

                    held.LeaveContext();

                    return held.Hold();
                };
                await probe.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);

                return probe;
            }
            case "local drops of the decode":
            {
                ReconciliationSessionProbe probe = Initiator(isRemoveAware: true, fetch: [], push: []);
                probe.Resolution = new ReconciliationDifferenceResolution([], [], [ReconciliationSessionProbe.Dot]);
                probe.DropsHook = (_, _) =>
                {
                    held.LeaveContext();

                    return held.Hold();
                };
                await probe.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);

                return probe;
            }
            case "context merge of the initiator":
            {
                ReconciliationSessionProbe probe = Initiator(isRemoveAware: true, fetch: [], push: []);
                probe.MergeHook = (_, _) =>
                {
                    held.LeaveContext();

                    return held.Hold();
                };
                await probe.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);

                return probe;
            }
            case "item dot reader, then the continue frame":
            case "item dot reader, then the answer":
            {
                bool isWhole = shape.EndsWith("answer", StringComparison.Ordinal);
                ReconciliationSessionProbe probe = new(AntiEntropyRole.Responder, isRemoveAware: true, shared);
                probe.ItemDotReader = item =>
                {
                    held.LeaveContext();

                    return ReconciliationSessionProbe.DotOf(item);
                };
                probe.Transport = (envelope, _) => envelope.Continue is not null || envelope.Elements is not null ? held.Hold() : ValueTask.CompletedTask;
                await probe.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
                await probe.SubmitFetchAsync(isWhole, cancellationToken, shared).ConfigureAwait(false);

                return probe;
            }
            case "applied push":
            case "applied push, then the continue frame":
            case "refused push, then the refusal":
            case "refusal that does not fit, then the second one":
            {
                ReconciliationSessionProbe probe = new(AntiEntropyRole.Responder, isRemoveAware: false, shared);
                await probe.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
                await probe.SubmitElementsAsync(shape != "applied push, then the continue frame", cancellationToken, first).ConfigureAwait(false);
                if(shape == "applied push")
                {
                    probe.ElementsHook = (_, _, _) =>
                    {
                        held.LeaveContext();

                        return held.Hold();
                    };
                }
                else if(shape == "applied push, then the continue frame")
                {
                    probe.ElementsHook = (_, _, _) =>
                    {
                        held.LeaveContext();

                        return ValueTask.CompletedTask;
                    };
                    probe.Transport = (envelope, _) => envelope.Continue is not null ? held.Hold() : ValueTask.CompletedTask;
                }
                else if(shape == "refused push, then the refusal")
                {
                    probe.ElementsHook = (_, _, _) =>
                    {
                        held.LeaveContext();

                        throw new ReconciliationRefusedException("The host is full.");
                    };
                    probe.Transport = (envelope, _) => envelope.CompletionAnswer is not null ? held.Hold() : ValueTask.CompletedTask;
                }
                else
                {
                    probe.ElementsFault = new ReconciliationRefusedException("The host is full.");
                    probe.Transport = (envelope, _) =>
                    {
                        if(envelope.CompletionAnswer is null)
                        {
                            return ValueTask.CompletedTask;
                        }

                        if(probe.Answers.Count > 1)
                        {
                            return held.Hold();
                        }

                        held.LeaveContext();

                        return ValueTask.FromException(new MessageTooLargeException(100, 64));
                    };
                }

                return probe;
            }
            case "applied answer, then the drop":
            case "applied answer, then the continue frame":
            case "applied answer, then the completion frame":
            {
                bool isDropping = shape.EndsWith("drop", StringComparison.Ordinal);
                bool isWhole = !shape.EndsWith("continue frame", StringComparison.Ordinal);
                ReconciliationSessionProbe probe = new(AntiEntropyRole.Initiator, isDropping, [shared], isDropping ? [second] : [], ReconciliationTestLimits.MaxTransferPartEntries, BaseMemoryPool.Shared);
                probe.Resolution = new ReconciliationDifferenceResolution(isWhole ? [second] : [second, first], [], []);
                probe.ElementsHook = (_, _, _) =>
                {
                    held.LeaveContext();

                    return ValueTask.CompletedTask;
                };
                probe.Transport = (envelope, _) => (isDropping ? envelope.Drop is not null : isWhole ? envelope.Completion is not null : envelope.Continue is not null)
                    ? held.Hold()
                    : ValueTask.CompletedTask;
                await probe.SubmitDecodeAsync(cancellationToken).ConfigureAwait(false);
                await probe.SubmitElementsAsync(isWhole, cancellationToken, second).ConfigureAwait(false);

                return probe;
            }
            case "applied drop":
            case "refused drop, then the refusal":
            {
                ReconciliationSessionProbe probe = new(AntiEntropyRole.Responder, isRemoveAware: true, shared);
                if(shape == "applied drop")
                {
                    probe.DropsHook = (_, _) =>
                    {
                        held.LeaveContext();

                        return held.Hold();
                    };
                }
                else
                {
                    probe.DropsHook = (_, _) =>
                    {
                        held.LeaveContext();

                        throw new ReconciliationRefusedException("The host is full.");
                    };
                    probe.Transport = (envelope, _) => envelope.CompletionAnswer is not null ? held.Hold() : ValueTask.CompletedTask;
                }

                await probe.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
                await probe.SubmitFetchAsync(shared, cancellationToken).ConfigureAwait(false);
                await probe.SubmitDropAsync(cancellationToken).ConfigureAwait(false);

                return probe;
            }
            case "context merge of the responder":
            case "refused merge, then the refusal":
            case "context merge, then the landed answer":
            {
                ReconciliationSessionProbe probe = new(AntiEntropyRole.Responder, isRemoveAware: true, shared);
                probe.MergeHook = (_, _) =>
                {
                    held.LeaveContext();

                    return shape switch
                    {
                        "context merge of the responder" => held.Hold(),
                        "refused merge, then the refusal" => throw new ReconciliationRefusedException("The host is full."),
                        _ => ValueTask.CompletedTask
                    };
                };
                if(shape != "context merge of the responder")
                {
                    probe.Transport = (envelope, _) => envelope.CompletionAnswer is not null ? held.Hold() : ValueTask.CompletedTask;
                }

                await probe.SubmitDoneAsync(cancellationToken).ConfigureAwait(false);
                await probe.SubmitCompletionAsync(0, cancellationToken).ConfigureAwait(false);

                return probe;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "The shape is not arranged.");
        }
    }


    /// <summary>Creates an initiator that holds the shared item and resolves its decode as given.</summary>
    private static ReconciliationSessionProbe Initiator(bool isRemoveAware, ReadOnlyMemory<byte>[] fetch, ReadOnlyMemory<byte>[] push)
    {
        ReconciliationSessionProbe probe = new(AntiEntropyRole.Initiator, isRemoveAware, ReconciliationSessionProbe.SharedItem);
        probe.Resolution = new ReconciliationDifferenceResolution([.. fetch], [.. push], []);

        return probe;
    }
}
