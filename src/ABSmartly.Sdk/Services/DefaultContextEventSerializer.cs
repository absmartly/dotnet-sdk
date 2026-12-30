using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using ABSmartly.Internal;
using ABSmartly.Models;
using ABSmartly.Services.Json;
using Microsoft.Extensions.Logging;

namespace ABSmartly.Services;

public class DefaultContextEventSerializer : IContextEventSerializer
{
    private static readonly ConditionalWeakTable<IDictionary<string, object>, byte[]> GoalSnapshots = new();

    private readonly ILogger<DefaultContextEventSerializer> _logger;

    public DefaultContextEventSerializer(ILoggerFactory loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<DefaultContextEventSerializer>();
    }

    public byte[] Serialize(PublishEvent publishEvent) => Serialize(publishEvent, null, null);

    internal byte[] Serialize(PublishEvent publishEvent, int? byteLimit, BatchOptions batch)
    {
        try
        {
            if (byteLimit == null)
                return JsonSerializer.SerializeToUtf8Bytes(publishEvent, Options(publishEvent is { SwitchbackWireAttributes: true }));

            return Encode(publishEvent, batch.For(publishEvent), byteLimit.Value);
        }
        catch (Exception e) when (e is not LimitExceededException)
        {
            _logger?.LogError("{Message}", e.Message);
            return null;
        }
    }

    private static JsonSerializerOptions Options(bool switchback) =>
        switchback ? SwitchbackAttributePath.PublishOptions.Value : JsonOptionsProvider.Default.SerializerOptions;

    internal sealed class BatchOptions
    {
        private static readonly Lazy<JsonSerializerOptions> WithoutAttributes = new(() => Create(false, null));
        private ConditionalWeakTable<Models.Attribute, byte[]> _attributes;
        private JsonSerializerOptions _regular;
        private JsonSerializerOptions _switchback;

        internal JsonSerializerOptions For(PublishEvent request)
        {
            if (request.Attributes == null && !request.SwitchbackWireAttributes) return WithoutAttributes.Value;
            _attributes ??= new();
            if (request.SwitchbackWireAttributes) return _switchback ??= Create(true, _attributes);
            return _regular ??= Create(false, _attributes);
        }

        private static JsonSerializerOptions Create(bool switchback, ConditionalWeakTable<Models.Attribute, byte[]> attributes)
        {
            var options = Options(switchback);
            var batch = new JsonSerializerOptions(options);
            batch.Converters.Add(new SnapshotConverter<IDictionary<string, object>>(NestedOptions(options, 3), GoalSnapshots));
            if (attributes == null) return batch;

            var wire = switchback
                ? SwitchbackAttributePath.PublishOptionsFor(NestedOptions(SwitchbackAttributePath.WireOptions.Value, 2))
                : options;
            batch.Converters.Insert(0, new SnapshotConverter<Models.Attribute>(NestedOptions(wire, 2), attributes));
            return batch;
        }
    }

    private static JsonSerializerOptions NestedOptions(JsonSerializerOptions options, int enclosingDepth) =>
        new(options) { MaxDepth = (options.MaxDepth == 0 ? 64 : options.MaxDepth) - enclosingDepth };

    internal static void ReleaseSnapshots(GoalAchievement[] goals)
    {
        if (goals == null) return;
        foreach (var goal in goals)
            if (goal.Properties != null) GoalSnapshots.Remove(goal.Properties);
    }

    private sealed class SnapshotConverter<T>(JsonSerializerOptions nested, ConditionalWeakTable<T, byte[]> snapshots)
        : JsonConverter<T> where T : class
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            var bytes = snapshots.GetValue(value, Snapshot);
            if (bytes.Length == 0) throw new LimitExceededException();
            writer.WriteRawValue(bytes, skipInputValidation: true);
        }

        private byte[] Snapshot(T value)
        {
            try
            {
                return Encode(value, nested, PublishBatches.MaxBytes);
            }
            catch (LimitExceededException)
            {
                return Array.Empty<byte>();
            }
        }
    }

    internal sealed class LimitExceededException : Exception { }

    private static byte[] Encode<T>(T value, JsonSerializerOptions options, int limit)
    {
        var buffer = new LimitedBuffer(limit);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = options.Encoder, Indented = options.WriteIndented, MaxDepth = options.MaxDepth
        });
        JsonSerializer.Serialize(writer, value, options);
        return buffer.ToArray();
    }

    private sealed class LimitedBuffer(int limit) : IBufferWriter<byte>
    {
        private byte[] _buffer = Array.Empty<byte>();
        private int _written;

        public void Advance(int count)
        {
            if (count > limit - _written) throw new LimitExceededException();
            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            var required = checked(_written + Math.Max(1, sizeHint));
            if (required > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(required, Math.Min(_buffer.Length * 2, limit)));
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        internal byte[] ToArray() => _buffer.AsSpan(0, _written).ToArray();
    }
}