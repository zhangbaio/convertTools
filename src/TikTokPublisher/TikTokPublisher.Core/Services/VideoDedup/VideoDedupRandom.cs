using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TikTokPublisher.Core.Services.VideoDedup;

internal readonly record struct VideoDedupArrangementSource(string RelativePath, string Fingerprint);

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

    internal static ulong ArrangementSeed(
        IReadOnlyList<long> durations, long minimum, long maximum,
        IReadOnlyList<VideoDedupArrangementSource>? sources, string? userId)
    {
        var text = new StringBuilder(FormattableString.Invariant($"episode-arrange-v1\n{minimum}:{maximum}\n"));
        for (var index = 0; index < durations.Count; index++)
        {
            if (index > 0)
                text.Append('\n');
            var source = sources?[index];
            text.Append(source?.RelativePath).Append(':').Append(source?.Fingerprint).Append(':')
                .Append(durations[index].ToString(CultureInfo.InvariantCulture));
        }
        if (!string.IsNullOrWhiteSpace(userId))
            text.Append("\nuser:").Append(userId);
        return BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
