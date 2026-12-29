using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Envelope-factory and JSON-codec coverage for the remove-aware wire payloads: the causal-context exchange
/// (<see cref="ReconciliationContext"/>), the remove push (<see cref="ReconciliationDrop"/>), the session
/// completion frame (<see cref="ReconciliationCompletion"/>), and the answer to it
/// (<see cref="ReconciliationCompletionAnswer"/>). The factories must each set exactly one slot and leave the
/// other eight null. The codec round-trips each: a
/// context is compared by reconstructing its <see cref="VectorClock"/> with <see cref="VectorClock.FromState"/>
/// (value equality), not by record reference equality; a drop is compared by its dots as a set, because the
/// underlying <see cref="ImmutableArray{T}"/> members compare by reference under synthesized record equality;
/// and a completion round-trips its transfer count by record value equality. Malformed context, drop, and
/// completion frames fail closed as <see cref="MessageDeserializationException"/>, and a negative transfer
/// count is rejected at construction, mirroring the existing codec strictness vectors.
/// </summary>
[TestClass]
internal sealed class ReconciliationRemoveWireTests
{
    /// <summary>
    /// The context and drop frames carry no item-width fields, so any pinned contract deserializes them; the
    /// content-hash default matches the 32-byte replica bytes these payloads encode.
    /// </summary>
    private static ReconciliationContract LocalContract { get; } = ReconciliationContract.ContentHashDefault;


    [TestMethod]
    public void ForContextSetsOnlyTheContextSlot()
    {
        ReconciliationContext context = new(ClockState((1, 3), (2, 5)));

        ReconciliationEnvelope<string> envelope = ReconciliationEnvelope<string>.ForContext(context);

        Assert.AreEqual(context, envelope.Context);
        Assert.IsNotNull(envelope.Context);
        Assert.IsNull(envelope.Offer);
        Assert.IsNull(envelope.Symbols);
        Assert.IsNull(envelope.Done);
        Assert.IsNull(envelope.Fetch);
        Assert.IsNull(envelope.Elements);
        Assert.IsNull(envelope.Drop);
        Assert.IsNull(envelope.Completion);
        Assert.IsNull(envelope.CompletionAnswer);
    }


    [TestMethod]
    public void ForDropSetsOnlyTheDropSlot()
    {
        ReconciliationDrop drop = new([new DotState(ReplicaBytes(1), 3), new DotState(ReplicaBytes(2), 5)]);

        ReconciliationEnvelope<string> envelope = ReconciliationEnvelope<string>.ForDrop(drop);

        Assert.AreEqual(drop, envelope.Drop);
        Assert.IsNotNull(envelope.Drop);
        Assert.IsNull(envelope.Offer);
        Assert.IsNull(envelope.Symbols);
        Assert.IsNull(envelope.Done);
        Assert.IsNull(envelope.Fetch);
        Assert.IsNull(envelope.Elements);
        Assert.IsNull(envelope.Context);
        Assert.IsNull(envelope.Completion);
        Assert.IsNull(envelope.CompletionAnswer);
    }


    [TestMethod]
    public void ForCompletionSetsOnlyTheCompletionSlot()
    {
        ReconciliationCompletion completion = new(2);

        ReconciliationEnvelope<string> envelope = ReconciliationEnvelope<string>.ForCompletion(completion);

        Assert.AreEqual(completion, envelope.Completion);
        Assert.IsNotNull(envelope.Completion);
        Assert.IsNull(envelope.Offer);
        Assert.IsNull(envelope.Symbols);
        Assert.IsNull(envelope.Done);
        Assert.IsNull(envelope.Fetch);
        Assert.IsNull(envelope.Elements);
        Assert.IsNull(envelope.Context);
        Assert.IsNull(envelope.Drop);
        Assert.IsNull(envelope.CompletionAnswer);
    }


    [TestMethod]
    public void ForCompletionAnswerSetsOnlyTheCompletionAnswerSlot()
    {
        ReconciliationEnvelope<string> envelope = ReconciliationEnvelope<string>.ForCompletionAnswer(ReconciliationCompletionAnswer.Landed);

        Assert.AreEqual(ReconciliationCompletionAnswer.Landed, envelope.CompletionAnswer);
        Assert.IsNull(envelope.Offer);
        Assert.IsNull(envelope.Symbols);
        Assert.IsNull(envelope.Done);
        Assert.IsNull(envelope.Fetch);
        Assert.IsNull(envelope.Elements);
        Assert.IsNull(envelope.Context);
        Assert.IsNull(envelope.Drop);
        Assert.IsNull(envelope.Completion);
    }


    [TestMethod]
    public void ContextEnvelopeRoundTripsByReconstructedClockValue()
    {
        //Build the original clock as a value, take its state, ship the state, and compare the decoded state by
        //reconstructing both clocks — the reconstruct-to-compare convention, since the state record compares its
        //ImmutableArray member by reference.
        VectorClock original = VectorClock.Empty.Increment(Replica(1)).Increment(Replica(1)).Increment(Replica(2));
        ReconciliationContext context = new(original.ToState());

        ReconciliationEnvelope<string> back = RoundTrip(ReconciliationEnvelope<string>.ForContext(context));

        Assert.IsNotNull(back.Context);
        VectorClock decoded = VectorClock.FromState(back.Context.Clock);
        Assert.AreEqual(original, decoded);
    }


    [TestMethod]
    public void EmptyContextEnvelopeRoundTripsToTheEmptyClock()
    {
        //A fresh replica's context is the empty clock; it must survive the wire as the empty clock.
        ReconciliationContext context = new(VectorClock.Empty.ToState());

        ReconciliationEnvelope<string> back = RoundTrip(ReconciliationEnvelope<string>.ForContext(context));

        Assert.IsNotNull(back.Context);
        Assert.AreEqual(VectorClock.Empty, VectorClock.FromState(back.Context.Clock));
    }


    [TestMethod]
    public void DropEnvelopeRoundTripsItsDotsAsASet()
    {
        DotState first = new(ReplicaBytes(1), 3);
        DotState second = new(ReplicaBytes(2), 5);
        DotState third = new(ReplicaBytes(3), 9);
        ReconciliationDrop drop = new([first, second, third]);

        ReconciliationEnvelope<string> back = RoundTrip(ReconciliationEnvelope<string>.ForDrop(drop));

        Assert.IsNotNull(back.Drop);

        //Compare the dots as a set: a drop's custom equality is order-independent over (replica, counter) pairs,
        //so the decoded drop must equal the original regardless of any reordering on the wire. The decoded dots
        //are freshly built DotState values, whose synthesized equality compares the replica array by reference,
        //so the comparison goes through the drop's set equality and the reconstructed dot pairs, never DotState
        //reference identity.
        Assert.AreEqual(drop, back.Drop);
        Assert.HasCount(3, back.Drop.Dots);

        HashSet<(string Replica, long Counter)> decodedPairs = [.. back.Drop.Dots.Select(dot => (Convert.ToHexStringLower(dot.Replica.AsSpan()), dot.Counter))];
        Assert.Contains((Convert.ToHexStringLower(first.Replica.AsSpan()), first.Counter), decodedPairs);
        Assert.Contains((Convert.ToHexStringLower(second.Replica.AsSpan()), second.Counter), decodedPairs);
        Assert.Contains((Convert.ToHexStringLower(third.Replica.AsSpan()), third.Counter), decodedPairs);
    }


    [TestMethod]
    public void MalformedContextFrameFailsClosed()
    {
        //A context payload that is not an object cannot carry a clock and fails closed before any field is read.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"context","payload":42}"""));

        //A context document cut off mid-frame cannot parse; the reader exception is wrapped as MessageDeserializationException.
        Assert.Throws<MessageDeserializationException>(() => Deserialize("""{"type":"context","payload":{"entries":["""));
    }


    /// <summary>A context that names one replica twice is refused, and the same payload under two replicas decodes.</summary>
    [TestMethod]
    public void AContextThatRepeatsAReplicaIsRefused()
    {
        static string Context(string second) => $$$"""{"type":"context","payload":{"entries":[{"replica":"{{{new string('1', 2 * ReplicaId.Size)}}}","count":2},{"replica":"{{{second}}}","count":3}]}}""";

        MessageDeserializationException refused = Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(Context(new string('1', 2 * ReplicaId.Size))));

        Assert.Contains("names a replica more than once", $"{refused.Message} {refused.InnerException?.Message}");
        Assert.HasCount(2, Deserialize(Context(new string('2', 2 * ReplicaId.Size))).Context!.Clock.Entries);
    }


    [TestMethod]
    public void MalformedDropFrameFailsClosed()
    {
        //A drop payload that is not an object cannot carry dots and fails closed before any field is read.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"drop","payload":42}"""));

        //A drop document cut off mid-frame cannot parse; the reader exception is wrapped as MessageDeserializationException.
        Assert.Throws<MessageDeserializationException>(() => Deserialize("""{"type":"drop","payload":{"dots":["""));
    }


    [TestMethod]
    public void CompletionEnvelopeRoundTripsItsTransferCount()
    {
        //A transfer count survives the wire as its exact value; the record compares by value, so the decoded
        //completion equals the original.
        ReconciliationCompletion completion = new(2);
        ReconciliationEnvelope<string> back = RoundTrip(ReconciliationEnvelope<string>.ForCompletion(completion));

        Assert.IsNotNull(back.Completion);
        Assert.AreEqual(completion, back.Completion);
        Assert.AreEqual(2, back.Completion.TransferCount);
    }


    [TestMethod]
    public void QuiescentCompletionEnvelopeRoundTripsTheZeroTransferCount()
    {
        //Zero is the quiescent-exchange cardinality and is legal and meaningful; it must survive the wire.
        ReconciliationEnvelope<string> back = RoundTrip(ReconciliationEnvelope<string>.ForCompletion(new ReconciliationCompletion(0)));

        Assert.IsNotNull(back.Completion);
        Assert.AreEqual(0, back.Completion.TransferCount);
    }


    [TestMethod]
    public void MalformedCompletionFrameFailsClosed()
    {
        //A completion payload that is not an object cannot carry a transfer count and fails closed before any field is read.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"completion","payload":42}"""));

        //A completion document cut off mid-frame cannot parse; the reader exception is wrapped as MessageDeserializationException.
        Assert.Throws<MessageDeserializationException>(() => Deserialize("""{"type":"completion","payload":{"transferCount":"""));
    }


    [TestMethod]
    public void LandedAnswerEnvelopeRoundTrips()
    {
        ReconciliationEnvelope<string> back = RoundTrip(ReconciliationEnvelope<string>.ForCompletionAnswer(ReconciliationCompletionAnswer.Landed));

        Assert.IsNotNull(back.CompletionAnswer);
        Assert.IsTrue(back.CompletionAnswer.IsLanded);
        Assert.IsNull(back.CompletionAnswer.Refusal);
    }


    [TestMethod]
    [DataRow("The store is read-only.")]
    [DataRow("Quota \"tenant\" exceeded\n\U0001F600")]
    public void RefusedAnswerEnvelopeRoundTripsItsWords(string words)
    {
        ReconciliationEnvelope<string> back = RoundTrip(ReconciliationEnvelope<string>.ForCompletionAnswer(ReconciliationCompletionAnswer.Refused(words)));

        Assert.IsNotNull(back.CompletionAnswer);
        Assert.IsFalse(back.CompletionAnswer.IsLanded);
        Assert.AreEqual(words, back.CompletionAnswer.Refusal);
    }


    [TestMethod]
    public void AnswerWithTheLongestWordsRoundTripsAndALongerOneFailsClosed()
    {
        string longest = new('w', ReconciliationCompletionAnswer.MaxRefusalLength);

        ReconciliationEnvelope<string> back = RoundTrip(ReconciliationEnvelope<string>.ForCompletionAnswer(ReconciliationCompletionAnswer.Refused(longest)));

        Assert.AreEqual(longest, back.CompletionAnswer?.Refusal);
        Assert.ThrowsExactly<MessageDeserializationException>(
            () => Deserialize("{\"type\":\"completionAnswer\",\"payload\":{\"landed\":false,\"refusal\":\"" + longest + "w\"}}"));
    }


    [TestMethod]
    public void AnswersUseTheDocumentedWireShape()
    {
        Assert.IsTrue(Deserialize("""{"type":"completionAnswer","payload":{"landed":true}}""").CompletionAnswer?.IsLanded);
        Assert.AreEqual("full", Deserialize("""{"type":"completionAnswer","payload":{"landed":false,"refusal":"full"}}""").CompletionAnswer?.Refusal);
    }


    [TestMethod]
    [DataRow("42", DisplayName = "The payload is not an object.")]
    [DataRow("{}", DisplayName = "The outcome is missing.")]
    [DataRow("""{"refusal":"full"}""", DisplayName = "The outcome is missing beside words.")]
    [DataRow("""{"landed":"true"}""", DisplayName = "The outcome is a string.")]
    [DataRow("""{"landed":1}""", DisplayName = "The outcome is a number.")]
    [DataRow("""{"landed":null}""", DisplayName = "The outcome is null.")]
    [DataRow("""{"landed":true,"refusal":"full"}""", DisplayName = "A landed answer carries words.")]
    [DataRow("""{"landed":true,"refusal":null}""", DisplayName = "A landed answer carries a null refusal.")]
    [DataRow("""{"landed":false}""", DisplayName = "A refused answer carries no words.")]
    [DataRow("""{"landed":false,"refusal":null}""", DisplayName = "A refused answer carries null words.")]
    [DataRow("""{"landed":false,"refusal":42}""", DisplayName = "A refused answer carries a number.")]
    [DataRow("""{"landed":false,"refusal":""}""", DisplayName = "A refused answer carries empty words.")]
    public void MalformedAnswerFrameFailsClosed(string payload)
    {
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("{\"type\":\"completionAnswer\",\"payload\":" + payload + "}"));
    }


    [TestMethod]
    public void ANegativeTransferCountIsRejectedAtConstruction()
    {
        //A negative transfer count is never a legal cardinality; construction fails closed, as the done count does.
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ReconciliationCompletion(-1));
    }


    private static ReconciliationEnvelope<string> RoundTrip(ReconciliationEnvelope<string> envelope)
    {
        var buffer = new ArrayBufferWriter<byte>();
        ReconciliationJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value))(envelope, buffer);

        return ReconciliationJson.CreateEnvelopeDeserializer<string>(LocalContract, element => element.GetString()!)(new ReadOnlySequence<byte>(buffer.WrittenMemory));
    }


    private static ReconciliationEnvelope<string> Deserialize(string json)
    {
        return ReconciliationJson.CreateEnvelopeDeserializer<string>(LocalContract, element => element.GetString()!)(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)));
    }


    /// <summary>
    /// Builds a vector clock state from (replica seed, count) pairs directly, without going through a live
    /// clock.
    /// </summary>
    private static VectorClockState ClockState(params (byte Seed, int Count)[] entries)
    {
        ImmutableArray<ReplicaCounterEntry>.Builder builder = ImmutableArray.CreateBuilder<ReplicaCounterEntry>(entries.Length);
        foreach((byte seed, int count) in entries)
        {
            builder.Add(new ReplicaCounterEntry(ReplicaBytes(seed), count));
        }

        return new VectorClockState(builder.ToImmutable());
    }


    /// <summary>
    /// Builds a deterministic replica id with the seed byte at position zero, without System.Random (CA5394).
    /// </summary>
    private static ReplicaId Replica(byte seed)
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = seed;

        return ReplicaId.FromSpan(buffer);
    }


    /// <summary>
    /// Builds the fixed 32-byte (ReplicaId.Size) replica bytes for a deterministic id, without System.Random.
    /// </summary>
    private static ImmutableArray<byte> ReplicaBytes(byte seed)
    {
        byte[] bytes = new byte[ReplicaId.Size];
        bytes[0] = seed;

        return ImmutableArray.Create(bytes);
    }


    /// <summary>
    /// Pins that <see cref="ReconciliationEnvelope{TElement}.ForDrop"/> throws for a null drop instead of
    /// silently constructing an envelope with no payload slot set.
    /// </summary>
    [TestMethod]
    public void ForDropRejectsNullDrop()
    {
        ArgumentNullException exception = Assert.ThrowsExactly<ArgumentNullException>(
            () => ReconciliationEnvelope<string>.ForDrop(null!));

        Assert.AreEqual("drop", exception.ParamName);
    }


    /// <summary>
    /// Pins that <see cref="ReconciliationEnvelope{TElement}.ForCompletion"/> throws for a null completion
    /// instead of silently constructing an envelope with no payload slot set.
    /// </summary>
    [TestMethod]
    public void ForCompletionRejectsNullCompletion()
    {
        ArgumentNullException exception = Assert.ThrowsExactly<ArgumentNullException>(
            () => ReconciliationEnvelope<string>.ForCompletion(null!));

        Assert.AreEqual("completion", exception.ParamName);
    }


    /// <summary>
    /// Pins that <see cref="ReconciliationEnvelope{TElement}.ForCompletionAnswer"/> throws for a null answer
    /// instead of silently constructing an envelope with no payload slot set.
    /// </summary>
    [TestMethod]
    public void ForCompletionAnswerRejectsNullAnswer()
    {
        ArgumentNullException exception = Assert.ThrowsExactly<ArgumentNullException>(
            () => ReconciliationEnvelope<string>.ForCompletionAnswer(null!));

        Assert.AreEqual("completionAnswer", exception.ParamName);
    }


    /// <summary>
    /// Pins that <see cref="ReconciliationEnvelope{TElement}.ForContext"/> throws for a null context instead of
    /// silently constructing an envelope with no payload slot set.
    /// </summary>
    [TestMethod]
    public void ForContextRejectsNullContext()
    {
        ArgumentNullException exception = Assert.ThrowsExactly<ArgumentNullException>(
            () => ReconciliationEnvelope<string>.ForContext(null!));

        Assert.AreEqual("context", exception.ParamName);
    }
}
