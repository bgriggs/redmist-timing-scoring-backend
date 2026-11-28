using BigMission.Shared.Utilities;
using MessagePack;
using Microsoft.EntityFrameworkCore;
using RedMist.Backend.Shared;
using RedMist.Database;
using RedMist.Database.Models;
using RedMist.EventProcessor.EventStatus.PositionEnricher;
using RedMist.EventProcessor.EventStatus.SessionMonitoring.Metrics;
using RedMist.EventProcessor.Models;
using RedMist.TimingCommon.Extensions;
using RedMist.TimingCommon.Models;
using RedMist.TimingCommon.Models.Mappers;
using StackExchange.Redis;
using System.Text.Json;

namespace RedMist.EventProcessor.EventStatus.SessionMonitoring;

/// <summary>
/// Tracks the current session for an event, updating its last updated timestamp and finalizing it when it ends.
/// This could be triggered by either a session change message or by detecting the end of a session at the end of an event
/// where no new session is started. Also runs as a background service to monitor for session finalization.
/// </summary>
public class SessionMonitor : BackgroundService
{
    public int SessionId { get; private set; }
    private ILogger Logger { get; }

    private readonly Debouncer lastUpdatedDebouncer = new(TimeSpan.FromMilliseconds(1500));
    private readonly int eventId;
    private readonly IDbContextFactory<TsContext> tsContext;
    private readonly SessionContext sessionContext;
    private readonly IConnectionMultiplexer cacheMux;
    private readonly ISessionMetricsDeriver metricsDeriver;
    private readonly TimeProvider timeProvider;
    private readonly static Flags[] activeSessionFlags = [Flags.White, Flags.Green, Flags.Yellow, Flags.Purple35];
    private readonly static Flags[] finishedSessionFlags = [Flags.Checkered];
    private TimeSpan? finishingStartedTimestamp;
    private TimeSpan? finishingEventLastTimestamp;
    private readonly Dictionary<string, CarPosition> checkeredCarPositionsLookup = [];
    private int lastCheckeredChangedCount;
    private TimeSpan? lastCheckeredChangedCountTimestamp;
    private Session? lastSession;
    private SessionState? last = null;
    public event Action? FinalizedSession;

    /// <summary>
    /// Results whose save failed, kept for the next pass of the finish check to try again.
    /// </summary>
    private readonly Queue<FinishedSession> unsavedResults = [];
    private readonly Lock unsavedResultsGate = new();

    /// <summary>
    /// Beyond this the oldest is dropped. Each entry holds a whole session's state, so an event
    /// that cannot reach its database must not accumulate them without limit.
    /// </summary>
    private const int MaxUnsavedResults = 4;

    /// <summary>
    /// Whether this process has taken ownership of a session yet. Only the first session change after
    /// startup can be a resume; every one after that is a real session change. See <see cref="ProcessAsync(int, CancellationToken)"/>.
    /// </summary>
    private bool hasAdoptedSession;

    /// <summary>
    /// Sessions whose written-out results are still missing their lap-log metrics, and the moment
    /// each stops being retried. See <see cref="CompletePendingLapMetrics"/>.
    /// </summary>
    private readonly Dictionary<int, DateTime> pendingLapMetrics = [];
    private readonly Lock pendingLapMetricsGate = new();

    /// <summary>
    /// How long a session keeps being offered to <see cref="CompletePendingLapMetrics"/> before its
    /// lap-log metrics are given up on. Long enough to cover a logger that has fallen behind, or a
    /// feed still sending laps for a session it has already finished - both of which happen, and
    /// both of which resolve within a couple of minutes - and short enough that a session which
    /// never converges stops costing a query every pass.
    /// </summary>
    private static readonly TimeSpan LapMetricsWindow = TimeSpan.FromMinutes(5);


    public SessionMonitor(IConfiguration configuration, IDbContextFactory<TsContext> tsContext, ILoggerFactory loggerFactory,
        SessionContext sessionContext, IConnectionMultiplexer cacheMux, ISessionMetricsDeriver metricsDeriver,
        TimeProvider? timeProvider = null)
    {
        Logger = loggerFactory.CreateLogger(GetType().Name);
        eventId = configuration.GetValue("event_id", 0);
        this.tsContext = tsContext;
        this.sessionContext = sessionContext;
        this.cacheMux = cacheMux;
        this.metricsDeriver = metricsDeriver;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        cacheMux.ConnectionRestored += CacheMux_ConnectionRestoredAsync;
    }


    public async Task ProcessAsync(TimingMessage tm)
    {
        if (tm.Type != Consts.EVENT_SESSION_CHANGED_TYPE)
            return;

        lastSession = JsonSerializer.Deserialize<Session>(tm.Data);
        if (lastSession != null)
        {
            await ProcessAsync(lastSession.Id, sessionContext.CancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            sessionContext.SetSessionClassMetadata();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error setting session class metadata");
        }

        await EnsureEventShutdownSubscriptionAsync();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                await RunCheckForFinishedAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error reading event status stream");
            }
        }
    }

    public async Task RunCheckForFinishedAsync(CancellationToken stoppingToken)
    {
        FinishedSession? finished = null;

        using (await sessionContext.SessionStateLock.AcquireReadLockAsync(stoppingToken))
        {
            // One snapshot serves both the comparison and the next pass's baseline, so the state is
            // taken apart once. The read lock holds the whole processing pipeline off, so this block
            // is kept to the work that genuinely needs a still session state.
            var current = SessionStateMapper.PatchToEntity(SessionStateMapper.ToPatch(sessionContext.SessionState));
            if (last != null)
                finished = CheckForFinished(last, current);

            last = current;
        }

        // This loop is also what gets earlier results in after a database outage; the session that
        // owned them has long since ended, so nothing else will come back for them. Retried before
        // this pass's own save so the queue stays in the order the sessions finished, and so a save
        // that fails here is not immediately tried again against a database that just refused it.
        RetryUnsavedResults();

        // Writing the results out is several database round trips and a synchronous Redis read. It
        // happens once per session, but that once is the checkered flag - the moment the feed is
        // least able to afford the pipeline being blocked - so it runs on the captured copy with
        // the lock released.
        if (finished != null)
            SaveOrKeepForRetry(finished);

        // Runs after this pass's save so a session that has just been written out and could not
        // reach its lap log gets its first retry on the next pass rather than immediately.
        CompletePendingLapMetrics();
    }

    private async void CacheMux_ConnectionRestoredAsync(object? sender, ConnectionFailedEventArgs e)
    {
        await EnsureEventShutdownSubscriptionAsync();
    }

    private async Task EnsureEventShutdownSubscriptionAsync()
    {
        try
        {
            var sub = cacheMux.GetSubscriber();
            await sub.UnsubscribeAsync(new RedisChannel(Consts.EVENT_SHUTDOWN_SIGNAL, RedisChannel.PatternMode.Literal));
            var ch = await sub.SubscribeAsync(new RedisChannel(Consts.EVENT_SHUTDOWN_SIGNAL, RedisChannel.PatternMode.Literal));
            ch.OnMessage(HandleEventShutdown);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error ensuring event shutdown subscription");
        }
    }

    /// <summary>
    /// Takes the session change. The caller must hold the session context's write lock: the session
    /// is adopted on the context from here, and it is adopted inline precisely so that no record can
    /// be applied between the change and the reset.
    /// </summary>
    public async Task ProcessAsync(int sessionId, CancellationToken stoppingToken = default)
    {
        if (sessionId == 999999)
            return;

        if (SessionId == sessionId)
        {
            _ = lastUpdatedDebouncer.ExecuteAsync(() => SaveLastUpdatedTimestampAsync(eventId, sessionId, stoppingToken), stoppingToken);
            return;
        }

        // The first session change after this process starts is normally the relay replaying its
        // cache, naming the session that was already running. Treating that as a new session
        // finalizes and re-creates it, which clears the lap history - and that history is the only
        // source of each car's last lap time on a restart, since the relay's cached data set does
        // not carry lap times at all. So adopt it as-is when the cache says it is the session we
        // were already on, and only take the destructive path for a genuinely new session.
        if (!hasAdoptedSession && await IsResumingSessionAsync(sessionId))
        {
            Logger.LogInformation("Resuming in-progress session {sessionId} for event {eventId}", sessionId, eventId);
            hasAdoptedSession = true;
            SessionId = sessionId;
            await SetSessionAsLiveAsync(eventId, sessionId);
            // Same value, but it renews the expiry so a long event surviving several restarts does
            // not age its own marker out and lose the ability to tell a resume from a new session.
            await SaveCurrentSessionAsync(sessionId);
            if (lastSession != null)
                await sessionContext.ResumeSessionWithLockHeldAsync(sessionId, lastSession.Name);
            return;
        }

        // New session
        Logger.LogInformation("New session {sessionId} received for event {eventId}", sessionId, eventId);
        hasAdoptedSession = true;

        // Retire the outgoing session's lap history before anything else. A caller that did not
        // supply a session (so there is no adoption below) still has to drop it, or the previous
        // session's lap times would be restored onto the new session's cars. The adoption clears it
        // again; this is idempotent.
        await sessionContext.ClearLapHistoryAsync();

        // Finalize the previous session. This reads the outgoing session's state, so it has to run
        // before the context is reset below.
        FinalizeSession();

        // Start the new session. Each of the steps below is guarded on its own, because none of them
        // gets a second attempt: the session id is set here, so every later session-change message
        // for this session takes the keep-alive path above and returns early. One of them failing -
        // a database blip is enough - must not carry off the others with it.
        ClearSession();
        SessionId = sessionId;

        // Adopt the session on the context inline rather than on a background task. The caller holds
        // the pipeline's write lock, so nothing can be applied in between - whereas a deferred reset
        // races the relay's cached data set, which arrives immediately behind this message, and wipes
        // the field it had already rebuilt.
        if (lastSession != null)
        {
            try
            {
                await sessionContext.NewSessionWithLockHeldAsync(sessionId, lastSession.Name);
                sessionContext.SetSessionClassMetadata();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error adopting session {sessionId} on the session context", sessionId);
            }
        }

        // Which session is live drives what the events API hands clients, so a failure here would
        // leave them pointed at the session that just finished.
        try
        {
            await SetSessionAsLiveAsync(eventId, sessionId);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error marking session {sessionId} as live for event {eventId}", sessionId, eventId);
        }

        // Guarded internally. Without it a later restart cannot tell a resume from a new session and
        // takes the destructive path, losing the lap history.
        await SaveCurrentSessionAsync(sessionId);
    }

    /// <summary>
    /// Whether the incoming session is the one this event was already running when the process
    /// stopped, rather than a genuinely new session. Both arrive as the same session-change message,
    /// so the answer comes from the session id cached when the session was adopted.
    /// </summary>
    private async Task<bool> IsResumingSessionAsync(int sessionId)
    {
        try
        {
            var cache = cacheMux.GetDatabase();
            var cached = await cache.StringGetAsync(string.Format(Consts.EVENT_CURRENT_SESSION, eventId));
            return !cached.IsNullOrEmpty && int.TryParse(cached.ToString(), out var cachedSessionId) && cachedSessionId == sessionId;
        }
        catch (Exception ex)
        {
            // Falling through to the new-session path costs the lap history, which is recoverable
            // a lap later; guessing the other way would keep a stale session's data indefinitely.
            Logger.LogError(ex, "Error reading cached session for event {eventId}", eventId);
            return false;
        }
    }

    private async Task SaveCurrentSessionAsync(int sessionId)
    {
        try
        {
            var cache = cacheMux.GetDatabase();
            await cache.StringSetAsync(string.Format(Consts.EVENT_CURRENT_SESSION, eventId), sessionId, TimeSpan.FromDays(7));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error caching current session {sessionId} for event {eventId}", sessionId, eventId);
        }
    }

    protected void ClearSession()
    {
        SessionId = 0;
        finishingStartedTimestamp = null;
        finishingEventLastTimestamp = null;
        checkeredCarPositionsLookup.Clear();
        lastCheckeredChangedCount = 0;
        lastCheckeredChangedCountTimestamp = null;
        last = null;
    }

    protected virtual async Task SaveLastUpdatedTimestampAsync(int eventId, int sessionId, CancellationToken stoppingToken = default)
    {
        using var db = await tsContext.CreateDbContextAsync(stoppingToken);
        await db.Sessions
            .Where(s => s.EventId == eventId && s.Id == sessionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                s => s.LastUpdated,
                DateTime.UtcNow), stoppingToken);
    }


    protected virtual async Task SetSessionAsLiveAsync(int eventId, int sessionId)
    {
        using var db = tsContext.CreateDbContext();

        // Set all sessions as not live for this event, then set the specific session as live
        // This is done in a single SQL UPDATE statement for efficiency
        await db.Sessions
            .Where(s => s.EventId == eventId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(
                s => s.IsLive,
                s => s.Id == sessionId));
    }

    /// <summary>
    /// Looks at the last and current status to for flag status changes and subsequent car finishing or event status stopping.
    /// </summary>
    /// <returns>
    /// The session that ended, or null if none did. The results are handed back rather than written
    /// here: this runs under the session-state lock, and persisting them is slow enough that the
    /// caller wants the lock released first.
    /// </returns>
    public FinishedSession? CheckForFinished(SessionState last, SessionState current)
    {
        FinishedSession? finished = null;

        // See if the event is in the process of finishing, i.e. last lap during checkered flag
        if (finishingStartedTimestamp is not null)
        {
            var eventTime = PositionMetadataProcessor.ParseRMTime(current.LocalTimeOfDay);
            var changes = GetCarCheckeredLapChangedCount(current.CarPositions);
            //Trace.WriteLine($"Session {SessionId} finishing in progress: {changes} cars completed checkered lap (last change count {lastCheckeredChangedCount})");

            // As cars continue to complete their final lap, update the checkered lap count/timestamp
            if (lastCheckeredChangedCount != changes)
            {
                lastCheckeredChangedCount = changes;
                lastCheckeredChangedCountTimestamp = eventTime;
            }
            // Check for finishing conditions: 60 seconds have passed since the last car's checkered lap change
            else if (lastCheckeredChangedCountTimestamp is not null &&
                eventTime - lastCheckeredChangedCountTimestamp > TimeSpan.FromSeconds(60))
            {
                Logger.LogInformation("Session {sessionId} finishing completed 60 seconds interval", SessionId);
                finished = EndSession();
            }
            // When event time stops changing, finalize the session
            else if (finishingEventLastTimestamp is not null && finishingEventLastTimestamp == eventTime)
            {
                Logger.LogInformation("Session {sessionId} finishing completed with event time stop", SessionId);
                finished = EndSession();
            }

            finishingEventLastTimestamp = eventTime;
        }
        // See if event status changed from active to finished
        else if (activeSessionFlags.Contains(last.CurrentFlag) &&
            finishedSessionFlags.Contains(current.CurrentFlag))
        {
            Logger.LogInformation("Session {sessionId} finishing started", SessionId);

            foreach (var carPosition in current.CarPositions)
            {
                if (carPosition.Number != null)
                {
                    // Make deep copy of car so that we can track changes
                    var mp = MessagePackSerializer.Serialize(carPosition);
                    var copy = MessagePackSerializer.Deserialize<CarPosition>(mp);
                    checkeredCarPositionsLookup[carPosition.Number] = copy;
                }
            }

            finishingStartedTimestamp = PositionMetadataProcessor.ParseRMTime(current.LocalTimeOfDay);
        }

        return finished;
    }

    /// <summary>
    /// A session that has ended, together with the state to write out for it. The state is a copy
    /// taken while the session-state lock was held, so persisting it does not have to hold the lock
    /// and cannot be torn part way through by the pipeline applying the next message.
    /// </summary>
    /// <param name="SessionId">
    /// Carried explicitly because ending the session resets the monitor's own session id.
    /// </param>
    public sealed record FinishedSession(int SessionId, SessionState State);

    /// <summary>
    /// Closes the session out on this monitor and captures what needs writing. Persisting the
    /// returned state is left to the caller so it can happen with the lock released.
    ///
    /// Reads the session state, so the caller should hold the lock - the finish check and the
    /// pipeline both do. The shutdown signal does not, and takes the same chance of reading a
    /// half-applied state that it always has.
    /// </summary>
    private FinishedSession EndSession()
    {
        Logger.LogInformation("Finalizing session {sessionId}...", SessionId);

        // The results are taken from whichever state still answers to the session being closed: a
        // reset at the start of the next session moves the outgoing one to PreviousSessionState.
        var state = new SessionState();
        if (sessionContext.SessionState.SessionId == SessionId)
            state = sessionContext.SessionState;
        else if (sessionContext.PreviousSessionState.SessionId == SessionId)
            state = sessionContext.PreviousSessionState;

        var finished = new FinishedSession(SessionId, state.DeepCopy());

        ClearSession();
        FireFinalizedSession();
        return finished;
    }

    /// <summary>
    /// Get number of cars that finished checkered lap since the checkered flag was thrown.
    /// </summary>
    private int GetCarCheckeredLapChangedCount(List<CarPosition> currentPositions)
    {
        int changes = 0;
        foreach (var carPosition in currentPositions)
        {
            if (carPosition.Number != null &&
                checkeredCarPositionsLookup.TryGetValue(carPosition.Number, out var checkeredPos) &&
                carPosition.LastLapCompleted != checkeredPos.LastLapCompleted)
            {
                changes++;
            }
        }

        return changes;
    }

    /// <summary>
    /// Ends the session and writes its results out in one go, for a caller that has nowhere to
    /// release the lock in between - the pipeline, which holds the write lock for the whole message,
    /// and the shutdown signal, which does not hold it at all.
    ///
    /// Does not throw: the pipeline calls this part way through adopting the next session, and an
    /// escape would leave the monitor on the old session with the context never reset.
    /// </summary>
    protected void FinalizeSession()
    {
        try
        {
            SaveOrKeepForRetry(EndSession());
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error finalizing session {sessionId}", SessionId);
        }
    }

    /// <summary>
    /// Writes the results out, keeping them for a later attempt if that fails. A session ends once,
    /// and this class is the only thing that ever writes SessionResults, so a database that happens
    /// to be unreachable at the checkered flag would otherwise lose the session outright.
    /// </summary>
    private void SaveOrKeepForRetry(FinishedSession finished)
    {
        if (PersistFinishedSession(finished))
            return;

        lock (unsavedResultsGate)
        {
            unsavedResults.Enqueue(finished);
            while (unsavedResults.Count > MaxUnsavedResults)
            {
                var dropped = unsavedResults.Dequeue();
                Logger.LogError("Giving up on the results for session {sessionId}; {count} sessions are already waiting to be saved.",
                    dropped.SessionId, MaxUnsavedResults);
            }
        }
    }

    /// <summary>
    /// Retries results left over from an earlier attempt. Stops at the first one that still fails,
    /// rather than working through the rest against a database that is evidently still down.
    /// </summary>
    private void RetryUnsavedResults()
    {
        while (true)
        {
            FinishedSession pending;
            lock (unsavedResultsGate)
            {
                if (!unsavedResults.TryDequeue(out var next))
                    return;
                pending = next;
            }

            if (PersistFinishedSession(pending))
                continue;

            lock (unsavedResultsGate)
            {
                // Back to the front: it was the oldest, and it stays the oldest.
                var rest = unsavedResults.ToArray();
                unsavedResults.Clear();
                unsavedResults.Enqueue(pending);
                foreach (var item in rest)
                    unsavedResults.Enqueue(item);
            }
            return;
        }
    }

    /// <summary>
    /// Whether a finished session has anything worth keeping results for.
    ///
    /// The timing system announces a scratch run of its own at every run change - Orbits sends
    /// $B,95,"&lt;name of the run that is ending&gt;" - and that arrives here as a session change like any
    /// other, so the scratch run becomes a session in its own right. It is normally superseded by the
    /// real run a moment later, but when it is the last one of an event nothing is ever applied to it,
    /// and writing its results out leaves a second, empty entry beside the real one on the event's
    /// results list.
    ///
    /// Having a field is not enough on its own. The scratch run is picked up like any other session,
    /// and the relay's cached data set lands immediately behind the session change and rebuilds the
    /// entry list and the car positions on it - names and numbers, but no laps and no flags. So the
    /// session also has to show that it actually ran: a car that completed a lap, or a flag that was
    /// shown during it. A practice session whose transponders never produced a lap still saw the
    /// flags, so it is kept; a scratch run never sees either.
    ///
    /// The control log does not count towards it. It is cached per event rather than per session,
    /// so a session that never ran would still pick up a copy of the log belonging to the session
    /// that really ran - it is carried over to that session instead, by
    /// <see cref="CarryControlLogForward"/>. Flags are recorded in their own table, so a scratch run
    /// that saw a flag change but never a car has nothing of its own to lose.
    /// </summary>
    private static bool HasSomethingToShow(SessionState? sessionState)
    {
        if (sessionState is null)
            return false;

        if (sessionState.CarPositions.Count == 0 && sessionState.EventEntries.Count == 0)
            return false;

        return CompletedLaps(sessionState) > 0
            || sessionState.FlagDurations.Any(f => f.Flag != Flags.Unknown);
    }

    /// <summary>
    /// How far the session got, as the laps completed across the whole field. Used to tell a
    /// snapshot of a session that ran from one of the same field before it ran: the counts of cars
    /// and entries are the same for both, so they cannot tell them apart.
    /// </summary>
    private static long CompletedLaps(SessionState sessionState)
    {
        long laps = 0;
        foreach (var car in sessionState.CarPositions)
        {
            if (car.LastLapCompleted > 0)
                laps += car.LastLapCompleted;
        }
        return laps;
    }

    /// <summary>
    /// Whether a newer snapshot of a session that already has results should replace them.
    ///
    /// The laps completed decide it when they differ: a session only ever moves forward, so the
    /// snapshot that got further is the more complete one, even if a car has dropped out of the
    /// feed since the earlier one was taken. Without this a lapless snapshot - the starting grid,
    /// or a scratch run picked up again on a later day under the same run number - matches a
    /// finished session on every count and replaces its results with an empty field.
    ///
    /// More laps is not enough by itself, though. A session picked up again after its checkered
    /// flag is rebuilt from the relay's cached data set, which restores the laps but starts the
    /// flags from nothing, so a car crossing the line once more would otherwise trade the saved
    /// flags for an extra lap. The newer snapshot must not have lost flags or entries.
    ///
    /// A lower lap total never replaces saved results, which means a scorer's correction that
    /// lands between two write-outs - a removed double passing, say - is not taken. That is
    /// deliberate: losing a finished race to a snapshot that got less far is the worse failure.
    ///
    /// When the laps are level the counts decide it, as before, so that a write which caught a
    /// half-built state does not replace a full set of results with it.
    /// </summary>
    private static bool ShouldReplaceSavedState(SessionState current, SessionState? saved)
    {
        if (saved is null)
            return true;

        var currentLaps = CompletedLaps(current);
        var savedLaps = CompletedLaps(saved);
        if (currentLaps != savedLaps)
        {
            return currentLaps > savedLaps
                && current.FlagDurations.Count >= saved.FlagDurations.Count
                && current.EventEntries.Count >= saved.EventEntries.Count;
        }

        return current.EventEntries.Count >= saved.EventEntries.Count
            && current.CarPositions.Count >= saved.CarPositions.Count
            && current.FlagDurations.Count >= saved.FlagDurations.Count;
    }

    /// <summary>
    /// The event's control log as it currently stands. Throws rather than returning what it has:
    /// the caller is about to write the results out, and a log that could not be read would be
    /// saved as an empty one over a session that may well have had entries.
    /// </summary>
    private List<ControlLogEntry> ReadControlLog()
    {
        var logCacheKey = string.Format(Consts.CONTROL_LOG, eventId);
        var cache = cacheMux.GetDatabase();
        var json = cache.StringGet(logCacheKey);
        if (json.IsNullOrEmpty)
            return [];

        var ccl = JsonSerializer.Deserialize<CarControlLogs>(json.ToString());
        return ccl?.ControlLogEntries ?? [];
    }

    /// <summary>
    /// Hands the control log to the session that really ran, for a session that ended with nothing
    /// of its own to save.
    ///
    /// The log is cached per event, not per session, and it keeps growing after the session that
    /// earned it has been written out - a steward posting a penalty minutes after the checkered
    /// flag is ordinary. Those late entries used to be kept only because the scratch run that
    /// follows the real one was written out later and took a fresher copy of the log with it, which
    /// is why a handful of events have their only control log sitting on an empty session. Now that
    /// nothing is written for those sessions, the log is carried to the results of the last session
    /// that has any, rather than being dropped.
    ///
    /// Does not throw. There is nothing to save for this session either way, so a cache that cannot
    /// be reached must not stop its row being retired - and no retry would have anything to come
    /// back for.
    /// </summary>
    private void CarryControlLogForward(TsContext db, int sessionId)
    {
        try
        {
            var controlLogs = ReadControlLog();
            if (controlLogs.Count == 0)
                return;

            // Never the session handing the log over: it has nothing to show, even where an older
            // empty result of its own is still on record.
            var latest = db.SessionResults
                .Where(r => r.EventId == eventId && r.SessionId != sessionId)
                .OrderByDescending(r => r.Start)
                .FirstOrDefault();
            if (latest == null)
            {
                Logger.LogWarning("Control log for event {eventId} has {count} entries, but no session has results to keep it with.",
                    eventId, controlLogs.Count);
                return;
            }

            if (controlLogs.Count > latest.ControlLogs.Count)
            {
                Logger.LogInformation("Carrying {count} control log entries from session {sessionId} to session {target}.",
                    controlLogs.Count, sessionId, latest.SessionId);
                latest.ControlLogs = controlLogs;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error carrying the control log forward from session {sessionId}", sessionId);
        }
    }

    /// <summary>
    /// Writes out a session that has already ended. Takes no lock: the state was copied when the
    /// session ended, so nothing here reads anything the pipeline can still be changing.
    /// </summary>
    /// <returns>Whether the results were saved.</returns>
    protected virtual bool PersistFinishedSession(FinishedSession finished)
    {
        var sessionId = finished.SessionId;
        var sessionState = finished.State;

        try
        {
            using var db = tsContext.CreateDbContext();
            var session = db.Sessions.FirstOrDefault(s => s.EventId == eventId && s.Id == sessionId);
            if (session != null)
            {
                // Retiring the row is skipped if the session has since been picked up again. This
                // runs with the lock released, so a session change naming the same session can land
                // in between and mark it live - and this write would put the event back to having
                // no live session at all.
                if (SessionId != sessionId)
                {
                    session.IsLive = false;
                    session.EndTime = DateTime.UtcNow;
                }

                var existingResult = db.SessionResults.FirstOrDefault(r => r.EventId == eventId && r.SessionId == sessionId);
                // A saved result that itself never ran is the same scratch run picked up again - it
                // keeps one run number for the whole event - so it is treated as having none, rather
                // than going on taking the fresher control log away from the session that ran.
                if (!HasSomethingToShow(sessionState) && !HasSomethingToShow(existingResult?.SessionState))
                {
                    // The session row is still retired above - it existed, and it ended - but there
                    // is nothing to write results for. See HasSomethingToShow.
                    Logger.LogInformation("Session {sessionId} finished without running: no laps and no flags. Not saving results.", sessionId);
                    CarryControlLogForward(db, sessionId);
                    db.SaveChanges();
                    return true;
                }

                var controlLogs = ReadControlLog();

                // The state a newer snapshot displaced, if it displaced one. Its derived metrics are
                // carried across below rather than being lost with it.
                SessionState? replaced = null;

                if (existingResult != null)
                {
                    Logger.LogWarning("Session was already finalized for session {sessionId}. Checking for inconsistencies...", sessionId);

                    // We do not want to overwrite existing data with empty data. See ShouldReplaceSavedState.
                    if (ShouldReplaceSavedState(sessionState, existingResult.SessionState))
                    {
                        Logger.LogInformation("Updating session state for session {sessionId} with more data", sessionId);
                        replaced = existingResult.SessionState;
                        existingResult.SessionState = sessionState;
                    }
                    else
                    {
                        Logger.LogWarning("Saved session state has more data than current for session {sessionId}. Not updating session state.", sessionId);
                    }

                    if (controlLogs.Count > existingResult.ControlLogs.Count)
                    {
                        Logger.LogInformation("Updating control logs for session {sessionId} with more entries", sessionId);
                        existingResult.ControlLogs = controlLogs;
                    }
                    else
                    {
                        Logger.LogInformation("Saved control logs have more entries than current for session {sessionId}. Not updating control logs.", sessionId);
                    }
                }
                else
                {
                    existingResult = new SessionResult
                    {
                        EventId = eventId,
                        SessionId = sessionId,
                        Start = session.StartTime,
                        SessionState = sessionState,
                        ControlLogs = controlLogs
                    };
                    db.SessionResults.Add(existingResult);
                }

                // Only the metrics that come out of the state itself, and only onto whatever ended up
                // being stored - including a state that was kept in preference to this one, since
                // that is the row that will be read. The ones that need the lap log are left to
                // CompletePendingLapMetrics: reading the log is slow, and this runs on the pipeline
                // thread with the session write lock held when a run change is what ended the
                // session, which is the one place the feed cannot afford to be held up.
                ApplyStateMetrics(db, existingResult, replaced);
            }

            db.SaveChanges();

            if (session != null)
                RememberForLapMetrics(sessionId);
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error saving results for session {sessionId}", sessionId);
            return false;
        }
    }

    #region Derived metrics

    /// <summary>
    /// Works out the race metrics that come out of the session state alone - the flag counters and
    /// the average race speed - and puts them on the results being saved, along with anything an
    /// earlier write had already established. See <see cref="ISessionMetricsDeriver"/>.
    ///
    /// Never throws. These are a decoration on the results; losing them is a worse digest, whereas
    /// losing the results is losing the session.
    ///
    /// <paramref name="replaced"/> is the state a newer snapshot displaced, or null if none was. The
    /// metrics are derived onto the newer state first and only then filled in from the older one, so
    /// a fresh measurement wins and the older one is the fallback for whatever the newer state cannot
    /// answer - it may name laps the log has not reached, and would otherwise reset an answer that
    /// was already correct.
    /// </summary>
    private void ApplyStateMetrics(TsContext db, SessionResult? result, SessionState? replaced)
    {
        var state = result?.SessionState;
        if (result is null || state is null)
            return;

        try
        {
            var before = DerivedMetricsFingerprint(state);
            var distance = db.Events.AsNoTracking().Where(e => e.Id == eventId).Select(e => e.Distance).FirstOrDefault();
            metricsDeriver.ApplyFlagMetrics(state, distance);
            CarryDerivedMetricsForward(replaced, state);

            if (before != DerivedMetricsFingerprint(state))
                MarkSessionStateModified(db, result);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error deriving session metrics for session {sessionId}", result.SessionId);
        }
    }

    /// <summary>
    /// The state is stored as a single serialized column, so a change made inside it is not
    /// something change tracking would notice on its own. An entity being added already carries its
    /// whole value, and one that is no longer tracked has nothing to mark.
    /// </summary>
    private static void MarkSessionStateModified(TsContext db, SessionResult result)
    {
        var entry = db.Entry(result);
        if (entry.State is EntityState.Unchanged or EntityState.Modified)
            entry.Property(r => r.SessionState).IsModified = true;
    }

    /// <summary>
    /// Everything the derivation can write, in one value, so a pass that changed nothing does not
    /// rewrite the column. The per-car part is how many laps-led values there are and what they add
    /// up to rather than the values themselves, which distinguishes every change that can actually
    /// happen here: a value is only ever filled in, never cleared, and never changed in a way that
    /// leaves the total the same.
    /// </summary>
    private static (int?, int?, int?, int?, int?, int?, int?, string?, int, long) DerivedMetricsFingerprint(SessionState state)
    {
        var lapsLedCount = 0;
        long lapsLedTotal = 0;
        foreach (var car in state.CarPositions)
        {
            if (car.LapsLedOverall is { } overall)
            {
                lapsLedCount++;
                lapsLedTotal += overall;
            }
            if (car.LapsLedInClass is { } inClass)
            {
                lapsLedCount++;
                lapsLedTotal += inClass;
            }
        }

        return (state.GreenTimeMs, state.GreenLaps, state.YellowTimeMs, state.YellowLaps,
            state.NumberOfYellows, state.RedTimeMs, state.LeadChanges, state.AverageRaceSpeed,
            lapsLedCount, lapsLedTotal);
    }

    /// <summary>
    /// Copies derived metrics that a saved result established onto the state that is about to
    /// replace it, for each one the newer state has not got. Only fills gaps: where both have a
    /// value the newer one wins, because it was measured against a more complete session.
    ///
    /// Laps led are carried as a whole set, with a car the older state never saw taking zero rather
    /// than null. The older pass read the entire lap log, so a car it did not count as leading led
    /// nothing up to that point - and leaving one car null would make the field look partly supplied
    /// by a feed, which is the one thing that stops it being worked out properly later.
    /// </summary>
    private static void CarryDerivedMetricsForward(SessionState? saved, SessionState replacement)
    {
        if (saved is null)
            return;

        replacement.GreenTimeMs ??= saved.GreenTimeMs;
        replacement.GreenLaps ??= saved.GreenLaps;
        replacement.YellowTimeMs ??= saved.YellowTimeMs;
        replacement.YellowLaps ??= saved.YellowLaps;
        replacement.NumberOfYellows ??= saved.NumberOfYellows;
        replacement.RedTimeMs ??= saved.RedTimeMs;
        replacement.LeadChanges ??= saved.LeadChanges;
        if (string.IsNullOrWhiteSpace(replacement.AverageRaceSpeed))
            replacement.AverageRaceSpeed = saved.AverageRaceSpeed;

        var savedHasLapsLed = saved.CarPositions.Any(c => c.LapsLedOverall is not null || c.LapsLedInClass is not null);
        if (!savedHasLapsLed)
            return;

        var savedCars = new Dictionary<string, CarPosition>();
        foreach (var car in saved.CarPositions)
        {
            if (!string.IsNullOrEmpty(car.Number))
                savedCars.TryAdd(car.Number, car);
        }

        foreach (var car in replacement.CarPositions)
        {
            if (string.IsNullOrEmpty(car.Number))
                continue;

            savedCars.TryGetValue(car.Number, out var savedCar);
            car.LapsLedOverall ??= savedCar?.LapsLedOverall ?? 0;
            car.LapsLedInClass ??= savedCar?.LapsLedInClass ?? 0;
        }
    }

    /// <summary>
    /// Puts a session in line for its lap-log metrics - lead changes, laps led and the leader's
    /// green and yellow lap counts.
    ///
    /// These are worked out on the finish check's own loop rather than where the session is written
    /// out, for two reasons. Reading the whole lap log is slow, and the write can happen on the
    /// pipeline thread with the session write lock held, which is where holding the feed up costs
    /// the most. And the lap log is filled in by a different service consuming a Redis stream, so
    /// the tail of a race is routinely still in flight when the session ends - in some sessions the
    /// feed is still sending laps minutes afterwards - and a later attempt is a better attempt.
    /// </summary>
    private void RememberForLapMetrics(int sessionId)
    {
        lock (pendingLapMetricsGate)
        {
            if (pendingLapMetrics.TryAdd(sessionId, timeProvider.GetUtcNow().UtcDateTime + LapMetricsWindow))
                Logger.LogDebug("Session {sessionId} is queued for lead changes and laps led.", sessionId);
        }
    }

    /// <summary>
    /// Works out the lap-log metrics for sessions whose results have been saved without them.
    ///
    /// Reads the saved result rather than the state it was saved from, so a session whose results
    /// have since been rewritten picks up where the rewrite left off rather than resurrecting an
    /// older snapshot. Only ever adds what is missing, so a session can be put through this as many
    /// times as it takes; one that never converges is dropped at its deadline, because this cannot
    /// go on querying for the life of the event and a wrong number is worse than none.
    /// </summary>
    private void CompletePendingLapMetrics()
    {
        KeyValuePair<int, DateTime>[] pending;
        lock (pendingLapMetricsGate)
        {
            if (pendingLapMetrics.Count == 0)
                return;
            pending = [.. pendingLapMetrics];
        }

        foreach (var (sessionId, deadline) in pending)
        {
            try
            {
                if (timeProvider.GetUtcNow().UtcDateTime > deadline)
                {
                    Logger.LogWarning("Giving up on lead changes and laps led for session {sessionId}: " +
                        "its lap log never covered the session.", sessionId);
                    Forget(sessionId);
                    continue;
                }

                if (TryCompleteLapMetrics(sessionId))
                    Forget(sessionId);
            }
            catch (Exception ex)
            {
                // Left in the queue: the next pass tries again, up to the deadline.
                Logger.LogError(ex, "Error completing session metrics for session {sessionId}", sessionId);
            }
        }
    }

    /// <summary>
    /// One attempt at a session's lap-log metrics.
    ///
    /// The reading is done against a copy that nothing is tracking, and only the answers are written
    /// back onto a freshly loaded row. Working the metrics out means streaming every lap of the
    /// session, which takes long enough that a result loaded beforehand and saved afterwards could
    /// put back a snapshot that a finalize on another thread had replaced in the meantime - and
    /// results are the session's only permanent record.
    /// </summary>
    /// <returns>Whether the session is settled and needs no further attempt.</returns>
    private bool TryCompleteLapMetrics(int sessionId)
    {
        SessionState? candidate;
        using (var read = tsContext.CreateDbContext())
        {
            candidate = read.SessionResults.AsNoTracking()
                .Where(r => r.EventId == eventId && r.SessionId == sessionId)
                .Select(r => r.SessionState)
                .FirstOrDefault();

            // Nothing was written for the session after all, so there is nothing to add to.
            if (candidate is null)
                return true;

            if (!metricsDeriver.TryApplyLapMetrics(candidate, new DbSessionLapLog(tsContext, eventId, sessionId)))
            {
                Logger.LogDebug("Lap log for session {sessionId} does not cover the session yet.", sessionId);
                return false;
            }
        }

        using var db = tsContext.CreateDbContext();
        var result = db.SessionResults.FirstOrDefault(r => r.EventId == eventId && r.SessionId == sessionId);
        if (result?.SessionState is null)
            return true;

        var before = DerivedMetricsFingerprint(result.SessionState);
        CarryDerivedMetricsForward(candidate, result.SessionState);
        if (before == DerivedMetricsFingerprint(result.SessionState))
            return true;

        MarkSessionStateModified(db, result);
        db.SaveChanges();
        Logger.LogInformation("Filled in lead changes and laps led for session {sessionId}.", sessionId);
        return true;
    }

    private void Forget(int sessionId)
    {
        lock (pendingLapMetricsGate)
            pendingLapMetrics.Remove(sessionId);
    }

    #endregion

    /// <summary>
    /// Announces that the session has ended. Fires when the session closes rather than when its
    /// results reach the database, which may be later or may not happen at all - the session ended
    /// either way. Adopting the next session on the context is not done here: only a session change
    /// starts one, and it does so inline in <see cref="ProcessAsync(int, CancellationToken)"/> so
    /// the reset cannot land after the incoming session's data has already been applied.
    /// </summary>
    protected void FireFinalizedSession()
    {
        FinalizedSession?.Invoke();
    }

    /// <summary>
    /// Prior to the service being shutdown, ensure any active session is persisted.
    /// </summary>
    /// <param name="msg">event IDs being shutdown</param>
    private void HandleEventShutdown(ChannelMessage msg) => HandleEventShutdown(msg.Message.ToString());

    /// <summary>
    /// <see cref="HandleEventShutdown(ChannelMessage)"/> over the raw payload, which is all the
    /// handler uses. Separated so it can be driven without a Redis channel message.
    /// </summary>
    /// <param name="payload">JSON list of the event IDs being shut down</param>
    internal void HandleEventShutdown(string payload)
    {
        try
        {
            var eventIds = JsonSerializer.Deserialize<List<int>>(payload);
            if (eventIds?.Contains(eventId) ?? false)
            {
                Logger.LogInformation("Received shutdown signal for event {eventId}", eventId);
                FinalizeSession();
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error processing shutdown signal");
        }
    }
}
