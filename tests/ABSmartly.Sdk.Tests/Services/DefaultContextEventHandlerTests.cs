using ABSmartly.Models;
using ABSmartly.Services;

namespace ABSmartly.Sdk.Tests.Services;

[TestFixture]
public class DefaultContextEventHandlerTests
{
    [SetUp]
    public void SetUp()
    {
        _event = Mock.Of<PublishEvent>();
        _client = Mock.Of<IABSmartlyServiceClient>();
        _handler = new DefaultContextEventHandler(_client);
        _context = Mock.Of<IContext>();
    }

    private PublishEvent _event = null!;
    private IABSmartlyServiceClient _client = null!;
    private DefaultContextEventHandler _handler = null!;
    private IContext _context = null!;

    [Test]
    public async Task TestCallsServiceClient()
    {
        await _handler.PublishAsync(_context, _event);

        Mock.Get(_client).Verify(x => x.PublishAsync(_event), Times.Once);
    }

    [Test]
    public async Task TestThrowsIfServiceClientThrows()
    {
        var exception = new Exception();
        Mock.Get(_client).Setup(x => x.PublishAsync(It.IsAny<PublishEvent>())).Throws(exception);
        var act = async () => await _handler.PublishAsync(_context, _event);

        await act.Should().ThrowExactlyAsync<Exception>();

        Mock.Get(_client).Verify(x => x.PublishAsync(_event), Times.Once);
    }

    // 1.6.1: a client result of false with a failure a retry can fix is raised; true never is, and a
    // false that a retry cannot fix is only logged by the client.
    [TestCase(false, true, true)]
    [TestCase(false, false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, false, false)]
    public async Task RaisesOnlyAFailureARetryCanFix(bool published, bool retryable, bool raises)
    {
        var publishEvent = new PublishEvent();
        Mock.Get(_client).Setup(x => x.PublishAsync(publishEvent)).Returns(() =>
        {
            publishEvent.RetryableFailure = retryable;
            return Task.FromResult(published);
        });
        var act = async () => await new DefaultContextPublisher(_client).PublishAsync(_context, publishEvent);

        if (raises)
            await act.Should().ThrowExactlyAsync<InvalidOperationException>()
                .WithMessage("Publish failed: the collector did not accept the events.");
        else
            await act.Should().NotThrowAsync();
    }
}
