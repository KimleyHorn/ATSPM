using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Configuration;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
namespace DecodeAndImportD4Logs
{
    internal class Program
    {
        static void Main(string[] args)
        {
            // Configure Serilog
            Log.Logger = new LoggerConfiguration()
                .WriteTo.Console()
                .MinimumLevel.Information()
                .WriteTo.File("log.txt", 
                    rollingInterval: RollingInterval.Day,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();

            try
            {
                
                Log.Information("Application started pipeline=streaming-dedup-v4-single-writer exe={Executable} config={Config}",
                    typeof(Program).Assembly.Location, AppDomain.CurrentDomain.SetupInformation.ConfigurationFile);

                var appSettings = ConfigurationManager.AppSettings;
                var cwd = appSettings["D4LogsPath"];
                var maxFilesToImportPerSignal = D4BatchImporter.FileLimit(appSettings["MaxFilesPerSignalToImport"]);
                D4BatchImporter.QuoteTable(appSettings["DestinationTableNAme"]);
                if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
                    throw new ConfigurationErrorsException("D4LogsPath must name an existing directory.");
                if (args.Length != 0 && args.Length != 2)
                    throw new ArgumentException("Supply either no arguments or a start and end signal ID.");
                string startSignal = null;
                string endSignal = null;
                if (args.Length == 2)
                {
                    startSignal = args[0];
                    endSignal = args[1];
                }

                var optionsMain = new ParallelOptions
                    { MaxDegreeOfParallelism = GetSetting(appSettings, "MaxThreads", 2) };
                if (Convert.ToBoolean(appSettings["forceNonParallel"]))
                    optionsMain.MaxDegreeOfParallelism = 1;
                Log.Information("formats=csv,gzip workers={Workers} sqlWriters=1 rowBatch={Rows} fileBatch={Files} maxFilesPerSignal={Limit}",
                    optionsMain.MaxDegreeOfParallelism, GetSetting(appSettings, "BulkCopyBatchSize", 10000),
                    GetSetting(appSettings, "ImportBatchSize", 100),
                    maxFilesToImportPerSignal == int.MaxValue ? "all" : maxFilesToImportPerSignal.ToString());
                Parallel.ForEach(Directory.EnumerateDirectories(cwd), optionsMain, dir =>
                {
                    var signalId = Path.GetFileName(dir);

                    if ((args.Length == 2 &&
                         (string.Compare(signalId, startSignal, comparisonType: StringComparison.OrdinalIgnoreCase) > 0 ||
                          string.Compare(signalId, startSignal, comparisonType: StringComparison.OrdinalIgnoreCase) == 0) &&
                         (string.Compare(signalId, endSignal, comparisonType: StringComparison.OrdinalIgnoreCase) < 0 ||
                          string.Compare(signalId, endSignal, comparisonType: StringComparison.OrdinalIgnoreCase) == 0)) ||
                        args.Length == 0)
                    {
                        var fileNames = D4BatchImporter.EnumerateSignalFiles(dir,
                            path => Log.Warning("Skipping directory link or linked file path={Path}", path))
                            .Take(maxFilesToImportPerSignal).ToArray();
                        if (fileNames.Length == 0)
                            return;
                        ProcessSignal(appSettings, signalId, fileNames);
                    }
                });

                Log.Information("Application completed successfully");
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                Log.Fatal(ex, "Application terminated unexpectedly");
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }

        private static void ProcessSignal(NameValueCollection appSettings, string signalId, string[] files)
        {
            var fileBatchSize = GetSetting(appSettings, "ImportBatchSize", 100);
            var rowBatchSize = GetSetting(appSettings, "BulkCopyBatchSize", 10000);
            var timeout = GetSetting(appSettings, "BulkCopyTimeOut", 120);
            var earliestDate = Convert.ToDateTime(appSettings["EarliestAcceptableDate"]);
            var connection = ConfigurationManager.ConnectionStrings["SPM"];
            if (connection == null || string.IsNullOrWhiteSpace(connection.ConnectionString))
                throw new ConfigurationErrorsException("Connection string SPM is required.");
            var delete = Convert.ToBoolean(appSettings["DeleteFile"]);
            var signalTimer = Stopwatch.StartNew();
            var batches = (files.Length - 1) / fileBatchSize + 1;
            Log.Information("signal={SignalId} selected={Files} batches={Batches}", signalId, files.Length, batches);
            long totalInserted = 0;
            for (var offset = 0; offset < files.Length; offset += fileBatchSize)
            {
                var timer = Stopwatch.StartNew();
                var batch = files.Skip(offset).Take(fileBatchSize).ToArray();
                // Refuse deletion if a producer replaced/changed a source while the batch imported.
                var snapshots = batch.Select(p => new FileInfo(p))
                    .Select(f => new { Path = f.FullName, f.Length, f.LastWriteTimeUtc }).ToArray();
                long decoded;
                var timings = new D4BatchImporter.Timings();
                var inserted = D4BatchImporter.Import(connection.ConnectionString,
                    appSettings["DestinationTableNAme"], signalId, batch, earliestDate,
                    rowBatchSize, timeout, out decoded, timings,
                    onDeadlockRetry: (retry, delay) => Log.Warning(
                        "signal={SignalId} batch={Batch} deadlockRetry={Retry}/4 waitMs={WaitMs}; retrying entire batch",
                        signalId, offset / fileBatchSize + 1, retry, delay));
                totalInserted += inserted;
                if (delete)
                {
                    foreach (var snapshot in snapshots)
                    {
                        var current = new FileInfo(snapshot.Path);
                        if (current.Exists && current.Length == snapshot.Length &&
                            current.LastWriteTimeUtc == snapshot.LastWriteTimeUtc)
                            DeleteFiles(new[] { snapshot.Path });
                        else
                            Log.Warning("Source changed; retained file={File}", snapshot.Path);
                    }
                }
                Log.Information("signal={SignalId} batch={Batch}/{Batches} files={Done}/{Total} decoded={Decoded} inserted={Inserted} duplicates={Duplicates} filesPerSec={Rate:F1} stageMs={StageMs} insertWaitMs={InsertWaitMs} insertMs={InsertMs} commitMs={CommitMs} retries={Retries} elapsedMs={ElapsedMs}",
                    signalId, offset / fileBatchSize + 1, batches, offset + batch.Length, files.Length,
                    decoded, inserted, decoded - inserted, batch.Length / Math.Max(timer.Elapsed.TotalSeconds, 0.001),
                    timings.StageMs, timings.InsertWaitMs, timings.InsertMs, timings.CommitMs,
                    timings.DeadlockRetries, timer.ElapsedMilliseconds);
            }
            Log.Information("signal={SignalId} complete files={Files} inserted={Inserted} elapsedSec={Elapsed:F1}",
                signalId, files.Length, totalInserted, signalTimer.Elapsed.TotalSeconds);
        }

        private static int GetSetting(NameValueCollection settings, string key, int fallback)
        {
            int value;
            return int.TryParse(settings[key], out value) && value > 0 ? value : fallback;
        }



        public static void DeleteFiles(IEnumerable<string> files)
        {
            foreach (var f in files)
            {
                try
                {
                    if (File.Exists(f))
                    {
                        File.Delete(f);
                        Log.Debug("Deleted file: {FileName}", f);
                    }
                }
                catch (Exception e)
                {
                    Log.Error(e, "Error deleting file: {FileName}", f);
                }
            }
        }
    }
}
