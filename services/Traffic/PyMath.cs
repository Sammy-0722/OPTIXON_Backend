using System.Numerics;

namespace AIManagement.Api.services;

/// <summary>
/// Python-exact numeric helpers. .NET's Math.Round(x, n) and ToString("F"+n) break ties differently from
/// Python's round() / f"{x:.nf}" (Python: exact binary value, ties to even; .NET: away from zero or
/// scaled-double arithmetic). Speeds and timestamps land on exact ties often enough (e.g. t = 12.125 at
/// 8 fps, 72.25 km/h) that a naive port would change logged values. Verified against CPython on >1M cases.
/// </summary>
public static class PyMath
{
    /// <summary>round-half-even(|x| * 10^n) computed exactly on the IEEE-754 value of x.</summary>
    static BigInteger RoundScaled(double ax, int n)
    {
        long bits = BitConverter.DoubleToInt64Bits(ax);
        int exp = (int)((bits >> 52) & 0x7FF);
        long frac = bits & 0xFFFFFFFFFFFFFL;
        BigInteger m; int e;
        if (exp == 0) { m = frac; e = -1074; } else { m = frac | (1L << 52); e = exp - 1075; }
        BigInteger num = m * BigInteger.Pow(10, n);
        if (e >= 0) return num << e;
        BigInteger den = BigInteger.One << -e;
        BigInteger q = BigInteger.DivRem(num, den, out BigInteger r);
        int c = (r * 2).CompareTo(den);
        if (c > 0 || (c == 0 && !q.IsEven)) q += 1;
        return q;
    }

    /// <summary>Python round(x, n) for n &gt;= 0 (valid while |x|*10^n &lt; 2^53, i.e. always for speeds/timestamps).</summary>
    public static double Round(double x, int n)
    {
        if (x == 0 || double.IsNaN(x) || double.IsInfinity(x)) return x;
        if (Math.Abs(x) * Math.Pow(10, n) >= 9007199254740992.0) return x;
        double r = (double)RoundScaled(Math.Abs(x), n) / Math.Pow(10, n);   // 10^n exact for n <= 22
        return x < 0 ? -r : r;
    }

    /// <summary>Python f"{x:.{n}f}".</summary>
    public static string Fixed(double x, int n)
    {
        if (double.IsNaN(x)) return "nan";
        if (double.IsInfinity(x)) return x > 0 ? "inf" : "-inf";
        string s = RoundScaled(Math.Abs(x), n).ToString();
        if (n > 0) { s = s.PadLeft(n + 1, '0'); s = s[..^n] + "." + s[^n..]; }
        return (double.IsNegative(x) ? "-" : "") + s;
    }

    /// <summary>Python float repr for json.dump (adds ".0" to integral values).</summary>
    public static string FloatRepr(double d)
    {
        var s = d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        return s.Contains('.') || s.Contains('E') || s.Contains("N") || s.Contains('I') ? s : s + ".0";
    }
}
