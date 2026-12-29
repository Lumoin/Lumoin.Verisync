namespace Lumoin.Verisync.DecisionTable;

/// <summary>
/// What one write from one site costs on each protocol path, computed from quorum sizes and distances alone.
/// </summary>
/// <param name="Site">The replica index the write originates at.</param>
/// <param name="Region">The region that replica sits in.</param>
/// <param name="FastQuorumRoundTrip">
/// One round trip to the nearest replica that completes a Fast CASPaxos fast quorum, which is what the shipped
/// proposer pays for an uncontended fast write because it settles a phase on its first quorum.
/// </param>
/// <param name="MajorityRoundTrip">One round trip to the nearest replica that completes a strict majority.</param>
/// <param name="ClassicRoundTrip">A Fast CASPaxos classic recovery, which is two round trips at the majority radius.</param>
/// <param name="QuePaxaLeaderRoundTrip">
/// A QuePaxa believed leader's uncontended commit, which is one step and therefore one round trip at the
/// majority radius.
/// </param>
/// <param name="QuePaxaNonLeaderRoundTrip">
/// A QuePaxa non-leader's uncontended commit, which is three steps at the same radius.
/// </param>
/// <remarks>
/// Every field is exact and free. Nothing here is simulated, and nothing here is contention-shaped: these are
/// the cells the campaign computes rather than measures, and they are reported separately from the measured
/// ones for exactly that reason.
/// </remarks>
internal sealed record ComputedSiteCost(
    int Site,
    string Region,
    long FastQuorumRoundTrip,
    long MajorityRoundTrip,
    long ClassicRoundTrip,
    long QuePaxaLeaderRoundTrip,
    long QuePaxaNonLeaderRoundTrip)
{
    /// <summary>
    /// The fast path's cost as a fraction of a classic round. Above one the ordering has inverted and the
    /// leaderless fast path is the slower mode at this site. Both legs are first-quorum radii, which is how the
    /// shipped proposer is paced on both paths.
    /// </summary>
    public double FastOverClassic => (double)FastQuorumRoundTrip / ClassicRoundTrip;
}
