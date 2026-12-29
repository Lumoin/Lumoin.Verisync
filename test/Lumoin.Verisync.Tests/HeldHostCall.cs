namespace Lumoin.Verisync.Tests;

/// <summary>
/// A host call that can leave a synchronization context current on its thread and can stay unfinished. It reports when
/// that thread has left the run's execution context, which is after every await over the unfinished call has taken
/// its continuation, so finishing the call afterwards resumes each of them where it asked to be resumed.
/// </summary>
/// <remarks>
/// <para>The report rests on four behaviours of the runtime that are observed and not documented.</para>
/// <list type="number">
/// <item><description>The change handler of an <see cref="AsyncLocal{T}"/> runs on the thread whose context changes.</description></item>
/// <item><description>That thread loses the mark only after the synchronous chain above the held call has returned, so
/// after every await on that chain has registered its continuation.</description></item>
/// <item><description>The reset of a pool thread's context after a work item raises the notification.</description></item>
/// <item><description>The first notification on that thread is its exit from the synchronous chain and not a context
/// swap in the middle of it, which holds because the mark is set before the run starts.</description></item>
/// </list>
/// </remarks>
internal sealed class HeldHostCall
{
    /// <summary>The source of <see cref="Suspended"/>.</summary>
    private readonly TaskCompletionSource suspended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The source of the unfinished call.</summary>
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The thread the unfinished call was made on, or zero before it was made.</summary>
    private int heldThread;

    /// <summary>Whether <see cref="Context"/> was current where the unfinished call was made.</summary>
    private bool isHeldOnContext;


    /// <summary>Creates a call that has not been made yet.</summary>
    public HeldHostCall()
    {
        Mark = new AsyncLocal<HeldHostCall?>(OnMarkChanged);
    }


    /// <summary>The context <see cref="LeaveContext"/> leaves current, which counts the continuations posted to it.</summary>
    public PostCountingSynchronizationContext Context { get; } = new();

    /// <summary>Ends once the thread that made the unfinished call has left the run.</summary>
    public Task Suspended => suspended.Task;

    /// <summary>The value that flows with the run and leaves its thread when the thread leaves the run.</summary>
    private AsyncLocal<HeldHostCall?> Mark { get; }


    /// <summary>Marks the caller's execution context, so that a run started from it afterwards carries the mark.</summary>
    public void Follow()
    {
        Mark.Value = this;
    }


    /// <summary>Makes <see cref="Context"/> current on the calling thread and leaves it there.</summary>
    public void LeaveContext()
    {
        SynchronizationContext.SetSynchronizationContext(Context);
    }


    /// <summary>Gives the task of a call that stays unfinished until <see cref="Release"/>.</summary>
    /// <returns>The unfinished task.</returns>
    public ValueTask Hold()
    {
        Volatile.Write(ref isHeldOnContext, ReferenceEquals(SynchronizationContext.Current, Context));
        Volatile.Write(ref heldThread, Environment.CurrentManagedThreadId);

        return new ValueTask(released.Task);
    }


    /// <summary>
    /// Finishes the call that <see cref="Hold"/> left unfinished, after asserting that there is something to observe:
    /// <see cref="Context"/> was current where the call was made, and the run has not ended.
    /// </summary>
    /// <param name="run">The run that waits for the call.</param>
    public void Release(Task run)
    {
        Assert.IsTrue(Volatile.Read(ref isHeldOnContext), "The context was not current where the host call was held.");
        Assert.IsFalse(run.IsCompleted, "The run ended before the held call was finished.");
        released.SetResult();
    }


    /// <summary>Reports the run suspended when the mark leaves the thread that made the unfinished call.</summary>
    private void OnMarkChanged(AsyncLocalValueChangedArgs<HeldHostCall?> change)
    {
        if(change.ThreadContextChanged && change.CurrentValue is null && Volatile.Read(ref heldThread) == Environment.CurrentManagedThreadId)
        {
            _ = suspended.TrySetResult();
        }
    }
}
