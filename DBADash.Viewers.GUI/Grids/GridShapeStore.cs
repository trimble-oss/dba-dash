using DBADashGUI.CustomReports;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Serilog;
using System.Data;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DBADashGUI.Grids
{
    /// <summary>
    /// Keeps something chosen for a result grid - its data bars, its charts - for the next result set of the same shape: the
    /// same columns' names and types, in order.  A query that returns other columns is a different grid, whatever it's called.
    ///
    /// A cache rather than a setting: a file per shape in local app data, named for its <see cref="Signature"/>.  Opening
    /// a grid reads only its own file and a change writes only that one, so copies of the app open at once - an SSMS
    /// viewer and the GUI, say - share what's remembered and only clash over the same grid at the same moment, when the
    /// last to save wins.  A file's modified time is when the shape was last used, and only the most recently used
    /// <see cref="MaxRemembered"/> are kept.  Losing the cache, or a file in it, only loses the choices.
    /// </summary>
    internal sealed class GridShapeStore<T>(string folderName, string description) where T : class
    {
        public const int MaxRemembered = 100;

        private const string Extension = ".json";

        // Enums by name, so a value added to one later doesn't change what's been saved.  Numbers are read too.
        private static readonly JsonSerializerSettings Settings = new()
        {
            Formatting = Formatting.Indented,
            Converters = { new StringEnumConverter() }
        };

        /// <summary>Where the files are kept.  Settable so tests can use a folder of their own.</summary>
        public string Folder { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DBADash", folderName);

        /// <summary>
        /// What identifies a result set's shape: each column's name and type, in order.  The SQL type where the SSMS
        /// extension recorded it - nvarchar(50) and nvarchar(max) are told apart - otherwise the .NET type.  Hashed, as
        /// a result set can have a lot of columns and this names a file.  Leaves out the column for what couldn't be read of a
        /// JSON file, as it comes and goes while the file is being written to.
        /// </summary>
        public static string Signature(DataTable table)
        {
            var shape = string.Join("\n", table.Columns.Cast<DataColumn>()
                .Where(c => c.ColumnName != JsonRecords.UnreadableColumnName)
                .Select(c => c.ColumnName + "\t" + (c.ExtendedProperties["SqlType"] as string ?? c.DataType.FullName)));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(shape)));
        }

        private string PathFor(DataTable table) => Path.Combine(Folder, Signature(table) + Extension);

        /// <summary>What's remembered for result sets shaped like <paramref name="table"/>, or null.</summary>
        public T Recall(DataTable table)
        {
            var path = PathFor(table);
            try
            {
                if (!File.Exists(path)) return null;

                var value = JsonConvert.DeserializeObject<T>(File.ReadAllText(path), Settings);

                // Used now, so it's the last to be pruned.
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return value;
            }
            catch (Exception ex)
            {
                // A file that can't be read loses what was remembered, not the grid.
                Log.Warning(ex, "Unable to read the remembered {Description} from {Path}", description, path);
                return null;
            }
        }

        /// <summary>Remember <paramref name="value"/> for result sets shaped like <paramref name="table"/>.</summary>
        public void Remember(DataTable table, T value)
        {
            var path = PathFor(table);
            try
            {
                Directory.CreateDirectory(Folder);

                // Written to a name of its own and moved into place, so a crash part way through can't leave half a
                // file, and two copies of the app saving the same grid don't write into each other's temporary file.
                var temp = Path.Combine(Folder, $"{Path.GetFileNameWithoutExtension(path)}.{Guid.NewGuid():N}.tmp");
                File.WriteAllText(temp, JsonConvert.SerializeObject(value, Settings));
                File.Move(temp, path, overwrite: true);

                Prune();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to save the remembered {Description} to {Path}", description, path);
            }
        }

        /// <summary>Forget what's remembered for result sets shaped like <paramref name="table"/>, if anything.</summary>
        public void Forget(DataTable table)
        {
            var path = PathFor(table);
            try
            {
                // Checked first, as File.Delete throws where the folder isn't there either.
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to forget the remembered {Description} at {Path}", description, path);
            }
        }

        /// <summary>
        /// Delete all but the most recently used <see cref="MaxRemembered"/> shapes, and any temporary file a save that
        /// crashed part way through left behind.
        /// </summary>
        private void Prune()
        {
            var folder = new DirectoryInfo(Folder);
            var stale = folder.GetFiles("*" + Extension)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxRemembered)
                // An hour old, so it isn't one another copy of the app is writing now.
                .Concat(folder.GetFiles("*.tmp").Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)));
            foreach (var file in stale)
            {
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use by another copy of the app - it goes next time.
                }
            }
        }
    }
}
