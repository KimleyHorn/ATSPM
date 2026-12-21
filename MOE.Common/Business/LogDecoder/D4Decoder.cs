using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using CsvHelper;
using CsvHelper.Configuration.Attributes;

namespace MOE.Common.Business.LogDecoder
{
    public class D4Decoder
    {
        // Enumerating owns the file/decoder lifetime, including early termination and parse errors.
        // Do not catch row errors here: callers must retain the source if any record is invalid.
        public static IEnumerable<D4Record> ReadD4Records(string fileName, DateTime earliestAcceptableDate)
        {
            using (var file = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.SequentialScan))
            {
                if (string.Equals(Path.GetExtension(fileName), ".gz", StringComparison.OrdinalIgnoreCase))
                {
                    using (var gzip = new System.IO.Compression.GZipStream(file,
                        System.IO.Compression.CompressionMode.Decompress, true))
                    using (var reader = new StreamReader(gzip))
                    {
                        foreach (var record in ReadRecords(reader, earliestAcceptableDate))
                            yield return record;
                    }
                }
                else
                {
                    using (var reader = new StreamReader(file))
                    {
                        foreach (var record in ReadRecords(reader, earliestAcceptableDate))
                            yield return record;
                    }
                }
            }
        }

        private static IEnumerable<D4Record> ReadRecords(TextReader reader, DateTime earliestAcceptableDate)
        {
            using (var csv = new CsvReader(reader))
            {
                foreach (var record in csv.GetRecords<D4Record>())
                {
                    if (record.DateTime > earliestAcceptableDate)
                        yield return record;
                }
            }
        }

        public static void DecodeD4File(string fileName, string signalId,
            BlockingCollection<Data.MOE.Controller_Event_LogRow> rowBag, DateTime earliestAcceptableDate)
        {
            using (var table = new Data.MOE.Controller_Event_LogDataTable())
            {
                foreach (var record in ReadD4Records(fileName, earliestAcceptableDate))
                {
                    var row = table.NewController_Event_LogRow();
                    row.Timestamp = record.DateTime;
                    row.EventCode = record.EventCode;
                    row.EventParam = record.Param;
                    row.SignalID = signalId;
                    rowBag.Add(row);
                }
            }
        }

        public static List<string> DecodeD4GzipFile(string fileName, string signalId,
            BlockingCollection<Data.MOE.Controller_Event_LogRow> rowBag, DateTime earliestAcceptableDate, string cwd)
        {
            DecodeD4File(fileName, signalId, rowBag, earliestAcceptableDate);
            // No intermediate CSV is created or claimed for deletion.
            return new List<string> { fileName };
        }
    }

    public class D4Record
    {
        [Index(0)]
        public int EventCode { get; set; }
        [Index(1)]
        public int Param { get; set; }
        [Index(2)]
        public DateTime DateTime { get; set; }
        [Index(3)]
        public int MsgIdx { get; set; }
    }

    public class D4RecordStreamed
    {
        [Index(0)]
        public int EventCode { get; set; }
        [Index(1)]
        public string EventName { get; set; }
        [Index(2)]
        public int Param { get; set; }
        [Index(3)]
        public DateTime DateTime { get; set; }
        [Index(4)]
        public int MsgIdx { get; set; }
    }
}
