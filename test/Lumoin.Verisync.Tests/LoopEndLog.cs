using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>Keeps every status a runner tells its host at the end of its loop.</summary>
internal sealed class LoopEndLog
{
    /// <summary>The statuses, in the order of the calls.</summary>
    public List<LoopStatus> Statuses { get; } = [];


    /// <summary>The delegate for the end of the loop.</summary>
    /// <param name="status">The ended status.</param>
    public void Observe(LoopStatus status) => Statuses.Add(status);
}
