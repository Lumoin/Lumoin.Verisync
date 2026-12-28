using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Lumoin.Verisync.Core;

/// <summary>
/// Identifies one register instance among every register that ever proposes under one replica identity on one
/// chain.
/// </summary>
/// <param name="Value">The epoch's number. Every value is legal, and zero is <see cref="First"/>.</param>
/// <remarks>
/// <para>
/// A register counts its lanes in memory, so the count does not survive the process. The epoch is what keeps
/// the proposals of a register rebuilt after a restart apart from the proposals of the register it replaced: it
/// is part of <see cref="ProposerLane"/>, and with it of <see cref="ProposalKey"/>, so the two can never
/// attach one key to two values.
/// </para>
/// <para>
/// The host supplies the epoch and never reuses one. The library stores nothing and detects no reuse, and a
/// reused epoch lets two registers decide two records at one version. A host meets the rule in either of two
/// ways. It may keep a counter in its own store, provided the advanced count is durable before the register that
/// carries it proposes, or it may mint a fresh epoch for every register with <see cref="Generate()"/>. A store
/// that lost its contents cannot know its counter, so a host whose store was lost mints.
/// </para>
/// <para>
/// <see cref="First"/> is for a register the host knows to be the first that replica ever started on the chain.
/// It is the epoch the bootstrap leader is derived under, so it is the only one that holds the reserved priority
/// at a chain's first version. A host that cannot know mints instead, which costs that version its fast path and
/// nothing else.
/// </para>
/// <para>
/// The order carries no meaning beyond making <see cref="ProposerLane"/> totally ordered. A later register need
/// not carry a greater epoch, and no rule compares two epochs for recency.
/// </para>
/// <para>
/// The <see langword="default"/> value is <see cref="First"/>. No accessor can defend a default value, so the
/// zero value of this type must stay a legal one.
/// </para>
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
public readonly record struct ProposerEpoch(ulong Value): IComparable<ProposerEpoch>
{
    /// <summary>The epoch of the first register a replica ever starts on a chain, which is the zero value.</summary>
    public static ProposerEpoch First { get; } = new(0UL);


    /// <summary>Mints a random epoch that is never <see cref="First"/>, using the supplied entropy source.</summary>
    /// <param name="fillEntropy">
    /// The entropy source. Must fill the entire span with cryptographically random bytes. It is asked again when
    /// the bytes it filled name <see cref="First"/>.
    /// </param>
    /// <returns>A new epoch other than <see cref="First"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="fillEntropy"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// A minted epoch is unique up to the collision odds of sixty-four random bits among the registers one
    /// replica ever starts on one chain.
    /// </remarks>
    public static ProposerEpoch Generate(FillEntropyDelegate fillEntropy)
    {
        ArgumentNullException.ThrowIfNull(fillEntropy);

        Span<byte> entropy = stackalloc byte[sizeof(ulong)];
        ProposerEpoch minted;
        do
        {
            fillEntropy(entropy);
            minted = new ProposerEpoch(BinaryPrimitives.ReadUInt64LittleEndian(entropy));
        }
        while(minted == First);

        return minted;
    }


    /// <summary>
    /// Mints a random epoch that is never <see cref="First"/>, using the platform CSPRNG
    /// (<see cref="RandomNumberGenerator.Fill(Span{byte})"/>).
    /// </summary>
    /// <returns>A new epoch other than <see cref="First"/>.</returns>
    public static ProposerEpoch Generate()
    {
        return Generate(RandomNumberGenerator.Fill);
    }


    /// <summary>Compares this epoch with <paramref name="other"/> by number.</summary>
    /// <param name="other">The epoch to compare with.</param>
    /// <returns>A negative value, zero, or a positive value per the standard comparison contract.</returns>
    public int CompareTo(ProposerEpoch other) => Value.CompareTo(other.Value);


    /// <summary>Determines whether <paramref name="left"/> orders before <paramref name="right"/>.</summary>
    public static bool operator <(ProposerEpoch left, ProposerEpoch right) => left.CompareTo(right) < 0;

    /// <summary>Determines whether <paramref name="left"/> orders before or equal to <paramref name="right"/>.</summary>
    public static bool operator <=(ProposerEpoch left, ProposerEpoch right) => left.CompareTo(right) <= 0;

    /// <summary>Determines whether <paramref name="left"/> orders after <paramref name="right"/>.</summary>
    public static bool operator >(ProposerEpoch left, ProposerEpoch right) => left.CompareTo(right) > 0;

    /// <summary>Determines whether <paramref name="left"/> orders after or equal to <paramref name="right"/>.</summary>
    public static bool operator >=(ProposerEpoch left, ProposerEpoch right) => left.CompareTo(right) >= 0;


    private string DebuggerDisplay => $"ProposerEpoch: {Value}";
}
