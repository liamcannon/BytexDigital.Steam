using System;
using System.Net;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using BytexDigital.Steam.ContentDelivery.Exceptions;
using BytexDigital.Steam.ContentDelivery.Models;
using BytexDigital.Steam.ContentDelivery.Models.Downloading;
using BytexDigital.Steam.Core;
using BytexDigital.Steam.Core.Enumerations;
using BytexDigital.Steam.Core.Structs;
using Nito.AsyncEx;
using SteamKit2.CDN;
using SteamKit2.Internal;
using SteamKit = SteamKit2;

namespace BytexDigital.Steam.ContentDelivery;

public class SteamContentClient : IAsyncDisposable
{
    private const string DefaultBranch = "public";

    // Cache
    private readonly ConcurrentDictionary<AppId, ulong> _appAccessTokens = new();

    // Cache
    private readonly ConcurrentDictionary<uint, SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>
        _appProductInfos = new();

    private readonly CancellationTokenSource _cancellationTokenSource;

    // Read once at construction. Reading Token from a disposed source throws.
    private readonly CancellationToken _cancellationToken;

    // Cache
    private readonly ConcurrentDictionary<DepotId, byte[]> _depotKeys = new();

    // Cache
    private readonly ConcurrentDictionary<uint, ulong> _packageAccessTokens = new();

    // Cache
    private readonly ConcurrentDictionary<uint, SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>
        _packageProductInfos = new();

    // Shared server pools
    private readonly ConcurrentDictionary<AppId, SteamCdnServerPool> _serverPools = new();

    private readonly AsyncLock _serverPoolsLock = new();

    // Retired pool disposals are tracked until completion.
    // Accessed under _serverPoolsLock.
    private readonly HashSet<Task> _retiredPoolDisposals = new();

    private readonly Lock _disposeLock = new();
    private Task? _disposeTask;
    private bool _disposeStarted;

    public CancellationToken CancellationToken => _cancellationToken;
    public SteamClient SteamClient { get; }

    public ILogger? Logger { get; set; }

    // Lets tests supply pools that do not talk to Steam. Not set in normal use.
    internal Func<AppId, SteamCdnServerPool>? CdnPoolFactory { get; set; }

    internal SteamKit.Internal.PublishedFile PublishedFileService { get; }
    internal SteamKit.SteamUser SteamUser { get; }
    internal SteamKit.SteamApps SteamApps { get; }
    internal SteamKit.SteamUnifiedMessages SteamUnifiedMessagesService { get; }
    internal int MaxConcurrentDownloadsPerTask { get; }

    // CDN token caching and refresh coordination.
    private readonly CdnAuthTokenCache _cdnAuthTokenCache = new();

    public SteamContentClient(SteamClient steamClient, int maxConcurrentDownloadsPerTask = 10)
    {
        SteamClient = steamClient;
        var steamUnifiedMessages = SteamClient.InternalClient
        .GetHandler<SteamKit.SteamUnifiedMessages>()
        ?? throw new InvalidOperationException(
            "SteamKit did not provide the SteamUnifiedMessages handler.");

        SteamUnifiedMessagesService = steamUnifiedMessages;
        PublishedFileService = steamUnifiedMessages.CreateService<PublishedFile>();

        MaxConcurrentDownloadsPerTask = maxConcurrentDownloadsPerTask;

        SteamApps = SteamClient.InternalClient
            .GetHandler<SteamKit.SteamApps>()
            ?? throw new InvalidOperationException(
                "SteamKit did not provide the SteamApps handler.");

        SteamUser = SteamClient.InternalClient
            .GetHandler<SteamKit.SteamUser>()
            ?? throw new InvalidOperationException(
                "SteamKit did not provide the SteamUser handler.");

        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(SteamClient.CancellationToken);
        _cancellationToken = _cancellationTokenSource.Token;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            _disposeTask ??= DisposeCoreAsync();

            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        List<SteamCdnServerPool> pools;
        List<Task> retiredPoolDisposals;

        {
            using var lk = await _serverPoolsLock.LockAsync().ConfigureAwait(false);

            _disposeStarted = true;

            pools = _serverPools.Values.ToList();
            retiredPoolDisposals = _retiredPoolDisposals.ToList();

            _serverPools.Clear();
        }

        _cancellationTokenSource.Cancel();

        try
        {
            await Task.WhenAll(
                pools.Select(pool => pool.DisposeAsync().AsTask())
                    .Concat(retiredPoolDisposals))
                .ConfigureAwait(false);
        }
        finally
        {
            _cancellationTokenSource.Dispose();
        }
    }

    public async Task<Manifest> GetManifestAsync(
        AppId appId,
        DepotId depotId,
        ManifestId manifestId,
        CancellationToken cancellationToken = default)
    {
        if (manifestId == default)
        {
            throw new SteamManifestDownloadException($"Manifest with id = {manifestId} cannot be downloaded.");
        }

        await SteamClient.AwaitReadyAsync(cancellationToken);

        var (pool, operationLease) = await BeginPoolOperationAsync(appId, cancellationToken);

        // Held for the whole manifest download: server selection, auth token, depot key,
        // request code, retries and auth recovery. Pool disposal waits for this.
        using var leaseScope = operationLease;

        var attempts = 0;
        const int maxAttempts = 5;

        Exception? lastException = null;
        CdnServerLease? serverLeaseForAuthRetry = null;
        var recoveryProbeAttempted = false;

        while (attempts < maxAttempts)
        {
            // Keep the same lease checked out while an authentication-token replacement retry is pending.
            CdnServerLease? serverLease = serverLeaseForAuthRetry;
            var retryingWithReplacementToken = serverLease.HasValue;
            var retainServerForRetry = false;
            serverLeaseForAuthRetry = null;

            var server = serverLease?.Server;
            var cdnAuthToken = (string?) null;
            var disposition = CdnServerDisposition.Abandoned;
            var cdnRequestStarted = false;
            var cdnRequestSucceeded = false;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                serverLease ??= pool.GetServerForDownload(
                    cancellationToken,
                    allowRecoveryProbe: !recoveryProbeAttempted,
                    operationLease: operationLease);
                server = serverLease.Value.Server;

                if (serverLease.Value.RecoveryProbe.HasValue)
                {
                    recoveryProbeAttempted = true;
                }

                cdnAuthToken = await GetCdnAuthTokenForDownloadAsync(
                    appId,
                    depotId,
                    server,
                    cancellationToken).ConfigureAwait(false);

                Logger?.LogDebug(
                    "Manifest {ManifestId} of depot {DepotId}: attempt {Attempt} of {MaxAttempts} via {Host} ({Type}), auth token: {HasToken}.",
                    manifestId, depotId, attempts + 1, maxAttempts, server.Host, server.Type, cdnAuthToken != null);

                // Failures obtaining a depot key or manifest request code do not say anything about the CDN host.
                var depotKey = await GetDepotKeyAsync(depotId, appId)
                    .WaitAsync(cancellationToken);

                var manifestCode =
                    await SteamClient._steamContentHandler.GetManifestRequestCode(depotId, appId, manifestId)
                        .WaitAsync(cancellationToken);

                cdnRequestStarted = true;
                // Keep caller cancellation outside the tracked operation.
                // WaitAsync cancels the caller's wait, not the underlying SteamKit HTTP request.
                var manifest =
                    await pool.ExecuteCdnOperationAsync(
                            operationLease,
                            cdnClient => cdnClient.DownloadManifestAsync(
                                depotId,
                                manifestId,
                                manifestCode,
                                server,
                                depotKey,
                                pool.DesignatedProxyServer,
                                cdnAuthToken: cdnAuthToken))
                        .WaitAsync(cancellationToken);

                // The CDN has successfully served the manifest. Filename decryption is a local operation and
                // must not cause this endpoint to be marked unhealthy if it fails.
                cdnRequestSucceeded = true;
                disposition = CdnServerDisposition.Succeeded;

                if (manifest.FilenamesEncrypted)
                {
                    manifest.DecryptFilenames(depotKey);
                }

                Logger?.LogDebug(
                    "Manifest {ManifestId} of depot {DepotId} downloaded via {Host}.",
                    manifestId, depotId, server.Host);
                return manifest;
            }
            catch (OperationCanceledException)
            {
                // Cancellation is not evidence that a server is faulty. For a recovery lease, Abandoned
                // releases the probe without restoring the dropped endpoint.
                disposition = CdnServerDisposition.Abandoned;
                throw;
            }
            catch (Exception ex) when (ex is SteamAccessDeniedException or SteamNoContentServerFoundException)
            {
                // Neither exception establishes whether the endpoint can serve CDN content.
                disposition = CdnServerDisposition.Abandoned;
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;

                if (cdnRequestStarted && !cdnRequestSucceeded)
                {
                    disposition = CdnServerDisposition.Failed;
                }
                else if (!cdnRequestStarted)
                {
                    disposition = CdnServerDisposition.Abandoned;
                }

                // A CDN gets one authentication-recovery attempt per download sequence. Keep its lease
                // checked out while retrying with the replacement token.
                if (server is not null)
                {
                    CdnAuthRecoveryAction recoveryAction;

                    var forbidden = server.Type == "CDN" &&
                        ex is SteamKit.SteamKitWebRequestException
                            { StatusCode: HttpStatusCode.Forbidden };

                    try
                    {
                        recoveryAction = await CdnAuthRecoveryPolicy.HandleForbiddenAsync(
                            isCdnServer: server.Type == "CDN",
                            isForbidden: forbidden,
                            retryingWithReplacementToken: retryingWithReplacementToken,
                            canRetry: attempts + 1 < maxAttempts,
                            refreshTokenAsync: tokenCancellationToken =>
                                RefreshCdnAuthTokenAsync(
                                    appId,
                                    depotId,
                                    server,
                                    cdnAuthToken,
                                    tokenCancellationToken),
                            invalidateRejectedTokenAsync: async tokenCancellationToken =>
                            {
                                await InvalidateCdnAuthTokenIfMatchesAsync(
                                    depotId,
                                    server,
                                    cdnAuthToken,
                                    tokenCancellationToken).ConfigureAwait(false);
                            },
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        disposition = CdnServerDisposition.Abandoned;
                        throw;
                    }

                    if (recoveryAction == CdnAuthRecoveryAction.RetrySameServer)
                    {
                        serverLeaseForAuthRetry = serverLease;
                        retainServerForRetry = true;
                    }
                    else
                    {
                        disposition = CdnAuthRecoveryPolicy.ApplyRecoveryDisposition(
                            disposition,
                            forbidden,
                            recoveryAction,
                            () => operationLease.ExcludeServer(server));
                    }
                }

                if (retainServerForRetry)
                {
                    // A 403 that is about to be retried once with a replacement token is expected to be
                    // fixed by that retry, so it does not need a stack trace.
                    Logger?.LogWarning(
                        "HTTP 403 from CDN {Host} for manifest {ManifestId} of depot {DepotId}. " +
                        "Attempt {Attempt} of {MaxAttempts}. Retrying same server once with replacement auth token.",
                        server?.Host, manifestId, depotId, attempts + 1, maxAttempts);
                }
                else
                {
                    Logger?.LogWarning(
                        ex,
                        "Manifest {ManifestId} of depot {DepotId} failed via {Host} on attempt {Attempt} ({Status}).",
                        manifestId, depotId, server?.Host, attempts + 1,
                        (ex as SteamKit.SteamKitWebRequestException)?.StatusCode);
                }
            }
            finally
            {
                if (serverLease.HasValue && !retainServerForRetry)
                {
                    pool.ReturnServer(serverLease.Value, disposition);
                }

                attempts += 1;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        throw new SteamManifestDownloadException(
            $"Could not download the manifest = {manifestId} after {maxAttempts} attempts.",
            lastException);
    }

    // Gets the current pool for the app and admits an operation on it. If the pool was being
    // replaced between those two steps, ask for the current one again.
    internal async Task<(SteamCdnServerPool Pool, CdnOperationLease Lease)> BeginPoolOperationAsync(
        AppId appId,
        CancellationToken cancellationToken)
    {
        // Ends by returning, or by rethrowing once attempt reaches 2 (three tries in total)
        for (var attempt = 0; ; attempt++)
        {
            var pool = await GetSteamCdnServerPoolAsync(appId, cancellationToken);

            try
            { return (pool, pool.BeginCdnOperation()); }
            catch (ObjectDisposedException) when (attempt < 2)
            { /* pool was replaced while we were asking, try again */ }
        }
    }

    internal async Task<SteamCdnServerPool> GetSteamCdnServerPoolAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        SteamCdnServerPool serverPool;
        SteamCdnServerPool? replacedPool = null;
        TaskCompletionSource<bool>? replacedPoolDisposal = null;

        using (await _serverPoolsLock.LockAsync(cancellationToken))
        {
            ObjectDisposedException.ThrowIf(_disposeStarted, this);

            if (_serverPools.TryGetValue(appId, out var existingPool))
            {
                if (!existingPool.IsExhausted)
                {
                    return existingPool;
                }

                // The pool gave up because Steam returned no servers. Replace it so later calls can try again.
                replacedPool = existingPool;

                // Register before releasing the lock so client disposal
                // cannot miss the retired pool.
                replacedPoolDisposal = new(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                _retiredPoolDisposals.Add(replacedPoolDisposal.Task);
            }

            serverPool = CdnPoolFactory?.Invoke(appId)
                        ?? new SteamCdnServerPool(this, appId) { Logger = Logger };
            _serverPools[appId] = serverPool;
        }
        // Start disposal outside the lookup lock.
        if (replacedPool != null && replacedPoolDisposal != null)
        {
            // Disposal waits for work admitted on the old pool. That must never happen while holding the
            // lock, because every other lookup, for any app, would wait behind it.
            _ = DisposeReplacedPoolAsync(replacedPool, replacedPoolDisposal);
        }

        return serverPool;
    }

    private async Task DisposeReplacedPoolAsync(
        SteamCdnServerPool pool,
        TaskCompletionSource<bool> disposalCompletion)
    {
        try
        { 
            await pool.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        { 
            Logger?.LogWarning(ex, "Disposing a replaced CDN server pool failed.");
        }
        finally
        {
            try
            {
                using (await _serverPoolsLock.LockAsync().ConfigureAwait(false))
                {
                    _retiredPoolDisposals.Remove(disposalCompletion.Task);
                }
            }
            finally
            {
                disposalCompletion.TrySetResult(true);
            }
        }
    }

    private static string CdnKey(DepotId depotId, string host) =>
        $"{depotId.Id}:{host}";

    // The cached token for this depot on this server, or null if the server never asked for one
    internal string? GetCdnAuthToken(DepotId depotId, Server server)
    {
        var host = server.Host;

        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        return _cdnAuthTokenCache.GetToken(CdnKey(depotId, host));
    }

    internal async Task<string?> GetCdnAuthTokenForDownloadAsync(
        AppId appId,
        DepotId depotId,
        Server server,
        CancellationToken cancellationToken)
    {
        var token = GetCdnAuthToken(depotId, server);

        // Reuse any cached response, including a successful empty-token response.
        if (token is not null)
        {
            return token;
        }

        // Proactively request a token for China-only CDN servers.
        // This is best-effort because SteamChinaOnly does not
        // guarantee that the server requires token authentication.
        if (server.Type != "CDN" || !server.SteamChinaOnly)
        {
            return null;
        }

        await RefreshCdnAuthTokenAsync(
            appId,
            depotId,
            server,
            rejectedToken: null,
            cancellationToken).ConfigureAwait(false);

        // Check the cache even when no non-empty token was returned.
        // An empty string represents a successfully cached response.
        token = GetCdnAuthToken(depotId, server);

        if (token is not null)
        {
            return token;
        }

        Logger?.LogDebug(
            "CDN auth for depot {DepotId} via {Host}: no usable token obtained proactively; continuing with normal request and recovery handling.",
            depotId, server.Host);

        return null;
    }

    internal Task<bool> InvalidateCdnAuthTokenIfMatchesAsync(
        DepotId depotId,
        Server server,
        string? rejectedToken,
        CancellationToken cancellationToken)
    {
        var host = server.Host;

        if (string.IsNullOrWhiteSpace(host) ||
            string.IsNullOrWhiteSpace(rejectedToken))
        {
            return Task.FromResult(false);
        }

        return _cdnAuthTokenCache.InvalidateIfTokenMatchesAsync(
            CdnKey(depotId, host),
            rejectedToken,
            cancellationToken);
    }

    /// <summary>
    ///     Called after a CDN server answers 403. Returns true if the request
    ///     can be retried on the same server with a replacement authentication
    ///     token. Returns false if recovery fails and the current operation
    ///     should exclude that host.rth retrying on this server
    /// </summary>
    internal async Task<bool> RefreshCdnAuthTokenAsync(
        AppId appId,
        DepotId depotId,
        Server server,
        string? rejectedToken,
        CancellationToken cancellationToken)
    {
        var host = server.Host;

        if (string.IsNullOrWhiteSpace(host))
        {
            // A CDN authentication token cannot be requested without a host name.
            return false;
        }

        // One request at a time, so many workers failing together only ask Steam once.
        // A valid token that is not the rejected one means another worker already refreshed it.
        var refreshed = await _cdnAuthTokenCache.RefreshAsync(
            CdnKey(depotId, host),
            rejectedToken,
            async tokenCancellationToken =>
            {
                try
                {
                    var auth = await SteamClient._steamContentHandler
                        .GetCDNAuthToken(appId, depotId, host)
                        .WaitAsync(tokenCancellationToken)
                        .ConfigureAwait(false);

                    if (auth.Result != SteamKit.EResult.OK)
                    {
                        Logger?.LogWarning(
                            "CDN auth refresh for depot {DepotId} via {Host} failed: Steam result {Result}.",
                            depotId,
                            host,
                            auth.Result);

                        return null;
                    }

                    var token = auth.Token ?? string.Empty;
                    var hasToken = !string.IsNullOrWhiteSpace(token);

                    Logger?.LogDebug(
                        "CDN auth refresh for depot {DepotId} via {Host}: Steam result {Result}; token returned: {HasToken}; expiration: {Expiration}.",
                        depotId,
                        host,
                        auth.Result,
                        hasToken,
                        auth.Expiration);

                    return new CdnAuthTokenCache.Entry(
                        auth.Token,
                        auth.Expiration);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning(
                        ex,
                        "CDN auth refresh request for depot {DepotId} via {Host} threw an exception.",
                        depotId,
                        host);

                    throw;
                }
            },
            cancellationToken).ConfigureAwait(false);

        return refreshed &&
                !string.IsNullOrWhiteSpace(GetCdnAuthToken(depotId, server));
    }

    public async Task<byte[]> GetDepotKeyAsync(DepotId depotId, AppId appId)
    {
        if (_depotKeys.TryGetValue(depotId, out var cachedKey))
        {
            return cachedKey;
        }

        var result = await SteamApps.GetDepotDecryptionKey(depotId, appId);

        if (result.Result != SteamKit.EResult.OK)
        {
            if (result.Result == SteamKit.EResult.AccessDenied)
            {
                throw new SteamDepotAccessDeniedException(depotId);
            }

            throw new SteamDepotKeyNotRetrievableException(depotId, result.Result);
        }

        // If another thread stored a key while we were waiting on Steam, keep theirs
        return _depotKeys.GetOrAdd(depotId, result.DepotKey);
    }

    public async Task<PublishedFileDetails> GetPublishedFileDetailsAsync(
        PublishedFileId publishedFileId,
        CancellationToken cancellationToken = default)
    {
        var data = (await GetPublishedFileDetailsAsync(new[] { publishedFileId }, cancellationToken))
            .FirstOrDefault();

        if (data == null)
        {
            throw new SteamPublishedFileDetailsFetchException();
        }

        return data;
    }

    public async Task<IReadOnlyList<PublishedFileDetails>> GetPublishedFileDetailsAsync(
        IEnumerable<PublishedFileId> publishedFileIds,
        CancellationToken cancellationToken = default)
    {
        var request = new CPublishedFile_GetDetails_Request();

        foreach (var publishedFileId in publishedFileIds)
        {
            request.publishedfileids.Add(publishedFileId);
        }

        var result = await PublishedFileService.GetDetails(request)
            .ToTask()
            .WaitAsync(cancellationToken);

        if (result.Result != SteamKit.EResult.OK)
        {
            throw new SteamPublishedFileDetailsFetchException(result.Result);
        }

        return result.Body.publishedfiledetails;
    }

    public async Task<IList<PublishedFileDetails>> GetPublishedFilesForAppIdRawAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        var paginationCursor = "*";
        var items = new List<PublishedFileDetails>();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var requestDetails = new CPublishedFile_QueryFiles_Request
            {
                query_type = (uint) SteamKit.EPublishedFileQueryType.RankedByPublicationDate,
                cursor = paginationCursor,
                creator_appid = appId,
                appid = appId,
                numperpage = 100,

                return_vote_data = true,
                return_children = true,
                return_for_sale_data = true,
                return_kv_tags = true,
                return_metadata = true,
                return_tags = true,
                return_previews = true,
                return_details = true,
                return_short_description = true
            };


            var methodResponse = await PublishedFileService.QueryFiles(requestDetails)
                .ToTask()
                .WaitAsync(cancellationToken);

            var returnedItems = methodResponse.Body;

            items.AddRange(returnedItems.publishedfiledetails);
            paginationCursor = returnedItems.next_cursor;

            if (returnedItems.publishedfiledetails.Count == 0)
            {
                break;
            }
        }

        return items;
    }

    public Task<IDownloadHandler> GetPublishedFileDataAsync(
        PublishedFileId publishedFileId,
        ManifestId? manifestId = default,
        CancellationToken cancellationToken = default)
	{
        return GetPublishedFileDataAsync(
            publishedFileId,
            manifestId,
            cancellationToken,
            allowLegacyDownloadHandler: false,
            knownManifest: null);
    }

    public async Task<IDownloadHandler> GetPublishedFileDataAsync(
        PublishedFileId publishedFileId,
        ManifestId? manifestId,
        CancellationToken cancellationToken,
        bool allowLegacyDownloadHandler,
        Manifest? knownManifest)
    {
        var publishedFileDetails = await GetPublishedFileDetailsAsync(publishedFileId, cancellationToken);

        if (publishedFileDetails.consumer_appid == 0)
        {
            throw new SteamPublishedFileNotFoundException(publishedFileId);
        }

        if (publishedFileDetails.file_type != (uint) SteamKit.EWorkshopFileType.Community)
        {
            throw new SteamPublishedFileIsNotDownloadableException(
                publishedFileId,
                (SteamKit.EWorkshopFileType) publishedFileDetails.file_type);
        }

        if (allowLegacyDownloadHandler &&
            !string.IsNullOrEmpty(publishedFileDetails.file_url))
        {
            return new LegacyDownloadHandler(publishedFileDetails.file_url, publishedFileDetails.filename);
        }

        // Request access if necessary
        if (!await GetHasAccessAsync(publishedFileDetails.consumer_appid, cancellationToken))
        {
            var gotFreeLicense = await GetFreeLicenseAsync(publishedFileDetails.consumer_appid, cancellationToken);

            if (!gotFreeLicense)
            {
                throw new SteamRequiredLicenseNotFoundException(publishedFileDetails.consumer_appid);
            }
        }

        // A caller may pass default(ManifestId) to mean "not known". That is a value, not null.
        if (!manifestId.HasValue || manifestId.Value.Id == 0)
        {
            manifestId = knownManifest?.ManifestId ?? publishedFileDetails.hcontent_file;
        }

        if (knownManifest != null && knownManifest.ManifestId.Id != manifestId.Value.Id)
        {
            throw new ArgumentException(
                "The supplied manifest does not match the requested manifest ID.",
                nameof(knownManifest));
        }

        if (!manifestId.HasValue || manifestId.Value.Id == 0)
        {
            throw new SteamAccessDeniedException(
                "Cannot download workshop item because no manifest id was found (Maybe you don't have access to this workshop).");
        }

        return await GetAppDataInternalAsync(
            publishedFileDetails.consumer_appid,
            publishedFileDetails.consumer_appid,
            manifestId.Value,
            true,
            cancellationToken,
            knownManifest);
    }

    public async Task<IDownloadHandler> GetAppDataAsync(
        AppId appId,
        string branch = DefaultBranch,
        string? branchPassword = null,
        bool skipInaccessibleDepots = true,
        Func<Depot, bool>? depotIdCondition = null,
        CancellationToken cancellationToken = default)
    {
        // Get all depots that are part of the branch
        var depots = await GetDepotsAsync(appId, branch, true, cancellationToken);

        // If the user specified a more detailed list of depots to download, filter for them
        depotIdCondition ??= x => true;
        depots = depots.Where(x => depotIdCondition.Invoke(x)).ToList();

        if (depots.Count == 0)
        {
            throw new SteamDownloadCriteriaHaveNoResultException(
                "No depot to download found that matches the criteria.");
        }

        var multipleFilesHandlers = new List<IDownloadHandler>();

        // For each depot, create an individual download handler that will download that depot
        foreach (var depot in depots)
        {
            try
            {
                if (!await GetHasAccessAsync(depot.Id, cancellationToken))
                {
                    throw new SteamDepotAccessDeniedException(depot.Id);
                }
                
                if (depot.Manifests.Any())
                {
                    var manifest = await GetManifestAsync(
                        appId,
                        depot.Id,
                        depot.Manifests.First().ManifestId,
                        cancellationToken);

                    multipleFilesHandlers.Add(new DefaultDownloadHandler(this, manifest, appId, depot.Id));
                }

                if (depot.EncryptedManifests.Any())
                {
                    if (branchPassword == null)
                    {
                        throw new SteamInvalidBranchPasswordException(appId, depot.Id, branch);
                    }


                    var decryptedManifestMeta = await DecryptDepotManifestAsync(
                        depot.EncryptedManifests.First(),
                        branchPassword);

                    var manifest = await GetManifestAsync(
                        appId,
                        depot.Id,
                        decryptedManifestMeta.ManifestId,
                        cancellationToken);

                    multipleFilesHandlers.Add(new DefaultDownloadHandler(this, manifest, appId, depot.Id));
                }
            }
            catch (SteamAccessDeniedException)
            {
                if (skipInaccessibleDepots)
                {
                    continue;
                }

                throw;
            }
        }

        return new MultiDepotDownloadHandler(multipleFilesHandlers);
    }

    public async Task<IDownloadHandler> GetAppDataAsync(
        AppId appId,
        DepotId depotId,
        string branch = DefaultBranch,
        string? branchPassword = null,
        bool skipInaccessibleDepots = true,
        CancellationToken cancellationToken = default)
    {
        return await GetAppDataAsync(
            appId,
            branch,
            branchPassword,
            skipInaccessibleDepots,
            x => x.Id == depotId,
            cancellationToken);
    }

    public async Task<IDownloadHandler> GetAppDataAsync(
        AppId appId,
        DepotId depotId,
        ManifestId manifestId,
        CancellationToken cancellationToken = default)
    {
        return await GetAppDataInternalAsync(
            appId,
            depotId,
            manifestId,
            false,
            cancellationToken);
    }

    private static SteamKit.KeyValue GetDepotsSection(
        SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo appInfo,
        AppId appId)
    {
        return appInfo.KeyValues.Children.FirstOrDefault(x => x.Name == "depots")
               ?? throw new SteamDepotNotFoundException($"App {appId} has no depot information.");
    }

    public async Task<IReadOnlyList<Depot>> GetDepotsAsync(
        AppId appId,
        string? branch = null,
        bool resolveSharedDepots = true,
        CancellationToken cancellationToken = default)
    {
        if (branch != null)
        {
            // Check if the branch exists.
            if ((await GetBranchesAsync(appId, cancellationToken)).All(
                    b => !string.Equals(b.Name, branch, StringComparison.OrdinalIgnoreCase)))
            {
                throw new SteamBranchNotFoundException(appId, branch);
            }
        }

        var appInfo = await GetAppInfoAsync(appId, cancellationToken);
        var allDepotData = GetDepotsSection(appInfo, appId);
        var filteredDepotData = new List<SteamKit.KeyValue>();
        var parsedDepots = new List<Depot>();

        foreach (var depotData in allDepotData.Children)
        {
            if (!uint.TryParse(depotData.Name, out var depotId))
            {
                // This is not a depot but instead meta information.
                // Maybe we'll be interested in it at a later point in development.
                continue;
            }

            var isSharedInstall = depotData["sharedinstall"].AsBoolean();
            AppId? depotFromApp = depotData["depotfromapp"].AsUnsignedInteger();

            if (depotFromApp.Value.Id == default)
            {
                depotFromApp = null;
            }

            // If this is a shared install, fetch the depot data separately, because this "link" to the actual depot
            // will not contain any manifests!
            if (isSharedInstall && resolveSharedDepots && depotFromApp.HasValue)
            {
                var sharedAppInfo = await GetAppInfoAsync(depotFromApp!.Value, cancellationToken);
                var sharedAppInfoDepots = GetDepotsSection(sharedAppInfo, depotFromApp.Value);

                foreach (var sharedAppInfoDepot in sharedAppInfoDepots.Children)
                {
                    if (uint.TryParse(sharedAppInfoDepot.Name, out var sharedAppInfoDepotId) &&
                        sharedAppInfoDepotId == depotId)
                    {
                        filteredDepotData.Add(sharedAppInfoDepot);
                    }
                }
            }
            else
            {
                filteredDepotData.Add(depotData);
            }
        }

        foreach (var depot in filteredDepotData)
        {
            var depotId = uint.Parse(depot.Name!);

            // Collect data
            // The name is only informational, and some depots in Steam's data have none
            var name = depot["name"].Value ?? $"Depot {depotId}";
            var maxSize = depot["maxsize"].AsUnsignedLong();
            var isSharedInstall = depot["sharedinstall"].AsBoolean();
            var depotFromApp = (AppId?) depot["depotfromapp"].AsUnsignedInteger();

            var operatingSystems = new List<SteamOs>();
            var processorArchitectures = new List<string>();
            var languages = new List<string>();
            var configEntries = new Dictionary<string, string>();

            foreach (var configEntry in depot["config"].Children)
            {
                var entryName = configEntry.Name;

                if (string.IsNullOrEmpty(entryName))
                {
                    continue;
                }

                if (entryName == "oslist")
                {
                    var value = configEntry.AsString();

                    if (!string.IsNullOrEmpty(value))
                    {
                        operatingSystems.AddRange(
                            value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(identifier => new SteamOs(identifier)));
                    }
                }
                else if (entryName == "osarch")
                {
                    var value = configEntry.AsString();

                    if (!string.IsNullOrEmpty(value))
                    {
                        processorArchitectures.AddRange(
                            value.Split(',', StringSplitOptions.RemoveEmptyEntries));
                    }
                }
                else if (entryName == "language")
                {
                    var value = configEntry.AsString();

                    if (!string.IsNullOrEmpty(value))
                    {
                        languages.AddRange(
                            value.Split(',', StringSplitOptions.RemoveEmptyEntries));
                    }
                }
                else
                {
                    var value = configEntry.Value;

                    if (value is not null)
                    {
                        configEntries[entryName] = value;
                    }
                }
            }

            var manifests = depot["manifests"]
                .Children
                .Select(x => new DepotManifest(
                    x.Name ?? throw new InvalidOperationException(
                        "A depot manifest entry is missing its branch name."),
                    x["gid"].AsUnsignedLong()))
                .ToList();

            var encryptedManifests = depot["encryptedmanifests"]
                .Children
                .Select(manifest =>
                    {
                        var branchName = manifest.Name
                            ?? throw new InvalidOperationException(
                                "An encrypted depot manifest is missing its branch name.");

                        if (manifest["encrypted_gid_2"] != SteamKit.KeyValue.Invalid)
                        {
                            var encryptedGid = manifest["encrypted_gid_2"].Value
                                ?? throw new InvalidOperationException(
                                    "An encrypted depot manifest is missing its V2 ID.");

                            return new DepotEncryptedManifest(
                                appId,
                                depotId,
                                branchName,
                                encryptedGid,
                                DepotEncryptedManifest.EncryptionVersion.V2);
                        }

                        if (manifest["encrypted_gid"] != SteamKit.KeyValue.Invalid)
                        {
                            var encryptedGid = manifest["encrypted_gid"].Value
                                ?? throw new InvalidOperationException(
                                    "An encrypted depot manifest is missing its V1 ID.");

                            return new DepotEncryptedManifest(
                                appId,
                                depotId,
                                branchName,
                                encryptedGid,
                                DepotEncryptedManifest.EncryptionVersion.V1);
                        }

                        var gid = manifest["gid"].Value
                            ?? throw new InvalidOperationException(
                                "An encrypted depot manifest is missing its fallback ID.");

                        return new DepotEncryptedManifest(
                            appId,
                            depotId,
                            branchName,
                            gid,
                            DepotEncryptedManifest.EncryptionVersion.V2);
                    })
                .ToList();


            // Optionally filter for a branch
            if (branch != default)
            {
                manifests = manifests
                    .Where(x => string.Equals(x.BranchName, branch, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                encryptedManifests = encryptedManifests
                    .Where(x => string.Equals(x.BranchName, branch, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            // If this depot has no manifests, skip it
            if (encryptedManifests.Count == 0 && manifests.Count == 0)
            {
                continue;
            }

            //// Filter out depots that do not match the given operating system
            //if (os != default && operatingSystems.All(x => x.Identifier != os.Identifier))
            //{
            //    continue;
            //}

            parsedDepots.Add(
                new Depot(
                    depotId,
                    name,
                    maxSize,
                    operatingSystems,
                    processorArchitectures,
                    languages,
                    manifests,
                    encryptedManifests,
                    configEntries,
                    isSharedInstall,
                    depotFromApp));
        }

        return parsedDepots;
    }

    public async Task<Depot> GetDepotAsync(
        AppId appId,
        DepotId depotId,
        CancellationToken cancellationToken = default)
    {
        var depot = (await GetDepotsAsync(appId, cancellationToken: cancellationToken))
            .FirstOrDefault(x => x.Id == depotId);

        if (depot == null)
        {
            throw new SteamDepotNotFoundException(depotId);
        }

        return depot;
    }

    public async Task ValidateBranchPasswordAsync(IEnumerable<Depot> depots, string branch, string branchPassword)
    {
        await ValidateBranchPasswordAsync(
            depots.SelectMany(
                x => x.EncryptedManifests.Where(
                    m => string.Equals(m.BranchName, branch, StringComparison.OrdinalIgnoreCase))),
            branchPassword);
    }

    public async Task ValidateBranchPasswordAsync(
        IEnumerable<DepotEncryptedManifest> manifests,
        string branchPassword)
    {
        foreach (var manifest in manifests)
        {
            if (branchPassword == null)
            {
                throw new ArgumentNullException(nameof(branchPassword));
            }

            await DecryptDepotManifestAsync(manifest, branchPassword);
        }
    }

    public async Task<IReadOnlyList<Branch>> GetBranchesAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        var appInfo = await GetAppInfoAsync(appId, cancellationToken);
        var depots = GetDepotsSection(appInfo, appId);
        var branches = depots["branches"];

        var parsedBranches = new List<Branch>();

        foreach (var branch in branches.Children)
        {
            var name = branch.Name
                ?? throw new InvalidOperationException(
                    "A branch is missing its name.");

            var buildid = branch["buildid"].AsUnsignedLong();

            var description = branch["description"].AsString()
                ?? string.Empty;

            var requiresPassword = branch["pwdrequired"].AsBoolean();
            var timeUpdated = branch["timeupdated"].AsLong();

            parsedBranches.Add(
                new Branch(
                    name,
                    buildid,
                    description,
                    requiresPassword,
                    DateTimeOffset.FromUnixTimeSeconds(timeUpdated)));
        }

        return parsedBranches;
    }

    public async Task<DepotManifest> DecryptDepotManifestAsync(
        DepotEncryptedManifest manifest,
        string branchPassword)
    {
        if (manifest.Version == DepotEncryptedManifest.EncryptionVersion.V1)
        {
            throw new NotSupportedException("Version 1 encrypted manifests are not supported.");
        }
        else
        {
            var result = await SteamApps.CheckAppBetaPassword(manifest.AppId, branchPassword);

            if (result.BetaPasswords.All(x => x.Key != manifest.BranchName))
            {
                throw new SteamInvalidBranchPasswordException(
                    manifest.AppId,
                    manifest.DepotId,
                    manifest.BranchName);
            }

            return DecryptManifestId(
                manifest,
                result.BetaPasswords.Single(x => x.Key == manifest.BranchName).Value);
        }
    }

    [SuppressMessage("Security", "S5542", Justification = "Steam encrypts branch manifest ids with AES-ECB. The format is fixed by Steam.")]
    [SuppressMessage("Security", "CA5358", Justification = "Same reason: AES-ECB is dictated by Steam.")]
    internal static DepotManifest DecryptManifestId(DepotEncryptedManifest manifest, byte[] key)
    {
        // A malformed id says nothing about the password, so it is reported separately from a
        // decryption failure. This has to sit outside the try below, which treats failures as a wrong password.
        byte[] encryptedManifestIdBytes;
        try
        {
            var hex = manifest.EncryptedManifestId;
            if (string.IsNullOrEmpty(hex) || hex.Length % 2 != 0)
            {
                throw new FormatException("it must be a non-empty hex string with an even number of characters.");
            }

            encryptedManifestIdBytes = DecodeHexString(hex);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            throw new SteamInvalidBranchPasswordException(
                manifest.AppId,
                manifest.DepotId,
                manifest.BranchName,
                ex.Message,
                ex);
        }

        try
        {
            using var aes = Aes.Create();
            aes.BlockSize = 128;
            aes.KeySize = 256;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.PKCS7;

            using var aesTransform = aes.CreateDecryptor(key, null);
            var manifestIdBytes = aesTransform.TransformFinalBlock(
                encryptedManifestIdBytes, 0, encryptedManifestIdBytes.Length);

            return new DepotManifest(manifest.BranchName, BitConverter.ToUInt64(manifestIdBytes));
        }
        catch (Exception ex)
        {
            throw new SteamInvalidBranchPasswordException(
                manifest.AppId,
                manifest.DepotId,
                manifest.BranchName,
                ex);
        }
    }

    public async Task<ManifestId> GetDepotManifestIdAsync(
        AppId appId,
        DepotId depotId,
        string branch = DefaultBranch,
        string? branchPassword = null,
        CancellationToken cancellationToken = default)
    {
        // Enforce a default branch.
        // We can only return a manifest id if we know what branch to return for.
        branch ??= DefaultBranch;

        var depots = await GetDepotsAsync(appId, branch, false, cancellationToken);
        var depot = depots.FirstOrDefault(x => x.Id == depotId);

        if (depot == null)
        {
            throw new SteamDownloadCriteriaHaveNoResultException(
                "No manifest could be found that matches all specified criteria.");
        }

        if (depot.IsSharedInstall)
        {
            // Rerun the method with the different app id
            return await GetDepotManifestIdAsync(
                depot.DepotOfAppId!.Value,
                depotId,
                branch,
                branchPassword,
                cancellationToken);
        }

        var manifest = depot.Manifests.FirstOrDefault();

        if (manifest != null)
        {
            return manifest.ManifestId;
        }

        // GetDepotsAsync drops depots that have no manifest at all for the requested branch,
        // so a depot without a plain manifest here always has an encrypted one.
        var encryptedManifest = depot.EncryptedManifests.First();

        if (branchPassword == null)
        {
            throw new SteamInvalidBranchPasswordException(appId, depotId, branch);
        }

        manifest = await DecryptDepotManifestAsync(encryptedManifest, branchPassword);

        return manifest.ManifestId;
    }

    internal async Task<IDownloadHandler> GetAppDataInternalAsync(
        AppId appId,
        DepotId depotId,
        ManifestId manifestId,
        bool isUserGeneratedContent = false,
        CancellationToken cancellationToken = default,
        Manifest? knownManifest = null)
    {
        if (!await GetHasAccessAsync(appId, cancellationToken))
        {
            var gotFreeLicense = await GetFreeLicenseAsync(appId, cancellationToken);

            if (!gotFreeLicense)
            {
                throw new SteamDepotAccessDeniedException(depotId);
            }
        }

        if (isUserGeneratedContent)
        {
            var appInfo = await GetAppInfoAsync(appId, cancellationToken);
            var depotsRaw = GetDepotsSection(appInfo, appId);

            depotId = depotsRaw["workshopdepot"].AsUnsignedInteger();

            // Reuse the caller's manifest only when it is the exact one this download needs
            var manifest = IsManifestFor(knownManifest, depotId, manifestId)
                ? knownManifest
                : await GetManifestAsync(appId, depotId, manifestId, cancellationToken);

            return new DefaultDownloadHandler(this, manifest, appId, depotId);
        }

        var depots = await GetDepotsAsync(appId, cancellationToken: cancellationToken);
        var depot = depots.FirstOrDefault(x => x.Id == depotId);

        if (depot == null)
        {
            throw new SteamDepotNotFoundException(depotId);
        }

        return new DefaultDownloadHandler(
            this,
            await GetManifestAsync(
                appId,
                depotId,
                manifestId,
                cancellationToken),
            appId,
            depotId);
    }

    internal async Task RequestAppAccessTokenIfNecessaryAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        if (_appAccessTokens.ContainsKey(appId))
        {
            return;
        }

        var accessTokenRequestResult =
            await SteamApps.PICSGetAccessTokens(new List<uint> { appId }, new List<uint>())
                .ToTask()
                .WaitAsync(cancellationToken);

        if (accessTokenRequestResult.AppTokensDenied.Contains(appId))
        {
            throw new SteamAppAccessTokenDeniedException(appId);
        }

        _appAccessTokens.AddOrUpdate(
            appId,
            accessTokenRequestResult.AppTokens[appId],
            (appId, val) => accessTokenRequestResult.AppTokens[appId]);
    }

    internal async Task<IReadOnlyList<uint>> RequestPackageAccessTokenIfNecessaryAsync(
        IEnumerable<uint> packageIds,
        CancellationToken cancellationToken = default)
    {
        packageIds = packageIds.ToList();
        var grantedPackageIds = new List<uint>();

        if (packageIds.All(id => _packageAccessTokens.ContainsKey(id)))
        {
            return packageIds.ToList();
        }

        var accessTokenRequestResult =
            await SteamApps.PICSGetAccessTokens(new List<uint>(), packageIds)
                .ToTask()
                .WaitAsync(cancellationToken);

        foreach (var packageId in packageIds)
        {
            if (accessTokenRequestResult.PackageTokensDenied.Contains(packageId))
            {
                //throw new SteamAccessDeniedException($"Access denied to package id = {packageId}.");
                continue;
            }

            _packageAccessTokens.AddOrUpdate(
                packageId,
                accessTokenRequestResult.PackageTokens[packageId],
                (packageId, val) => accessTokenRequestResult.PackageTokens[packageId]);

            grantedPackageIds.Add(packageId);
        }

        return grantedPackageIds;
    }

    internal async Task<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo> GetAppInfoAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        var result = await GetAppProductInfoAsync(new List<AppId> { appId }, false, cancellationToken);

        return result.First(x => x.ID == appId.Id);
    }

    internal async Task<List<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>> GetAppProductInfoAsync(
        List<AppId> appIds,
        bool forceUpdate = true,
        CancellationToken cancellationToken = default)
    {
        var productInfos = new List<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>();
        var appRequests = new List<SteamKit.SteamApps.PICSRequest>();

        foreach (var appId in appIds)
        {
            // Retrieve from cache if possible
            if (!forceUpdate && _appProductInfos.TryGetValue(appId, out var info))
            {
                productInfos.Add(info);
                continue;
            }

            // Fetch live

            await RequestAppAccessTokenIfNecessaryAsync(appId, cancellationToken);

            appRequests.Add(
                new SteamKit.SteamApps.PICSRequest
                {
                    ID = appId,
                    AccessToken = _appAccessTokens[appId]
                });
        }

        // Everything was in the cache, so there is nothing to ask Steam
        if (appRequests.Count == 0)
        {
            return productInfos;
        }

        var result = await SteamApps.PICSGetProductInfo(appRequests, new List<SteamKit.SteamApps.PICSRequest>())
            .ToTask()
            .WaitAsync(cancellationToken);

        // Steam can split a big answer into several parts, so read all of them
        foreach (var (key, value) in RequireResults(result.Results, "app").SelectMany(r => r.Apps))
        {
            _appProductInfos.AddOrUpdate(key, value, (ek, ev) => value);
            productInfos.Add(value);
        }

        return productInfos;
    }

    internal async Task<List<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>>
        GetPackageProductInfoAsync(
            List<uint> packageIds,
            bool forceUpdate = false,
            CancellationToken cancellationToken = default)
    {
        var productInfos = new List<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>();
        var missing = new List<uint>();

        foreach (var packageId in packageIds)
        {
            // Retrieve from cache if possible, only ask Steam about the rest
            if (!forceUpdate && _packageProductInfos.TryGetValue(packageId, out var info))
            {
                productInfos.Add(info);
            }
            else
            {
                missing.Add(packageId);
            }
        }

        if (missing.Count == 0)
        {
            return productInfos;
        }

        var grantedIds = await RequestPackageAccessTokenIfNecessaryAsync(missing, cancellationToken);

        var packageRequests = grantedIds
            .Select(id => new SteamKit.SteamApps.PICSRequest { ID = id, AccessToken = _packageAccessTokens[id] })
            .ToList();

        if (packageRequests.Count == 0)
        {
            return productInfos;
        }

        var result = await SteamApps.PICSGetProductInfo(new List<SteamKit.SteamApps.PICSRequest>(), packageRequests)
            .ToTask()
            .WaitAsync(cancellationToken);

        foreach (var (key, value) in RequireResults(result.Results, "package").SelectMany(r => r.Packages))
        {
            _packageProductInfos.AddOrUpdate(key, value, (ek, ev) => value);
            productInfos.Add(value);
        }

        return productInfos;
    }

    /// <summary>
    ///     Checks whether the signed in user has access to the given ID. Can be either an app ID or a depot ID.
    /// </summary>
    /// <param name="id">App ID or depot ID.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<bool> GetHasAccessAsync(
        uint id,
        CancellationToken cancellationToken = default)
    {
        // 17906 is the package id for downloading anonymous dedicated servers.
        // One package id grants access to many app ids.
        const uint dedicatedServerPackageId = 17906;

        var packageIds = SteamUser.SteamID!.AccountType == SteamKit.EAccountType.AnonUser
            ? new List<uint>()
            : SteamClient.Licenses.Select(x => x.PackageID).ToList();

        if (!packageIds.Contains(dedicatedServerPackageId))
        {
            packageIds.Add(dedicatedServerPackageId);
        }

        var packageInfos = await GetPackageProductInfoAsync(packageIds, false, cancellationToken);

        foreach (var packageId in packageIds)
        {
            var query = packageInfos.Where(x => x.ID == packageId).ToList();

            if (!query.Any())
            {
                continue;
            }

            var packageInfo = query.First();

            if (packageInfo.KeyValues["appids"].Children.Any(x => x.AsUnsignedInteger() == id))
            {
                return true;
            }

            if (packageInfo.KeyValues["depotids"].Children.Any(x => x.AsUnsignedInteger() == id))
            {
                return true;
            }
        }

        return false;
    }

    internal async Task<bool> GetFreeLicenseAsync(AppId appId, CancellationToken cancellationToken = default)
    {
        var result = await SteamApps.RequestFreeLicense(appId).ToTask().WaitAsync(cancellationToken);

        return result.GrantedApps.Contains(appId);
    }

    // True when a manifest the caller already holds is the one this download needs
    internal static bool IsManifestFor(
        [NotNullWhen(true)] Manifest? manifest,
        DepotId depotId,
        ManifestId manifestId)
    {
        return manifest != null
               && manifest.DepotId == depotId
               && manifest.ManifestId == manifestId;
    }

    // Steam hands back null results when the request fails or times out
    internal static IEnumerable<T> RequireResults<T>(IEnumerable<T>? results, string description)
    {
        return results
               ?? throw new InvalidOperationException(
                   $"Steam returned no {description} product information. The request may have failed or timed out.");
    }

    private static byte[] DecodeHexString(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);

        var chars = hex.Length;
        var bytes = new byte[chars / 2];

        for (var i = 0; i < chars; i += 2)
        {
            bytes[i / 2] = Convert.ToByte(hex.Substring(i, 2), 16);
        }

        return bytes;
    }
}
