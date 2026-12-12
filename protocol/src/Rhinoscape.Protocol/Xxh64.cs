namespace Rhinoscape.Protocol;

/// <summary>
/// Self-contained streaming XXH64 (seed 0 by default), bit-identical to
/// System.IO.Hashing.XxHash64 (verified in tests). Kept in-library so the Rhino plugin has no
/// extra runtime dependencies on .NET Framework 4.8. Little-endian hosts only.
/// </summary>
public sealed unsafe class Xxh64
{
    private const ulong P1 = 11400714785074694791UL;
    private const ulong P2 = 14029467366897019727UL;
    private const ulong P3 = 1609587929392839161UL;
    private const ulong P4 = 9650029242287828579UL;
    private const ulong P5 = 2870177450012600261UL;

    private readonly ulong _seed;
    private ulong _v1, _v2, _v3, _v4;
    private readonly byte[] _buf = new byte[32];
    private int _bufLen;
    private ulong _total;

    public Xxh64(ulong seed = 0)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Xxh64 requires a little-endian host.");
        _seed = seed;
        Reset();
    }

    public void Reset()
    {
        _v1 = unchecked(_seed + P1 + P2);
        _v2 = unchecked(_seed + P2);
        _v3 = _seed;
        _v4 = unchecked(_seed - P1);
        _bufLen = 0;
        _total = 0;
    }

    /// <summary>One-shot hash of a byte array.</summary>
    public static ulong Hash(byte[] data, ulong seed = 0)
    {
        var h = new Xxh64(seed);
        h.Append(data);
        return h.GetCurrentHash();
    }

    public void Append(byte[] data) { fixed (byte* p = data) Append(p, data.Length); }
    public void Append(float[] data) { fixed (float* p = data) Append((byte*)p, (long)data.Length * 4); }
    public void Append(uint[] data) { fixed (uint* p = data) Append((byte*)p, (long)data.Length * 4); }

    public void Append(byte* p, long len)
    {
        if (len <= 0) return;
        _total += (ulong)len;
        fixed (byte* buf = _buf)
        {
            if (_bufLen + len < 32)
            {
                Buffer.MemoryCopy(p, buf + _bufLen, 32 - _bufLen, len);
                _bufLen += (int)len;
                return;
            }
            if (_bufLen > 0)
            {
                int fill = 32 - _bufLen;
                Buffer.MemoryCopy(p, buf + _bufLen, fill, fill);
                Stripe(buf);
                p += fill; len -= fill; _bufLen = 0;
            }
            while (len >= 32)
            {
                Stripe(p);
                p += 32; len -= 32;
            }
            if (len > 0)
            {
                Buffer.MemoryCopy(p, buf, 32, len);
                _bufLen = (int)len;
            }
        }
    }

    private void Stripe(byte* p)
    {
        _v1 = Round(_v1, *(ulong*)p);
        _v2 = Round(_v2, *(ulong*)(p + 8));
        _v3 = Round(_v3, *(ulong*)(p + 16));
        _v4 = Round(_v4, *(ulong*)(p + 24));
    }

    public ulong GetCurrentHash()
    {
        unchecked
        {
            ulong h;
            if (_total >= 32)
            {
                h = Rotl(_v1, 1) + Rotl(_v2, 7) + Rotl(_v3, 12) + Rotl(_v4, 18);
                h = Merge(h, _v1); h = Merge(h, _v2); h = Merge(h, _v3); h = Merge(h, _v4);
            }
            else
            {
                h = _seed + P5;
            }
            h += _total;
            fixed (byte* buf = _buf)
            {
                byte* p = buf;
                int len = _bufLen;
                while (len >= 8)
                {
                    h ^= Round(0, *(ulong*)p);
                    h = Rotl(h, 27) * P1 + P4;
                    p += 8; len -= 8;
                }
                if (len >= 4)
                {
                    h ^= *(uint*)p * P1;
                    h = Rotl(h, 23) * P2 + P3;
                    p += 4; len -= 4;
                }
                while (len > 0)
                {
                    h ^= *p * P5;
                    h = Rotl(h, 11) * P1;
                    p++; len--;
                }
            }
            h ^= h >> 33; h *= P2;
            h ^= h >> 29; h *= P3;
            h ^= h >> 32;
            return h;
        }
    }

    private static ulong Rotl(ulong x, int r) => (x << r) | (x >> (64 - r));
    private static ulong Round(ulong acc, ulong input) { unchecked { acc += input * P2; acc = Rotl(acc, 31); return acc * P1; } }
    private static ulong Merge(ulong acc, ulong val) { unchecked { acc ^= Round(0, val); return acc * P1 + P4; } }
}
