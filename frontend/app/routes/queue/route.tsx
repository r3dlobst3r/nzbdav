import type { Route } from "./+types/route";
import styles from "./route.module.css"
import { backendClient, type HistorySlot, type QueueSlot } from "~/clients/backend-client.server";
import { HistoryTable } from "./components/history-table/history-table";
import { QueueTable } from "./components/queue-table/queue-table";
import { useState, useRef, useEffect } from "react";
import { useHistoryEvents, useQueueEvents } from "./controllers/events-controller";
import { initializeQueueHistoryWebsocket } from "./controllers/websocket-controller";
import { initializeUploadController } from "./controllers/nzb-upload-controller";
import { useQueueDropzone } from "./controllers/dropzone-controller";

const DEFAULT_PAGE_SIZE = 50;
const PAGE_SIZES = [25, 50, 100];

export async function loader({ request }: Route.LoaderArgs) {
    const queuePromise = backendClient.getQueue(DEFAULT_PAGE_SIZE, 0);
    const historyPromise = backendClient.getHistory(DEFAULT_PAGE_SIZE, 0);
    const configPromise = backendClient.getConfig(["api.categories", "api.manual-category"])
    const queue = await queuePromise;
    const history = await historyPromise;
    const config = await configPromise;
    const categoriesValue = config
        .find(x => x.configName === "api.categories")
        ?.configValue ?? "uncategorized,audio,software,tv,movies";
    const manualCategory = config
        .find(x => x.configName === "api.manual-category")
        ?.configValue ?? "uncategorized";
    let categories = categoriesValue.split(',').map(x => x.trim());
    if (!categories.includes(manualCategory)) {
        categories = [manualCategory, ...categories];
    }

    return {
        queueSlots: queue?.slots || [],
        historySlots: history?.slots || [],
        totalQueueCount: queue?.noofslots || 0,
        totalHistoryCount: history?.noofslots || 0,
        categories: categories,
        manualCategory: manualCategory,
    }
}

export default function Queue(props: Route.ComponentProps) {
    const [queueSlots, setQueueSlots] = useState<PresentationQueueSlot[]>(props.loaderData.queueSlots);
    const [historySlots, setHistorySlots] = useState<PresentationHistorySlot[]>(props.loaderData.historySlots);
    const [totalQueueCount, setTotalQueueCount] = useState(props.loaderData.totalQueueCount);
    const [totalHistoryCount, setTotalHistoryCount] = useState(props.loaderData.totalHistoryCount);
    const [pageSize, setPageSize] = useState(DEFAULT_PAGE_SIZE);
    const [queuePage, setQueuePage] = useState(1);
    const [historyPage, setHistoryPage] = useState(1);
    const queuePageRef = useRef(1);
    const historyPageRef = useRef(1);
    const [uploadingFiles, setUploadingFiles] = useState<UploadingFile[]>([]);
    const uploadQueueRef = useRef<UploadingFile[]>([]);
    const manualCategoryRef = useRef<string>(props.loaderData.manualCategory);
    const isUploadingRef = useRef(false);
    const combinedQueueSlots = [...uploadingFiles.map(file => file.queueSlot), ...queueSlots];

    // load page size from localStorage on mount
    useEffect(() => {
        const saved = localStorage.getItem("nzbdav-pageSize");
        if (saved) {
            const parsed = parseInt(saved, 10);
            if (PAGE_SIZES.includes(parsed) && parsed !== DEFAULT_PAGE_SIZE) {
                setPageSize(parsed);
                fetchQueuePage(1, parsed);
                fetchHistoryPage(1, parsed);
            }
        }
    }, []);

    // client-side fetch helpers
    async function fetchQueuePage(page: number, size: number = pageSize) {
        const start = (page - 1) * size;
        const response = await fetch(`/api?mode=queue&limit=${size}&start=${start}`);
        if (response.ok) {
            const data = await response.json();
            setQueueSlots(data.queue?.slots || []);
            setTotalQueueCount(data.queue?.noofslots || 0);
        }
    }

    async function fetchHistoryPage(page: number, size: number = pageSize) {
        const start = (page - 1) * size;
        const response = await fetch(`/api?mode=history&pageSize=${size}&start=${start}`);
        if (response.ok) {
            const data = await response.json();
            setHistorySlots(data.history?.slots || []);
            setTotalHistoryCount(data.history?.noofslots || 0);
        }
    }

    // page change handlers
    function onQueuePageSelected(page: number) {
        setQueuePage(page);
        queuePageRef.current = page;
        fetchQueuePage(page);
    }

    function onHistoryPageSelected(page: number) {
        setHistoryPage(page);
        historyPageRef.current = page;
        fetchHistoryPage(page);
    }

    function onPageSizeChanged(size: number) {
        localStorage.setItem("nzbdav-pageSize", String(size));
        setPageSize(size);
        setQueuePage(1);
        queuePageRef.current = 1;
        setHistoryPage(1);
        historyPageRef.current = 1;
        fetchQueuePage(1, size);
        fetchHistoryPage(1, size);
    }

    // pagination calculations
    const totalQueuePages = Math.max(1, Math.ceil(totalQueueCount / pageSize));
    const totalHistoryPages = Math.max(1, Math.ceil(totalHistoryCount / pageSize));

    // queue/history events
    const queueEvents = useQueueEvents(setUploadingFiles, setQueueSlots, uploadQueueRef, setTotalQueueCount, queuePageRef);
    const historyEvents = useHistoryEvents(setHistorySlots, setTotalHistoryCount, historyPageRef);

    // websocket
    initializeQueueHistoryWebsocket(queueEvents, historyEvents);

    // uploads
    const dropzone = useQueueDropzone(setUploadingFiles, uploadQueueRef, manualCategoryRef);
    initializeUploadController(isUploadingRef, uploadQueueRef, uploadingFiles, setUploadingFiles);

    // view
    return (
        <div className={styles.container}>

            {/* queue */}
            <div className={styles.queueContainer}>
                <div className={styles.dropzone} {...dropzone.getRootProps()}>
                    {dropzone.isDragActive && <div className={styles.activeDropzone} />}
                    <input {...dropzone.getInputProps()} />
                    <QueueTable
                        queueSlots={combinedQueueSlots}
                        totalQueueCount={totalQueueCount + uploadingFiles.length}
                        categories={props.loaderData.categories}
                        manualCategoryRef={manualCategoryRef}
                        onIsSelectedChanged={queueEvents.onSelectQueueSlots}
                        onIsRemovingChanged={queueEvents.onRemovingQueueSlots}
                        onRemoved={queueEvents.onRemoveQueueSlots}
                        onUploadClicked={dropzone.open}
                        pageNumber={queuePage}
                        totalPages={totalQueuePages}
                        pageSize={pageSize}
                        pageSizes={PAGE_SIZES}
                        onPageSelected={onQueuePageSelected}
                        onPageSizeChanged={onPageSizeChanged}
                    />
                </div>
            </div>

            {/* history */}
            {totalHistoryCount > 0 &&
                <HistoryTable
                    historySlots={historySlots}
                    totalHistoryCount={totalHistoryCount}
                    onIsSelectedChanged={historyEvents.onSelectHistorySlots}
                    onIsRemovingChanged={historyEvents.onRemovingHistorySlots}
                    onRemoved={historyEvents.onRemoveHistorySlots}
                    pageNumber={historyPage}
                    totalPages={totalHistoryPages}
                    onPageSelected={onHistoryPageSelected}
                />
            }
        </div>
    );
}

export type PresentationHistorySlot = HistorySlot & {
    isSelected?: boolean,
    isRemoving?: boolean,
}

export type PresentationQueueSlot = QueueSlot & {
    isUploading?: boolean,
    isSelected?: boolean,
    isRemoving?: boolean,
    error?: string,
}

export type UploadingFile = {
    file: File,
    queueSlot: PresentationQueueSlot,
}