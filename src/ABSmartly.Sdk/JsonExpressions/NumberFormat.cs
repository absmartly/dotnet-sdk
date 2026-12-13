using System;
using System.Globalization;
using System.Numerics;

namespace ABSmartly.JsonExpressions;

// Formats a number for the string-based operators (semver_*, in, match and string comparison) as
// the Java SDK's ExprEvaluator.stringConvert does: DecimalFormat("#") with at most 15 fraction
// digits, Locale.ROOT and no grouping. It is plain notation, never an exponent, so 1e-7 is
// "0.0000001" and 1e21 is "1000000000000000000000". Java takes the double's decimal digits (the
// shortest that read back as the same double, except for the whole numbers below 2^63 handled
// below) and rounds them half-even to 15 fraction digits, deciding a tie by the exact binary value; a negative value that rounds to zero
// keeps its sign ("-0"). The JavaScript SDK (toFixed(15), trailing zeros trimmed) gives the same
// string except for binary noise in the 15 decimals (12.3 is "12.300000000000001" there), exact
// ties, -0.0 and numbers from 1e21 up.
internal static class NumberFormat
{
    private const int MaxFractionDigits = 15;

    internal static string Format(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsInfinity(value)) return value > 0 ? "Infinity" : "-Infinity";

        var negative = BitConverter.DoubleToInt64Bits(value) < 0;
        var magnitude = Math.Abs(value);
        if (magnitude == 0) return negative ? "-0" : "0";

        // A whole number below 2^63 is written exactly, except that Java's legacy FloatingDecimal
        // (java.base jdk/internal/math/FloatingDecimal.java, dtoa's long case and
        // insignificantDigitsForPow2) rounds it half up to tens in [2^58, 2^61) and to hundreds in
        // [2^61, 2^63): 2^58 + 64 * 3 is 288230376151711940, not ...936.
        if (magnitude < 9223372036854775808.0 && Math.Floor(magnitude) == magnitude)
        {
            var integer = (ulong)magnitude;
            if (integer >= 1UL << 58)
            {
                var divisor = integer >= 1UL << 61 ? 100UL : 10UL;
                integer = (integer + divisor / 2) / divisor * divisor;
            }

            return (negative ? "-" : "") + integer.ToString(CultureInfo.InvariantCulture);
        }

        // magnitude = 0.digits * 10^pointPosition, digits without leading or trailing zeros.
        ShortestDigits(magnitude, out var digits, out var pointPosition);

        var kept = pointPosition + MaxFractionDigits;
        if (digits.Length > kept)
        {
            var roundUp = false;
            if (kept >= 0)
            {
                var next = digits[kept];
                if (next > '5' || (next == '5' && digits.Length > kept + 1))
                {
                    roundUp = true;
                }
                else if (next == '5')
                {
                    // The digits end exactly half-way, at the 16th decimal: the binary value decides,
                    // and an exact half rounds to even.
                    var exact = CompareExact(magnitude, digits);
                    roundUp = exact > 0 || (exact == 0 && kept > 0 && (digits[kept - 1] - '0') % 2 == 1);
                }
            }

            digits = kept > 0 ? digits.Substring(0, kept) : "";
            if (roundUp) digits = Increment(digits, ref pointPosition);

            digits = digits.TrimEnd('0');
            if (digits.Length == 0) return negative ? "-0" : "0";
        }

        string text;
        if (pointPosition <= 0)
            text = "0." + new string('0', -pointPosition) + digits;
        else if (pointPosition >= digits.Length)
            text = digits + new string('0', pointPosition - digits.Length);
        else
            text = digits.Substring(0, pointPosition) + "." + digits.Substring(pointPosition);

        return negative ? "-" + text : text;
    }

    // The shortest decimal digits that read back as the same double: "R" on .NET Core 3.0 and later,
    // which gives the shortest round-trip digits, otherwise the first of 15, 16 and 17 significant
    // digits that round-trips.
    private static void ShortestDigits(double magnitude, out string digits, out int pointPosition)
    {
#if NETCOREAPP3_0_OR_GREATER
        var text = magnitude.ToString("R", CultureInfo.InvariantCulture);
        if (text.IndexOf('E') < 0)
        {
            var point = text.IndexOf('.');
            var whole = point < 0 ? text : text.Substring(0, point) + text.Substring(point + 1);
            var integerDigits = point < 0 ? text.Length : point;
            var leadingZeros = 0;
            while (leadingZeros < whole.Length - 1 && whole[leadingZeros] == '0') leadingZeros++;
            digits = whole.Substring(leadingZeros).TrimEnd('0');
            pointPosition = integerDigits - leadingZeros;
            return;
        }
#else
        string text = null;
        for (var precision = 15; precision <= 17; precision++)
        {
            text = magnitude.ToString("E" + (precision - 1), CultureInfo.InvariantCulture);
            // A candidate that overflows (1.79769313486232E+308 for double.MaxValue) does not round-trip;
            // .NET Framework's Parse throws on it, so TryParse.
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                parsed == magnitude) break;
        }
#endif

        var exponentIndex = text!.IndexOf('E');
        var exponent = int.Parse(text.Substring(exponentIndex + 1), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture);
        digits = text.Substring(0, exponentIndex).Replace(".", "").TrimEnd('0');
        pointPosition = exponent + 1;
    }

    // Sign of (binary value - digits * 10^-16), computed exactly.
    private static int CompareExact(double magnitude, string digits)
    {
        var bits = BitConverter.DoubleToInt64Bits(magnitude);
        var exponentBits = (int)((bits >> 52) & 0x7FF);
        var mantissa = bits & 0xFFFFFFFFFFFFFL;
        int binaryExponent;
        if (exponentBits == 0)
        {
            binaryExponent = -1074;
        }
        else
        {
            mantissa |= 1L << 52;
            binaryExponent = exponentBits - 1075;
        }

        var binary = new BigInteger(mantissa) * BigInteger.Pow(10, MaxFractionDigits + 1);
        var decimalValue = BigInteger.Parse(digits, CultureInfo.InvariantCulture);
        if (binaryExponent >= 0) binary <<= binaryExponent;
        else decimalValue <<= -binaryExponent;

        return binary.CompareTo(decimalValue);
    }

    private static string Increment(string digits, ref int pointPosition)
    {
        var chars = digits.ToCharArray();
        var i = chars.Length - 1;
        while (i >= 0 && chars[i] == '9')
        {
            chars[i] = '0';
            i--;
        }

        if (i >= 0)
        {
            chars[i]++;
            return new string(chars);
        }

        pointPosition++;
        return "1" + new string(chars);
    }
}
