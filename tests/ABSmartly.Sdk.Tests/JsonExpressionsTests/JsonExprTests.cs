using ABSmartly.JsonExpressions;

namespace ABSmartly.Sdk.Tests.JsonExpressionsTests;

[TestFixture]
public class JsonExprTests
{
    [TestCaseSource(nameof(GetJsonCases))]
    public void TestCases((List<object> rule, Dictionary<string, object> person, bool expected) input)
    {
        var (rules, person, expected) = input;
        JsonExpr.EvaluateBooleanExpr(rules, person).Should().Be(expected);
    }


    public static IEnumerable<(List<object> rule, Dictionary<string, object> person, bool expected)> GetJsonCases()
    {
        // People
        var john = new Dictionary<string, object>
        {
            { "age", 20 },
            { "language", "en-US" },
            { "returning", false }
        };

        var terry = new Dictionary<string, object>
        {
            { "age", 20 },
            { "language", "en-GB" },
            { "returning", true }
        };

        var kate = new Dictionary<string, object>
        {
            { "age", 50 },
            { "language", "es-ES" },
            { "returning", false }
        };

        var maria = new Dictionary<string, object>
        {
            { "age", 52 },
            { "language", "pt-PT" },
            { "returning", true }
        };

        // Rules
        var ageTwentyAndUs = new List<object>
        {
            BinaryOp("eq", VarFor("age"), ValueFor(20)),
            BinaryOp("eq", VarFor("language"), ValueFor("en-US"))
        };

        var ageOverFifty = new List<object>
        {
            BinaryOp("gte", VarFor("age"), ValueFor(50))
        };

        var ageTwentyAndUsOrAgeOverFifty = new List<object>
        {
            new Dictionary<string, object>
            {
                { "or", new List<object> { ageTwentyAndUs, ageOverFifty } }
            }
        };

        var returning = new List<object>
        {
            VarFor("returning")
        };

        var returningAndAgeTwentyAndUsOrAgeOverFifty = new List<object>
        {
            returning, ageTwentyAndUsOrAgeOverFifty
        };

        var notReturningAndSpanish = new List<object>
        {
            UnaryOp("not", returning),
            BinaryOp("eq", VarFor("language"), ValueFor("es-ES"))
        };

        // Age twenty and US English
        yield return (ageTwentyAndUs, john, true);
        yield return (ageTwentyAndUs, terry, false);
        yield return (ageTwentyAndUs, kate, false);
        yield return (ageTwentyAndUs, maria, false);

        // // age over fifty
        yield return (ageOverFifty, john, false);
        yield return (ageOverFifty, terry, false);
        yield return (ageOverFifty, kate, true);
        yield return (ageOverFifty, maria, true);

        // age twenty and US, or age over fifty
        yield return (ageTwentyAndUsOrAgeOverFifty, john, true);
        yield return (ageTwentyAndUsOrAgeOverFifty, terry, false);
        yield return (ageTwentyAndUsOrAgeOverFifty, kate, true);
        yield return (ageTwentyAndUsOrAgeOverFifty, maria, true);

        // returning
        yield return (returning, john, false);
        yield return (returning, terry, true);
        yield return (returning, kate, false);
        yield return (returning, maria, true);

        // returning and age twenty and US, or age over fifty
        yield return (returningAndAgeTwentyAndUsOrAgeOverFifty, john, false);
        yield return (returningAndAgeTwentyAndUsOrAgeOverFifty, terry, false);
        yield return (returningAndAgeTwentyAndUsOrAgeOverFifty, kate, false);
        yield return (returningAndAgeTwentyAndUsOrAgeOverFifty, maria, true);

        // not returning and Spanish
        yield return (notReturningAndSpanish, john, false);
        yield return (notReturningAndSpanish, terry, false);
        yield return (notReturningAndSpanish, kate, true);
        yield return (notReturningAndSpanish, maria, false);
    }

    // "contains" is an alias of "in" through the real evaluator: haystack first, then needle, for a
    // list (evaluator compare, so 2 matches 2.0), a string (substring), a map (key) and nulls. The raw
    // operator result (null for a null side or a scalar haystack) and the boolean result must match.
    [TestCaseSource(nameof(InCases))]
    public void ContainsEvaluatesExactlyAsIn(object haystack, object needle, bool? expected)
    {
        var variables = new Dictionary<string, object> { ["haystack"] = haystack!, ["needle"] = needle! };
        foreach (var op in new[] { "in", "contains" })
        {
            var byVar = BinaryOp(op, VarFor("haystack"), VarFor("needle"));
            new ExprEvaluator(Operators(), variables).Evaluate(byVar).Should().Be(expected, op);
            JsonExpr.EvaluateBooleanExpr(byVar, variables).Should().Be(expected ?? false, op);
            JsonExpr.EvaluateBooleanExpr(BinaryOp(op, ValueFor(haystack), ValueFor(needle)), variables)
                .Should().Be(expected ?? false, op);
        }
    }

    private static Dictionary<string, IOperator> Operators() =>
        new[] { "in", "contains", "var", "value" }.ToDictionary(n => n, n => JsonExpr.Operator(n));

    private static IEnumerable<TestCaseData> InCases()
    {
        yield return new TestCaseData(new List<object> { 1, 2, 3 }, 2, true);
        yield return new TestCaseData(new List<object> { 1, 2, 3 }, 2.0, true);
        yield return new TestCaseData(new List<object> { 1, 2, 3 }, "2", true);
        yield return new TestCaseData(new List<object> { 1, 2, 3 }, 4, false);
        yield return new TestCaseData(new List<object> { "a", "b" }, "b", true);
        yield return new TestCaseData(new List<object> { "a", "b" }, "B", false);
        yield return new TestCaseData(new List<object> { true }, true, true);
        yield return new TestCaseData(new List<object>(), "a", false);
        yield return new TestCaseData("abcdef", "cde", true);
        yield return new TestCaseData("abcdef", "x", false);
        yield return new TestCaseData("abcdef", "", true);
        yield return new TestCaseData("a1b", 1, true);
        yield return new TestCaseData(new Dictionary<string, object> { ["a"] = 1 }, "a", true);
        yield return new TestCaseData(new Dictionary<string, object> { ["a"] = 1 }, "b", false);
        yield return new TestCaseData(new Dictionary<string, object> { ["0"] = 1 }, 0, true);
        yield return new TestCaseData(new Dictionary<string, object> { [" "] = 1 }, " ", false);
        yield return new TestCaseData(null, "a", null);
        yield return new TestCaseData(new List<object> { "a" }, null, null);
        yield return new TestCaseData("abc", null, null);
        yield return new TestCaseData(null, null, null);
        yield return new TestCaseData(5, 5, null);
        yield return new TestCaseData(true, true, null);
    }

    private static Dictionary<string, object> ValueFor(object p)
    {
        return new() { ["value"] = p };
    }

    private static Dictionary<string, object> VarFor(object p)
    {
        return new()
        {
            ["var"] = new Dictionary<string, object>
            {
                ["path"] = p
            }
        };
    }

    private static Dictionary<string, object> UnaryOp(string op, object arg)
    {
        return new() { [op] = arg };
    }

    private static Dictionary<string, object> BinaryOp(string op, object lhs, object rhs)
    {
        return new()
        {
            [op] = new List<object> { lhs, rhs }
        };
    }
}