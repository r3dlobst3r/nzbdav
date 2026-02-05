# Implementation Workflow: Parallel Downloading & Queue Pagination

## Document Info
| Field | Value |
|-------|-------|
| **Project** | NZBDav |
| **Created** | 2026-02-05 |
| **Design Doc** | `docs/design/parallel-downloading-and-pagination.md` |
| **Status** | Ready for Implementation |

---

## Overview

This workflow breaks down the implementation into 4 phases with 23 discrete tasks. Each task includes acceptance criteria and dependencies.

```
Phase 1: Queue Pagination (Backend)     ████████░░░░░░░░░░░░  4 tasks
Phase 2: Queue Pagination (Frontend)    ████████████░░░░░░░░  6 tasks
Phase 3: Parallel Downloading           ████████████████░░░░  9 tasks
Phase 4: Polish & Testing               ████████████████████  4 tasks
                                        ─────────────────────
                                        Total: 23 tasks
```

---

## Phase 1: Queue & History Pagination (Backend)

**Goal**: Add pagination support to the backend API while maintaining SABnzbd compatibility.

### Task 1.1: Update GetQueueRequest to Support Pagination
**File**: `backend/Api/SabControllers/GetQueue/GetQueueRequest.cs`

**Changes**:
- Add `Start` property (default: 0)
- Update `Limit` default from 100 to 50
- Add max limit validation (cap at 500)

**Acceptance Criteria**:
- [ ] `GET /api?mode=queue` returns 50 items by default
- [ ] `GET /api?mode=queue&start=10&limit=25` returns items 10-34
- [ ] `GET /api?mode=queue&limit=1000` caps at 500 items

**Dependencies**: None

---

### Task 1.2: Update GetQueueResponse with Pagination Fields
**File**: `backend/Api/SabControllers/GetQueue/GetQueueResponse.cs`

**Changes**:
- Add `noofslots_total` field (total queue count)
- Add `start` field (current offset)
- Add `limit` field (page size used)

**Acceptance Criteria**:
- [ ] Response includes `noofslots_total` with total queue count
- [ ] Response includes `start` and `limit` reflecting request params
- [ ] `noofslots` still returns count of items in current response (for compatibility)

**Dependencies**: Task 1.1

---

### Task 1.3: Update GetQueueController Logic
**File**: `backend/Api/SabControllers/GetQueue/GetQueueController.cs`

**Changes**:
- Pass `start` and `limit` to response object
- Ensure in-progress items are handled correctly with pagination
- When `start=0`, prepend in-progress item; otherwise, adjust offset

**Acceptance Criteria**:
- [ ] In-progress item appears at top of page 1 only
- [ ] Page 2+ correctly offsets by in-progress item
- [ ] Total count includes in-progress item

**Dependencies**: Task 1.1, Task 1.2

---

### Task 1.4: Update History API with Pagination
**Files**:
- `backend/Api/SabControllers/GetHistory/GetHistoryRequest.cs`
- `backend/Api/SabControllers/GetHistory/GetHistoryResponse.cs`
- `backend/Api/SabControllers/GetHistory/GetHistoryController.cs`

**Changes**:
- Add `start` parameter (rename `pageSize` to `limit` for consistency)
- Add `noofslots_total`, `start`, `limit` to response
- Update controller to use new parameters

**Acceptance Criteria**:
- [ ] `GET /api?mode=history&start=0&limit=50` works correctly
- [ ] Response includes `noofslots_total` with total history count
- [ ] Backwards compatible with existing `pageSize` parameter

**Dependencies**: None (can run parallel to 1.1-1.3)

---

## Phase 2: Queue & History Pagination (Frontend)

**Goal**: Add pagination UI components and integrate with backend.

### Task 2.1: Create usePagination Hook
**File**: `frontend/app/hooks/use-pagination.ts` (new)

**Implementation**:
```typescript
export function usePagination(totalItems: number) {
    // Load page size from localStorage (default: 50)
    // Track currentPage state
    // Calculate totalPages, offset
    // Persist pageSize changes to localStorage
}
```

**Acceptance Criteria**:
- [ ] Page size persists across page reloads
- [ ] Changing page size resets to page 1
- [ ] Invalid page numbers are corrected automatically

**Dependencies**: None

---

### Task 2.2: Create PaginationControls Component
**File**: `frontend/app/components/pagination/pagination-controls.tsx` (new)

**Implementation**:
- First/Prev/Page Numbers/Next/Last buttons
- "Showing X-Y of Z items" text
- Page size dropdown (25/50/100)
- Styling with Tailwind CSS

**Acceptance Criteria**:
- [ ] Navigation buttons work correctly
- [ ] Current page is visually highlighted
- [ ] Disabled states for first/last page
- [ ] Page size selector updates immediately

**Dependencies**: Task 2.1

---

### Task 2.3: Create NewItemsBadge Component
**File**: `frontend/app/components/pagination/new-items-badge.tsx` (new)

**Implementation**:
- Badge showing "X new items" with View button
- Clicking View navigates to page 1
- Auto-hides when on page 1

**Acceptance Criteria**:
- [ ] Badge appears when new items added while not on page 1
- [ ] Clicking View navigates to page 1 and clears badge
- [ ] Badge shows correct count

**Dependencies**: None

---

### Task 2.4: Update Backend Client with Pagination Params
**File**: `frontend/app/clients/backend-client.server.ts`

**Changes**:
- Update `getQueue(limit, start)` signature
- Update `getHistory(limit, start)` signature
- Add type definitions for new response fields

**Acceptance Criteria**:
- [ ] Client correctly passes start/limit params
- [ ] Response types include noofslots_total

**Dependencies**: Phase 1 complete

---

### Task 2.5: Integrate Pagination into Queue Page
**Files**:
- `frontend/app/routes/queue/route.tsx`
- `frontend/app/routes/queue/components/queue-table/queue-table.tsx`

**Changes**:
- Add URL search params for page/size
- Update loader to use pagination
- Add PaginationControls to QueueTable
- Add NewItemsBadge component
- Remove hardcoded maxItems=100 limit
- Remove "bandaid" warning alert

**Acceptance Criteria**:
- [ ] URL reflects current page (`/queue?page=2`)
- [ ] Pagination controls appear below queue table
- [ ] Page navigation works correctly
- [ ] Warning alert is removed

**Dependencies**: Task 2.1, 2.2, 2.3, 2.4

---

### Task 2.6: Update WebSocket Handler for Pagination
**File**: `frontend/app/routes/queue/controllers/websocket-controller.ts`

**Changes**:
- Track which item IDs are on current page
- Only update progress for visible items
- Increment total count on new items (don't add to display if not page 1)
- Show NewItemsBadge when items added while not on page 1

**Acceptance Criteria**:
- [ ] Progress updates only affect visible items
- [ ] New items added while on page 2+ show badge
- [ ] Total count updates in real-time
- [ ] Removed items decrement count

**Dependencies**: Task 2.5

---

## Phase 3: Parallel Downloading

**Goal**: Enable multiple queue items to download simultaneously using all available provider connections.

### Task 3.1: Create InProgressQueueItem Model
**File**: `backend/Queue/Models/InProgressQueueItem.cs` (new)

**Implementation**:
```csharp
public class InProgressQueueItem
{
    public required QueueItem QueueItem { get; init; }
    public required Task ProcessingTask { get; init; }
    public required CancellationTokenSource CancellationTokenSource { get; init; }
    public int ProgressPercentage { get; set; }
    public long BytesDownloaded { get; set; }
    public DateTime StartTime { get; init; }
    public double CurrentSpeedBytesPerSec => ...;
}
```

**Acceptance Criteria**:
- [ ] Model compiles and can track all required state
- [ ] Speed calculation works correctly

**Dependencies**: None

---

### Task 3.2: Create ParallelArticleDispatcher
**File**: `backend/Clients/Usenet/ParallelArticleDispatcher.cs` (new)

**Implementation**:
- Weighted round-robin provider selection
- Retry-then-failover logic:
  1. Try selected provider
  2. Retry same provider once
  3. Try other parallel providers
  4. Try backup-only providers
- Separate parallel providers (Pooled, BackupAndStats) from backup-only

**Acceptance Criteria**:
- [ ] Providers selected proportionally by MaxConnections
- [ ] Failed articles retry on same provider first
- [ ] Backup providers only used after all parallel providers fail
- [ ] BackupOnly providers excluded from parallel distribution

**Dependencies**: None

---

### Task 3.3: Update UsenetStreamingClient to Use Dispatcher
**File**: `backend/Clients/Usenet/UsenetStreamingClient.cs`

**Changes**:
- Replace MultiProviderNntpClient creation with ParallelArticleDispatcher
- Maintain config change handler for provider updates

**Acceptance Criteria**:
- [ ] Downloads use new parallel dispatcher
- [ ] Provider config changes still work
- [ ] Existing single-provider setups work unchanged

**Dependencies**: Task 3.2

---

### Task 3.4: Create ParallelQueueManager
**File**: `backend/Queue/ParallelQueueManager.cs` (new)

**Implementation**:
- Replace single `_inProgressQueueItem` with `ConcurrentDictionary<Guid, InProgressQueueItem>`
- Implement `CanStartNewItem()` based on available connections
- Coordinator loop that:
  1. Cleans up completed items
  2. Starts new items while connections available
  3. Waits for completion/new item/timeout
- Signal mechanism for new items added

**Acceptance Criteria**:
- [ ] Multiple items can process simultaneously
- [ ] New items start when connections become available
- [ ] Item completion triggers checking for more work
- [ ] All in-progress items trackable via API

**Dependencies**: Task 3.1

---

### Task 3.5: Update QueueManager Registration
**File**: `backend/Program.cs` or DI registration

**Changes**:
- Replace QueueManager with ParallelQueueManager in DI container
- Update any references to QueueManager

**Acceptance Criteria**:
- [ ] Application starts with ParallelQueueManager
- [ ] Existing functionality unchanged for single-item case

**Dependencies**: Task 3.4

---

### Task 3.6: Update GetQueueController for Multiple Active Items
**File**: `backend/Api/SabControllers/GetQueue/GetQueueController.cs`

**Changes**:
- Get all in-progress items instead of single item
- Mark multiple items as "Downloading" in response
- Include progress for each active item

**Acceptance Criteria**:
- [ ] API returns multiple items with "Downloading" status
- [ ] Each downloading item has correct progress percentage
- [ ] Queue ordering preserved with all active items at top

**Dependencies**: Task 3.4, Task 3.5

---

### Task 3.7: Update WebSocket for Multiple Progress Updates
**Files**:
- `backend/Websocket/WebsocketTopic.cs`
- `backend/Queue/ParallelQueueManager.cs`

**Changes**:
- Update QueueItemProgress to support multiple items
- New message format: JSON with items array
- Debounce updates per-item

**Acceptance Criteria**:
- [ ] WebSocket sends progress for all active downloads
- [ ] Each item's progress updates independently
- [ ] Updates are properly debounced

**Dependencies**: Task 3.4

---

### Task 3.8: Update Frontend for Multiple Active Downloads
**Files**:
- `frontend/app/routes/queue/route.tsx`
- `frontend/app/routes/queue/components/queue-table/queue-table.tsx`
- `frontend/app/routes/queue/controllers/websocket-controller.ts`

**Changes**:
- Handle multiple "Downloading" items in queue display
- Update WebSocket handler for new progress format
- Show individual progress bars for each active download

**Acceptance Criteria**:
- [ ] Multiple items show as "Downloading" simultaneously
- [ ] Each item has its own progress bar
- [ ] Progress updates smoothly for all active items

**Dependencies**: Task 3.6, Task 3.7

---

### Task 3.9: Integration Testing
**Scope**: Full system testing with multiple providers

**Test Cases**:
1. Single provider: behaves like before
2. Two providers (10+10 conns): 2+ items download simultaneously
3. Provider failure: items continue on remaining providers
4. Queue item removal: active downloads cancel correctly
5. Config change: new provider config applied without restart

**Acceptance Criteria**:
- [ ] All test cases pass
- [ ] No memory leaks with many parallel items
- [ ] Connection counts never exceed configured limits

**Dependencies**: All Phase 3 tasks

---

## Phase 4: Polish & Testing

**Goal**: Add finishing touches and ensure quality.

### Task 4.1: Add Connection Stats to UI
**Files**:
- `frontend/app/routes/queue/route.tsx`
- New component for connection stats display

**Implementation**:
- Display "X/Y connections in use"
- Show per-provider connection usage
- Update in real-time via WebSocket

**Acceptance Criteria**:
- [ ] Connection count visible in UI
- [ ] Updates in real-time as downloads progress

**Dependencies**: Phase 3 complete

---

### Task 4.2: Add Download Speed Display
**Files**:
- `frontend/app/routes/queue/components/queue-table/queue-table.tsx`
- `backend/Queue/ParallelQueueManager.cs`

**Changes**:
- Calculate and send speed in WebSocket updates
- Display speed per downloading item
- Format as MB/s or KB/s appropriately

**Acceptance Criteria**:
- [ ] Speed displayed for each active download
- [ ] Speed updates smoothly (averaged over ~5 seconds)
- [ ] Proper unit formatting (KB/s, MB/s)

**Dependencies**: Phase 3 complete

---

### Task 4.3: History Table Pagination
**File**: `frontend/app/routes/queue/components/history-table/history-table.tsx`

**Changes**:
- Add PaginationControls to HistoryTable
- Share page size preference with QueueTable
- Independent page tracking for history

**Acceptance Criteria**:
- [ ] History has pagination controls
- [ ] Page size preference shared with queue
- [ ] Page navigation works correctly

**Dependencies**: Task 2.2, Task 2.5

---

### Task 4.4: End-to-End Testing & Documentation
**Scope**:
- Test all features together
- Update user documentation
- Performance benchmarking

**Acceptance Criteria**:
- [ ] All features work together without issues
- [ ] Documentation updated with new features
- [ ] Performance acceptable with 1000+ queue items

**Dependencies**: All previous tasks

---

## Execution Order

```
WEEK 1: Phase 1 + Phase 2 (Pagination)
├── Day 1-2: Tasks 1.1, 1.2, 1.3, 1.4 (Backend)
├── Day 3: Tasks 2.1, 2.2, 2.3 (Frontend components)
├── Day 4: Tasks 2.4, 2.5 (Integration)
└── Day 5: Task 2.6 (WebSocket) + Testing

WEEK 2: Phase 3 (Parallel Downloads)
├── Day 1: Tasks 3.1, 3.2 (Models, Dispatcher)
├── Day 2: Tasks 3.3, 3.4 (Integration)
├── Day 3: Tasks 3.5, 3.6 (API updates)
├── Day 4: Tasks 3.7, 3.8 (WebSocket + Frontend)
└── Day 5: Task 3.9 (Integration testing)

WEEK 3: Phase 4 (Polish)
├── Day 1-2: Tasks 4.1, 4.2 (Connection stats, Speed)
├── Day 3: Task 4.3 (History pagination)
└── Day 4-5: Task 4.4 (E2E testing, Documentation)
```

---

## Checkpoints

### Checkpoint 1: Pagination Backend Complete
**After**: Tasks 1.1-1.4
**Validation**:
```bash
# Test queue pagination
curl "http://localhost:5000/api?mode=queue&start=0&limit=25"
# Verify: noofslots_total present, correct items returned

# Test history pagination
curl "http://localhost:5000/api?mode=history&start=0&limit=25"
# Verify: noofslots_total present, correct items returned
```

### Checkpoint 2: Pagination Frontend Complete
**After**: Tasks 2.1-2.6
**Validation**:
- Navigate through queue pages
- Change page size, verify persistence
- Add new item while on page 2, verify badge appears

### Checkpoint 3: Parallel Downloads Working
**After**: Tasks 3.1-3.8
**Validation**:
- Configure 2+ providers
- Add 5+ items to queue
- Verify multiple items download simultaneously
- Verify progress updates for all active items

### Checkpoint 4: Release Ready
**After**: All tasks
**Validation**:
- Full regression test
- Performance test with large queue
- Documentation review

---

## Risk Mitigation

| Risk | Mitigation |
|------|------------|
| Parallel downloads cause connection exhaustion | Connection budget algorithm enforces limits |
| WebSocket overwhelmed with multiple progress updates | Per-item debouncing (200ms) |
| Memory growth with parallel items | Bounded in-progress dictionary, cleanup on completion |
| Breaking SABnzbd API compatibility | New params are optional, defaults maintain compatibility |
| Frontend performance with large queue | Pagination limits displayed items |

---

## Rollback Plan

Each phase can be rolled back independently:

1. **Phase 1-2 (Pagination)**: Revert API changes, frontend shows all items again
2. **Phase 3 (Parallel)**: Replace ParallelQueueManager with original QueueManager
3. **Phase 4 (Polish)**: UI enhancements can be hidden via feature flags

---

## Next Step

Use `/sc:implement` to begin implementation, starting with **Task 1.1: Update GetQueueRequest**.
