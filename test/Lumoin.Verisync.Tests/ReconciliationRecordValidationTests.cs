using Lumoin.Base;
using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Missing parts of the records a host or a codec hands to reconciliation: a null member or a default array is an
/// argument failure, never a null dereference, and dot runs compare as sets keyed by the replica's bytes.
/// </summary>
[TestClass]
internal sealed class ReconciliationRecordValidationTests
{
    /// <summary>The well-formed dot every malformed one stands beside.</summary>
    private static DotState WellFormed { get; } = new(Replica(1), 1);


    /// <summary>A dot run refuses a null dot and a dot whose replica array is default, wherever it is carried.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ADotRunRefusesANullDotAndADefaultReplica(bool isLocalDrop)
    {
        Action<ImmutableArray<DotState>> create = isLocalDrop
            ? dots => _ = new ReconciliationDifferenceResolution([], [], dots)
            : dots => _ = new ReconciliationDrop(dots);
        string label = isLocalDrop ? "A local-drop dot" : "A drop dot";
        string paramName = isLocalDrop ? "localDrops" : "dots";
        create([WellFormed, new DotState(Replica(2), 1)]);

        ArgumentException missing = Assert.ThrowsExactly<ArgumentException>(() => create([WellFormed, null!]));
        Assert.StartsWith($"{label} cannot be null.", missing.Message);
        Assert.AreEqual(paramName, missing.ParamName);

        ArgumentException unnamed = Assert.ThrowsExactly<ArgumentException>(() => create([WellFormed, new DotState(default, 1)]));
        Assert.StartsWith($"{label}'s replica must be {ReplicaId.Size} bytes.", unnamed.Message);
        Assert.AreEqual(paramName, unnamed.ParamName);
    }


    /// <summary>Two dot runs are equal exactly when they carry the same dots, in any order and from any array.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DotRunsCompareAsSets(bool isLocalDrop)
    {
        Func<ImmutableArray<DotState>, object> create = isLocalDrop
            ? dots => new ReconciliationDifferenceResolution([], [], dots)
            : dots => new ReconciliationDrop(dots);
        object run = create([new DotState(Replica(1), 1), new DotState(Replica(2), 7)]);

        Assert.AreEqual(run, create([new DotState(Replica(2), 7), new DotState(Replica(1), 1)]));
        Assert.AreNotEqual(run, create([new DotState(Replica(2), 8), new DotState(Replica(1), 1)]));
        Assert.AreNotEqual(run, create([new DotState(Replica(3), 7), new DotState(Replica(1), 1)]));
        Assert.AreNotEqual(run, create([new DotState(Replica(1), 1)]));
    }


    /// <summary>A resolution refuses a repeated item in either list and accepts the same lists without the repeat.</summary>
    [TestMethod]
    public void AResolutionRefusesARepeatedItem()
    {
        ReadOnlyMemory<byte> first = new byte[] { 1, 2 };
        ReadOnlyMemory<byte> second = new byte[] { 1, 3 };
        ReadOnlyMemory<byte> firstCopy = new byte[] { 1, 2 };
        _ = new ReconciliationDifferenceResolution([first, second], [first, second]);

        ArgumentException fetch = Assert.ThrowsExactly<ArgumentException>(() => new ReconciliationDifferenceResolution([first, second, firstCopy], []));
        Assert.StartsWith("A resolution cannot carry duplicate fetch items.", fetch.Message);
        ArgumentException push = Assert.ThrowsExactly<ArgumentException>(() => new ReconciliationDifferenceResolution([], [first, second, firstCopy]));
        Assert.StartsWith("A resolution cannot carry duplicate push items.", push.Message);
    }


    /// <summary>A set refuses a state whose entries are a default array or carry a null, and restores the same state without either.</summary>
    [TestMethod]
    public void ASetRefusesAStateWithMissingEntries()
    {
        DottedVersionVectorSetState<string> state = CreateState();
        Assert.HasCount(1, DottedVersionVectorSet<string>.FromState(state).Values);

        ArgumentException missingArray = Assert.ThrowsExactly<ArgumentException>(() => DottedVersionVectorSet<string>.FromState(state with { Entries = default }));
        Assert.StartsWith("A set state's entries cannot be a default array.", missingArray.Message);
        Assert.AreEqual("state", missingArray.ParamName);
        ArgumentException missingEntry = Assert.ThrowsExactly<ArgumentException>(() => DottedVersionVectorSet<string>.FromState(state with { Entries = [.. state.Entries, null!] }));
        Assert.StartsWith("A set state cannot carry a null entry.", missingEntry.Message);
        Assert.AreEqual("state", missingEntry.ParamName);
    }


    /// <summary>The dotted projection refuses the same missing parts, and an entry that names no replica.</summary>
    [TestMethod]
    public void AProjectionRefusesAStateWithMissingParts()
    {
        DottedVersionVectorSetState<string> state = CreateState();
        Assert.HasCount(1, Project(state).Items);

        ArgumentException missingArray = Assert.ThrowsExactly<ArgumentException>(() => Project(state with { Entries = default }));
        Assert.StartsWith("A set state's entries cannot be a default array.", missingArray.Message);
        ArgumentException missingEntry = Assert.ThrowsExactly<ArgumentException>(() => Project(state with { Entries = [null!] }));
        Assert.StartsWith("A dotted entry must be present and name a replica", missingEntry.Message);
        ArgumentException missingReplica = Assert.ThrowsExactly<ArgumentException>(() => Project(state with { Entries = [new DottedEntry<string>(default, 1, "alpha")] }));
        Assert.StartsWith("A dotted entry must be present and name a replica", missingReplica.Message);
    }


    /// <summary>The same missing parts on the wire are an undecodable payload.</summary>
    [TestMethod]
    public void TheCodecsRefuseMissingParts()
    {
        DeserializeMessageDelegate<ReconciliationEnvelope<string>> envelope =
            ReconciliationJson.CreateEnvelopeDeserializer<string>(ReconciliationSessionProbe.Contract, element => element.GetString()!);
        string replica = Convert.ToHexStringLower(Replica(1).AsSpan());
        string wellFormed = $$"""{"replica":"{{replica}}","counter":1}""";
        ReconciliationEnvelope<string> decoded = envelope(Drop($$"""{"dots":[{{wellFormed}}]}"""));
        Assert.HasCount(1, decoded.Drop!.Dots);

        Assert.ThrowsExactly<MessageDeserializationException>(() => envelope(Drop($$"""{"dots":[{{wellFormed}},null]}""")));
        Assert.ThrowsExactly<MessageDeserializationException>(() => envelope(Drop("""{"dots":[{"counter":1}]}""")));
        Assert.ThrowsExactly<MessageDeserializationException>(() => envelope(Drop("{}")));

        DeserializeMessageDelegate<DottedVersionVectorSetState<string>> set =
            CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer<string>(element => element.GetString()!);
        Assert.IsEmpty(set(Utf8("""{"context":{"entries":[]},"entries":[]}""")).Entries);
        Assert.ThrowsExactly<MessageDeserializationException>(() => set(Utf8("""{"context":{"entries":[]},"entries":[null]}""")));
        Assert.ThrowsExactly<MessageDeserializationException>(() => set(Utf8("""{"context":{"entries":[]}}""")));
    }


    /// <summary>Creates a state of one entry.</summary>
    private static DottedVersionVectorSetState<string> CreateState()
    {
        return DottedVersionVectorSet<string>.Empty.Add(ReplicaId.FromSpan(Replica(1).AsSpan()), "alpha").ToState();
    }


    /// <summary>Projects a state under the content-hash contract.</summary>
    private static DottedReconciliationProjection<string> Project(DottedVersionVectorSetState<string> state)
    {
        return new DottedReconciliationProjection<string>(
            state,
            ReconciliationContract.ContentHashDefault,
            bytes => SHA256.HashData(bytes.Span),
            value => Encoding.UTF8.GetBytes(value),
            BaseMemoryPool.Shared);
    }


    /// <summary>Encodes a drop envelope around its payload object.</summary>
    private static ReadOnlySequence<byte> Drop(string payload)
    {
        return Utf8($$"""{"type":"drop","payload":{{payload}}}""");
    }


    /// <summary>Encodes a payload.</summary>
    private static ReadOnlySequence<byte> Utf8(string json)
    {
        return new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json));
    }


    /// <summary>Creates a fresh replica array whose first byte is the seed.</summary>
    private static ImmutableArray<byte> Replica(byte seed)
    {
        byte[] bytes = new byte[ReplicaId.Size];
        bytes[0] = seed;

        return [.. bytes];
    }
}
