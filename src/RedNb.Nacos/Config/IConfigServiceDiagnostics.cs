namespace RedNb.Nacos.Config;

/// <summary>
/// Exposes optional operational timestamps for a configuration client.
/// </summary>
public interface IConfigServiceDiagnostics
{
    /// <summary>
    /// Gets the time of the last successful configuration response received from Nacos.
    /// A local failover snapshot does not update this value.
    /// </summary>
    DateTimeOffset? LastSuccessfulConfigFetchUtc { get; }

    /// <summary>
    /// Gets the time of the last successful configuration listener registration.
    /// </summary>
    DateTimeOffset? LastSuccessfulConfigListenUtc { get; }

    /// <summary>
    /// Gets the timestamp of the most recently used local configuration snapshot, if any.
    /// </summary>
    DateTimeOffset? LastConfigSnapshotUsedUtc { get; }
}
