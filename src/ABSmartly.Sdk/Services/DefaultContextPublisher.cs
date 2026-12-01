using System;
using System.Threading.Tasks;
using ABSmartly.Extensions;
using ABSmartly.Models;

namespace ABSmartly.Services;

public class DefaultContextPublisher : IContextPublisher
{
    private readonly IABSmartlyServiceClient _client;

    public DefaultContextPublisher(IABSmartlyServiceClient client)
    {
        _client = client;
    }

    public async Task PublishAsync(IContext context, PublishEvent publishEvent)
    {
        // Not bound to the caller's SynchronizationContext: a close blocked on the UI
        // thread waits for this publication, which must not need that thread to finish.
        var published = await _client.PublishAsync(publishEvent).ConfigureUnboundContinuation();
        // A failure a retry can fix (a transport error or timeout, HTTP 408, 429 or 5xx) is raised, so
        // the context keeps the events queued for the next publish, as the JavaScript and Java SDKs. A
        // request that would fail again (another 4xx, an event that could not be serialized) is only
        // logged, as in 1.3.0, so it cannot block later publishes or the close.
        if (!published && publishEvent.RetryableFailure)
            throw new InvalidOperationException("Publish failed: the collector did not accept the events.");
    }
}
