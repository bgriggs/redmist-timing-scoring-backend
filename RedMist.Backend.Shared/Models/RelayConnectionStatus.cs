using System.Text.Json.Serialization;

namespace RedMist.Backend.Shared.Models;

public class RelayConnectionStatus
{
    [JsonPropertyName("c")]
    public string ConnectionId { get; set; } = string.Empty;
    [JsonPropertyName("cl")]
    public string ClientId { get; set; } = string.Empty;
    [JsonPropertyName("t")]
    public DateTime ConnectedTimestamp { get; set; }

    /// <summary>
    /// When the relay on this connection last sent a heartbeat, or null for a connection that has not
    /// sent one yet or a record written before heartbeats were stamped here.
    /// </summary>
    /// <remarks>
    /// Only <c>RelayHub.OnDisconnectedAsync</c> removes a connection record, and a relay API process
    /// that is killed outright never runs it, so its records stay in the hash. This is how the
    /// orchestrator tells a live connection from one nobody is serving any more.
    /// </remarks>
    [JsonPropertyName("hb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LastHeartbeat { get; set; }
}
