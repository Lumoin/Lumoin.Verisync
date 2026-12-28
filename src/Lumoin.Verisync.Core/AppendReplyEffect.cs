namespace Lumoin.Verisync.Core;

/// <summary>What an <see cref="AppendEntriesReply"/> did to a leader's bookkeeping for the follower that sent it.</summary>
internal enum AppendReplyEffect
{
    /// <summary>
    /// Nothing the leader acts on: the reply is stale, foreign or not to be believed, it ended the leadership, or
    /// the follower refused in a way that names no other run of entries to try.
    /// </summary>
    None = 0,

    /// <summary>The follower confirmed a prefix, so entries above it are due when the log holds any.</summary>
    Confirmed = 1,

    /// <summary>The next index moved back, so a longer run of entries is due.</summary>
    Retreated = 2,

    /// <summary>The follower is marked as diverged, so nothing is due to it.</summary>
    Diverged = 3
}
