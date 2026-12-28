using Lumoin.Verisync.Core;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Lumoin.Verisync.Tests;

[TestClass]
internal sealed class SegmentSealTests
{
    public TestContext TestContext { get; set; } = null!;

    private static ImmutableArray<string> Proof { get; } = ["controller"];


    [TestMethod]
    public void CanonicalLayoutOfAFirstSealIsPinned()
    {
        //The byte layout is the versioned cross-stack contract; this test pins it exactly.
        SegmentSeal<string> seal = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0xAA, 0xBB }, [], Sha256);

        byte[] expected =
        [
            0x01,                                           //Version.
            0, 0, 0, 0, 0, 0, 0, 0,                         //FirstIndex 0, big-endian.
            0, 0, 0, 0, 0, 0, 0, 2,                         //LastIndex 2, big-endian.
            0, 0, 0, 0,                                     //Previous digest length 0: first seal.
            0, 0, 0, 2,                                     //Commitment length 2.
            0xAA, 0xBB                                      //Commitment.
        ];
        Assert.AreSequenceEqual(expected, seal.CanonicalBytes.ToArray());
        Assert.AreSequenceEqual(SHA256.HashData(seal.CanonicalBytes.Span), seal.Digest.ToArray());
    }


    [TestMethod]
    public void CanonicalLayoutWithAPreviousDigestIsPinned()
    {
        SegmentSeal<string> first = SegmentSeal<string>.Create(0, 0, null, new byte[] { 0x11 }, [], Sha256);

        SegmentSeal<string> second = SegmentSeal<string>.Create(1, 3, first.Digest, new byte[] { 0x22 }, [], Sha256);

        byte[] canonical = second.CanonicalBytes.ToArray();
        Assert.AreEqual(0x01, canonical[0]);
        Assert.AreEqual(1UL, ReadUInt64(canonical, 1));
        Assert.AreEqual(3UL, ReadUInt64(canonical, 9));
        Assert.AreEqual(32, ReadInt32(canonical, 17));
        Assert.AreSequenceEqual(first.Digest.ToArray(), (ReadOnlySpan<byte>)canonical.AsSpan(21..53));
        Assert.AreEqual(1, ReadInt32(canonical, 53));
        Assert.AreEqual(0x22, canonical[57]);
        Assert.HasCount(58, canonical);
    }


    [TestMethod]
    public void CreateRejectsInvalidArguments()
    {
        SegmentSeal<string> first = SegmentSeal<string>.Create(0, 0, null, new byte[] { 0x11 }, [], Sha256);

        Assert.ThrowsExactly<ArgumentNullException>(() => SegmentSeal<string>.Create(0, 0, null, new byte[] { 1 }, [], null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SegmentSeal<string>.Create(3, 2, first.Digest, new byte[] { 1 }, [], Sha256));
        Assert.ThrowsExactly<ArgumentException>(() => SegmentSeal<string>.Create(0, 0, null, ReadOnlyMemory<byte>.Empty, [], Sha256));
        Assert.ThrowsExactly<ArgumentException>(() => SegmentSeal<string>.Create(1, 2, ReadOnlyMemory<byte>.Empty, new byte[] { 1 }, [], Sha256));
        Assert.ThrowsExactly<ArgumentException>(() => SegmentSeal<string>.Create(1, 2, null, new byte[] { 1 }, [], Sha256));
    }


    [TestMethod]
    public void WithProofsPreservesCanonicalBytesAndDigest()
    {
        //Proofs attest the digest and live outside the digested bytes, so attaching them after
        //attestation must not disturb what was attested.
        SegmentSeal<string> unattested = SegmentSeal<string>.Create(0, 4, null, new byte[] { 0x33 }, [], Sha256);

        SegmentSeal<string> attested = unattested.WithProofs(Proof);

        Assert.AreSequenceEqual(unattested.CanonicalBytes.ToArray(), attested.CanonicalBytes.ToArray());
        Assert.AreSequenceEqual(unattested.Digest.ToArray(), attested.Digest.ToArray());
        Assert.HasCount(1, attested.Proofs);
        Assert.AreEqual(unattested, attested);
    }


    [TestMethod]
    public void VerifyLinkAcceptsAnHonestChain()
    {
        SegmentSeal<string> first = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, Proof, Sha256);
        SegmentSeal<string> second = SegmentSeal<string>.Create(3, 7, first.Digest, new byte[] { 0x02 }, Proof, Sha256);
        SegmentSeal<string> third = SegmentSeal<string>.Create(8, 8, second.Digest, new byte[] { 0x03 }, Proof, Sha256);

        Assert.IsNull(first.VerifyLink(null));
        Assert.IsNull(second.VerifyLink(first));
        Assert.IsNull(third.VerifyLink(second));
    }


    [TestMethod]
    public void VerifyLinkRejectsAForgedPreviousDigest()
    {
        SegmentSeal<string> first = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, Proof, Sha256);
        byte[] forged = first.Digest.ToArray();
        forged[0] ^= 0x01;

        SegmentSeal<string> second = SegmentSeal<string>.Create(3, 7, forged, new byte[] { 0x02 }, Proof, Sha256);

        Assert.AreEqual("the previous seal digest does not match the preceding seal", second.VerifyLink(first));
    }


    [TestMethod]
    public void VerifyLinkRejectsAReplacedPredecessor()
    {
        //An attacker who rewrites a sealed segment produces a different seal digest; the successor's
        //link to the original seal exposes the substitution.
        SegmentSeal<string> first = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, Proof, Sha256);
        SegmentSeal<string> second = SegmentSeal<string>.Create(3, 7, first.Digest, new byte[] { 0x02 }, Proof, Sha256);
        SegmentSeal<string> rewritten = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0xEE }, Proof, Sha256);

        Assert.AreEqual("the previous seal digest does not match the preceding seal", second.VerifyLink(rewritten));
    }


    [TestMethod]
    public void VerifyLinkRejectsAnIndexGap()
    {
        //A gap means entries vanished between segments: covered by neither seal, undetectable later.
        SegmentSeal<string> first = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, Proof, Sha256);

        SegmentSeal<string> gapped = SegmentSeal<string>.Create(5, 7, first.Digest, new byte[] { 0x02 }, Proof, Sha256);

        Assert.AreEqual("the seal covers entries from 5 but the preceding seal ends at 2", gapped.VerifyLink(first));
    }


    /// <summary>
    /// A seal that ends at the last entry index has no successor, so a seal starting at index zero does not
    /// link onto it. The predecessor ending one index lower is followed by the last index.
    /// </summary>
    [TestMethod]
    public void VerifyLinkRejectsASuccessorOfTheLastEntryIndex()
    {
        SegmentSeal<string> last = SegmentSeal<string>.Create(0, ulong.MaxValue, null, new byte[] { 0x01 }, Proof, Sha256);
        SegmentSeal<string> wrapped = SegmentSeal<string>.Create(0, 0, last.Digest, new byte[] { 0x02 }, Proof, Sha256);

        Assert.AreEqual("the preceding seal ends at the last entry index, so no seal can follow it", wrapped.VerifyLink(last));

        SegmentSeal<string> below = SegmentSeal<string>.Create(0, ulong.MaxValue - 1, null, new byte[] { 0x01 }, Proof, Sha256);
        SegmentSeal<string> final = SegmentSeal<string>.Create(ulong.MaxValue, ulong.MaxValue, below.Digest, new byte[] { 0x02 }, Proof, Sha256);

        Assert.IsNull(final.VerifyLink(below));
    }


    [TestMethod]
    public void VerifyLinkRejectsMismatchedChainPositions()
    {
        SegmentSeal<string> first = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, Proof, Sha256);
        SegmentSeal<string> second = SegmentSeal<string>.Create(3, 7, first.Digest, new byte[] { 0x02 }, Proof, Sha256);

        Assert.AreEqual("the seal claims a previous seal but none was supplied", second.VerifyLink(null));
        Assert.AreEqual("the seal claims to be first but a previous seal was supplied", first.VerifyLink(second));
    }


    [TestMethod]
    public void EqualityFollowsTheDigest()
    {
        SegmentSeal<string> a = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, Proof, Sha256);
        SegmentSeal<string> same = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, [], Sha256);
        SegmentSeal<string> different = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x02 }, Proof, Sha256);

        Assert.AreEqual(a, same);
        Assert.AreNotEqual(a, different);
    }


    [TestMethod]
    public async Task SealsTheAuthenticatedLogThroughTheFoldAccumulator()
    {
        //The end-to-end pattern: the register's accumulator IS a MerkleLogTree folding entry digests,
        //so sealing a segment is reading the accumulator root — no new machinery in the register.
        AuthenticatedRegister<string, string, string, string, MerkleLogTree> register =
            AuthenticatedRegister<string, string, string, string, MerkleLogTree>.Create(
                NewWriterContext(), Canonicalize, Sha256, MerkleLogTree.Empty);

        var entries = new List<LogEntry<string, string>>();
        foreach(string operation in (string[])["create", "edit", "close"])
        {
            (register, CommitResult<string, string> result) = await register.CommitAsync(operation, Proof, TestContext.CancellationToken).ConfigureAwait(false);
            Assert.IsTrue(result.IsCommitted, result.Error);
            entries.Add(result.Entry!);
        }

        //Seal the segment: the commitment is the accumulator's root, attested over the seal digest.
        MerkleLogTree segmentTree = register.Accumulator;
        Assert.AreEqual(3, segmentTree.Count);
        AttestSealDelegate<string> attest = (digest, _) =>
            ValueTask.FromResult<ImmutableArray<string>>([Sign(digest)]);
        SegmentSeal<string> seal = SegmentSeal<string>.Create(0, 2, null, segmentTree.ComputeRoot(Sha256), [], Sha256);
        seal = seal.WithProofs(await attest(seal.Digest, TestContext.CancellationToken).ConfigureAwait(false));

        Assert.IsNull(seal.VerifyLink(null));

        //The attestation verifies against the seal digest through the verification seam.
        VerifySealAttestationDelegate<string, string> verifyAttestation = (candidate, _, _) =>
            ValueTask.FromResult<string?>(candidate.Proofs.Contains(Sign(candidate.Digest)) ? null : "unattested");
        Assert.IsNull(await verifyAttestation(seal, "trust-anchors", TestContext.CancellationToken).ConfigureAwait(false));

        //Entry membership in the sealed segment is provable without the log: an inclusion proof for the
        //entry digest verifies against the seal's commitment.
        MerkleInclusionProof inclusion = segmentTree.ProveInclusion(1, Sha256);
        Assert.IsTrue(inclusion.Verify(entries[1].Digest, seal.Commitment, Sha256));
        Assert.IsFalse(inclusion.Verify(entries[2].Digest, seal.Commitment, Sha256));

        //A second segment continues the chain: a fresh tree for its entries, linked by seal digest.
        (register, CommitResult<string, string> fourth) = await register.CommitAsync("reopen", Proof, TestContext.CancellationToken).ConfigureAwait(false);
        MerkleLogTree secondTree = MerkleLogTree.Empty.Append(fourth.Entry!.Digest);
        SegmentSeal<string> secondSeal = SegmentSeal<string>.Create(3, 3, seal.Digest, secondTree.ComputeRoot(Sha256), [], Sha256);

        Assert.IsNull(secondSeal.VerifyLink(seal));
    }


    private static ReadOnlyMemory<byte> Sha256(ReadOnlyMemory<byte> canonicalBytes) => SHA256.HashData(canonicalBytes.Span);


    private static string Sign(ReadOnlyMemory<byte> digest) => "sig:" + Convert.ToHexStringLower(digest.Span);


    private static ReadOnlyMemory<byte> Canonicalize(ulong index, ReadOnlyMemory<byte>? previousDigest, string? operation, ImmutableArray<string> proofs)
    {
        string previous = previousDigest is null ? "genesis" : Convert.ToHexStringLower(previousDigest.Value.Span);

        return Encoding.UTF8.GetBytes($"{index}|{previous}|{operation ?? "<heartbeat>"}|{string.Join(",", proofs)}");
    }


    private static LogCommitContext<string, string, string, string, MerkleLogTree> NewWriterContext()
    {
        return new LogCommitContext<string, string, string, string, MerkleLogTree>
        {
            Classify = entry => entry.Index == 0 ? LogEntryClassification.Genesis : LogEntryClassification.Update,
            VerifyChainIntegrity = (entry, previousEntryDigest, _) =>
                ValueTask.FromResult<string?>(NullableEqual(entry.PreviousDigest, previousEntryDigest) ? null : "chain broken"),
            ValidateProof = (entry, _, _, _) =>
                ValueTask.FromResult<string?>(entry.Proofs.IsDefaultOrEmpty ? "no proof" : null),
            Apply = (classification, state, entry, _) => ValueTask.FromResult(ApplyEntry(classification, state, entry)),
            FoldStep = (entry, tree, _) => ValueTask.FromResult(tree.Append(entry.Digest)),
            ValidationContext = "trust-anchors",
            TimeProvider = TimeProvider.System
        };
    }


    private static (LogState<string> State, string? Error) ApplyEntry(LogEntryClassification classification, LogState<string> state, LogEntry<string, string> entry)
    {
        if(classification == LogEntryClassification.Genesis)
        {
            return (new ActiveLogState<string>(entry.Operation!), null);
        }

        if(state is ActiveLogState<string> active)
        {
            return (new ActiveLogState<string>(active.Value + ";" + entry.Operation), null);
        }

        return (state, "register is not active");
    }


    private static bool NullableEqual(ReadOnlyMemory<byte>? left, ReadOnlyMemory<byte>? right)
    {
        if(left is null && right is null)
        {
            return true;
        }

        if(left is null || right is null)
        {
            return false;
        }

        return left.Value.Span.SequenceEqual(right.Value.Span);
    }


    private static ulong ReadUInt64(byte[] buffer, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(offset));


    private static int ReadInt32(byte[] buffer, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(offset));


    /// <summary>
    /// Pins that <see cref="SegmentSeal{TProof}.Create"/> carries a non-default, non-empty
    /// <c>proofs</c> argument through to <see cref="SegmentSeal{TProof}.Proofs"/> unchanged — a seal may
    /// be attested at creation time, not only via <see cref="SegmentSeal{TProof}.WithProofs"/>.
    /// </summary>
    [TestMethod]
    public void CreateCarriesSuppliedProofsThrough()
    {
        SegmentSeal<string> seal = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, Proof, Sha256);

        Assert.HasCount(1, seal.Proofs);
        Assert.Contains("controller", seal.Proofs);
    }


    /// <summary>
    /// Pins that <see cref="SegmentSeal{TProof}.Create"/> normalizes a default (uninitialized)
    /// <c>proofs</c> argument to <see cref="ImmutableArray{T}.Empty"/> rather than carrying the unusable
    /// default array through to <see cref="SegmentSeal{TProof}.Proofs"/>.
    /// </summary>
    [TestMethod]
    public void CreateNormalizesADefaultProofsArrayToEmpty()
    {
        SegmentSeal<string> seal = SegmentSeal<string>.Create(0, 0, null, new byte[] { 0x01 }, default, Sha256);

        Assert.IsFalse(seal.Proofs.IsDefault);
        Assert.IsEmpty(seal.Proofs);
    }


    /// <summary>
    /// Pins that <see cref="SegmentSeal{TProof}.WithProofs"/> normalizes a default (uninitialized)
    /// <c>proofs</c> argument to <see cref="ImmutableArray{T}.Empty"/>, matching <see cref="SegmentSeal{TProof}.Create"/>'s
    /// normalization of the same input.
    /// </summary>
    [TestMethod]
    public void WithProofsNormalizesADefaultProofsArrayToEmpty()
    {
        SegmentSeal<string> unattested = SegmentSeal<string>.Create(0, 0, null, new byte[] { 0x01 }, [], Sha256);

        SegmentSeal<string> reattested = unattested.WithProofs(default);

        Assert.IsFalse(reattested.Proofs.IsDefault);
        Assert.IsEmpty(reattested.Proofs);
    }


    /// <summary>
    /// Pins that equality requires both the digest and the canonical bytes to match. Proofs are
    /// deliberately outside the digested bytes, but the digest is the attested identity of the seal, so
    /// two seals with identical encoded fields but a different attested digest must not compare equal.
    /// </summary>
    [TestMethod]
    public void EqualityRequiresBothDigestAndCanonicalBytesToMatch()
    {
        SegmentSeal<string> a = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, [], Sha256);
        SegmentSeal<string> tamperedDigest = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, [], TamperedSha256);

        Assert.AreSequenceEqual(a.CanonicalBytes.ToArray(), tamperedDigest.CanonicalBytes.ToArray());
        Assert.AreNotEqual(a, tamperedDigest);
    }


    /// <summary>Digests the canonical bytes with SHA-256 and flips the low bit of the first byte, yielding a well-formed digest that does not match the bytes.</summary>
    private static ReadOnlyMemory<byte> TamperedSha256(ReadOnlyMemory<byte> canonicalBytes)
    {
        byte[] digest = SHA256.HashData(canonicalBytes.Span);
        digest[0] ^= 0x01;

        return digest;
    }


    /// <summary>
    /// Pins that <see cref="SegmentSeal{TProof}.GetHashCode"/> is derived from <see cref="SegmentSeal{TProof}.Digest"/>,
    /// so seals with different digests hash differently instead of colliding into one bucket.
    /// </summary>
    [TestMethod]
    public void GetHashCodeVariesWithTheDigest()
    {
        SegmentSeal<string> a = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x01 }, [], Sha256);
        SegmentSeal<string> b = SegmentSeal<string>.Create(0, 2, null, new byte[] { 0x02 }, [], Sha256);

        Assert.AreNotEqual(a.GetHashCode(), b.GetHashCode());
    }


    /// <summary>
    /// Pins the <see cref="IEquatable{T}"/> contract: <see cref="SegmentSeal{TProof}.Equals(SegmentSeal{TProof}?)"/>
    /// must return <see langword="false"/> for a <see langword="null"/> other, never <see langword="true"/>.
    /// </summary>
    [TestMethod]
    public void EqualsReturnsFalseForNull()
    {
        SegmentSeal<string> seal = SegmentSeal<string>.Create(0, 0, null, new byte[] { 0x01 }, [], Sha256);

        Assert.IsFalse(seal.Equals(NullSeal()));
    }


    /// <summary>Pins that a seal equals the same instance through the reference-identity path, ahead of any byte comparison.</summary>
    [TestMethod]
    public void EqualsIsTrueForTheSameInstance()
    {
        SegmentSeal<string> seal = SegmentSeal<string>.Create(0, 0, null, new byte[] { 0x01 }, [], Sha256);

        Assert.IsTrue(seal.Equals(seal));
    }


    /// <summary>Returns a null reference typed so the call binds to the <see cref="IEquatable{T}"/> overload.</summary>
    private static SegmentSeal<string>? NullSeal() => null;
}
