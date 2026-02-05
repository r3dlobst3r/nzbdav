using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Queue;

namespace NzbWebDAV.Api.SabControllers.GetQueue;

public class GetQueueController(
    HttpContext httpContext,
    DavDatabaseClient dbClient,
    QueueManager queueManager,
    ConfigManager configManager
) : SabApiController.BaseController(httpContext, configManager)
{
    private async Task<GetQueueResponse> GetQueueAsync(GetQueueRequest request)
    {
        // get all in-progress items
        var inProgressItems = queueManager.GetInProgressQueueItems();
        var inProgressIds = inProgressItems.Select(x => x.queueItem.Id).ToHashSet();

        // get total count
        var ct = request.CancellationToken;
        var totalCount = await dbClient.GetQueueItemsCount(request.Category, ct).ConfigureAwait(false);

        // get queued items, excluding in-progress items
        var getQueueItemsTask = dbClient.GetQueueItems(request.Category, request.Start, request.Limit, ct);
        var queueItems = (await getQueueItemsTask.ConfigureAwait(false))
            .Where(x => !inProgressIds.Contains(x.Id))
            .ToArray();

        // get slots
        var downloadingSlots = request is { Start: 0, Limit: > 0 }
            ? inProgressItems.Select(item => (queueItem: item.queueItem, percentage: item.progress, status: "Downloading"))
            : [];

        var queuedSlots = queueItems.Select(queueItem => (queueItem, percentage: 0, status: "Queued"));

        var slots = downloadingSlots
            .Concat(queuedSlots)
            .Select((item, index) => GetQueueResponse.QueueSlot.FromQueueItem(item.queueItem, index, item.percentage, item.status))
            .ToList();

        // return response
        return new GetQueueResponse()
        {
            Queue = new GetQueueResponse.QueueObject()
            {
                Paused = false,
                Slots = slots,
                TotalCount = totalCount,
            }
        };
    }

    protected override async Task<IActionResult> Handle()
    {
        var request = new GetQueueRequest(httpContext);
        return Ok(await GetQueueAsync(request).ConfigureAwait(false));
    }
}