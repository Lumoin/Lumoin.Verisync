namespace Lumoin.Verisync.Core;

/// <summary>
/// The advisory lifecycle phase of an <see cref="AntiEntropySession{TElement}"/>, written only by the session's
/// single consumer loop and read by hosts to pace their gossip. The phases run in order for the happy path,
/// from <see cref="Created"/> before the loop starts to a terminal state: <see cref="Completed"/> for an
/// exchange that landed, <see cref="Refused"/> for one a side refused, <see cref="Unanswered"/>
/// for an initiator wound down while its completion frame was unanswered, <see cref="Incomplete"/> for a side
/// wound down between the done signal and that frame, and <see cref="Interrupted"/> for a wind-down before either.
/// </summary>
public enum AntiEntropySessionState
{
    /// <summary>Before <see cref="AntiEntropySession{TElement}.RunAsync"/> has started the consumer loop.</summary>
    Created = 0,

    /// <summary>Own offer sent; the peer's offer has not yet been validated against the local contract.</summary>
    Pinning = 1,

    /// <summary>Offers exchanged and matched; coded symbols are flowing between the two sides.</summary>
    Reconciling = 2,

    /// <summary>
    /// Initiator: done sent, and its fetch, the answer to it, or its push is unfinished. Responder: done received,
    /// serving the fetch or applying what the initiator sends.
    /// </summary>
    Resolving = 3,

    /// <summary>
    /// Initiator only: its completion frame is sent and the serving end's answer is outstanding. It has run its
    /// own applies and folds, and it has no word yet on whether its transfers landed, so
    /// <see cref="AntiEntropySession{TElement}.IsConverged"/> is <see langword="false"/>.
    /// </summary>
    Completing = 4,

    /// <summary>
    /// Terminal: the exchange finished. An initiator reaches it when the serving end answered its completion
    /// frame as landed. A responder reaches it on the initiator's completion frame, once the frame's count
    /// matched the transfers received, every transfer was applied, and a remove-aware session folded the
    /// initiator's whole context. <see cref="AntiEntropySession{TElement}.IsConverged"/> is <see langword="true"/> at this state and at no
    /// other terminal state.
    /// </summary>
    Completed = 5,

    /// <summary>
    /// Terminal: one side refused the exchange. The serving end's host refused a part of a transfer or the last fold,
    /// the serving end's contract does not match the offer, or a side had a frame its channel cannot carry.
    /// <see cref="AntiEntropySession{TElement}.Refusal"/> carries the words, and
    /// <see cref="AntiEntropySession{TElement}.IsConverged"/> is <see langword="false"/>.
    /// </summary>
    Refused = 6,

    /// <summary>
    /// Terminal, initiator only: the host wound the session down through
    /// <see cref="AntiEntropySession{TElement}.Complete"/> after the completion frame was sent and before any
    /// answer. The initiator has run its own applies and folds, but whether its transfers landed is unknown, so
    /// <see cref="AntiEntropySession{TElement}.IsConverged"/> is <see langword="false"/>.
    /// </summary>
    Unanswered = 7,

    /// <summary>
    /// Terminal: the host wound the session down through <see cref="AntiEntropySession{TElement}.Complete"/>
    /// before the done signal, and the consumer loop has returned. A remove-aware side reaching this state has
    /// applied nothing and folded no peer context at all.
    /// <see cref="AntiEntropySession{TElement}.IsConverged"/> stays <see langword="false"/> at this state.
    /// </summary>
    Interrupted = 8,

    /// <summary>
    /// Terminal: the host wound the session down through
    /// <see cref="AntiEntropySession{TElement}.Complete"/> after the done signal and before the completion frame, with
    /// no refusal recorded. The parts that arrived were applied, each with the context it accounts for, and that much
    /// is final. Whether the peer had more to send is unknown to either role: the peer may have failed or refused, and
    /// the word of that been lost.
    /// <see cref="AntiEntropySession{TElement}.IsConverged"/> is <see langword="false"/>, and the next session
    /// reconciles what is missing.
    /// </summary>
    Incomplete = 9,
}
