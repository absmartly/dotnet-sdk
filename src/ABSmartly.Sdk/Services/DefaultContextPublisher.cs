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

    internal ABSmartlyService BatchService =>
        GetType() == typeof(DefaultContextPublisher) && _client is ABSmartlyService service &&
        service.GetType() == typeof(ABSmartlyService) && service.UsesDefaultSerializer ? service : null;

    internal static InvalidOperationException PublishFailure() =>
        new("Publish failed: the collector did not accept the events.");

    public async Task PublishAsync(IContext context, PublishEvent publishEvent)
    {
        // Not bound to the caller's SynchronizationContext: a close blocked on the UI
        // thread waits for this publication, which must not need that thread to finish.
        var published = await _client.PublishAsync(publishEvent).ConfigureUnboundContinuation();
        // Every undelivered publish (a transport error or timeout, any non-2xx status after the HTTP
        // retries, an event that could not be serialized) is raised, so the context keeps the events
        // queued for the next publish, as the Java and JavaScript SDKs.
        if (!published)
            throw PublishFailure();
    }
}
