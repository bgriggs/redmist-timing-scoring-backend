using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Prometheus;
using RedMist.Backend.Shared.Models;
using RedMist.Backend.Shared.Utilities;
using RedMist.Database;
using RedMist.Database.Models;
using RedMist.TimingCommon.Models;
using RedMist.TimingCommon.Models.X2;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Text.Json;

namespace RedMist.Backend.Shared.Hubs;

[Authorize]
public class RelayHub : Hub
{
    #region Metrics

    public static Gauge RelayConnectionsCount { get; } = Metrics.CreateGauge(Consts.RELAY_CONNECTIONS_KEY, "Active relay connections");

    #endregion

    private ILogger Logger { get; }
    private readonly IConnectionMultiplexer cacheMux;
    private readonly IDbContextFactory<TsContext> tsContext;
    private readonly HybridCache hcache;
    private static readonly ConcurrentDictionary<string, HashSet<string>> relayGroupTracker = new();


    public RelayHub(ILoggerFactory loggerFactory, IConnectionMultiplexer cacheMux, IDbContextFactory<TsContext> tsContext, HybridCache hcache)
    {
        Logger = loggerFactory.CreateLogger(GetType().Name);
        this.cacheMux = cacheMux;
        this.tsContext = tsContext;
        this.hcache = hcache;
    }


    public async override Task OnConnectedAsync()
    {
        await base.OnConnectedAsync();
        var clientId = GetClientId();
        if (clientId == null)
        {
            Logger.LogWarning("OnConnectedAsync: invalid client id, ignoring message");
            return;
        }
        await SetRelayConnectionAsync(clientId);
        RelayConnectionsCount.Inc();
        Logger.LogInformation("Client {id} connected: {ConnectionId}", clientId, Context.ConnectionId);
    }

    public async override Task OnDisconnectedAsync(Exception? exception)
    {
        await base.OnDisconnectedAsync(exception);
        var clientId = GetClientId();
        if (clientId == null)
        {
            Logger.LogWarning("OnDisconnectedAsync: invalid client id, ignoring message");
            return;
        }

        await RemoveRelayConnectionAsync();
        RelayConnectionsCount.Dec();
        Logger.LogInformation("Client {id} disconnected: {ConnectionId}", clientId, Context.ConnectionId);

        Logger.LogDebug("Removing relay connection from all groups for client {id}", clientId);
        RemoveRelayConnectionFromAllGroups(Context.ConnectionId);
    }

    private string? GetClientId()
    {
        if (Context.User == null)
        {
            Logger.LogDebug("Invalid user context, ignoring message");
            return null;
        }

        var clientId = Context.User.Claims.First(c => c.Type == "azp").Value;
        if (clientId == null)
        {
            Logger.LogDebug("Invalid client id, ignoring message");
            return null;
        }
        return clientId;
    }

    private async Task SetRelayConnectionAsync(string clientId)
    {
        var connEntry = new RelayConnectionStatus { ClientId = clientId, ConnectionId = Context.ConnectionId, ConnectedTimestamp = DateTime.UtcNow };
        var cache = cacheMux.GetDatabase();
        var hashKey = new RedisKey(Consts.RELAY_EVENT_CONNECTIONS);
        var fieldKey = string.Format(Consts.RELAY_CONNECTION, Context.ConnectionId);
        await cache.HashSetAsync(hashKey, fieldKey, JsonSerializer.Serialize(connEntry));
    }

    private async Task RemoveRelayConnectionAsync()
    {
        var cache = cacheMux.GetDatabase();
        var hashKey = new RedisKey(Consts.RELAY_EVENT_CONNECTIONS);
        var fieldKey = string.Format(Consts.RELAY_CONNECTION, Context.ConnectionId);
        await cache.HashDeleteAsync(hashKey, fieldKey);
    }

    #region Relay Clients

    public async Task SendHeartbeat(int eventId, string relayVersion)
    {
        var clientId = GetClientId();
        if (clientId == null)
        {
            Logger.LogWarning("SendHeartbeat: invalid client id, ignoring message");
            return;
        }

        Logger.LogTrace("Heartbeat received from relay {c} for event {eventId} version {version}", clientId, eventId, relayVersion);

        var cache = cacheMux.GetDatabase();
        var hashKey = new RedisKey(Consts.RELAY_EVENT_CONNECTIONS);
        var orgId = await GetOrganizationIdAsync(clientId);
        var entry = new RelayConnectionEventEntry
        {
            EventId = eventId,
            ConnectionId = Context.ConnectionId,
            OrganizationId = orgId,
            Timestamp = DateTime.UtcNow,
            RelayVersion = relayVersion
        };

        var entryKey = string.Format(Consts.RELAY_HEARTBEAT, eventId);
        var entryJson = JsonSerializer.Serialize(entry);
        await cache.HashSetAsync(hashKey, entryKey, entryJson);

        // Also log to event processor stream
        var streamId = string.Format(Consts.EVENT_PROCESSOR_LOGGING_STREAM_KEY, eventId);
        await cache.StreamAddAsync(streamId, Consts.RELAY_HEARTBEAT_TYPE, entryJson,
            maxLength: Consts.EVENT_PROCESSOR_LOGGING_STREAM_MAX_LENGTH, useApproximateMaxLength: true);

        await StampConnectionHeartbeatAsync(cache, clientId, entry.Timestamp);

        // Once per call, and so once for SendHeartbeatV2 too, which comes through here.
        CountMessages(eventId, RelayMessageTypes.Heartbeat);
    }

    /// <summary>
    /// Records on this connection's record that its relay is still heartbeating, so the orchestrator
    /// can sweep the records of connections nobody is serving any more.
    /// </summary>
    /// <remarks>
    /// A missing record is recreated: OnConnectedAsync may have failed to write it, or it was swept
    /// while Redis was unreachable, and without it the relay would vanish from the operations page
    /// while still connected. Never throws - the heartbeat itself is already recorded, and a relay
    /// whose hub call faults tears down its connection.
    /// </remarks>
    private async Task StampConnectionHeartbeatAsync(IDatabase cache, string clientId, DateTime now)
    {
        // A call still running when its connection dropped would write the record back after the
        // disconnect removed it. The orchestrator would sweep it, but there is no reason to make it.
        if (Context.ConnectionAborted.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var fieldKey = string.Format(Consts.RELAY_CONNECTION, Context.ConnectionId);
            var json = await cache.HashGetAsync(Consts.RELAY_EVENT_CONNECTIONS, fieldKey);
            RelayConnectionStatus? conn = null;
            if (!json.IsNullOrEmpty)
            {
                try
                {
                    conn = JsonSerializer.Deserialize<RelayConnectionStatus>(json.ToString());
                }
                catch (JsonException)
                {
                    // Rewritten below, which is the fix for an unreadable record.
                }
            }

            // A recreated record starts its connect time now: the original is gone with the record, so
            // the operations page understates how long this relay has been connected.
            conn ??= new RelayConnectionStatus { ClientId = clientId, ConnectionId = Context.ConnectionId, ConnectedTimestamp = now };
            conn.LastHeartbeat = now;
            await cache.HashSetAsync(Consts.RELAY_EVENT_CONNECTIONS, fieldKey, JsonSerializer.Serialize(conn));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to stamp the heartbeat on relay connection {ConnectionId}", Context.ConnectionId);
        }
    }

    public async Task<RelayTelemetry> SendHeartbeatV2(int eventId, string relayVersion)
    {
        await SendHeartbeat(eventId, relayVersion);
        var telem = new RelayTelemetry
        {
            ServiceStatuses = await GetServiceStatusesAsync(eventId),
            EventConnections = await GetEventConnectionsAsync(eventId)
        };
        return telem;
    }

    private async Task<List<ServiceStatus>> GetServiceStatusesAsync(int eventId)
    {
        var cache = cacheMux.GetDatabase();
        var key = string.Format(Consts.EVENT_SERVICE_STATUSES, eventId);
        var json = await cache.StringGetAsync(key);
        if (json.IsNullOrEmpty)
        {
            return [];
        }
        return JsonSerializer.Deserialize<List<ServiceStatus>>(json.ToString()) ?? [];
    }

    // InCar is here or every in-car connection is rewritten to "Web" two lines below, and the relay
    // shows zero in driver mode while its Web count quietly absorbs them.
    private static readonly HashSet<string> KnownClientTypes = ["iOS", "Android", "Web", "API", ClientTypeHelper.InCar];

    private async Task<List<EventConnectionStatus>> GetEventConnectionsAsync(int eventId)
    {
        var cache = cacheMux.GetDatabase();
        var connKey = string.Format(Consts.STATUS_EVENT_CONNECTIONS, eventId);
        var entries = await cache.HashGetAllAsync(connKey);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var clientType = entry.Value.ToString();
            // Handle backward compatibility: entries written before this change stored timestamps
            if (!KnownClientTypes.Contains(clientType))
                clientType = "Web";

            counts.TryGetValue(clientType, out int current);
            counts[clientType] = current + 1;
        }

        return [.. counts.Select(kvp => new EventConnectionStatus
        {
            ClientApplication = kvp.Key,
            Clients = kvp.Value
        })];
    }


    /// <summary>
    /// Receives a message from an RMonitor relay.
    /// </summary>
    /// <param name="eventId">user selected event on the relay</param>
    /// <param name="sessionId">timing system session</param>
    /// <param name="command">RMonitor command string</param>
    /// <remarks>
    /// See RMonitor Timing Protocol: https://github.com/bradfier/rmonitor/blob/master/docs/RMonitor%20Timing%20Protocol.pdf
    /// </remarks>
    public async Task SendRMonitor(int eventId, int sessionId, string command)
    {
        string commandStr = command.Replace("\r", "").Replace("\n", "");
        Logger.LogTrace("RX-RM: e:{evt} s:{ses} {c}", eventId, sessionId, commandStr);
        if (eventId > 0)
        {
            // Security note: not checking that the event/session is valid for the user explicitly here for performance. Security is ensured by the
            // check in SendSessionChange that the event/session is committed to the database only when it passes the security check.
            var streamId = string.Format(Consts.EVENT_STATUS_STREAM_KEY, eventId);
            var cache = cacheMux.GetDatabase();

            // Send the command to the service responsible for the specific event
            await cache.StreamAddAsync(streamId, string.Format(Consts.EVENT_RMON_STREAM_FIELD, eventId, sessionId), command,
                maxLength: Consts.EVENT_STATUS_STREAM_MAX_LENGTH, useApproximateMaxLength: true);

            // One per call: the relay forwards each RMonitor command line as it reads it.
            CountMessages(eventId, RelayMessageTypes.RMonitor);

            // Add the connection to the relay group for this event
            var connectionId = Context.ConnectionId;
            var groupName = string.Format(Consts.RELAY_GROUP_PREFIX, eventId);
            await SafeAddToRelayGroupAsync(connectionId, groupName);
        }
    }

    /// <summary>
    /// Receives a Multiloop message from a relay.
    /// </summary>
    /// <param name="eventId">user selected event on the relay</param>
    /// <param name="sessionId">timing system run</param>
    /// <param name="command">Multiloop command string</param>
    /// <remarks>
    /// See Multiloop Timing Protocol: https://www.scribd.com/document/212233593/Multiloop-Timing-Protocol
    /// </remarks>
    public async Task SendMultiloop(int eventId, int sessionId, string command)
    {
        string commandStr = command.Replace("\r", "").Replace("\n", "");
        Logger.LogTrace("RX-ML: e:{evt} s:{ses} {c}", eventId, sessionId, commandStr);
        if (eventId > 0)
        {
            // Security note: not checking that the event/session is valid for the user explicitly here for performance. Security is ensured by the
            // check in SendSessionChange that the event/session is committed to the database only when it passes the security check.
            var streamId = string.Format(Consts.EVENT_STATUS_STREAM_KEY, eventId);
            var cache = cacheMux.GetDatabase();

            // Send the command to the service responsible for the specific event
            await cache.StreamAddAsync(streamId, string.Format(Consts.EVENT_MULTILOOP_STREAM_FIELD, eventId, sessionId), command,
                maxLength: Consts.EVENT_STATUS_STREAM_MAX_LENGTH, useApproximateMaxLength: true);

            // One per call: the relay forwards each Multiloop command as it reads it.
            CountMessages(eventId, RelayMessageTypes.Multiloop);

            // Add the connection to the relay group for this event
            var connectionId = Context.ConnectionId;
            var groupName = string.Format(Consts.RELAY_GROUP_PREFIX, eventId);
            await SafeAddToRelayGroupAsync(connectionId, groupName);
        }
    }

    /// <summary>
    /// Receives Flagtronics Vehicle Info records from a relay: a JSON array of per-car
    /// objects forwarded verbatim from the Flagtronics v3.0 vehicleinfo feed.
    /// </summary>
    /// <param name="eventId">user selected event on the relay</param>
    /// <param name="sessionId">timing system session</param>
    /// <param name="data">JSON array of Flagtronics vehicle records</param>
    public async Task SendFlagtronics(int eventId, int sessionId, string data)
    {
        Logger.LogTrace("RX-FT: e:{evt} s:{ses} len:{len}", eventId, sessionId, data.Length);
        if (eventId > 0)
        {
            // Security note: not checking that the event/session is valid for the user explicitly here for performance. Security is ensured by the
            // check in SendSessionChange that the event/session is committed to the database only when it passes the security check.
            var streamId = string.Format(Consts.EVENT_STATUS_STREAM_KEY, eventId);
            var cache = cacheMux.GetDatabase();

            // Send the data to the service responsible for the specific event
            await cache.StreamAddAsync(streamId, string.Format(Consts.EVENT_FLAGTRONICS_STREAM_FIELD, eventId, sessionId), data,
                maxLength: Consts.EVENT_STATUS_STREAM_MAX_LENGTH, useApproximateMaxLength: true);

            // One per call, not one per car: the array is a single read of the vehicle info feed, so
            // a field of forty cars is still one message.
            CountMessages(eventId, RelayMessageTypes.Flagtronics);

            // Add the connection to the relay group for this event
            var connectionId = Context.ConnectionId;
            var groupName = string.Format(Consts.RELAY_GROUP_PREFIX, eventId);
            await SafeAddToRelayGroupAsync(connectionId, groupName);
        }
    }

    /// <summary>
    /// Reduces the number of relay group adds by keeping a local copy. When there are
    /// multiple instance of this service, there may occasional duplications of group adds.
    /// </summary>
    /// <param name="connectionId"></param>
    /// <param name="groupName"></param>
    private async Task SafeAddToRelayGroupAsync(string connectionId, string groupName)
    {
        var group = relayGroupTracker.GetOrAdd(groupName, _ => []);

        lock (group)
        {
            if (!group.Add(connectionId))
            {
                return; // Already in group, skip adding
            }
        }

        await Groups.AddToGroupAsync(connectionId, groupName);
    }

    public static void RemoveRelayConnectionFromAllGroups(string connectionId)
    {
        foreach (var kvp in relayGroupTracker)
        {
            var groupName = kvp.Key;
            var connectionSet = kvp.Value;

            lock (connectionSet)
            {
                if (connectionSet.Remove(connectionId) && connectionSet.Count == 0)
                {
                    relayGroupTracker.TryRemove(groupName, out _);
                }
            }
        }
    }

    /// <summary>
    /// Receive and register a new session/run from the timing system.
    /// </summary>
    /// <param name="eventId">Identifies the specific event for which the session is being registered.</param>
    /// <param name="sessionId">ID received from the timing system</param>
    /// <param name="sessionName">Name of the event from the timing system</param>
    /// <param name="timeZoneOffset">Local time zone offset in hours</param>
    public async Task SendSessionChange(int eventId, int sessionId, string sessionName, double timeZoneOffset)
    {
        Logger.LogDebug("SendSessionChange: evt:{eventId} new session:{sessionId}, new name:{sessionName}", eventId, sessionId, sessionName);

        var clientId = GetClientId();
        if (clientId == null)
        {
            Logger.LogWarning("SendSessionChange: invalid client id, ignoring message");
            return;
        }

        try
        {
            // Verify that the event is under this client
            var orgId = await GetOrganizationIdAsync(clientId);
            using var db = await tsContext.CreateDbContextAsync();
            var ev = await db.Events.FirstOrDefaultAsync(x => x.OrganizationId == orgId && x.Id == eventId);
            if (ev != null)
            {
                Logger.LogTrace("SendSessionChange: success, event {e} found for client {c}", eventId, clientId);
                Session s;
                var existingSession = await db.Sessions.FirstOrDefaultAsync(x => x.EventId == eventId && x.Id == sessionId);
                if (existingSession == null)
                {
                    s = new Session
                    {
                        Id = sessionId,
                        EventId = eventId,
                        Name = sessionName,
                        IsLive = true,
                        StartTime = DateTime.UtcNow,
                        LastUpdated = DateTime.UtcNow,
                        LocalTimeZoneOffset = timeZoneOffset,
                        IsPracticeQualifying = SessionHelper.IsPracticeOrQualifyingSession(sessionName)
                    };

                    db.Sessions.Add(s);
                    await db.SaveChangesAsync();
                    Logger.LogInformation("New session {s} saved for event {e}", sessionId, eventId);
                }
                else
                {
                    s = existingSession;
                    Logger.LogInformation("Session {s} already exists for event {e}. No modifications.", sessionId, eventId);
                }

                // Send the session to the service responsible for the specific event
                var sJson = JsonSerializer.Serialize(s);
                var streamId = string.Format(Consts.EVENT_STATUS_STREAM_KEY, eventId);
                var cache = cacheMux.GetDatabase();
                await cache.StreamAddAsync(streamId, string.Format(Consts.EVENT_SESSION_CHANGED, eventId, sessionId), sJson,
                    maxLength: Consts.EVENT_STATUS_STREAM_MAX_LENGTH, useApproximateMaxLength: true);

                // Only once the event is known to be this relay's, so a relay pointed at the wrong
                // event id cannot raise the counts of somebody else's event.
                CountMessages(eventId, RelayMessageTypes.Session);
            }
            else
            {
                Logger.LogWarning("Event {e} not found for client {c}. Session not registered.", eventId, clientId);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error processing SendSessionChange");
        }
    }

    /// <summary>
    /// Sends a list of X2 passing data associated with a specific event and session.
    /// </summary>
    /// <param name="eventId">Identifies the specific event for which the passing data is being sent.</param>
    /// <param name="sessionId">Specifies the session related to the event for which the passings are recorded.</param>
    /// <param name="passings">Contains the list of passing data that needs to be sent to the service.</param>
    public async Task SendPassings(int eventId, int sessionId, List<Passing> passings)
    {
        Logger.LogDebug("SendPassings: evt:{eventId} passings:{passings.Count}", eventId, passings.Count);

        var clientId = GetClientId();
        if (clientId == null)
        {
            Logger.LogWarning("SendPassings: invalid client id, ignoring message");
            return;
        }

        var orgId = await GetOrganizationIdAsync(clientId);
        foreach (var pass in passings)
        {
            pass.OrganizationId = orgId;
        }

        var streamId = string.Format(Consts.EVENT_STATUS_STREAM_KEY, eventId);
        var cache = cacheMux.GetDatabase();
        var chunks = SplitIntoChunks(passings);

        foreach (var chunk in chunks)
        {
            var json = JsonSerializer.Serialize(chunk);
            // Send the command to the service responsible for the specific event
            await cache.StreamAddAsync(streamId, string.Format(Consts.EVENT_X2_PASSINGS_STREAM_FIELD, eventId, sessionId), json,
                maxLength: Consts.EVENT_STATUS_STREAM_MAX_LENGTH, useApproximateMaxLength: true);
        }

        // Every passing counts, not every call. The relay batches passings as they accumulate, so a
        // call is anything from one car crossing the line to a backlog after a reconnect, and a
        // count of calls would say nothing about how much timing data actually arrived. An empty
        // call carries nothing and is not counted.
        CountMessages(eventId, RelayMessageTypes.Passings, passings.Count);
    }

    /// <summary>
    /// Divides a list into smaller lists of a specified maximum size. Each smaller list contains a portion of the
    /// original list.
    /// </summary>
    /// <typeparam name="T">Represents the type of elements contained in the list being divided.</typeparam>
    /// <param name="source">The list to be split into smaller chunks.</param>
    /// <param name="chunkSize">Specifies the maximum number of elements each smaller list can contain.</param>
    /// <returns>An enumerable collection of smaller lists created from the original list.</returns>
    private static IEnumerable<List<T>> SplitIntoChunks<T>(List<T> source, int chunkSize = 25)
    {
        for (int i = 0; i < source.Count; i += chunkSize)
        {
            yield return source.GetRange(i, Math.Min(chunkSize, source.Count - i));
        }
    }

    /// <summary>
    /// Sends a change in X2 loop data associated with a specific event for processing.
    /// </summary>
    /// <param name="eventId">Identifies the specific event for which the loop changes are being sent.</param>
    /// <param name="loops">Contains the collection of loop data that is being updated and sent.</param>
    public async Task SendLoopChange(int eventId, List<Loop> loops)
    {
        Logger.LogDebug("SendLoopChange: evt:{eventId} loops:{loops.Count}", eventId, loops.Count);

        var clientId = GetClientId();
        if (clientId == null)
        {
            Logger.LogWarning("SendLoopChange: invalid client id, ignoring message");
            return;
        }

        var orgId = await GetOrganizationIdAsync(clientId);
        foreach (var loop in loops)
        {
            loop.OrganizationId = orgId;
        }

        var streamId = string.Format(Consts.EVENT_STATUS_STREAM_KEY, eventId);
        var cache = cacheMux.GetDatabase();
        var json = JsonSerializer.Serialize(loops);
        await cache.StreamAddAsync(streamId, string.Format(Consts.EVENT_X2_LOOPS_STREAM_FIELD, eventId), json,
            maxLength: Consts.EVENT_STATUS_STREAM_MAX_LENGTH, useApproximateMaxLength: true);

        // One per call: the list is the decoder's whole loop configuration, sent as one update.
        CountMessages(eventId, RelayMessageTypes.Loops);
    }

    /// <summary>
    /// Sends a list of flag durations associated with a specific event to a streaming service.
    /// </summary>
    /// <param name="eventId">Identifies the specific event for which the flags are being sent.</param>
    /// <param name="sessionId"></param>
    /// <param name="flags">Contains the durations of flags that are associated with the event.</param>
    public async Task SendFlags(int eventId, int sessionId, List<FlagDuration> flags)
    {
        Logger.LogDebug("SendFlags: evt:{eventId} loops:{loops.Count}", eventId, flags.Count);

        var clientId = GetClientId();
        if (clientId == null)
        {
            Logger.LogWarning("SendFlags: invalid client id, ignoring message");
            return;
        }

        var streamId = string.Format(Consts.EVENT_STATUS_STREAM_KEY, eventId);
        var cache = cacheMux.GetDatabase();
        var json = JsonSerializer.Serialize(flags);
        await cache.StreamAddAsync(streamId, string.Format(Consts.EVENT_FLAGS_STREAM_FIELD, eventId, sessionId), json,
            maxLength: Consts.EVENT_STATUS_STREAM_MAX_LENGTH, useApproximateMaxLength: true);

        // One per call: the list is the session's flag history so far, resent whole on each change.
        CountMessages(eventId, RelayMessageTypes.Flags);
    }

    /// <summary>
    /// Sends metadata for competitors associated with a specific event.
    /// </summary>
    /// <param name="eventId">Identifies the specific event for which competitor metadata is being sent.</param>
    /// <param name="competitors">Contains the metadata of competitors such as name, make, model, club.</param>
    public async Task SendCompetitorMetadata(int eventId, List<CompetitorMetadata> competitors)
    {
        Logger.LogDebug("SendCompetitorMetadata: evt:{eventId} competitors:{competitors.Count}", eventId, competitors.Count);

        var clientId = GetClientId();
        if (clientId == null)
        {
            Logger.LogWarning("SendCompetitorMetadata: invalid client id, ignoring message");
            return;
        }

        // Ensure the event provided is valid for this client
        var orgId = await GetOrganizationIdAsync(clientId);
        using var db = await tsContext.CreateDbContextAsync();
        var ev = await db.Events.FirstOrDefaultAsync(x => x.OrganizationId == orgId && x.Id == eventId);
        if (ev?.Id != eventId)
        {
            Logger.LogWarning("SendCompetitorMetadata: event {e} not found for client {c}. Ignoring message.", eventId, clientId);
            return;
        }

        // Send the data to logger
        var streamId = string.Format(Consts.EVENT_STATUS_STREAM_KEY, eventId);
        var cache = cacheMux.GetDatabase();
        var json = JsonSerializer.Serialize(competitors);
        await cache.StreamAddAsync(streamId, string.Format(Consts.EVENT_COMPETITORS, eventId), json,
            maxLength: Consts.EVENT_STATUS_STREAM_MAX_LENGTH, useApproximateMaxLength: true);

        // One per call, after the ownership check above: the list is the whole entry list, sent as
        // one update.
        CountMessages(eventId, RelayMessageTypes.Competitors);

        // Save the metadata to the database
        await SaveCompetitorMetadata(eventId, competitors);

        // Invalidate cache
        Logger.LogDebug("Invalidating competitor metadata cache for event {EventId}", eventId);
        foreach (var cm in competitors)
        {
            var cacheKey = string.Format(Consts.COMPETITOR_METADATA, cm.CarNumber, eventId);
            await cache.KeyDeleteAsync(cacheKey, CommandFlags.FireAndForget);
        }
    }

    private async Task SaveCompetitorMetadata(int eventId, List<CompetitorMetadata> competitorMetadata)
    {
        Logger.LogInformation("Updating database with {Count} competitor metadata entries for event {EventId}", competitorMetadata.Count, eventId);
        try
        {
            using var db = await tsContext.CreateDbContextAsync();
            foreach (var competitor in competitorMetadata)
            {
                var existingCompetitor = await db.CompetitorMetadata
                    .FirstOrDefaultAsync(c => c.EventId == eventId && c.CarNumber == competitor.CarNumber);
                if (existingCompetitor != null)
                {
                    if (competitor.LastUpdated > existingCompetitor.LastUpdated)
                    {
                        db.Entry(existingCompetitor).CurrentValues.SetValues(competitor);
                    }
                }
                else
                {
                    await db.CompetitorMetadata.AddAsync(competitor);
                }
            }
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error saving competitor metadata for event {EventId}", eventId);
        }
    }

    public async Task SaveLoggerMessage(DateTime timestamp, string level, string state, string exception)
    {
        Logger.LogTrace("SaveLoggerMessage: {t} {l} {s} {e}", timestamp, level, state, exception);
        var clientId = GetClientId();
        if (clientId == null) return;
        var orgId = await GetOrganizationIdAsync(clientId);

        var logEntry = new RelayLog
        {
            OrganizationId = orgId,
            Timestamp = timestamp,
            Level = level?.Length > 20 ? level[..20] : level ?? "Unknown",
            State = state?.Length > 300 ? state[..300] : state ?? "",
            Exception = exception?.Length > 1024 ? exception[..1024] : exception ?? "",
        };

        using var db = await tsContext.CreateDbContextAsync();
        db.RelayLogs.Add(logEntry);
        await db.SaveChangesAsync();

        // Track batch for email reporting
        await TrackRelayLogBatchAsync(clientId, orgId, level ?? "Unknown");
    }

    #endregion

    private async Task TrackRelayLogBatchAsync(string clientId, int orgId, string level)
    {
        try
        {
            var cache = cacheMux.GetDatabase();
            var batchKey = string.Format(Consts.RELAY_LOG_BATCH, clientId);

            // Increment the count for this batch
            await cache.HashIncrementAsync(batchKey, "count");

            // Store client and org info
            await cache.HashSetAsync(batchKey, "clientId", clientId);
            await cache.HashSetAsync(batchKey, "orgId", orgId.ToString());

            // Update last log timestamp
            await cache.HashSetAsync(batchKey, "lastLogTimestamp", DateTime.UtcNow.Ticks.ToString());

            // Increment level-specific counter
            await cache.HashIncrementAsync(batchKey, $"level_{level}");

            // Set expiration to 10 minutes (cleanup in case email service is down)
            await cache.KeyExpireAsync(batchKey, TimeSpan.FromMinutes(10));

            // Add to tracking set
            await cache.SetAddAsync(Consts.RELAY_LOG_BATCH_TRACKING, clientId);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error tracking relay log batch for client {ClientId}", clientId);
        }
    }

    /// <summary>
    /// Counts messages received for an event, for the site operations page.
    /// </summary>
    /// <remarks>
    /// Fire-and-forget and never throws (see <see cref="RelayMessageCounter"/>), so it adds nothing to
    /// a relay message's latency and cannot fail one. Each caller counts only after its message has
    /// been handed on, so a message the hub refused is not counted as received.
    /// </remarks>
    private void CountMessages(int eventId, string type, long count = 1) =>
        RelayMessageCounter.Record(cacheMux.GetDatabase(), eventId, type, count, DateTime.UtcNow, Logger);

    public async Task<int> GetOrganizationIdAsync(string clientId)
    {
        var key = string.Format(Consts.CLIENT_ID, clientId);
        return await hcache.GetOrCreateAsync(key,
            async cancel => await LoadOrganizationIdAsync(clientId));
    }

    private async Task<int> LoadOrganizationIdAsync(string clientId)
    {
        using var db = await tsContext.CreateDbContextAsync();
        var org = await db.Organizations.FirstOrDefaultAsync(x => x.ClientId == clientId);
        return org?.Id ?? 0;
    }
}
