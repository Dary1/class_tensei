namespace Tensei.StageGen;

/// <summary>PCG-XSH-RR 32 (O'Neill). The generator's own PRNG — System.Random's sequence is not guaranteed across .NET
/// versions (70-stage-pipeline §1). Only the generator uses randomness; the battle has none (spec 3.6).</summary>
public sealed class Pcg32
{
    ulong state;
    readonly ulong inc;

    public Pcg32(ulong seed, ulong sequence = 0)
    {
        inc = (sequence << 1) | 1UL;
        state = 0;
        Next();
        state += seed;
        Next();
    }

    public uint Next()
    {
        ulong old = state;
        state = unchecked(old * 6364136223846793005UL + inc);
        uint xorshifted = (uint)(((old >> 18) ^ old) >> 27);
        int rot = (int)(old >> 59);
        return (xorshifted >> rot) | (xorshifted << ((-rot) & 31));
    }

    /// <summary>Uniform integer in [lo, hi) without modulo bias (Lemire-style rejection).</summary>
    public int Range(int lo, int hi)
    {
        if (hi <= lo) return lo;
        uint n = (uint)(hi - lo);
        uint threshold = (uint)(-(int)n) % n;
        while (true)
        {
            uint r = Next();
            if (r >= threshold) return lo + (int)(r % n);
        }
    }

    public bool Chance(int percent) => Range(0, 100) < percent;

    public T Pick<T>(IReadOnlyList<T> list) => list[Range(0, list.Count)];

    /// <summary>Stage seed = fork(master, stage id, candidate) — independent, reproducible streams.</summary>
    public static Pcg32 Fork(ulong master, string stageId, int candidate)
    {
        ulong h = 14695981039346656037UL;
        foreach (char c in stageId) { h ^= c; h = unchecked(h * 1099511628211UL); }
        return new Pcg32(master ^ h, (ulong)(candidate + 1));
    }

    public static long SeedOf(ulong master, string stageId, int candidate)
    {
        var r = Fork(master, stageId, candidate);
        return ((long)r.Next() << 31) ^ r.Next();
    }
}
