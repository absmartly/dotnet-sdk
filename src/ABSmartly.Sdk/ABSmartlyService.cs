using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using ABSmartly.Extensions;
using ABSmartly.Internal;
using ABSmartly.Models;
using ABSmartly.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace ABSmartly;

public class ABSmartlyService : IABSmartlyServiceClient
{
    private readonly ABSmartlyServiceConfiguration _config;

    private readonly IContextDataDeserializer _dataDeserializer;
    private readonly IContextEventSerializer _eventSerializer;
    private readonly IABsmartlyHttpClientFactory _httpClientFactory;
    private readonly ILogger<ABSmartlyService> _logger;
    private readonly string _url;

    /// <summary>
    /// 1.3.0 constructor, kept for source and binary compatibility. The legacy factory is
    /// wrapped in an adapter.
    /// </summary>
    [Obsolete("Use the constructor taking an IABsmartlyHttpClientFactory instead.")]
    public ABSmartlyService(ABSmartlyServiceConfiguration config,
        IABSdkHttpClientFactory httpClientFactory,
        IContextDataDeserializer dataDeserializer,
        IContextEventSerializer eventSerializer,
        ILoggerFactory loggerFactory = null)
        : this(config, Services.LegacyHttpClientFactoryAdapter.Wrap(httpClientFactory), dataDeserializer,
            eventSerializer, loggerFactory)
    {
    }

    /// <summary>
    /// Kept so that passing an <see cref="Services.ABSdkHttpClientFactory"/> (which implements both
    /// factory interfaces) or a <c>null</c> factory binds without ambiguity, as it did in 1.3.0.
    /// </summary>
    [Obsolete("Use the constructor taking an IABsmartlyHttpClientFactory instead.")]
    public ABSmartlyService(ABSmartlyServiceConfiguration config,
        Services.ABSdkHttpClientFactory httpClientFactory,
        IContextDataDeserializer dataDeserializer,
        IContextEventSerializer eventSerializer,
        ILoggerFactory loggerFactory = null)
        : this(config, Services.LegacyHttpClientFactoryAdapter.Wrap(httpClientFactory), dataDeserializer,
            eventSerializer, loggerFactory)
    {
    }

    public ABSmartlyService(ABSmartlyServiceConfiguration config,
        IABsmartlyHttpClientFactory httpClientFactory,
        IContextDataDeserializer dataDeserializer,
        IContextEventSerializer eventSerializer,
        ILoggerFactory loggerFactory = null)
    {
        _config = config ??
                  throw new ArgumentNullException(nameof(config), $"{nameof(ABSmartlyService)} config is required");

        _httpClientFactory = httpClientFactory ??
                             throw new ArgumentNullException(nameof(httpClientFactory),
                                 "HTTP client factory is required");

        _dataDeserializer = dataDeserializer ??
                            throw new ArgumentNullException(nameof(dataDeserializer), "Data deserializer is required");
        _eventSerializer = eventSerializer ??
                           throw new ArgumentNullException(nameof(eventSerializer), "Event serializer is required");

        if (string.IsNullOrWhiteSpace(_config.Endpoint))
            throw new ArgumentNullException(nameof(_config.Endpoint), "Missing Endpoint configuration");

        if (string.IsNullOrWhiteSpace(_config.ApiKey))
            throw new ArgumentNullException(nameof(_config.ApiKey), "Missing APIKey configuration");

        if (string.IsNullOrWhiteSpace(_config.Application))
            throw new ArgumentNullException(nameof(_config.Application), "Missing Application configuration");

        if (string.IsNullOrWhiteSpace(_config.Environment))
            throw new ArgumentNullException(nameof(_config.Environment), "Missing Environment configuration");

        _logger = loggerFactory?.CreateLogger<ABSmartlyService>();

        // As the Java SDK: plain http:// is allowed (in-cluster collectors, sidecars,
        // local proxies) but warned about; any other scheme is a configuration error.
        // Transport protection for http:// is delegated to the deployment. This is a deliberate
        // owner decision; see "Security considerations" in the README.
        if (!_config.Endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (_config.Endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                _logger?.LogWarning(
                    "ABSmartly SDK endpoint is not using HTTPS. API keys will be transmitted in plaintext: {Endpoint}",
                    _config.Endpoint);
            else
                throw new ArgumentException("Endpoint must use http:// or https:// protocol: " + _config.Endpoint,
                    nameof(_config.Endpoint));
        }

        _url = config.Endpoint.TrimEnd('/') + "/context";
    }

    // As 1.3.0: a failed fetch is logged and returns null, so direct callers that check
    // for null keep working. The SDK's own context loading uses FetchContextDataAsync,
    // which surfaces the real error (it becomes the context's ReadyError).
    public async Task<ContextData> GetContextDataAsync()
    {
        try
        {
            return await FetchContextDataAsync().ConfigureUnboundContinuation();
        }
        catch (Exception)
        {
            return null;
        }
    }

    // A context created from it fails with this error as ReadyError, and Context.Refresh
    // rethrows it.
    internal async Task<ContextData> FetchContextDataAsync()
    {
        try
        {
            using var httpClient = _httpClientFactory.CreateClient();
            SetupDefaultHeaders(httpClient);
            httpClient.AddHeader("Accept-Encoding", ContentDecoding.AcceptEncoding);
            var uri =QueryHelpers.AddQueryString(_url, GetDefaultQueryParameters());
            using var response = await httpClient.GetAsync(uri).ConfigureUnboundContinuation();
            response.EnsureSuccessStatusCode();

            var responseStream = await response.Content.ReadAsStreamAsync().ConfigureUnboundContinuation();
            var decodedStream = await ContentDecoding.DecodeAsync(responseStream, response.Content.Headers.ContentEncoding)
                .ConfigureUnboundContinuation();
            using var decoder = ReferenceEquals(decodedStream, responseStream) ? null : decodedStream;
            var result = _dataDeserializer.Deserialize(decodedStream);

            if (result == null)
                throw new InvalidOperationException(
                    "Context data deserializer returned null - check logs for deserialization errors");

            return result;
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "Error fetching context data: {Message}", e.Message);
            throw;
        }
    }

    internal bool UsesDefaultSerializer => _eventSerializer.GetType() == typeof(DefaultContextEventSerializer);

    public async Task<bool> PublishAsync(PublishEvent publishEvent) =>
        await PublishCoreAsync(publishEvent, null, null).ConfigureUnboundContinuation() == PublishResult.Accepted;

    internal async Task<PublishResult> PublishCoreAsync(PublishEvent publishEvent, int? byteLimit,
        DefaultContextEventSerializer.BatchOptions batch)
    {
        try
        {
            using var httpClient = _httpClientFactory.CreateClient();
            SetupDefaultHeaders(httpClient);

            var serializedEvent = byteLimit == null
                ? _eventSerializer.Serialize(publishEvent)
                : ((DefaultContextEventSerializer)_eventSerializer).Serialize(publishEvent, byteLimit, batch);
            if (serializedEvent == null)
            {
                var message = "Event serializer returned null";
                _logger?.LogError(message);
                return PublishResult.Failed;
            }

            var content = new ByteArrayContent(serializedEvent);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var result = await httpClient.PutAsync(_url, content).ConfigureUnboundContinuation();

            if (!result.IsSuccessStatusCode)
            {
                _logger?.LogError("Publish event failed: HTTP {StatusCode} {ReasonPhrase}", (int)result.StatusCode, result.ReasonPhrase);
                return (int)result.StatusCode == 413 ? PublishResult.RejectedSize : PublishResult.Failed;
            }

            return PublishResult.Accepted;
        }
        catch (DefaultContextEventSerializer.LimitExceededException)
        {
            return PublishResult.TooLarge;
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "Error publishing event: {Message}", e.Message);
            return PublishResult.Failed;
        }
    }

    private void SetupDefaultHeaders(IABsmartlyHttpClient client)
    {
        client.AddHeader("X-API-Key", _config.ApiKey);
        client.AddHeader("X-Application", _config.Application);
        client.AddHeader("X-Environment", _config.Environment);
        client.AddHeader("X-Application-Version", ApplicationVersionHeader(_config.ApplicationVersion));
        client.AddHeader("X-Agent", SdkInfo.Agent);
    }

    // The collector binds X-Application-Version as a whole number (a Long) and rejects anything else
    // with HTTP 400, so only 1-18 ASCII digits (no sign, so no overflow) are sent; any other value,
    // such as "2.4.1", is sent as "0", as the Java SDK.
    internal static string ApplicationVersionHeader(string applicationVersion)
    {
        var version = applicationVersion?.Trim();
        if (string.IsNullOrEmpty(version) || version.Length > 18) return "0";

        foreach (var c in version)
        {
            if (c < '0' || c > '9') return "0";
        }

        return version;
    }

    private Dictionary<string, string> GetDefaultQueryParameters()
    {
        return new Dictionary<string, string>
        {
            ["application"] = _config.Application,
            ["environment"] = _config.Environment
        };
    }
}