using System.Collections.Concurrent;
using System.Security.Cryptography;
using Tensei.Server.Infra;

namespace Tensei.Server.Services;

/// <summary>
/// Freshly issued login codes, kept in memory for 15 minutes so the teacher can print the slips once
/// (`/admin/students/codes?batch=…`). Codes are never written to the database or to logs.
/// </summary>
public sealed class CodeSlips(IClock clock)
{
    public sealed record Slip(string Id, string Nickname, string Code);
    readonly ConcurrentDictionary<string, (DateTimeOffset At, List<Slip> Slips)> _batches = new();

    public string Put(List<Slip> slips)
    {
        foreach (var k in _batches.Where(kv => clock.Now - kv.Value.At > TimeSpan.FromMinutes(15)).Select(kv => kv.Key).ToList()) _batches.TryRemove(k, out _);
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _batches[key] = (clock.Now, slips);
        return key;
    }

    public List<Slip>? Get(string? key) =>
        key != null && _batches.TryGetValue(key, out var b) && clock.Now - b.At <= TimeSpan.FromMinutes(15) ? b.Slips : null;
}
