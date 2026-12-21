namespace RedNb.Nacos.AspNetCore.Configuration;

/// <summary>
/// Describes the operational state of one Nacos configuration provider.
/// </summary>
public sealed class NacosConfigurationProviderStatus
{
    internal NacosConfigurationProviderStatus(
        string serverStatus,
        bool isLoaded,
        DateTimeOffset? lastSuccessfulLoadUtc,
        DateTimeOffset? lastSuccessfulConfigFetchUtc,
        DateTimeOffset? lastSuccessfulConfigListenUtc,
        DateTimeOffset? lastConfigSnapshotUsedUtc,
        DateTimeOffset? lastSuccessfulReloadUtc,
        DateTimeOffset? lastErrorUtc,
        string? lastErrorType)
    {
        ServerStatus = serverStatus;
        IsLoaded = isLoaded;
        LastSuccessfulLoadUtc = lastSuccessfulLoadUtc;
        LastSuccessfulConfigFetchUtc = lastSuccessfulConfigFetchUtc;
        LastSuccessfulConfigListenUtc = lastSuccessfulConfigListenUtc;
        LastConfigSnapshotUsedUtc = lastConfigSnapshotUsedUtc;
        LastSuccessfulReloadUtc = lastSuccessfulReloadUtc;
        LastErrorUtc = lastErrorUtc;
        LastErrorType = lastErrorType;
    }

    /// <summary>Gets the underlying Nacos connection status, either UP or DOWN.</summary>
    public string ServerStatus { get; }

    /// <summary>Gets whether the provider completed at least one configuration load.</summary>
    public bool IsLoaded { get; }

    /// <summary>Gets when the provider last completed loading its configuration sources.</summary>
    public DateTimeOffset? LastSuccessfulLoadUtc { get; }

    /// <summary>
    /// Gets when the client last received a successful configuration response from Nacos.
    /// Loading a local failover snapshot does not advance this timestamp.
    /// </summary>
    public DateTimeOffset? LastSuccessfulConfigFetchUtc { get; }

    /// <summary>Gets when the client last successfully registered configuration listeners.</summary>
    public DateTimeOffset? LastSuccessfulConfigListenUtc { get; }

    /// <summary>Gets when the local cached configuration snapshot last supplied a value.</summary>
    public DateTimeOffset? LastConfigSnapshotUsedUtc { get; }

    /// <summary>Gets when the provider last applied a valid pushed configuration update.</summary>
    public DateTimeOffset? LastSuccessfulReloadUtc { get; }

    /// <summary>Gets when the provider last observed an error.</summary>
    public DateTimeOffset? LastErrorUtc { get; }

    /// <summary>Gets the type of the last error without exposing its message or configuration content.</summary>
    public string? LastErrorType { get; }
}
