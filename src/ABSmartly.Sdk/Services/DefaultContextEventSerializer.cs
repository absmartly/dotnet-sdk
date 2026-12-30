using System;
using System.Collections.Generic;
using System.IO;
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
    private static readonly Lazy<JsonSerializerOptions> BatchOptions = new(() => WithSnapshots(false));
    private static readonly Lazy<JsonSerializerOptions> SwitchbackBatchOptions = new(() => WithSnapshots(true));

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
            var switchback = publishEvent is { SwitchbackWireAttributes: true };
            if (byteLimit == null)
                return JsonSerializer.SerializeToUtf8Bytes(publishEvent, Options(switchback));

            using var stream = new LimitedStream(byteLimit.Value);
            JsonSerializer.Serialize(stream, publishEvent, switchback ? SwitchbackBatchOptions.Value : BatchOptions.Value);
            return stream.ToArray();
        }
        catch (Exception e) when (e is not LimitExceededException)
        {
            _logger?.LogError("{Message}", e.Message);
            return null;
        }
    }

    private static JsonSerializerOptions Options(bool switchback) =>
        switchback ? SwitchbackAttributePath.PublishOptions.Value : JsonOptionsProvider.Default.SerializerOptions;

    private static JsonSerializerOptions WithSnapshots(bool switchback)
    {
        var options = Options(switchback);
        var batch = new JsonSerializerOptions(options);
        var attributes = switchback
            ? SwitchbackAttributePath.PublishOptionsFor(NestedOptions(SwitchbackAttributePath.WireOptions.Value, 1))
            : options;
        batch.Converters.Add(new SnapshotConverter<IDictionary<string, object>>(NestedOptions(options, 3)));
        batch.Converters.Add(new SnapshotConverter<Models.Attribute[]>(NestedOptions(attributes, 1)));
        return batch;
    }

    private static JsonSerializerOptions NestedOptions(JsonSerializerOptions options, int enclosingDepth) =>
        new(options) { MaxDepth = (options.MaxDepth == 0 ? 64 : options.MaxDepth) - enclosingDepth };

    internal static void ReleaseSnapshots(GoalAchievement[] goals)
    {
        if (goals == null) return;
        foreach (var goal in goals)
            if (goal.Properties != null) SnapshotConverter<IDictionary<string, object>>.Snapshots.Remove(goal.Properties);
    }

    private sealed class SnapshotConverter<T> : JsonConverter<T> where T : class
    {
        internal static readonly ConditionalWeakTable<T, byte[]> Snapshots = new();
        private readonly JsonSerializerOptions _options;

        internal SnapshotConverter(JsonSerializerOptions options) => _options = options;

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            var bytes = Snapshots.GetValue(value, Snapshot);
            if (bytes.Length == 0) throw new LimitExceededException();
            writer.WriteRawValue(bytes, skipInputValidation: true);
        }

        private byte[] Snapshot(T value)
        {
            using var stream = new LimitedStream(PublishBatches.MaxBytes);
            try
            {
                JsonSerializer.Serialize(stream, value, _options);
                return stream.ToArray();
            }
            catch (LimitExceededException)
            {
                return Array.Empty<byte>();
            }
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