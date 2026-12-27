using Newtonsoft.Json;
using System;
using System.Data;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace DBADashGUI.CustomReports
{
    /// <summary>
    /// Saves/loads a <see cref="DataTable"/> to/from a DBA Dash-native file, dispatching on the file extension.
    /// Supported formats:
    /// <list type="bullet">
    ///   <item><b>.xml</b> - <c>DataTable.WriteXml</c> with <see cref="XmlWriteMode.WriteSchema"/>.  Loss-less: the
    ///   schema (column names and types) travels with the data so it round-trips exactly.</item>
    ///   <item><b>.json</b> - Newtonsoft JSON (compact, human-readable).  Column types are inferred from the JSON
    ///   token types on load (integer/float/date map back to numeric/DateTime).</item>
    ///   <item><b>.json.gz</b> - the same JSON, gzip-compressed.  Best for large traces (event JSON compresses very
    ///   well) while staying re-openable.</item>
    /// </list>
    /// Any other JSON opens too - a sequence of records such as JSON lines or a structured log - see
    /// <see cref="JsonRecords"/> - and so does an Excel workbook, see <see cref="ExcelWorkbookReader"/>.
    /// Used both for the general grid export (right-click a grid) and the XE trace file viewer's save/reload, so any
    /// grid's data can be saved and re-opened.
    /// </summary>
    public static class GridSerializer
    {
        public const string JsonExtension = ".json";
        public const string CompressedJsonExtension = ".json.gz";
        public const string XmlExtension = ".xml";
        public const string CompressedXmlExtension = ".xml.gz";

        /// <summary>Filter for a Save dialog offering the native formats (JSON first / default).</summary>
        public const string SaveFilter =
            "JSON (*.json)|*.json|Compressed JSON (*.json.gz)|*.json.gz|" +
            "DataTable XML (*.xml)|*.xml|Compressed XML (*.xml.gz)|*.xml.gz";

        /// <summary>
        /// Filter for a Save dialog for a whole DataSet (see <see cref="SaveDataSet"/>).  Compressed XML first: a DataSet
        /// is more likely to be big, and only the XML keeps the column types and titles.
        /// </summary>
        public const string SaveDataSetFilter =
            "Compressed XML (*.xml.gz)|*.xml.gz|DataSet XML (*.xml)|*.xml|" +
            "JSON (*.json)|*.json|Compressed JSON (*.json.gz)|*.json.gz";

        /// <summary>
        /// Extensions for a sequence of JSON records - JSON lines, and Serilog's compact log format - which open as a
        /// grid (see <see cref="JsonRecords"/>), but aren't a format grids are saved in.
        /// </summary>
        public static readonly string[] JsonRecordsExtensions = [".jsonl", ".ndjson", ".clef"];

        /// <summary>
        /// Extensions for Excel workbooks, which open as a grid per worksheet (see <see cref="ExcelWorkbookReader"/>).
        /// A grid is saved as one by the grid's own Export Excel, not here.
        /// </summary>
        public static readonly string[] ExcelExtensions = [".xlsx", ".xlsm"];

        /// <summary>Filter for an Open dialog offering all native formats, JSON records and Excel workbooks.</summary>
        public const string OpenFilter =
            "DBA Dash grid files (*.json;*.json.gz;*.xml;*.xml.gz)|*.json;*.json.gz;*.xml;*.xml.gz|" +
            "JSON (*.json)|*.json|Compressed JSON (*.json.gz)|*.json.gz|" +
            "DataTable XML (*.xml)|*.xml|Compressed XML (*.xml.gz)|*.xml.gz|" +
            "JSON lines and logs (*.jsonl;*.ndjson;*.clef)|*.jsonl;*.ndjson;*.clef|" +
            "Excel workbook (*.xlsx;*.xlsm)|*.xlsx;*.xlsm";

        /// <summary>True for a JSON lines or compact log file, by its extension.</summary>
        public static bool IsJsonRecordsExtension(string path) =>
            JsonRecordsExtensions.Any(extension => EndsWith(path, extension));

        /// <summary>True for an Excel workbook, by its extension.</summary>
        public static bool IsExcelExtension(string path) => ExcelExtensions.Any(extension => EndsWith(path, extension));

        private enum Format
        { Json, Xml }

        /// <summary>Resolves a path's extension to (format, is-gzip-compressed), or throws for an unsupported type.</summary>
        private static (Format Fmt, bool Compressed) Resolve(string path)
        {
            if (EndsWith(path, CompressedJsonExtension)) return (Format.Json, true);
            if (EndsWith(path, CompressedXmlExtension)) return (Format.Xml, true);
            if (EndsWith(path, ".gz")) return (Format.Json, true); // bare .gz -> treat as compressed JSON
            if (EndsWith(path, XmlExtension)) return (Format.Xml, false);
            if (EndsWith(path, JsonExtension)) return (Format.Json, false);
            throw new NotSupportedException(
                $"Unsupported grid file type '{Path.GetExtension(path)}'.  Use {JsonExtension}, {CompressedJsonExtension} or {XmlExtension}.");
        }

        private static bool EndsWith(string path, string suffix) =>
            path != null && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

        /// <summary>True when the path has an extension this serializer can read/write.</summary>
        public static bool IsNativeExtension(string path) =>
            EndsWith(path, CompressedJsonExtension) || EndsWith(path, CompressedXmlExtension) || EndsWith(path, ".gz") ||
            EndsWith(path, XmlExtension) || EndsWith(path, JsonExtension);

        /// <summary>The 1-based Save-dialog filter index that matches the given save extension (see <see cref="SaveFilter"/>).</summary>
        public static int SaveFilterIndex(string extension)
        {
            if (EndsWith(extension, CompressedXmlExtension)) return 4;
            if (EndsWith(extension, XmlExtension)) return 3;
            if (EndsWith(extension, CompressedJsonExtension) || EndsWith(extension, ".gz")) return 2;
            return 1; // .json
        }

        /// <summary>Writes the table to <paramref name="path"/> in the format implied by its extension.</summary>
        public static void SaveDataTable(DataTable dt, string path)
        {
            if (dt == null) throw new ArgumentNullException(nameof(dt));
            var (fmt, compressed) = Resolve(path);

            using var fileStream = File.Create(path);
            // Dispose order for the gzip case: writer/XML flush -> gzip footer written -> file closed.
            using var outStream = compressed
                ? (Stream)new GZipStream(fileStream, CompressionLevel.Optimal)
                : fileStream;

            if (fmt == Format.Xml)
            {
                // WriteXml throws when the DataTable is unnamed (history/DataView-derived tables often are), so give it a
                // temporary name and restore it afterwards to avoid a surprising side effect on the caller's table.
                var originalName = dt.TableName;
                if (string.IsNullOrEmpty(dt.TableName)) dt.TableName = "Grid";
                try
                {
                    // WriteSchema so column types survive the round-trip (a schema-less XML would reload as string).
                    dt.WriteXml(outStream, XmlWriteMode.WriteSchema);
                }
                finally
                {
                    dt.TableName = originalName;
                }
                return;
            }

            var json = JsonConvert.SerializeObject(dt, Formatting.Indented);
            using var writer = new StreamWriter(outStream, new UTF8Encoding(false));
            writer.Write(json);
        }

        /// <summary>
        /// Writes every table in the DataSet to <paramref name="path"/> in the format implied by its extension - one file
        /// <see cref="LoadDataSet"/> reads back whole.  The XML keeps the column types and extended properties; JSON
        /// keeps the tables and their values, with the types inferred again on load.
        /// </summary>
        public static void SaveDataSet(DataSet ds, string path)
        {
            if (ds == null) throw new ArgumentNullException(nameof(ds));
            var (fmt, compressed) = Resolve(path);

            using var fileStream = File.Create(path);
            using var outStream = compressed
                ? (Stream)new GZipStream(fileStream, CompressionLevel.Optimal)
                : fileStream;

            if (fmt == Format.Xml)
            {
                ds.WriteXml(outStream, XmlWriteMode.WriteSchema);
                return;
            }

            var json = JsonConvert.SerializeObject(ds, Formatting.Indented);
            using var writer = new StreamWriter(outStream, new UTF8Encoding(false));
            writer.Write(json);
        }

        /// <summary>
        /// Reads every table in a file: one written by <see cref="SaveDataTable"/>, or a whole DataSet saved the same
        /// ways - above all the DataSets the DBA Dash service writes as XML with their schema, which is what lands in
        /// its Failed folder when an import fails.  A single table comes back as a DataSet of one.
        ///
        /// Also reads a results grid SSMS saved as XML - see <see cref="SsmsResultsXml"/> - and an Excel workbook, as a
        /// table per worksheet.
        /// </summary>
        public static DataSet LoadDataSet(string path)
        {
            if (IsExcelExtension(path))
            {
                using var workbookStream = OpenRead(path, compressed: false);
                return ExcelWorkbookReader.Load(workbookStream);
            }

            var (fmt, compressed) = IsJsonRecordsExtension(path) ? (Format.Json, false) : Resolve(path);

            if (fmt == Format.Xml && IsSsmsResultsXml(path, compressed))
            {
                using var resultsStream = OpenRead(path, compressed);
                var results = new DataSet();
                results.Tables.Add(SsmsResultsXml.Load(resultsStream));
                return results;
            }

            if (fmt == Format.Xml)
            {
                // DataTable.WriteXml with its schema writes a DataSet-shaped document too, so this reads both.
                using var inStream = OpenRead(path, compressed);
                var ds = new DataSet();
                ds.ReadXml(inStream);
                return ds;
            }

            // A DataTable export, a DataSet export, or JSON records such as a log - told apart by parsing, not layout.
            return JsonRecords.Load(() => new StreamReader(OpenRead(path, compressed)));
        }

        /// <summary>
        /// The text of a grid file as it is on disk - decompressed, where it's a .gz - for showing the file itself rather
        /// than the grid read from it.
        /// </summary>
        public static string ReadText(string path)
        {
            using var reader = OpenText(path);
            return reader.ReadToEnd();
        }

        /// <summary>The text of a grid file, decompressed where it's a .gz, to read a part at a time - see <see cref="ReadText"/>.</summary>
        public static StreamReader OpenText(string path) =>
            new(OpenRead(path, EndsWith(path, ".gz")), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        /// <summary>True for a grid file whose text is XML - a DataSet saved as XML, or a results grid SSMS saved.</summary>
        public static bool IsXmlText(string path) => EndsWith(path, XmlExtension) || EndsWith(path, CompressedXmlExtension);

        /// <summary>
        /// Shared for reading and writing, so a file can be opened while the program writing it - a log's, or Excel - still
        /// has it open.
        /// </summary>
        private static Stream OpenRead(string path, bool compressed)
        {
            var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return compressed ? new GZipStream(fileStream, CompressionMode.Decompress) : fileStream;
        }

        private static bool IsSsmsResultsXml(string path, bool compressed)
        {
            using var stream = OpenRead(path, compressed);
            return SsmsResultsXml.IsResultsXml(stream);
        }

        /// <summary>Reads a table previously written by <see cref="SaveDataTable"/>.</summary>
        public static DataTable LoadDataTable(string path)
        {
            var (fmt, compressed) = Resolve(path);

            using var fileStream = File.OpenRead(path);
            using var inStream = compressed
                ? (Stream)new GZipStream(fileStream, CompressionMode.Decompress)
                : fileStream;

            if (fmt == Format.Xml)
            {
                var dt = new DataTable();
                dt.ReadXml(inStream);
                return dt;
            }

            using var reader = new StreamReader(inStream);
            return JsonConvert.DeserializeObject<DataTable>(reader.ReadToEnd()) ?? new DataTable();
        }
    }
}
