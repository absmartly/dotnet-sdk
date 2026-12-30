using System.Net;
using System.Text.Json;
using ABSmartly.Models;
using ABSmartly.Services;
using ABSmartly.Time;

namespace ABSmartly.Sdk.Tests;

// The default publisher raises every undelivered publish, so Context keeps the events queued and
// the next publish or close sends them again, as the Java SDK.
[TestFixture]
public class DefaultPublisherRetryTests
{
    private ContextData _data = null!;
    private Mock<IContextDataProvider> _dataProvider = null!;
    private Mock<IABsmartlyHttpClient> _httpClient = null!;
    private Mock<IContextEventSerializer> _serializer = null!;
    private Queue<Func<Task<HttpResponseMessage>>> _responses = null!;
    private List<(EventType Type, object Data)> _events = null!;
    private List<PublishEvent> _sent = null!;

    [SetUp]
    public void SetUp()
    {
        using var stream =
            GetType().Assembly.GetManifestResourceStream("ABSmartly.Sdk.Tests.Resources.context.json")!;
        _data = new DefaultContextDataDeserializer().Deserialize(stream);

        _dataProvider = new Mock<IContextDataProvider>();
        _responses = new Queue<Func<Task<HttpResponseMessage>>>();
        _sent = new List<PublishEvent>();
        _events = new List<(EventType, object)>();
        _serializer = new Mock<IContextEventSerializer>();
        _serializer.Setup(x => x.Serialize(It.IsAny<PublishEvent>())).Returns<PublishEvent>(e =>
        {
            _sent.Add(e);
            return new byte[] { (byte)'{', (byte)'}' };
        });
        _httpClient = new Mock<IABsmartlyHttpClient>();
        _httpClient.Setup(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()))
            .Returns(() => _responses.Count > 0 ? _responses.Dequeue()() : Status(200));
    }

    private static Task<HttpResponseMessage> Status(int status) =>
        Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(Array.Empty<byte>()) });

    private Context CreateContext(IContextEventSerializer? serializer = null, ContextConfig? config = null)
    {
        var factory = Mock.Of<IABsmartlyHttpClientFactory>(x => x.CreateClient() == _httpClient.Object);
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            factory, Mock.Of<IContextDataDeserializer>(), serializer ?? _serializer.Object);
        var logger = new Mock<IContextEventLogger>();
        logger.Setup(x => x.HandleEvent(It.IsAny<IContext>(), It.IsAny<EventType>(), It.IsAny<object>()))
            .Callback<IContext, EventType, object>((_, t, e) =>
            {
                lock (_events) _events.Add((t, e));
            });
        config ??= new ContextConfig { PublishDelay = TimeSpan.FromMinutes(10) };
        config.SetUnit("session_id", "e791e240fcd3df7d238cfc285f475e8152fcc0ec");
        return Context.CreateWithData(config, _data, Clock.Fixed(1_620_000_000_000L), _dataProvider.Object,
            new DefaultContextPublisher(service), logger.Object, new DefaultVariableParser(),
            new AudienceMatcher(new DefaultAudienceDeserializer()), null);
    }

    private EventType[] PublishOutcomes() =>
        _events.Select(e => e.Type).Where(t => t is EventType.Publish or EventType.Error).ToArray();

    private Context WithCollector(Func<byte[], Task<HttpResponseMessage>> send, ContextConfig? config = null)
    {
        _httpClient.Setup(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()))
            .Returns<string, HttpContent>(async (_, content) => await send(await content.ReadAsByteArrayAsync()));
        return CreateContext(new DefaultContextEventSerializer(), config);
    }

    private static string[] Names(byte[] body)
    {
        using var json = JsonDocument.Parse(body);
        return new[] { "exposures", "goals" }.Where(key => json.RootElement.TryGetProperty(key, out _))
            .SelectMany(key => json.RootElement.GetProperty(key).EnumerateArray())
            .Select(item => item.GetProperty("name").GetString()!).ToArray();
    }

    [TestCase('é', 616_666)]
    [TestCase('x', 3_700_000)]
    public async Task OutageRecoveryDrainsJsonWithinTheWireLimit(char value, int length)
    {
        var requests = new List<(int Bytes, int Goals)>();
        var context = WithCollector(body =>
        {
            requests.Add((body.Length, Names(body).Length));
            return Status(body.Length > 10 * 1024 * 1024 ? 413 : requests.Count <= 3 ? 401 : 200);
        });
        var properties = new Dictionary<string, object> { ["payload"] = new string(value, length) };
        for (var i = 1; i <= 3; i++)
        {
            context.Track($"goal{i}", properties);
            await FluentActions.Awaiting(context.PublishAsync).Should().ThrowAsync<InvalidOperationException>();
            context.PendingCount.Should().Be(i);
        }

        context.Track("goal4", properties);
        await context.PublishAsync();
        context.PendingCount.Should().Be(0);
        context.Track("goal5", properties);
        await context.PublishAsync();
        TestContext.WriteLine(string.Join(", ", requests));
        context.PendingCount.Should().Be(0);
        requests.Select(r => r.Goals).Should().Equal(1, 2, 2, 2, 2, 1);
        requests.Max(r => r.Bytes).Should().BeLessOrEqualTo(9 * 1024 * 1024);
        _events.Where(e => e.Type == EventType.Publish).SelectMany(e => ((PublishEvent)e.Data).Goals)
            .Select(g => g.Name).Should().Equal("goal1", "goal2", "goal3", "goal4", "goal5");
    }

    [Test]
    public async Task UnitFanoutCountsExposuresAndGoalsAndSendsSequentially()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<string[]>();
        var context = WithCollector(body =>
        {
            requests.Add(Names(body));
            return requests.Count == 1 ? gate.Task : Status(200);
        });
        context.SetUnit("user_id", "user");
        context.GetTreatment("exp_test_ab");
        for (var i = 0; i < 4500; i++) context.Track($"goal{i}", null!);

        var publish = context.PublishAsync();
        requests.Should().ContainSingle();
        gate.SetResult(await Status(200));
        await publish;
        requests.Select(r => r.Length).Should().Equal(4500, 1);
        requests[0][0].Should().Be("exp_test_ab");
        requests[1].Should().Equal("goal4499");
        context.PendingCount.Should().Be(0);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task After413AndPartialSuccessOnlyUnconfirmedEventsPrecedeConcurrentTracking(bool overlapClose)
    {
        var requests = new List<string[]>();
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = WithCollector(body =>
        {
            requests.Add(Names(body));
            if (requests.Count == 1)
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)413)
                {
                    Content = new StringContent("<html>Payload Too Large</html>")
                });
            return requests.Count == 3 ? gate.Task : Status(200);
        });
        context.GetTreatment("exp_test_ab");
        foreach (var name in new[] { "first", "second", "third" }) context.Track(name, null!);

        var publish = context.PublishAsync();
        context.Track("during", null!);
        var close = overlapClose ? context.FinalizeAsync() : null;
        close?.IsCompleted.Should().BeFalse();
        gate.SetResult(await Status(401));
        await FluentActions.Awaiting(() => publish).Should().ThrowAsync<InvalidOperationException>();
        if (close == null)
        {
            context.PendingCount.Should().Be(3);
            PublishOutcomes().Should().Equal(EventType.Publish, EventType.Error);
        }
        await (close ?? context.FinalizeAsync());
        requests.Select(r => string.Join(",", r)).Should().Equal(
            "exp_test_ab,first,second,third", "exp_test_ab,first", "second,third", "second,third,during");
        context.PendingCount.Should().Be(0);
    }

    private static IEnumerable<int> Drain(Queue<int> values)
    {
        while (values.Count > 0) yield return values.Dequeue();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SplitPreservesSinglePassGoalValues(bool remote)
    {
        var requests = new List<string>();
        var context = WithCollector(body =>
        {
            using var json = JsonDocument.Parse(body);
            var goals = json.RootElement.GetProperty("goals");
            requests.Add(goals[0].GetProperty("name").GetString() == "first"
                ? goals[0].GetProperty("properties").GetProperty("values").GetRawText()
                : goals[0].GetProperty("name").GetString()!);
            return Status(remote && requests.Count == 1 ? 413 : 200);
        });
        context.Track("first", new Dictionary<string, object> { ["values"] = Drain(new Queue<int>(new[] { 42 })) });
        context.Track("second", new Dictionary<string, object> { ["text"] = new string('x', remote ? 1 : 9_500_000) });
        context.Publish();
        requests.Should().Equal(remote ? new[] { "[42]", "[42]", "second" } : new[] { "[42]", "second" });
        context.PendingCount.Should().Be(0);
    }

    private void UseSwitchbackData()
    {
        using var stream = GetType().Assembly.GetManifestResourceStream("ABSmartly.Sdk.Tests.Resources.switchback_context.json")!;
        _data = new DefaultContextDataDeserializer().Deserialize(stream);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SplitPreservesSinglePassSharedAttributes(bool switchback)
    {
        if (switchback) UseSwitchbackData();
        var config = new ContextConfig { PublishDelay = TimeSpan.FromMinutes(10) };
        config.SetAttribute("values", Drain(new Queue<int>(new[] { 42 })));
        var requests = new List<string>();
        var context = WithCollector(body =>
        {
            using var json = JsonDocument.Parse(body);
            requests.Add(json.RootElement.GetProperty("attributes")[0].GetProperty("value").GetRawText());
            return Status(requests.Count == 1 ? 413 : 200);
        }, config);
        context.Track("first", null!);
        context.Track("second", null!);
        context.Publish();
        requests.Should().Equal("[42]", "[42]", "[42]");
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(false, false, true)]
    [TestCase(true, false, true)]
    public async Task FreshAndDeferredGoalsShareUnchangedAttributesWithinOneFlush(bool update, bool switchback, bool refresh)
    {
        if (switchback) UseSwitchbackData();
        var requests = new List<string>();
        var fresh = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = WithCollector(body =>
        {
            using var json = JsonDocument.Parse(body);
            var attributes = json.RootElement.TryGetProperty("attributes", out var array)
                ? string.Join(",", array.EnumerateArray().Select(a => a.GetProperty("name").GetString() + a.GetProperty("value").GetRawText()))
                : "";
            var goal = json.RootElement.GetProperty("goals").EnumerateArray().Single();
            requests.Add(goal.GetProperty("name").GetString() + ":" + attributes);
            return requests.Count == 2 ? fresh.Task : Status(requests.Count == 1 ? 413 : 200);
        });
        context.Track("old", null!);
        await FluentActions.Awaiting(context.PublishAsync).Should().ThrowAsync<InvalidOperationException>();
        context.PendingCount.Should().Be(1);

        var queue = new Queue<int>(new[] { 42 });
        context.SetAttribute("values", Drain(queue));
        context.Track("fresh", null!);
        var publish = context.PublishAsync();
        requests.Should().Equal("old:", "fresh:values[42]");
        if (refresh)
        {
            UseSwitchbackData();
            _dataProvider.Setup(x => x.GetContextDataAsync()).ReturnsAsync(_data);
            await context.RefreshAsync();
        }
        if (update)
        {
            context.SetAttribute("values", new[] { 43.0 });
            context.SetAttribute("added", 3.0);
        }
        fresh.SetResult(await Status(200));
        await publish;

        var appended = !update ? "" : switchback || refresh ? ",values[43.0],added3.0" : ",values[43],added3";
        requests.Should().Equal("old:", "fresh:values[42]", "old:values[42]" + appended);
        context.PendingCount.Should().Be(0);

        queue.Enqueue(44);
        context.Track("next", null!);
        await context.PublishAsync();
        requests.Should().HaveCount(4);
        requests.Last().Should().Be((switchback ? "next:values[42]" : "next:values[44]") + appended);
        context.PendingCount.Should().Be(0);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TypedDictionaryAtMaximumDepthReachesCollector(bool goal)
    {
        object value = new Dictionary<string, int> { ["key"] = 42 };
        for (var i = 0; i < (goal ? 59 : 60); i++) value = new object[] { value };
        var requests = new List<byte[]>();
        var context = WithCollector(body =>
        {
            requests.Add(body);
            return Status(200);
        });
        if (!goal) context.SetAttribute("nested", value);
        context.Track("deep", goal ? new Dictionary<string, object> { ["nested"] = value } : null!);
        context.Publish();
        var published = (PublishEvent)_events.Single(e => e.Type == EventType.Publish).Data;
        requests.Single().Should().Equal(new DefaultContextEventSerializer().Serialize(published));
        context.PendingCount.Should().Be(0);
    }

    [Test]
    public void RetriedGoalKeepsSinglePassValuesAfterIndividualRejection()
    {
        var requests = new List<string>();
        var context = WithCollector(body =>
        {
            using var json = JsonDocument.Parse(body);
            requests.Add(json.RootElement.GetProperty("goals")[0].GetProperty("properties").GetProperty("values").GetRawText());
            return Status(requests.Count == 1 ? 413 : 200);
        });
        context.Track("first", new Dictionary<string, object> { ["values"] = Drain(new Queue<int>(new[] { 42 })) });
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        context.Close();
        requests.Should().Equal("[42]", "[42]");
    }

    [Test]
    public void RejectedSingleDoesNotBlockLaterGoalsOrResendEqualAcceptedGoals()
    {
        var attempts = 0;
        var context = WithCollector(_ => Status(++attempts is 1 or 2 ? 413 : 200));
        context.Track("same", null!);
        context.Track("same", null!);
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(1);
        attempts.Should().Be(3);
        PublishOutcomes().Should().Equal(EventType.Publish, EventType.Error);
        context.Close();
        context.PendingCount.Should().Be(0);
        attempts.Should().Be(4);
        var tracked = _events.Where(e => e.Type == EventType.Goal).Select(e => e.Data).ToArray();
        var published = _events.Where(e => e.Type == EventType.Publish)
            .Select(e => ((PublishEvent)e.Data).Goals.Single()).ToArray();
        published.Should().HaveCount(2);
        published[0].Should().BeSameAs(tracked[1]);
        published[1].Should().BeSameAs(tracked[0]);
    }

    [Test]
    public void TwoRejectedEventsGiveWayToUntriedEventsOnTheNextFlush()
    {
        var accepted = new List<string>();
        var reject = true;
        var context = WithCollector(body =>
        {
            var names = Names(body);
            if (reject && names.Any(name => name.StartsWith("bad"))) return Status(413);
            accepted.AddRange(names);
            return Status(200);
        });
        foreach (var name in new[] { "bad1", "bad2", "good1", "good2" }) context.Track(name, null!);
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(4);

        context.Track("new", null!);
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        accepted.Should().Equal("good1", "good2", "new");
        context.PendingCount.Should().Be(2);

        context.Track("last", null!);
        FluentActions.Invoking(context.Close).Should().Throw<InvalidOperationException>();
        accepted.Should().Equal("good1", "good2", "new", "last");
        context.PendingCount.Should().Be(2);
        reject = false;
        context.Close();
        accepted.Should().Equal("good1", "good2", "new", "last", "bad1", "bad2");
        context.PendingCount.Should().Be(0);
    }

    [TestCase(1)]
    [TestCase(2)]
    public void RecoveredGoalGetsARetryWhileNewGoalsKeepFailing(int rejectedPerFlush)
    {
        var accepted = new List<string>();
        var attempts = 0;
        var limit = 100;
        var context = WithCollector(body =>
        {
            attempts++;
            if (body.Length > limit) return Status(413);
            accepted.AddRange(Names(body));
            return Status(200);
        });
        var large = new Dictionary<string, object> { ["payload"] = new string('x', 600) };
        context.Track("bad", large);
        context.Track("recovered", null!);
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(2);

        limit = 500;
        for (var i = 0; i < 4; i++)
        {
            attempts = 0;
            context.Track($"fresh{i}", null!);
            for (var j = 0; j < rejectedPerFlush; j++) context.Track($"bad{i}_{j}", large);
            FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
            attempts.Should().BeLessOrEqualTo(33);
        }
        accepted.Should().BeEquivalentTo("recovered", "fresh0", "fresh1", "fresh2", "fresh3");
        context.PendingCount.Should().Be(1 + 4 * rejectedPerFlush);

        limit = 10000;
        context.Close();
        accepted.Should().HaveCount(6 + 4 * rejectedPerFlush).And.OnlyHaveUniqueItems();
        context.PendingCount.Should().Be(0);
    }

    [Test]
    public void RecoveredGoalGetsARetryPastTwoRejectedExposures()
    {
        var accepted = new List<string>();
        var recover = false;
        var context = WithCollector(body =>
        {
            var names = Names(body);
            if (!recover || names.Any(name => name != "goal")) return Status(413);
            accepted.AddRange(names);
            return Status(200);
        });
        context.Track("goal", null!);
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        context.GetTreatment("exp_test_ab");
        context.GetTreatment("exp_test_abc");
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(3);

        recover = true;
        for (var i = 0; i < 3; i++)
            FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        accepted.Should().Equal("goal");
        context.PendingCount.Should().Be(2);
    }

    [Test]
    public void RecoveredGoalsFromManyRejectionRoundsShareOneRequest()
    {
        const int count = 24;
        var rejected = new HashSet<string>();
        var accepted = new List<string[]>();
        var recover = false;
        var context = WithCollector(body =>
        {
            var names = Names(body);
            if (!recover)
            {
                if (names.Length == 1) rejected.Add(names[0]);
                return Status(413);
            }
            accepted.Add(names);
            return Status(200);
        });
        var goals = Enumerable.Range(0, count).Select(i => $"goal{i}").ToArray();
        foreach (var goal in goals) context.Track(goal, null!);
        for (var i = 0; i < count && rejected.Count < count; i++)
            FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        rejected.Should().HaveCount(count);
        context.PendingCount.Should().Be(count);

        recover = true;
        context.Close();
        accepted.Should().ContainSingle();
        accepted.Single().Should().BeEquivalentTo(goals);
        context.PendingCount.Should().Be(0);
    }

    [Test]
    public void AlternatingRejectionsHaveOneRetryBudgetAndKeepAllUnconfirmedGoals()
    {
        var attempts = 0;
        var reject = true;
        var accepted = new List<int>();
        var context = WithCollector(body =>
        {
            attempts++;
            var ids = Names(body).Select(int.Parse).ToArray();
            if (reject && ids.Any(id => id % 2 == 0)) return Status(413);
            accepted.AddRange(ids);
            return Status(200);
        });
        for (var i = 0; i < 100; i++) context.Track(i.ToString(), null!);
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        attempts.Should().Be(33);
        accepted.Should().NotBeEmpty().And.OnlyContain(id => id % 2 != 0);
        context.PendingCount.Should().Be(100 - accepted.Count);
        reject = false;
        context.Close();
        accepted.OrderBy(id => id).Should().Equal(Enumerable.Range(0, 100));
        context.PendingCount.Should().Be(0);
    }

    [Test]
    public void Repeated413StopsAfterTwoConsecutiveSingleRejections()
    {
        var requests = new List<int>();
        var context = WithCollector(body =>
        {
            requests.Add(Names(body).Length);
            return Status(413);
        });
        for (var i = 0; i < 8; i++) context.Track($"goal{i}", null!);
        FluentActions.Invoking(context.Close).Should().Throw<InvalidOperationException>();
        requests.Should().Equal(8, 4, 2, 1, 1);
        context.PendingCount.Should().Be(8);
        context.IsClosed().Should().BeFalse();
    }

    [Test]
    public void SingleGoalFitsAtTenMiBAndOneExtraByteStaysPendingWhileLaterGoalsPass()
    {
        const int max = 10 * 1024 * 1024;
        var sizes = new List<int>();
        var context = WithCollector(body =>
        {
            sizes.Add(body.Length);
            return Status(200);
        });
        void Track(int length) => context.Track("goal", new Dictionary<string, object> { ["payload"] = new string('x', length) });
        context.SetAttribute("region", "São Paulo");
        Track(0);
        context.Publish();
        Track(max - sizes[0]);
        context.Publish();
        sizes[1].Should().Be(max);

        Track(max - sizes[0] + 1);
        context.Track("small", null!);
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(1);
        sizes.Should().HaveCount(3);
        sizes[2].Should().BeLessThan(1024);
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>();
        sizes.Should().HaveCount(3);
        context.PendingCount.Should().Be(1);
    }

    [Test]
    public void OversizedSharedMetadataSendsNothingAndRetainsAllEvents()
    {
        var context = WithCollector(_ => Status(200));
        context.SetAttribute("payload", new string('x', 10 * 1024 * 1024));
        context.Track("first", null!);
        context.Track("last", null!);
        FluentActions.Invoking(context.Publish).Should().Throw<InvalidOperationException>().WithMessage("*10 MiB*");
        context.PendingCount.Should().Be(2);
        _httpClient.Verify(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()), Times.Never);
    }

    [TestCase(0, 1)]
    [TestCase(1, 2)]
    public void TargetIncludesSharedAttributesAndArrayOverhead(int extra, int count)
    {
        const int target = 9 * 1024 * 1024;
        var sizes = new List<int>();
        var context = WithCollector(body =>
        {
            sizes.Add(body.Length);
            return Status(200);
        });
        void Pair(int length)
        {
            context.Track("first", new Dictionary<string, object> { ["payload"] = new string('x', length) });
            context.Track("last", null!);
            context.Publish();
        }
        context.SetAttribute("region", "São Paulo");
        Pair(0);
        Pair(target - sizes[0] + extra);
        sizes.Skip(1).Should().HaveCount(count);
        if (extra == 0) sizes[1].Should().Be(target);
        else sizes.Max().Should().BeLessThan(target);
        context.PendingCount.Should().Be(0);
    }

    [TestCase(500)]
    [TestCase(502)]
    [TestCase(503)]
    [TestCase(599)]
    [TestCase(408)]
    [TestCase(429)]
    public void ARetryableStatusKeepsTheEventsQueuedForTheNextPublish(int status)
    {
        _responses.Enqueue(() => Status(status));
        var context = CreateContext();
        context.GetTreatment("exp_test_ab");
        context.Track("purchase", null!);

        FluentActions.Invoking(() => context.Publish()).Should().Throw<InvalidOperationException>()
            .WithMessage("Publish failed: the collector did not accept the events.");
        context.PendingCount.Should().Be(2);
        PublishOutcomes().Should().Equal(EventType.Error);
        _events.Single(e => e.Type == EventType.Error).Data
            .Should().Be("Publish failed: the collector did not accept the events.");

        context.Publish();
        context.PendingCount.Should().Be(0);
        PublishOutcomes().Should().Equal(EventType.Error, EventType.Publish);
        _sent.Should().HaveCount(2);
        _sent[1].Exposures!.Select(x => x.Name).Should().Equal("exp_test_ab");
        _sent[1].Goals!.Select(g => g.Name).Should().Equal("purchase");
        _sent[1].Exposures.Should().Equal(_sent[0].Exposures, "the same exposure is sent again, once");
        _sent[1].Goals.Should().Equal(_sent[0].Goals);
        _httpClient.Verify(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()), Times.Exactly(2));
    }

    [TestCase(400)]
    [TestCase(401)]
    [TestCase(403)]
    [TestCase(404)]
    [TestCase(407)]
    [TestCase(409)]
    [TestCase(413)]
    [TestCase(422)]
    [TestCase(499)]
    public void ANonRetryableStatusKeepsTheEventsQueuedForTheNextPublish(int status)
    {
        _responses.Enqueue(() => Status(status));
        var context = CreateContext();
        context.GetTreatment("exp_test_ab");
        context.Track("purchase", null!);

        FluentActions.Invoking(() => context.Publish()).Should().Throw<InvalidOperationException>()
            .WithMessage("Publish failed: the collector did not accept the events.");
        context.PendingCount.Should().Be(2);
        PublishOutcomes().Should().Equal(EventType.Error);

        context.Publish();
        context.PendingCount.Should().Be(0);
        PublishOutcomes().Should().Equal(EventType.Error, EventType.Publish);
        _sent.Should().HaveCount(2);
        _sent[1].Exposures.Should().Equal(_sent[0].Exposures, "the same exposure is sent again, once");
        _sent[1].Goals.Should().Equal(_sent[0].Goals);
        _httpClient.Verify(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()), Times.Exactly(2));
    }

    [Test]
    public void ASuccessfulPublishClearsTheQueue()
    {
        var context = CreateContext();
        context.GetTreatment("exp_test_ab");
        context.Track("purchase", null!);

        context.Publish();
        context.PendingCount.Should().Be(0);
        PublishOutcomes().Should().Equal(EventType.Publish);
        context.Publish();
        context.Close();
        _httpClient.Verify(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()), Times.Once);
    }

    [Test]
    public void ATransportErrorKeepsTheEventsQueued()
    {
        _responses.Enqueue(() => throw new HttpRequestException("connection refused"));
        var context = CreateContext();
        context.Track("purchase", null!);

        FluentActions.Invoking(() => context.Publish()).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(1);
        PublishOutcomes().Should().Equal(EventType.Error);

        context.Publish();
        context.PendingCount.Should().Be(0);
        _sent.Select(e => e.Goals!.Single().Name).Should().Equal("purchase", "purchase");
    }

    [Test]
    public void ATimeoutKeepsTheEventsQueued()
    {
        _responses.Enqueue(() => throw new TaskCanceledException("timed out"));
        var context = CreateContext();
        context.Track("purchase", null!);

        FluentActions.Invoking(() => context.Publish()).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(1);
    }

    [Test]
    public void ASerializerFailureKeepsTheEventsForTheNextPublish()
    {
        var calls = 0;
        _serializer.Setup(x => x.Serialize(It.IsAny<PublishEvent>())).Returns<PublishEvent>(e =>
        {
            if (++calls == 1) throw new InvalidOperationException("cycle");
            _sent.Add(e);
            return new byte[] { (byte)'{', (byte)'}' };
        });
        var context = CreateContext();
        context.GetTreatment("exp_test_ab");
        context.Track("purchase", null!);

        FluentActions.Invoking(() => context.Publish()).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(2);
        PublishOutcomes().Should().Equal(EventType.Error);
        _httpClient.Verify(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()), Times.Never);

        context.Publish();
        context.PendingCount.Should().Be(0);
        PublishOutcomes().Should().Equal(EventType.Error, EventType.Publish);
        _sent.Should().ContainSingle();
        _sent[0].Exposures!.Select(x => x.Name).Should().Equal("exp_test_ab");
        _sent[0].Goals!.Select(g => g.Name).Should().Equal("purchase");
    }

    [Test]
    public void ASerializerReturningNullKeepsTheEventsForTheNextPublish()
    {
        var calls = 0;
        _serializer.Setup(x => x.Serialize(It.IsAny<PublishEvent>())).Returns<PublishEvent>(e =>
        {
            if (++calls == 1) return null!;
            _sent.Add(e);
            return new byte[] { (byte)'{', (byte)'}' };
        });
        var context = CreateContext();
        context.Track("purchase", null!);

        FluentActions.Invoking(() => context.Publish()).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(1);
        _httpClient.Verify(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()), Times.Never);

        context.Publish();
        context.PendingCount.Should().Be(0);
        _sent.Single().Goals!.Select(g => g.Name).Should().Equal("purchase");
    }

    // Events queued after a failed publish go out with the restored ones, after them.
    [Test]
    public void LaterEventsArePublishedAfterTheRestoredOnes()
    {
        _responses.Enqueue(() => Status(503));
        var context = CreateContext();
        context.Track("first", null!);
        FluentActions.Invoking(() => context.Publish()).Should().Throw<InvalidOperationException>();

        context.Track("second", null!);
        context.PendingCount.Should().Be(2);
        context.Publish();

        context.PendingCount.Should().Be(0);
        _sent[1].Goals!.Select(g => g.Name).Should().Equal("first", "second");
    }

    // Events queued while the failing PUT is in flight go after the restored batch, which keeps its
    // original order, as the Java and JavaScript SDKs (the batch is put back at the front).
    [TestCase(400)]
    [TestCase(503)]
    public void EventsQueuedDuringAFailedPublishGoAfterTheRestoredOnes(int status)
    {
        Context context = null!;
        _responses.Enqueue(() =>
        {
            context.GetTreatment("exp_test_abc");
            context.Track("during", null!);
            return Status(status);
        });
        context = CreateContext();
        context.GetTreatment("exp_test_ab");
        context.Track("first", null!);
        context.Track("second", null!);

        FluentActions.Invoking(() => context.Publish()).Should().Throw<InvalidOperationException>();
        context.PendingCount.Should().Be(5);

        context.Publish();
        context.PendingCount.Should().Be(0);
        _sent[1].Exposures!.Select(x => x.Name).Should().Equal("exp_test_ab", "exp_test_abc");
        _sent[1].Goals!.Select(g => g.Name).Should().Equal("first", "second", "during");
    }

    // The close keeps a failed batch too: the context stays open and a later close delivers it.
    [Test]
    public async Task AFailedCloseIsRetriedByTheNextClose()
    {
        _responses.Enqueue(() => Status(503));
        var context = CreateContext();
        context.Track("purchase", null!);

        await FluentActions.Awaiting(() => context.FinalizeAsync()).Should().ThrowAsync<InvalidOperationException>();
        context.IsFinalized.Should().BeFalse();
        context.PendingCount.Should().Be(1);

        await context.FinalizeAsync();
        context.IsFinalized.Should().BeTrue();
        context.PendingCount.Should().Be(0);
        _sent.Should().HaveCount(2);
        PublishOutcomes().Should().Equal(EventType.Error, EventType.Publish);
    }

    [Test]
    public async Task ANonRetryableFailureOnCloseLeavesTheContextOpen()
    {
        _responses.Enqueue(() => Status(400));
        var context = CreateContext();
        context.Track("purchase", null!);

        await FluentActions.Awaiting(() => context.FinalizeAsync()).Should().ThrowAsync<InvalidOperationException>();
        context.IsFinalized.Should().BeFalse();
        context.PendingCount.Should().Be(1);

        await context.FinalizeAsync();
        context.IsFinalized.Should().BeTrue();
        context.PendingCount.Should().Be(0);
        _sent.Should().HaveCount(2);
        PublishOutcomes().Should().Equal(EventType.Error, EventType.Publish);
    }

    // The README's pattern for keeping a block's own exception: dispose in the caller's finally and
    // catch the failure there (not await using, whose second disposal would replace it). The block's
    // exception surfaces, and the events stay queued on the open context.
    [Test]
    public async Task DisposingInFinallyKeepsTheBlocksExceptionAndTheEvents()
    {
        for (var i = 0; i < 3; i++) _responses.Enqueue(() => Status(401));
        var context = CreateContext();

        var act = async () =>
        {
            try
            {
                context.Track("purchase", null!);
                throw new ArgumentException("block");
            }
            finally
            {
                try { await context.DisposeAsync(); }
                catch (InvalidOperationException) { }
            }
        };

        await act.Should().ThrowExactlyAsync<ArgumentException>().WithMessage("block");
        context.IsClosed().Should().BeFalse();
        context.PendingCount.Should().Be(1);
        PublishOutcomes().Should().Equal(EventType.Error);
    }

    // The publish timer's flush keeps a failed batch: the next explicit publish sends it.
    [Test]
    [Timeout(20000)]
    public async Task ATimerFlushThatFailsKeepsTheEventsQueued()
    {
        var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _responses.Enqueue(() =>
        {
            failed.TrySetResult(true);
            return Status(500);
        });
        var factory = Mock.Of<IABsmartlyHttpClientFactory>(x => x.CreateClient() == _httpClient.Object);
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            factory, Mock.Of<IContextDataDeserializer>(), _serializer.Object);
        var logger = new Mock<IContextEventLogger>();
        // Set by the timer flush's outcome: Error when it raised the failure, Publish when it did not.
        var settled = new TaskCompletionSource<EventType>(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.Setup(x => x.HandleEvent(It.IsAny<IContext>(), It.IsAny<EventType>(), It.IsAny<object>()))
            .Callback<IContext, EventType, object>((_, t, _) =>
            {
                if (t is EventType.Error or EventType.Publish) settled.TrySetResult(t);
            });
        var config = new ContextConfig { PublishDelay = TimeSpan.FromMilliseconds(10) };
        config.SetUnit("session_id", "e791e240fcd3df7d238cfc285f475e8152fcc0ec");
        var context = Context.CreateWithData(config, _data, Clock.Fixed(1_620_000_000_000L),
            Mock.Of<IContextDataProvider>(), new DefaultContextPublisher(service), logger.Object,
            new DefaultVariableParser(), new AudienceMatcher(new DefaultAudienceDeserializer()), null);

        context.Track("purchase", null!);
        (await settled.Task).Should().Be(EventType.Error);
        failed.Task.IsCompleted.Should().BeTrue();
        context.PendingCount.Should().Be(1);

        await context.PublishAsync();
        context.PendingCount.Should().Be(0);
        _sent.Select(e => e.Goals!.Single().Name).Should().Equal("purchase", "purchase");
    }

    // A failed timer flush does not re-arm the timer: during an outage the context does not send a
    // PUT every PublishDelay; the next event or explicit publish carries the events.
    [Test]
    [Timeout(20000)]
    public async Task AFailedTimerFlushDoesNotReArmTheTimer()
    {
        _responses.Enqueue(() => Status(503));
        var factory = Mock.Of<IABsmartlyHttpClientFactory>(x => x.CreateClient() == _httpClient.Object);
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "test-api-key"),
            factory, Mock.Of<IContextDataDeserializer>(), _serializer.Object);
        var logger = new Mock<IContextEventLogger>();
        var errorLogged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        logger.Setup(x => x.HandleEvent(It.IsAny<IContext>(), EventType.Error, It.IsAny<object>()))
            .Callback(() => errorLogged.TrySetResult(true));
        var config = new ContextConfig { PublishDelay = TimeSpan.FromMilliseconds(10) };
        config.SetUnit("session_id", "e791e240fcd3df7d238cfc285f475e8152fcc0ec");
        var context = Context.CreateWithData(config, _data, Clock.Fixed(1_620_000_000_000L),
            Mock.Of<IContextDataProvider>(), new DefaultContextPublisher(service), logger.Object,
            new DefaultVariableParser(), new AudienceMatcher(new DefaultAudienceDeserializer()), null);

        context.Track("purchase", null!);
        await errorLogged.Task;
        await Task.Delay(300);

        _httpClient.Verify(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()), Times.Once);
        context.PendingCount.Should().Be(1);
    }
}
