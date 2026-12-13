using System;
using System.Globalization;
using System.Numerics;

namespace ABSmartly.JsonExpressions;

// Formats a number for the string-based operators (semver_*, in, match and string comparison) as
// the Java SDK's ExprEvaluator.stringConvert does: DecimalFormat("#") with at most 15 fraction
// digits, Locale.ROOT and no grouping. It is plain notation, never an exponent, so 1e-7 is
// "0.0000001" and 1e21 is "1000000000000000000000". Java takes the double's decimal digits (the
// shortest that read back as the same double, except that an integer from 2^55 to 2^63 keeps all
// but its last 1 or 2 digits, as its legacy FloatingDecimal does) and rounds them half-even to 15
// fraction digits, deciding a tie by the exact binary value; a negative value that rounds to zero
// keeps its sign ("-0"). The JavaScript SDK (toFixed(15), trailing zeros trimmed) gives the same
// string except for binary noise in the 15 decimals (12.3 is "12.300000000000001" there), exact
// ties, -0.0 and numbers from 1e21 up.
internal static class NumberFormat
{
    private const int MaxFractionDigits = 15;

    // Digits Java's legacy FloatingDecimal drops from an integer of 2^(54 + p2) and up, by p2.
    private static readonly int[] InsignificantDigits = { 0, 0, 0, 0, 1, 1, 1, 2, 2 };

    internal static string Format(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsInfinity(value)) return value > 0 ? "Infinity" : "-Infinity";

        var negative = BitConverter.DoubleToInt64Bits(value) < 0;
        var magnitude = Math.Abs(value);
        if (magnitude == 0) return negative ? "-0" : "0";

        // magnitude = 0.digits * 10^pointPosition, digits without leading or trailing zeros.
        string digits;
        int pointPosition;
        if (magnitude < 9223372036854775808.0 && Math.Floor(magnitude) == magnitude)
        {
            IntegerDigits((ulong)magnitude, out digits, out pointPosition);
        }
        else
        {
            ShortestDigits(magnitude, out digits, out pointPosition);
        }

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
                    // The digits end exactly half-way: the binary value decides, and an exact half
                    // rounds to even.
                    var exact = CompareExact(magnitude, digits, pointPosition);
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

    // An integer below 2^63 is written exactly, except that from 2^55 up Java drops its last 1 or 2
    // digits, rounding half up (so 2^59 + 2^7 * 0x13A.. reads 902722680470833660, not ...664).
    private static void IntegerDigits(ulong integer, out string digits, out int pointPosition)
    {
        var binaryExponent = 63;
        while ((integer >> binaryExponent) == 0) binaryExponent--;

        var p2 = binaryExponent - 54;
        var insignificant = p2 > 1 && p2 < InsignificantDigits.Length ? InsignificantDigits[p2] : 0;
        var dropped = 0;
        if (insignificant > 0)
        {
            ulong pow10 = 1;
            for (var i = 0; i < insignificant; i++) pow10 *= 10;
            var residue = integer % pow10;
            integer /= pow10;
            if (residue >= pow10 / 2) integer++;
            dropped = insignificant;
        }

        var text = integer.ToString(CultureInfo.InvariantCulture);
        pointPosition = text.Length + dropped;
        digits = text.TrimEnd('0');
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
            // Plain "ddd.ddd" (no exponent).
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

        // d.ddddE+xxx
        var exponentIndex = text!.IndexOf('E');
        var exponent = int.Parse(text.Substring(exponentIndex + 1), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture);
        digits = text.Substring(0, exponentIndex).Replace(".", "").TrimEnd('0');
        pointPosition = exponent + 1;
    }

    // Sign of (binary value - 0.digits * 10^pointPosition), computed exactly.
    private static int CompareExact(double magnitude, string digits, int pointPosition)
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

        var decimalExponent = pointPosition - digits.Length;
        var binary = new BigInteger(mantissa);
        var decimalValue = BigInteger.Parse(digits, CultureInfo.InvariantCulture);
        if (binaryExponent >= 0) binary <<= binaryExponent;
        else decimalValue <<= -binaryExponent;
        if (decimalExponent >= 0) decimalValue *= BigInteger.Pow(10, decimalExponent);
        else binary *= BigInteger.Pow(10, -decimalExponent);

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
