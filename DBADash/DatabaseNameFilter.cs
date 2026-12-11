#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DBADash
{
    /// <summary>
    /// A comma separated list of database names to include, where * matches any characters and a leading - excludes:
    /// "db1,db2" is those two, "*,-db1" every database but db1, "Sales*" every database whose name starts Sales.  % matches
    /// any characters too, as it does in the table size collection's filter, which is checked with LIKE - but _ is just a
    /// character, not LIKE's any one character.  Names are compared case insensitively.  A list with no includes - empty,
    /// null, or only exclusions - includes every database.
    ///
    /// <para>The format the table size collection takes (<see cref="DBADashSource.TableSizeDatabases"/>), checked in the
    /// service rather than on the monitored instance: the table size collection does it with STRING_SPLIT, which needs the
    /// connection's database at compatibility level 130, and a filter checked here needs nothing of the instance.</para>
    /// </summary>
    public sealed class DatabaseNameFilter
    {
        public const string AllDatabases = "*";

        private readonly IReadOnlyList<Regex> includes;
        private readonly IReadOnlyList<Regex> excludes;

        private readonly bool includesAll;

        private DatabaseNameFilter(IReadOnlyList<Regex> includes, IReadOnlyList<Regex> excludes, bool includesAll)
        {
            this.includes = includes;
            this.excludes = excludes;
            this.includesAll = includesAll;
        }

        /// <summary>True when every database matches: nothing to filter.</summary>
        public bool IsAll => excludes.Count == 0 && includesAll;

        public static DatabaseNameFilter Parse(string? filter)
        {
            var includes = new List<Regex>();
            var excludes = new List<Regex>();
            var hasAllInclude = false;
            foreach (var part in (filter ?? string.Empty).Split(','))
            {
                var text = part.Trim();
                var isExclude = text.StartsWith('-');
                if (isExclude) text = text[1..].Trim();
                if (text.Length == 0) continue; // A blank include is all databases, which no includes already means.  A blank exclude excludes nothing.
                if (!isExclude && text.Trim(Wildcards).Length == 0) hasAllInclude = true;
                (isExclude ? excludes : includes).Add(ToRegex(text));
            }
            return new DatabaseNameFilter(includes, excludes, includes.Count == 0 || hasAllInclude);
        }

        public bool IsMatch(string? databaseName)
        {
            if (databaseName == null) return false;
            return (includes.Count == 0 || includes.Any(r => r.IsMatch(databaseName)))
                   && !excludes.Any(r => r.IsMatch(databaseName));
        }

        private static readonly char[] Wildcards = { '*', '%' };

        private static Regex ToRegex(string pattern) =>
            new("^" + string.Join(".*", pattern.Split(Wildcards).Select(Regex.Escape)) + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }
}
