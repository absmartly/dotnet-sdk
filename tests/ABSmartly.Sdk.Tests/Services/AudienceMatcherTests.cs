using ABSmartly.Services;

namespace ABSmartly.Sdk.Tests.Services;

[TestFixture]
public class AudienceMatcherTests
{
    private readonly AudienceMatcher _matcher = new(new DefaultAudienceDeserializer());

    [Test]
    public void EvaluateReturnsNullOnEmptyAudience()
    {
        _matcher.Evaluate("", null).Should().BeNull();
        _matcher.Evaluate("{}", null).Should().BeNull();
        _matcher.Evaluate("null", null).Should().BeNull();
    }

    [Test]
    public void EvaluateReturnsNullIfFilterIsNotDictionaryOrList()
    {
        _matcher.Evaluate(@"{""filter"": null}", null).Should().BeNull();
        _matcher.Evaluate(@"{""filter"": false}", null).Should().BeNull();
        _matcher.Evaluate(@"{""filter"": 5}", null).Should().BeNull();
        _matcher.Evaluate(@"{""filter"": ""a""}", null).Should().BeNull();
    }

    // Cross-SDK scenario 332: a numeric attribute 1e-7 matches semver_eq "0.0000001" and is not greater.
    [Test]
    public void SemverOperatorsCompareANumericAttributeInPlainNotation()
    {
        _matcher.Evaluate(@"{""filter"": [{""semver_eq"": [{""var"": ""v0""}, {""value"": ""0.0000001""}]}]}",
            T.MapOf("v0", 1e-7)).Should().Be(true);
        _matcher.Evaluate(@"{""filter"": [{""semver_gt"": [{""var"": ""v0""}, {""value"": ""0.0000001""}]}]}",
            T.MapOf("v0", 1e-7)).Should().Be(false);
    }

    [Test]
    public void EvaluateReturnsBoolean()
    {
        _matcher.Evaluate(@"{""filter"": [{""value"": 5}]}", null).Should().Be(true);
        _matcher.Evaluate(@"{""filter"": [{""value"": true}]}", null).Should().Be(true);
        _matcher.Evaluate(@"{""filter"": [{""value"": ""1""}]}", null).Should().Be(true);
        _matcher.Evaluate(@"{""filter"": [{""value"": 0}]}", null).Should().Be(false);
        _matcher.Evaluate(@"{""filter"": [{""value"": false}]}", null).Should().Be(false);
        _matcher.Evaluate(@"{""filter"": [{""value"": ""0""}]}", null).Should().Be(false);

        _matcher.Evaluate(
            @"{""filter"": [{""not"": {""var"": ""returning""}}]}",
            T.MapOf("returning", true)).Should().Be(false);

        _matcher.Evaluate(
            @"{""filter"": [{""not"": {""var"": ""returning""}}]}",
            T.MapOf("returning", false)).Should().Be(true);
    }

    // An audience sent with "contains" (an alias of "in", haystack first) matches as with "in".
    [TestCase("in")]
    [TestCase("contains")]
    public void ContainsAudienceMatchesAsIn(string op)
    {
        var audience = @"{""filter"": [{""" + op + @""": [{""var"": ""tags""}, {""value"": ""beta""}]}]}";
        _matcher.Evaluate(audience, T.MapOf("tags", T.ListOf("alpha", "beta"))).Should().Be(true);
        _matcher.Evaluate(audience, T.MapOf("tags", T.ListOf("alpha"))).Should().Be(false);
        _matcher.Evaluate(audience, T.MapOf("tags", "a-beta-tag")).Should().Be(true);
        _matcher.Evaluate(audience, T.MapOf("other", 1)).Should().Be(false);
    }
}
