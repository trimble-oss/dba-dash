using System.Collections.Generic;
using System.Text;

namespace DBADash
{
    public static class SqlObjectName
    {
        /// <summary>
        /// Splits a qualified name into its parts, counting back from the object name so that a one, two or three part
        /// name is handled the same way.  A dot inside [brackets] or "quotes" is part of the name rather than a separator,
        /// so [dbo].[usp.Get] is one schema and one object; the delimiters are removed, and ]] or "" inside them is read as
        /// one ] or ".
        /// </summary>
        public static (string DatabaseName, string SchemaName, string ObjectName) Split(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return (null, null, null);
            var parts = new List<string>();
            var part = new StringBuilder();
            char? closing = null; // The delimiter that ends the part being read, while inside one
            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (closing.HasValue)
                {
                    if (c != closing) part.Append(c);
                    else if (i + 1 < name.Length && name[i + 1] == closing) part.Append(name[++i]); // Escaped
                    else closing = null;
                }
                else if (c == '[') closing = ']';
                else if (c == '"') closing = '"';
                else if (c == '.')
                {
                    parts.Add(part.ToString());
                    part.Clear();
                }
                else part.Append(c);
            }
            parts.Add(part.ToString());

            string Part(int partsFromEnd)
            {
                var index = parts.Count - partsFromEnd;
                if (index < 0) return null;
                var value = parts[index].Trim();
                return value.Length == 0 ? null : value;
            }

            return (Part(3), Part(2), Part(1));
        }
    }
}
