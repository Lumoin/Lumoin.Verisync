using Lumoin.Verisync.Core;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Ends a test's wait together with the run it depends on, so a run that ends early or a task nobody will complete
/// fails the test instead of leaving it waiting.
/// </summary>
internal static class RunEnds
{
    /// <summary>
    /// Awaits a signal that the given run sets on its way. A run that ends without setting it ends the wait too, with
    /// the run's own failure or with an assertion.
    /// </summary>
    /// <param name="signal">The signal.</param>
    /// <param name="run">The run that sets the signal before it ends.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task SignalledAsync(Task signal, Task run, CancellationToken cancellationToken)
    {
        _ = await Task.WhenAny(signal, run).WaitAsync(cancellationToken).ConfigureAwait(false);
        if(!signal.IsCompleted)
        {
            await run.ConfigureAwait(false);
            Assert.Fail("The run ended without the signal.");
        }

        await signal.ConfigureAwait(false);
    }


    /// <summary>Awaits a signal as the other overload does and returns its value.</summary>
    /// <typeparam name="TResult">The type of the signal's value.</typeparam>
    /// <param name="signal">The signal.</param>
    /// <param name="run">The run that sets the signal before it ends.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The signal's value.</returns>
    public static async Task<TResult> SignalledAsync<TResult>(Task<TResult> signal, Task run, CancellationToken cancellationToken)
    {
        await SignalledAsync((Task)signal, run, cancellationToken).ConfigureAwait(false);

        return await signal.ConfigureAwait(false);
    }


    /// <summary>
    /// Completes a runner's queue and asserts that it refuses a further call at once. A loop ends on its completed
    /// queue only, so a queue that is still open would leave the wait for the loop open too.
    /// </summary>
    /// <typeparam name="TValue">The type of the runner's values.</typeparam>
    /// <param name="runner">The runner.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static void Complete<TValue>(QuePaxaVersionedRunner<TValue> runner, CancellationToken cancellationToken)
    {
        runner.Complete();
        AssertClosed(runner, cancellationToken);
    }


    /// <summary>Completes a runner's queue as the other overload does.</summary>
    /// <typeparam name="TCommand">The type of the runner's commands.</typeparam>
    /// <param name="runner">The runner.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static void Complete<TCommand>(RaftRunner<TCommand> runner, CancellationToken cancellationToken)
    {
        runner.Complete();
        AssertClosed(runner, cancellationToken);
    }


    /// <summary>
    /// Asserts that a runner whose loop has ended refuses a further call at once. A loop's end closes the queue in the
    /// step that completes the open calls, so an open queue would leave the wait for such a call open too.
    /// </summary>
    /// <typeparam name="TValue">The type of the runner's values.</typeparam>
    /// <param name="runner">The runner.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static void AssertClosed<TValue>(QuePaxaVersionedRunner<TValue> runner, CancellationToken cancellationToken)
    {
        AssertRefusedByAClosedQueue(runner.MakeDurableAsync(cancellationToken).AsTask());
    }


    /// <summary>Asserts that a runner refuses a further call as the other overload does.</summary>
    /// <typeparam name="TCommand">The type of the runner's commands.</typeparam>
    /// <param name="runner">The runner.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static void AssertClosed<TCommand>(RaftRunner<TCommand> runner, CancellationToken cancellationToken)
    {
        AssertRefusedByAClosedQueue(runner.TriggerHeartbeatAsync(cancellationToken).AsTask());
    }


    /// <summary>
    /// Disposes a session under its run and asserts that its queue refuses a further envelope at once, because the run
    /// ends on its completed queue only.
    /// </summary>
    /// <typeparam name="TElement">The type of the session's elements.</typeparam>
    /// <param name="session">The session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static void Dispose<TElement>(AntiEntropySession<TElement> session, CancellationToken cancellationToken)
    {
        session.Dispose();
        AssertRefusedByAClosedQueue(session.SubmitAsync(ReconciliationEnvelope<TElement>.ForContinue(new ReconciliationContinue()), cancellationToken).AsTask());
    }

    /// <summary>Asserts that a call was refused at once by a closed queue. A cancelled call shows nothing, and its token ends the run as well.</summary>
    private static void AssertRefusedByAClosedQueue(Task late)
    {
        if(late.IsCanceled)
        {
            return;
        }

        Assert.IsInstanceOfType<ChannelClosedException>(late.Exception?.InnerException, "A completed queue has to refuse a further call at once.");
    }


    /// <summary>
    /// Asserts that a task has completed and returns it. It is for a task that the code under test completes before the
    /// step that returned to the test, so one that is still open would never complete or belongs to a run that started.
    /// </summary>
    /// <typeparam name="TTask">The type of the task.</typeparam>
    /// <param name="task">The task.</param>
    /// <returns>The same task.</returns>
    public static TTask Settled<TTask>(TTask task) where TTask: Task
    {
        Assert.IsTrue(task.IsCompleted, "The task had to be completed by now, and nothing is left that would complete it.");

        return task;
    }
}