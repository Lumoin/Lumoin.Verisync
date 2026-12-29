using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lumoin.Verisync.Tests;

[TestClass]
internal sealed class CrdtStateJsonTests
{
    private static ReplicaId R1 { get; } = Replica(1);
    private static ReplicaId R2 { get; } = Replica(2);


    [TestMethod]
    public void GCounterStateRoundTripsThroughJson()
    {
        GCounter counter = GCounter.Empty.Increment(R1, 3).Increment(R2, 2);

        GCounterState reloaded = RoundTrip(counter.ToState(), CrdtStateJson.CreateGCounterStateSerializer(), CrdtStateJson.CreateGCounterStateDeserializer());
        GCounter back = GCounter.FromState(reloaded);

        Assert.AreEqual(counter, back);
        Assert.AreEqual(5, back.Value);
    }


    [TestMethod]
    public void VectorClockStateRoundTripsThroughJson()
    {
        VectorClock clock = VectorClock.Empty.Increment(R1).Increment(R1).Increment(R2);

        VectorClockState reloaded = RoundTrip(clock.ToState(), CrdtStateJson.CreateVectorClockStateSerializer(), CrdtStateJson.CreateVectorClockStateDeserializer());
        VectorClock back = VectorClock.FromState(reloaded);

        Assert.AreEqual(clock, back);
        Assert.AreEqual(2, back[R1]);
        Assert.AreEqual(1, back[R2]);
    }


    [TestMethod]
    public void PNCounterStateRoundTripsThroughJson()
    {
        PNCounter counter = PNCounter.Empty.Increment(R1, 3).Decrement(R2, 5);

        PNCounterState reloaded = RoundTrip(counter.ToState(), CrdtStateJson.CreatePNCounterStateSerializer(), CrdtStateJson.CreatePNCounterStateDeserializer());
        PNCounter back = PNCounter.FromState(reloaded);

        Assert.AreEqual(counter, back);
        Assert.AreEqual(-2, back.Value);
    }


    [TestMethod]
    public void LwwRegisterStateRoundTripsThroughJson()
    {
        LwwRegister<string> register = LwwRegister<string>.Empty.Write("alpha", new Timestamp(100), R1);

        LwwRegisterState<string> reloaded = RoundTrip(
            register.ToState(),
            CrdtStateJson.CreateLwwRegisterStateSerializer<string>(WriteString),
            CrdtStateJson.CreateLwwRegisterStateDeserializer(ReadString));
        LwwRegister<string> back = LwwRegister<string>.FromState(reloaded);

        Assert.AreEqual(register, back);
        Assert.AreEqual("alpha", back.Value);
    }


    [TestMethod]
    public void EmptyLwwRegisterStateRoundTripsThroughJson()
    {
        LwwRegisterState<string> reloaded = RoundTrip(
            LwwRegister<string>.Empty.ToState(),
            CrdtStateJson.CreateLwwRegisterStateSerializer<string>(WriteString),
            CrdtStateJson.CreateLwwRegisterStateDeserializer(ReadString));
        LwwRegister<string> back = LwwRegister<string>.FromState(reloaded);

        Assert.IsFalse(back.HasValue);
        Assert.AreEqual(LwwRegister<string>.Empty, back);
    }


    [TestMethod]
    public void DottedVersionVectorSetStateRoundTripsThroughJson()
    {
        DottedVersionVectorSet<string> set = DottedVersionVectorSet<string>.Empty.Add(R1, "x").Add(R2, "y");

        DottedVersionVectorSetState<string> reloaded = RoundTrip(
            set.ToState(),
            CrdtStateJson.CreateDottedVersionVectorSetStateSerializer<string>(WriteString),
            CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer(ReadString));
        DottedVersionVectorSet<string> back = DottedVersionVectorSet<string>.FromState(reloaded);

        Assert.AreEqual(set, back);
        Assert.HasCount(2, back.Values);
    }


    [TestMethod]
    public void OrSetStateRoundTripsThroughJson()
    {
        //The causal context must survive: a reloaded observed remove still loses to a concurrent add.
        OrSet<string> removed = OrSet<string>.Empty.Add("x", R1).Remove("x");

        OrSetState<string> reloaded = RoundTrip(
            removed.ToState(),
            CrdtStateJson.CreateOrSetStateSerializer<string>(WriteString),
            CrdtStateJson.CreateOrSetStateDeserializer(ReadString));
        OrSet<string> back = OrSet<string>.FromState(reloaded);

        Assert.IsFalse(back.Contains("x"));
        Assert.IsTrue(back.Merge(OrSet<string>.Empty.Add("x", R2)).Contains("x"));
    }


    [TestMethod]
    public void MvRegisterStateRoundTripsThroughJson()
    {
        MvRegister<string> concurrent = MvRegister<string>.Empty.Write("x", R1).Merge(MvRegister<string>.Empty.Write("y", R2));

        MvRegisterState<string> reloaded = RoundTrip(
            concurrent.ToState(),
            CrdtStateJson.CreateMvRegisterStateSerializer<string>(WriteString),
            CrdtStateJson.CreateMvRegisterStateDeserializer(ReadString));
        MvRegister<string> back = MvRegister<string>.FromState(reloaded);

        Assert.AreEqual(concurrent, back);
        Assert.HasCount(2, back.Values);
    }


    [TestMethod]
    public void RgaStateRoundTripsThroughJson()
    {
        (Rga<string> array, Dot first) = Rga<string>.Empty.InsertAtHead("a", R1);
        (array, Dot second) = array.InsertAfter(first, "b", R1);
        (array, _) = array.InsertAfter(second, "c", R1);
        array = array.Remove(second, R1);

        //Combine the dotted tombstone the remove minted with a legacy (empty remove-dots) orphan tombstone,
        //so the round-trip exercises both tombstone-entry shapes.
        RgaState<string> dotted = array.ToState();
        RgaTombstoneEntry legacy = new(new DotState(Bytes(R2), 5), []);
        RgaState<string> withBoth = new(dotted.Context, dotted.Vertices, [.. dotted.Tombstones, legacy]);
        Rga<string> source = Rga<string>.FromState(withBoth);

        RgaState<string> reloaded = RoundTrip(
            source.ToState(),
            CrdtStateJson.CreateRgaStateSerializer<string>(WriteString),
            CrdtStateJson.CreateRgaStateDeserializer(ReadString));
        Rga<string> back = Rga<string>.FromState(reloaded);

        Assert.AreEqual(source, back);
        string[] expected = ["a", "c"];
        Assert.AreSequenceEqual(expected, back.Values.ToArray());
    }


    [TestMethod]
    public void DeserializerRejectsNegativeReplicaCounter()
    {
        //A hostile peer must not be able to inject negative entries: max-merge would then silently
        //prefer stale values and counter monotonicity would be corrupted.
        string json = $$"""{"entries":[{"replica":"{{HexReplica(1)}}","count":-1}]}""";

        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(json, CrdtStateJson.CreateVectorClockStateDeserializer()));
    }


    /// <summary>A counter payload naming one replica twice is refused, and the same payload under two replicas decodes.</summary>
    [TestMethod]
    public void DeserializerRejectsARepeatedReplicaCounterEntry()
    {
        string accepted = $$"""{"entries":[{"replica":"{{HexReplica(1)}}","count":2},{"replica":"{{HexReplica(2)}}","count":3}]}""";
        string repeated = $$"""{"entries":[{"replica":"{{HexReplica(1)}}","count":2},{"replica":"{{HexReplica(1)}}","count":3}]}""";

        Assert.HasCount(2, Deserialize(accepted, CrdtStateJson.CreateGCounterStateDeserializer()).Entries);
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(repeated, CrdtStateJson.CreateGCounterStateDeserializer()));
    }


    [TestMethod]
    public void DeserializerRejectsWrongLengthReplicaId()
    {
        string json = """{"entries":[{"replica":"0102","count":1}]}""";

        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(json, CrdtStateJson.CreateVectorClockStateDeserializer()));
    }


    [TestMethod]
    public void DeserializerRejectsNonHexReplicaId()
    {
        string json = """{"entries":[{"replica":"not-hex","count":1}]}""";

        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(json, CrdtStateJson.CreateVectorClockStateDeserializer()));
    }


    [TestMethod]
    public void DeserializerRejectsNonPositiveDotCounter()
    {
        //Dots are minted starting at one; a zero or negative counter is not a value any replica produces.
        string json = $$"""{"context":{"entries":[]},"entries":[{"replica":"{{HexReplica(1)}}","counter":0,"value":"x"}]}""";

        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(json, CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer(ReadString)));
    }


    [TestMethod]
    public void StateCodecFactoriesRejectNullValueDelegates()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateLwwRegisterStateSerializer<string>(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateLwwRegisterStateDeserializer<string>(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateDottedVersionVectorSetStateSerializer<string>(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer<string>(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateOrSetStateSerializer<string>(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateOrSetStateDeserializer<string>(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateMvRegisterStateSerializer<string>(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateMvRegisterStateDeserializer<string>(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateRgaStateSerializer<string>(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => CrdtStateJson.CreateRgaStateDeserializer<string>(null!));
    }


    [TestMethod]
    public void MissingFieldsInCounterAndRegisterCodecsFailClosed()
    {
        //A required field absent from an otherwise well-formed object must fail closed as MessageDeserializationException, not
        //surface the framework's KeyNotFoundException from a raw property accessor.
        string replica = HexReplica(1);

        //ReadReplicaCounterEntries, the shared reader behind the vector clock and the G-counter: the entries
        //array, then a field of an entry (the count is read before the replica).
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{}""", CrdtStateJson.CreateVectorClockStateDeserializer()));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize($$$"""{"entries":[{"replica":"{{{replica}}}"}]}""", CrdtStateJson.CreateVectorClockStateDeserializer()));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"entries":[{"count":1}]}""", CrdtStateJson.CreateVectorClockStateDeserializer()));

        //The PN-counter's two nested counters.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"decrements":{"entries":[]}}""", CrdtStateJson.CreatePNCounterStateDeserializer()));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"increments":{"entries":[]}}""", CrdtStateJson.CreatePNCounterStateDeserializer()));

        //Each of the LWW register's four fields.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"hasValue":false,"utcTicks":0,"writer":null}""", CrdtStateJson.CreateLwwRegisterStateDeserializer(ReadString)));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"hasValue":false,"value":null,"utcTicks":0}""", CrdtStateJson.CreateLwwRegisterStateDeserializer(ReadString)));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"value":null,"utcTicks":0,"writer":null}""", CrdtStateJson.CreateLwwRegisterStateDeserializer(ReadString)));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"hasValue":false,"value":null,"writer":null}""", CrdtStateJson.CreateLwwRegisterStateDeserializer(ReadString)));
    }


    [TestMethod]
    public void MissingFieldsInDottedSetCodecsFailClosed()
    {
        string replica = HexReplica(1);

        //ReadDottedVersionVectorSetState and the dotted entry it reads, exercising ReadDotState and
        //ReadDotCounter: the entries array, the context, then each field of an entry.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"context":{"entries":[]}}""", CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer(ReadString)));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"entries":[]}""", CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer(ReadString)));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize($$"""{"context":{"entries":[]},"entries":[{"counter":1,"value":"x"}]}""", CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer(ReadString)));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize($$$"""{"context":{"entries":[]},"entries":[{"replica":"{{{replica}}}","value":"x"}]}""", CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer(ReadString)));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize($$$"""{"context":{"entries":[]},"entries":[{"replica":"{{{replica}}}","counter":1}]}""", CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer(ReadString)));

        //The OR-set and MV-register wrappers each require their single nested object.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{}""", CrdtStateJson.CreateOrSetStateDeserializer(ReadString)));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{}""", CrdtStateJson.CreateMvRegisterStateDeserializer(ReadString)));
    }


    [TestMethod]
    public void MissingFieldsInSequenceCodecsFailClosed()
    {
        string replica = HexReplica(1);

        //The RGA's three sections, a vertex's fields, and an RGA tombstone entry's two fields.
        string rga = $$$"""{"context":{"entries":[]},"vertices":[{"predecessor":null,"id":{"replica":"{{{replica}}}","counter":1},"value":"x"}],"tombstones":[{"target":{"replica":"{{{replica}}}","counter":1},"removeDots":[{"replica":"{{{replica}}}","counter":1}]}]}""";
        DeserializeMessageDelegate<RgaState<string>> readRga = CrdtStateJson.CreateRgaStateDeserializer(ReadString);
        AssertEachFieldIsRequired(rga, readRga, "An RGA", [], "context", "vertices", "tombstones");
        AssertEachFieldIsRequired(rga, readRga, "An RGA vertex", ["vertices", 0], "predecessor", "id", "value");
        AssertEachFieldIsRequired(rga, readRga, "An RGA tombstone", ["tombstones", 0], "target", "removeDots");

        //The run-length RGA's six sections, then a run, a two-range span, an irregular tombstone, a
        //translation, and a translation span.
        string runs = $$$"""{"context":{"entries":[]},"runs":[{"first":{"replica":"{{{replica}}}","counter":1},"predecessor":null,"values":["x"]}],"tombstoneSpans":[{"targetReplica":"{{{replica}}}","targetFrom":1,"targetTo":1,"removeReplica":"{{{replica}}}","removeFrom":1}],"irregularTombstones":[{"target":{"replica":"{{{replica}}}","counter":1},"removeDots":[]}],"translations":[{"dropped":{"replica":"{{{replica}}}","counter":2},"target":{"replica":"{{{replica}}}","counter":1}}],"translationSpans":[{"replica":"{{{replica}}}","from":1,"to":2,"target":{"replica":"{{{replica}}}","counter":1}}]}""";
        DeserializeMessageDelegate<RgaRunState<string>> readRuns = CrdtStateJson.CreateRgaRunStateDeserializer(ReadString);
        AssertEachFieldIsRequired(runs, readRuns, "An RGA run state", [], "context", "runs", "tombstoneSpans", "irregularTombstones", "translations", "translationSpans");
        AssertEachFieldIsRequired(runs, readRuns, "An RGA run", ["runs", 0], "first", "predecessor", "values");
        AssertEachFieldIsRequired(runs, readRuns, "A tombstone span", ["tombstoneSpans", 0], "targetReplica", "targetFrom", "targetTo", "removeReplica", "removeFrom");
        AssertEachFieldIsRequired(runs, readRuns, "An irregular tombstone", ["irregularTombstones", 0], "target", "removeDots");
        AssertEachFieldIsRequired(runs, readRuns, "A translation", ["translations", 0], "dropped", "target");
        AssertEachFieldIsRequired(runs, readRuns, "A translation span", ["translationSpans", 0], "replica", "from", "to", "target");

        //The offset-anchored sequence's nine sections, then a vertex, its anchor, and each entry kind.
        string offset = OffsetDocument();
        DeserializeMessageDelegate<OffsetAnchoredSequenceState<string>> readOffset = CrdtStateJson.CreateOffsetAnchoredSequenceStateDeserializer(ReadString);
        AssertEachFieldIsRequired(offset, readOffset, "An offset-anchored sequence", [], "base", "baseFrontier", "baseGeneration", "removedBaseOffsets", "context", "vertices", "tombstones", "compactedDotAnchors", "compactedBaseOffsets");
        AssertEachFieldIsRequired(offset, readOffset, "An offset-anchored sequence vertex", ["vertices", 0], "id", "anchor", "value");
        AssertEachFieldIsRequired(offset, readOffset, "An offset anchor", ["vertices", 0, "anchor"], "baseOffset", "liveId");
        AssertEachFieldIsRequired(offset, readOffset, "An offset-anchored sequence tombstone", ["tombstones", 0], "target", "removeDots");
        AssertEachFieldIsRequired(offset, readOffset, "A removed base offset", ["removedBaseOffsets", 0], "offset", "removeDots");
        AssertEachFieldIsRequired(offset, readOffset, "A compacted dot anchor", ["compactedDotAnchors", 0], "consumed", "target", "kind");
        AssertEachFieldIsRequired(offset, readOffset, "A compacted base offset", ["compactedBaseOffsets", 0], "previous", "target", "kind");
    }


    /// <summary>
    /// A JSON null in any array of entries, spans or dots of a sequence document fails closed in the codec, so no
    /// decoded state carries a null entry to a restore. The document without the null decodes.
    /// </summary>
    [TestMethod]
    public void ANullArrayElementInASequenceDocumentFailsClosed()
    {
        string dot = $$"""{"replica":"{{HexReplica(1)}}","counter":1}""";
        string rga = $$"""{"context":{"entries":[]},"vertices":[{"id":{{dot}},"predecessor":null,"value":"x"}],"tombstones":[{"target":{{dot}},"removeDots":[{{dot}}]}]}""";
        AssertANullElementIsRefused(rga, CrdtStateJson.CreateRgaStateDeserializer(ReadString), ["context", "entries"], ["vertices"], ["tombstones"], ["tombstones", 0, "removeDots"]);

        string runs = $$"""{"context":{"entries":[]},"runs":[],"tombstoneSpans":[],"irregularTombstones":[{"target":{{dot}},"removeDots":[]}],"translations":[],"translationSpans":[]}""";
        AssertANullElementIsRefused(runs, CrdtStateJson.CreateRgaRunStateDeserializer(ReadString), ["runs"], ["tombstoneSpans"], ["irregularTombstones"], ["irregularTombstones", 0, "removeDots"], ["translations"], ["translationSpans"]);

        AssertANullElementIsRefused(
            OffsetDocument(),
            CrdtStateJson.CreateOffsetAnchoredSequenceStateDeserializer(ReadString),
            ["baseFrontier", "entries"],
            ["removedBaseOffsets"],
            ["removedBaseOffsets", 0, "removeDots"],
            ["vertices"],
            ["tombstones"],
            ["tombstones", 0, "removeDots"],
            ["compactedDotAnchors"],
            ["compactedBaseOffsets"]);
    }


    /// <summary>
    /// A JSON null in place of a required dot or anchor inside an entry of a sequence document fails closed in the
    /// codec, so no decoded state carries a null reference to a restore. The document without the null decodes.
    /// </summary>
    [TestMethod]
    public void ANullRequiredReferenceInASequenceDocumentFailsClosed()
    {
        string dot = $$"""{"replica":"{{HexReplica(1)}}","counter":1}""";
        string rga = $$"""{"context":{"entries":[]},"vertices":[{"id":{{dot}},"predecessor":null,"value":"x"}],"tombstones":[{"target":{{dot}},"removeDots":[]}]}""";
        AssertANullFieldIsRefused(rga, CrdtStateJson.CreateRgaStateDeserializer(ReadString), ["vertices", 0, "id"], ["tombstones", 0, "target"]);

        string runs = $$"""{"context":{"entries":[]},"runs":[{"first":{{dot}},"predecessor":null,"values":["x"]}],"tombstoneSpans":[],"irregularTombstones":[{"target":{{dot}},"removeDots":[]}],"translations":[{"dropped":{{dot}},"target":{{dot}}}],"translationSpans":[{"replica":"{{HexReplica(1)}}","from":1,"to":2,"target":{{dot}}}]}""";
        AssertANullFieldIsRefused(
            runs,
            CrdtStateJson.CreateRgaRunStateDeserializer(ReadString),
            ["runs", 0, "first"],
            ["irregularTombstones", 0, "target"],
            ["translations", 0, "dropped"],
            ["translations", 0, "target"],
            ["translationSpans", 0, "target"]);

        AssertANullFieldIsRefused(
            OffsetDocument(),
            CrdtStateJson.CreateOffsetAnchoredSequenceStateDeserializer(ReadString),
            ["vertices", 0, "id"],
            ["vertices", 0, "anchor"],
            ["tombstones", 0, "target"],
            ["compactedDotAnchors", 0, "consumed"],
            ["compactedDotAnchors", 0, "target"],
            ["compactedBaseOffsets", 0, "target"]);
    }


    /// <summary>
    /// Asserts that a complete document decodes and that the same document with one of its fields set to null is
    /// refused.
    /// </summary>
    /// <typeparam name="TState">The state the document decodes to.</typeparam>
    /// <param name="complete">The complete document.</param>
    /// <param name="deserialize">The codec under test.</param>
    /// <param name="fields">The paths to the fields, set to null one at a time.</param>
    private static void AssertANullFieldIsRefused<TState>(string complete, DeserializeMessageDelegate<TState> deserialize, params object[][] fields)
    {
        Assert.IsNotNull(Deserialize(complete, deserialize));

        foreach(object[] path in fields)
        {
            JsonNode root = JsonNode.Parse(complete)!;
            JsonObject owner = Navigate(root, path[..^1]).AsObject();
            string field = (string)path[^1];
            Assert.IsNotNull(owner[field], $"The complete document must hold '{field}'.");
            owner[field] = null;

            Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(root.ToJsonString(), deserialize), string.Join('/', path));
        }
    }


    /// <summary>
    /// Asserts that a complete document decodes and that the same document with a null appended to one of its
    /// arrays is refused.
    /// </summary>
    /// <typeparam name="TState">The state the document decodes to.</typeparam>
    /// <param name="complete">The complete document.</param>
    /// <param name="deserialize">The codec under test.</param>
    /// <param name="arrays">The paths to the arrays, one null appended at a time.</param>
    private static void AssertANullElementIsRefused<TState>(string complete, DeserializeMessageDelegate<TState> deserialize, params object[][] arrays)
    {
        Assert.IsNotNull(Deserialize(complete, deserialize));

        foreach(object[] path in arrays)
        {
            JsonNode root = JsonNode.Parse(complete)!;
            Navigate(root, path).AsArray().Add(null);

            Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(root.ToJsonString(), deserialize), string.Join('/', path));
        }
    }


    /// <summary>
    /// Every counter field of every state codec carries the full signed 64-bit range as a bare JSON number, and
    /// refuses zero where a dot is meant, a negative, a fraction, and the first value above the range, each by its
    /// own rule.
    /// </summary>
    [TestMethod]
    public void EveryCounterFieldReadsTheFullRangeAndRefusesTheRest()
    {
        string replica = HexReplica(1);
        AssertCounterField(
            $$$"""{"entries":[{"replica":"{{{replica}}}","count":1}]}""",
            CrdtStateJson.CreateVectorClockStateDeserializer(),
            ["entries", 0, "count"],
            state => state.Entries[0].Count,
            "A replica counter cannot be negative",
            zeroIsRead: true);
        AssertCounterField(
            $$$"""{"entries":[{"replica":"{{{replica}}}","count":1}]}""",
            CrdtStateJson.CreateGCounterStateDeserializer(),
            ["entries", 0, "count"],
            state => state.Entries[0].Count,
            "A replica counter cannot be negative",
            zeroIsRead: true);
        AssertCounterField(
            $$$"""{"context":{"entries":[]},"entries":[{"replica":"{{{replica}}}","counter":1,"value":"x"}]}""",
            CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer(ReadString),
            ["entries", 0, "counter"],
            state => state.Entries[0].Counter,
            "A dot counter is at least one",
            zeroIsRead: false);
        AssertCounterField(
            OffsetDocument(),
            CrdtStateJson.CreateOffsetAnchoredSequenceStateDeserializer(ReadString),
            ["tombstones", 0, "removeDots", 0, "counter"],
            state => state.Tombstones[0].RemoveDots[0].Counter,
            "A dot counter is at least one",
            zeroIsRead: false);

        //The spans' upper bounds stand at the top of the range, so each lower bound may take every value below it.
        string runs = $$$"""{"context":{"entries":[]},"runs":[],"tombstoneSpans":[{"targetReplica":"{{{replica}}}","targetFrom":1,"targetTo":9223372036854775807,"removeReplica":"{{{replica}}}","removeFrom":1}],"irregularTombstones":[],"translations":[],"translationSpans":[{"replica":"{{{replica}}}","from":1,"to":9223372036854775807,"target":{"replica":"{{{replica}}}","counter":1}}]}""";
        DeserializeMessageDelegate<RgaRunState<string>> readRuns = CrdtStateJson.CreateRgaRunStateDeserializer(ReadString);
        AssertCounterField(runs, readRuns, ["tombstoneSpans", 0, "targetFrom"], state => state.TombstoneSpans[0].TargetFrom, "A tombstone span must satisfy", zeroIsRead: false);
        AssertCounterField(runs, readRuns, ["tombstoneSpans", 0, "targetTo"], state => state.TombstoneSpans[0].TargetTo, "A tombstone span must satisfy", zeroIsRead: false);
        AssertCounterField(runs, readRuns, ["tombstoneSpans", 0, "removeFrom"], state => state.TombstoneSpans[0].RemoveFrom, "A tombstone span must satisfy", zeroIsRead: false);
        AssertCounterField(runs, readRuns, ["translationSpans", 0, "from"], state => state.TranslationSpans[0].FromCounter, "A translation span must satisfy", zeroIsRead: false);
        AssertCounterField(runs, readRuns, ["translationSpans", 0, "to"], state => state.TranslationSpans[0].ToCounter, "A translation span must satisfy", zeroIsRead: false);
        AssertCounterField(runs, readRuns, ["translationSpans", 0, "target", "counter"], state => state.TranslationSpans[0].Target.Counter, "A dot counter is at least one", zeroIsRead: false);
    }


    /// <summary>
    /// The writers emit a counter as a bare JSON number with every digit, and the state round-trips at the 32-bit
    /// boundary, one past it, and the top of the range.
    /// </summary>
    /// <param name="counter">The counter carried.</param>
    [TestMethod]
    [DataRow((long)int.MaxValue)]
    [DataRow(int.MaxValue + 1L)]
    [DataRow(long.MaxValue)]
    public void CountersRoundTripThroughJsonAcrossTheRange(long counter)
    {
        VectorClockState clock = new([new ReplicaCounterEntry(Bytes(R1), counter)]);
        DotState dot = new(Bytes(R1), counter);
        ArrayBufferWriter<byte> written = new();
        CrdtStateJson.CreateVectorClockStateSerializer()(clock, written);
        string expected = $$"""{"entries":[{"replica":"{{HexReplica(1)}}","count":{{counter.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]}""";

        Assert.AreEqual(expected, Encoding.UTF8.GetString(written.WrittenSpan));
        Assert.AreEqual(counter, VectorClock.FromState(RoundTrip(clock, CrdtStateJson.CreateVectorClockStateSerializer(), CrdtStateJson.CreateVectorClockStateDeserializer()))[R1]);

        GCounter tally = GCounter.Empty.Increment(R1, counter);
        Assert.AreEqual(tally, GCounter.FromState(RoundTrip(tally.ToState(), CrdtStateJson.CreateGCounterStateSerializer(), CrdtStateJson.CreateGCounterStateDeserializer())));

        PNCounter balance = PNCounter.Empty.Decrement(R1, counter);
        Assert.AreEqual(-counter, PNCounter.FromState(RoundTrip(balance.ToState(), CrdtStateJson.CreatePNCounterStateSerializer(), CrdtStateJson.CreatePNCounterStateDeserializer())).Value);

        DottedVersionVectorSetState<string> set = new(clock, [new DottedEntry<string>(Bytes(R1), counter, "x")]);
        DottedVersionVectorSetState<string> setBack = RoundTrip(set, CrdtStateJson.CreateDottedVersionVectorSetStateSerializer<string>(WriteString), CrdtStateJson.CreateDottedVersionVectorSetStateDeserializer(ReadString));
        Assert.AreEqual(DottedVersionVectorSet<string>.FromState(set), DottedVersionVectorSet<string>.FromState(setBack));
        Assert.AreEqual(counter, setBack.Entries[0].Counter);

        Rga<string> array = Rga<string>.FromState(new RgaState<string>(clock, [new RgaVertexEntry<string>(dot, null, "x")], []));
        Rga<string> arrayBack = Rga<string>.FromState(RoundTrip(array.ToState(), CrdtStateJson.CreateRgaStateSerializer<string>(WriteString), CrdtStateJson.CreateRgaStateDeserializer(ReadString)));
        Rga<string> runsBack = Rga<string>.FromRunState(RoundTrip(array.ToRunState(), CrdtStateJson.CreateRgaRunStateSerializer<string>(WriteString), CrdtStateJson.CreateRgaRunStateDeserializer(ReadString)), maxSpanDots: 0);
        Assert.AreEqual(array, arrayBack);
        Assert.AreEqual(array, runsBack);
        Assert.AreEqual(counter, runsBack.CausalContext[R1]);

        OffsetAnchoredSequence<string> offset = OffsetAnchoredSequence<string>.FromState(new OffsetAnchoredSequenceState<string>(
            ["base"],
            new VectorClockState([]),
            0,
            [],
            clock,
            [new OffsetVertexEntry<string>(dot, new OffsetAnchorState(0, null), "x")],
            [],
            [],
            []));
        OffsetAnchoredSequence<string> offsetBack = OffsetAnchoredSequence<string>.FromState(RoundTrip(offset.ToState(), CrdtStateJson.CreateOffsetAnchoredSequenceStateSerializer<string>(WriteString), CrdtStateJson.CreateOffsetAnchoredSequenceStateDeserializer(ReadString)));
        Assert.AreEqual(offset, offsetBack);
        Assert.AreEqual(counter, offsetBack.CausalContext[R1]);
    }


    /// <summary>
    /// A JSON null register value is the absent value and is not handed to the value reader.
    /// </summary>
    [TestMethod]
    public void ANullLwwValueIsNotHandedToTheValueReader()
    {
        int reads = 0;
        string ReadCounted(JsonElement element)
        {
            reads++;

            return element.GetString()!;
        }

        DeserializeMessageDelegate<LwwRegisterState<string>> read = CrdtStateJson.CreateLwwRegisterStateDeserializer<string>(ReadCounted);

        LwwRegisterState<string> state = read(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("""{"hasValue":false,"value":null,"utcTicks":0,"writer":null}""")));

        Assert.AreEqual(0, reads);
        Assert.IsNull(state.Value);
    }


    /// <summary>A complete offset-anchored sequence document holding one entry in every section.</summary>
    /// <returns>The document.</returns>
    private static string OffsetDocument()
    {
        string dot = $$"""{"replica":"{{HexReplica(1)}}","counter":1}""";

        return $$"""{"base":["x"],"baseFrontier":{"entries":[]},"baseGeneration":0,"removedBaseOffsets":[{"offset":0,"removeDots":[{{dot}}]}],"context":{"entries":[]},"vertices":[{"id":{{dot}},"anchor":{"baseOffset":0,"liveId":null},"value":"x"}],"tombstones":[{"target":{{dot}},"removeDots":[{{dot}}]}],"compactedDotAnchors":[{"consumed":{{dot}},"target":{"baseOffset":0,"liveId":null},"kind":"exact"}],"compactedBaseOffsets":[{"previous":0,"target":{"baseOffset":0,"liveId":null},"kind":"exact"}]}""";
    }


    /// <summary>
    /// Asserts that a complete document decodes, and that the same document without one field is refused by the rule
    /// that names that field and no other.
    /// </summary>
    /// <typeparam name="TState">The state the document decodes to.</typeparam>
    /// <param name="complete">The complete document.</param>
    /// <param name="deserialize">The codec under test.</param>
    /// <param name="label">How the codec names the object holding the fields.</param>
    /// <param name="path">The property names and array indexes leading to that object.</param>
    /// <param name="fields">The fields to leave out, one at a time.</param>
    private static void AssertEachFieldIsRequired<TState>(string complete, DeserializeMessageDelegate<TState> deserialize, string label, object[] path, params string[] fields)
    {
        Assert.IsNotNull(Deserialize(complete, deserialize));

        foreach(string field in fields)
        {
            JsonNode root = JsonNode.Parse(complete)!;
            Assert.IsTrue(Navigate(root, path).AsObject().Remove(field), $"The complete document must hold '{field}'.");
            MessageDeserializationException refusal = Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(root.ToJsonString(), deserialize));

            Assert.AreEqual($"{label} must carry a '{field}' field.", refusal.InnerException!.Message);
        }
    }


    /// <summary>
    /// Asserts the number rules of one counter field of an otherwise valid document.
    /// </summary>
    /// <typeparam name="TState">The state the document decodes to.</typeparam>
    /// <param name="complete">The valid document.</param>
    /// <param name="deserialize">The codec under test.</param>
    /// <param name="path">The path to the counter field.</param>
    /// <param name="read">Reads the counter back from the decoded state.</param>
    /// <param name="rangeRule">How the refusal of a value below the range starts.</param>
    /// <param name="zeroIsRead">Whether zero is a value of the field.</param>
    private static void AssertCounterField<TState>(string complete, DeserializeMessageDelegate<TState> deserialize, object[] path, CounterOf<TState> read, string rangeRule, bool zeroIsRead)
    {
        string label = string.Join('/', path);
        foreach(long counter in new[] { 1L, int.MaxValue, int.MaxValue + 1L, long.MaxValue })
        {
            Assert.AreEqual(counter, read(Deserialize(With(counter.ToString(System.Globalization.CultureInfo.InvariantCulture)), deserialize)), label);
        }

        if(zeroIsRead)
        {
            Assert.AreEqual(0L, read(Deserialize(With("0"), deserialize)), label);
        }
        else
        {
            Assert.StartsWith(rangeRule, Refusal("0").Message, label);
        }

        Assert.StartsWith(rangeRule, Refusal("-1").Message, label);
        Assert.StartsWith(rangeRule, Refusal("-9223372036854775808").Message, label);
        Assert.IsInstanceOfType<FormatException>(Refusal("9223372036854775808"), label);
        Assert.IsInstanceOfType<FormatException>(Refusal("4294967297.5"), label);
        Assert.IsInstanceOfType<InvalidOperationException>(Refusal("\"1\""), label);

        Exception Refusal(string token)
        {
            return Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(With(token), deserialize)).InnerException!;
        }

        string With(string token)
        {
            JsonNode root = JsonNode.Parse(complete)!;
            Navigate(root, path[..^1])[(string)path[^1]] = JsonNode.Parse(token);

            return root.ToJsonString();
        }
    }


    /// <summary>Reads one counter from a decoded state.</summary>
    /// <typeparam name="TState">The decoded state.</typeparam>
    /// <param name="state">The state.</param>
    /// <returns>The counter.</returns>
    private delegate long CounterOf<TState>(TState state);


    /// <summary>Follows property names and array indexes from a node.</summary>
    /// <param name="root">The node to start from.</param>
    /// <param name="path">The property names and array indexes.</param>
    /// <returns>The node reached.</returns>
    private static JsonNode Navigate(JsonNode root, object[] path)
    {
        JsonNode node = root;
        foreach(object step in path)
        {
            node = step is int index ? node[index]! : node[(string)step]!;
        }

        return node;
    }


    private static TState RoundTrip<TState>(TState state, SerializeMessageDelegate<TState> serialize, DeserializeMessageDelegate<TState> deserialize)
    {
        var buffer = new ArrayBufferWriter<byte>();
        serialize(state, buffer);

        return deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory));
    }


    private static TMessage Deserialize<TMessage>(string json, DeserializeMessageDelegate<TMessage> deserializer)
    {
        return deserializer(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)));
    }


    private static string HexReplica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return Convert.ToHexStringLower(buffer);
    }


    private static void WriteString(Utf8JsonWriter writer, string value) => writer.WriteStringValue(value);


    private static string ReadString(JsonElement element) => element.GetString()!;


    private static ImmutableArray<byte> Bytes(ReplicaId replica) => ImmutableArray.Create(replica.AsSpan());


    private static ReplicaId Replica(byte id)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = id;

        return ReplicaId.FromSpan(buffer);
    }
}
