using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ABSmartly.Concurrency;
using ABSmartly.EqualityComparison;
using ABSmartly.Extensions;
using ABSmartly.Internal;
using ABSmartly.Internal.Hashing;
using ABSmartly.Models;
using ABSmartly.Services;
using ABSmartly.Time;
using Microsoft.Extensions.Logging;
using Attribute = ABSmartly.Models.Attribute;

namespace ABSmartly;

public class Context : IContextV2, IDisposable, IAsyncDisposable
{
    private readonly List<GoalAchievement> _achievements = new();
    private readonly DictionaryLockableAdapter<string, VariantAssigner> _assigners;
    // Unit experiments, and switchbacks before their start or with an unservable grid, by name.
    private readonly Dictionary<string, Assignment> _assignmentCache = new();
    // Switchback period slots, by (name, period index). Kept apart from _assignmentCache so the
    // ordinary lookup keeps its string key, and no experiment name can match a period slot.
    private readonly Dictionary<(string, long), Assignment> _switchbackSlots = new();

    private readonly ListLockableAdapter<Attribute> _attributes;
    private readonly AudienceMatcher _audienceMatcher;
    private readonly Clock _clock;
    private readonly ReaderWriterLockSlim _contextLock = new(LockRecursionPolicy.SupportsRecursion);
    private readonly DictionaryLockableAdapter<string, int?> _customAssignments;

    private readonly ReaderWriterLockSlim _dataLock = new(LockRecursionPolicy.SupportsRecursion);
    private readonly IContextDataProvider _dataProvider;
    private readonly IContextPublisher _eventHandler;
    private readonly object _eventLock = new();
    private readonly IContextEventLogger _eventLogger;

    private readonly List<Exposure> _exposures = new();


    private readonly DictionaryLockableAdapter<string, byte[]> _hashedUnits;
    private readonly ILogger<Context> _logger;
    private readonly ConcurrentDictionary<string, int?> _overrides;
    private readonly int _publishDelay;
    private readonly int _refreshInterval;

    private readonly object _refreshTimerLock = new();
    private readonly object _timeoutLock = new();
    private readonly Dictionary<string, string> _units;
    // Unit types in the order they were set (units are never removed or replaced).
    private readonly List<string> _unitOrder = new();
    private readonly IVariableParser _variableParser;

    // application/environment from the service config, seen by audiences and rules but never
    // published (the collector adds both). Empty for contexts built with the public constructors.
    private static readonly IReadOnlyDictionary<string, object> EmptySystemAttributes =
        new Dictionary<string, object>(0);
    private IReadOnlyDictionary<string, object> _systemAttributes = EmptySystemAttributes;

    internal IReadOnlyDictionary<string, object> SystemAttributes
    {
        set => _systemAttributes = value ?? EmptySystemAttributes;
    }

    // The attributes the Collector adds to a published request when it has none of that name
    // (application, application_version, environment; ContextAPI.extractAttributes). A switchback
    // cluster path rooted at one of them reads it, as the Collector's replay does.
    private IReadOnlyDictionary<string, object> _collectorAttributes = EmptySystemAttributes;

    internal IReadOnlyDictionary<string, object> CollectorAttributes
    {
        set => _collectorAttributes = value ?? EmptySystemAttributes;
    }

    // Test seams, null in production (checked before the interlocked exchange, so they cost a plain
    // field read). Runs once between an assignment lookup and its exposure, to force a race there.
    internal Action AfterAssignmentLookup;

    // Test seam: runs once between a cache miss and the write lock, to force a concurrent rebuild.
    internal Action BeforeAssignmentRebuild;

    // Test seam: runs once inside SetAttribute's write lock, between the rewind decision and the
    // append, so a test can check that no serving read gets in between.
    internal Action InsideAttributeAppend;

    // Test seam: runs once after an assignment rebuild has read the installed data, before it
    // resolves the experiment's holdouts, to force a concurrent refresh there.
    internal Action AfterExperimentSnapshot;

    // Test seam: called (every time) after the read path re-resolves a cached assignment's rules.
    internal Action AfterRuleRevalidation;

    private volatile bool _closed;
    private int _closing;
    private readonly object _closeLock = new();
    private TaskCompletionSource<bool> _closeAttempt;
    // Set in the async flow of a close attempt's final flush only, so a publisher
    // that calls Close/FinalizeAsync from that flush can tell it is nested.
    private readonly AsyncLocal<bool> _inCloseFlush = new();
    // The context whose close attempt is notifying its event logger on this thread,
    // so a synchronous Close() from that callback is a no-op instead of a recursive
    // retry. Thread-scoped (unlike AsyncLocal, it does not flow to a thread the logger
    // dispatches to), so a Close() handed to another thread runs normally.
    [ThreadStatic] private static Context t_notifyingClose;
    // Publications handed to the publisher and not yet settled (guarded by _eventLock),
    // so a close can wait for them instead of sealing the context while one may still
    // fail and restore its events.
    private readonly List<Task> _inFlightPublishes = new();
    // The publications whose publisher callback the current async flow is running in,
    // so a close called back from a publisher does not wait for its own publication.
    private readonly AsyncLocal<PublishScope> _publishScope = new();
    // Guarded by _closeLock: an initial load being applied defers disposal of the
    // locks it uses until it has settled.
    private bool _settlingLoad;
    private bool _locksDisposePending;
    // Guarded by _closeLock: a Dispose that joined a close in progress without waiting
    // for it asks the close's owner to dispose the locks once the context is closed.
    private bool _disposeAfterClose;
    private bool _locksDisposed;

    private volatile ContextData _data;

    private volatile bool _failed;
    private volatile Exception _failedError;
    private Dictionary<string, ExperimentVariables> _index;
    private Dictionary<string, Dictionary<string, ContextCustomFieldValue>> _contextCustomFields;

    private DictionaryLockableAdapter<string, List<ExperimentVariables>> _indexVariables;
    // A holdout's own assignment per (holdout id, covered experiment's unit type), kept across
    // refreshes while the holdout's iteration is unchanged. Guarded by the context write lock;
    // created on the first holdout decision, so a context without holdouts allocates none.
    private Dictionary<(int, string), Assignment> _holdoutAssignments;
    // Each switchback experiment's cache slots (its period indices) under its current generation,
    // by experiment name. Guarded by the context write lock; empty without switchbacks.
    private readonly Dictionary<string, SwitchbackEpoch> _switchbackEpochs = new();
    private long _switchbackGenerationCounter;
    // Whether data with a switchback was ever installed; from then on attributes are serialized in
    // the wire form switchback lookups read (PublishEvent.SwitchbackWireAttributes). It stays set
    // after a refresh removes the switchbacks, since exposures they queued may still be pending,
    // and the wire form only writes a whole floating-point number as 3.0 instead of 3.
    private volatile bool _hasSwitchbacks;
    // For each attribute name a switchback slot that can publish an exposure read its cluster from,
    // the latest instant it read it (and so the latest exposedAt it can publish). Guarded by the
    // context write lock. See SetAttribute.
    private readonly Dictionary<string, long> _clusterRootReadAt = new(StringComparer.Ordinal);

    private volatile int _pendingCount;
    private long _publishSequence;
    private int _refreshing;
    private volatile int _attrsSeq;
    private volatile CancellationTokenSource _refreshTimer;

    private volatile CancellationTokenSource _timeout;

    // Completes (never faults) once the initial data load of a pending context has
    // settled as ready or failed. Null when the context was constructed with data.
    private TaskCompletionSource<bool> _readyTcs;
    private TaskCompletionSource<bool> _loadSettledTcs;

    #region Constructor & Initialization

    /// <summary>
    /// 1.3.0 constructor, kept for source and binary compatibility.
    /// </summary>
    [Obsolete("Use the constructor taking an IContextPublisher instead.")]
    public Context(ContextConfig config,
        ContextData data,
        Clock clock,
        IContextDataProvider dataProvider,
        IContextEventHandler eventHandler,
        IContextEventLogger eventLogger,
        IVariableParser variableParser,
        AudienceMatcher audienceMatcher,
        ILoggerFactory loggerFactory)
        : this(config, data, clock, dataProvider, LegacyContextEventHandlerAdapter.Wrap(eventHandler), eventLogger,
            variableParser, audienceMatcher, loggerFactory)
    {
    }

    public Context(ContextConfig config,
        ContextData data,
        Clock clock,
        IContextDataProvider dataProvider,
        IContextPublisher eventHandler,
        IContextEventLogger eventLogger,
        IVariableParser variableParser,
        AudienceMatcher audienceMatcher,
        ILoggerFactory loggerFactory)
        : this(config, clock, dataProvider, eventHandler, eventLogger, variableParser, audienceMatcher,
            loggerFactory)
    {
        SetInitialData(data, null);
    }

    // Installs the system attributes before the data, so a Ready event logger that reads a
    // treatment already sees them (an object initializer on a public constructor runs too late).
    internal static Context CreateWithData(ContextConfig config,
        ContextData data,
        Clock clock,
        IContextDataProvider dataProvider,
        IContextPublisher eventHandler,
        IContextEventLogger eventLogger,
        IVariableParser variableParser,
        AudienceMatcher audienceMatcher,
        ILoggerFactory loggerFactory,
        IReadOnlyDictionary<string, object> systemAttributes = null,
        IReadOnlyDictionary<string, object> collectorAttributes = null)
    {
        var context = new Context(config, clock, dataProvider, eventHandler, eventLogger, variableParser,
            audienceMatcher, loggerFactory)
        {
            SystemAttributes = systemAttributes,
            CollectorAttributes = collectorAttributes
        };
        context.SetInitialData(data, null);
        return context;
    }

    // Creates a context that is not ready until dataTask settles: the load runs in
    // the background, so calls made in the meantime see the not-ready state.
    internal static Context CreatePending(ContextConfig config,
        Task<ContextData> dataTask,
        Clock clock,
        IContextDataProvider dataProvider,
        IContextPublisher eventHandler,
        IContextEventLogger eventLogger,
        IVariableParser variableParser,
        AudienceMatcher audienceMatcher,
        ILoggerFactory loggerFactory,
        IReadOnlyDictionary<string, object> systemAttributes = null,
        IReadOnlyDictionary<string, object> collectorAttributes = null)
    {
        if (dataTask == null) throw new ArgumentNullException(nameof(dataTask));

        var context = new Context(config, clock, dataProvider, eventHandler, eventLogger, variableParser,
            audienceMatcher, loggerFactory)
        {
            SystemAttributes = systemAttributes,
            CollectorAttributes = collectorAttributes
        };
        context._readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        context._loadSettledTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = context.LoadAsync(dataTask);
        return context;
    }

    private Context(ContextConfig config,
        Clock clock,
        IContextDataProvider dataProvider,
        IContextPublisher eventHandler,
        IContextEventLogger eventLogger,
        IVariableParser variableParser,
        AudienceMatcher audienceMatcher,
        ILoggerFactory loggerFactory)
    {
        if (config == null) throw new ArgumentNullException(nameof(config), "Context configuration is required");

        _logger = loggerFactory?.CreateLogger<Context>();
        _clock = clock;
        _publishDelay = Convert.ToInt32(config.PublishDelay.TotalMilliseconds);
        _refreshInterval = Convert.ToInt32(config.RefreshInterval.TotalMilliseconds);
        _eventHandler = eventHandler;
        _eventLogger = config.ContextEventLogger ?? eventLogger;
        _dataProvider = dataProvider;
        _variableParser = variableParser;
        _audienceMatcher = audienceMatcher;

        _units = new Dictionary<string, string>();

        if (config.Units != null)
            SetUnits(config.Units);

        _assigners =
            new DictionaryLockableAdapter<string, VariantAssigner>(new LockableCollectionSlimLock(_contextLock),
                _units.Count);
        _hashedUnits =
            new DictionaryLockableAdapter<string, byte[]>(new LockableCollectionSlimLock(_contextLock), _units.Count);

        _attributes = new ListLockableAdapter<Attribute>(new LockableCollectionSlimLock(_contextLock));
        if (config.Attributes != null)
            SetAttributes(config.Attributes);

        _overrides = config.Overrides != null
            ? new ConcurrentDictionary<string, int?>(config.Overrides.Select(kv => new KeyValuePair<string, int?>(kv.Key, kv.Value)))
            : new ConcurrentDictionary<string, int?>();

        _customAssignments = config.CustomAssignments != null
            ? new DictionaryLockableAdapter<string, int?>(new LockableCollectionSlimLock(_contextLock),
                config.CustomAssignments)
            : new DictionaryLockableAdapter<string, int?>(new LockableCollectionSlimLock(_contextLock));
    }

    // Settles the initial load: ready with data, or failed. Readiness completes before
    // the Ready/Error event, so a callback may wait for it. A failed load keeps the
    // error that caused it as ReadyError; null data with no error is the legacy
    // "initialized with failed data" path.
    private void SetInitialData(ContextData data, Exception error)
    {
        if (error == null && data != null)
        {
            SetData(data);
            _readyTcs?.TrySetResult(true);
            try
            {
                LogEvent(EventType.Ready, data);
            }
            finally
            {
                if (_pendingCount > 0 && !IsDisposing()) SetTimeout();
            }
        }
        else if (error != null)
        {
            SetDataFailed(error);
            _readyTcs?.TrySetResult(true);
            _logger?.LogWarning(error, "Context data failed to load: {Message}", error.Message);
            LogError(error);
        }
        else
        {
            const string errorMessage = "Context initialized with failed data.";
            SetDataFailed();
            _readyTcs?.TrySetResult(true);
            _logger?.LogWarning(errorMessage);
            LogEvent(EventType.Error, errorMessage);
        }
    }

    private async Task LoadAsync(Task<ContextData> dataTask)
    {
        try
        {
            Exception loadError = null;
            ContextData data = null;
            try
            {
                data = await dataTask.ConfigureUnboundContinuation();
            }
            catch (Exception e)
            {
                loadError = e;
            }

            // Closed before the load settled: the context is sealed, so the late data
            // is dropped. During a close still in progress the data is applied, since
            // the close may fail and leave the context open.
            lock (_closeLock)
            {
                if (_closed) return;
                _settlingLoad = true;
            }

            try
            {
                SetInitialData(data, loadError);
            }
            catch (Exception e) when (!IsReady())
            {
                // A malformed payload must settle readiness as failed rather than hang.
                SetInitialData(null, e);
            }
            finally
            {
                bool disposeLocks;
                lock (_closeLock)
                {
                    _settlingLoad = false;
                    disposeLocks = _locksDisposePending;
                }

                if (disposeLocks) DisposeLocks();
            }
        }
        catch (Exception e)
        {
            // The load has already settled; only a Ready/Error event logger callback
            // gets here. Readiness is unaffected, but CreateContext/CreateContextAsync
            // rethrow it, as 1.3.0 did when the logger threw during creation.
            _logger?.LogError(e, "Error while settling the context data load");
            _readyTcs.TrySetResult(true);
            _loadSettledTcs.TrySetException(e);
            // CreatePendingContext callers never observe the settle signal; the error
            // must not surface as an UnobservedTaskException.
            _ = _loadSettledTcs.Task.Exception;
        }
        finally
        {
            _readyTcs.TrySetResult(true);
            _loadSettledTcs.TrySetResult(true);
        }
    }

    // The SDK's own default provider (exactly that type) fetches through a path that throws
    // the real cause of a failure. Any other provider, including a subclass of the default
    // one, which may reimplement GetContextDataAsync (for example to serve cached data),
    // is called through its public IContextDataProvider.GetContextDataAsync, as in 1.3.0.
    internal static Task<ContextData> FetchContextData(IContextDataProvider provider) =>
        provider != null && provider.GetType() == typeof(Services.DefaultContextDataProvider)
            ? ((Services.IThrowingContextDataProvider)provider).FetchContextDataAsync()
            : provider.GetContextDataAsync();

    // Waits until the load has settled and its Ready/Error event was logged, so a
    // caller that returns afterwards has observed that event (as the JavaScript SDK
    // logs "ready" before resolving ready()). Throws the exception of an event logger
    // that threw on that Ready/Error event, as context creation did in 1.3.0.
    internal async Task WaitUntilLoadSettledAsync()
    {
        var settled = _loadSettledTcs;
        if (settled != null) await settled.Task.ConfigureUnboundContinuation();
    }

    private bool IsDisposing() => _closed || _closing > 0;

    #endregion

    public int PendingCount => _pendingCount;


    public string[] Experiments
    {
        get
        {
            CheckReady(false);

            if (IsClosed()) return _data.Experiments.Select(x => x.Name).ToArray();

            _dataLock.EnterReadLock();
            try
            {
                return _data.Experiments.Select(x => x.Name).ToArray();
            }
            finally
            {
                _dataLock.ExitReadLock();
            }
        }
    }

    [Obsolete("Use the Experiments property instead.")]
    public string[] GetExperiments() => Experiments;

    public ContextData GetContextData()
    {
        CheckReady(true);

        try
        {
            _dataLock.EnterReadLock();
            return _data;
        }
        finally
        {
            _dataLock.ExitReadLock();
        }
    }


    // A suppressed (held-out) assignment publishes no exposure of its own; its holdouts publish
    // theirs. The holdouts fire even when the experiment's exposure throws (a throwing event
    // logger), since this assignment is already marked exposed and would never fire them again;
    // the first failure is rethrown once every holdout has fired.
    // deferred: the exposure was deferred past an earlier logger failure, so it is not queued
    // while the context is closing or closed (checked under the event lock, where close sets
    // _closing); it is left unexposed with its holdouts, so if that close fails and the context
    // stays open, the next read exposes them.
    //
    // A switchback exposure is stamped with the instant its slot read the cluster (SwitchbackState.
    // ServingReadAt). The Collector re-resolves the cluster from the published attributes at
    // exposedAt and analysis derives the period from it, so that instant reproduces exactly the
    // cluster and period that served the variant, even when a cluster attribute changed in the
    // same period after a peek or an earlier call read it. (java-sdk stamps the exposing call's own
    // clock reading instead; the difference is deliberate, as that reading can replay another
    // cluster. A change in the very millisecond of the read is the one remaining limit, see the
    // README.) A switchback resolution the Collector records nothing for (no linked unit, an
    // ineligible cluster, a pre-anchor or unservable draw) is marked exposed without an exposure.
    private void QueueExposure(Assignment assignment, bool deferred = false)
    {
        // Coverage can rebuild the exposure batch without changing the split decision. Share the
        // pin across those batches, including a reservation that may still be skipped by a close.
        var ruleUnitPin = assignment.RuleUnitPin;
        if (ruleUnitPin != null) Interlocked.Increment(ref ruleUnitPin.Reservations);
        try
        {
            if (Interlocked.CompareExchange(ref assignment.Exposed, 1, 0) == 0)
            {
                if (assignment.Switchback?.Silent == true) return;
                ExceptionDispatchInfo failure = null;
                try
                {
                    if (!assignment.Suppressed && !EnqueueExposure(assignment, assignment.Name, deferred)) return;
                }
                catch (Exception e)
                {
                    failure = ExceptionDispatchInfo.Capture(e);
                }

                // Once the experiment's own exposure is queued, its holdouts follow as on any read. (A
                // deferred winner is assigned, so it is never suppressed.)
                var holdoutFailure = TriggerHoldoutExposures(assignment);
                (failure ?? holdoutFailure)?.Throw();
            }
        }
        finally
        {
            if (ruleUnitPin != null) Interlocked.Decrement(ref ruleUnitPin.Reservations);
        }
    }

    // Fires the holdout decisions pinned when the assignment was resolved, in holdout id order,
    // each once per (holdout, unit type): a refresh after the decision cannot publish a holdout
    // exposure from another iteration. A null entry (the unit was missing) fires nothing.
    private ExceptionDispatchInfo TriggerHoldoutExposures(Assignment assignment, bool deferred = false)
    {
        var holdoutAssignments = assignment.HoldoutAssignments;
        if (holdoutAssignments == null) return null;

        // Named from the holdout definition this assignment pinned, as JS (`holdouts[i].data.name`).
        var holdouts = assignment.Holdouts;
        ExceptionDispatchInfo failure = null;
        for (var i = 0; i < holdoutAssignments.Length; i++)
        {
            var holdoutAssignment = holdoutAssignments[i];
            if (holdoutAssignment == null ||
                Interlocked.CompareExchange(ref holdoutAssignment.Exposed, 1, 0) != 0) continue;

            try
            {
                EnqueueExposure(holdoutAssignment, holdouts[i].Name, deferred);
            }
            catch (Exception e)
            {
                failure ??= ExceptionDispatchInfo.Capture(e);
            }
        }

        return failure;
    }

    // False when it was not queued (the assignment is then left unexposed): never on a closed
    // context, which has flushed for good (an event logger can close it during a read), and, for
    // an exposure deferred past an earlier logger failure, not while a close is in progress either.
    // A switchback exposure carries its slot's cluster-read instant and serving units (see
    // QueueExposure).
    private bool EnqueueExposure(Assignment assignment, string name, bool deferred)
    {
        var switchback = assignment.Switchback;
        var exposure = new Exposure
        {
            Id = assignment.Id,
            Name = name,
            Unit = assignment.UnitType,
            Variant = assignment.Variant,
            ExposedAt = switchback?.ServingReadAt ?? _clock.Millis(),
            Assigned = assignment.Assigned,
            Eligible = assignment.Eligible,
            Overridden = assignment.Overridden,
            FullOn = assignment.FullOn,
            Custom = assignment.Custom,
            AudienceMismatch = assignment.AudienceMismatch,
            RuleOverride = assignment.RuleOverride,
            ServingUnitCount = switchback?.ServingUnitCount ?? 0,
            LinkedUnitTypes = switchback?.LinkedUnitTypes
        };

        lock (_eventLock)
        {
            if (_closed || deferred && _closing > 0)
            {
                // Not sent: a close that fails leaves the context open, and a later read exposes it.
                Interlocked.Exchange(ref assignment.Exposed, 0);
                return false;
            }
            Interlocked.Increment(ref _pendingCount);
            _exposures.Add(exposure);
            if (assignment.RuleUnitPin != null) Volatile.Write(ref assignment.RuleUnitPin.Queued, 1);
        }

        try
        {
            LogEvent(EventType.Exposure, exposure);
        }
        finally
        {
            // The exposure is already queued, so a throwing logger must not leave it unflushed.
            SetTimeout();
        }

        return true;
    }


    private async Task Flush()
    {
        var outcome = await FlushCore().ConfigureUnboundContinuation();
        ReportFlush(outcome);
    }

    private readonly struct FlushOutcome
    {
        public FlushOutcome(PublishEvent[] delivered, Exception error)
        {
            Delivered = delivered;
            Error = error;
        }

        public PublishEvent[] Delivered { get; }
        public Exception Error { get; }
    }

    // Publishes the pending events without notifying the event logger, so a caller
    // (CloseAsync) can settle its own state before observers run.
    //
    // As the Java SDK and 1.3.0, the batch is detached from the queue (and PendingCount
    // reset to 0) under _eventLock before the publisher is called, and no lock is held
    // across the publisher callback: a publisher that calls PublishAsync/FinalizeAsync
    // on this context re-enters without deadlocking, and concurrent flushes each
    // publish a disjoint batch. On failure the batch is put back at the front of the
    // queue and PendingCount restored, so the events stay retryable.
    private async Task<FlushOutcome> FlushCore()
    {
        ClearTimeout();

        if (_failed)
        {
            try
            {
                Monitor.Enter(_eventLock);

                _exposures.Clear();
                _achievements.Clear();
                Interlocked.Exchange(ref _pendingCount, 0);
            }
            finally
            {
                Monitor.Exit(_eventLock);
            }

            return default;
        }

        if (_pendingCount <= 0) return default;

        Exposure[] exposures = null;
        GoalAchievement[] achievements = null;
        TaskCompletionSource<bool> inFlight = null;
        int eventCount;

        try
        {
            Monitor.Enter(_eventLock);

            // While a close is in progress only its own flush takes the batch: a flush that
            // detached it after the close looked for outstanding publications could fail
            // after the context is sealed and strand its events. The close publishes them.
            eventCount = _closing > 0 && !_inCloseFlush.Value ? 0 : _pendingCount;
            if (eventCount > 0)
            {
                if (_exposures.Count > 0)
                {
                    exposures = _exposures.ToArray();
                    _exposures.Clear();
                }

                if (_achievements.Count > 0)
                {
                    achievements = _achievements.ToArray();
                    _achievements.Clear();
                }

                Interlocked.Exchange(ref _pendingCount, 0);

                inFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _inFlightPublishes.Add(inFlight.Task);
            }
        }
        finally
        {
            Monitor.Exit(_eventLock);
        }

        if (eventCount <= 0) return default;

        (int UnitCount, Exposure[] Exposures, GoalAchievement[] Goals)[] requests = null;
        var delivered = new List<PublishEvent>();
        try
        {
            try
            {
                // Read once per flush: every request carries a prefix of the same units. A uid never
                // changes once set, so the cached hashes are those of this snapshot.
                KeyValuePair<string, string>[] unitUids;
                _contextLock.EnterReadLock();
                try { unitUids = _unitOrder.Select(type => new KeyValuePair<string, string>(type, _units[type])).ToArray(); }
                finally { _contextLock.ExitReadLock(); }
                var units = unitUids.Select(kv => new Unit
                {
                    Type = kv.Key,
                    Uid = Encoding.ASCII.GetString(GetUnitHash(kv.Key, kv.Value))
                }).ToArray();
                var publishedAt = PublishedAt(exposures, achievements);
                var flush = Interlocked.Increment(ref _publishSequence);
                requests = SplitForPublish(exposures, achievements, units, flush);

                _publishScope.Value = new PublishScope(inFlight.Task, _publishScope.Value);
                var service = (_eventHandler as DefaultContextPublisher)?.BatchService;
                var batches = service == null ? null : new PublishBatches(service, delivered, flush);
                for (var i = 0; i < requests.Length; i++)
                {
                    var request = requests[i];
                    var publishEvent = new PublishEvent
                    {
                        Hashed = true,
                        PublishedAt = publishedAt,
                        Units = request.UnitCount < 0 ? units : units.Take(request.UnitCount).ToArray(),
                        // Attributes are read per request: the Collector replays them by setAt, so a
                        // later attribute cannot change an earlier exposure's replay (units can).
                        Attributes = _attributes.Count == 0 ? null : _attributes.ToArray(),
                        SwitchbackWireAttributes = _hasSwitchbacks,
                        Exposures = request.Exposures,
                        Goals = request.Goals
                    };

                    if (batches != null)
                    {
                        if (!await batches.PublishAsync(publishEvent).ConfigureUnboundContinuation()) continue;
                    }
                    else
                    {
                        var publishTask = _eventHandler.PublishAsync(this, publishEvent) ??
                                          throw new InvalidOperationException("Context publisher returned no task.");
                        await publishTask.ConfigureUnboundContinuation();
                        delivered.Add(publishEvent);
                    }
                    requests[i] = default;
                }

                if (batches?.Failure != null) throw batches.Failure;
                return new FlushOutcome(delivered.ToArray(), null);
            }
            catch (Exception e)
            {
                // Null requests: the failure came before the first one, so the whole batch goes back.
                var restoredExposures = requests == null ? exposures
                    : requests.SelectMany(r => r.Exposures ?? Array.Empty<Exposure>()).Where(x => x != null).ToArray();
                var restoredGoals = requests == null ? achievements
                    : requests.SelectMany(r => r.Goals ?? Array.Empty<GoalAchievement>()).Where(g => g != null).ToArray();
                try
                {
                    Monitor.Enter(_eventLock);

                    if (restoredExposures?.Length > 0) _exposures.InsertRange(0, restoredExposures);
                    if (restoredGoals?.Length > 0) _achievements.InsertRange(0, restoredGoals);
                    Interlocked.Add(ref _pendingCount, (restoredExposures?.Length ?? 0) + (restoredGoals?.Length ?? 0));
                }
                finally
                {
                    Monitor.Exit(_eventLock);
                }

                return new FlushOutcome(delivered.ToArray(), e);
            }
        }
        finally
        {
            // Settled only after a failed batch is restored, so a close waiting for this
            // publication sees the restored events and can retry them.
            lock (_eventLock) _inFlightPublishes.Remove(inFlight.Task);
            inFlight.TrySetResult(true);
        }
    }

    // The Collector rejects a request with an exposure or goal later than publishedAt. A switchback
    // exposure keeps the instant its cluster was read, which a clock moved back since can put after
    // the current reading, and a split request that failed is retried without the exposures already
    // delivered, so with switchbacks installed publishedAt is never earlier than the batch's latest
    // exposure or goal. Without them it is the clock reading, as before.
    private long PublishedAt(Exposure[] exposures, GoalAchievement[] goals)
    {
        var publishedAt = _clock.Millis();
        if (!_hasSwitchbacks) return publishedAt;
        if (exposures != null)
            foreach (var exposure in exposures)
                if (exposure.ExposedAt > publishedAt) publishedAt = exposure.ExposedAt;
        if (goals != null)
            foreach (var goal in goals)
                if (goal.AchievedAt > publishedAt) publishedAt = goal.AchievedAt;
        return publishedAt;
    }

    private (int UnitCount, Exposure[] Exposures, GoalAchievement[] Goals)[] SplitForPublish(
        Exposure[] exposures, GoalAchievement[] goals, Unit[] units, long currentFlush)
    {
        if (exposures?.Any(e => e.LastSizeRejectionFlush > 0) != true &&
            goals?.Any(g => g.LastSizeRejectionFlush > 0) != true)
            return SplitByServingUnits(exposures, goals, units);

        exposures ??= Array.Empty<Exposure>();
        goals ??= Array.Empty<GoalAchievement>();
        var oldest = exposures.Select(e => e.LastSizeRejectionFlush).Concat(goals.Select(g => g.LastSizeRejectionFlush))
            .Where(flush => flush > 0).Min();
        Exposure overdueExposure = null;
        GoalAchievement overdueGoal = null;
        if (oldest < currentFlush - 1)
        {
            var fresh = exposures.Any(e => e.LastSizeRejectionFlush == 0) || goals.Any(g => g.LastSizeRejectionFlush == 0);
            var firstExposure = exposures.FirstOrDefault(e => e.LastSizeRejectionFlush == oldest);
            if (firstExposure == null && (fresh || exposures.Length > 0))
                overdueGoal = goals.First(g => g.LastSizeRejectionFlush == oldest);
            else if (fresh || exposures.Any(e => HasLateLinkedUnit(e, units)))
                overdueExposure = firstExposure;
        }

        var byExposure = exposures.OrderBy(e => e.LastSizeRejectionFlush)
            .ToLookup(e => ReferenceEquals(e, overdueExposure) ? -1 : Math.Sign(e.LastSizeRejectionFlush));
        var byGoal = goals.OrderBy(g => g.LastSizeRejectionFlush)
            .ToLookup(g => ReferenceEquals(g, overdueGoal) ? -1 : Math.Sign(g.LastSizeRejectionFlush));
        var priorities = byExposure.Select(g => g.Key).Union(byGoal.Select(g => g.Key)).OrderBy(n => n);
        return priorities.SelectMany(priority => SplitByServingUnits(
            byExposure.Contains(priority) ? byExposure[priority].ToArray() : null,
            byGoal.Contains(priority) ? byGoal[priority].ToArray() : null, units)).ToArray();
    }

    // The Collector replays a switchback exposure's cluster from the request's units. A switchback
    // exposure served before more units were set is therefore sent in its own request carrying only
    // the units present when its cluster was read (they were set in that order), so a unit linked
    // later cannot add a disagreeing cluster value. Everything else, and every batch without such an
    // exposure, goes in one request with every unit, exactly as before.
    // UnitCount -1: every unit.
    private (int UnitCount, Exposure[] Exposures, GoalAchievement[] Goals)[] SplitByServingUnits(Exposure[] exposures, GoalAchievement[] goals, Unit[] units)
    {
        if (exposures == null || !exposures.Any(e => HasLateLinkedUnit(e, units)))
            return new[] { (-1, exposures, goals) };

        var requests = new List<(int UnitCount, Exposure[] Exposures, GoalAchievement[] Goals)>();
        foreach (var group in exposures.Where(e => HasLateLinkedUnit(e, units)).GroupBy(e => e.ServingUnitCount).OrderBy(g => g.Key))
            requests.Add((group.Key, group.ToArray(), null));

        var rest = exposures.Where(e => !HasLateLinkedUnit(e, units)).ToArray();
        if (rest.Length > 0 || goals != null) requests.Add((-1, rest.Length > 0 ? rest : null, goals));
        return requests.ToArray();
    }

    private static bool HasLateLinkedUnit(Exposure exposure, Unit[] units)
    {
        if (exposure.ServingUnitCount <= 0 || exposure.LinkedUnitTypes == null) return false;
        for (var i = exposure.ServingUnitCount; i < units.Length; i++)
            if (Array.IndexOf(exposure.LinkedUnitTypes, units[i].Type) >= 0) return true;
        return false;
    }

    private sealed class PublishScope
    {
        public PublishScope(Task publication, PublishScope parent)
        {
            Publication = publication;
            Parent = parent;
        }

        public Task Publication { get; }
        public PublishScope Parent { get; }
    }

    // Waits until every publication already handed to the publisher has settled, except
    // those whose publisher callback is the caller (a publisher that closes this context
    // cannot wait for its own publication without deadlocking).
    private async Task WaitForOutstandingPublishes()
    {
        while (true)
        {
            Task[] outstanding;
            lock (_eventLock)
            {
                outstanding = _inFlightPublishes.Where(t => !IsOwnPublication(t)).ToArray();
            }

            if (outstanding.Length == 0) return;

            await Task.WhenAll(outstanding).ConfigureUnboundContinuation();
        }
    }

    private bool HasOwnOutstandingPublication()
    {
        if (_publishScope.Value == null) return false;

        lock (_eventLock)
        {
            return _inFlightPublishes.Any(IsOwnPublication);
        }
    }

    // A synchronous Close()/Dispose() blocks the calling thread. Waiting there for a
    // publication that resumes on this thread's SynchronizationContext (a UI thread, or
    // classic ASP.NET) would deadlock, so it waits only when the thread has none; use
    // FinalizeAsync/DisposeAsync to wait on such threads.
    private static bool CanBlockOnOutstandingPublishes()
    {
        var context = SynchronizationContext.Current;
        return (context == null || context.GetType() == typeof(SynchronizationContext)) &&
               TaskScheduler.Current == TaskScheduler.Default;
    }

    private bool IsOwnPublication(Task publication)
    {
        for (var scope = _publishScope.Value; scope != null; scope = scope.Parent)
        {
            if (ReferenceEquals(scope.Publication, publication)) return true;
        }

        return false;
    }

    // Notifies the event logger of a flush outcome, then rethrows a publish error.
    // A throwing logger cannot turn a delivered publish into a failure (or mask the
    // publish error), as the Java SDK.
    private void ReportFlush(FlushOutcome outcome)
    {
        LogPublishes(outcome);
        if (outcome.Error != null)
        {
            _logger?.LogError(outcome.Error, "{Publish}", EventType.Publish);
            LogEventSafely(EventType.Error, outcome.Error.Message);
            ExceptionDispatchInfo.Capture(outcome.Error).Throw();
        }

    }

    private void LogPublishes(FlushOutcome outcome)
    {
        if (outcome.Delivered == null) return;
        foreach (var published in outcome.Delivered) LogEventSafely(EventType.Publish, published);
    }

    private byte[] GetUnitHash(string unitType, string unitUid)
    {
        return _hashedUnits.ConcurrentGetOrAdd(unitType, _ => Md5.HashToUtf8Bytes(unitUid));
    }

    // The attribute map audience filters evaluate against: system values (application,
    // environment) first, then user-set attributes overlaid on top, so a user-set value
    // always wins, including one set after an assignment was cached (SetAttribute bumps
    // _attrsSeq, which invalidates it). System attributes are not published; the collector
    // attaches them server-side.
    // A switchback's rules and audience see the application and environment its context was created
    // with (the collector attributes, the values its requests carry), so they agree with its cluster
    // lookup.
    private Dictionary<string, object> BuildAttributesDictionary(bool switchback = false)
    {
        var attrs = new Dictionary<string, object>(_systemAttributes.Count + _attributes.Count);
        foreach (var systemAttribute in _systemAttributes)
        {
            attrs[systemAttribute.Key] = systemAttribute.Value;
        }
        if (switchback)
        {
            foreach (var key in SwitchbackRuleRoots)
                if (_collectorAttributes.TryGetValue(key, out var configured)) attrs[key] = configured;
        }
        foreach (var attribute in _attributes)
        {
            attrs[attribute.Name] = attribute.Value;
        }
        return attrs;
    }

    private bool? EvaluateAudience(string audience, bool switchback = false)
    {
        if (string.IsNullOrEmpty(audience))
        {
            return null;
        }

        var attrs = BuildAttributesDictionary(switchback);
        return _audienceMatcher.Evaluate(audience, attrs);
    }

    private bool AudienceMatches(Experiment experiment, Assignment assignment, int attrsSeq)
    {
        // A rule-won or held-out assignment never consulted the audience, so an audience change
        // cannot make it stale; nor did a switchback without an eligible cluster.
        if (assignment.RuleOverride || assignment.Suppressed || !SwitchbackConsultedRules(assignment)) return true;

        if (!string.IsNullOrEmpty(experiment.Audience) && attrsSeq > assignment.AttrsSeq)
        {
            var match = EvaluateAudience(experiment.Audience, IsSwitchback(experiment));
            var newAudienceMismatch = match != null ? !match.Value : false;
            if (newAudienceMismatch != assignment.AudienceMismatch)
            {
                return false;
            }
        }
        return true;
    }

    // Does not write any cache: a changed rule outcome is reported as stale for the write path to
    // rebuild. Rules are re-resolved only when they changed (a refresh) or an attribute was set
    // since the assignment was last validated.
    private bool RuleMatches(ExperimentVariables experiment, Assignment assignment, int attrsSeq, bool rulesChanged)
    {
        if (!rulesChanged && attrsSeq <= assignment.AttrsSeq) return true;
        // The Collector evaluates a switchback's rules only for an eligible cluster, so a rule change
        // cannot make a switchback without one stale.
        if (!SwitchbackConsultedRules(assignment)) return true;

        // An exposed split resolved without its unit keeps resolving as if the unit were still
        // missing, so a unit set afterwards cannot switch the variant the user already saw.
        var unitPinnedMissing = assignment.RuleUnitPin?.IsPinned == true;
        // A switchback's split rule randomizes over the serving unit it resolved.
        var rule = ResolveRule(experiment, assignment.Switchback != null ? assignment.UnitType : experiment.Data.UnitType,
            unitPinnedMissing, false);
        if (AfterRuleRevalidation != null) AfterRuleRevalidation();
        int? cachedRuleVariant = assignment.RuleOverride ? assignment.Variant : null;
        if (rule?.Variant != cachedRuleVariant) return false;

        // Same variant, but now resolved by a split without its unit (or no longer so): stale, so
        // the write path rebuilds an unexposed assignment (letting SetUnit evict and re-randomize
        // it later) and updates an exposed one in place (see ReuseExposedRuleAssignment).
        return (rule?.MissingUnit ?? false) == assignment.RuleMissingUnit;
    }

    private readonly struct RuleResolution
    {
        public RuleResolution(int variant, bool missingUnit)
        {
            Variant = variant;
            MissingUnit = missingUnit;
        }

        public int Variant { get; }
        public bool MissingUnit { get; }
    }

    // Resolves the experiment's assignment rules to a variant, or null when no rule applies. As the
    // JavaScript and Java SDKs, the first matching rule decides: an assign variant out of range, or
    // a split without one percentage per variant, falls back to normal assignment without trying
    // later rules. A split is hashed with the experiment's own seed; with no unit to hash it gives
    // the experiment's no-unit result (the full-on variant, or 0) and is flagged MissingUnit.
    // Called with the context lock held. cacheAssigner is false on the read path, where the
    // hashed-unit and assigner caches must not be written (that would need the write lock).
    private RuleResolution? ResolveRule(ExperimentVariables experiment, string unitType, bool unitPinnedMissing,
        bool cacheAssigner)
    {
        if (experiment.AssignmentRules == null || _audienceMatcher == null) return null;

        var data = experiment.Data;
        var switchback = IsSwitchback(data);
        var action = _audienceMatcher.EvaluateRules(experiment.AssignmentRules,
            switchback ? SwitchbackEnvironmentName : EnvironmentName,
            BuildAttributesDictionary(switchback), data.Name, _logger);
        if (action == null) return null;

        var variantCount = data.Variants?.Length ?? 0;
        if (!action.IsSplit)
            return action.Variant >= 0 && action.Variant < variantCount
                ? new RuleResolution(action.Variant, false)
                : null;

        var split = action.Split;
        if (split.Length != variantCount) return null;

        var uid = unitType != null && !unitPinnedMissing && _units.TryGetValue(unitType, out var u) ? u : null;
        if (uid == null) return new RuleResolution(data.FullOnVariant, true);

        VariantAssigner assigner;
        if (cacheAssigner)
            assigner = GetVariantAssigner(unitType, GetUnitHash(unitType, uid));
        else if (!_assigners.TryGetValue(unitType, out assigner))
            assigner = new VariantAssigner(_hashedUnits.TryGetValue(unitType, out var hash)
                ? hash
                : Md5.HashToUtf8Bytes(uid));

        return new RuleResolution(assigner.Assign(split, data.SeedHi, data.SeedLo), false);
    }

    // Write lock held. Keeps an exposed rule decision with the same variant, so it is not
    // published twice; never a retired one (Exposed 2), which its holders must re-resolve.
    private static Assignment ReuseExposedRuleAssignment(ExperimentVariables experiment, Assignment previous,
        Assignment fresh)
    {
        if (previous == null || experiment == null || !fresh.RuleOverride || !previous.RuleOverride ||
            previous.Overridden || previous.Variant != fresh.Variant || Volatile.Read(ref previous.Exposed) != 1 ||
            !ExperimentMatches(experiment.Data, previous) || !HoldoutSetMatches(fresh.Holdouts, previous.Holdouts))
            return null;

        previous.RuleKey = fresh.RuleKey;
        previous.RuleMissingUnit = fresh.RuleMissingUnit;
        previous.RuleUnitPin = fresh.RuleUnitPin;
        if (previous.RuleUnitPin != null) Volatile.Write(ref previous.RuleUnitPin.Queued, 1);
        previous.AttrsSeq = fresh.AttrsSeq;
        return previous;
    }

    // A switchback serves under the unit its clusters select, so its unit identity (the cluster map,
    // or unitType on the legacy path) is part of its generation (SameSwitchbackIdentity).
    private static bool ExperimentMatches(Experiment experiment, Assignment assignment)
    {
        return experiment.Id == assignment.Id &&
               (assignment.Switchback != null || string.Equals(experiment.UnitType, assignment.UnitType)) &&
               experiment.Iteration == assignment.Iteration &&
               experiment.FullOnVariant == assignment.FullOnVariant &&
               ArrayEquality.Equals(experiment.TrafficSplit, assignment.TrafficSplit) &&
               SwitchbackConfigMatches(experiment, assignment);
    }

    // The applicable holdouts are identified by (id, iteration), in id order, as JS and Java: a
    // seed, split or name edit within an iteration must not re-resolve (and re-expose) the
    // experiment, while coverage added or removed, or a new iteration, must. Experiments without
    // holdouts compare null with null.
    private static bool HoldoutSetMatches(Experiment[] current, Experiment[] pinned)
    {
        if (ReferenceEquals(current, pinned)) return true;
        if (current == null || pinned == null || current.Length != pinned.Length) return false;

        for (var i = 0; i < current.Length; i++)
        {
            if (current[i].Id != pinned[i].Id || current[i].Iteration != pinned[i].Iteration) return false;
        }

        return true;
    }

    // Holdout arm 0 always holds the covered experiment out. In a 3-arm holdout, arm 1 holds it
    // out only when the experiment is not full-on (its full-on variant is 0). Any other arm does
    // not. The arm count is the split length the arm was drawn from, never holdoutType.
    internal static bool IsHeldOutBy(int holdoutVariant, int holdoutArmCount, int fullOnVariant)
    {
        if (holdoutVariant == 0) return true;
        if (holdoutArmCount == 3 && holdoutVariant == 1) return fullOnVariant == 0;
        return false;
    }

    // Called with the context write lock held. The unit is hashed by the covered experiment's
    // unit type, not the holdout's own. Null when that unit is not set (never cached, so a unit
    // set later is picked up). The holdout is the one installed with the experiment's own data
    // (SetData resolves both from the same payload). The cached arm is kept while the holdout's
    // iteration is unchanged, so a same-iteration seed or split edit does not move the unit to
    // another arm.
    private Assignment GetHoldoutAssignment(Experiment holdout, string unitType)
    {
        if (unitType == null || !_units.TryGetValue(unitType, out var uid)) return null;

        var key = (holdout.Id, unitType);
        if (_holdoutAssignments != null && _holdoutAssignments.TryGetValue(key, out var cached) &&
            cached.Iteration == holdout.Iteration)
            return cached;

        var assigner = GetVariantAssigner(unitType, GetUnitHash(unitType, uid));
        var assignment = new Assignment
        {
            Id = holdout.Id,
            Name = holdout.Name,
            Iteration = holdout.Iteration,
            UnitType = unitType,
            Variant = assigner.Assign(holdout.Split, holdout.SeedHi, holdout.SeedLo),
            Assigned = true,
            Eligible = true,
            HoldoutArmCount = holdout.Split.Length
        };
        (_holdoutAssignments ??= new Dictionary<(int, string), Assignment>())[key] = assignment;
        return assignment;
    }

    // The environment assignment rules are scoped to: the one configured on the service, the same
    // value the system attributes carry. Null for contexts created without one.
    private string EnvironmentName =>
        _systemAttributes.TryGetValue("environment", out var environment) ? environment as string : null;

    // A switchback's rules are scoped to the environment its context was created with, the one its
    // requests carry and its cluster lookup reads (CollectorAttributes), so the rule and the cluster
    // of one decision never see different environments.
    private string SwitchbackEnvironmentName =>
        _collectorAttributes.TryGetValue("environment", out var environment) ? environment as string : EnvironmentName;

    private static readonly string[] SwitchbackRuleRoots = { "application", "environment" };

    private AudienceMatcher.ParsedRules ParseAssignmentRules(Experiment experiment)
    {
        if (string.IsNullOrEmpty(experiment.AssignmentRules) || _audienceMatcher == null) return null;

        var parsed = _audienceMatcher.ParseRules(experiment.AssignmentRules);
        if (parsed is { IsInvalid: true })
            _logger?.LogWarning("Invalid assignmentRules JSON for experiment '{ExperimentName}'; its rules are ignored",
                experiment.Name);
        return parsed;
    }

    // The cached assignment under cacheKey when it is still up to date, else null. Called with the
    // context lock held (read, or write when writeLocked); it takes none itself.
    private Assignment TryGetUpToDateAssignment((string, long?) cacheKey, string experimentName, ExperimentVariables experiment,
        bool writeLocked)
    {
        var assignment = TryGetCached(cacheKey, out var e) ? e : null;
        if (assignment != null)
        {
            if (Volatile.Read(ref assignment.Exposed) == 2) return null;
            if (HasNewlyAvailableUnit(assignment))
            {
                // SetUnit may have seen an exposure reservation that a close subsequently skipped.
                // Retire on the write path too: a racing read must not expose the old decision.
                if (!writeLocked || Interlocked.CompareExchange(ref assignment.Exposed, 2, 0) == 0)
                    return null;
            }

            if (_overrides.TryGetValue(experimentName, out var @override))
            {
                // An override still resolves the experiment's holdouts (they fire their exposures),
                // so a refresh changing the coverage rebuilds it. A switchback slot of a removed
                // experiment is normally dropped with its stale epoch first; the Switchback check
                // keeps such a slot from being reused regardless.
                if (assignment.Overridden && assignment.Variant == @override &&
                    (experiment == null
                        ? assignment.Switchback == null
                        : HoldoutSetMatches(experiment.Holdouts, assignment.Holdouts) &&
                          SwitchbackConfigMatches(experiment.Data, assignment)))
                    // override is up-to-date
                    return assignment;
            }
            else if (experiment == null)
            {
                // A rule-won assignment is not "assigned" either, but its variant came from
                // the experiment's rules, so it is rebuilt once the experiment is gone. A held-out one
                // is kept, with its holdouts, as JS and Java.
                if (!assignment.Assigned && !assignment.RuleOverride)
                    // previously not-running experiment
                    return assignment;
            }
            else if (assignment.Suppressed || assignment.RuleOverride || CustomAssignmentMatches(experimentName, assignment))
            {
                // A matching rule, and holdout suppression, win over a custom assignment, so a
                // custom mismatch is not staleness for a rule-won or held-out assignment.
                // Rules changed by a refresh are revalidated only under the write lock, where
                // recording the new rules together with the sequence they were validated at
                // cannot race another reader validating different rules or attributes.
                var rulesChanged = !string.Equals(experiment.Data.AssignmentRules, assignment.RuleKey,
                    StringComparison.Ordinal);
                // Read before evaluating: an attribute set meanwhile must trigger a new check.
                var attrsSeq = _attrsSeq;
                if ((writeLocked || !rulesChanged) &&
                    ExperimentMatches(experiment.Data, assignment) &&
                    HoldoutSetMatches(experiment.Holdouts, assignment.Holdouts) &&
                    RuleMatches(experiment, assignment, attrsSeq, rulesChanged) &&
                    AudienceMatches(experiment.Data, assignment, attrsSeq))
                {
                    // Still valid for these rules and attributes: record it, so they are not
                    // re-evaluated on every call until the next SetAttribute or rule change (as
                    // the JS SDK records ruleKey and attrsSeq). A racing reader can only store an
                    // older sequence, which merely causes one more evaluation.
                    if (rulesChanged) assignment.RuleKey = experiment.Data.AssignmentRules;
                    if (attrsSeq > assignment.AttrsSeq) assignment.AttrsSeq = attrsSeq;
                    // assignment is up-to-date
                    return assignment;
                }
            }
        }

        return null;
    }

    // The custom assignment is not staleness while the assignment agrees with it. A switchback
    // compares the custom variant it was resolved with, since its variant can differ from it (a
    // traffic miss, an ineligible cluster, full-on) without the custom assignment having changed.
    private bool CustomAssignmentMatches(string experimentName, Assignment assignment)
    {
        var hasCustom = _customAssignments.TryGetValue(experimentName, out var custom);
        if (assignment.Switchback != null) return Nullable.Equals(hasCustom ? custom : null, assignment.Switchback.CustomAssignment);
        return !hasCustom || custom == assignment.Variant;
    }

    // now is the lookup's clock reading (ReadClockOnce), which selects a switchback's period slot.
    private Assignment GetAssignment(string experimentName, ref long now)
    {
        try
        {
            _contextLock.EnterReadLock();

            var experiment = GetExperiment(experimentName);
            if (!IsSwitchbackEpochStale(experimentName, experiment))
            {
                var period = experiment != null && IsSwitchback(experiment.Data)
                    ? CurrentSwitchbackPeriod(experiment, ReadClockOnce(ref now))
                    : null;
                var current = TryGetUpToDateAssignment(AssignmentCacheKey(experimentName, period), experimentName,
                    experiment, false);
                if (current != null) return current;
            }
        }
        finally
        {
            _contextLock.ExitReadLock();
        }

        if (BeforeAssignmentRebuild != null) Interlocked.Exchange(ref BeforeAssignmentRebuild, null)?.Invoke();

        // cache miss or out-dated
        try
        {
            _contextLock.EnterWriteLock();

            var experiment = GetExperiment(experimentName);
            var isSwitchback = experiment != null && IsSwitchback(experiment.Data);
            var periodIndex = isSwitchback ? CurrentSwitchbackPeriod(experiment, ReadClockOnce(ref now)) : null;
            var cacheKey = AssignmentCacheKey(experimentName, periodIndex);
            if (IsSwitchbackEpochStale(experimentName, experiment)) DropSwitchbackEpoch(experimentName);

            // Another reader may have rebuilt the entry while this one waited for the write lock;
            // replacing it would hide that assignment from SetUnit's retirement.
            var current = TryGetUpToDateAssignment(cacheKey, experimentName, experiment, true);
            if (current != null) return current;

            if (AfterExperimentSnapshot != null) Interlocked.Exchange(ref AfterExperimentSnapshot, null)?.Invoke();
            var previous = TryGetCached(cacheKey, out var p) ? p : null;
            var attrsSeqAtBuild = _attrsSeq;

            var assignment = new Assignment
            {
                Name = experimentName,
                Eligible = true
            };

            if (isSwitchback)
                return InstallSwitchbackAssignment(assignment, experiment, previous, cacheKey, periodIndex, now,
                    attrsSeqAtBuild);

            // Resolved for overrides too, since the holdouts still fire their exposures. Any one
            // applicable holdout holding the unit out suppresses the experiment.
            var heldOut = false;
            if (experiment?.Holdouts != null)
            {
                var holdouts = experiment.Holdouts;
                var holdoutAssignments = new Assignment[holdouts.Length];
                for (var i = 0; i < holdouts.Length; i++)
                {
                    var holdoutAssignment = GetHoldoutAssignment(holdouts[i], experiment.Data.UnitType);
                    holdoutAssignments[i] = holdoutAssignment;
                    if (holdoutAssignment != null && IsHeldOutBy(holdoutAssignment.Variant,
                            holdoutAssignment.HoldoutArmCount, experiment.Data.FullOnVariant))
                        heldOut = true;
                }

                assignment.Holdout = new HoldoutState { Holdouts = holdouts, HoldoutAssignments = holdoutAssignments };
            }

            if (_overrides.TryGetValue(experimentName, out var @override) && @override != null)
            {
                if (experiment != null)
                {
                    assignment.Id = experiment.Data.Id;
                    assignment.UnitType = experiment.Data.UnitType;
                }

                assignment.Overridden = true;
                assignment.Variant = (int)@override;
            }
            else
            {
                if (experiment != null)
                {
                    var unitType = experiment.Data.UnitType;

                    // Recorded for every assignment, including those no rule matched, so RuleMatches
                    // only re-resolves after a refresh changes the rules or an attribute is set.
                    assignment.RuleKey = experiment.Data.AssignmentRules;
                    // The decision pin survives coverage-only rebuilds independently of the new
                    // batch's exposure state. A skipped reservation releases it; a queued one never does.
                    var previousPin = _assignmentCache.TryGetValue(experimentName, out var exposedRule) &&
                                      ExperimentMatches(experiment.Data, exposedRule) &&
                                      string.Equals(exposedRule.RuleKey, experiment.Data.AssignmentRules,
                                          StringComparison.Ordinal)
                        ? exposedRule.RuleUnitPin
                        : null;
                    var unitPinnedMissing = previousPin?.IsPinned == true;
                    var rule = ResolveRule(experiment, unitType, unitPinnedMissing, true);

                    if (rule == null && !heldOut && !string.IsNullOrEmpty(experiment.Data.Audience))
                    {
                        var match = EvaluateAudience(experiment.Data.Audience);
                        if (match != null) assignment.AudienceMismatch = !match.Value;
                    }

                    if (rule is { } ruleResolution)
                    {
                        // A matching rule is an explicit, author-specified assignment, like an
                        // override: it wins over the audience, traffic, full-on and custom
                        // assignments. Assigned stays false, so the exposure is not analysed.
                        assignment.RuleOverride = true;
                        assignment.RuleMissingUnit = ruleResolution.MissingUnit;
                        if (ruleResolution.MissingUnit) assignment.RuleUnitPin = previousPin ?? new RuleUnitPin();
                        assignment.Variant = ruleResolution.Variant;
                    }
                    else if (heldOut)
                    {
                        // A matching rule wins over suppression (above), as JS and the collector.
                        // Otherwise a held-out unit is not a participant: control, not assigned, and
                        // the audience, full-on, traffic and custom assignment are skipped.
                        assignment.Holdout.Suppressed = true;
                        assignment.Variant = 0;
                    }
                    else if (experiment.Data.AudienceStrict && assignment.AudienceMismatch)
                    {
                        assignment.Variant = 0;
                    }
                    else if (experiment.Data.FullOnVariant == 0)
                    {
                        var uid = _units.TryGetValue(experiment.Data.UnitType, out var u) ? u : null;
                        if (uid != null)
                        {
                            var unitHash = GetUnitHash(unitType, uid);
                            var assigner = GetVariantAssigner(unitType, unitHash);
                            var eligible = assigner.Assign(experiment.Data.TrafficSplit, experiment.Data.TrafficSeedHi,
                                experiment.Data.TrafficSeedLo) == 1;
                            if (eligible)
                            {
                                if (_customAssignments.TryGetValue(experimentName, out var custom) && custom != null)
                                {
                                    assignment.Variant = (int)custom;
                                    assignment.Custom = true;
                                }
                                else
                                {
                                    assignment.Variant = assigner.Assign(experiment.Data.Split,
                                        experiment.Data.SeedHi,
                                        experiment.Data.SeedLo);
                                }
                            }
                            else
                            {
                                assignment.Eligible = false;
                                assignment.Variant = 0;
                            }

                            assignment.Assigned = true;
                        }
                    }
                    else
                    {
                        assignment.Assigned = true;
                        assignment.Variant = experiment.Data.FullOnVariant;
                        assignment.FullOn = true;
                    }

                    assignment.UnitType = unitType;
                    assignment.Id = experiment.Data.Id;
                    assignment.Iteration = experiment.Data.Iteration;
                    assignment.TrafficSplit = experiment.Data.TrafficSplit;
                    assignment.FullOnVariant = experiment.Data.FullOnVariant;
                }
            }

            if (experiment != null && assignment.Variant >= 0 && assignment.Variant < experiment.Data.Variants.Length)
                assignment.Variables = experiment.Variables[assignment.Variant];

            assignment.AttrsSeq = attrsSeqAtBuild;

            var reused = ReuseExposedRuleAssignment(experiment, previous, assignment);
            if (reused != null) return reused;

            SetCached(cacheKey, assignment);

            return assignment;
        }
        finally
        {
            _contextLock.ExitWriteLock();
        }
    }

    #region Switchback

    private const string RandomizationSwitchback = "switchback";
    private const int SwitchbackRetainedPeriods = 2;
    // The Collector's switchback anchor bounds (Registry): hour aligned and in [0, 10000-01-01).
    private const long SwitchbackAnchorAlignmentMs = 3_600_000L;
    private const long SwitchbackMaxAnchorMs = 253_402_300_800_000L;

    // Read only when a lookup meets a switchback, so lookups without switchbacks never read the clock.
    private const long ClockNotRead = long.MinValue;

    private long ReadClockOnce(ref long now) => now != ClockNotRead ? now : now = _clock.Millis();

    private static bool IsSwitchback(Experiment experiment) =>
        string.Equals(experiment.RandomizationType, RandomizationSwitchback, StringComparison.Ordinal);

    private static long SwitchbackSeed(Experiment experiment) =>
        ((long)experiment.SeedHi << 32) | (experiment.SeedLo & 0xffffffffL);

    // Whether the Collector's Registry can serve this switchback's schedule: a start that is set,
    // hour aligned and in [0, 10000-01-01) (used as served, never rounded), a period > 0 and at
    // least two arms. An unservable schedule only replaces the draw: rules and full-on still apply.
    internal static bool SwitchbackScheduleServable(Experiment experiment)
    {
        var startAt = experiment.SwitchbackStartAt;
        var periodMs = experiment.SwitchbackPeriodMs;
        if (startAt is not { } start || start < 0 || start >= SwitchbackMaxAnchorMs ||
            start % SwitchbackAnchorAlignmentMs != 0)
            return false;
        if (periodMs is not > 0) return false;
        return experiment.Split is { Length: >= 2 };
    }

    // periodIndex = floorDiv(now - switchbackStartAt, switchbackPeriodMs), as the Collector computes
    // it. Null (the bare-name slot) for absent and unit experiments, before the start, for an
    // unservable schedule and for a cluster map taking the legacy path.
    private static long? CurrentSwitchbackPeriod(ExperimentVariables experiment, long now)
    {
        if (experiment == null || !IsSwitchback(experiment.Data) || experiment.SwitchbackSources == null ||
            !SwitchbackScheduleServable(experiment.Data))
            return null;

        var startAt = experiment.Data.SwitchbackStartAt!.Value;
        if (now < startAt) return null;
        // now >= startAt >= 0 and the period is positive: the difference cannot overflow and is not
        // negative, so division is floorDiv.
        return (now - startAt) / experiment.Data.SwitchbackPeriodMs!.Value;
    }

    private static (string, long?) AssignmentCacheKey(string experimentName, long? periodIndex) =>
        (experimentName, periodIndex);

    // A slot with a period index is a switchback period, in _switchbackSlots; any other is by name.
    private bool TryGetCached((string Name, long? Period) key, out Assignment assignment)
    {
        if (key.Period is { } period) return _switchbackSlots.TryGetValue((key.Name, period), out assignment);
        return _assignmentCache.TryGetValue(key.Name, out assignment);
    }

    private void SetCached((string Name, long? Period) key, Assignment assignment)
    {
        if (key.Period is { } period) _switchbackSlots[(key.Name, period)] = assignment;
        else _assignmentCache[key.Name] = assignment;
    }


    // A cached assignment is a switchback slot exactly when the experiment is a switchback. Its grid
    // identity is the generation: definitions change only through a refresh, which gives a changed
    // grid a new generation, and a stale epoch is dropped before any of its slots is validated.
    private static bool SwitchbackConfigMatches(Experiment experiment, Assignment assignment) =>
        IsSwitchback(experiment) == (assignment.Switchback != null);

    // A switchback consults its rules and audience only for an eligible cluster (the Collector
    // evaluates them only for a cluster key); a unit experiment always does.
    private static bool SwitchbackConsultedRules(Assignment assignment) =>
        assignment.Switchback == null ||
        assignment.Switchback.Serving.Status == SwitchbackServing.ServingStatus.Eligible;

    // Switchback identity: id, iteration, the ordered cluster map, the allow-list, startAt, periodMs
    // and design, i.e. every input to the period grid and the cluster key, plus unitType when either
    // side takes the legacy path. Seed, split and analysis-only fields are excluded. installed is
    // always a switchback; an absent or unit previous definition has no identity to keep.
    private static bool SameSwitchbackIdentity(ExperimentVariables previous, ExperimentVariables installed)
    {
        if (previous == null || !IsSwitchback(previous.Data)) return false;
        var a = previous.Data;
        var b = installed.Data;
        return a.Id == b.Id && a.Iteration == b.Iteration &&
               ArrayEquality.Equals(a.SwitchbackClusters, b.SwitchbackClusters) &&
               ArrayEquality.Equals(a.SwitchbackClusterValues, b.SwitchbackClusterValues) &&
               a.SwitchbackStartAt == b.SwitchbackStartAt &&
               a.SwitchbackPeriodMs == b.SwitchbackPeriodMs &&
               string.Equals(a.SwitchbackDesignType, b.SwitchbackDesignType, StringComparison.Ordinal) &&
               (previous.SwitchbackSources != null && installed.SwitchbackSources != null ||
                string.Equals(a.UnitType, b.UnitType, StringComparison.Ordinal));
    }

    // An epoch is stale once the installed definition is absent, not a switchback, or carries another
    // generation. Every identity transition, including an intermediate unit or removed state that was
    // never looked up, gets a fresh generation, so a stale epoch never matches a later identical
    // definition. Called with the context lock held (read or write).
    private bool IsSwitchbackEpochStale(string experimentName, ExperimentVariables experiment)
    {
        if (_switchbackEpochs.Count == 0 || !_switchbackEpochs.TryGetValue(experimentName, out var epoch)) return false;
        return experiment == null || !IsSwitchback(experiment.Data) || epoch.Generation != experiment.SwitchbackGeneration;
    }

    // Called with the write lock held.
    private void DropSwitchbackEpoch(string experimentName)
    {
        if (!_switchbackEpochs.TryGetValue(experimentName, out var epoch)) return;
        _switchbackEpochs.Remove(experimentName);
        foreach (var period in epoch.Periods) _switchbackSlots.Remove((experimentName, period));
        _assignmentCache.Remove(experimentName);
    }

    // Records a switchback resolution under the current epoch. At most SwitchbackRetainedPeriods
    // period indices are kept: the lowest index other than periodIndex is evicted, so the slot just
    // installed always survives. Exposure dedup therefore holds only within the retained window:
    // re-entering an evicted period (a clock rewind, or a caller delayed across two boundaries)
    // creates one new assignment for it, which then stays cached like any other. Write lock held.
    private void RetainSwitchbackPeriod(string experimentName, ExperimentVariables experiment, long? periodIndex)
    {
        if (!_switchbackEpochs.TryGetValue(experimentName, out var epoch))
        {
            epoch = new SwitchbackEpoch(experiment.SwitchbackGeneration);
            _switchbackEpochs[experimentName] = epoch;
        }

        if (periodIndex is not { } index) return;

        epoch.Periods.Add(index);
        while (epoch.Periods.Count > SwitchbackRetainedPeriods)
        {
            var evicted = epoch.Periods.Min;
            if (evicted == index) evicted = epoch.Periods.GetViewBetween(index + 1, long.MaxValue).Min;
            epoch.Periods.Remove(evicted);
            _switchbackSlots.Remove((experimentName, evicted));
        }
    }

    // Port of the Collector's ContextAPI.switchbackServing at `now` (see SwitchbackServing). The
    // cluster is resolved whether or not the schedule can be drawn now (pre-start or unservable), as
    // the Collector does, so rules and full-on still see the serving unit. Write lock held.
    private SwitchbackServing ResolveSwitchbackServing(ExperimentVariables experiment, long now)
    {
        if (experiment.SwitchbackSources == null) return SwitchbackServing.Legacy(experiment.Data.UnitType, _units);

        return SwitchbackServing.Resolve(experiment.SwitchbackSources, experiment.Data.SwitchbackClusterValues, _units,
            path =>
            {
                // A value published as null (null, JSON null, NaN, an infinity) counts as unset, as
                // the Collector's computeIfAbsent sees it.
                // A structured value is read (and published) as it was when first read here, so
                // the caller mutating the object later cannot change an earlier exposure's replay.
                var attribute = LatestAttribute(path.RootKey, now);
                if (attribute is { WireValue: null, Value: not null })
                    attribute.WireValue = SwitchbackAttributePath.Freeze(attribute.Value);
                var value = attribute?.WireValue ?? attribute?.Value;
                if (_collectorAttributes.TryGetValue(path.RootKey, out var configured) &&
                    SwitchbackAttributePath.IsWireNull(value))
                    value = configured;
                var resolved = path.ResolveAttribute(value, out var encoded);
                // Freeze failed but this read encoded the value: keep that encoding, the one the cluster
                // was read from, so the exposure it serves replays the same value when published.
                if (encoded != null && attribute is { WireValue: null } && ReferenceEquals(value, attribute.Value))
                    attribute.WireValue = encoded;
                return resolved;
            });
    }

    // The slot's serving resolution and the instant it was read: reused when this slot already read
    // it, otherwise read now. A read with no linked unit set, or by a silent slot, is not reused: a
    // silent slot published nothing and recorded no read (RecordClusterRead), so a rebuild that can
    // publish (an override, a full-on refresh) reads again rather than stamp its exposure at a read
    // whose attributes were never protected.
    private (SwitchbackServing Serving, long ReadAt, int UnitCount) SwitchbackServingFor(
        ExperimentVariables experiment, Assignment previous, long now)
    {
        var cached = previous?.Switchback;
        return cached != null && !cached.Silent && cached.Serving.Status != SwitchbackServing.ServingStatus.Absent
            ? (cached.Serving, cached.ServingReadAt, cached.ServingUnitCount)
            : (ResolveSwitchbackServing(experiment, now), now, _unitOrder.Count);
    }

    // The attribute the Collector records with an exposure at `now` (ContextAPI.extractAttributes):
    // among attributes set at or before now whose trimmed name matches, the greatest setAt wins, and
    // a tie goes to the one set last. Only attributes set on the context (see CollectorAttributes).
    private Attribute LatestAttribute(string name, long now)
    {
        Attribute selected = null;
        foreach (var attribute in _attributes)
        {
            if (attribute.SetAt <= now && attribute.Name != null &&
                string.Equals(name, SwitchbackAttributePath.JavaTrim(attribute.Name), StringComparison.Ordinal) &&
                (selected == null || attribute.SetAt >= selected.SetAt))
                selected = attribute;
        }

        return selected;
    }

    // The unit type a switchback with no serving unit is recorded under (an override is still
    // exposed): the first linked type of a readable cluster map, otherwise the declared unitType.
    private static string SwitchbackFallbackUnitType(ExperimentVariables experiment) =>
        experiment.SwitchbackSources != null ? experiment.SwitchbackSources[0].Key : experiment.Data.UnitType;

    // Builds and caches a switchback experiment's assignment for the slot cacheKey. Port of the
    // Collector's switchback branch of ContextAPI (R33), via java-sdk: the serving resolution decides
    // whether the experiment applies and under which unit. For an eligible cluster the order is
    // override, assignment rules (a split rule randomizes over the serving unit), strict audience,
    // full-on, then (pre-start or unservable: silent control) traffic on the serving unit's hash,
    // custom assignment and the draw over the raw cluster key. Holdouts never apply. Write lock held.
    private Assignment InstallSwitchbackAssignment(Assignment assignment, ExperimentVariables experiment,
        Assignment previous, (string, long?) cacheKey, long? periodIndex, long now, int attrsSeqAtBuild)
    {
        var data = experiment.Data;
        var custom = _customAssignments.TryGetValue(data.Name, out var c) ? c : null;
        var (serving, servingReadAt, servingUnitCount) = SwitchbackServingFor(experiment, previous, now);
        var state = new SwitchbackState
        {
            Serving = serving,
            ServingReadAt = servingReadAt,
            ServingUnitCount = servingUnitCount,
            LinkedUnitTypes = experiment.LinkedUnitTypes,
            CustomAssignment = custom
        };
        assignment.Switchback = state;
        assignment.Id = data.Id;
        assignment.Iteration = data.Iteration;
        assignment.TrafficSplit = data.TrafficSplit;
        assignment.FullOnVariant = data.FullOnVariant;
        assignment.RuleKey = data.AssignmentRules;
        assignment.UnitType = state.Serving.UnitType ?? SwitchbackFallbackUnitType(experiment);

        if (_overrides.TryGetValue(data.Name, out var @override) && @override != null)
        {
            assignment.Overridden = true;
            assignment.Variant = (int)@override;
        }
        else
        {
            ResolveSwitchbackVariant(assignment, experiment, state, custom, periodIndex);
        }

        if (assignment.Variant >= 0 && assignment.Variant < data.Variants.Length)
            assignment.Variables = experiment.Variables[assignment.Variant];
        assignment.AttrsSeq = attrsSeqAtBuild;
        if (!state.Silent) RecordClusterRead(experiment, servingReadAt, servingUnitCount);

        var reused = ReuseExposedRuleAssignment(experiment, previous, assignment);
        if (reused != null) return reused;

        SetCached(cacheKey, assignment);
        RetainSwitchbackPeriod(data.Name, experiment, periodIndex);
        return assignment;
    }

    // The roots this slot's exposure replays its cluster from: those of the linked units among the
    // first unitCount set (the units it is published with). A silent slot publishes nothing, so its
    // read needs no protection.
    private void RecordClusterRead(ExperimentVariables experiment, long readAt, int unitCount)
    {
        if (experiment.SwitchbackSources == null) return;
        foreach (var source in experiment.SwitchbackSources)
        {
            var index = _unitOrder.IndexOf(source.Key);
            if (index < 0 || index >= unitCount) continue;
            var root = source.Value.RootKey;
            if (!_clusterRootReadAt.TryGetValue(root, out var latest) || readAt > latest)
                _clusterRootReadAt[root] = readAt;
        }
    }

    private static void SilentControl(Assignment assignment, SwitchbackState state)
    {
        assignment.Eligible = false;
        state.Silent = true;
    }

    private void ResolveSwitchbackVariant(Assignment assignment, ExperimentVariables experiment, SwitchbackState state,
        int? custom, long? periodIndex)
    {
        var data = experiment.Data;
        var serving = state.Serving;
        assignment.Variant = 0;
        if (serving.Status == SwitchbackServing.ServingStatus.Absent)
        {
            SilentControl(assignment, state);
            return;
        }

        assignment.Assigned = true;
        if (serving.Status == SwitchbackServing.ServingStatus.Ineligible)
        {
            SilentControl(assignment, state);
            return;
        }

        var rule = ResolveRule(experiment, serving.UnitType, false, true);
        if (rule is { } ruleResolution)
        {
            // Recorded like a unit experiment's rule win: ruleOverride set, not "assigned".
            assignment.Assigned = false;
            assignment.RuleOverride = true;
            assignment.RuleMissingUnit = ruleResolution.MissingUnit;
            assignment.Variant = ruleResolution.Variant;
            return;
        }

        if (!string.IsNullOrEmpty(data.Audience))
        {
            var match = EvaluateAudience(data.Audience, true);
            if (match != null) assignment.AudienceMismatch = !match.Value;
        }

        if (data.AudienceStrict && assignment.AudienceMismatch)
        {
            // Recorded like a unit experiment's strict mismatch: control, audienceMismatch, not "assigned".
            assignment.Assigned = false;
            return;
        }

        if (data.FullOnVariant != 0)
        {
            assignment.Variant = data.FullOnVariant;
            assignment.FullOn = true;
            return;
        }

        if (periodIndex is not { } period)
        {
            SilentControl(assignment, state);
            return;
        }

        var unitType = serving.UnitType;
        var assigner = GetVariantAssigner(unitType, GetUnitHash(unitType, _units[unitType]));
        if (assigner.Assign(data.TrafficSplit, data.TrafficSeedHi, data.TrafficSeedLo) != 1)
        {
            assignment.Eligible = false;
            return;
        }

        if (custom != null)
        {
            assignment.Variant = custom.Value;
            assignment.Custom = true;
            return;
        }

        assignment.Variant = SwitchbackAssigner.Assign(serving.ClusterKey, period, SwitchbackSeed(data), data.Split.Length);
    }

    // Test seam: the assignment cached for the experiment's slot at the clock's current reading, as
    // java-sdk switchbackResolutionForTest; null when nothing is cached for that slot.
    internal Assignment CachedAssignmentForTest(string experimentName)
    {
        _contextLock.EnterReadLock();
        try
        {
            var key = AssignmentCacheKey(experimentName,
                CurrentSwitchbackPeriod(GetExperiment(experimentName), _clock.Millis()));
            return TryGetCached(key, out var assignment) ? assignment : null;
        }
        finally
        {
            _contextLock.ExitReadLock();
        }
    }

    #endregion

    private Assignment GetVariableAssignment(string key, bool doExposure, ref long now)
    {
        var experiments = GetVariableExperiments(key);
        if (experiments == null) return null;
        Assignment suppressedFallback = null;
        ExceptionDispatchInfo failure = null;
        foreach (var experiment in experiments)
        {
            try
            {
                var assignment = GetAssignment(experiment.Data.Name, ref now);
                // As the Java SDK: the first assigned (or overridden) experiment by id wins, even
                // if its selected variant does not define the key (the caller then returns the
                // default). It is the experiment exposed, so units in its control arm are
                // counted too.
                if (assignment.Assigned || assignment.Overridden || assignment.RuleOverride)
                {
                    if (failure == null) return assignment;

                    // An earlier candidate's holdout logger threw (so this is not a peek): the winner
                    // and its holdouts are exposed here, as the caller would, before the first
                    // failure propagates; unless the context is closing or closed (by that logger or
                    // another thread), which has flushed and must not be left with a new pending
                    // exposure.
                    QueueExposure(assignment, deferred: true);
                    break;
                }

                // Every candidate visited was evaluated, so its holdouts fire (not on peek), as JS and
                // Java. The winner's fire after its own exposure, from QueueExposure, as JS.
                // Each candidate fires even after an earlier one's logger threw.
                if (doExposure && assignment.HoldoutAssignments != null)
                {
                    var holdoutFailure = TriggerHoldoutExposures(assignment, deferred: failure != null);
                    failure ??= holdoutFailure;
                }

                // A held-out experiment never wins over an assigned one; when nothing is assigned, the
                // first one gives its control value.
                if (assignment.Suppressed) suppressedFallback ??= assignment;
            }
            catch (Exception) when (failure != null)
            {
                // After an earlier logger failure, that failure is the one propagated (below), over
                // a later lookup's or the deferred winner's.
                break;
            }

            // A logger disposed the context: its locks are gone, so no later candidate is read.
            if (Volatile.Read(ref _locksDisposed)) break;
        }

        // As java-sdk: with no assigned, overridden or rule-won candidate and no held-out one, the key
        // gives the default value and nothing is exposed (a strict audience mismatch, for example,
        // must not leak its control value).
        failure?.Throw();
        return suppressedFallback;
    }

    private ExperimentVariables GetExperiment(string experimentName)
    {
        try
        {
            _dataLock.EnterReadLock();
            return _index.TryGetValue(experimentName, out var variables) ? variables : null;
        }
        finally
        {
            _dataLock.ExitReadLock();
        }
    }


    // Custom-field reads stay available after close, as in 1.3.0 and the Java SDK
    // (checkReady(false)).
    public List<string> GetCustomFieldKeys()
    {
        CheckReady(false);

        // Data locks are disposed once the context is disposed; no writer runs after close.
        if (IsClosed()) return CollectCustomFieldKeys();

        try
        {
            _dataLock.EnterReadLock();
            return CollectCustomFieldKeys();
        }
        finally
        {
            _dataLock.ExitReadLock();
        }
    }

    private List<string> CollectCustomFieldKeys()
    {
        var keys = new List<string>();

        foreach (var experiment in _data.Experiments)
        {
            var customFieldValues = experiment.CustomFieldValues;
            if (customFieldValues != null)
            {
                foreach (var customFieldValue in customFieldValues)
                {
                    keys.Add(customFieldValue.Name);
                }
            }
        }

        return keys.OrderBy(q => q).Distinct().ToList();
    }

    private ContextCustomFieldValue GetCustomField(string experimentName, string key)
    {
        if (IsClosed()) return FindCustomField(experimentName, key);

        try
        {
            _dataLock.EnterReadLock();
            return FindCustomField(experimentName, key);
        }
        finally
        {
            _dataLock.ExitReadLock();
        }
    }

    private ContextCustomFieldValue FindCustomField(string experimentName, string key)
    {
        if (_contextCustomFields != null &&
            _contextCustomFields.TryGetValue(experimentName, out var customFieldValues) &&
            customFieldValues != null &&
            customFieldValues.TryGetValue(key, out var field))
        {
            return field;
        }

        return null;
    }

    // The parameter is an experiment name; it keeps its 1.3.0 name for named-argument callers.
    public object GetCustomFieldValue(string environmentName, string key)
    {
        CheckReady(false);

        var field = GetCustomField(environmentName, key);
        return field?.Value;
    }

    public object GetCustomFieldValueType(string experimentName, string key)
    {
        CheckReady(false);

        var field = GetCustomField(experimentName, key);
        return field?.Type;
    }

    // The parameter is an experiment name; it keeps its 1.3.0 name for named-argument callers.
    public object GetCustomFieldType(string environmentName, string key)
    {
        return GetCustomFieldValueType(environmentName, key);
    }

    private List<ExperimentVariables> GetVariableExperiments(string key)
    {
        return _indexVariables.ConcurrentGetValueOrDefault(key);
    }

    private VariantAssigner GetVariantAssigner(string unitType, byte[] unitHash)
    {
        return _assigners.ConcurrentGetOrAdd(unitType, _ => new VariantAssigner(unitHash));
    }


    #region Status

    public bool IsReady()
    {
        return _data != null;
    }

    public bool IsFailed()
    {
        return _failed;
    }

    public Exception ReadyError => _failedError;

    public async Task<IContextV2> WaitUntilReadyAsync()
    {
        var readyTcs = _readyTcs;
        if (readyTcs != null) await readyTcs.Task.ConfigureUnboundContinuation();
        return this;
    }

    public IContextV2 WaitUntilReady()
    {
        // The load continuation never needs the caller's synchronization context,
        // so blocking on it here cannot deadlock.
        _readyTcs?.Task.GetAwaiter().GetResult();
        return this;
    }

    public bool IsClosed()
    {
        return _closed;
    }

    public bool IsClosing()
    {
        return !_closed && _closing > 0;
    }

    public bool IsFinalized => IsClosed();

    public bool IsFinalizing => IsClosing();

    #endregion


    #region Attribute

    public void SetAttribute(string name, object value)
    {
        CheckNotClosed();

        // An attribute a publishable switchback slot read its cluster from, set again while the clock
        // reads earlier than that read (it went back), is dated just after the read, so the
        // Collector, which replays the cluster from the latest attribute set at or before exposedAt,
        // still sees the value that served. Every other attribute, including a cluster attribute no
        // such slot has read, keeps the clock reading, as before.
        // A structured value is serialised before taking the lock: serialising runs the caller's
        // getters, which must not run while every other reader of the context waits.
        var wireValue = _hasSwitchbacks ? SwitchbackAttributePath.Freeze(value) : null;
        _contextLock.EnterWriteLock();
        try
        {
            var setAt = _clock.Millis();
            if (name != null && _clusterRootReadAt.Count > 0 &&
                _clusterRootReadAt.TryGetValue(SwitchbackAttributePath.JavaTrim(name), out var readAt) &&
                setAt < readAt) setAt = readAt + 1;
            if (InsideAttributeAppend != null) Interlocked.Exchange(ref InsideAttributeAppend, null)?.Invoke();
            _attributes.Add(new Attribute
            {
                Name = name, Value = value, SetAt = setAt,
                WireValue = wireValue
            });
            Interlocked.Increment(ref _attrsSeq);
        }
        finally { _contextLock.ExitWriteLock(); }
    }

    public void SetAttributes(Dictionary<string, object> attributes)
    {
        foreach (var kvp in attributes) SetAttribute(kvp.Key, kvp.Value);
    }

    // Read under the context read lock, as Context.java getAttribute(s): SetAttribute
    // appends under the write lock, and enumerating a List<T> while it is appended
    // to throws InvalidOperationException.
    public object GetAttribute(string name)
    {
        return ReadAttributes(attributes =>
        {
            for (var i = attributes.Count - 1; i >= 0; i--)
                if (attributes[i].Name == name)
                    return attributes[i].Value;
            return null;
        });
    }

    public Dictionary<string, object> Attributes
    {
        get
        {
            return ReadAttributes(attributes =>
            {
                var result = new Dictionary<string, object>(attributes.Count);
                foreach (var attribute in attributes)
                    result[attribute.Name] = attribute.Value;
                return result;
            });
        }
    }

    private T ReadAttributes<T>(Func<List<Attribute>, T> read)
    {
        // Once closed no writer can run (SetAttribute throws), and Dispose may have
        // released the lock, so read without it.
        if (IsClosed()) return read(_attributes);

        _contextLock.EnterReadLock();
        try
        {
            return read(_attributes);
        }
        finally
        {
            _contextLock.ExitReadLock();
        }
    }

    [Obsolete("Use the Attributes property instead.")]
    public Dictionary<string, object> GetAttributes() => Attributes;

    #endregion

    #region CustomAssignment

    public void SetCustomAssignment(string experimentName, int variant)
    {
        CheckNotClosed();

        _customAssignments.ConcurrentSet(experimentName, variant);
    }

    public int? GetCustomAssignment(string experimentName)
    {
        return _customAssignments.ConcurrentGetValueOrDefault(experimentName);
    }

    public void SetCustomAssignments(Dictionary<string, int> customAssignments)
    {
        foreach (var kvp in customAssignments) SetCustomAssignment(kvp.Key, kvp.Value);
    }

    #endregion

    #region Override

    public void SetOverride(string experimentName, int variant)
    {
        _overrides[experimentName] = variant;
    }

    public int? GetOverride(string experimentName)
    {
        return _overrides.TryGetValue(experimentName, out var v) ? v : null;
    }

    public void SetOverrides(Dictionary<string, int> overrides)
    {
        foreach (var kvp in overrides) SetOverride(kvp.Key, kvp.Value);
    }

    #endregion

    #region Treatment

    public int GetTreatment(string experimentName)
    {
        return InternalGetTreatmentAsync(experimentName, true) ?? 0;
    }

    public int PeekTreatment(string experimentName)
    {
        return InternalGetTreatmentAsync(experimentName, false) ?? 0;
    }

    private int? InternalGetTreatmentAsync(string experimentName, bool doExposure)
    {
        CheckReady(true);

        // A concurrent SetUnit may retire the assignment (Exposed 2) after it is read; it is then
        // re-resolved rather than returned without its exposure.
        Assignment assignment;
        do
        {
            var now = ClockNotRead;
            assignment = GetAssignment(experimentName, ref now);
            if (AfterAssignmentLookup != null) Interlocked.Exchange(ref AfterAssignmentLookup, null)?.Invoke();
            if (doExposure && assignment.Exposed == 0)
                QueueExposure(assignment);
        } while (Volatile.Read(ref assignment.Exposed) == 2);

        return assignment.Variant;
    }

    #endregion

    #region Unit

    public void SetUnit(string unitType, string uid)
    {
        CheckNotClosed();

        var uidTrimmed = uid.Trim();
        if (string.IsNullOrEmpty(uidTrimmed))
            throw new ArgumentException($"Unit '{unitType}' UID must not be blank.");

        try
        {
            _contextLock.EnterWriteLock();

            var previous = _units.TryGetValue(unitType, out var u) ? u : null;
            if (previous != null)
            {
                if (!previous.Equals(uidTrimmed))
                    throw new ArgumentException($"Unit '{unitType}' UID already set.");
                return;
            }

            _units.Add(unitType, uidTrimmed);
            _unitOrder.Add(unitType);
            InvalidateAssignmentsWithMissingUnit(unitType);
        }
        finally
        {
            _contextLock.ExitWriteLock();
        }
    }

    public void SetUnits(Dictionary<string, string> units)
    {
        foreach (var kvp in units) SetUnit(kvp.Key, kvp.Value);
    }

    // Called with the write lock held. A split rule resolved without its unit gave the no-unit
    // variant, and holdouts resolved without it have null entries (they could not suppress and
    // fire no exposure; every entry is resolved with the experiment's unit type, so an assignment
    // of this unit type with holdouts has only null ones); with the unit now set such an
    // assignment is evicted so the next call resolves it again, but only while it is still
    // unexposed. Retiring it (Exposed 0 -> 2) makes
    // a racing GetTreatment that already holds it skip the exposure, so the user never gets two
    // different variants exposed.
    //
    // A switchback resolved before any of its linked units was set is re-resolved now that one may
    // be. A non-overridden one never published anything, so it is evicted even if exposed; an
    // overridden one only while unexposed.
    private void InvalidateAssignmentsWithMissingUnit(string unitType)
    {
        List<string> evicted = null;
        foreach (var entry in _assignmentCache)
        {
            if (ShouldEvictForNewUnit(entry.Value, unitType))
                (evicted ??= new List<string>()).Add(entry.Key);
        }

        if (evicted != null)
            foreach (var key in evicted) _assignmentCache.Remove(key);

        List<(string, long)> evictedSlots = null;
        foreach (var entry in _switchbackSlots)
        {
            if (ShouldEvictForNewUnit(entry.Value, unitType))
                (evictedSlots ??= new List<(string, long)>()).Add(entry.Key);
        }

        if (evictedSlots != null)
            foreach (var key in evictedSlots) _switchbackSlots.Remove(key);
    }

    private static bool ShouldEvictForNewUnit(Assignment assignment, string unitType)
    {
        if (assignment.Switchback?.Serving.Status == SwitchbackServing.ServingStatus.Absent)
            return Interlocked.CompareExchange(ref assignment.Exposed, 2, 0) == 0 || !assignment.Overridden;

        return unitType == assignment.UnitType &&
               assignment.RuleUnitPin?.IsPinned != true &&
               (assignment.RuleMissingUnit || assignment.HoldoutAssignments != null) &&
               Interlocked.CompareExchange(ref assignment.Exposed, 2, 0) == 0;
    }

    // Every holdout in a decision uses the same covered-experiment unit, so missing entries
    // are all null. Both override and ordinary cache hits must retry a skipped, unseen decision.
    private bool HasNewlyAvailableUnit(Assignment assignment) =>
        Volatile.Read(ref assignment.Exposed) == 0 &&
        (assignment.RuleMissingUnit && assignment.RuleUnitPin?.IsPinned != true ||
         assignment.HoldoutAssignments is { Length: > 0 } holdouts && holdouts[0] == null) &&
        assignment.UnitType != null && _units.ContainsKey(assignment.UnitType);

    public Dictionary<string, string> Units
    {
        get
        {
            try
            {
                _contextLock.EnterReadLock();
                return new Dictionary<string, string>(_units);
            }
            finally
            {
                _contextLock.ExitReadLock();
            }
        }
    }

    [Obsolete("Use the Units property instead.")]
    public Dictionary<string, string> GetUnits() => Units;

    #endregion

    #region Variable

    public Dictionary<string, List<string>> VariableKeys
    {
        get
        {
            CheckReady(true);

            var variableKeys = new Dictionary<string, List<string>>(_indexVariables.Count);

            try
            {
                _dataLock.EnterReadLock();

                foreach (var kv in _indexVariables)
                {
                    var names = new List<string>(kv.Value.Count);
                    foreach (var ev in kv.Value) names.Add(ev.Data.Name);
                    variableKeys.Add(kv.Key, names);
                }
            }
            finally
            {
                _dataLock.ExitReadLock();
            }

            return variableKeys;
        }
    }

    [Obsolete("Use the VariableKeys property instead.")]
    public Dictionary<string, List<string>> GetVariableExperimentKeys() => VariableKeys;

    [Obsolete("Use the VariableKeys property instead.")]
    public Dictionary<string, string> GetVariableKeys()
    {
        var full = VariableKeys;
        var result = new Dictionary<string, string>(full.Count);
        foreach (var kv in full)
            if (kv.Value.Count > 0) result[kv.Key] = kv.Value[0];
        return result;
    }

    public object GetVariableValue(string key, object defaultValue)
    {
        return InternalGetVariableValueAsync(key, defaultValue, true);
    }

    public object PeekVariableValue(string key, object defaultValue)
    {
        return InternalGetVariableValueAsync(key, defaultValue, false);
    }

    private object InternalGetVariableValueAsync(string key, object defaultValue, bool doExposure)
    {
        CheckReady(true);

        Assignment assignment;
        do
        {
            var now = ClockNotRead;
            assignment = GetVariableAssignment(key, doExposure, ref now);
            if (AfterAssignmentLookup != null) Interlocked.Exchange(ref AfterAssignmentLookup, null)?.Invoke();
            if (assignment?.Variables is null) return defaultValue;

            if (doExposure && assignment.Exposed == 0) QueueExposure(assignment);
        } while (Volatile.Read(ref assignment.Exposed) == 2);

        return assignment.Variables.TryGetValue(key, out var variable) ? variable : defaultValue;
    }

    #endregion


    #region Public Control Functions - Publish / Refresh / Track

    public void Publish()
    {
        AsyncHelpers.RunSync(async () => await PublishAsync());
    }

    public async Task PublishAsync()
    {
        CheckNotClosed();

        await Flush().ConfigureUnboundContinuation();
    }

    public void Refresh()
    {
        AsyncHelpers.RunSync(async () => await RefreshAsync());
    }

    // Like the JavaScript SDK: throws when the context is not ready or is finalized,
    // and is a successful no-op on a failed context (a failed context is not recovered).
    public async Task RefreshAsync()
    {
        CheckReady(true);

        if (_failed) return;

        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) == 0)
            try
            {
                var data = await FetchContextData(_dataProvider).ConfigureUnboundContinuation();

                // Closed while the fetch was in flight: the context is sealed (and its
                // locks may already be disposed), so the late data is dropped.
                if (IsDisposing()) return;

                SetData(data);
                LogEvent(EventType.Refresh, data);
            }
            catch (Exception e)
            {
                LogError(e);
                throw;
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
    }

    public void Track(string goalName, Dictionary<string, object> properties)
    {
        CheckNotClosed();

        var achievement = new GoalAchievement
        {
            AchievedAt = _clock.Millis(),
            Name = goalName,
            Properties = properties == null ? null : new SortedDictionary<string, object>(properties)
        };

        try
        {
            Monitor.Enter(_eventLock);
            Interlocked.Increment(ref _pendingCount);
            _achievements.Add(achievement);
        }
        finally
        {
            Monitor.Exit(_eventLock);
        }

        LogEvent(EventType.Goal, achievement);

        SetTimeout();
    }

    #endregion


    #region Checks

    private void CheckNotClosed()
    {
        if (_closed) throw new InvalidOperationException("ABSmartly Context is closed");
        if (_closing > 0) throw new InvalidOperationException("ABSmartly Context is closing");
    }

    private void CheckReady(bool expectNotClosed)
    {
        if (!IsReady())
        {
            throw new InvalidOperationException("ABSmartly Context is not yet ready");
        }
        if (expectNotClosed)
        {
            CheckNotClosed();
        }
    }

    #endregion


    #region Timeout

    // A closed context has flushed for good (an event logger may have closed or disposed it during a
    // read), so it starts no publish timer.
    private void SetTimeout()
    {
        if (!IsReady()) return;
        if (_timeout != null) return;

        try
        {
            Monitor.Enter(_timeoutLock);

            if (_timeout != null || _closed) return;

            _timeout = new CancellationTokenSource();
            var token = _timeout.Token;

            var task = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(_publishDelay, token).ConfigureUnboundContinuation();
                    await Flush().ConfigureUnboundContinuation();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e)
                {
                    _logger?.LogError(e, "Error during flush timeout");
                }
            }, token);

            task.ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception != null)
                {
                    _logger?.LogError(t.Exception, "Unhandled exception in flush timeout task");
                }
            }, TaskContinuationOptions.OnlyOnFaulted);
        }
        finally
        {
            Monitor.Exit(_timeoutLock);
        }
    }

    private void ClearTimeout()
    {
        lock (_timeoutLock)
        {
            if (_timeout == null) return;
            _timeout.Cancel();
            _timeout.Dispose();
            _timeout = null;
        }
    }

    #endregion

    #region RefreshTimer

    private void SetRefreshTimer()
    {
        if (_refreshInterval <= 0 || _refreshTimer != null) return;
        if (IsDisposing()) return;

        try
        {
            Monitor.Enter(_refreshTimerLock);

            if (_refreshTimer != null) return;

            _refreshTimer = new CancellationTokenSource();
            var token = _refreshTimer.Token;

            var task = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(_refreshInterval, token).ConfigureUnboundContinuation();
                        await RefreshAsync().ConfigureUnboundContinuation();
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception e)
                    {
                        _logger?.LogError(e, "Error during refresh timer");
                    }
                }
            }, token);

            task.ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception != null)
                {
                    _logger?.LogError(t.Exception, "Unhandled exception in refresh timer task");
                }
            }, TaskContinuationOptions.OnlyOnFaulted);
        }
        finally
        {
            Monitor.Exit(_refreshTimerLock);
        }
    }

    private void ClearRefreshTimer()
    {
        if (_refreshTimer == null)
            return;

        try
        {
            Monitor.Enter(_refreshTimerLock);
            if (_refreshTimer == null) return;

            _refreshTimer.Cancel();
            _refreshTimer.Dispose();
            _refreshTimer = null;
        }
        finally
        {
            Monitor.Exit(_refreshTimerLock);
        }
    }

    #endregion

    #region Data

    private void SetData(ContextData data)
    {
        var index = new Dictionary<string, ExperimentVariables>();
        var indexVariables = new Dictionary<string, List<ExperimentVariables>>();
        var contextCustomFields = new Dictionary<string, Dictionary<string, ContextCustomFieldValue>>();

        Dictionary<int, Experiment> holdoutsById = null;
        if (data.Holdouts != null)
        {
            foreach (var holdout in data.Holdouts)
            {
                if (holdout?.Split is { Length: > 0 }) (holdoutsById ??= new Dictionary<int, Experiment>())[holdout.Id] = holdout;
            }
        }

        foreach (var experiment in data.Experiments)
        {
            var experimentVariables = new ExperimentVariables
            {
                Data = experiment,
                Variables = new List<Dictionary<string, object>>(experiment.Variants.Length),
                Holdouts = IsSwitchback(experiment) ? null : ResolveHoldouts(experiment.HoldoutIds, holdoutsById)
            };
            if (IsSwitchback(experiment))
            {
                experimentVariables.SwitchbackSources = SwitchbackServing.Sources(experiment.SwitchbackClusters);
                experimentVariables.LinkedUnitTypes =
                    experimentVariables.SwitchbackSources?.Select(source => source.Key).ToArray();
            }

            foreach (var variant in experiment.Variants)
                if (variant.Config != null && !string.IsNullOrWhiteSpace(variant.Config))
                {
                    try
                    {
                        var variables = _variableParser.Parse(this, experiment.Name, variant.Name, variant.Config);

                        if (variables != null)
                        {
                            foreach (var key in variables.Keys)
                            {
                                if (!indexVariables.TryGetValue(key, out var list))
                                {
                                    list = new List<ExperimentVariables>();
                                    indexVariables[key] = list;
                                }
                                if (list.Find(ev => ev.Data.Id == experiment.Id) == null)
                                {
                                    var insertAt = list.FindIndex(ev => ev.Data.Id > experiment.Id);
                                    if (insertAt < 0) list.Add(experimentVariables);
                                    else list.Insert(insertAt, experimentVariables);
                                }
                            }
                            experimentVariables.Variables.Add(variables);
                        }
                        else
                        {
                            _logger?.LogWarning("Variable parser returned null for experiment '{ExperimentName}', variant '{VariantName}'", experiment.Name, variant.Name);
                            experimentVariables.Variables.Add(new Dictionary<string, object>());
                        }
                    }
                    catch (Exception e)
                    {
                        _logger?.LogError(e, "Failed to parse variables for experiment '{ExperimentName}', variant '{VariantName}'", experiment.Name, variant.Name);
                        experimentVariables.Variables.Add(new Dictionary<string, object>());
                    }
                }
                else
                {
                    experimentVariables.Variables.Add(new Dictionary<string, object>());
                }

            experimentVariables.AssignmentRules = ParseAssignmentRules(experiment);

            index[experiment.Name] = experimentVariables;

            if (experiment.CustomFieldValues == null) continue;

            var experimentCustomFields = new Dictionary<string, ContextCustomFieldValue>();
            foreach (var customFieldValue in experiment.CustomFieldValues)
            {
                var value = new ContextCustomFieldValue
                {
                    Type = customFieldValue.Type
                };

                if (customFieldValue.Value != null)
                {
                    try
                    {
                        var customValue = customFieldValue.Value;

                        if (customFieldValue.Type.StartsWith("json"))
                        {
                            // Through the configured parser, as 1.3.0 and Java
                            // (variableParser.parse): a consumer's custom IVariableParser
                            // keeps control of JSON custom fields. Only the exact built-in
                            // type takes the full-value path (see
                            // DefaultVariableParser.ParseCustomFieldValue for the supported
                            // JSON kinds). A consumer subclass of DefaultVariableParser
                            // reimplementing IVariableParser.Parse stays a configured parser
                            // and keeps control through Parse, so its custom-field
                            // transformation is not silently replaced by built-in parsing.
                            if (_variableParser.GetType() == typeof(DefaultVariableParser))
                            {
                                value.Value = ((DefaultVariableParser)_variableParser).ParseCustomFieldValue(
                                    experiment.Name, customFieldValue.Name, customValue);
                            }
                            else
                            {
                                value.Value = _variableParser.Parse(this, experiment.Name, customFieldValue.Name, customValue);
                            }
                        }
                        else if(customFieldValue.Type.StartsWith("boolean"))
                        {
                            value.Value = Convert.ToBoolean(customValue);
                        }
                        else if(customFieldValue.Type.StartsWith("number"))
                        {
                            // Invariant culture: the payload is JSON-formatted ("1.5"), whatever
                            // the server's culture is.
                            value.Value = long.TryParse(customValue, NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out var longVal)
                                ? (object)longVal
                                : double.Parse(customValue, NumberStyles.Float, CultureInfo.InvariantCulture);
                        }
                        else
                        {
                            value.Value = customValue;
                        }
                    }
                    catch (Exception e)
                    {
                        _logger?.LogWarning(e, "Failed to convert custom field '{FieldName}' of type '{FieldType}' for experiment '{ExperimentName}'. Value: '{Value}'",
                            customFieldValue.Name, customFieldValue.Type, experiment.Name, customFieldValue.Value);
                        value.Value = null;
                    }
                }

                experimentCustomFields[customFieldValue.Name] = value;
            }

            contextCustomFields[experiment.Name] = experimentCustomFields;
        }

        try
        {
            _dataLock.EnterWriteLock();

            // A switchback keeps its generation while its identity is unchanged; any other transition
            // (a new grid, a unit definition, removal) gets a fresh one, so its next resolution drops
            // every slot of the old epoch.
            var hasSwitchbacks = false;
            foreach (var installed in index.Values)
            {
                if (!IsSwitchback(installed.Data)) continue;
                hasSwitchbacks = true;
                var previous = _index != null && _index.TryGetValue(installed.Data.Name, out var p) ? p : null;
                installed.SwitchbackGeneration = SameSwitchbackIdentity(previous, installed)
                    ? previous.SwitchbackGeneration
                    : ++_switchbackGenerationCounter;
            }

            if (hasSwitchbacks) _hasSwitchbacks = true;
            _index = index;
            _contextCustomFields = contextCustomFields;
            _indexVariables =
                new DictionaryLockableAdapter<string, List<ExperimentVariables>>(new LockableCollectionSlimLock(_dataLock),
                    indexVariables);
            _data = data;

            SetRefreshTimer();
        }
        finally
        {
            _dataLock.ExitWriteLock();
        }
    }

    // The installed holdouts an experiment's HoldoutIds refer to, sorted by id without duplicates.
    // Ids with no installed holdout are ignored; null when none is left.
    private static Experiment[] ResolveHoldouts(int[] holdoutIds, Dictionary<int, Experiment> holdoutsById)
    {
        if (holdoutIds == null || holdoutIds.Length == 0 || holdoutsById == null) return null;

        List<Experiment> resolved = null;
        foreach (var id in holdoutIds)
        {
            if (!holdoutsById.TryGetValue(id, out var holdout)) continue;
            (resolved ??= new List<Experiment>(holdoutIds.Length)).Add(holdout);
        }

        if (resolved == null) return null;

        // Sorted once, then deduplicated in place: linear-logarithmic in the number of ids.
        resolved.Sort((a, b) => a.Id.CompareTo(b.Id));
        var count = 1;
        for (var i = 1; i < resolved.Count; i++)
            if (resolved[i].Id != resolved[count - 1].Id) resolved[count++] = resolved[i];
        resolved.RemoveRange(count, resolved.Count - count);
        return resolved.ToArray();
    }

    private void SetDataFailed(Exception error = null)
    {
        try
        {
            _dataLock.EnterWriteLock();
            _index = new Dictionary<string, ExperimentVariables>();
            _indexVariables =
                new DictionaryLockableAdapter<string, List<ExperimentVariables>>(new LockableCollectionSlimLock(_dataLock));
            // Empty, not null, experiments: reads on a failed context (Experiments,
            // GetCustomFieldKeys) return empty instead of throwing.
            _data = new ContextData(Array.Empty<Experiment>());
            _failed = true;
            _failedError = error;
        }
        finally
        {
            _dataLock.ExitWriteLock();
        }
    }

    #endregion

    #region Log

    // As 1.3.0 and the Java SDK, event logger exceptions propagate to the caller,
    // except where they would change a publish outcome (see LogEventSafely).
    private void LogEvent(EventType eventType, object data)
    {
        _eventLogger?.HandleEvent(this, eventType, data);
    }

    // For the Publish event and a publish Error: a throwing logger must not turn a
    // delivered publish into a failure (which would resend the batch) or mask the
    // publish error, so its exception is logged and dropped, as Context.java flush().
    private void LogEventSafely(EventType eventType, object data)
    {
        try
        {
            LogEvent(eventType, data);
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "Context event logger threw while handling {EventType}", eventType);
        }
    }

    private void LogError(Exception error)
    {
        LogEvent(EventType.Error, error.Message);
    }

    #endregion


    #region Close & Dispose

    // Concurrent callers share one close attempt. If the final publish fails, the
    // context stays open with its events queued and the error is rethrown, so a
    // later Close/Dispose retries the publish (as closeAsync() in the Java SDK).
    //
    // The attempt is settled (closed, or reset for a retry) before any event logger
    // callback runs, so a logger that synchronously hands Close()/Dispose() to another
    // thread and waits for it cannot wait on this attempt.
    private Task CloseAsync() => CloseAsync(true);

    private async Task CloseAsync(bool waitForOutstanding)
    {
        if (_closed) return;

        // Called back from this context's own close: by the publisher during the
        // final flush, or synchronously by the event logger it notifies. A no-op, as
        // the _closing guard in 1.3.0: waiting would deadlock, retrying would recurse.
        if (_inCloseFlush.Value || ReferenceEquals(t_notifyingClose, this)) return;

        TaskCompletionSource<bool> attempt;
        bool owner;
        lock (_closeLock)
        {
            if (_closed) return;
            owner = _closeAttempt == null;
            if (owner)
                _closeAttempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            attempt = _closeAttempt;
        }

        if (!owner)
        {
            // Called from a publisher callback whose publication is still in flight while
            // another close is under way: that close waits for this publication, so
            // waiting for it here would deadlock. A no-op, as a close called back during
            // the close's own flush.
            if (HasOwnOutstandingPublication()) return;

            // A synchronous Close()/Dispose() on a thread with a SynchronizationContext
            // (UI, classic ASP.NET) blocks that thread. The close in progress may be
            // waiting for a publication whose continuation needs this thread, so joining
            // it here could deadlock: return without waiting, as a second close did in
            // 1.3.0. The close in progress finishes the job (and keeps failed events
            // retryable); use FinalizeAsync/DisposeAsync to wait for it on such threads.
            if (!waitForOutstanding) return;

            await attempt.Task.ConfigureUnboundContinuation();
            return;
        }

        // Set under _eventLock, so a flush either detached its batch before this point
        // (and is registered as outstanding below) or sees the close and leaves the batch.
        lock (_eventLock) Interlocked.Exchange(ref _closing, 1);
        ClearRefreshTimer();

        // A publication started before this close may still fail and restore its
        // events: wait for it, so they are retried by the flush below (or, if that
        // fails too, the context stays open and they remain retryable).
        if (waitForOutstanding) await WaitForOutstandingPublishes().ConfigureUnboundContinuation();

        // Publications this caller cannot wait for remain: its own (a publisher closing
        // its context), or any, for a synchronous Close()/Dispose() on a thread with a
        // SynchronizationContext. The events queued now are still published before the
        // caller returns (an app may exit right after Dispose()), as the close's own
        // flush. Sealing now could strand the outstanding publications' events if they
        // fail, so the close then stays in progress and finishes in the background once
        // they settle, retrying any events they restore. The caller returns without
        // waiting for them (waiting could deadlock); FinalizeAsync or DisposeAsync from
        // elsewhere waits for the whole close.
        FlushOutcome earlier = default;
        if (HasOutstandingPublishes())
        {
            earlier = await FlushForCloseAsync().ConfigureUnboundContinuation();
            if (earlier.Error != null)
            {
                SettleCloseAttempt(attempt, earlier);
                ReportCloseOutcome(default, null, earlier, false, false);
                return;
            }

            if (HasOutstandingPublishes())
            {
                // Its Publish event is reported once the attempt settles, as any close
                // observer: a logger that hands a close to another thread and waits for
                // it must not find this attempt still in progress.
                _ = CompleteCloseWhenPublishesSettle(attempt, earlier);
                return;
            }
        }

        await CompleteCloseAsync(attempt, earlier).ConfigureUnboundContinuation();
    }

    private bool HasOutstandingPublishes()
    {
        lock (_eventLock) return _inFlightPublishes.Count > 0;
    }

    private Task CompleteCloseWhenPublishesSettle(TaskCompletionSource<bool> attempt, FlushOutcome earlier) =>
        Task.Run(async () =>
        {
            // A fresh flow: not part of the publisher callback or close that started it.
            _publishScope.Value = null;
            _inCloseFlush.Value = false;
            try
            {
                await WaitForOutstandingPublishes().ConfigureUnboundContinuation();
                await CompleteCloseAsync(attempt, earlier).ConfigureUnboundContinuation();
            }
            catch (Exception)
            {
                // Reported through the event logger (Error); the attempt carries it to
                // any waiter, and the context stays open with its events retryable.
            }
        });

    // Publishes what is pending, then seals the context or, if that fails, leaves it
    // open for a retry, and notifies the event logger (first of an earlier successful
    // flush of this close, if any).
    // Events queued while the close's flush was publishing (by an event logger called back during
    // a read, or a read already past its checks) are published by a further flush before sealing,
    // so a successful close never leaves any pending.
    private async Task CompleteCloseAsync(TaskCompletionSource<bool> attempt, FlushOutcome earlier)
    {
        List<PublishEvent> drained = null;
        while (true)
        {
            var outcome = await FlushForCloseAsync().ConfigureUnboundContinuation();
            if (outcome.Error == null && !TrySealDrained())
            {
                if (outcome.Delivered != null) (drained ??= new List<PublishEvent>()).AddRange(outcome.Delivered);
                continue;
            }

            var disposeLocks = SettleCloseAttempt(attempt, outcome);
            ReportCloseOutcome(earlier, drained, outcome, true, disposeLocks);
            return;
        }
    }

    // Seals the context if nothing is pending, under _eventLock, where exposures are queued: one
    // queued before is flushed first, one queued after sees the context closed.
    private bool TrySealDrained()
    {
        lock (_eventLock)
        {
            if (_pendingCount > 0) return false;
            lock (_closeLock) _closed = true;
        }

        // A logger that started this close may have scheduled a timer while it was in progress. Taken
        // under _timeoutLock, where SetTimeout checks _closed, so no timer outlives the seal.
        ClearTimeout();

        return true;
    }

    // The close's own flush: it takes the batch while the close is in progress, and a
    // close called back from its publisher is a no-op.
    private async Task<FlushOutcome> FlushForCloseAsync()
    {
        if (_pendingCount <= 0) return default;

        _inCloseFlush.Value = true;
        try
        {
            return await FlushCore().ConfigureUnboundContinuation();
        }
        finally
        {
            _inCloseFlush.Value = false;
        }
    }

    // Settles the attempt before any observer runs: a logger that hands Close()/Dispose()
    // to another thread and waits for it then finds the context closed, or (after a
    // failure) starts a fresh attempt, instead of waiting on this one. Returns whether
    // the locks must now be disposed.
    private bool SettleCloseAttempt(TaskCompletionSource<bool> attempt, FlushOutcome outcome)
    {
        if (outcome.Error != null)
        {
            // As Java: the context stays open for a retry, without a refresh timer.
            lock (_closeLock)
            {
                _closeAttempt = null;
                Interlocked.Exchange(ref _closing, 0);
            }

            attempt.TrySetException(outcome.Error);
            // Waiters, if any, observe the error; without them it must not surface
            // as an UnobservedTaskException.
            _ = attempt.Task.Exception;
            return false;
        }

        bool disposeLocks;
        lock (_closeLock)
        {
            Interlocked.Exchange(ref _closing, 0);
            disposeLocks = _disposeAfterClose;
        }

        attempt.TrySetResult(true);
        return disposeLocks;
    }

    private void ReportCloseOutcome(FlushOutcome earlier, List<PublishEvent> drained, FlushOutcome outcome,
        bool logClose, bool disposeLocks)
    {
        var previous = t_notifyingClose;
        t_notifyingClose = this;
        try
        {
            LogPublishes(earlier);
            if (drained != null)
                foreach (var published in drained) LogEventSafely(EventType.Publish, published);
            ReportFlush(outcome);
            if (logClose) LogEvent(EventType.Close, null);
        }
        finally
        {
            t_notifyingClose = previous;

            if (disposeLocks) RequestDisposeLocks();
        }
    }

    // After a Dispose: disposes the locks if the context is closed, or, while a close is
    // in progress that this Dispose did not wait for, asks that close to dispose them.
    private void DisposeLocksAfterClose()
    {
        lock (_closeLock)
        {
            if (!_closed)
            {
                if (_closeAttempt != null) _disposeAfterClose = true;
                return;
            }
        }

        RequestDisposeLocks();
    }

    // Finalizes the context (publishes pending events, then seals it) without
    // releasing its locks, so units, attributes and experiments stay readable.
    public Task FinalizeAsync() => CloseAsync();

    public void Close()
    {
        var wait = CanBlockOnOutstandingPublishes();
        AsyncHelpers.RunSync(async () => await CloseAsync(wait));
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    // Public (as in 1.3.0) for binary compatibility.
    public void Dispose(bool disposing)
    {
        if (disposing)
        {
            var wait = CanBlockOnOutstandingPublishes();
            AsyncHelpers.RunSync(async () => await CloseAsync(wait));

            DisposeLocksAfterClose();
        }
    }

    private void RequestDisposeLocks()
    {
        lock (_closeLock)
        {
            if (_settlingLoad)
            {
                _locksDisposePending = true;
                return;
            }
        }

        DisposeLocks();
    }

    private void DisposeLocks()
    {
        lock (_closeLock)
        {
            if (_locksDisposed) return;
            _locksDisposed = true;
        }

        _dataLock?.Dispose();
        _contextLock?.Dispose();
        ClearTimeout();
        ClearRefreshTimer();
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureUnboundContinuation();

        DisposeLocksAfterClose();
        if (!_closed) return;

        Dispose(false);
        GC.SuppressFinalize(this);
    }

    #endregion


    #region Helper classes

    public class ExperimentVariables
    {
        public Experiment Data { get; set; }
        public List<Dictionary<string, object>> Variables { get; set; }

        // Data.AssignmentRules parsed once when the data is installed (null when there are none).
        internal AudienceMatcher.ParsedRules AssignmentRules { get; set; }

        // The holdouts covering the experiment, sorted by id; null when none is installed.
        internal Experiment[] Holdouts { get; set; }

        // A switchback's linked unit types and parsed attribute paths, in declared order; null for a
        // unit experiment and for a missing, empty or unreadable cluster map (the legacy path).
        internal KeyValuePair<string, SwitchbackAttributePath>[] SwitchbackSources { get; set; }

        // SwitchbackSources' unit types, projected once per installed definition. Queued exposures
        // share this array, which is never mutated.
        internal string[] LinkedUnitTypes { get; set; }

        // Carried over from the previous data while the switchback identity is unchanged (see
        // SameSwitchbackIdentity), otherwise fresh. Unused for unit experiments.
        internal long SwitchbackGeneration { get; set; }
    }

    public class ContextCustomFieldValue
    {
        public string Name { get; set; }
        public string Type { get; set; }
        public object Value { get; set; }
    }

    public class Assignment
    {
        public int Exposed;

        public Dictionary<string, object> Variables = new();
        public int Id { get; set; }
        public int Iteration { get; set; }
        public int FullOnVariant { get; set; }
        public string Name { get; set; }
        public string UnitType { get; set; }
        public double[] TrafficSplit { get; set; }
        public int Variant { get; set; }
        public bool Assigned { get; set; }
        public bool Overridden { get; set; }
        public bool Eligible { get; set; }
        public bool FullOn { get; set; }
        public bool Custom { get; set; }

        public bool AudienceMismatch { get; set; }
        public int AttrsSeq { get; set; }

        // The variant was set by a matching assignment rule. It wins over the audience, traffic,
        // full-on and custom assignments; the exposure is flagged so the collector excludes it
        // from analysis.
        internal bool RuleOverride { get; set; }
        // The assignmentRules string this assignment was resolved against (the environment is
        // fixed for the context's lifetime), so a refresh that changes the rules makes it stale.
        internal string RuleKey { get; set; }
        // A split rule matched while the experiment's unit was not set, so the experiment's own
        // no-unit variant was given instead of randomizing.
        internal bool RuleMissingUnit { get; set; }

        // Only no-unit split decisions need a shared pin across coverage exposure batches.
        internal RuleUnitPin RuleUnitPin;

        // Allocated only for a covered experiment.
        internal HoldoutState Holdout;

        // Held out by one of the experiment's holdouts (and no rule matched): control values, not
        // assigned, and no exposure of its own.
        internal bool Suppressed => Holdout?.Suppressed == true;
        // The holdouts the assignment was resolved against and their decisions, in the same order;
        // a null decision means the experiment's unit was missing. Null when it has no holdouts.
        internal Experiment[] Holdouts => Holdout?.Holdouts;
        internal Assignment[] HoldoutAssignments => Holdout?.HoldoutAssignments;
        // For a holdout's own assignment: the split length its arm was drawn from.
        internal int HoldoutArmCount;

        internal SwitchbackState Switchback;
    }

    internal sealed class SwitchbackState
    {
        // Read once per slot: a slot rebuilt in the same epoch reuses it, unless no linked unit was
        // set then. The exposure is stamped with ServingReadAt.
        public SwitchbackServing Serving;
        public long ServingReadAt;
        // The number of context units when Serving was read; its exposure is published with them
        // when a linked unit (LinkedUnitTypes) is set later.
        public int ServingUnitCount;
        public string[] LinkedUnitTypes;
        public bool Silent;
        public int? CustomAssignment;
    }

    // Lifecycle of one switchback experiment's cache slots: the bare-name slot (pre-anchor or an
    // unservable grid) and its period slots, all created under one generation. Indices from different
    // generations are never compared: a changed start or period length re-maps them.
    private sealed class SwitchbackEpoch
    {
        public SwitchbackEpoch(long generation)
        {
            Generation = generation;
        }

        public long Generation { get; }
        public SortedSet<long> Periods { get; } = new();
    }

    internal sealed class HoldoutState
    {
        public bool Suppressed;
        public Experiment[] Holdouts;
        public Assignment[] HoldoutAssignments;
    }

    internal sealed class RuleUnitPin
    {
        internal int Reservations;
        internal int Queued;
        internal bool IsPinned => Volatile.Read(ref Queued) != 0 || Volatile.Read(ref Reservations) != 0;
    }

    #endregion
}