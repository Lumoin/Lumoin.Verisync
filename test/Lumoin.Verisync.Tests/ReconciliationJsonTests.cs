using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Round-trips and hostile-input checks for the reconciliation envelope JSON codec, mirroring
/// <see cref="RaftJsonTests"/> and <see cref="ConsensusMessageJsonTests"/>: every wire kind survives a
/// serialize/deserialize cycle and every malformed payload the spec enumerates fails closed. The deserializer
/// pins the local contract's widths and rejects a wrongly sized hex field, and leaves an offer's match to the
/// session, so the strictness vectors run against a fixed structural width-8 contract under the well-known key.
/// </summary>
[TestClass]
internal sealed class ReconciliationJsonTests
{
    private static ReconciliationContract LocalContract { get; } =
        new(ReconciliationItemDomain.Structural, 8, 8, ReconciliationContract.WellKnownChecksumKeyLow, ReconciliationContract.WellKnownChecksumKeyHigh);

    private static byte[] SumEight { get; } = [0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38];

    private static byte[] ChecksumEight { get; } = [0xa5, 0x7a, 0x71, 0xe9, 0x20, 0xbf, 0x57, 0xa9];

    private static byte[] ItemOne { get; } = [0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18];

    private static byte[] ItemTwo { get; } = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28];


    [TestMethod]
    public void EachWireKindRoundTrips()
    {
        //The offer carries the pinned well-known key-check tag, derived from the contract, never the key.
        ReconciliationOffer offer = ReconciliationOffer.FromContract(LocalContract);
        ReconciliationEnvelope<string> offerBack = RoundTrip(ReconciliationEnvelope<string>.ForOffer(offer));
        Assert.AreEqual(offer, offerBack.Offer);

        //The pinned phase 1 stream vector: symbol 0 of the well-known structural set, sum and checksum exact.
        ReconciliationSymbol pinned = new(SumEight, ChecksumEight);
        ReconciliationSymbolBatch singleBatch = new(0, [pinned]);
        ReconciliationEnvelope<string> singleBack = RoundTrip(ReconciliationEnvelope<string>.ForSymbols(singleBatch));
        Assert.AreEqual(singleBatch, singleBack.Symbols);

        ReconciliationSymbolBatch multiBatch = new(4, [pinned, new ReconciliationSymbol(ItemOne, ChecksumEight)]);
        ReconciliationEnvelope<string> multiBack = RoundTrip(ReconciliationEnvelope<string>.ForSymbols(multiBatch));
        Assert.AreEqual(multiBatch, multiBack.Symbols);

        ReconciliationDone done = new(6);
        ReconciliationEnvelope<string> doneBack = RoundTrip(ReconciliationEnvelope<string>.ForDone(done));
        Assert.AreEqual(done, doneBack.Done);

        ReconciliationFetch fetch = new([ItemOne, ItemTwo], isLast: true);
        ReconciliationEnvelope<string> fetchBack = RoundTrip(ReconciliationEnvelope<string>.ForFetch(fetch));
        Assert.AreEqual(fetch, fetchBack.Fetch);

        ReconciliationElements<string> elements = new([new ReconciliationElementEntry<string>(ItemOne, "zeta"), new ReconciliationElementEntry<string>(ItemTwo, "eta")], isLast: true);
        ReconciliationEnvelope<string> elementsBack = RoundTrip(ReconciliationEnvelope<string>.ForElements(elements));
        Assert.AreEqual(elements, elementsBack.Elements);

        ReconciliationCompletion completion = new(2);
        ReconciliationEnvelope<string> completionBack = RoundTrip(ReconciliationEnvelope<string>.ForCompletion(completion));
        Assert.AreEqual(completion, completionBack.Completion);
    }


    /// <summary>
    /// A well-formed offer that differs from the local contract in one field is delivered, so the session can
    /// answer the peer with a refusal instead of the channel failing on it.
    /// </summary>
    [TestMethod]
    [DataRow("contentHash", 8, 8, "630c7d8175160642")]
    [DataRow("structural", 32, 8, "630c7d8175160642")]
    [DataRow("structural", 8, 4, "630c7d8175160642")]
    [DataRow("structural", 8, 8, "a3248bbf55272e4d")]
    public void AWellFormedOfferOfAnotherContractIsDelivered(string itemDomain, int itemWidth, int checksumWidth, string keyCheck)
    {
        string payload = "{\"type\":\"offer\",\"payload\":{\"itemDomain\":\"" + itemDomain
            + "\",\"itemWidth\":" + itemWidth.ToString(CultureInfo.InvariantCulture)
            + ",\"checksumWidth\":" + checksumWidth.ToString(CultureInfo.InvariantCulture)
            + ",\"keyCheck\":\"" + keyCheck + "\"}}";

        ReconciliationOffer? offer = Deserialize(payload).Offer;

        Assert.IsNotNull(offer);
        Assert.AreEqual(itemWidth, offer.ItemWidth);
        Assert.AreEqual(checksumWidth, offer.ChecksumWidth);
        Assert.AreEqual(keyCheck, Convert.ToHexStringLower(offer.KeyCheck.Span));
        Assert.IsFalse(offer.Matches(LocalContract));
    }


    [TestMethod]
    public void OfferStrictnessRejectsMalformedFields()
    {
        //An unknown domain string is unmappable and fails closed.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":"mystery","itemWidth":8,"checksumWidth":8,"keyCheck":"630c7d8175160642"}}"""));

        //A key check of the wrong byte length cannot be a valid eight-byte tag.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":"630c7d81751606"}}"""));

        //A non-hex key check cannot decode at all.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":"zzzzzzzzzzzzzzzz"}}"""));
    }


    [TestMethod]
    public void TheWellKnownOfferShapeDeserializesAndMatchesTheLocalContract()
    {
        //The exact pinned width-8 offer shape under the well-known key deserializes and matches the contract.
        ReconciliationEnvelope<string> back = Deserialize("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":"630c7d8175160642"}}""");

        Assert.IsNotNull(back.Offer);
        Assert.IsTrue(back.Offer.Matches(LocalContract));
    }


    [TestMethod]
    public void SymbolsStrictnessRejectsBadStartIndexAndFieldWidths()
    {
        //A negative start index is never a legal stream position.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":-1,"symbols":[{"sum":"3132333435363738","checksum":"a57a71e920bf57a9"}]}}"""));

        //An empty symbols array carries no cell and is malformed.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":[]}}"""));

        //A sum of seven bytes is below the contract's item width.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":[{"sum":"31323334353637","checksum":"a57a71e920bf57a9"}]}}"""));

        //A sum of nine bytes is above the contract's item width.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":[{"sum":"313233343536373839","checksum":"a57a71e920bf57a9"}]}}"""));

        //A checksum of the wrong width does not match the contract's checksum width.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":[{"sum":"3132333435363738","checksum":"a57a71e9"}]}}"""));

        //A non-hex sum cannot decode.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":[{"sum":"zzzzzzzzzzzzzzzz","checksum":"a57a71e920bf57a9"}]}}"""));
    }


    [TestMethod]
    public void DoneStrictnessRejectsNonPositiveCounts()
    {
        //A done that absorbed zero symbols is impossible; completion takes at least one.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"done","payload":{"absorbedCount":0}}"""));

        //A negative absorbed count is forged.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"done","payload":{"absorbedCount":-1}}"""));
    }


    [TestMethod]
    public void CompletionStrictnessRejectsNegativeTransferCountAndAcceptsZero()
    {
        //A negative transfer count is forged; no completion ever sent fewer than zero transfer envelopes.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"completion","payload":{"transferCount":-1}}"""));

        //Zero is the quiescent-exchange cardinality and deserializes cleanly.
        ReconciliationEnvelope<string> back = Deserialize("""{"type":"completion","payload":{"transferCount":0}}""");
        Assert.IsNotNull(back.Completion);
        Assert.AreEqual(0, back.Completion.TransferCount);
    }


    [TestMethod]
    public void FetchAndElementsStrictnessRejectBadArraysWidthsAndDuplicates()
    {
        //Empty arrays carry nothing to fetch or resolve.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"fetch","payload":{"items":[],"last":true}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"elements","payload":{"entries":[],"last":true}}"""));

        //A fetch item of the wrong width violates the contract's item width.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"fetch","payload":{"items":["11121314"],"last":true}}"""));

        //An element entry's item of the wrong width violates the contract's item width.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"elements","payload":{"entries":[{"item":"11121314","element":"zeta"}],"last":true}}"""));

        //Duplicate fetch items are unrepresentable: decoded items are distinct by construction.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"fetch","payload":{"items":["1112131415161718","1112131415161718"],"last":true}}"""));

        //Duplicate element items likewise fail closed.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"elements","payload":{"entries":[{"item":"1112131415161718","element":"zeta"},{"item":"1112131415161718","element":"eta"}],"last":true}}"""));
    }


    [TestMethod]
    public void UnknownTypeAndTruncatedDocumentFailClosed()
    {
        //An unrecognized discriminator is a malformed envelope.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"evil","payload":{}}"""));

        //A cut-off document cannot parse; the reader exception is wrapped as MessageDeserializationException.
        Assert.Throws<MessageDeserializationException>(() => Deserialize("""{"type":"done","payload":{"absorbedCo"""));
    }


    [TestMethod]
    public void PresentButMalformedValuesFailClosed()
    {
        //A JSON-null hex field must fail closed, not surface a raw ArgumentNullException from the hex decode.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":null}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":[{"sum":null,"checksum":"a57a71e920bf57a9"}]}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"fetch","payload":{"items":[null],"last":true}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"elements","payload":{"entries":[{"item":null,"element":"zeta"}],"last":true}}"""));

        //A wrong-kind value where a string or hex field is expected must fail closed, not surface a raw
        //InvalidOperationException from GetString.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":12345678}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":123,"payload":{}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":true,"itemWidth":8,"checksumWidth":8,"keyCheck":"630c7d8175160642"}}"""));

        //A non-integer number (fractional or Int32-overflowing) or a wrong-kind value where an integer is
        //expected must fail closed, not surface a raw FormatException or InvalidOperationException.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"done","payload":{"absorbedCount":9999999999}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"done","payload":{"absorbedCount":1.5}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":"0","symbols":[{"sum":"3132333435363738","checksum":"a57a71e920bf57a9"}]}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":"8","checksumWidth":8,"keyCheck":"630c7d8175160642"}}"""));

        //A completion transfer count that is null, fractional, Int32-overflowing, or a string where an integer
        //is expected must fail closed rather than surface a raw accessor exception.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"completion","payload":{"transferCount":null}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"completion","payload":{"transferCount":9999999999}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"completion","payload":{"transferCount":1.5}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"completion","payload":{"transferCount":"0"}}"""));
    }


    /// <summary>
    /// A number, an object, or a null where a string member belongs is refused by the codec as a member of the
    /// wrong kind. Each frame is well formed apart from that one value.
    /// </summary>
    [TestMethod]
    [DataRow("""{"type":123,"payload":{}}""", "The envelope type")]
    [DataRow("""{"type":{},"payload":{}}""", "The envelope type")]
    [DataRow("""{"type":null,"payload":{}}""", "The envelope type")]
    [DataRow("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":12345678}}""", "A key check")]
    [DataRow("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":{}}}""", "A key check")]
    [DataRow("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":null}}""", "A key check")]
    [DataRow("""{"type":"offer","payload":{"itemDomain":null,"itemWidth":8,"checksumWidth":8,"keyCheck":"630c7d8175160642"}}""", "An item domain")]
    [DataRow("""{"type":"symbols","payload":{"startIndex":0,"symbols":[{"sum":null,"checksum":"a57a71e920bf57a9"}]}}""", "A symbol sum")]
    [DataRow("""{"type":"symbols","payload":{"startIndex":0,"symbols":[{"sum":"3132333435363738","checksum":{}}]}}""", "A symbol checksum")]
    [DataRow("""{"type":"fetch","payload":{"items":[42],"last":true}}""", "A fetch item")]
    [DataRow("""{"type":"elements","payload":{"entries":[{"item":null,"element":"zeta"}],"last":true}}""", "An element entry item")]
    [DataRow("""{"type":"context","payload":{"entries":[{"replica":42,"count":1}]}}""", "A context entry replica")]
    [DataRow("""{"type":"drop","payload":{"dots":[{"replica":null,"counter":1}]}}""", "A drop dot replica")]
    [DataRow("""{"type":"completionAnswer","payload":{"landed":false,"refusal":null}}""", "A refusal")]
    public void AStringMemberOfAnotherKindIsRefused(string payload, string label)
    {
        AssertCodecRefusal(payload, $"{label} must be a JSON string.");
    }


    /// <summary>A context entry whose replica is one byte short or long of an identifier is refused by the codec.</summary>
    [TestMethod]
    [DataRow(ReplicaId.Size - 1)]
    [DataRow(ReplicaId.Size + 1)]
    public void AContextReplicaOfAnotherWidthIsRefused(int width)
    {
        string payload = $$$"""{"type":"context","payload":{"entries":[{"replica":"{{{new string('1', 2 * width)}}}","count":1}]}}""";
        string message = string.Create(CultureInfo.InvariantCulture, $"A context entry replica must decode to {ReplicaId.Size} bytes, got {width}.");

        AssertCodecRefusal(payload, message);
    }


    /// <summary>A drop dot whose replica is one byte short or long of an identifier is refused by the codec.</summary>
    [TestMethod]
    [DataRow(ReplicaId.Size - 1)]
    [DataRow(ReplicaId.Size + 1)]
    public void ADropReplicaOfAnotherWidthIsRefused(int width)
    {
        string payload = $$$"""{"type":"drop","payload":{"dots":[{"replica":"{{{new string('1', 2 * width)}}}","counter":1}]}}""";
        string message = string.Create(CultureInfo.InvariantCulture, $"A drop dot replica must decode to {ReplicaId.Size} bytes, got {width}.");

        AssertCodecRefusal(payload, message);
    }


    [TestMethod]
    public void WrongKindContainersFailClosed()
    {
        //A non-object envelope or payload must fail closed, not surface a raw InvalidOperationException from
        //the property access.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("123"));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("null"));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"done","payload":42}"""));

        //A non-array where an array is expected must fail closed, not surface a raw InvalidOperationException
        //from GetArrayLength.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":null}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"fetch","payload":{"items":42,"last":true}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"elements","payload":{"entries":{},"last":true}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"completion","payload":42}"""));

        //A non-object array element where an object is expected must fail closed.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":[null]}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"elements","payload":{"entries":["zeta"],"last":true}}"""));
    }


    [TestMethod]
    public void MissingRequiredFieldsFailClosed()
    {
        //A required field absent from an otherwise well-formed object must fail closed as MessageDeserializationException, not
        //surface the framework's KeyNotFoundException from a raw property accessor. Each envelope arm is
        //exercised with one required field omitted.
        string replica = HexReplica();

        //The discriminator and the payload slot are both mandatory on the envelope itself.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"payload":{"absorbedCount":1}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"done"}"""));

        //The offer omits each of its scalars in turn.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemWidth":8,"checksumWidth":8,"keyCheck":"630c7d8175160642"}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":"structural","checksumWidth":8,"keyCheck":"630c7d8175160642"}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"keyCheck":"630c7d8175160642"}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8}}"""));

        //The symbols arm omits the start index, the array, then a field of a symbol.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"symbols":[{"sum":"3132333435363738","checksum":"a57a71e920bf57a9"}]}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":[{"checksum":"a57a71e920bf57a9"}]}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"symbols","payload":{"startIndex":0,"symbols":[{"sum":"3132333435363738"}]}}"""));

        //The done arm omits its only field.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"done","payload":{}}"""));

        //The fetch arm omits its items array.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"fetch","payload":{"last":true}}"""));

        //The elements arm omits its array, then a field of an entry.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"elements","payload":{"last":true}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"elements","payload":{"entries":[{"element":"zeta"}],"last":true}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"elements","payload":{"entries":[{"item":"1112131415161718"}],"last":true}}"""));

        //The context arm omits its entries array, then a field of an entry (the replica is read before the count).
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"context","payload":{}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"context","payload":{"entries":[{"count":1}]}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize($$$"""{"type":"context","payload":{"entries":[{"replica":"{{{replica}}}"}]}}"""));

        //The drop arm omits its dots array, then a field of a dot.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"drop","payload":{}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"drop","payload":{"dots":[{"counter":1}]}}"""));
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize($$$"""{"type":"drop","payload":{"dots":[{"replica":"{{{replica}}}"}]}}"""));

        //The completion arm omits its only field.
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"completion","payload":{}}"""));
    }


    [TestMethod]
    public void SerializerRefusesAnEnvelopeWithoutExactlyOnePayload()
    {
        SerializeMessageDelegate<ReconciliationEnvelope<string>> serialize =
            ReconciliationJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value));

        //Zero payloads has no wire shape.
        ReconciliationEnvelope<string> empty = new(null, null, null, null, null, null, null, null, null, null);
        Assert.ThrowsExactly<ArgumentException>(() => serialize(empty, new ArrayBufferWriter<byte>()));

        //Two payloads is ambiguous on the wire and refused.
        ReconciliationEnvelope<string> two = new(ReconciliationOffer.FromContract(LocalContract), null, new ReconciliationDone(6), null, null, null, null, null, null, null);
        Assert.ThrowsExactly<ArgumentException>(() => serialize(two, new ArrayBufferWriter<byte>()));

        //Two payloads including the completion slot is equally ambiguous and refused, so the serializer's payload
        //count covers the new slot.
        ReconciliationEnvelope<string> completionAndDone = new(null, null, new ReconciliationDone(6), null, null, null, null, new ReconciliationCompletion(1), null, null);
        Assert.ThrowsExactly<ArgumentException>(() => serialize(completionAndDone, new ArrayBufferWriter<byte>()));

        //The answer slot counts like the others: an answer beside another payload is two.
        ReconciliationEnvelope<string> answerAndCompletion = new(null, null, null, null, null, null, null, new ReconciliationCompletion(1), ReconciliationCompletionAnswer.Landed, null);
        Assert.ThrowsExactly<ArgumentException>(() => serialize(answerAndCompletion, new ArrayBufferWriter<byte>()));

        //A null envelope is a programming error surfaced as ArgumentNullException.
        Assert.ThrowsExactly<ArgumentNullException>(() => serialize(null!, new ArrayBufferWriter<byte>()));
    }


    /// <summary>A fetch and an elements frame carry their last-part flag across the wire in both values.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void TheLastMemberRoundTrips(bool isLast)
    {
        ReconciliationFetch fetch = new([ItemOne], isLast);
        Assert.AreEqual(fetch, RoundTrip(ReconciliationEnvelope<string>.ForFetch(fetch)).Fetch);

        ReconciliationElements<string> elements = new([new ReconciliationElementEntry<string>(ItemOne, "zeta")], isLast);
        Assert.AreEqual(elements, RoundTrip(ReconciliationEnvelope<string>.ForElements(elements)).Elements);
    }


    /// <summary>Pins the exact wire text of the fetch, elements, and continue frames.</summary>
    [TestMethod]
    public void PartedFramesHaveThePinnedWireShape()
    {
        Assert.AreEqual(
            """{"type":"fetch","payload":{"items":["1112131415161718"],"last":false}}""",
            Serialize(ReconciliationEnvelope<string>.ForFetch(new ReconciliationFetch([ItemOne], isLast: false))));
        Assert.AreEqual(
            """{"type":"elements","payload":{"entries":[{"item":"1112131415161718","element":"zeta"}],"last":true}}""",
            Serialize(ReconciliationEnvelope<string>.ForElements(new ReconciliationElements<string>([new ReconciliationElementEntry<string>(ItemOne, "zeta")], isLast: true))));
        Assert.AreEqual(
            """{"type":"continue","payload":{}}""",
            Serialize(ReconciliationEnvelope<string>.ForContinue(new ReconciliationContinue())));
    }


    [TestMethod]
    public void TheContinueFrameRoundTrips()
    {
        ReconciliationEnvelope<string> envelope = ReconciliationEnvelope<string>.ForContinue(new ReconciliationContinue());

        Assert.AreEqual(envelope, RoundTrip(envelope));
    }


    /// <summary>Each frame is well formed apart from the absent last-part flag.</summary>
    [TestMethod]
    [DataRow("""{"type":"fetch","payload":{"items":["1112131415161718"]}}""")]
    [DataRow("""{"type":"elements","payload":{"entries":[{"item":"1112131415161718","element":"zeta"}]}}""")]
    public void AFrameWithoutTheLastMemberIsRefused(string payload)
    {
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(payload));
    }


    /// <summary>Each frame is well formed apart from the kind of its last-part flag.</summary>
    [TestMethod]
    [DataRow("""{"type":"fetch","payload":{"items":["1112131415161718"],"last":"true"}}""")]
    [DataRow("""{"type":"fetch","payload":{"items":["1112131415161718"],"last":null}}""")]
    [DataRow("""{"type":"elements","payload":{"entries":[{"item":"1112131415161718","element":"zeta"}],"last":1}}""")]
    [DataRow("""{"type":"elements","payload":{"entries":[{"item":"1112131415161718","element":"zeta"}],"last":null}}""")]
    public void AFrameWithANonBooleanLastMemberIsRefused(string payload)
    {
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(payload));
    }


    /// <summary>Both occurrences carry the same legal value, so only the repetition of the name can refuse the frame.</summary>
    [TestMethod]
    [DataRow("""{"type":"fetch","payload":{"items":["1112131415161718"],"last":true,"last":true}}""")]
    [DataRow("""{"type":"elements","payload":{"entries":[{"item":"1112131415161718","element":"zeta"}],"last":true,"last":true}}""")]
    public void AFrameWithARepeatedLastMemberIsRefused(string payload)
    {
        Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(payload));
    }


    /// <summary>A continue payload beside another payload is two, and the serializer refuses it.</summary>
    [TestMethod]
    public void SerializerRefusesAContinueBesideAnotherPayload()
    {
        ReconciliationEnvelope<string> two = ReconciliationEnvelope<string>.ForDone(new ReconciliationDone(6)) with { Continue = new ReconciliationContinue() };

        Assert.ThrowsExactly<ArgumentException>(() => Serialize(two));
    }


    private static string Serialize(ReconciliationEnvelope<string> envelope)
    {
        var buffer = new ArrayBufferWriter<byte>();
        ReconciliationJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value))(envelope, buffer);

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }


    private static ReconciliationEnvelope<string> RoundTrip(ReconciliationEnvelope<string> envelope)
    {
        var buffer = new ArrayBufferWriter<byte>();
        ReconciliationJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value))(envelope, buffer);

        return ReconciliationJson.CreateEnvelopeDeserializer<string>(LocalContract, element => element.GetString()!)(new ReadOnlySequence<byte>(buffer.WrittenMemory));
    }


    [TestMethod]
    public void AnEnvelopeWithADuplicatedTypePropertyIsRefused()
    {
        //Both values are the same legal one, so only the repetition of the name can refuse the envelope.
        MessageDeserializationException refusal = Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize("""{"type":"completion","type":"completion","payload":{"transferCount":0}}"""));
        Assert.IsInstanceOfType<System.Text.Json.JsonException>(refusal.InnerException);
    }


    /// <summary>
    /// Every envelope codec factory refuses a null argument when the codec is built, naming the argument.
    /// </summary>
    [TestMethod]
    public void CodecFactoriesRejectNullArguments()
    {
        Assert.AreEqual("writeElement", Assert.ThrowsExactly<ArgumentNullException>(() => ReconciliationJson.CreateEnvelopeSerializer<string>(null!)).ParamName);
        Assert.AreEqual("contract", Assert.ThrowsExactly<ArgumentNullException>(() => ReconciliationJson.CreateEnvelopeDeserializer<string>(null!, element => element.GetString()!)).ParamName);
        Assert.AreEqual("readElement", Assert.ThrowsExactly<ArgumentNullException>(() => ReconciliationJson.CreateEnvelopeDeserializer<string>(LocalContract, null!)).ParamName);
    }


    /// <summary>
    /// A frame the codec refuses carries a message that states what the frame got wrong.
    /// </summary>
    /// <param name="payload">The envelope as written on the wire.</param>
    /// <param name="message">The refusal the codec states.</param>
    [TestMethod]
    [DataRow("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":"630c7d81751606"}}""", "A key check must decode to eight bytes, got 7.")]
    [DataRow("""{"type":"offer","payload":{"itemDomain":"structural","itemWidth":8,"checksumWidth":8,"keyCheck":"zzzzzzzzzzzzzzzz"}}""", "A key check must be hex-encoded.")]
    [DataRow("""{"type":"symbols","payload":{"startIndex":0,"symbols":[]}}""", "A symbol batch must carry at least one symbol.")]
    [DataRow("""{"type":"done","payload":{"absorbedCount":0}}""", "An absorbed count must be at least one, got 0.")]
    [DataRow("""{"type":"done","payload":{}}""", "A done must carry a 'absorbedCount' field.")]
    [DataRow("""{"type":"fetch","payload":{"items":[],"last":true}}""", "A fetch must carry at least one item.")]
    [DataRow("""{"type":"fetch","payload":{"items":42,"last":true}}""", "An items field must be a JSON array.")]
    [DataRow("""{"type":"fetch","payload":{"items":["1112131415161718","1112131415161718"],"last":true}}""", "The payload carries values a reconciliation message rejects.")]
    [DataRow("""{"type":"elements","payload":{"entries":[],"last":true}}""", "An elements message must carry at least one entry.")]
    [DataRow("""{"type":"drop","payload":{"dots":[]}}""", "A drop must carry at least one dot.")]
    [DataRow("""{"type":"completion","payload":{"transferCount":-1}}""", "A transfer count cannot be negative, got -1.")]
    [DataRow("""{"type":"continue","payload":42}""", "The envelope payload must be a JSON object.")]
    public void ARefusalStatesWhatTheFrameGotWrong(string payload, string message)
    {
        AssertCodecRefusal(payload, message);
    }


    private static ReconciliationEnvelope<string> Deserialize(string json)
    {
        return ReconciliationJson.CreateEnvelopeDeserializer<string>(LocalContract, element => element.GetString()!)(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)));
    }


    /// <summary>Asserts that the payload is refused by the codec's own check that states the given message.</summary>
    private static void AssertCodecRefusal(string payload, string message)
    {
        MessageDeserializationException refusal = Assert.ThrowsExactly<MessageDeserializationException>(() => Deserialize(payload));

        Assert.IsNotNull(refusal.InnerException);
        Assert.AreEqual(typeof(JsonException), refusal.InnerException.GetType());
        Assert.AreEqual(message, refusal.InnerException.Message);
    }


    private static string HexReplica()
    {
        Span<byte> buffer = stackalloc byte[ReplicaId.Size];
        buffer[0] = 1;

        return Convert.ToHexStringLower(buffer);
    }
}
