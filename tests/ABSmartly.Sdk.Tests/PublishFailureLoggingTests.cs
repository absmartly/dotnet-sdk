using System.Net;
using ABSmartly.Models;
using ABSmartly.Services;
using Microsoft.Extensions.Logging;

namespace ABSmartly.Sdk.Tests;

// The README promises that a failed publish's cause reaches the configured ILoggerFactory: the HTTP
// status for a rejected PUT, and the exception message when the built-in serializer cannot write an
// event (no PUT is sent then). The Error event itself carries only a message string.
[TestFixture]
public class PublishFailureLoggingTests
{
    private sealed class CapturingProvider : ILoggerProvider
    {
        public readonly List<(LogLevel Level, string Message)> Entries = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }

        private sealed class Logger : ILogger
        {
            private readonly CapturingProvider _owner;
            public Logger(CapturingProvider owner) => _owner = owner;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (_owner.Entries) _owner.Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    // A cycle the serializer cannot write: an attribute value that refers to itself.
    private sealed class SelfReferencing
    {
        public SelfReferencing Self => this;
    }

    [Test]
    public async Task ARejectedPutLogsItsHttpStatus()
    {
        var provider = new CapturingProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(provider));
        var httpClient = new Mock<IABsmartlyHttpClient>();
        httpClient.Setup(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()))
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.Unauthorized) { ReasonPhrase = "Unauthorized" });
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "k"),
            Mock.Of<IABsmartlyHttpClientFactory>(x => x.CreateClient() == httpClient.Object),
            Mock.Of<IContextDataDeserializer>(), new DefaultContextEventSerializer(), loggerFactory);

        (await service.PublishAsync(new PublishEvent { Hashed = true, PublishedAt = 1 })).Should().BeFalse();

        provider.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("401"));
    }

    [Test]
    public async Task ASerializerFailureLogsTheExceptionMessageAndSendsNoPut()
    {
        var provider = new CapturingProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(provider));
        var httpClient = new Mock<IABsmartlyHttpClient>();
        var service = new ABSmartlyService(H.ServiceConfig("website", "https://localhost/v1", "dev", "k"),
            Mock.Of<IABsmartlyHttpClientFactory>(x => x.CreateClient() == httpClient.Object),
            Mock.Of<IContextDataDeserializer>(), new DefaultContextEventSerializer(loggerFactory), loggerFactory);
        var unwritable = new PublishEvent
        {
            Hashed = true,
            PublishedAt = 1,
            Attributes = new[] { new ABSmartly.Models.Attribute { Name = "loop", Value = new SelfReferencing(), SetAt = 1 } }
        };

        (await service.PublishAsync(unwritable)).Should().BeFalse();

        provider.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("cycle"),
            "the serializer logs the exception message");
        httpClient.Verify(x => x.PutAsync(It.IsAny<string>(), It.IsAny<HttpContent>()), Times.Never);
    }
}
