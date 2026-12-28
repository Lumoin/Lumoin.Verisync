using System.Threading.Tasks;

namespace Lumoin.Verisync.Core;

/// <summary>
/// The explicit choice to run without durability: persist delegates that keep nothing, for tests and for
/// clusters that need not survive a restart.
/// </summary>
/// <remarks>
/// <para>
/// Nothing a host answers from under one of these delegates survives a restart. A node that restarts returns
/// without its promises, votes, recorded proposals and learned records, and agreement is not protected across
/// that restart.
/// </para>
/// <para>
/// Each method returns one delegate instance per type argument, and the host that takes it recognises that
/// instance by reference. It then takes no state snapshot, writes nothing and records nothing as durable. A
/// delegate a host writes itself, one that does nothing included, is not recognised: it takes the ordinary
/// durable path, so it is invoked with the state and its return is recorded as a completed write. The same
/// holds for a new delegate wrapped around one of these instances.
/// </para>
/// </remarks>
public static class EphemeralPersistence
{
    /// <summary>The choice to keep nothing of an acceptor, for <see cref="ConsensusNode{TValue}.RunAsync"/>.</summary>
    /// <typeparam name="TValue">The register value type.</typeparam>
    /// <returns>The delegate that keeps nothing, the same instance on every call for one type argument.</returns>
    public static PersistAcceptorDelegate<TValue> Acceptor<TValue>() => Choices<TValue>.Acceptor;


    /// <summary>The choice to keep nothing of a recorder, for <see cref="QuePaxaNode{TValue}.RunAsync"/>.</summary>
    /// <typeparam name="TValue">The register value type.</typeparam>
    /// <returns>The delegate that keeps nothing, the same instance on every call for one type argument.</returns>
    public static PersistRecorderDelegate<TValue> Recorder<TValue>() => Choices<TValue>.Recorder;


    /// <summary>The choice to keep nothing of a Raft node, for <see cref="RaftRunner{TCommand}.RunAsync"/>.</summary>
    /// <typeparam name="TCommand">The application command type replicated by the log.</typeparam>
    /// <returns>The delegate that keeps nothing, the same instance on every call for one type argument.</returns>
    public static PersistRaftStateDelegate<TCommand> RaftState<TCommand>() => Choices<TCommand>.RaftState;


    /// <summary>The choice to keep nothing of a versioned host, for <see cref="QuePaxaVersionedRunner{TValue}.RunAsync"/>.</summary>
    /// <typeparam name="TValue">The application value type.</typeparam>
    /// <returns>The delegate that keeps nothing, the same instance on every call for one type argument.</returns>
    public static PersistVersionedNodeDelegate<TValue> VersionedNode<TValue>() => Choices<TValue>.VersionedNode;


    /// <summary>Whether <paramref name="persist"/> is the instance <see cref="Acceptor{TValue}"/> returns.</summary>
    /// <typeparam name="TValue">The register value type.</typeparam>
    /// <param name="persist">The delegate a host was given.</param>
    /// <returns><see langword="true"/> when the host is to write nothing.</returns>
    internal static bool KeepsNothing<TValue>(PersistAcceptorDelegate<TValue> persist) => ReferenceEquals(persist, Choices<TValue>.Acceptor);


    /// <summary>Whether <paramref name="persist"/> is the instance <see cref="Recorder{TValue}"/> returns.</summary>
    /// <typeparam name="TValue">The register value type.</typeparam>
    /// <param name="persist">The delegate a host was given.</param>
    /// <returns><see langword="true"/> when the host is to write nothing.</returns>
    internal static bool KeepsNothing<TValue>(PersistRecorderDelegate<TValue> persist) => ReferenceEquals(persist, Choices<TValue>.Recorder);


    /// <summary>Whether <paramref name="persist"/> is the instance <see cref="RaftState{TCommand}"/> returns.</summary>
    /// <typeparam name="TCommand">The application command type replicated by the log.</typeparam>
    /// <param name="persist">The delegate a host was given.</param>
    /// <returns><see langword="true"/> when the host is to write nothing.</returns>
    internal static bool KeepsNothing<TCommand>(PersistRaftStateDelegate<TCommand> persist) => ReferenceEquals(persist, Choices<TCommand>.RaftState);


    /// <summary>Whether <paramref name="persist"/> is the instance <see cref="VersionedNode{TValue}"/> returns.</summary>
    /// <typeparam name="TValue">The application value type.</typeparam>
    /// <param name="persist">The delegate a host was given.</param>
    /// <returns><see langword="true"/> when the host is to write nothing.</returns>
    internal static bool KeepsNothing<TValue>(PersistVersionedNodeDelegate<TValue> persist) => ReferenceEquals(persist, Choices<TValue>.VersionedNode);


    /// <summary>Holds the one instance of each delegate for a type argument.</summary>
    /// <typeparam name="T">The value or command type of the delegates.</typeparam>
    private static class Choices<T>
    {
        /// <summary>The acceptor delegate that keeps nothing.</summary>
        public static PersistAcceptorDelegate<T> Acceptor { get; } = static (_, _) => ValueTask.CompletedTask;

        /// <summary>The recorder delegate that keeps nothing.</summary>
        public static PersistRecorderDelegate<T> Recorder { get; } = static (_, _) => ValueTask.CompletedTask;

        /// <summary>The Raft state delegate that keeps nothing.</summary>
        public static PersistRaftStateDelegate<T> RaftState { get; } = static (_, _) => ValueTask.CompletedTask;

        /// <summary>The versioned host delegate that keeps nothing.</summary>
        public static PersistVersionedNodeDelegate<T> VersionedNode { get; } = static (_, _) => ValueTask.CompletedTask;
    }
}
