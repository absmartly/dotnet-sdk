using System.Collections.Generic;
using ABSmartly.JsonExpressions.Operators;

namespace ABSmartly.JsonExpressions;

public static class JsonExpr
{
    // "contains" is an alias of "in" (the same instance, so the same haystack-first, needle-second
    // semantics), so apps can start sending "contains".
    private static readonly InOperator In = new();

    private static readonly Dictionary<string, IOperator> Operators = new()
    {
        { "and", new AndCombinator() },
        { "or", new OrCombinator() },
        { "value", new ValueOperator() },
        { "var", new VarOperator() },
        { "null", new NullOperator() },
        { "not", new NotOperator() },
        { "in", In },
        { "contains", In },
        { "match", new MatchOperator() },
        { "eq", new EqualsOperator() },
        { "gt", new GreaterThanOperator() },
        { "gte", new GreaterThanOrEqualOperator() },
        { "lt", new LessThanOperator() },
        { "lte", new LessThanOrEqualOperator() },
        { "semver_eq", new SemverEqualsOperator() },
        { "semver_gt", new SemverGreaterThanOperator() },
        { "semver_gte", new SemverGreaterThanOrEqualOperator() },
        { "semver_lt", new SemverLessThanOperator() },
        { "semver_lte", new SemverLessThanOrEqualOperator() }
    };

    // The registered operator for a name, or null; for tests.
    internal static IOperator Operator(string name) => Operators.TryGetValue(name, out var op) ? op : null;

    public static bool? EvaluateBooleanExpr(object expression, Dictionary<string, object> variables)
    {
        var evaluator = new ExprEvaluator(Operators, variables);
        var evaluateResult = evaluator.Evaluate(expression);

        return evaluator.BooleanConvert(evaluateResult);
    }
}