using ABSmartly.JsonExpressions;

namespace ABSmartly.Sdk.Tests.JsonExpressionsTests;

[TestFixture]
public class ExprEvaluatorTests
{
    [Test]
    public void EvaluateConsidersListAsAndCombinator()
    {
        var andOp = Mock.Of<IOperator>();
        var orOp = Mock.Of<IOperator>();
        Mock.Get(andOp).Setup(x => x.Evaluate(It.IsAny<IEvaluator>(), It.IsAny<object>())).Returns(true);

        var evaluator = new ExprEvaluator(Dict(("and", andOp), ("or", orOp)), Dict<object>());
        var args = new List<Dictionary<string, object>> { Dict("value", true), Dict("value", false) };

        evaluator.Evaluate(args).Should().NotBeNull();

        Mock.Get(orOp).Verify(x => x.Evaluate(It.IsAny<IEvaluator>(), It.IsAny<object>()), Times.Never);
        Mock.Get(andOp).Verify(x => x.Evaluate(evaluator, args), Times.Once);
    }

    [Test]
    public void EvaluateReturnsNullIfOperatorNotFound()
    {
        var valueOp = Mock.Of<IOperator>();
        Mock.Get(valueOp).Setup(x => x.Evaluate(It.IsAny<IEvaluator>(), It.IsAny<object>())).Returns(true);

        var evaluator = new ExprEvaluator(Dict(("value", valueOp)), Dict<object>());
        var args = Dict("not_found", true);

        evaluator.Evaluate(args).Should().BeNull();

        Mock.Get(valueOp).Verify(x => x.Evaluate(It.IsAny<IEvaluator>(), It.IsAny<object>()), Times.Never);
    }

    [Test]
    public void EvaluateCallsOperatorWithArgs()
    {
        var valueOp = Mock.Of<IOperator>();
        var args = new List<int> { 1, 2, 3 };

        Mock.Get(valueOp).Setup(x => x.Evaluate(It.IsAny<IEvaluator>(), args)).Returns(args);

        var evaluator = new ExprEvaluator(Dict(("value", valueOp)), Dict<object>());

        evaluator.Evaluate(Dict("value", args)).Should().BeSameAs(args);

        Mock.Get(valueOp).Verify(x => x.Evaluate(It.IsAny<IEvaluator>(), args), Times.Once);
    }

    [Test]
    public void TestBooleanConvert()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.BooleanConvert(new Dictionary<string, object>()).Should().BeTrue();
        e.BooleanConvert(new List<object>()).Should().BeTrue();
        e.BooleanConvert(null).Should().BeFalse();

        e.BooleanConvert(true).Should().BeTrue();
        e.BooleanConvert(1).Should().BeTrue();
        e.BooleanConvert(2).Should().BeTrue();
        e.BooleanConvert("abc").Should().BeTrue();
        e.BooleanConvert("1").Should().BeTrue();

        e.BooleanConvert(false).Should().BeFalse();
        e.BooleanConvert(0).Should().BeFalse();
        e.BooleanConvert("").Should().BeFalse();
        e.BooleanConvert("0").Should().BeFalse();
        e.BooleanConvert("false").Should().BeFalse();
    }

    [Test]
    public void TestNumberConvert()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.NumberConvert(new Dictionary<string, object>()).Should().BeNull();
        e.NumberConvert(new List<object>()).Should().BeNull();
        e.NumberConvert(null).Should().BeNull();
        e.NumberConvert("").Should().BeNull();
        e.NumberConvert("abcd").Should().BeNull();
        e.NumberConvert("x1234").Should().BeNull();

        e.NumberConvert(true).Should().Be(1.0);
        e.NumberConvert(false).Should().Be(0.0);

        e.NumberConvert(-1.0).Should().Be(-1.0);
        e.NumberConvert(0.0).Should().Be(0.0);
        e.NumberConvert(1.0).Should().Be(1.0);
        e.NumberConvert(1.5).Should().Be(1.5);
        e.NumberConvert(2.0).Should().Be(2.0);
        e.NumberConvert(3.0).Should().Be(3.0);

        e.NumberConvert(-1).Should().Be(-1.0);
        e.NumberConvert(0).Should().Be(0.0);
        e.NumberConvert(1).Should().Be(1.0);
        e.NumberConvert(2).Should().Be(2.0);
        e.NumberConvert(3).Should().Be(3.0);
        e.NumberConvert(int.MaxValue).Should().Be(2147483647.0);
        e.NumberConvert(-int.MaxValue).Should().Be(-2147483647.0);
        e.NumberConvert(9007199254740991L).Should().Be(9007199254740991.0);
        e.NumberConvert(-9007199254740991L).Should().Be(-9007199254740991.0);

        e.NumberConvert("-1.0").Should().Be(-1.0);
        e.NumberConvert("0.0").Should().Be(0.0);
        e.NumberConvert("1.0").Should().Be(1.0);
        e.NumberConvert("1.5").Should().Be(1.5);
        e.NumberConvert("2.0").Should().Be(2.0);
        e.NumberConvert("3.0").Should().Be(3.0);

        e.NumberConvert(1.0d).Should().Be(1.0);
        e.NumberConvert(1.0f).Should().Be(1.0);
        e.NumberConvert((byte)1).Should().Be(1.0);
        e.NumberConvert(1.0m).Should().Be(1.0);
        e.NumberConvert((short)1).Should().Be(1.0);
        e.NumberConvert(1).Should().Be(1.0);
        e.NumberConvert((long)1).Should().Be(1.0);
        e.NumberConvert((ushort)1).Should().Be(1.0);
        e.NumberConvert((uint)1).Should().Be(1.0);
        e.NumberConvert((ulong)1).Should().Be(1.0);
    }

    [Test]
    public void TestStringConvert()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.StringConvert(null).Should().BeNull();
        e.StringConvert(new Dictionary<string, object>()).Should().BeNull();
        e.StringConvert(new List<object>()).Should().BeNull();

        e.StringConvert(true).Should().Be("true");
        e.StringConvert(false).Should().Be("false");

        e.StringConvert("").Should().Be("");
        e.StringConvert("abc").Should().Be("abc");

        e.StringConvert(-1.0).Should().Be("-1");
        e.StringConvert(0.0).Should().Be("0");
        e.StringConvert(1.0).Should().Be("1");
        e.StringConvert(1.5).Should().Be("1.5");
        e.StringConvert(2.0).Should().Be("2");
        e.StringConvert(3.0).Should().Be("3");
        e.StringConvert(2147483647.0).Should().Be("2147483647");
        e.StringConvert(-2147483647.0).Should().Be("-2147483647");
        e.StringConvert(9007199254740991.0).Should().Be("9007199254740991");
        e.StringConvert(-9007199254740991.0).Should().Be("-9007199254740991");
        e.StringConvert(0.9007199254740991).Should().Be("0.900719925474099");
        e.StringConvert(-0.9007199254740991).Should().Be("-0.900719925474099");

        e.StringConvert(-1).Should().Be("-1");
        e.StringConvert(0).Should().Be("0");
        e.StringConvert(1).Should().Be("1");
        e.StringConvert(2).Should().Be("2");
        e.StringConvert(3).Should().Be("3");
        e.StringConvert(2147483647).Should().Be("2147483647");
        e.StringConvert(-2147483647).Should().Be("-2147483647");
        e.StringConvert(9007199254740991L).Should().Be("9007199254740991");
        e.StringConvert(-9007199254740991L).Should().Be("-9007199254740991");
    }

    // As the Java SDK (DecimalFormat with at most 15 fraction digits): plain notation, never an exponent.
    [Test]
    public void StringConvertFormatsNumbersInPlainNotation()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.StringConvert(1e-7).Should().Be("0.0000001");
        e.StringConvert(-1e-7).Should().Be("-0.0000001");
        e.StringConvert(1.5e-10).Should().Be("0.00000000015");
        e.StringConvert(1e-15).Should().Be("0.000000000000001");
        e.StringConvert(1e-16).Should().Be("0");
        e.StringConvert(-1e-20).Should().Be("-0");
        e.StringConvert(-0.0).Should().Be("-0");
        e.StringConvert(0.1 + 0.2).Should().Be("0.3");
        e.StringConvert(0.07).Should().Be("0.07");
        // Exact binary ties at the 16th decimal round half-even, as Java's DecimalFormat: ...87|5 rounds
        // up to the even 8, ...12|5 stays at the even 2 (JavaScript's toFixed rounds it up to ...313).
        e.StringConvert(3.0 / 65536).Should().Be("0.000045776367188");
        e.StringConvert(5.0 / 65536).Should().Be("0.000076293945312");
        e.StringConvert(1.0000000000000002).Should().Be("1");
        e.StringConvert(100.1).Should().Be("100.1");
        e.StringConvert(12.3).Should().Be("12.3");
        e.StringConvert(1e16).Should().Be("10000000000000000");
        e.StringConvert(1e21).Should().Be("1000000000000000000000");
        e.StringConvert(1.2345678901234567e19).Should().Be("12345678901234567000");
        // Whole numbers at the boundaries of Java's legacy rounding to tens and hundreds.
        e.StringConvert(BitConverter.Int64BitsToDouble(0x438fffffffffffff)).Should().Be("288230376151711712");
        e.StringConvert(BitConverter.Int64BitsToDouble(0x4390000000000000)).Should().Be("288230376151711740");
        e.StringConvert(BitConverter.Int64BitsToDouble(0x4390000000000003)).Should().Be("288230376151711940");
        e.StringConvert(BitConverter.Int64BitsToDouble(0x43bfffffffffffff)).Should().Be("2305843009213693700");
        e.StringConvert(BitConverter.Int64BitsToDouble(0x43c0000000000000)).Should().Be("2305843009213694000");
        e.StringConvert(BitConverter.Int64BitsToDouble(0x43c0000000000005)).Should().Be("2305843009213696500");
        e.StringConvert(BitConverter.Int64BitsToDouble(0x43dfffffffffffff)).Should().Be("9223372036854774800");
        e.StringConvert(BitConverter.Int64BitsToDouble(unchecked((long)0xc3c0000000000001))).Should().Be("-2305843009213694500");
        e.StringConvert(double.NaN).Should().Be("NaN");
        // The largest doubles, whose 15-digit candidate overflows, as Java's DecimalFormat writes them.
        e.StringConvert(double.MaxValue).Should().Be("17976931348623157" + new string('0', 292));
        e.StringConvert(-double.MaxValue).Should().Be("-17976931348623157" + new string('0', 292));
        e.StringConvert(double.Epsilon).Should().Be("0");
        e.StringConvert(1.5f).Should().Be("1.5");
        e.StringConvert(2.5m).Should().Be("2.5");
        e.StringConvert(ulong.MaxValue).Should().Be("18446744073709551615");
        e.StringConvert(long.MinValue).Should().Be("-9223372036854775808");
        e.StringConvert((byte)7).Should().Be("7");
    }

    // Each line of the resource is a double (its IEEE-754 bits) and the string the Java SDK's
    // ExprEvaluator.stringConvert gives for it on OpenJDK 25: fixed cases, random fractions,
    // magnitudes from 1e-15 to 1e15, decimals with up to 18 places and random bit patterns
    // (subnormal and huge values included). Only 1e23 and 2e23 differ: Java's legacy conversion
    // writes them from non-shortest digits (9.999999999999999E22), which this SDK does not copy. It
    // does the same for some other integers of 2^63 and above (0x4413f5bfdee11780 is
    // 92049063679667210000 in Java, 92049063679667200000 here); attribute values that large do
    // not come from the platform.
    [Test]
    public void StringConvertMatchesTheJavaSdk()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());
        using var stream = GetType().Assembly
            .GetManifestResourceStream("ABSmartly.Sdk.Tests.Resources.jsonexpr.java-string-convert-vectors.tsv")!;
        using var reader = new StreamReader(stream);

        var count = 0;
        var mismatches = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line.StartsWith("#")) continue;
            var fields = line.Split('\t');
            var value = BitConverter.Int64BitsToDouble(Convert.ToInt64(fields[0], 16));
            var actual = e.StringConvert(value);
            if (actual != fields[1]) mismatches.Add($"{fields[0]}: Java {fields[1]}, got {actual}");
            count++;
        }

        count.Should().BeGreaterThan(3000);
        mismatches.Should().Equal(
            "44b52d02c7e14af6: Java 99999999999999990000000, got 100000000000000000000000",
            "44c52d02c7e14af6: Java 199999999999999980000000, got 200000000000000000000000");
    }

    [Test]
    public void StringConvertIsCultureIndependent()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());
            e.StringConvert(2.5).Should().Be("2.5");
            e.StringConvert(-1e-7).Should().Be("-0.0000001");
            e.StringConvert(1234567.25).Should().Be("1234567.25");
            e.StringConvert(-1234567L).Should().Be("-1234567");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    public void TestExtractVar()
    {
        var vars = new Dictionary<string, object>
        {
            ["a"] = 1,
            ["b"] = true,
            ["c"] = false,
            ["d"] = new List<int> { 1, 2, 3 },
            ["e"] = new List<object> { 1, Dict("z", 2), 3 },
            ["f"] = Dict("y", Dict<object>(("x", 3), ("0", 10)))
        };

        var e = new ExprEvaluator(Dict<IOperator>(), vars);

        e.ExtractVariable("a").Should().Be(1);
        e.ExtractVariable("b").Should().Be(true);
        e.ExtractVariable("c").Should().Be(false);
        e.ExtractVariable("d").Should().BeEquivalentTo(new List<int> { 1, 2, 3 });
        e.ExtractVariable("e").Should().BeEquivalentTo(new List<object> { 1, Dict("z", 2), 3 });
        e.ExtractVariable("f").Should().BeEquivalentTo(Dict("y", Dict(("x", 3), ("0", 10))));

        e.ExtractVariable("a/0").Should().Be(null);
        e.ExtractVariable("a/b").Should().Be(null);
        e.ExtractVariable("b/0").Should().Be(null);
        e.ExtractVariable("b/e").Should().Be(null);

        e.ExtractVariable("d/0").Should().Be(1);
        e.ExtractVariable("d/1").Should().Be(2);
        e.ExtractVariable("d/2").Should().Be(3);
        e.ExtractVariable("d/3").Should().Be(null);

        e.ExtractVariable("e/0").Should().Be(1);
        e.ExtractVariable("e/1/z").Should().Be(2);
        e.ExtractVariable("e/2").Should().Be(3);
        e.ExtractVariable("e/1/0").Should().Be(null);

        e.ExtractVariable("f/y").Should().BeEquivalentTo(Dict(("x", 3), ("0", 10)));
        e.ExtractVariable("f/y/x").Should().Be(3);
        e.ExtractVariable("f/y/0").Should().Be(10);
    }

    [Test]
    public void TestCompareNull()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.Compare(null, null).Should().Be(0);

        e.Compare(null, 0).Should().BeNull();
        e.Compare(null, 1).Should().BeNull();
        e.Compare(null, true).Should().BeNull();
        e.Compare(null, false).Should().BeNull();
        e.Compare(null, "").Should().BeNull();
        e.Compare(null, "abc").Should().BeNull();
        e.Compare(null, new Dictionary<string, object>()).Should().BeNull();
        e.Compare(null, new List<object>()).Should().BeNull();

        e.Compare(0, null).Should().BeNull();
        e.Compare(1, null).Should().BeNull();
        e.Compare(true, null).Should().BeNull();
        e.Compare(false, null).Should().BeNull();
        e.Compare("", null).Should().BeNull();
        e.Compare("abc", null).Should().BeNull();
        e.Compare(new Dictionary<string, object>(), null).Should().BeNull();
        e.Compare(new List<object>(), null).Should().BeNull();
    }

    [Test]
    public void TestCompareObjects()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.Compare(Dict<object>(), 0).Should().BeNull();
        e.Compare(Dict<object>(), 1).Should().BeNull();
        e.Compare(Dict<object>(), true).Should().BeNull();
        e.Compare(Dict<object>(), false).Should().BeNull();
        e.Compare(Dict<object>(), "").Should().BeNull();
        e.Compare(Dict<object>(), "abc").Should().BeNull();
        e.Compare(Dict<object>(), new List<object>()).Should().BeNull();
        e.Compare(Dict("a", 1), Dict("b", 1)).Should().BeNull();
        e.Compare(Dict<object>(), Dict<object>()).Should().Be(0);
        e.Compare(Dict("a", 1), Dict("a", 1)).Should().Be(0);
        e.Compare(Dict("a", Dict("b", 1)), Dict("a", Dict("b", 1))).Should().Be(0);
        e.Compare(Dict("a", new List<object> { 1, 2 }), Dict("a", new List<object> { 1, 2 })).Should().Be(0);

        e.Compare(new List<object>(), 0).Should().BeNull();
        e.Compare(new List<object>(), 1).Should().BeNull();
        e.Compare(new List<object>(), true).Should().BeNull();
        e.Compare(new List<object>(), false).Should().BeNull();
        e.Compare(new List<object>(), "").Should().BeNull();
        e.Compare(new List<object>(), "abc").Should().BeNull();
        e.Compare(new List<object>(), Dict<object>()).Should().BeNull();
        e.Compare(new List<object> { 1, 2 }, new List<object> { 3, 4 }).Should().BeNull();
        e.Compare(new List<object>(), new List<object>()).Should().Be(0);
        e.Compare(new List<object> { 1, 2 }, new List<object> { 1, 2 }).Should().Be(0);
        e.Compare(new List<object> { new List<object> { 1, 2 } }, new List<object> { new List<object> { 1, 2 } })
            .Should().Be(0);
        e.Compare(new List<object> { Dict("a", 1) }, new List<object> { Dict("a", 1) }).Should().Be(0);
    }

    [Test]
    public void TestCompareBooleans()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.Compare(false, 0).Should().Be(0);
        e.Compare(false, 1).Should().Be(-1);
        e.Compare(false, false).Should().Be(0);
        e.Compare(false, true).Should().Be(-1);
        e.Compare(false, "").Should().Be(0);
        e.Compare(false, "abc").Should().Be(-1);
        e.Compare(false, Dict<object>()).Should().Be(-1);
        e.Compare(false, new List<object>()).Should().Be(-1);

        e.Compare(true, 0).Should().Be(1);
        e.Compare(true, 1).Should().Be(0);
        e.Compare(true, false).Should().Be(1);
        e.Compare(true, true).Should().Be(0);
        e.Compare(true, "").Should().Be(1);
        e.Compare(true, "abc").Should().Be(0);
        e.Compare(true, Dict<object>()).Should().Be(0);
        e.Compare(true, new List<object>()).Should().Be(0);
    }

    [Test]
    public void TestCompareNumbers()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.Compare(0, 0).Should().Be(0);
        e.Compare(0, 1).Should().Be(-1);
        e.Compare(0, false).Should().Be(0);
        e.Compare(0, true).Should().Be(-1);
        e.Compare(0, "").Should().BeNull();
        e.Compare(0, "abc").Should().BeNull();
        e.Compare(0, Dict<object>()).Should().BeNull();
        e.Compare(0, new List<object>()).Should().BeNull();

        e.Compare(1, 0).Should().Be(1);
        e.Compare(1, 1).Should().Be(0);
        e.Compare(1, false).Should().Be(1);
        e.Compare(1, true).Should().Be(0);
        e.Compare(1, "").Should().BeNull();
        e.Compare(1, "abc").Should().BeNull();
        e.Compare(1, Dict<object>()).Should().BeNull();
        e.Compare(1, new List<object>()).Should().BeNull();

        e.Compare(1.0, 1).Should().Be(0);
        e.Compare(1.5, 1).Should().Be(1);
        e.Compare(2.0, 1).Should().Be(1);
        e.Compare(3.0, 1).Should().Be(1);

        e.Compare(1, 1.0).Should().Be(0);
        e.Compare(1, 1.5).Should().Be(-1);
        e.Compare(1, 2.0).Should().Be(-1);
        e.Compare(1, 3.0).Should().Be(-1);

        e.Compare(9007199254740991L, 9007199254740991L).Should().Be(0);
        e.Compare(0, 9007199254740991L).Should().Be(-1);
        e.Compare(9007199254740991L, 0).Should().Be(1);

        e.Compare(9007199254740991.0, 9007199254740991.0).Should().Be(0);
        e.Compare(0.0, 9007199254740991.0).Should().Be(-1);
        e.Compare(9007199254740991.0, 0.0).Should().Be(1);
    }

    [Test]
    public void TestCompareStrings()
    {
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.Compare("", "").Should().Be(0);
        e.Compare("abc", "abc").Should().Be(0);
        e.Compare("0", 0).Should().Be(0);
        e.Compare("1", 1).Should().Be(0);
        e.Compare("true", true).Should().Be(0);
        e.Compare("false", false).Should().Be(0);
        e.Compare("", Dict<object>()).Should().BeNull();
        e.Compare("abc", Dict<object>()).Should().BeNull();
        e.Compare("", new List<object>()).Should().BeNull();
        e.Compare("abc", new List<object>()).Should().BeNull();

        e.Compare("abc", "bcd").Should().Be(-1);
        e.Compare("bcd", "abc").Should().Be(1);
        e.Compare("0", "1").Should().Be(-1);
        e.Compare("1", "0").Should().Be(1);
        e.Compare("9", "100").Should().Be(8);
        e.Compare("100", "9").Should().Be(-8);
    }

    [Test]
    public void TestCompareDeepEqualsJsonElementAttributes()
    {
        var vars = new Dictionary<string, object>
        {
            { "arr", System.Text.Json.JsonDocument.Parse("[1,[2,3],4]").RootElement },
            { "obj", System.Text.Json.JsonDocument.Parse("{\"b\":[1,2],\"a\":{\"x\":1}}").RootElement },
            { "profile", System.Text.Json.JsonDocument.Parse("{\"address\":{\"city\":\"Porto\"}}").RootElement }
        };
        var e = new ExprEvaluator(Dict<IOperator>(), vars);

        e.Compare(e.ExtractVariable("arr"), new List<object> { 1L, new List<object> { 2L, 3L }, 4L }).Should().Be(0);
        e.Compare(e.ExtractVariable("obj"),
            new Dictionary<string, object> { { "a", Dict("x", 1L) }, { "b", new List<object> { 1L, 2L } } }).Should().Be(0);
        e.Compare(new List<object> { 1L, 2L }, new List<object> { 2L, 1L }).Should().BeNull();
        // As 1.3.0 and Java, list/map equality does not coerce element types.
        e.Compare(new List<object> { 1, 2.0 }, new List<object> { 1L, 2L }).Should().BeNull();
        e.ExtractVariable("profile/address/city").Should().Be("Porto");
    }

    [Test]
    public void TestCompareDoesNotWidenOtherCollectionTypes()
    {
        // As 1.3.0 and Java: only same-type lists/maps compare equal.
        var e = new ExprEvaluator(Dict<IOperator>(), Dict<object>());

        e.Compare(new[] { "a", "b" }, new List<object> { "a", "b" }).Should().BeNull();
        e.Compare(new Dictionary<string, string> { ["a"] = "b" }, new Dictionary<string, object> { ["a"] = "b" })
            .Should().BeNull();
        e.Compare(new List<object> { "a", "b" }, new List<object> { "a", "b" }).Should().Be(0);
    }

    private static Dictionary<string, object> Dict(string op, object arg)
    {
        return new() { { op, arg } };
    }

    private static Dictionary<string, TValue> Dict<TValue>(params (string op, TValue arg)[] inputs)
    {
        var dict = new Dictionary<string, TValue>();
        foreach (var (op, arg) in inputs) dict[op] = arg;

        return dict;
    }
}