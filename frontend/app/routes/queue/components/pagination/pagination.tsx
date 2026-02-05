import styles from "./pagination.module.css";
import { SimpleDropdown } from "../simple-dropdown/simple-dropdown";
import { memo } from "react";

export type PaginationProps = {
    pageNumber: number,
    totalPages: number,
    onPageSelected?: (page: number) => void,
    pageSize?: number,
    pageSizes?: number[],
    onPageSizeChanged?: (size: number) => void,
}

export const Pagination = memo(({ pageNumber, totalPages, onPageSelected, pageSize, pageSizes, onPageSizeChanged }: PaginationProps) => {
    const handlePageClick = (page: number, e: React.MouseEvent) => {
        e.preventDefault();
        if (onPageSelected && page !== pageNumber && page >= 1 && page <= totalPages) {
            onPageSelected(page);
        }
    };

    const handleDropdownChange = (value: string) => {
        const page = parseInt(value, 10);
        if (onPageSelected && !isNaN(page)) {
            onPageSelected(page);
        }
    };

    const pageOptions = Array.from({ length: totalPages }, (_, i) => String(i + 1));

    return (
        <div className={styles.pagination}>
            {totalPages > 1 && (
                <>
                    {pageNumber > 1 ? (
                        <a
                            href="#"
                            className={styles.navLink}
                            onClick={(e) => handlePageClick(pageNumber - 1, e)}
                        >
                            &laquo; Prev
                        </a>
                    ) : (
                        <span className={styles.navLinkDisabled}>&laquo; Prev</span>
                    )}

                    <div className={styles.pageSelector}>
                        <span className={styles.pageText}>Page</span>
                        <SimpleDropdown
                            type={'bordered'}
                            options={pageOptions}
                            value={String(pageNumber)}
                            onChange={handleDropdownChange}
                        />
                        <span className={styles.pageText}>of {totalPages}</span>
                    </div>

                    {pageNumber < totalPages ? (
                        <a
                            href="#"
                            className={styles.navLink}
                            onClick={(e) => handlePageClick(pageNumber + 1, e)}
                        >
                            Next &raquo;
                        </a>
                    ) : (
                        <span className={styles.navLinkDisabled}>Next &raquo;</span>
                    )}
                </>
            )}

            {pageSizes && onPageSizeChanged && (
                <div className={styles.pageSizeSelector}>
                    <span className={styles.pageText}>Per page</span>
                    <SimpleDropdown
                        type={'bordered'}
                        options={pageSizes.map(String)}
                        value={String(pageSize)}
                        onChange={(value) => onPageSizeChanged(parseInt(value, 10))}
                    />
                </div>
            )}
        </div>
    );
});
