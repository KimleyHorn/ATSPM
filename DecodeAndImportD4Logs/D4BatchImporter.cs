using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.SqlClient;
using MOE.Common.Business.LogDecoder;

namespace DecodeAndImportD4Logs
{
    internal static class D4BatchImporter
    {
        // Only destination writes/commit are serialized. Each worker still decodes and
        // bulk-loads its own private staging table while another worker commits.
        private static readonly SemaphoreSlim InsertGate = new SemaphoreSlim(1, 1);

        internal sealed class Timings
        {
            public long StageMs;
            public long InsertMs;
            public long CommitMs;
            public long InsertWaitMs;
            public int DeadlockRetries;
        }

        internal static int FileLimit(string setting)
        {
            if (string.IsNullOrWhiteSpace(setting)) return 10000;
            int limit;
            if (!int.TryParse(setting, out limit) || limit < 0)
                throw new ArgumentException("MaxFilesPerSignalToImport must be nonnegative; 0 means all files.");
            return limit == 0 ? int.MaxValue : limit;
        }

        internal static bool IsSupportedFile(string path)
        {
            var extension = Path.GetExtension(path);
            return extension.Equals(".gz", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
                (extension.Length == 5 && extension.StartsWith(".csv", StringComparison.OrdinalIgnoreCase));
        }

        internal static IEnumerable<string> EnumerateSignalFiles(string signalDirectory,
            Action<string> skippedLink = null)
        {
            var pending = new Stack<string>();
            pending.Push(signalDirectory);
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                // Do not follow junctions/symlinks into other signals or directory cycles.
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                {
                    if (skippedLink != null) skippedLink(directory);
                    continue;
                }
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    if (!IsSupportedFile(file)) continue;
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    {
                        if (skippedLink != null) skippedLink(file);
                        continue;
                    }
                    yield return file;
                }
                foreach (var child in Directory.EnumerateDirectories(directory))
                    pending.Push(child);
            }
        }

        internal static string QuoteTable(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("DestinationTableNAme is required.");
            var parts = name.Split('.');
            if (parts.Length > 2 || parts.Any(p => string.IsNullOrWhiteSpace(p) ||
                p.Any(c => !char.IsLetterOrDigit(c) && c != '_')))
                throw new ArgumentException("DestinationTableNAme must be table or schema.table using letters, digits or underscores.");
            return string.Join(".", parts.Select(p => "[" + p + "]"));
        }

        // SQL staging has the destination's types, so duplicate comparison happens AFTER
        // SQL datetime rounding/collation conversion. Client memory is limited to rowBatchSize.
        internal static long Import(string connectionString, string destination, string signalId,
            IEnumerable<string> paths, DateTime earliestDate, int rowBatchSize, int timeout,
            out long decoded, Timings timings = null, int maxDeadlockRetries = 4,
            Action<int, int> onDeadlockRetry = null)
        {
            if (maxDeadlockRetries < 0 || maxDeadlockRetries > 10)
                throw new ArgumentOutOfRangeException(nameof(maxDeadlockRetries), "Use 0 through 10 retries.");
            // Materialize filenames only, never records. Reopen/redecode the complete
            // batch after a deadlock, once the previous transaction/connection is disposed.
            var files = paths.ToArray();
            var random = new Random(Guid.NewGuid().GetHashCode());
            if (timings != null)
            {
                timings.StageMs = timings.InsertMs = timings.CommitMs = timings.InsertWaitMs = 0;
                timings.DeadlockRetries = 0;
            }
            for (var retry = 0; ; retry++)
            {
                var attempt = new Timings();
                try
                {
                    return ImportOnce(connectionString, destination, signalId, files, earliestDate,
                        rowBatchSize, timeout, out decoded, attempt);
                }
                catch (Exception ex) when (IsDeadlock(ex) && retry < maxDeadlockRetries)
                {
                    if (timings != null) timings.DeadlockRetries++;
                    var delayMs = Math.Min(5000, 250 * (1 << Math.Min(retry, 5))) + random.Next(100, 500);
                    onDeadlockRetry?.Invoke(retry + 1, delayMs);
                    Thread.Sleep(delayMs);
                }
                finally
                {
                    if (timings != null)
                    {
                        timings.StageMs += attempt.StageMs;
                        timings.InsertMs += attempt.InsertMs;
                        timings.CommitMs += attempt.CommitMs;
                        timings.InsertWaitMs += attempt.InsertWaitMs;
                    }
                }
            }
        }

        private static bool IsDeadlock(Exception exception)
        {
            for (var current = exception; current != null; current = current.InnerException)
            {
                var sql = current as SqlException;
                if (sql != null)
                    foreach (SqlError error in sql.Errors)
                        if (error.Number == 1205) return true;
            }
            return false;
        }

        private static long ImportOnce(string connectionString, string destination, string signalId,
            IEnumerable<string> paths, DateTime earliestDate, int rowBatchSize, int timeout,
            out long decoded, Timings timings)
        {
            if (rowBatchSize <= 0 || timeout <= 0)
                throw new ArgumentOutOfRangeException("Batch size and timeout must be positive.");
            var target = QuoteTable(destination);
            const string columns = "[SignalID], [Timestamp], [EventCode], [EventParam]";
            decoded = 0;
            using (var connection = new SqlConnection(connectionString))
            {
                connection.Open();
                using (var priority = new SqlCommand("SET DEADLOCK_PRIORITY LOW;", connection))
                {
                    priority.CommandTimeout = timeout;
                    priority.ExecuteNonQuery();
                }
                using (var transaction = connection.BeginTransaction())
                using (var table = new DataTable())
                // TableLock applies only to this connection's private temporary table.
                using (var bulk = new SqlBulkCopy(connection,
                    SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.TableLock, transaction))
                {
                    var timer = Stopwatch.StartNew();
                    table.Columns.Add("SignalID", typeof(string));
                    table.Columns.Add("Timestamp", typeof(DateTime));
                    table.Columns.Add("EventCode", typeof(int));
                    table.Columns.Add("EventParam", typeof(int));
                    using (var command = new SqlCommand("SELECT TOP (0) " + columns +
                        " INTO #D4Import FROM " + target + ";", connection, transaction))
                    {
                        command.CommandTimeout = timeout;
                        command.ExecuteNonQuery();
                    }
                    bulk.DestinationTableName = "#D4Import";
                    bulk.BatchSize = rowBatchSize;
                    bulk.BulkCopyTimeout = timeout;
                    foreach (DataColumn column in table.Columns)
                        bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);

                    foreach (var path in paths)
                    {
                        try
                        {
                            foreach (var record in D4Decoder.ReadD4Records(path, earliestDate))
                            {
                                table.Rows.Add(signalId, record.DateTime, record.EventCode, record.Param);
                                decoded++;
                                if (table.Rows.Count == rowBatchSize)
                                {
                                    bulk.WriteToServer(table);
                                    table.Clear();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidDataException("Cannot import " + path + "; batch rolled back and sources retained.", ex);
                        }
                    }
                    if (table.Rows.Count > 0)
                        bulk.WriteToServer(table);
                    if (timings != null) timings.StageMs = timer.ElapsedMilliseconds;
                    timer.Restart();

                    InsertGate.Wait();
                    timings.InsertWaitMs = timer.ElapsedMilliseconds;
                    timer.Restart();
                    try
                    {
                        // Preserve duplicate protection against external writers.
                        using (var command = new SqlCommand("WITH SourceEvents AS (SELECT DISTINCT " + columns +
                            " FROM #D4Import) INSERT INTO " + target + " (" + columns + ") " +
                            "SELECT s.[SignalID], s.[Timestamp], s.[EventCode], s.[EventParam] " +
                            "FROM SourceEvents s WHERE NOT EXISTS (SELECT 1 FROM " + target +
                            " WITH (UPDLOCK, HOLDLOCK) WHERE [SignalID] = s.[SignalID] " +
                            "AND [Timestamp] = s.[Timestamp] AND [EventCode] = s.[EventCode] " +
                            "AND [EventParam] = s.[EventParam]); SELECT CONVERT(bigint, @@ROWCOUNT);",
                            connection, transaction))
                        {
                            command.CommandTimeout = timeout;
                            long inserted;
                            try { inserted = Convert.ToInt64(command.ExecuteScalar()); }
                            finally { timings.InsertMs = timer.ElapsedMilliseconds; }
                            timer.Restart();
                            try { transaction.Commit(); }
                            finally { timings.CommitMs = timer.ElapsedMilliseconds; }
                            return inserted;
                        }
                    }
                    catch
                    {
                        // Release row/range locks BEFORE allowing the next importer in.
                        // SQL has already aborted a deadlock victim's transaction.
                        try { transaction.Rollback(); }
                        catch (InvalidOperationException) { }
                        catch (SqlException) { }
                        throw;
                    }
                    finally { InsertGate.Release(); }
                }
            }
        }
    }
}
