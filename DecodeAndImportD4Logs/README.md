# D4 import

The importer scans each immediate signal-ID folder in `D4LogsPath` recursively for `.csv`,
legacy `.csv?` extensions (such as `.csv1`), and `.gz`, case-insensitively.
`IsGzipAgency` is no longer used. Other extensions are ignored. All nested files
inherit the immediate signal folder's ID: `D4LogsPath/110/archive/2026/a.csv`
imports under signal `110`, not `archive` or `2026`. Junctions, symlink directories,
and linked files are skipped with warnings to prevent cycles and cross-signal imports.
An inaccessible or disappearing ordinary folder fails the run rather than silently
reporting that all its files were imported. No directories are moved or deleted.
Files directly in `D4LogsPath` are not imported because they have no signal folder.
Run without start/end signal arguments to include every signal folder, and use
`MaxFilesPerSignalToImport=0` to include every supported file beneath each signal.
CSV content must use the existing D4 header and four-column layout:
event code, parameter, timestamp, message index. This is not the five-column
layout containing an event-name column.

Both plain and gzip inputs are streamed; gzip does not write an extracted CSV.
`BulkCopyBatchSize` (default 10000) bounds the number of decoded rows buffered per
worker. `ImportBatchSize` (default 100) controls source files per transaction;
`MaxFilesPerSignalToImport` caps total files selected per signal, across both formats.
Set it to `0` to select all files present when a signal is scanned. This does not
watch for new arrivals; files added after selection are picked up on the next run.
`MaxThreads` controls concurrent decode/staging workers for different signals;
`forceNonParallel=true` selects one worker. A process-wide single-writer gate
serializes only destination insert plus commit. Other workers may decode and
bulk-stage in their private temporary tables concurrently. The gate does not
coordinate separate importer processes or the live datastream; run one importer
instance. All workers retain bounded row buffers, while tempdb still holds their
staged batches.
`BulkCopyTimeOut` controls SQL commands and bulk writes, in seconds (default 120).

Each batch is bulk-loaded into a temporary SQL table with destination column types.
One transaction inserts distinct events missing from the destination, comparing
`SignalID`, `Timestamp`, `EventCode`, and `EventParam`. `MsgIdx` is not stored in the
destination and is not part of event identity. SQL timestamp precision and signal
collation are applied before duplicate comparison. This covers matching CSV/gzip
copies, overlaps across batches, and retries after a commit or deletion failure.
Existing destination duplicates are not removed.

The destination should have an index on these event-key columns for efficient
lookups. Update/range locks protect concurrent imports. SQL error 1205 retries
the complete batch up to four times, with exponential backoff and random jitter,
after disposing the failed transaction/connection and releasing the writer gate.
Each attempt reopens the source files and rebuilds staging. Input errors, timeouts,
and other SQL errors are not automatically retried. Retrying exhausted batches
manually remains safe. Connections explicitly use `DEADLOCK_PRIORITY LOW` to favor
the live datastream over this backlog importer when a deadlock occurs.
Staging uses SQL tempdb proportional
to the file batch, while client row buffers remain bounded. Smaller file batches
reduce tempdb and transaction size. No database schema migration is performed.

Malformed input, exhausted deadlock retries, or another database failure rolls
back the complete batch, retains all batch sources, and exits unsuccessfully.
After commit, `DeleteFile=true` permits
deletion, including files whose events already exist or precede
`EarliestAcceptableDate`. `DeleteFile=false` retains sources; reruns deduplicate
against the database. Inputs must be complete files: upload to an unsupported
temporary extension, then rename atomically when complete. The decoder prevents
concurrent writers while reading; length/time checks also retain visibly changed
files before deletion, but cannot replace this producer protocol.

Batch logs report decoded/inserted/duplicate counts and elapsed milliseconds.
`batch=X/Y` is the transaction number within the current signal for this run;
`Y = ceiling(selected files / ImportBatchSize)`. It is not a file ID or a persistent
checkpoint. `files=X/Y` reports committed source-file progress, including duplicates
whose events already existed. Rates include deletion time. `stageMs` measures CSV/
gzip decoding plus bulk staging, `insertMs` measures the distinct/absence-check/
insert SQL statement (including lock waits), and `commitMs` measures transaction
commit. `insertWaitMs` is time waiting for this process's writer gate; `retries`
is the number of deadlock retries. Phase timings accumulate recorded durations
across attempts; total batch elapsed time also includes retry backoff and other
overhead. Staging includes temporary-table setup; connection opening is outside
these phase measurements.
The startup `pipeline=streaming-dedup-v4-single-writer` marker and executable/config paths identify
which binary and configuration actually ran. There are no per-file deletion INFO logs.
Filtering by `EarliestAcceptableDate` occurs before the decoded count.
The importer now uses Microsoft.Data.SqlClient directly and does not initialize
the Entity Framework application-event repository during bulk import.


## Backlog starting settings

For a large backlog with CPU/memory headroom, try `MaxFilesPerSignalToImport=0`,
`MaxThreads=4`, `forceNonParallel=false`, `ImportBatchSize=100`,
`BulkCopyBatchSize=20000`, and `BulkCopyTimeOut=300`. Worker count means concurrent
signals; one signal still uses one worker. Raising workers will not accelerate a
single remaining signal. Row buffers remain bounded per worker, but file selection
keeps the chosen paths in memory. Raising the SQL row-buffer limit reduces bulk-copy
round trips for dense input files; it does not force the server to insert faster.
Compare batch rates and phase times before increasing file transactions further.
Use a Release build without debugger allocation profiling for throughput measurement.
Copy the complete build output, including MOE.Common.dll and dependency DLLs, when
deploying. Preserve the destination executable config containing local settings.

When sharing the database with a live datastream, start with `MaxThreads=4`,
`forceNonParallel=false`, `ImportBatchSize=10`, and `BulkCopyBatchSize=5000`.
The final SQL writes remain serialized regardless of worker count. Increase file
batch size only after observing SQL phase times and retry counts. Parallel staging
can hide decoding/network latency; it cannot multiply the database's write capacity
and is not guaranteed to outperform one worker on an SQL-bound workload.
