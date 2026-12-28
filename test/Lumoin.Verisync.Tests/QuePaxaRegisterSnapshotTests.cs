using Lumoin.Verisync.Core;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// The register snapshot's suite. The subject is which operations hand back the instance they were asked of.
/// </summary>
[TestClass]
internal sealed class QuePaxaRegisterSnapshotTests
{
    private static QuePaxaConfiguration Configuration { get; } = QuePaxaConfiguration.CreateGenesis(Membership.Of(Replica(1), Replica(2), Replica(3)));


    [TestMethod]
    public void WatchingTheVersionAlreadyWatchedIsTheSameSnapshot()
    {
        QuePaxaRegisterSnapshot<string> watching = QuePaxaRegisterSnapshot<string>.AtGenesis(Configuration, TimeSpan.Zero).WatchingInstance();

        Assert.AreEqual(RegisterVersion.First, watching.WatchedVersion);
        Assert.AreSame(watching, watching.WatchingInstance());
    }


    [TestMethod]
    public void UnwatchingASnapshotThatWatchesNothingIsTheSameSnapshot()
    {
        QuePaxaRegisterSnapshot<string> unwatched = QuePaxaRegisterSnapshot<string>.AtGenesis(Configuration, TimeSpan.Zero);

        Assert.IsNull(unwatched.WatchedVersion);
        Assert.AreSame(unwatched, unwatched.Unwatched());
    }


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
