# Technical Design: Parallel Downloading & Queue Pagination

## Document Info
| Field | Value |
|-------|-------|
| **Project** | NZBDav |
| **Version** | 1.0 |
| **Date** | 2026-02-05 |
| **Status** | Ready for Implementation |

---

## Table of Contents
1. [Executive Summary](#1-executive-summary)
2. [Feature 1: Parallel Downloading](#2-feature-1-parallel-downloading)
3. [Feature 2: Queue & History Pagination](#3-feature-2-queue--history-pagination)
4. [API Changes](#4-api-changes)
5. [Database Changes](#5-database-changes)
6. [WebSocket Protocol Changes](#6-websocket-protocol-changes)
7. [Implementation Order](#7-implementation-order)

---

## 1. Executive Summary

### Current Architecture
```
┌─────────────────────────────────────────────────────────────────┐
│                        QueueManager                              │
│  ┌──────────────────────────────────────────────────────────┐   │
│  │              ProcessQueueAsync (single loop)              │   │
│  │                         │                                 │   │
│  │                         ▼                                 │   │
│  │            ┌─────────────────────────┐                    │   │
│  │            │   GetTopQueueItem()     │                    │   │
│  │            └────────────┬────────────┘                    │   │
│  │                         │                                 │   │
│  │                         ▼                                 │   │
│  │            ┌─────────────────────────┐                    │   │
│  │            │  QueueItemProcessor     │◄── One at a time   │   │
│  │            │  (sequential items)     │                    │   │
│  │            └────────────┬────────────┘                    │   │
│  │                         │                                 │   │
│  │                         ▼                                 │   │
│  │            ┌─────────────────────────┐                    │   │
│  │            │ MultiProviderNntpClient │◄── Failover mode   │   │
│  │            │ (try primary, backup)   │                    │   │
│  │            └─────────────────────────┘                    │   │
│  └──────────────────────────────────────────────────────────┘   │
└─────────────────────────────────────────────────────────────────┘
```

### Proposed Architecture
```
┌─────────────────────────────────────────────────────────────────┐
│                     ParallelQueueManager                         │
│  ┌──────────────────────────────────────────────────────────┐   │
│  │            ProcessQueueAsync (coordinator loop)           │   │
│  │                         │                                 │   │
│  │           ┌─────────────┼─────────────┐                   │   │
│  │           ▼             ▼             ▼                   │   │
│  │    ┌───────────┐ ┌───────────┐ ┌───────────┐              │   │
│  │    │ Processor │ │ Processor │ │ Processor │◄─ Parallel   │   │
│  │    │  Item 1   │ │  Item 2   │ │  Item N   │   items      │   │
│  │    └─────┬─────┘ └─────┬─────┘ └─────┬─────┘              │   │
│  │          │             │             │                    │   │
│  │          └─────────────┼─────────────┘                    │   │
│  │                        ▼                                  │   │
│  │          ┌─────────────────────────────┐                  │   │
│  │          │ SharedConnectionPool        │◄─ All providers  │   │
│  │          │ (parallel article dispatch) │   in parallel    │   │
│  │          └─────────────────────────────┘                  │   │
│  └──────────────────────────────────────────────────────────┘   │
└─────────────────────────────────────────────────────────────────┘
```

---

## 2. Feature 1: Parallel Downloading

### 2.1 Component Diagram

```
┌──────────────────────────────────────────────────────────────────────────┐
│                              Backend                                      │
│                                                                          │
│  ┌────────────────────────────────────────────────────────────────────┐  │
│  │                      ParallelQueueManager                          │  │
│  │                                                                    │  │
│  │  ┌──────────────────┐    ┌──────────────────────────────────────┐  │  │
│  │  │ ConnectionBudget │    │     InProgressItems Dictionary       │  │  │
│  │  │                  │    │                                      │  │  │
│  │  │ TotalConnections │    │  Key: QueueItemId                    │  │  │
│  │  │ UsedConnections  │    │  Value: InProgressQueueItem          │  │  │
│  │  │ AvailableConns   │    │    - QueueItem                       │  │  │
│  │  └──────────────────┘    │    - ProgressPercentage              │  │  │
│  │           │              │    - ProcessingTask                  │  │  │
│  │           │              │    - CancellationTokenSource         │  │  │
│  │           ▼              └──────────────────────────────────────┘  │  │
│  │  ┌──────────────────┐                     │                        │  │
│  │  │ CanStartNewItem()│◄────────────────────┘                        │  │
│  │  └──────────────────┘                                              │  │
│  │           │                                                        │  │
│  │           ▼                                                        │  │
│  │  ┌────────────────────────────────────────────────────────────┐    │  │
│  │  │                   ProcessQueueAsync()                      │    │  │
│  │  │                                                            │    │  │
│  │  │   while (!ct.IsCancellationRequested)                      │    │  │
│  │  │   {                                                        │    │  │
│  │  │       // Clean up completed items                          │    │  │
│  │  │       RemoveCompletedItems();                              │    │  │
│  │  │                                                            │    │  │
│  │  │       // Start new items if connections available          │    │  │
│  │  │       while (CanStartNewItem())                            │    │  │
│  │  │       {                                                    │    │  │
│  │  │           var item = GetNextQueueItem();                   │    │  │
│  │  │           if (item == null) break;                         │    │  │
│  │  │           StartProcessingItem(item); // fire-and-forget    │    │  │
│  │  │       }                                                    │    │  │
│  │  │                                                            │    │  │
│  │  │       // Wait for: item completion, new item, or timeout   │    │  │
│  │  │       await WaitForNextEvent();                            │    │  │
│  │  │   }                                                        │    │  │
│  │  └────────────────────────────────────────────────────────────┘    │  │
│  └────────────────────────────────────────────────────────────────────┘  │
│                                                                          │
│  ┌────────────────────────────────────────────────────────────────────┐  │
│  │                    SharedConnectionPool                            │  │
│  │                                                                    │  │
│  │  ┌─────────────────┐  ┌─────────────────┐  ┌─────────────────┐     │  │
│  │  │   Provider 1    │  │   Provider 2    │  │   Provider N    │     │  │
│  │  │   (Pooled)      │  │ (BackupAndStats)│  │  (BackupOnly)   │     │  │
│  │  │                 │  │                 │  │                 │     │  │
│  │  │ MaxConns: 10    │  │ MaxConns: 5     │  │ MaxConns: 3     │     │  │
│  │  │ Weight: 66%     │  │ Weight: 34%     │  │ (failover only) │     │  │
│  │  └────────┬────────┘  └────────┬────────┘  └─────────────────┘     │  │
│  │           │                    │                                   │  │
│  │           └──────────┬─────────┘                                   │  │
│  │                      ▼                                             │  │
│  │  ┌───────────────────────────────────────────────────────────┐     │  │
│  │  │              ParallelArticleDispatcher                    │     │  │
│  │  │                                                           │     │  │
│  │  │  GetArticle(segmentId):                                   │     │  │
│  │  │    1. Select provider by weighted round-robin             │     │  │
│  │  │    2. Request article from selected provider              │     │  │
│  │  │    3. On failure: retry same provider once                │     │  │
│  │  │    4. On retry failure: try other parallel providers      │     │  │
│  │  │    5. On all fail: try backup-only providers              │     │  │
│  │  └───────────────────────────────────────────────────────────┘     │  │
│  └────────────────────────────────────────────────────────────────────┘  │
└──────────────────────────────────────────────────────────────────────────┘
```

### 2.2 Data Flow: Parallel Article Distribution

```
                        Article Request Queue
                    ┌─────────────────────────────┐
                    │ Article 1 │ Article 2 │ ... │
                    └─────────────────────────────┘
                                 │
                                 ▼
                    ┌─────────────────────────────┐
                    │   WeightedProviderSelector  │
                    │                             │
                    │   Provider 1: 10 conns (66%)│
                    │   Provider 2: 5 conns (34%) │
                    └─────────────────────────────┘
                                 │
              ┌──────────────────┼──────────────────┐
              ▼                  ▼                  ▼
    ┌─────────────────┐ ┌─────────────────┐ ┌─────────────────┐
    │   Provider 1    │ │   Provider 1    │ │   Provider 2    │
    │   Connection 1  │ │   Connection 2  │ │   Connection 1  │
    │   Article 1     │ │   Article 2     │ │   Article 3     │
    └─────────────────┘ └─────────────────┘ └─────────────────┘
```

### 2.3 Class Design

#### 2.3.1 ParallelQueueManager (replaces QueueManager)

```csharp
// File: backend/Queue/ParallelQueueManager.cs

public class ParallelQueueManager : IDisposable
{
    // Track all in-progress items (replaces single _inProgressQueueItem)
    private readonly ConcurrentDictionary<Guid, InProgressQueueItem> _inProgressItems = new();

    // Coordination
    private readonly SemaphoreSlim _coordinatorLock = new(1, 1);
    private readonly AsyncAutoResetEvent _itemCompletedEvent = new();
    private readonly AsyncAutoResetEvent _newItemAddedEvent = new();

    // Dependencies
    private readonly UsenetStreamingClient _usenetClient;
    private readonly ConfigManager _configManager;
    private readonly WebsocketManager _websocketManager;

    // Public API
    public IReadOnlyDictionary<Guid, (QueueItem Item, int Progress)> GetInProgressItems();
    public int GetTotalAvailableConnections();
    public int GetUsedConnections();
    public void NotifyNewItemAdded();
    public Task RemoveQueueItemsAsync(List<Guid> ids, DavDatabaseClient db, CancellationToken ct);
}
```

#### 2.3.2 ParallelArticleDispatcher (new)

```csharp
// File: backend/Clients/Usenet/ParallelArticleDispatcher.cs

public class ParallelArticleDispatcher : INntpClient
{
    private readonly List<(MultiConnectionNntpClient Client, int Weight)> _parallelProviders;
    private readonly List<MultiConnectionNntpClient> _backupProviders;
    private int _roundRobinCounter = 0;

    // Weighted selection for parallel providers
    private MultiConnectionNntpClient SelectProvider();

    // Article fetch with retry-then-failover logic
    public override async Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId,
        CancellationToken ct)
    {
        var primaryProvider = SelectProvider();

        // Step 1: Try primary provider
        var result = await TryProvider(primaryProvider, segmentId, ct);
        if (result.Success) return result;

        // Step 2: Retry on same provider
        result = await TryProvider(primaryProvider, segmentId, ct);
        if (result.Success) return result;

        // Step 3: Try other parallel providers
        foreach (var provider in _parallelProviders.Where(p => p.Client != primaryProvider))
        {
            result = await TryProvider(provider.Client, segmentId, ct);
            if (result.Success) return result;
        }

        // Step 4: Try backup providers
        foreach (var provider in _backupProviders)
        {
            result = await TryProvider(provider, segmentId, ct);
            if (result.Success) return result;
        }

        throw new ArticleNotFoundException(segmentId);
    }
}
```

#### 2.3.3 InProgressQueueItem (enhanced)

```csharp
// File: backend/Queue/Models/InProgressQueueItem.cs

public class InProgressQueueItem
{
    public required QueueItem QueueItem { get; init; }
    public required Task ProcessingTask { get; init; }
    public required CancellationTokenSource CancellationTokenSource { get; init; }

    public int ProgressPercentage { get; set; }
    public long BytesDownloaded { get; set; }
    public DateTime StartTime { get; init; }

    // For speed calculation
    public double CurrentSpeedBytesPerSec =>
        BytesDownloaded / (DateTime.Now - StartTime).TotalSeconds;
}
```

### 2.4 Sequence Diagram: Parallel Download Flow

```
┌─────────┐     ┌─────────────────┐     ┌──────────────┐     ┌────────────────────┐
│ Trigger │     │ParallelQueueMgr │     │QueueItemProc │     │ParallelArticleDisp │
└────┬────┘     └────────┬────────┘     └──────┬───────┘     └──────────┬─────────┘
     │                   │                     │                        │
     │   NewItemAdded    │                     │                        │
     │──────────────────>│                     │                        │
     │                   │                     │                        │
     │                   │ CanStartNewItem()?  │                        │
     │                   │────────┐            │                        │
     │                   │        │ Yes (connections available)         │
     │                   │<───────┘            │                        │
     │                   │                     │                        │
     │                   │ StartProcessing(item1)                       │
     │                   │────────────────────>│                        │
     │                   │                     │                        │
     │                   │ CanStartNewItem()?  │                        │
     │                   │────────┐            │                        │
     │                   │        │ Yes        │                        │
     │                   │<───────┘            │                        │
     │                   │                     │                        │
     │                   │ StartProcessing(item2)                       │
     │                   │────────────────────>│                        │
     │                   │                     │                        │
     │                   │                     │ GetArticle(seg1)       │
     │                   │                     │───────────────────────>│
     │                   │                     │                        │
     │                   │                     │     SelectProvider()   │
     │                   │                     │           ┌────────────│
     │                   │                     │           │ Weighted   │
     │                   │                     │           │ Selection  │
     │                   │                     │<──────────┘            │
     │                   │                     │                        │
     │                   │                     │     Article Data       │
     │                   │                     │<───────────────────────│
     │                   │                     │                        │
     │                   │ ItemCompleted(item1)│                        │
     │                   │<────────────────────│                        │
     │                   │                     │                        │
     │                   │ TryStartNextItem()  │                        │
     │                   │────────┐            │                        │
     │                   │        │            │                        │
     │                   │<───────┘            │                        │
```

### 2.5 Connection Budget Algorithm

```
TotalConnections = Sum(Provider.MaxConnections) for all Pooled/BackupAndStats providers

MaxParallelItems = min(
    TotalConnections / MinConnectionsPerItem,  // e.g., 20 / 5 = 4 items
    ConfiguredMaxParallelItems                  // optional hard cap, default unlimited
)

CanStartNewItem() =
    InProgressItems.Count < MaxParallelItems AND
    GetAvailableConnections() >= MinConnectionsPerItem

MinConnectionsPerItem = 5  // configurable, ensures each item gets meaningful parallelism
```

---

## 3. Feature 2: Queue & History Pagination

### 3.1 Component Diagram

```
┌──────────────────────────────────────────────────────────────────────────┐
│                              Frontend                                     │
│                                                                          │
│  ┌────────────────────────────────────────────────────────────────────┐  │
│  │                         QueuePage                                  │  │
│  │                                                                    │  │
│  │  ┌──────────────────┐    ┌──────────────────────────────────────┐  │  │
│  │  │ PaginationState  │    │          QueueTable                  │  │  │
│  │  │                  │    │                                      │  │  │
│  │  │ currentPage: 1   │    │  ┌────────────────────────────────┐  │  │  │
│  │  │ pageSize: 50     │───>│  │      PaginationControls        │  │  │  │
│  │  │ totalItems: 500  │    │  │                                │  │  │  │
│  │  │ totalPages: 10   │    │  │  [<<] [<] [1] [2] [3] [>] [>>] │  │  │  │
│  │  └──────────────────┘    │  │                                │  │  │  │
│  │           │              │  │  Showing 1-50 of 500 items     │  │  │  │
│  │           │              │  │                                │  │  │  │
│  │           │              │  │  Page size: [25|50|100]        │  │  │  │
│  │           ▼              │  └────────────────────────────────┘  │  │  │
│  │  ┌──────────────────┐    │                                      │  │  │
│  │  │  localStorage    │    │  ┌────────────────────────────────┐  │  │  │
│  │  │                  │    │  │      NewItemsBadge             │  │  │  │
│  │  │ nzbdav.pageSize  │    │  │                                │  │  │  │
│  │  │ = 50             │    │  │  "3 new items" [View]          │  │  │  │
│  │  └──────────────────┘    │  └────────────────────────────────┘  │  │  │
│  │                          └──────────────────────────────────────┘  │  │
│  └────────────────────────────────────────────────────────────────────┘  │
│                                                                          │
│  ┌────────────────────────────────────────────────────────────────────┐  │
│  │                    WebSocket Handler                               │  │
│  │                                                                    │  │
│  │  onQueueItemProgress(id, progress):                                │  │
│  │    if (isItemOnCurrentPage(id))                                    │  │
│  │      updateItemProgress(id, progress)                              │  │
│  │                                                                    │  │
│  │  onQueueItemAdded(item):                                           │  │
│  │    incrementTotalCount()                                           │  │
│  │    if (currentPage == 1)                                           │  │
│  │      prependItem(item)                                             │  │
│  │    else                                                            │  │
│  │      showNewItemsBadge()                                           │  │
│  │                                                                    │  │
│  │  onQueueItemRemoved(id):                                           │  │
│  │    decrementTotalCount()                                           │  │
│  │    removeItemFromDisplay(id)                                       │  │
│  │    // Note: don't auto-fetch next item to avoid shifting           │  │
│  └────────────────────────────────────────────────────────────────────┘  │
└──────────────────────────────────────────────────────────────────────────┘
```

### 3.2 Backend API Design

#### 3.2.1 GetQueueRequest Enhancement

```csharp
// File: backend/Api/SabControllers/GetQueue/GetQueueRequest.cs

public class GetQueueRequest
{
    public int Start { get; }      // Offset (default: 0)
    public int Limit { get; }      // Page size (default: 50, max: 500)
    public string? Category { get; }
    public CancellationToken CancellationToken { get; }

    public GetQueueRequest(HttpContext httpContext)
    {
        Start = GetIntParam("start", 0);
        Limit = Math.Min(GetIntParam("limit", 50), 500);
        Category = GetStringParam("category");
        CancellationToken = httpContext.RequestAborted;
    }
}
```

#### 3.2.2 GetQueueResponse Enhancement

```csharp
// File: backend/Api/SabControllers/GetQueue/GetQueueResponse.cs

public class GetQueueResponse
{
    public QueueObject Queue { get; set; }

    public class QueueObject
    {
        public bool Paused { get; set; }
        public List<QueueSlot> Slots { get; set; }

        // Pagination fields
        [JsonPropertyName("noofslots")]
        public int SlotCount => Slots.Count;

        [JsonPropertyName("noofslots_total")]
        public int TotalCount { get; set; }          // NEW: Total items in queue

        [JsonPropertyName("start")]
        public int Start { get; set; }               // NEW: Current offset

        [JsonPropertyName("limit")]
        public int Limit { get; set; }               // NEW: Page size used
    }
}
```

### 3.3 Frontend Component Design

#### 3.3.1 PaginationControls Component

```tsx
// File: frontend/app/components/pagination/pagination-controls.tsx

type PaginationControlsProps = {
    currentPage: number;
    totalPages: number;
    pageSize: number;
    totalItems: number;
    onPageChange: (page: number) => void;
    onPageSizeChange: (size: number) => void;
};

export function PaginationControls({
    currentPage,
    totalPages,
    pageSize,
    totalItems,
    onPageChange,
    onPageSizeChange,
}: PaginationControlsProps) {
    const startItem = (currentPage - 1) * pageSize + 1;
    const endItem = Math.min(currentPage * pageSize, totalItems);

    return (
        <div className={styles.paginationContainer}>
            {/* Page navigation */}
            <div className={styles.pageNav}>
                <button onClick={() => onPageChange(1)} disabled={currentPage === 1}>
                    &lt;&lt;
                </button>
                <button onClick={() => onPageChange(currentPage - 1)} disabled={currentPage === 1}>
                    &lt;
                </button>

                {/* Page numbers (show 5 around current) */}
                {getPageNumbers(currentPage, totalPages).map(page => (
                    <button
                        key={page}
                        onClick={() => onPageChange(page)}
                        className={page === currentPage ? styles.activePage : ''}
                    >
                        {page}
                    </button>
                ))}

                <button onClick={() => onPageChange(currentPage + 1)} disabled={currentPage === totalPages}>
                    &gt;
                </button>
                <button onClick={() => onPageChange(totalPages)} disabled={currentPage === totalPages}>
                    &gt;&gt;
                </button>
            </div>

            {/* Item count */}
            <div className={styles.itemCount}>
                Showing {startItem}-{endItem} of {totalItems} items
            </div>

            {/* Page size selector */}
            <div className={styles.pageSize}>
                <select value={pageSize} onChange={e => onPageSizeChange(Number(e.target.value))}>
                    <option value={25}>25</option>
                    <option value={50}>50</option>
                    <option value={100}>100</option>
                </select>
            </div>
        </div>
    );
}
```

#### 3.3.2 NewItemsBadge Component

```tsx
// File: frontend/app/components/pagination/new-items-badge.tsx

type NewItemsBadgeProps = {
    count: number;
    onView: () => void;
};

export function NewItemsBadge({ count, onView }: NewItemsBadgeProps) {
    if (count === 0) return null;

    return (
        <div className={styles.newItemsBadge}>
            <span>{count} new item{count !== 1 ? 's' : ''}</span>
            <button onClick={onView}>View</button>
        </div>
    );
}
```

#### 3.3.3 usePagination Hook

```tsx
// File: frontend/app/hooks/use-pagination.ts

const STORAGE_KEY = 'nzbdav.pageSize';
const DEFAULT_PAGE_SIZE = 50;

export function usePagination(totalItems: number) {
    // Load page size from localStorage
    const [pageSize, setPageSizeState] = useState(() => {
        if (typeof window === 'undefined') return DEFAULT_PAGE_SIZE;
        return Number(localStorage.getItem(STORAGE_KEY)) || DEFAULT_PAGE_SIZE;
    });

    const [currentPage, setCurrentPage] = useState(1);
    const totalPages = Math.ceil(totalItems / pageSize);

    const setPageSize = useCallback((size: number) => {
        setPageSizeState(size);
        localStorage.setItem(STORAGE_KEY, String(size));
        setCurrentPage(1); // Reset to first page when changing size
    }, []);

    // Ensure current page is valid
    useEffect(() => {
        if (currentPage > totalPages && totalPages > 0) {
            setCurrentPage(totalPages);
        }
    }, [currentPage, totalPages]);

    return {
        currentPage,
        setCurrentPage,
        pageSize,
        setPageSize,
        totalPages,
        offset: (currentPage - 1) * pageSize,
    };
}
```

### 3.4 URL State Management

```tsx
// Queue page URL structure:
// /queue?page=2&size=50

// Route loader with pagination
export async function loader({ request }: Route.LoaderArgs) {
    const url = new URL(request.url);
    const page = Number(url.searchParams.get('page')) || 1;
    const size = Number(url.searchParams.get('size')) || 50;
    const start = (page - 1) * size;

    const queue = await backendClient.getQueue(size, start);
    const history = await backendClient.getHistory(size, 0);

    return {
        queueSlots: queue?.slots || [],
        historySlots: history?.slots || [],
        totalQueueCount: queue?.noofslots_total || 0,
        totalHistoryCount: history?.noofslots_total || 0,
        currentPage: page,
        pageSize: size,
    };
}
```

---

## 4. API Changes

### 4.1 Queue API

| Endpoint | Current | New |
|----------|---------|-----|
| `GET /api?mode=queue` | `limit` param (default 100) | Add `start` param (default 0), change `limit` default to 50 |
| Response | `noofslots` (items returned) | Add `noofslots_total` (total in queue), `start`, `limit` |

**Example Request:**
```
GET /api?mode=queue&start=50&limit=50
```

**Example Response:**
```json
{
    "queue": {
        "paused": false,
        "noofslots": 50,
        "noofslots_total": 247,
        "start": 50,
        "limit": 50,
        "slots": [...]
    }
}
```

### 4.2 History API

| Endpoint | Current | New |
|----------|---------|-----|
| `GET /api?mode=history` | `pageSize` param | Rename to `limit` for consistency, add `start` param |
| Response | `noofslots` | Add `noofslots_total`, `start`, `limit` |

### 4.3 New Endpoints (Optional)

```
GET /api?mode=queue&name=count
Response: { "count": 247 }

GET /api?mode=queue&name=active
Response: { "active_downloads": [...] }  // All currently downloading items
```

---

## 5. Database Changes

No schema changes required. Existing queries already support pagination via Skip/Take.

### 5.1 Query Optimization

```csharp
// Ensure index exists for queue ordering
// File: backend/Database/Migrations/AddQueuePaginationIndex.cs

public partial class AddQueuePaginationIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Index for efficient queue pagination
        migrationBuilder.CreateIndex(
            name: "IX_QueueItems_Priority_CreatedAt",
            table: "QueueItems",
            columns: new[] { "Priority", "CreatedAt" });

        // Index for efficient history pagination
        migrationBuilder.CreateIndex(
            name: "IX_HistoryItems_CreatedAt",
            table: "HistoryItems",
            column: "CreatedAt");
    }
}
```

---

## 6. WebSocket Protocol Changes

### 6.1 New Topics

```csharp
// File: backend/Websocket/WebsocketTopic.cs

// Existing (enhanced)
public static readonly WebsocketTopic QueueItemStatus = new("qs", TopicType.State);
public static readonly WebsocketTopic QueueItemProgress = new("qp", TopicType.State);

// New topics for parallel downloads
public static readonly WebsocketTopic ActiveDownloads = new("ad", TopicType.State);
// Message format: JSON array of { id, progress, speed, filename }
```

### 6.2 Message Format Changes

**QueueItemProgress (current):**
```
{queueItemId}|{progress}
```

**QueueItemProgress (enhanced for parallel):**
```json
{
    "items": [
        { "id": "guid1", "progress": 45, "speed": 52428800 },
        { "id": "guid2", "progress": 12, "speed": 31457280 }
    ]
}
```

### 6.3 Frontend WebSocket Handler Updates

```tsx
// File: frontend/app/routes/queue/controllers/websocket-controller.ts

function handleQueueItemProgress(message: string, currentPageIds: Set<string>) {
    const data = JSON.parse(message);

    // Handle multiple active downloads
    for (const item of data.items) {
        if (currentPageIds.has(item.id)) {
            updateItemProgress(item.id, item.progress, item.speed);
        }
    }
}
```

---

## 7. Implementation Order

### Phase 1: Queue Pagination (Lower Risk)
1. **Backend**: Add `start` param to GetQueueController, add `noofslots_total` to response
2. **Backend**: Add same to GetHistoryController
3. **Frontend**: Create PaginationControls component
4. **Frontend**: Create usePagination hook with localStorage
5. **Frontend**: Integrate into QueueTable and HistoryTable
6. **Frontend**: Add URL state management
7. **Frontend**: Update WebSocket handler for paginated view

### Phase 2: Parallel Downloads (Higher Complexity)
1. **Backend**: Create ParallelArticleDispatcher with weighted selection
2. **Backend**: Update MultiProviderNntpClient to use dispatcher
3. **Backend**: Create ParallelQueueManager (can inherit from QueueManager initially)
4. **Backend**: Update WebSocket topics for multiple active downloads
5. **Frontend**: Update queue display to show multiple downloading items
6. **Frontend**: Add individual progress bars for each active download
7. **Testing**: Load testing with multiple providers

### Phase 3: Polish
1. Add connection stats to UI (X/Y connections in use)
2. Add download speed display per item
3. Add ETA calculation
4. Performance optimization and edge case handling

---

## File Changes Summary

### New Files
| File | Description |
|------|-------------|
| `backend/Queue/ParallelQueueManager.cs` | Coordinator for parallel downloads |
| `backend/Clients/Usenet/ParallelArticleDispatcher.cs` | Weighted provider selection |
| `backend/Queue/Models/InProgressQueueItem.cs` | Enhanced progress tracking |
| `frontend/app/components/pagination/pagination-controls.tsx` | Pagination UI |
| `frontend/app/components/pagination/new-items-badge.tsx` | New items notification |
| `frontend/app/hooks/use-pagination.ts` | Pagination state hook |

### Modified Files
| File | Changes |
|------|---------|
| `backend/Api/SabControllers/GetQueue/GetQueueRequest.cs` | Add `start` param |
| `backend/Api/SabControllers/GetQueue/GetQueueResponse.cs` | Add pagination fields |
| `backend/Api/SabControllers/GetHistory/GetHistoryRequest.cs` | Add `start` param |
| `backend/Api/SabControllers/GetHistory/GetHistoryResponse.cs` | Add pagination fields |
| `backend/Websocket/WebsocketTopic.cs` | Add parallel download topics |
| `backend/Clients/Usenet/UsenetStreamingClient.cs` | Use ParallelArticleDispatcher |
| `frontend/app/routes/queue/route.tsx` | Integrate pagination |
| `frontend/app/routes/queue/components/queue-table/queue-table.tsx` | Add pagination controls |
| `frontend/app/routes/queue/controllers/websocket-controller.ts` | Handle parallel progress |
| `frontend/app/clients/backend-client.server.ts` | Add pagination params |

---

## Approval

This design document is ready for implementation review. Please confirm:

1. Architecture approach for parallel downloading
2. Pagination UX (traditional page numbers)
3. WebSocket protocol changes
4. Implementation order (pagination first, then parallel)

Once approved, proceed with `/sc:workflow` to generate implementation tasks, or `/sc:implement` to begin development.
