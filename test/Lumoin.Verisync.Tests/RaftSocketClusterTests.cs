using Lumoin.Base;
using Lumoin.Verisync.Core;
using Lumoin.Verisync.Json;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace Lumoin.Verisync.Tests;

/// <summary>
/// Drives the runner over a real localhost socket mesh with <see cref="RaftJson"/> envelope codecs and persist
/// hooks, mirroring <see cref="SocketClusterTests"/> plumbing and cleanup discipline: every node owns one
/// listener, one directed outbound link to each peer, and an inbound reader loop per peer that feeds the local
/// runner. The class must survive three consecutive full runs, so no fixed sleep is used as
/// synchronization.
/// </summary>
[TestClass]
internal sealed class RaftSocketClusterTests
{
    private const int NodeCount = 3;

    public TestContext TestContext { get; set; } = null!;


    [TestMethod]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "All listeners, sockets, runners, and reader loops are tracked in the mesh and disposed in its DisposeAsync.")]
    public async Task ThreeSocketNodesElectProposeAndApplyTheSameSequence()
    {
        //An election then three proposals through the leader must replicate over real sockets so every node
        //applies the identical command sequence.
        SocketMesh mesh = await SocketMesh.BuildAsync(NodeCount, TestContext.CancellationToken).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable meshCleanup = mesh.ConfigureAwait(false);

        ReplicaId leader = await ElectAnyLeaderAsync(mesh, TestContext.CancellationToken).ConfigureAwait(false);

        await mesh.ProposeAsync(leader, "a", TestContext.CancellationToken).ConfigureAwait(false);
        await mesh.ProposeAsync(leader, "b", TestContext.CancellationToken).ConfigureAwait(false);
        await mesh.ProposeAsync(leader, "c", TestContext.CancellationToken).ConfigureAwait(false);

        await DriveUntilAsync(mesh, () => mesh.Members.All(id => Commands(mesh.Applied(id)).Length >= 3), TestContext.CancellationToken).ConfigureAwait(false);

        string[] expected = ["a", "b", "c"];
        foreach(ReplicaId id in mesh.Members)
        {
            Assert.AreSequenceEqual(expected, Commands(mesh.Applied(id)));
        }
    }


    [TestMethod]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "All listeners, sockets, runners, and reader loops are tracked in the mesh and disposed in its DisposeAsync.")]
    public async Task ARestartedSocketFollowerConvergesToTheSameAppliedContent()
    {
        //After commitment, stop one follower's runner, restore a fresh node from its captured persisted state,
        //reconnect, heartbeat, and assert it converges to the same applied content. Apply is at-least-once
        //across restart, so the assertion is on the final applied LOG CONTENT, never the invocation count.
        SocketMesh mesh = await SocketMesh.BuildAsync(NodeCount, TestContext.CancellationToken).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable meshCleanup = mesh.ConfigureAwait(false);

        ReplicaId leader = await ElectAnyLeaderAsync(mesh, TestContext.CancellationToken).ConfigureAwait(false);

        await mesh.ProposeAsync(leader, "x", TestContext.CancellationToken).ConfigureAwait(false);
        await mesh.ProposeAsync(leader, "y", TestContext.CancellationToken).ConfigureAwait(false);
        await DriveUntilAsync(mesh, () => mesh.Members.All(id => Commands(mesh.Applied(id)).Length >= 2), TestContext.CancellationToken).ConfigureAwait(false);

        ReplicaId follower = mesh.Members.First(id => id != leader);
        await mesh.RestartFromLastPersistedAsync(follower, TestContext.CancellationToken).ConfigureAwait(false);

        //Heartbeats from the leader catch the restarted follower up over the reconnected link.
        await DriveUntilAsync(mesh, () => Commands(mesh.Applied(follower)).Length >= 2, TestContext.CancellationToken).ConfigureAwait(false);

        string[] expected = ["x", "y"];
        Assert.AreSequenceEqual(expected, Commands(mesh.Applied(follower)));
        Assert.AreSequenceEqual(expected, Commands(mesh.Applied(leader)));

        //The persist hook fired on the restored node too: a durable host always saw the state before output.
        Assert.IsGreaterThan(0, mesh.PersistCount(follower));
    }


    /// <summary>
    /// The cause of a refused append crosses the socket: the third node knows a committed entry the elected
    /// leader lacks, and both hosts report that conflict, the leader's report coming from the decoded reply.
    /// </summary>
    /// <remarks>
    /// The second node has lost the entry, so the first is elected with its vote whatever the third answers.
    /// </remarks>
    [TestMethod]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "All listeners, sockets, runners, and reader loops are tracked in the mesh and disposed in its DisposeAsync.")]
    public async Task ACommittedEntryConflictIsReportedByBothNodesOverASocket()
    {
        SocketMesh mesh = await SocketMesh.BuildAsync(NodeCount, TestContext.CancellationToken, FormerLeaderAtTheThirdNode).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable meshCleanup = mesh.ConfigureAwait(false);
        ReplicaId elected = mesh.Members[0];
        ReplicaId diverged = mesh.Members[2];

        await mesh.Runner(elected).TriggerElectionAsync(TestContext.CancellationToken).ConfigureAwait(false);
        await mesh.WaitForAppendRepliesAsync(1, TestContext.CancellationToken).ConfigureAwait(false);
        await mesh.ProposeAsync(elected, "replacement", TestContext.CancellationToken).ConfigureAwait(false);

        RaftDivergence refused = await mesh.Divergences(diverged).ReadAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);
        RaftDivergence reported = await mesh.Divergences(elected).ReadAsync(TestContext.CancellationToken).AsTask().WaitAsync(TestContext.CancellationToken).ConfigureAwait(false);

        Term term = new(2);
        Assert.AreEqual(new RaftDivergence(RaftRole.Follower, elected, term, AppendEntriesRefusal.CommittedEntryConflict), refused);
        Assert.AreEqual(new RaftDivergence(RaftRole.Leader, diverged, term, AppendEntriesRefusal.CommittedEntryConflict), reported);
    }


    /// <summary>
    /// Builds the third node as the deposed leader of term one with a committed entry, and the others as members
    /// of term one that hold nothing.
    /// </summary>
    private static RaftNode<string> FormerLeaderAtTheThirdNode(ReplicaId id, ImmutableArray<ReplicaId> members)
    {
        if(id != members[2])
        {
            return RaftNode<string>.FromState(id, members, new RaftNodeState<string>(Term.First, [], []));
        }

        RaftNode<string> former = new(id, members);
        Assert.IsTrue(former.ReceiveVote(members[1], new RequestVoteReply(former.StartElection().Term, true)));
        LogIndex index = former.Propose("committed");
        former.ReceiveAppendEntriesReply(members[1], new AppendEntriesReply(former.CurrentTerm, AppendEntriesRefusal.None, index));

        return former;
    }


    /// <summary>
    /// Triggers an election on the first node, the only one that runs, and returns it once a follower has answered
    /// the append a new leader opens with.
    /// </summary>
    private static async Task<ReplicaId> ElectAnyLeaderAsync(SocketMesh mesh, CancellationToken cancellationToken)
    {
        await mesh.Runner(mesh.Members[0]).TriggerElectionAsync(cancellationToken).ConfigureAwait(false);
        await mesh.WaitForAppendRepliesAsync(1, cancellationToken).ConfigureAwait(false);

        return mesh.Members.First(id => mesh.Node(id).Role == RaftRole.Leader);
    }


    /// <summary>Drives heartbeats from the leader, one round of follower answers at a time, until the predicate holds.</summary>
    /// <remarks>
    /// A follower applies before it answers, so each round's answers are the observed event the next check follows.
    /// The token only ends a run whose cluster has stopped answering.
    /// </remarks>
    private static async Task DriveUntilAsync(SocketMesh mesh, Func<bool> satisfied, CancellationToken cancellationToken)
    {
        while(!satisfied())
        {
            long answered = mesh.AppendReplies + mesh.Members.Length - 1;
            ReplicaId leader = mesh.Members.First(id => mesh.Node(id).Role == RaftRole.Leader);
            await mesh.Runner(leader).TriggerHeartbeatAsync(cancellationToken).ConfigureAwait(false);
            await mesh.WaitForAppendRepliesAsync(answered, cancellationToken).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Collapses the applied entries to one command per committed index, in index order: apply is at-least-once
    /// across a restart, so de-duplicating by index keeps the comparison about converged content, not counts.
    /// </summary>
    private static string[] Commands(IReadOnlyCollection<(LogIndex Index, string Command)> applied)
    {
        return applied
            .GroupBy(entry => entry.Index)
            .OrderBy(group => group.Key)
            .Select(group => group.First().Command)
            .ToArray();
    }


    /// <summary>
    /// A localhost socket mesh of runners.
    /// </summary>
    /// <remarks>
    /// Each node has its own listener and a directed outbound link to every peer; a peer's inbound link is read
    /// by a loop that feeds the local runner's SubmitAsync. Everything is tracked so DisposeAsync can tear it
    /// all down even if a test fails mid-flight.
    /// </remarks>
    private sealed class SocketMesh: IAsyncDisposable
    {
        private static readonly SerializeMessageDelegate<RaftEnvelope<string>> SerializeEnvelope =
            RaftJson.CreateEnvelopeSerializer<string>((writer, value) => writer.WriteStringValue(value));
        private static readonly DeserializeMessageDelegate<RaftEnvelope<string>> DeserializeEnvelope =
            RaftJson.CreateEnvelopeDeserializer<string>(element => element.GetString()!);

        private readonly ImmutableArray<ReplicaId> members;
        private readonly CancellationToken cancellationToken;
        private readonly Func<ReplicaId, ImmutableArray<ReplicaId>, RaftNode<string>>? initial;
        private readonly Dictionary<ReplicaId, Channel<RaftDivergence>> divergences = [];
        private readonly List<TcpListener> listeners = [];
        private readonly List<TcpClient> sockets = [];
        private readonly List<Task> readerLoops = [];
        private readonly Dictionary<ReplicaId, RaftNode<string>> nodes = [];
        private readonly Dictionary<ReplicaId, RaftRunner<string>> runners = [];
        private readonly Dictionary<ReplicaId, Task> runTasks = [];
        private readonly Dictionary<ReplicaId, ConcurrentQueue<(LogIndex Index, string Command)>> applied = [];
        private readonly Dictionary<ReplicaId, RaftNodeState<string>> lastPersisted = [];
        private readonly Dictionary<ReplicaId, int> persistCounts = [];
        private readonly Dictionary<(ReplicaId From, ReplicaId To), MessageChannelWriter<RaftEnvelope<string>>> outbound = [];
        private readonly ConcurrentDictionary<ReplicaId, TaskCompletionSource> passed = [];
        private readonly Lock repliesGate = new();
        private long appendReplies;
        private TaskCompletionSource replyArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);


        private SocketMesh(ImmutableArray<ReplicaId> members, Func<ReplicaId, ImmutableArray<ReplicaId>, RaftNode<string>>? initial, CancellationToken cancellationToken)
        {
            this.members = members;
            this.cancellationToken = cancellationToken;
            this.initial = initial;
        }


        public ImmutableArray<ReplicaId> Members => members;


        public RaftNode<string> Node(ReplicaId id) => nodes[id];


        public RaftRunner<string> Runner(ReplicaId id) => runners[id];


        public ConcurrentQueue<(LogIndex Index, string Command)> Applied(ReplicaId id) => applied[id];


        public int PersistCount(ReplicaId id) => persistCounts[id];


        /// <summary>
        /// Proposes a command to a leader and waits until its loop has passed the proposal, which then has to be
        /// answered.
        /// </summary>
        /// <remarks>
        /// The loop takes its queue in order, so its answer to a vote request queued behind the proposal shows that it
        /// has passed the proposal. The request is of a term every node has left, so it changes nothing.
        /// </remarks>
        public async Task ProposeAsync(ReplicaId leader, string command, CancellationToken token)
        {
            Task<LogIndex> proposal = runners[leader].ProposeAsync(command, token);

            ReplicaId peer = members.First(id => id != leader);
            TaskCompletionSource answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            passed[leader] = answered;
            RequestVoteRequest stale = new(Term.Zero, peer, LogIndex.BeforeFirst, Term.Zero);
            await runners[leader].SubmitAsync(RaftEnvelope<string>.ForVoteRequest(peer, stale), token).ConfigureAwait(false);
            await RunEnds.SignalledAsync(answered.Task, runTasks[leader], token).ConfigureAwait(false);

            _ = await RunEnds.Settled(proposal).ConfigureAwait(false);
        }


        /// <summary>The divergences the node's runner has reported, in order.</summary>
        public ChannelReader<RaftDivergence> Divergences(ReplicaId id) => divergences[id].Reader;


        /// <summary>The answers to append requests the followers have sent.</summary>
        public long AppendReplies
        {
            get
            {
                lock(repliesGate)
                {
                    return appendReplies;
                }
            }
        }


        /// <summary>Completes once the followers have sent the given number of append answers in all.</summary>
        public async Task WaitForAppendRepliesAsync(long count, CancellationToken token)
        {
            while(true)
            {
                Task next;
                lock(repliesGate)
                {
                    if(appendReplies >= count)
                    {
                        return;
                    }

                    next = replyArrived.Task;
                }

                await next.WaitAsync(token).ConfigureAwait(false);
            }
        }


        /// <summary>
        /// Stands up the full mesh: a listener per node, a directed socket per ordered pair, the reader loops
        /// that feed each node, and a started runner per node wired to send through the outbound writers.
        /// </summary>
        /// <param name="count">How many nodes to stand up.</param>
        /// <param name="cancellationToken">The cancellation token of the mesh.</param>
        /// <param name="initial">Builds each node, or <see langword="null"/> for fresh ones.</param>
        public static async Task<SocketMesh> BuildAsync(int count, CancellationToken cancellationToken, Func<ReplicaId, ImmutableArray<ReplicaId>, RaftNode<string>>? initial = null)
        {
            ImmutableArray<ReplicaId> members = [.. Enumerable.Range(1, count).Select(i => Replica((byte)i))];
            SocketMesh mesh = new(members, initial, cancellationToken);

            try
            {
                await mesh.ConnectAndStartAsync().ConfigureAwait(false);

                return mesh;
            }
            catch
            {
                await mesh.DisposeAsync().ConfigureAwait(false);

                throw;
            }
        }


        /// <summary>
        /// Restarts a node from its last persisted state behind a fresh node, runner, and applied queue, leaving
        /// the existing socket links in place so heartbeats flow straight back to the rejoined runner.
        /// </summary>
        public async Task RestartFromLastPersistedAsync(ReplicaId id, CancellationToken token)
        {
            RunEnds.Complete(runners[id], token);
            await runTasks[id].ConfigureAwait(false);

            RaftNodeState<string> state = lastPersisted[id];
            nodes[id] = RaftNode<string>.FromState(id, members, state);
            runners[id] = new RaftRunner<string>(nodes[id]);
            applied[id] = new ConcurrentQueue<(LogIndex, string)>();
            runTasks[id] = runners[id].RunAsync(MakeSend(id), MakePersist(id), MakeObserve(id), MakeApply(id), LoopEnds.Ignored, token);
        }


        public async ValueTask DisposeAsync()
        {
            foreach(RaftRunner<string> runner in runners.Values)
            {
                RunEnds.Complete(runner, cancellationToken);
            }

            foreach(Task runTask in runTasks.Values)
            {
                await SwallowAsync(runTask).ConfigureAwait(false);
            }

            //Shutting the send half lets every reader loop observe its peer ending and complete cleanly.
            foreach(TcpClient socket in sockets)
            {
                try
                {
                    socket.Client.Shutdown(SocketShutdown.Send);
                }
                catch(SocketException)
                {
                    //The peer may already be gone; tearing down regardless.
                }
                catch(ObjectDisposedException)
                {
                    //Already disposed by an earlier failure path.
                }
            }

            foreach(Task readerLoop in readerLoops)
            {
                await SwallowAsync(readerLoop).ConfigureAwait(false);
            }

            foreach(TcpClient socket in sockets)
            {
                socket.Dispose();
            }

            foreach(TcpListener listener in listeners)
            {
                listener.Dispose();
            }
        }


        private async Task ConnectAndStartAsync()
        {
            //One listener per node on an ephemeral loopback port.
            var ports = new Dictionary<ReplicaId, int>();
            foreach(ReplicaId id in members)
            {
                TcpListener listener = new(IPAddress.Loopback, 0);
                listener.Start();
                listeners.Add(listener);
                ports[id] = ((IPEndPoint)listener.LocalEndpoint).Port;
            }

            //For every ordered pair (from -> to) the connector dials the acceptor's listener. Each node accepts
            //exactly one inbound socket per peer; the accept and connect tasks run together to avoid a deadlock.
            var acceptByListener = new Dictionary<ReplicaId, List<Task<TcpClient>>>();
            for(int i = 0; i < members.Length; i++)
            {
                acceptByListener[members[i]] = [];
                for(int peer = 0; peer < members.Length - 1; peer++)
                {
                    acceptByListener[members[i]].Add(listeners[i].AcceptTcpClientAsync(cancellationToken).AsTask());
                }
            }

            var connectByPair = new Dictionary<(ReplicaId From, ReplicaId To), Task<TcpClient>>();
            foreach(ReplicaId from in members)
            {
                foreach(ReplicaId to in members)
                {
                    if(from == to)
                    {
                        continue;
                    }

                    TcpClient client = new();
                    sockets.Add(client);
                    connectByPair[(from, to)] = ConnectAsync(client, ports[to]);
                }
            }

            await Task.WhenAll(connectByPair.Values).ConfigureAwait(false);
            foreach(List<Task<TcpClient>> accepts in acceptByListener.Values)
            {
                await Task.WhenAll(accepts).ConfigureAwait(false);
            }

            //The connector side owns the outbound writer for its directed edge.
            foreach(((ReplicaId From, ReplicaId To) pair, Task<TcpClient> connectTask) in connectByPair)
            {
                TcpClient client = await connectTask.ConfigureAwait(false);
                NetworkStream stream = client.GetStream();
                outbound[pair] = new MessageChannelWriter<RaftEnvelope<string>>(
                    PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), SerializeEnvelope, BaseMemoryPool.Shared);
            }

            //Construct nodes, runners, sinks before reader loops so a freshly delivered envelope finds a runner.
            for(int i = 0; i < members.Length; i++)
            {
                ReplicaId id = members[i];
                nodes[id] = initial is null ? new RaftNode<string>(id, members) : initial(id, members);
                runners[id] = new RaftRunner<string>(nodes[id]);
                applied[id] = new ConcurrentQueue<(LogIndex, string)>();
                divergences[id] = Channel.CreateUnbounded<RaftDivergence>();
                persistCounts[id] = 0;
            }

            //Each accepted inbound socket gets a reader loop that feeds the owning node's runner.
            for(int i = 0; i < members.Length; i++)
            {
                ReplicaId owner = members[i];
                foreach(Task<TcpClient> acceptTask in acceptByListener[owner])
                {
                    TcpClient server = await acceptTask.ConfigureAwait(false);
                    sockets.Add(server);
                    readerLoops.Add(ReadInboundAsync(owner, server));
                }
            }

            //Start the runners last so their consumer loops are live before any heartbeat or propose is issued.
            foreach(ReplicaId id in members)
            {
                runTasks[id] = runners[id].RunAsync(MakeSend(id), MakePersist(id), MakeObserve(id), MakeApply(id), LoopEnds.Ignored, cancellationToken);
            }
        }


        /// <summary>
        /// Reads framed envelopes off one inbound socket and submits each to the owning node's current runner; a
        /// runner restart swaps runners[owner], so the lookup happens per message rather than being captured.
        /// </summary>
        private async Task ReadInboundAsync(ReplicaId owner, TcpClient server)
        {
            NetworkStream stream = server.GetStream();
            MessageChannelReader<RaftEnvelope<string>> reader = new(PipeReader.Create(stream), DeserializeEnvelope);
            await foreach(RaftEnvelope<string> envelope in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await runners[owner].SubmitAsync(envelope, cancellationToken).ConfigureAwait(false);
                }
                catch(ChannelClosedException)
                {
                    //The restart window: the owner's runner has completed and its replacement is not yet
                    //swapped in. Dropping the message models a stopped node; the leader re-sends.
                }
            }
        }


        private SendRaftEnvelopeDelegate<string> MakeSend(ReplicaId from)
        {
            return async (to, envelope, token) =>
            {
                await outbound[(from, to)].WriteAsync(envelope, token).ConfigureAwait(false);
                if(envelope.AppendReply is not null)
                {
                    RecordAppendReply();
                }
                else if(envelope.VoteReply is not null && passed.TryRemove(from, out TaskCompletionSource? answered))
                {
                    answered.SetResult();
                }
            };
        }


        /// <summary>Counts one follower's answer to an append and wakes whoever waits for the count.</summary>
        private void RecordAppendReply()
        {
            TaskCompletionSource answered;
            lock(repliesGate)
            {
                appendReplies++;
                answered = replyArrived;
                replyArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            answered.SetResult();
        }


        private PersistRaftStateDelegate<string> MakePersist(ReplicaId id)
        {
            return (state, _) =>
            {
                lastPersisted[id] = state;
                persistCounts[id]++;

                return ValueTask.CompletedTask;
            };
        }


        private ObserveRaftDivergenceDelegate MakeObserve(ReplicaId id)
        {
            ChannelWriter<RaftDivergence> sink = divergences[id].Writer;

            return (divergence, token) => sink.WriteAsync(divergence, token);
        }


        private ApplyCommittedDelegate<string> MakeApply(ReplicaId id)
        {
            ConcurrentQueue<(LogIndex Index, string Command)> sink = applied[id];

            return (index, command, _) =>
            {
                sink.Enqueue((index, command));

                return ValueTask.CompletedTask;
            };
        }


        private async Task<TcpClient> ConnectAsync(TcpClient client, int port)
        {
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);

            return client;
        }


        private static async Task SwallowAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch(OperationCanceledException)
            {
                //Expected on token cancellation or a completed channel during teardown.
            }
            catch(InvalidOperationException)
            {
                //A reader loop whose peer vanished mid-frame ends this way during teardown.
            }
            catch(IOException)
            {
                //A socket torn down under an in-flight read or write surfaces as an IO error during teardown.
            }
        }


        private static ReplicaId Replica(byte id)
        {
            Span<byte> buffer = stackalloc byte[ReplicaId.Size];
            buffer[0] = id;

            return ReplicaId.FromSpan(buffer);
        }
    }
}
