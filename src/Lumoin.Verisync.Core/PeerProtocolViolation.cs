namespace Lumoin.Verisync.Core;

/// <summary>
/// Which protocol rule a peer broke.
/// </summary>
/// <remarks>
/// <para>
/// Each member names something the peer's bytes or messages got wrong, as <see cref="ConsensusRefusal"/> names
/// the rules an operation is refused on. A defect of this host's own never carries one of these; it surfaces as
/// an <see cref="System.InvalidOperationException"/>.
/// </para>
/// <para>
/// One rule is one member however many places raise it. <see cref="OutOfTurn"/> is raised for every message that
/// is not legal for the receiving session's role, mode, or phase; the exception's message names the message.
/// </para>
/// <para>
/// The zero value claims nothing, so a default-valued violation cannot be read as a rule that was broken.
/// </para>
/// </remarks>
public enum PeerProtocolViolation
{
    /// <summary>No rule is named. Nothing raises this, and an exception carrying it has not said which rule was broken.</summary>
    Unspecified = 0,

    /// <summary>The channel ended part-way through a frame.</summary>
    TornFrame = 1,

    /// <summary>A frame declares a payload longer than the configured maximum.</summary>
    FrameTooLong = 2,

    /// <summary>A padded frame is shorter than its inner length prefix, or its inner length reaches past the padded frame.</summary>
    PaddingOutOfBounds = 3,

    /// <summary>
    /// An item-stream frame is shorter than its item count, declares more items than its remaining bytes can
    /// hold, or carries bytes beyond its declared items.
    /// </summary>
    MalformedItemStreamFrame = 4,

    /// <summary>
    /// A message is not legal for the session's role, mode, or phase, including a second causal context, a
    /// context or drop received by an add-only session, a continue frame that no part waits for, and a part of one
    /// transfer that arrives before the previous transfer is whole or after its own last part.
    /// </summary>
    OutOfTurn = 5,

    /// <summary>The peer's offer does not match the local reconciliation contract.</summary>
    ContractMismatch = 6,

    /// <summary>A symbol batch does not start at the decoder's absorbed count.</summary>
    SymbolGap = 7,

    /// <summary>A remove-aware decode completed, or the done signal arrived, before the peer's causal context.</summary>
    MissingContext = 8,

    /// <summary>The peer's causal context is not a valid clock.</summary>
    MalformedContext = 9,

    /// <summary>The completion frame's transfer count differs from the number of transfers received.</summary>
    TransferCountMismatch = 10,

    /// <summary>
    /// A fetch answer carries an item that is not outstanding, because it was never fetched or was already answered, or
    /// its last flag disagrees with whether items are still outstanding.
    /// </summary>
    FetchAnswerMismatch = 11,

    /// <summary>A symbol's widths differ from the contract's.</summary>
    MalformedSymbol = 12,

    /// <summary>
    /// The peer's symbol stream passed the session's <see cref="AntiEntropySession{TElement}.MaxAbsorbedSymbols"/>
    /// without the difference decoding.
    /// </summary>
    SymbolLimitExceeded = 13,

    /// <summary>
    /// The peer's causal context is further ahead of the local clock than the bound allows; see
    /// <see cref="VectorClock.EnsureAdvanceWithin(VectorClock, long)"/> and
    /// <see cref="AntiEntropySession{TElement}.MaxCounterAdvance"/>.
    /// </summary>
    CounterAdvanceExceeded = 14,

    /// <summary>
    /// The peer's register would move the local register's timestamp further past the reference instant than the
    /// bound allows; see
    /// <see cref="LwwRegister{TValue}.EnsureAdvanceWithin(LwwRegister{TValue}, Timestamp, System.TimeSpan)"/>.
    /// </summary>
    TimestampAdvanceExceeded = 15,

    /// <summary>A drop names a dot that is not the dot of any entry the session served to the peer.</summary>
    DropNamesUnservedEntry = 16,

    /// <summary>
    /// An entry of a remove-aware transfer does not have a dot strictly above the previous entry's, in the order of the
    /// replica's unsigned bytes and then the counter, within one part or across parts.
    /// </summary>
    TransferOutOfOrder = 17,

    /// <summary>A push carries an entry whose dot the causal context this side sent already covers.</summary>
    PushCoveredByContext = 18,

    /// <summary>A fetch names an item this side does not hold, or more items than the session was built with.</summary>
    FetchNamesUnheldItem = 19,

    /// <summary>A fetch names an item twice across its parts.</summary>
    FetchNamesItemTwice = 20,

    /// <summary>
    /// An entry of a remove-aware transfer has a dot whose counter is below one or above the counter the peer's own
    /// causal context has for the dot's replica.
    /// </summary>
    ElementDotOutsideContext = 21
}
