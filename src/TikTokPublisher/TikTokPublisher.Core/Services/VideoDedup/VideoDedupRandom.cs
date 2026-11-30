using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TikTokPublisher.Core.Services.VideoDedup;

internal static class VideoDedupRandom
{
    internal static ulong Next(ref ulong state)
    {
        unchecked
        {
            state += 0x9e3779b97f4a7c15UL;
            var value = (state ^ (state >> 30)) * 0xbf58476d1ce4e5b9UL;
            value = (value ^ (value >> 27)) * 0x94d049bb133111ebUL;
            return value ^ (value >> 31);
        }
    }

    internal static ulong NewSeed()
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        RandomNumberGenerator.Fill(bytes);
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    internal static byte[] ArrangementKey(
        IReadOnlyList<long> durations, long minimum, long maximum, IReadOnlyList<string>? contentHashes)
    {
        var text = new StringBuilder(FormattableString.Invariant($"episode-arrange-content-v1\n{minimum}:{maximum}\n"));
        for (var index = 0; index < durations.Count; index++)
        {
            text.Append(contentHashes?[index]).Append(':')
                .Append(durations[index].ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        return SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
    }

    internal static ulong ArrangementSeed(ReadOnlySpan<byte> key) => BinaryPrimitives.ReadUInt64LittleEndian(key);
}
