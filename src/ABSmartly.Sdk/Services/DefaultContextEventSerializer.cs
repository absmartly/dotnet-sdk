using System;
using System.IO;
using System.Text.Json;
using ABSmartly.Internal;
using ABSmartly.Models;
using ABSmartly.Services.Json;
using Microsoft.Extensions.Logging;

namespace ABSmartly.Services;

public class DefaultContextEventSerializer : IContextEventSerializer
{
    private readonly ILogger<DefaultContextEventSerializer> _logger;

    public DefaultContextEventSerializer(ILoggerFactory loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<DefaultContextEventSerializer>();
    }

    public byte[] Serialize(PublishEvent publishEvent) => Serialize(publishEvent, null);

    internal byte[] Serialize(PublishEvent publishEvent, int? byteLimit)
    {
        try
        {
            var options = publishEvent is { SwitchbackWireAttributes: true }
                ? SwitchbackAttributePath.PublishOptions.Value
                : JsonOptionsProvider.Default.SerializerOptions;
            if (byteLimit == null) return JsonSerializer.SerializeToUtf8Bytes(publishEvent, options);

            using var stream = new LimitedStream(byteLimit.Value);
            JsonSerializer.Serialize(stream, publishEvent, options);
            return stream.ToArray();
        }
        catch (Exception e) when (e is not LimitExceededException)
        {
            _logger?.LogError("{Message}", e.Message);
            return null;
        }
    }

    internal sealed class LimitExceededException : Exception { }

    private sealed class LimitedStream : MemoryStream
    {
        private readonly int _limit;

        public LimitedStream(int limit) => _limit = limit;

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Length + count > _limit) throw new LimitExceededException();
            base.Write(buffer, offset, count);
        }
    }
}