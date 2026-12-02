using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace LifeShieldApp.Services.Dns;

/// <summary>
/// Bounded TTL-aware DNS response cache (AdShield Phase C) reducing DoH round trips and battery cost.
/// Never caches SERVFAIL responses; rewrites Transaction ID on every hit.
/// </summary>
public sealed class DnsResponseCache
{
    private const int MaxEntries = 2048;
    private static readonly TimeSpan MinTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan NxDomainMaxTtl = TimeSpan.FromMinutes(5);

    private sealed record CacheKey(string Domain, ushort QType, ushort QClass);

    private sealed class CacheEntry
    {
        public required byte[] Payload { get; init; }
        public required DateTimeOffset StoredAtUtc { get; init; }
        public required DateTimeOffset ExpiresAtUtc { get; init; }
        public long LastAccessTicks;
    }

    private readonly ConcurrentDictionary<CacheKey, CacheEntry> _entries = new();

    public bool TryGet(
        in DnsParsedQuery query,
        Span<byte> responseBuffer,
        out int responseLength)
    {
        responseLength = 0;
        var key = new CacheKey(query.NormalizedDomain, query.QueryType, query.QueryClass);
        if (!_entries.TryGetValue(key, out var entry))
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (now >= entry.ExpiresAtUtc)
        {
            _entries.TryRemove(key, out _);
            return false;
        }

        if (entry.Payload.Length < DnsPacketParser.DnsHeaderLength || entry.Payload.Length > responseBuffer.Length)
        {
            return false;
        }

        entry.Payload.AsSpan().CopyTo(responseBuffer);
        // Rewrite transaction ID cleanly for the requesting client.
        BinaryPrimitives.WriteUInt16BigEndian(responseBuffer[..2], query.TransactionId);
        Volatile.Write(ref entry.LastAccessTicks, now.UtcTicks);

        responseLength = entry.Payload.Length;
        return true;
    }

    public void Put(in DnsParsedQuery query, ReadOnlySpan<byte> responseBytes)
    {
        if (responseBytes.Length < DnsPacketParser.DnsHeaderLength)
        {
            return;
        }

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(responseBytes.Slice(2, 2));
        int rcode = flags & 0x0F;
        // Never cache SERVFAIL (2) or FORMERR (1) or NOTIMP (4) or REFUSED (5).
        if (rcode is not (0 or 3))
        {
            return;
        }

        TimeSpan ttl = rcode == 3 ? NxDomainMaxTtl : TimeSpan.FromMinutes(5);
        if (ttl < MinTtl)
        {
            ttl = MinTtl;
        }
        else if (ttl > MaxTtl)
        {
            ttl = MaxTtl;
        }

        if (_entries.Count >= MaxEntries)
        {
            EvictSampledLru();
        }

        var now = DateTimeOffset.UtcNow;
        var key = new CacheKey(query.NormalizedDomain, query.QueryType, query.QueryClass);
        var entry = new CacheEntry
        {
            Payload = responseBytes.ToArray(),
            StoredAtUtc = now,
            ExpiresAtUtc = now.Add(ttl),
            LastAccessTicks = now.UtcTicks
        };

        _entries[key] = entry;
    }

    public void Clear() => _entries.Clear();

    private void EvictSampledLru()
    {
        var now = DateTimeOffset.UtcNow;
        CacheKey? oldestKey = null;
        long oldestTicks = long.MaxValue;
        int sampled = 0;

        foreach (var kvp in _entries)
        {
            if (now >= kvp.Value.ExpiresAtUtc)
            {
                _entries.TryRemove(kvp.Key, out _);
                return;
            }

            long ticks = Volatile.Read(ref kvp.Value.LastAccessTicks);
            if (ticks < oldestTicks)
            {
                oldestTicks = ticks;
                oldestKey = kvp.Key;
            }

            if (++sampled >= 32)
            {
                break;
            }
        }

        if (oldestKey is not null)
        {
            _entries.TryRemove(oldestKey, out _);
        }
    }
}
