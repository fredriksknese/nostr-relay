using System.Numerics;

namespace NostrRelay.Secp256k1;

/// <summary>A point in affine coordinates. Never the point at infinity.</summary>
internal readonly struct Point(Fe x, Fe y)
{
    public readonly Fe X = x;
    public readonly Fe Y = y;
}

/// <summary>
/// A point in Jacobian coordinates, where the affine point is <c>(X/Z², Y/Z³)</c>. Working
/// projectively keeps modular inversions — by far the most expensive field operation — out of
/// the inner loop; one is paid at the end to come back to affine. <c>Z = 0</c> is infinity.
/// </summary>
internal readonly struct PointJ(Fe x, Fe y, Fe z)
{
    public readonly Fe X = x;
    public readonly Fe Y = y;
    public readonly Fe Z = z;

    public bool IsInfinity => Z.IsZero;

    public static readonly PointJ Infinity = new(Fe.One, Fe.One, Fe.Zero);
}

/// <summary>The secp256k1 group: y² = x³ + 7 over <see cref="Fe"/>.</summary>
internal static class Curve
{
    /// <summary>Order of the generator. Scalars stay <see cref="BigInteger"/>: there are only a
    /// handful of them per signature, so they are nowhere near the hot path.</summary>
    public static readonly BigInteger N = Scalar("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141");

    private static readonly Fe Gx = Coordinate("79BE667EF9DCBBAC55A06295CE870B07029BFCDB2DCE28D959F2815B16F81798");
    private static readonly Fe Gy = Coordinate("483ADA7726A3C4655DA4FBFC0E1108A8FD17B448A68554199C47D08FFB10D4B8");
    private static readonly Fe Seven = Fe.FromUInt64(7);

    /// <summary>Window width for scalar multiplication, in bits.</summary>
    private const int Window = 4;
    private const int WindowCount = 256 / Window;     // 64 nibbles in a 256-bit scalar
    private const int WindowSize = (1 << Window) - 1; // multiples 1..15 per window

    /// <summary>
    /// Precomputed multiples of the generator: <c>Generator[i][j] = (j + 1)·2^(4i)·G</c>. Built
    /// once, it turns a fixed-base multiplication into 64 additions with no doublings at all.
    /// </summary>
    private static readonly Lazy<Point[][]> Generator = new(BuildGeneratorTable, isThreadSafe: true);

    // ---- Group law ----

    /// <summary>Point doubling (dbl-2009-l, specialised for the a = 0 curve).</summary>
    public static PointJ Double(in PointJ p)
    {
        if (p.IsInfinity || p.Y.IsZero) return PointJ.Infinity;

        Fe a = Fe.Sqr(p.X);
        Fe b = Fe.Sqr(p.Y);
        Fe c = Fe.Sqr(b);
        Fe d = Fe.Times2(Fe.Sub(Fe.Sub(Fe.Sqr(Fe.Add(p.X, b)), a), c));
        Fe e = Fe.Times3(a);
        Fe f = Fe.Sqr(e);

        Fe x3 = Fe.Sub(f, Fe.Times2(d));
        Fe y3 = Fe.Sub(Fe.Mul(e, Fe.Sub(d, x3)), Fe.Times8(c));
        Fe z3 = Fe.Times2(Fe.Mul(p.Y, p.Z));
        return new PointJ(x3, y3, z3);
    }

    /// <summary>Point addition (add-2007-bl).</summary>
    public static PointJ Add(in PointJ p1, in PointJ p2)
    {
        if (p1.IsInfinity) return p2;
        if (p2.IsInfinity) return p1;

        Fe z1z1 = Fe.Sqr(p1.Z);
        Fe z2z2 = Fe.Sqr(p2.Z);
        Fe u1 = Fe.Mul(p1.X, z2z2);
        Fe u2 = Fe.Mul(p2.X, z1z1);
        Fe s1 = Fe.Mul(p1.Y, Fe.Mul(p2.Z, z2z2));
        Fe s2 = Fe.Mul(p2.Y, Fe.Mul(p1.Z, z1z1));

        if (u1 == u2)
            return s1 == s2 ? Double(p1) : PointJ.Infinity;

        Fe h = Fe.Sub(u2, u1);
        Fe i = Fe.Sqr(Fe.Times2(h));
        Fe j = Fe.Mul(h, i);
        Fe r = Fe.Times2(Fe.Sub(s2, s1));
        Fe v = Fe.Mul(u1, i);

        Fe x3 = Fe.Sub(Fe.Sub(Fe.Sqr(r), j), Fe.Times2(v));
        Fe y3 = Fe.Sub(Fe.Mul(r, Fe.Sub(v, x3)), Fe.Times2(Fe.Mul(s1, j)));
        Fe z3 = Fe.Mul(Fe.Sub(Fe.Sub(Fe.Sqr(Fe.Add(p1.Z, p2.Z)), z1z1), z2z2), h);
        return new PointJ(x3, y3, z3);
    }

    /// <summary>Addition of an affine point (madd-2007-bl), which saves work when Z₂ is known to be 1.</summary>
    public static PointJ AddAffine(in PointJ p1, in Point p2)
    {
        if (p1.IsInfinity) return new PointJ(p2.X, p2.Y, Fe.One);

        Fe z1z1 = Fe.Sqr(p1.Z);
        Fe u2 = Fe.Mul(p2.X, z1z1);
        Fe s2 = Fe.Mul(p2.Y, Fe.Mul(p1.Z, z1z1));

        if (p1.X == u2)
            return p1.Y == s2 ? Double(p1) : PointJ.Infinity;

        Fe h = Fe.Sub(u2, p1.X);
        Fe hh = Fe.Sqr(h);
        Fe i = Fe.Times4(hh);
        Fe j = Fe.Mul(h, i);
        Fe r = Fe.Times2(Fe.Sub(s2, p1.Y));
        Fe v = Fe.Mul(p1.X, i);

        Fe x3 = Fe.Sub(Fe.Sub(Fe.Sqr(r), j), Fe.Times2(v));
        Fe y3 = Fe.Sub(Fe.Mul(r, Fe.Sub(v, x3)), Fe.Times2(Fe.Mul(p1.Y, j)));
        Fe z3 = Fe.Sub(Fe.Sub(Fe.Sqr(Fe.Add(p1.Z, h)), z1z1), hh);
        return new PointJ(x3, y3, z3);
    }

    // ---- Scalar multiplication ----

    /// <summary>k·G, using the precomputed generator table.</summary>
    public static PointJ MultiplyGenerator(BigInteger k)
    {
        Point[][] table = Generator.Value;
        PointJ acc = PointJ.Infinity;

        Span<int> windows = stackalloc int[WindowCount];
        Split(k, windows);
        for (int i = 0; i < WindowCount; i++)
            if (windows[i] != 0)
                acc = AddAffine(acc, table[i][windows[i] - 1]);
        return acc;
    }

    /// <summary>k·P for an arbitrary point, by windowed double-and-add.</summary>
    public static PointJ Multiply(in Point p, BigInteger k)
    {
        // table[j] = (j + 1)·P
        Span<PointJ> table = stackalloc PointJ[WindowSize];
        table[0] = new PointJ(p.X, p.Y, Fe.One);
        for (int j = 1; j < WindowSize; j++)
            table[j] = AddAffine(table[j - 1], p);

        Span<int> windows = stackalloc int[WindowCount];
        Split(k, windows);

        PointJ acc = PointJ.Infinity;
        for (int i = WindowCount - 1; i >= 0; i--)
        {
            for (int d = 0; d < Window; d++) acc = Double(acc);
            if (windows[i] != 0) acc = Add(acc, table[windows[i] - 1]);
        }
        return acc;
    }

    /// <summary>Split a scalar into <see cref="Window"/>-bit digits, least significant first.</summary>
    private static void Split(BigInteger k, Span<int> windows)
    {
        Span<byte> bytes = stackalloc byte[32];
        WriteScalar(k, bytes);
        for (int i = 0; i < 32; i++)
        {
            byte b = bytes[31 - i]; // walk up from the least significant byte
            windows[2 * i] = b & 0x0F;
            windows[2 * i + 1] = b >> 4;
        }
    }

    /// <summary>Write a non-negative scalar as exactly 32 big-endian bytes.</summary>
    public static void WriteScalar(BigInteger value, Span<byte> destination)
    {
        destination.Clear();
        Span<byte> raw = stackalloc byte[33];
        if (!value.TryWriteBytes(raw, out int written, isUnsigned: true, isBigEndian: true))
            throw new ArgumentOutOfRangeException(nameof(value), "scalar does not fit in 32 bytes");
        raw[..written].CopyTo(destination[(32 - written)..]);
    }

    // ---- Conversions ----

    /// <summary>
    /// BIP-340 <c>lift_x</c>: the point with the given x coordinate and even y, or null when x is
    /// not on the curve. (x being in range is already guaranteed by <see cref="Fe"/>.)
    /// </summary>
    public static Point? LiftX(in Fe x)
    {
        Fe c = Fe.Add(Fe.Mul(Fe.Sqr(x), x), Seven);
        Fe y = Fe.Sqrt(c);
        if (Fe.Sqr(y) != c) return null; // not a quadratic residue, so x is not on the curve

        return new Point(x, y.IsEven ? y : Fe.Negate(y));
    }

    /// <summary>Convert back to affine coordinates. False for the point at infinity.</summary>
    public static bool TryToAffine(in PointJ p, out Fe x, out Fe y)
    {
        if (p.IsInfinity)
        {
            x = y = Fe.Zero;
            return false;
        }

        Fe zInv = Fe.Inverse(p.Z);
        Fe zInv2 = Fe.Sqr(zInv);
        x = Fe.Mul(p.X, zInv2);
        y = Fe.Mul(p.Y, Fe.Mul(zInv2, zInv));
        return true;
    }

    // ---- Table construction ----

    private static Point[][] BuildGeneratorTable()
    {
        var jacobian = new PointJ[WindowCount * WindowSize];
        var step = new PointJ(Gx, Gy, Fe.One);

        for (int i = 0; i < WindowCount; i++)
        {
            PointJ acc = step;
            for (int j = 0; j < WindowSize; j++)
            {
                jacobian[(i * WindowSize) + j] = acc;
                if (j + 1 < WindowSize) acc = Add(acc, step);
            }
            for (int d = 0; d < Window; d++) step = Double(step); // step *= 2^Window
        }

        Point[] affine = ToAffineBatch(jacobian);
        var table = new Point[WindowCount][];
        for (int i = 0; i < WindowCount; i++)
            table[i] = affine[(i * WindowSize)..((i + 1) * WindowSize)];
        return table;
    }

    /// <summary>
    /// Montgomery's trick: convert many points to affine using a single inversion rather than
    /// one each, by inverting the running product and unwinding it.
    /// </summary>
    private static Point[] ToAffineBatch(PointJ[] points)
    {
        var prefix = new Fe[points.Length];
        Fe running = Fe.One;
        for (int i = 0; i < points.Length; i++)
        {
            prefix[i] = running;
            running = Fe.Mul(running, points[i].Z);
        }

        Fe inverse = Fe.Inverse(running);
        var result = new Point[points.Length];
        for (int i = points.Length - 1; i >= 0; i--)
        {
            Fe zInv = Fe.Mul(inverse, prefix[i]);
            inverse = Fe.Mul(inverse, points[i].Z);

            Fe zInv2 = Fe.Sqr(zInv);
            result[i] = new Point(
                Fe.Mul(points[i].X, zInv2),
                Fe.Mul(points[i].Y, Fe.Mul(zInv2, zInv)));
        }
        return result;
    }

    private static Fe Coordinate(string hex) =>
        Fe.TryFromBytes(Convert.FromHexString(hex), out Fe value)
            ? value
            : throw new InvalidOperationException($"invalid curve constant {hex}");

    private static BigInteger Scalar(string hex) =>
        new(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);
}
