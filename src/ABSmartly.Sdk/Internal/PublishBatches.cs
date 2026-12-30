using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ABSmartly.Extensions;
using ABSmartly.Models;
using ABSmartly.Services;

namespace ABSmartly.Internal;

internal enum PublishResult
{
    Accepted,
    Failed,
    TooLarge,
    RejectedSize
}

internal sealed class PublishBatches
{
    private const int TargetBytes = 9 * 1024 * 1024;
    private const int MaxBytes = 10 * 1024 * 1024;
    private const int TargetMessages = 9000;
    private const int MaxAttemptsAfter413 = 32;
    private readonly ABSmartlyService _service;
    private readonly List<PublishEvent> _delivered;
    private readonly long _flush;

    private int? _attemptsLeft;
    private int _rejected;
    internal InvalidOperationException Failure { get; private set; }

    internal PublishBatches(ABSmartlyService service, List<PublishEvent> delivered, long flush)
    {
        _service = service;
        _delivered = delivered;
        _flush = flush;
    }

    internal async Task<bool> PublishAsync(PublishEvent request)
    {
        var exposureCount = request.Exposures?.Length ?? 0;
        var total = exposureCount + (request.Goals?.Length ?? 0);
        var limit = Math.Max(1, TargetMessages / Math.Max(1, request.Units.Length));
        var remoteLimit = limit;
        var batchLimit = limit;
        var failed = false;
        var start = 0;

        while (start < total)
        {
            if (_attemptsLeft == 0) throw DefaultContextPublisher.PublishFailure();
            var count = Math.Min(batchLimit, total - start);
            var batch = count == total ? request : Slice(request, start, count);
            var result = await _service.PublishCoreAsync(batch, count == 1 ? MaxBytes : TargetBytes)
                .ConfigureUnboundContinuation();

            if (result == PublishResult.Failed) throw DefaultContextPublisher.PublishFailure();
            if (result != PublishResult.TooLarge) _attemptsLeft--;
            if (result == PublishResult.RejectedSize) _attemptsLeft ??= MaxAttemptsAfter413;
            if (result == PublishResult.Accepted)
            {
                _delivered.Add(batch);
                if (batch != request)
                {
                    if (batch.Exposures != null) Array.Clear(request.Exposures, start, batch.Exposures.Length);
                    if (batch.Goals != null) Array.Clear(request.Goals, Math.Max(0, start - exposureCount), batch.Goals.Length);
                }
                if (_rejected > 0) remoteLimit = limit;
                batchLimit = _rejected > 0 ? limit : Math.Min(remoteLimit, count * 2);
                _rejected = 0;
            }
            else if (count > 1)
            {
                batchLimit = (count + 1) / 2;
                if (result == PublishResult.RejectedSize) remoteLimit = batchLimit;
                continue;
            }
            else
            {
                Failure ??= result == PublishResult.TooLarge
                    ? new InvalidOperationException("Publish failed: a single event and its metadata exceed 10 MiB.")
                    : DefaultContextPublisher.PublishFailure();
                if (result == PublishResult.TooLarge && !failed && total > 1 && !MetadataFits(request)) return false;
                if (start < exposureCount) request.Exposures[start].LastSizeRejectionFlush = _flush;
                else request.Goals[start - exposureCount].LastSizeRejectionFlush = _flush;
                if (result == PublishResult.RejectedSize)
                {
                    if (++_rejected >= 2) throw Failure;
                    batchLimit = 1;
                }
                else
                {
                    batchLimit = remoteLimit;
                }
                failed = true;
            }
            start += count;
        }

        return !failed;
    }

    private static bool MetadataFits(PublishEvent request)
    {
        try
        {
            return new DefaultContextEventSerializer().Serialize(Slice(request, 0, 0), MaxBytes - 1) != null;
        }
        catch (DefaultContextEventSerializer.LimitExceededException)
        {
            return false;
        }
    }

    private static PublishEvent Slice(PublishEvent request, int start, int count)
    {
        var exposures = request.Exposures?.Length ?? 0;
        var take = Math.Min(count, Math.Max(0, exposures - start));
        var batch = new PublishEvent
        {
            Hashed = request.Hashed,
            Units = request.Units,
            PublishedAt = request.PublishedAt,
            Attributes = request.Attributes,
            SwitchbackWireAttributes = request.SwitchbackWireAttributes
        };
        if (take > 0)
        {
            batch.Exposures = new Exposure[take];
            Array.Copy(request.Exposures, start, batch.Exposures, 0, take);
        }
        if (count > take)
        {
            batch.Goals = new GoalAchievement[count - take];
            Array.Copy(request.Goals, Math.Max(0, start - exposures), batch.Goals, 0, count - take);
        }
        return batch;
    }
}
