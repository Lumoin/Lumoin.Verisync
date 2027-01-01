namespace Lumoin.Verisync.Tests;

/// <summary>
/// One exchange to record: what the two ends hold, how large their parts are, and what goes wrong. Everything a session
/// sends in it follows from these values.
/// </summary>
/// <param name="Name">The name the model selects the recording by.</param>
/// <param name="IsRemoveAware">Whether the ends exchange causal contexts and drops.</param>
/// <param name="InitiatorItems">The items the initiator holds.</param>
/// <param name="InitiatorRemoved">The items the initiator has observed and removed.</param>
/// <param name="ResponderItems">The items the responder holds.</param>
/// <param name="ResponderRemoved">The items the responder has observed and removed.</param>
/// <param name="MaxTransferPartEntries">The most entries in one part, on both ends.</param>
internal sealed record SessionTraceScenario(
    string Name,
    bool IsRemoveAware,
    ReadOnlyMemory<byte>[] InitiatorItems,
    ReadOnlyMemory<byte>[] InitiatorRemoved,
    ReadOnlyMemory<byte>[] ResponderItems,
    ReadOnlyMemory<byte>[] ResponderRemoved,
    int MaxTransferPartEntries)
{
    /// <summary>The frames the initiator's channel cannot carry, or none.</summary>
    public SessionTraceChannelRefusesDelegate? InitiatorChannelRefuses { get; init; }

    /// <summary>Whether the responder's host refuses the first drop.</summary>
    public bool IsDropRefused { get; init; }

    /// <summary>The number of frames delivered before the connection ends, symbol frames left out, or none for a connection that lasts.</summary>
    public int? DeliveriesBeforeCut { get; init; }

    /// <summary>Whether the exchange lands, so that it runs to the same end however its frames are scheduled.</summary>
    public bool IsLanding { get; init; }

    /// <summary>Every recorded scenario, in the order the generated module has them.</summary>
    public static IReadOnlyList<SessionTraceScenario> All { get; } =
    [
        new("whole", true, [Item(1, 1), Item(2, 1)], [Item(3, 1)], [Item(1, 1), Item(3, 1)], [], 100)
        {
            IsLanding = true
        },
        new(
            "parted",
            true,
            [Item(1, 1), Item(2, 1), Item(2, 2), Item(5, 1)],
            [Item(3, 1), Item(3, 2), Item(3, 3), Item(3, 4)],
            [Item(1, 1), Item(3, 1), Item(3, 2), Item(3, 3), Item(3, 4)],
            [Item(5, 1)],
            2)
        {
            InitiatorChannelRefuses = envelope => envelope.Drop?.Dots.Length > 1,
            IsLanding = true
        },
        new("pushOnly", true, [Item(1, 1), Item(2, 1)], [], [Item(1, 1)], [], 100)
        {
            IsLanding = true
        },
        new("addOnly", false, [Item(1, 1)], [], [Item(1, 1), Item(3, 1), Item(3, 2)], [], 1)
        {
            IsLanding = true
        },
        new("refusedDrop", true, [Item(1, 1)], [Item(3, 1)], [Item(1, 1), Item(3, 1), Item(3, 2)], [], 1)
        {
            IsDropRefused = true
        },
        new("initiatorRefuses", true, [Item(1, 1), Item(2, 1)], [], [Item(1, 1)], [], 100)
        {
            InitiatorChannelRefuses = envelope => envelope.Elements is not null
        },
        new("crossing", true, [Item(1, 1), Item(2, 1)], [Item(3, 1)], [Item(1, 1), Item(3, 1)], [], 100)
        {
            InitiatorChannelRefuses = envelope => envelope.Elements is not null,
            IsDropRefused = true
        },
        new("cut", true, [Item(1, 1), Item(2, 1), Item(2, 2)], [], [Item(1, 1)], [], 1)
        {
            //Two openings of two frames, the done signal and the first push part; the continue frame is the next one.
            DeliveriesBeforeCut = 6
        }
    ];


    /// <summary>Returns the scenario of a name.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The scenario.</returns>
    public static SessionTraceScenario Named(string name)
    {
        return All.Single(scenario => scenario.Name == name);
    }


    /// <inheritdoc/>
    public override string ToString()
    {
        return Name;
    }


    /// <summary>Returns the item whose dot has the given replica seed and counter.</summary>
    private static ReadOnlyMemory<byte> Item(byte replica, byte counter)
    {
        return ReconciliationSessionProbe.ItemOf(replica, counter);
    }
}
