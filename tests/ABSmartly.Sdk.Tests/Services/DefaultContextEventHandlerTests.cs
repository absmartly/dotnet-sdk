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
        Mock.Get(_client).Setup(x => x.PublishAsync(_event)).ReturnsAsync(true);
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

    // 1.6.2: a client result of false (any undelivered publish) is raised, as the Java SDK, so the
    // context keeps the events; true never is.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task RaisesEveryUndeliveredPublish(bool published, bool raises)
    {
        var publishEvent = new PublishEvent();
        Mock.Get(_client).Setup(x => x.PublishAsync(publishEvent)).ReturnsAsync(published);
        var act = async () => await new DefaultContextPublisher(_client).PublishAsync(_context, publishEvent);

        if (raises)
            await act.Should().ThrowExactlyAsync<InvalidOperationException>()
                .WithMessage("Publish failed: the collector did not accept the events.");
        else
            await act.Should().NotThrowAsync();
    }
}
