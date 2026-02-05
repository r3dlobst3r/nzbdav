using System.Collections.Concurrent;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
using NzbWebDAV.Websocket;
using Serilog;

namespace NzbWebDAV.Queue;

public class QueueManager : IDisposable
{
    private readonly ConcurrentDictionary<Guid, InProgressQueueItem> _inProgressQueueItems = new();

    private readonly UsenetStreamingClient _usenetClient;
    private readonly CancellationTokenSource? _cancellationTokenSource;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly ConfigManager _configManager;
    private readonly WebsocketManager _websocketManager;

    private CancellationTokenSource _sleepingQueueToken = new();
    private readonly Lock _sleepingQueueLock = new();
    private readonly SemaphoreSlim _queueSignal = new(0);

    public QueueManager(
        UsenetStreamingClient usenetClient,
        ConfigManager configManager,
        WebsocketManager websocketManager
    )
    {
        _usenetClient = usenetClient;
        _configManager = configManager;
        _websocketManager = websocketManager;
        _cancellationTokenSource = CancellationTokenSource
            .CreateLinkedTokenSource(SigtermUtil.GetCancellationToken());
        _ = ProcessQueueAsync(_cancellationTokenSource.Token);
    }

    public (QueueItem? queueItem, int? progress) GetInProgressQueueItem()
    {
        var firstItem = _inProgressQueueItems.Values.FirstOrDefault();
        return (firstItem?.QueueItem, firstItem?.ProgressPercentage);
    }

    public List<(QueueItem queueItem, int progress)> GetInProgressQueueItems()
    {
        return _inProgressQueueItems.Values
            .Select(x => (x.QueueItem, x.ProgressPercentage))
            .ToList();
    }

    public void AwakenQueue(DateTime? dateTime = null)
    {
        TimeSpan? cancelAfter = dateTime.HasValue ? (dateTime.Value - DateTime.Now) : null;
        lock (_sleepingQueueLock)
        {
            if (cancelAfter.HasValue && cancelAfter.Value > TimeSpan.Zero)
                _sleepingQueueToken.CancelAfter(cancelAfter.Value);
            else
                _sleepingQueueToken.Cancel();
        }
    }

    public async Task RemoveQueueItemsAsync
    (
        List<Guid> queueItemIds,
        DavDatabaseClient dbClient,
        CancellationToken ct = default
    )
    {
        await LockAsync(async () =>
        {
            // Cancel and wait for all in-progress items that are being removed
            var tasksToWait = new List<Task>();
            foreach (var queueItemId in queueItemIds)
            {
                if (_inProgressQueueItems.TryGetValue(queueItemId, out var inProgressItem))
                {
                    await inProgressItem.CancellationTokenSource.CancelAsync().ConfigureAwait(false);
                    tasksToWait.Add(inProgressItem.ProcessingTask);
                }
            }

            await Task.WhenAll(tasksToWait).ConfigureAwait(false);

            // Remove from tracking dictionary
            foreach (var queueItemId in queueItemIds)
            {
                _inProgressQueueItems.TryRemove(queueItemId, out _);
            }

            await dbClient.RemoveQueueItemsAsync(queueItemIds, ct).ConfigureAwait(false);
            await dbClient.Ctx.SaveChangesAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Clean up completed downloads
                var completedIds = _inProgressQueueItems
                    .Where(kvp => kvp.Value.ProcessingTask.IsCompleted)
                    .Select(kvp => kvp.Key)
                    .ToList();

                foreach (var completedId in completedIds)
                {
                    _inProgressQueueItems.TryRemove(completedId, out _);
                }

                // Calculate available capacity
                var providerConfig = _configManager.GetUsenetProviderConfig();
                var maxParallelDownloads = providerConfig.TotalParallelConnections;
                var currentDownloads = _inProgressQueueItems.Count;
                var availableCapacity = maxParallelDownloads - currentDownloads;

                // Start new downloads while capacity allows
                while (availableCapacity > 0 && !ct.IsCancellationRequested)
                {
                    // Get next queue item, excluding items already in progress
                    await using var dbContext = new DavDatabaseContext();
                    var dbClient = new DavDatabaseClient(dbContext);
                    var excludeIds = _inProgressQueueItems.Keys.ToList();
                    var nextItem = await dbClient.GetNextQueueItem(excludeIds, ct).ConfigureAwait(false);

                    if (nextItem.queueItem is null || nextItem.queueNzbStream is null)
                    {
                        // No more items in queue
                        break;
                    }

                    // Start processing this item
                    var queueItem = nextItem.queueItem;
                    var queueNzbStream = nextItem.queueNzbStream;

                    // Create dedicated db context for this download
                    var itemDbContext = new DavDatabaseContext();
                    var itemDbClient = new DavDatabaseClient(itemDbContext);

                    // Create article-caching client scoped to this download
                    var cachingUsenetClient = new ArticleCachingNntpClient(_usenetClient);

                    // Create cancellation token source for this download
                    var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

                    // Begin processing
                    var inProgressItem = BeginProcessingQueueItem(
                        itemDbClient,
                        cachingUsenetClient,
                        queueItem,
                        queueNzbStream,
                        itemCts
                    );

                    // Track this download
                    _inProgressQueueItems.TryAdd(queueItem.Id, inProgressItem);

                    // Set up cleanup when task completes
                    _ = inProgressItem.ProcessingTask.ContinueWith(async _ =>
                    {
                        try
                        {
                            await itemDbContext.DisposeAsync().ConfigureAwait(false);
                            cachingUsenetClient.Dispose();
                            itemCts.Dispose();
                            await queueNzbStream.DisposeAsync().ConfigureAwait(false);

                            // Signal that capacity is available
                            _queueSignal.Release();
                        }
                        catch (Exception e)
                        {
                            Log.Error($"Error during download cleanup: {e.Message}");
                        }
                    }, ct);

                    availableCapacity--;
                }

                // If no downloads are running and queue is empty, wait
                if (_inProgressQueueItems.IsEmpty)
                {
                    try
                    {
                        // Wait a minute or until awoken
                        await Task.Delay(TimeSpan.FromMinutes(1), _sleepingQueueToken.Token).ConfigureAwait(false);
                    }
                    catch when (_sleepingQueueToken.IsCancellationRequested)
                    {
                        lock (_sleepingQueueLock)
                        {
                            if (!_sleepingQueueToken.TryReset())
                            {
                                _sleepingQueueToken.Dispose();
                                _sleepingQueueToken = new CancellationTokenSource();
                            }
                        }
                    }
                }
                else
                {
                    // Wait for a download to complete or queue awakening
                    using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _sleepingQueueToken.Token);
                    try
                    {
                        await _queueSignal.WaitAsync(combinedCts.Token).ConfigureAwait(false);
                    }
                    catch when (combinedCts.IsCancellationRequested)
                    {
                        if (_sleepingQueueToken.IsCancellationRequested)
                        {
                            lock (_sleepingQueueLock)
                            {
                                if (!_sleepingQueueToken.TryReset())
                                {
                                    _sleepingQueueToken.Dispose();
                                    _sleepingQueueToken = new CancellationTokenSource();
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error($"An unexpected error occurred while processing the queue: {e.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
        }
    }

    private InProgressQueueItem BeginProcessingQueueItem
    (
        DavDatabaseClient dbClient,
        INntpClient usenetClient,
        QueueItem queueItem,
        Stream queueNzbStream,
        CancellationTokenSource cts
    )
    {
        var progressHook = new Progress<int>();
        var task = new QueueItemProcessor(
            queueItem, queueNzbStream, dbClient, usenetClient,
            _configManager, _websocketManager, progressHook, cts.Token
        ).ProcessAsync();
        var inProgressQueueItem = new InProgressQueueItem()
        {
            QueueItem = queueItem,
            ProcessingTask = task,
            ProgressPercentage = 0,
            CancellationTokenSource = cts
        };
        var debounce = DebounceUtil.CreateDebounce(TimeSpan.FromMilliseconds(200));
        progressHook.ProgressChanged += (_, progress) =>
        {
            inProgressQueueItem.ProgressPercentage = progress;
            var message = $"{queueItem.Id}|{progress}";
            if (progress is 100 or 200) _websocketManager.SendMessage(WebsocketTopic.QueueItemProgress, message);
            else debounce(() => _websocketManager.SendMessage(WebsocketTopic.QueueItemProgress, message));
        };
        return inProgressQueueItem;
    }

    private async Task LockAsync(Func<Task> actionAsync)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            await actionAsync().ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<T> LockAsync<T>(Func<Task<T>> actionAsync)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            return await actionAsync().ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task LockAsync(Action action)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            action();
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public void Dispose()
    {
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource?.Dispose();
    }

    private class InProgressQueueItem
    {
        public QueueItem QueueItem { get; init; }
        public int ProgressPercentage { get; set; }
        public Task ProcessingTask { get; init; }
        public CancellationTokenSource CancellationTokenSource { get; init; }
    }
}