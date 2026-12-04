using System.Security.Cryptography;
using System.Text;

namespace Backroom.Modules.Messaging.Application.Forwarding;

/// <summary>Deterministic ids and the lock order of forwarding (docs/contracts/phase-2.md, "Server details (step 16)").</summary>
internal static class ForwardIds
{
    private static readonly byte[] s_domain = Encoding.ASCII.GetBytes("backroom.forward.v1");

    /// <summary>
    /// The client message id of the copy in one target: derived from the client's request id, the original and the target conversation, so a retried
    /// call finds the copies it stored (the unique index on the conversation, the author and this id) instead of storing new ones, and a request id used
    /// for another original or another target gives another id.
    /// </summary>
    public static Guid ClientMessageId(Guid clientRequestId, Guid originalId, Guid conversationId)
    {
        var input = new byte[s_domain.Length + 48];
        s_domain.CopyTo(input, 0);
        clientRequestId.TryWriteBytes(input.AsSpan(s_domain.Length, 16), bigEndian: true, out _);
        originalId.TryWriteBytes(input.AsSpan(s_domain.Length + 16, 16), bigEndian: true, out _);
        conversationId.TryWriteBytes(input.AsSpan(s_domain.Length + 32, 16), bigEndian: true, out _);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input, hash);
        return new Guid(hash[..16], bigEndian: true);
    }

    /// <summary>
    /// PostgreSQL's order of <c>uuid</c> values (unsigned, byte by byte, most significant first), which is <b>not</b> the order of <see cref="Guid.CompareTo(Guid)"/>.
    /// The row locks of conversations are taken in this order by the forward path and by the worker's refresh (which reads <c>ORDER BY conversation_id</c>), so the two
    /// can never wait for each other in opposite orders.
    /// </summary>
    public static readonly IComparer<Guid> LockOrder = Comparer<Guid>.Create(static (left, right) =>
    {
        Span<byte> a = stackalloc byte[16];
        Span<byte> b = stackalloc byte[16];
        left.TryWriteBytes(a, bigEndian: true, out _);
        right.TryWriteBytes(b, bigEndian: true, out _);
        return a.SequenceCompareTo(b);
    });
}
