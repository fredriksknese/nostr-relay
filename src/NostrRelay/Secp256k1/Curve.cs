using System.Numerics;

namespace NostrRelay.Secp256k1;

/// <summary>A point in affine coordinates. Never the point at infinity.</summary>
internal readonly struct Point(BigInteger x, BigInteger y)
{
    public readonly BigInteger X = x;
    public readonly BigInteger Y = y;
}

/// <summary>
/// A point in Jacobian coordinates, where the affine point is <c>(X/Z², Y/Z³)</c>. Working
/// projectively keeps modular inversions — by far the most expensive field operation — out of
/// the inner loop; one is paid at the end to come back to affine. <c>Z = 0</c> is infinity.
/// </summary>
internal readonly struct PointJ(BigInteger x, BigInteger y, BigInteger z)
{
    public readonly BigInteger X = x;
    public readonly BigInteger Y = y;
    public readonly BigInteger Z = z;

    public bool IsInfinity => Z.IsZero;

    public static readonly PointJ Infinity = new(BigInteger.One, BigInteger.One, BigInteger.Zero);
}

/// <summary>The secp256k1 group: y² = x³ + 7 over <see cref="Field"/>.</summary>
internal static class Curve
{
    /// <summary>Order of the generator.</summary>
    public static readonly BigInteger N = Hex("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141");

    private static readonly BigInteger Gx = Hex("79BE667EF9DCBBAC55A06295CE870B07029BFCDB2DCE28D959F2815B16F81798");
    private static readonly BigInteger Gy = Hex("483ADA7726A3C4655DA4FBFC0E1108A8FD17B448A68554199C47D08FFB10D4B8");

    /// <summary>Window width for scalar multiplication, in bits.</summary>
    private const int Window = 4;
    private const int WindowCount = 256 / Window;   // 64 nibbles in a 256-bit scalar
    private const int WindowSize = (1 << Window) - 1; // multiples 1..15 per window

    /// <summary>
    /// Precomputed multiples of the generator: <c>Generator[i][j] = (j + 1)·2^(4i)·G</c>. Built
    /// once, it turns a fixed-base multiplication into 64 additions with no doublings at all,
    /// which is most of what makes verification affordable.
    /// </summary>
    private static readonly Lazy<Point[][]> Generator = new(BuildGeneratorTable, isThreadSafe: true);

    // ---- Group law ----

    /// <summary>Point doubling (dbl-2009-l, specialised for the a = 0 curve).</summary>
    public static PointJ Double(PointJ p)
    {
        if (p.IsInfinity || p.Y.IsZero) return PointJ.Infinity;

        BigInteger a = Field.Sqr(p.X);
        BigInteger b = Field.Sqr(p.Y);
        BigInteger c = Field.Sqr(b);
        BigInteger d = Field.Times2(Field.Sub(Field.Sub(Field.Sqr(Field.Add(p.X, b)), a), c));
        BigInteger e = Field.Times3(a);
        BigInteger f = Field.Sqr(e);

        BigInteger x3 = Field.Sub(f, Field.Times2(d));
        BigInteger y3 = Field.Sub(Field.Mul(e, Field.Sub(d, x3)), Field.Times8(c));
        BigInteger z3 = Field.Times2(Field.Mul(p.Y, p.Z));
        return new PointJ(x3, y3, z3);
    }

    /// <summary>Point addition (add-2007-bl).</summary>
    public static PointJ Add(PointJ p1, PointJ p2)
    {
        if (p1.IsInfinity) return p2;
        if (p2.IsInfinity) return p1;

        BigInteger z1z1 = Field.Sqr(p1.Z);
        BigInteger z2z2 = Field.Sqr(p2.Z);
        BigInteger u1 = Field.Mul(p1.X, z2z2);
        BigInteger u2 = Field.Mul(p2.X, z1z1);
        BigInteger s1 = Field.Mul(p1.Y, Field.Mul(p2.Z, z2z2));
        BigInteger s2 = Field.Mul(p2.Y, Field.Mul(p1.Z, z1z1));

        if (u1 == u2)
            return s1 == s2 ? Double(p1) : PointJ.Infinity;

        BigInteger h = Field.Sub(u2, u1);
        BigInteger i = Field.Sqr(Field.Times2(h));
        BigInteger j = Field.Mul(h, i);
        BigInteger r = Field.Times2(Field.Sub(s2, s1));
        BigInteger v = Field.Mul(u1, i);

        BigInteger x3 = Field.Sub(Field.Sub(Field.Sqr(r), j), Field.Times2(v));
        BigInteger y3 = Field.Sub(Field.Mul(r, Field.Sub(v, x3)), Field.Times2(Field.Mul(s1, j)));
        BigInteger z3 = Field.Mul(
            Field.Sub(Field.Sub(Field.Sqr(Field.Add(p1.Z, p2.Z)), z1z1), z2z2), h);
        return new PointJ(x3, y3, z3);
    }

    /// <summary>Addition of an affine point (madd-2007-bl), which saves work when Z₂ is known to be 1.</summary>
    public static PointJ AddAffine(PointJ p1, Point p2)
    {
        if (p1.IsInfinity) return new PointJ(p2.X, p2.Y, BigInteger.One);

        BigInteger z1z1 = Field.Sqr(p1.Z);
        BigInteger u2 = Field.Mul(p2.X, z1z1);
        BigInteger s2 = Field.Mul(p2.Y, Field.Mul(p1.Z, z1z1));

        if (p1.X == u2)
            return p1.Y == s2 ? Double(p1) : PointJ.Infinity;

        BigInteger h = Field.Sub(u2, p1.X);
        BigInteger hh = Field.Sqr(h);
        BigInteger i = Field.Times4(hh);
        BigInteger j = Field.Mul(h, i);
        BigInteger r = Field.Times2(Field.Sub(s2, p1.Y));
        BigInteger v = Field.Mul(p1.X, i);

        BigInteger x3 = Field.Sub(Field.Sub(Field.Sqr(r), j), Field.Times2(v));
        BigInteger y3 = Field.Sub(Field.Mul(r, Field.Sub(v, x3)), Field.Times2(Field.Mul(p1.Y, j)));
        BigInteger z3 = Field.Sub(Field.Sub(Field.Sqr(Field.Add(p1.Z, h)), z1z1), hh);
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
    public static PointJ Multiply(Point p, BigInteger k)
    {
        // Odd and even multiples alike: table[j] = (j + 1)·P.
        var table = new PointJ[WindowSize];
        table[0] = new PointJ(p.X, p.Y, BigInteger.One);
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
        Field.ToBytes32(k, bytes);
        for (int i = 0; i < 32; i++)
        {
            byte b = bytes[31 - i]; // walk up from the least significant byte
            windows[2 * i] = b & 0x0F;
            windows[2 * i + 1] = b >> 4;
        }
    }

    // ---- Conversions ----

    /// <summary>
    /// BIP-340 <c>lift_x</c>: the point with the given x coordinate and even y, or null when x is
    /// out of range or not on the curve.
    /// </summary>
    public static Point? LiftX(BigInteger x)
    {
        if (x >= Field.P) return null;

        BigInteger c = Field.Add(Field.Mul(Field.Sqr(x), x), 7);
        BigInteger y = Field.Sqrt(c);
        if (Field.Sqr(y) != c) return null; // x is not on the curve

        return new Point(x, y.IsEven ? y : Field.Negate(y));
    }

    /// <summary>Convert back to affine coordinates. False for the point at infinity.</summary>
    public static bool TryToAffine(PointJ p, out BigInteger x, out BigInteger y)
    {
        if (p.IsInfinity)
        {
            x = y = BigInteger.Zero;
            return false;
        }

        BigInteger zInv = Field.Inverse(p.Z);
        BigInteger zInv2 = Field.Sqr(zInv);
        x = Field.Mul(p.X, zInv2);
        y = Field.Mul(p.Y, Field.Mul(zInv2, zInv));
        return true;
    }

    // ---- Table construction ----

    private static Point[][] BuildGeneratorTable()
    {
        var jacobian = new PointJ[WindowCount * WindowSize];
        var step = new PointJ(Gx, Gy, BigInteger.One);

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
        var prefix = new BigInteger[points.Length];
        BigInteger running = BigInteger.One;
        for (int i = 0; i < points.Length; i++)
        {
            prefix[i] = running;
            running = Field.Mul(running, points[i].Z);
        }

        BigInteger inverse = Field.Inverse(running);
        var result = new Point[points.Length];
        for (int i = points.Length - 1; i >= 0; i--)
        {
            BigInteger zInv = Field.Mul(inverse, prefix[i]);
            inverse = Field.Mul(inverse, points[i].Z);

            BigInteger zInv2 = Field.Sqr(zInv);
            result[i] = new Point(
                Field.Mul(points[i].X, zInv2),
                Field.Mul(points[i].Y, Field.Mul(zInv2, zInv)));
        }
        return result;
    }

    private static BigInteger Hex(string value) => Field.FromBytes(Convert.FromHexString(value));
}
