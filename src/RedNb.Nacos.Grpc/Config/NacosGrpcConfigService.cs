using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using RedNb.Nacos;
using RedNb.Nacos.Config;
using RedNb.Nacos.Config.Filter;
using RedNb.Nacos.Config.FuzzyWatch;
using RedNb.Nacos.Utils;

namespace RedNb.Nacos.Grpc.Config;

/// <summary>
/// Nacos config service implementation using gRPC.
/// Provides configuration management with server push support.
/// </summary>
public class NacosGrpcConfigService : IConfigService, IConfigServiceDiagnostics
{
    private readonly NacosClientOptions _options;
    private readonly NacosGrpcClient _grpcClient;
    private readonly ConfigRpcTransportClient _transportClient;
    private readonly ILogger<NacosGrpcConfigService>? _logger;

    // Listener management
    private readonly ConcurrentDictionary<string, ConfigCacheData> _configCache = new();
    private readonly ConfigFilterChainManager _filterChainManager;

    // Fuzzy watch management
    private readonly ConcurrentDictionary<string, FuzzyWatchEntry> _fuzzyWatchers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _knownConfigs = new();

    // Local cache for failover
    private readonly ConfigSnapshotStore _localCache;

    // Background task management
    private readonly CancellationTokenSource _cts;
    private Task? _listenTask;
    private readonly SemaphoreSlim _listenLock = new(1, 1);

    private bool _disposed;
    private volatile bool _isHealthy;
    private volatile bool _initialized;
    private long _lastSuccessfulConfigFetchUnixMilliseconds;
    private long _lastSuccessfulConfigListenUnixMilliseconds;
    private long _lastConfigSnapshotUsedUnixMilliseconds;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private string? _fuzzyConnectionId;

    /// <summary>
    /// Interval for checking config changes (milliseconds).
    /// </summary>
    private const int ListenCheckIntervalMs = 30000;
    private const int DisconnectedRetryIntervalMs = 3000;

    /// <inheritdoc />
    public DateTimeOffset? LastSuccessfulConfigFetchUtc => ReadTimestamp(Volatile.Read(ref _lastSuccessfulConfigFetchUnixMilliseconds));

    /// <inheritdoc />
    public DateTimeOffset? LastSuccessfulConfigListenUtc => ReadTimestamp(Volatile.Read(ref _lastSuccessfulConfigListenUnixMilliseconds));

    /// <inheritdoc />
    public DateTimeOffset? LastConfigSnapshotUsedUtc => ReadTimestamp(Volatile.Read(ref _lastConfigSnapshotUsedUnixMilliseconds));

    public NacosGrpcConfigService(NacosClientOptions options, ILogger<NacosGrpcConfigService>? logger = null)
        : this(options, new NacosGrpcClient(options, logger), logger)
    {
    }

    /// <summary>
    /// Test-friendly constructor that accepts an already-constructed
    /// <see cref="NacosGrpcClient"/> (e.g. a FakeNacosGrpcClient) instead
    /// of constructing one internally. The public constructor delegates here.
    /// </summary>
    internal NacosGrpcConfigService(NacosClientOptions options, NacosGrpcClient grpcClient,
        ILogger<NacosGrpcConfigService>? logger = null)
    {
        _options = options;
        _logger = logger;
        _grpcClient = grpcClient;
        _transportClient = new ConfigRpcTransportClient(_grpcClient, options, logger);
        _localCache = new ConfigSnapshotStore(options);
        _filterChainManager = new ConfigFilterChainManager();
        _cts = new CancellationTokenSource();

        // Register for config change notifications
        _transportClient.OnConfigChanged += HandleConfigChangeNotify;
        _transportClient.OnFuzzyWatchChanged += HandleFuzzyWatchChangeNotify;
    }

    /// <summary>
    /// Initializes the gRPC connection.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized) return;

            // Keep a retry supervisor alive even when the first connection attempt fails.
            // Otherwise a process started while Nacos is unavailable has no background
            // path to recover its configuration subscriptions.
            _listenTask ??= Task.Run(() => ListenConfigLoopAsync(_cts.Token));

            await _grpcClient.ConnectAsync(cancellationToken);
            _fuzzyConnectionId = _grpcClient.ConnectionId;
            _isHealthy = true;
            _initialized = true;

            _logger?.LogInformation("NacosGrpcConfigService initialized");

        }
        finally { _initializationLock.Release(); }
    }

    #region IConfigService Implementation

    public async Task<string?> GetConfigAsync(string dataId, string group, long timeoutMs,
        CancellationToken cancellationToken = default)
    {
        var callerCancellationToken = cancellationToken;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs > 0 ? timeoutMs : _options.DefaultTimeout));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        cancellationToken = linked.Token;
        group = GetGroupOrDefault(group);
        var tenant = GetTenant();

        try
        {
            // Initialization belongs inside the failover boundary. If the first
            // connection cannot be established, still try the last-known-good snapshot.
            await EnsureInitializedAsync(cancellationToken);

            // Query from server
            var response = await _transportClient.QueryConfigAsync(dataId, group, tenant,
                cancellationToken: cancellationToken);

            if (response?.IsSuccess == true)
                WriteTimestamp(ref _lastSuccessfulConfigFetchUnixMilliseconds);

            if (response?.IsSuccess == true && response.Content != null)
            {
                var content = response.Content;

                // Apply filters (decrypt if needed)
                content = await ApplyFiltersOnGetAsync(dataId, group, tenant, content,
                    response.EncryptedDataKey, cancellationToken);

                // Update cache
                UpdateCache(dataId, group, tenant, content, response.Md5, response.ContentType,
                    response.EncryptedDataKey, response.LastModified);

                // Save to local cache for failover
                _localCache.SaveSnapshot(dataId, group, content);

                _isHealthy = true;
                return content;
            }

            if (response?.ErrorCode == NacosException.NotFound || response?.ErrorCode == 300)
            {
                _localCache.RemoveSnapshot(dataId, group);
                if (_configCache.TryGetValue(GetCacheKey(dataId, group, tenant), out var entry))
                {
                    entry.Content = null;
                    entry.Md5 = null;
                }
                return null;
            }
            throw new NacosException(response?.ErrorCode ?? NacosException.ServerError,
                response?.Message ?? "Empty config response");
        }
        catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NacosException ex) when (ex.ErrorCode is 401 or 403) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to get config {DataId}@{Group} from gRPC server", dataId, group);
            _isHealthy = false;

            // Try local cache as failover
            var cachedContent = _localCache.GetSnapshot(dataId, group, _options.ConfigSnapshotMaxAge, out var snapshotUtc);
            if (cachedContent != null)
            {
                if (snapshotUtc is { } cachedAt)
                    Interlocked.Exchange(ref _lastConfigSnapshotUsedUnixMilliseconds, cachedAt.ToUnixTimeMilliseconds());
                _logger?.LogInformation("Using local cache for {DataId}@{Group}; snapshot age is {SnapshotAge}",
                    dataId, group, snapshotUtc is { } writtenAt ? DateTimeOffset.UtcNow - writtenAt : null);
                return cachedContent;
            }

            if (snapshotUtc is { } expiredAt)
                _logger?.LogWarning("Ignoring expired local cache for {DataId}@{Group}; snapshot age is {SnapshotAge}",
                    dataId, group, DateTimeOffset.UtcNow - expiredAt);

            throw;
        }
    }

    public async Task<string?> GetConfigAndSignListenerAsync(string dataId, string group, long timeoutMs,
        IConfigChangeListener listener, CancellationToken cancellationToken = default)
    {
        var content = await GetConfigAsync(dataId, group, timeoutMs, cancellationToken);
        await AddListenerAsync(dataId, group, listener, cancellationToken);
        return content;
    }

    public async Task AddListenerAsync(string dataId, string group, IConfigChangeListener listener,
        CancellationToken cancellationToken = default)
    {
        group = GetGroupOrDefault(group);
        var tenant = GetTenant();
        var cacheKey = GetCacheKey(dataId, group, tenant);

        // Get or create cache data
        var cacheData = _configCache.GetOrAdd(cacheKey, _ => new ConfigCacheData(dataId, group, tenant));
        cacheData.AddListener(listener);

        // Keep the desired listener locally before attempting a network connection.
        // The background listen loop can reconcile it after Nacos becomes available.
        await EnsureInitializedAsync(cancellationToken);

        // Try to get current content and MD5
        if (string.IsNullOrEmpty(cacheData.Md5))
        {
            try
            {
                var content = await GetConfigAsync(dataId, group, _options.DefaultTimeout, cancellationToken);
                if (content != null)
                {
                    cacheData.Content = content;
                    cacheData.Md5 = NacosUtils.GetMd5(content);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to get initial config for listener {DataId}@{Group}", dataId, group);
            }
        }

        // Send listen request to server
        await SendListenRequestAsync(new List<ConfigCacheData> { cacheData }, true, cancellationToken);

        _logger?.LogDebug("Added gRPC listener for {DataId}@{Group}", dataId, group);
    }

    public void RemoveListener(string dataId, string group, IConfigChangeListener listener)
    {
        group = GetGroupOrDefault(group);
        var tenant = GetTenant();
        var cacheKey = GetCacheKey(dataId, group, tenant);

        if (_configCache.TryGetValue(cacheKey, out var cacheData))
        {
            cacheData.RemoveListener(listener);

            // If no more listeners, remove from cache and send unlisten
            if (!cacheData.HasListeners)
            {
                _configCache.TryRemove(cacheKey, out _);
                _ = SendUnlistenRequestAsync(cacheData);
            }
        }

        _logger?.LogDebug("Removed gRPC listener for {DataId}@{Group}", dataId, group);
    }

    public async Task<bool> PublishConfigAsync(string dataId, string group, string content,
        CancellationToken cancellationToken = default)
    {
        return await PublishConfigAsync(dataId, group, content, ConfigType.Default, cancellationToken);
    }

    public async Task<bool> PublishConfigAsync(string dataId, string group, string content, string type,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        group = GetGroupOrDefault(group);
        var tenant = GetTenant();

        // Apply filters (encrypt if needed)
        var filterResult = await ApplyFiltersOnPublishAsync(dataId, group, tenant, content, type, cancellationToken);

        var result = await _transportClient.PublishConfigAsync(dataId, group, tenant,
            filterResult.Content, type, null, filterResult.EncryptedDataKey, null, cancellationToken);

        if (result)
        {
            _logger?.LogDebug("Published config {DataId}@{Group}", dataId, group);
        }

        return result;
    }

    public async Task<bool> PublishConfigCasAsync(string dataId, string group, string content, string casMd5,
        CancellationToken cancellationToken = default)
    {
        return await PublishConfigCasAsync(dataId, group, content, casMd5, ConfigType.Default, cancellationToken);
    }

    public async Task<bool> PublishConfigCasAsync(string dataId, string group, string content, string casMd5,
        string type, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        group = GetGroupOrDefault(group);
        var tenant = GetTenant();

        // Apply filters (encrypt if needed)
        var filterResult = await ApplyFiltersOnPublishAsync(dataId, group, tenant, content, type, cancellationToken);

        var result = await _transportClient.PublishConfigAsync(dataId, group, tenant,
            filterResult.Content, type, casMd5, filterResult.EncryptedDataKey, null, cancellationToken);

        if (result)
        {
            _logger?.LogDebug("Published config with CAS {DataId}@{Group}", dataId, group);
        }

        return result;
    }

    public async Task<bool> RemoveConfigAsync(string dataId, string group,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        group = GetGroupOrDefault(group);
        var tenant = GetTenant();

        var result = await _transportClient.RemoveConfigAsync(dataId, group, tenant, null, cancellationToken);

        if (result)
        {
            _localCache.RemoveSnapshot(dataId, group);

            var cacheKey = GetCacheKey(dataId, group, tenant);
            _configCache.TryRemove(cacheKey, out _);

            _logger?.LogDebug("Removed config {DataId}@{Group}", dataId, group);
        }

        return result;
    }

    public string GetServerStatus()
    {
        return _isHealthy && _grpcClient.IsConnected ? "UP" : "DOWN";
    }

    public void AddConfigFilter(IConfigFilter configFilter)
    {
        _filterChainManager.AddFilter(configFilter);
        _logger?.LogDebug("Added config filter: {FilterName}", configFilter.FilterName);
    }

    #endregion

    #region Fuzzy Watch Implementation

    public Task FuzzyWatchAsync(string groupNamePattern, IConfigFuzzyWatchEventWatcher watcher,
        CancellationToken cancellationToken = default)
    {
        return FuzzyWatchAsync("*", groupNamePattern, watcher, cancellationToken);
    }

    public async Task FuzzyWatchAsync(string dataIdPattern, string groupNamePattern,
        IConfigFuzzyWatchEventWatcher watcher, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var tenant = GetTenant() ?? "";
        var watchKey = GetFuzzyWatchKey(dataIdPattern, groupNamePattern, tenant);

        // Add to local watchers
        var entry = _fuzzyWatchers.GetOrAdd(watchKey, _ => new FuzzyWatchEntry
        {
            DataIdPattern = dataIdPattern,
            GroupPattern = groupNamePattern,
            Tenant = tenant
        });
        entry.AddWatcher(watcher);

        // Send watch request to server
        var context = new ConfigFuzzyListenContext
        {
            DataIdPattern = dataIdPattern,
            GroupPattern = groupNamePattern
        };

        await _transportClient.SendFuzzyWatchAsync(new List<ConfigFuzzyListenContext> { context },
            true, cancellationToken);

        _logger?.LogDebug("Added fuzzy watch for dataId={DataIdPattern}, group={GroupPattern}",
            dataIdPattern, groupNamePattern);
    }

    public Task<ISet<string>> FuzzyWatchWithGroupKeysAsync(string groupNamePattern,
        IConfigFuzzyWatchEventWatcher watcher, CancellationToken cancellationToken = default)
    {
        return FuzzyWatchWithGroupKeysAsync("*", groupNamePattern, watcher, cancellationToken);
    }

    public async Task<ISet<string>> FuzzyWatchWithGroupKeysAsync(string dataIdPattern, string groupNamePattern,
        IConfigFuzzyWatchEventWatcher watcher, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);

        var tenant = GetTenant() ?? "";
        var watchKey = GetFuzzyWatchKey(dataIdPattern, groupNamePattern, tenant);

        // Add to local watchers
        var entry = _fuzzyWatchers.GetOrAdd(watchKey, _ => new FuzzyWatchEntry
        {
            DataIdPattern = dataIdPattern,
            GroupPattern = groupNamePattern,
            Tenant = tenant
        });
        entry.AddWatcher(watcher);

        // Send watch request and get matching keys
        var context = new ConfigFuzzyListenContext
        {
            DataIdPattern = dataIdPattern,
            GroupPattern = groupNamePattern
        };

        var response = await _transportClient.FuzzyWatchAsync(new List<ConfigFuzzyListenContext> { context },
            true, cancellationToken);

        var matchedKeys = new HashSet<string>();
        if (response?.MatchedGroupKeys != null)
        {
            foreach (var key in response.MatchedGroupKeys)
            {
                matchedKeys.Add(key);
                _knownConfigs.TryAdd(key, new HashSet<string> { watchKey });
            }
        }

        _logger?.LogDebug("Added fuzzy watch with keys for dataId={DataIdPattern}, group={GroupPattern}, matched={Count}",
            dataIdPattern, groupNamePattern, matchedKeys.Count);

        return matchedKeys;
    }

    public Task CancelFuzzyWatchAsync(string groupNamePattern, IConfigFuzzyWatchEventWatcher watcher,
        CancellationToken cancellationToken = default)
    {
        return CancelFuzzyWatchAsync("*", groupNamePattern, watcher, cancellationToken);
    }

    public async Task CancelFuzzyWatchAsync(string dataIdPattern, string groupNamePattern,
        IConfigFuzzyWatchEventWatcher watcher, CancellationToken cancellationToken = default)
    {
        var tenant = GetTenant() ?? "";
        var watchKey = GetFuzzyWatchKey(dataIdPattern, groupNamePattern, tenant);

        if (_fuzzyWatchers.TryGetValue(watchKey, out var entry))
        {
            entry.RemoveWatcher(watcher);

            if (!entry.HasWatchers)
            {
                _fuzzyWatchers.TryRemove(watchKey, out _);

                // Send unwatch request
                var context = new ConfigFuzzyListenContext
                {
                    DataIdPattern = dataIdPattern,
                    GroupPattern = groupNamePattern
                };

                await _transportClient.SendFuzzyWatchAsync(new List<ConfigFuzzyListenContext> { context },
                    false, cancellationToken);
            }
        }

        _logger?.LogDebug("Cancelled fuzzy watch for dataId={DataIdPattern}, group={GroupPattern}",
            dataIdPattern, groupNamePattern);
    }

    #endregion

    #region Private Methods

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            await InitializeAsync(cancellationToken);
        }
    }

    private async Task ListenConfigLoopAsync(CancellationToken cancellationToken)
    {
        _logger?.LogInformation("Starting config listen loop");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var interval = _grpcClient.IsConnected ? ListenCheckIntervalMs : DisconnectedRetryIntervalMs;
                await Task.Delay(interval, cancellationToken);

                await _grpcClient.ConnectAsync(cancellationToken);
                _initialized = true;
                _isHealthy = true;
                if (_fuzzyConnectionId != _grpcClient.ConnectionId)
                {
                    foreach (var entry in _fuzzyWatchers.Values)
                        await _transportClient.SendFuzzyWatchAsync([new() { DataIdPattern = entry.DataIdPattern, GroupPattern = entry.GroupPattern }], true, cancellationToken);
                    _fuzzyConnectionId = _grpcClient.ConnectionId;
                }

                // Re-register all listeners
                var allCacheData = _configCache.Values.Where(c => c.HasListeners).ToList();
                if (allCacheData.Count > 0)
                {
                    await SendListenRequestAsync(allCacheData, true, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _isHealthy = false;
                _logger?.LogWarning(ex, "Error in config listen loop");
            }
        }

        _logger?.LogInformation("Config listen loop stopped");
    }

    private async Task SendListenRequestAsync(List<ConfigCacheData> cacheDataList, bool listen,
        CancellationToken cancellationToken)
    {
        if (cacheDataList.Count == 0) return;

        await _listenLock.WaitAsync(cancellationToken);
        try
        {
            var contexts = cacheDataList.Select(c => new ConfigListenContext
            {
                DataId = c.DataId,
                Group = c.Group,
                Tenant = c.Tenant,
                Md5 = c.Md5 ?? ""
            }).ToList();

            var response = await _transportClient.BatchListenAsync(contexts, listen, cancellationToken);
            if (response?.IsSuccess != true)
                throw new NacosException(response?.ErrorCode ?? NacosException.ServerError,
                    response?.Message ?? "Empty config listen response");
            if (listen)
            {
                _isHealthy = true;
                WriteTimestamp(ref _lastSuccessfulConfigListenUnixMilliseconds);
            }
            if (listen && response.ChangedConfigs != null)
            {
                foreach (var changed in response.ChangedConfigs)
                    if (_configCache.TryGetValue(GetCacheKey(changed.DataId, changed.Group, changed.Tenant), out var cached))
                        await RefreshConfigAsync(cached);
            }
        }
        finally
        {
            _listenLock.Release();
        }
    }

    private async Task SendUnlistenRequestAsync(ConfigCacheData cacheData)
    {
        try
        {
            await SendListenRequestAsync(new List<ConfigCacheData> { cacheData }, false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to send unlisten request for {DataId}@{Group}",
                cacheData.DataId, cacheData.Group);
        }
    }

    private void HandleConfigChangeNotify(ConfigChangeNotifyRequest request)
    {
        var cacheKey = GetCacheKey(request.DataId, request.Group, request.Tenant);

        _logger?.LogDebug("Received config change notify for {DataId}@{Group}", request.DataId, request.Group);

        if (_configCache.TryGetValue(cacheKey, out var cacheData))
        {
            // If server pushed the content directly, use it
            if (request.ContentPush && request.Content != null)
            {
                _ = ProcessContentPushAsync(cacheData, request);
            }
            else
            {
                // Need to fetch new content
                _ = RefreshConfigAsync(cacheData);
            }
        }
    }

    private async Task ProcessContentPushAsync(ConfigCacheData cacheData, ConfigChangeNotifyRequest request)
    {
        try
        {
            var content = request.Content!;

            // Apply filters (decrypt if needed)
            content = await ApplyFiltersOnGetAsync(cacheData.DataId, cacheData.Group, cacheData.Tenant,
                content, request.EncryptedDataKey, CancellationToken.None);

            var oldMd5 = cacheData.Md5;
            var newMd5 = request.Md5 ?? NacosUtils.GetMd5(content);

            if (oldMd5 != newMd5)
            {
                cacheData.Content = content;
                cacheData.Md5 = newMd5;
                cacheData.Type = request.Type;
                cacheData.EncryptedDataKey = request.EncryptedDataKey;
                cacheData.LastModified = request.LastModified;

                // Save to local cache
                _localCache.SaveSnapshot(cacheData.DataId, cacheData.Group, content);

                // Notify listeners
                NotifyListeners(cacheData, content, newMd5);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error processing content push for {DataId}@{Group}",
                cacheData.DataId, cacheData.Group);
        }
    }

    private async Task RefreshConfigAsync(ConfigCacheData cacheData)
    {
        try
        {
            var response = await _transportClient.QueryConfigAsync(
                cacheData.DataId, cacheData.Group, cacheData.Tenant, cancellationToken: CancellationToken.None);

            if (response?.IsSuccess == true)
                WriteTimestamp(ref _lastSuccessfulConfigFetchUnixMilliseconds);

            if (response?.ErrorCode is 300 or 404)
            {
                var hadContent = cacheData.Content != null;
                cacheData.Content = null;
                cacheData.Md5 = null;
                _localCache.RemoveSnapshot(cacheData.DataId, cacheData.Group);
                if (hadContent) NotifyListeners(cacheData, null, null);
                return;
            }

            if (response?.IsSuccess == true && response.Content != null)
            {
                var content = response.Content;

                // Apply filters (decrypt if needed)
                content = await ApplyFiltersOnGetAsync(cacheData.DataId, cacheData.Group, cacheData.Tenant,
                    content, response.EncryptedDataKey, CancellationToken.None);

                var oldMd5 = cacheData.Md5;
                var newMd5 = response.Md5 ?? NacosUtils.GetMd5(content);

                if (oldMd5 != newMd5)
                {
                    cacheData.Content = content;
                    cacheData.Md5 = newMd5;
                    cacheData.Type = response.ContentType;
                    cacheData.EncryptedDataKey = response.EncryptedDataKey;
                    cacheData.LastModified = response.LastModified;

                    // Save to local cache
                    _localCache.SaveSnapshot(cacheData.DataId, cacheData.Group, content);

                    // Notify listeners
                    NotifyListeners(cacheData, content, newMd5);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error refreshing config {DataId}@{Group}",
                cacheData.DataId, cacheData.Group);
        }
    }

    private void NotifyListeners(ConfigCacheData cacheData, string? content, string? md5)
    {
        var configInfo = new ConfigInfo
        {
            DataId = cacheData.DataId,
            Group = cacheData.Group,
            Tenant = cacheData.Tenant,
            Content = content,
            Md5 = md5,
            Type = cacheData.Type,
            EncryptedDataKey = cacheData.EncryptedDataKey,
            LastModified = cacheData.LastModified
        };

        foreach (var listener in cacheData.GetListeners())
        {
            try
            {
                listener.OnReceiveConfigInfo(configInfo);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error notifying listener for {DataId}@{Group}",
                    cacheData.DataId, cacheData.Group);
            }
        }
    }

    private void HandleFuzzyWatchChangeNotify(ConfigFuzzyWatchChangeNotifyRequest request)
    {
        _logger?.LogDebug("Received fuzzy watch change notify for {DataId}@{Group}, Type={ChangeType}",
            request.DataId, request.Group, request.ChangedType);

        // Update known configs
        var configKey = GetCacheKey(request.DataId, request.Group, request.Tenant);
        if (request.ChangedType == ConfigChangedType.AddConfig)
        {
            _knownConfigs.TryAdd(configKey, new HashSet<string>());
        }
        else if (request.ChangedType == ConfigChangedType.DeleteConfig)
        {
            _knownConfigs.TryRemove(configKey, out _);
        }

        // Notify matching watchers
        foreach (var entry in _fuzzyWatchers.Values)
        {
            if (!string.IsNullOrEmpty(entry.Tenant) && entry.Tenant != request.Tenant)
            {
                continue;
            }

            if (MatchesPattern(request.DataId, entry.DataIdPattern) &&
                MatchesPattern(request.Group, entry.GroupPattern))
            {
                var changeEvent = ConfigFuzzyWatchChangeEvent.Build(
                    request.Tenant ?? "",
                    request.Group,
                    request.DataId,
                    request.ChangedType,
                    request.SyncType);

                foreach (var watcher in entry.GetWatchers())
                {
                    try
                    {
                        var scheduler = watcher.Scheduler;
                        if (scheduler != null)
                        {
                            Task.Factory.StartNew(() => watcher.OnEvent(changeEvent),
                                CancellationToken.None, TaskCreationOptions.None, scheduler);
                        }
                        else
                        {
                            watcher.OnEvent(changeEvent);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "Error notifying fuzzy watcher for {DataId}@{Group}",
                            request.DataId, request.Group);
                    }
                }
            }
        }
    }

    private void UpdateCache(string dataId, string group, string? tenant, string content,
        string? md5, string? type, string? encryptedDataKey, long lastModified)
    {
        var cacheKey = GetCacheKey(dataId, group, tenant);
        var cacheData = _configCache.GetOrAdd(cacheKey, _ => new ConfigCacheData(dataId, group, tenant));

        cacheData.Content = content;
        cacheData.Md5 = md5 ?? NacosUtils.GetMd5(content);
        cacheData.Type = type;
        cacheData.EncryptedDataKey = encryptedDataKey;
        cacheData.LastModified = lastModified;
    }

    private async Task<string> ApplyFiltersOnGetAsync(string dataId, string group, string? tenant,
        string content, string? encryptedDataKey, CancellationToken cancellationToken)
    {
        if (!_filterChainManager.HasFilters)
        {
            return content;
        }

        var request = new global::RedNb.Nacos.Config.Filter.ConfigRequest(dataId, group, tenant, content);
        request.EncryptedDataKey = encryptedDataKey;
        var response = new global::RedNb.Nacos.Config.Filter.ConfigResponse { Content = content };
        response.EncryptedDataKey = encryptedDataKey;

        await _filterChainManager.DoFilterAsync(request, response, cancellationToken);

        return response.Content ?? content;
    }

    private async Task<FilterResult> ApplyFiltersOnPublishAsync(string dataId, string group, string? tenant,
        string content, string? type, CancellationToken cancellationToken)
    {
        if (!_filterChainManager.HasFilters)
        {
            return new FilterResult(content, null);
        }

        var request = new global::RedNb.Nacos.Config.Filter.ConfigRequest(dataId, group, tenant, content);
        request.PutParameter(ConfigRequestKeys.Type, type);
        var response = new global::RedNb.Nacos.Config.Filter.ConfigResponse { Content = content };

        await _filterChainManager.DoFilterAsync(request, response, cancellationToken);

        return new FilterResult(response.Content ?? content, response.EncryptedDataKey);
    }

    private static bool MatchesPattern(string value, string pattern)
    {
        if (pattern == "*") return true;

        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*")
            .Replace("\\?", ".") + "$";

        return Regex.IsMatch(value, regexPattern, RegexOptions.IgnoreCase);
    }

    private string GetGroupOrDefault(string? group)
    {
        return string.IsNullOrWhiteSpace(group) ? NacosConstants.DefaultGroup : group.Trim();
    }

    private string? GetTenant()
    {
        return string.IsNullOrWhiteSpace(_options.Namespace) ? null : _options.Namespace;
    }

    private static DateTimeOffset? ReadTimestamp(long unixMilliseconds)
    {
        return unixMilliseconds == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds);
    }

    private static void WriteTimestamp(ref long timestamp)
    {
        Interlocked.Exchange(ref timestamp, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static string GetCacheKey(string dataId, string group, string? tenant)
    {
        return NacosUtils.GetGroupKey(dataId, group, tenant);
    }

    private static string GetFuzzyWatchKey(string dataIdPattern, string groupPattern, string tenant)
    {
        return $"{dataIdPattern}@@{groupPattern}@@{tenant}";
    }

    #endregion

    #region Lifecycle

    public async Task ShutdownAsync()
    {
        await DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await _cts.CancelAsync();

        // Wait for listen task
        if (_listenTask != null)
        {
            try { await _listenTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* Ignore */ }
        }

        await _transportClient.DisposeAsync();
        await _grpcClient.DisposeAsync();

        _cts.Dispose();
        _listenLock.Dispose();

        _logger?.LogInformation("NacosGrpcConfigService disposed");
    }

    #endregion

    #region Internal Types

    private readonly record struct FilterResult(string Content, string? EncryptedDataKey);

    private class ConfigCacheData
    {
        private readonly List<IConfigChangeListener> _listeners = new();
        private readonly object _lock = new();

        public string DataId { get; }
        public string Group { get; }
        public string? Tenant { get; }
        public string? Content { get; set; }
        public string? Md5 { get; set; }
        public string? Type { get; set; }
        public string? EncryptedDataKey { get; set; }
        public long LastModified { get; set; }

        public bool HasListeners
        {
            get { lock (_lock) { return _listeners.Count > 0; } }
        }

        public ConfigCacheData(string dataId, string group, string? tenant)
        {
            DataId = dataId;
            Group = group;
            Tenant = tenant;
        }

        public void AddListener(IConfigChangeListener listener)
        {
            lock (_lock)
            {
                if (!_listeners.Contains(listener))
                {
                    _listeners.Add(listener);
                }
            }
        }

        public void RemoveListener(IConfigChangeListener listener)
        {
            lock (_lock)
            {
                _listeners.Remove(listener);
            }
        }

        public List<IConfigChangeListener> GetListeners()
        {
            lock (_lock)
            {
                return new List<IConfigChangeListener>(_listeners);
            }
        }
    }

    private class FuzzyWatchEntry
    {
        private readonly List<IConfigFuzzyWatchEventWatcher> _watchers = new();
        private readonly object _lock = new();

        public string DataIdPattern { get; init; } = "";
        public string GroupPattern { get; init; } = "";
        public string Tenant { get; init; } = "";

        public bool HasWatchers
        {
            get { lock (_lock) { return _watchers.Count > 0; } }
        }

        public void AddWatcher(IConfigFuzzyWatchEventWatcher watcher)
        {
            lock (_lock)
            {
                if (!_watchers.Contains(watcher))
                {
                    _watchers.Add(watcher);
                }
            }
        }

        public void RemoveWatcher(IConfigFuzzyWatchEventWatcher watcher)
        {
            lock (_lock)
            {
                _watchers.Remove(watcher);
            }
        }

        public List<IConfigFuzzyWatchEventWatcher> GetWatchers()
        {
            lock (_lock)
            {
                return new List<IConfigFuzzyWatchEventWatcher>(_watchers);
            }
        }
    }

    #endregion
}
