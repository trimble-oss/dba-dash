using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml;

namespace DBADashSharedGUI
{
    /// <summary>Helpers for showing and exporting values, shared by the GUI's grids and the reports the service sends</summary>
    public static class ValueExtensions
    {
        public static bool IsNumericType(this Type type)
        {
            return Type.GetTypeCode(type) switch
            {
                TypeCode.Byte => true,
                TypeCode.Decimal => true,
                TypeCode.Double => true,
                TypeCode.Int16 => true,
                TypeCode.Int32 => true,
                TypeCode.Int64 => true,
                TypeCode.SByte => true,
                TypeCode.Single => true,
                TypeCode.UInt16 => true,
                TypeCode.UInt32 => true,
                TypeCode.UInt64 => true,
                _ => false
            };
        }

        public static string StripInvalidXmlChars(this string text)
        {
            var validXml = new StringBuilder();
            foreach (var c in text.Where(XmlConvert.IsXmlChar))
            {
                validXml.Append(c);
            }

            return validXml.ToString();
        }

        public static object DBNullToNull(this object obj)
        {
            return obj == DBNull.Value ? null : obj;
        }

        /// <summary>
        /// A name Excel accepts for a sheet: none of : \ / ? * [ ], not starting or ending with an apostrophe, at most 31
        /// characters, and unique ignoring case.
        /// </summary>
        public static string ExcelSheetName(string name, int index, ISet<string> used)
        {
            const int maxLength = 31;
            name = new string((name ?? string.Empty).Select(c => ":\\/?*[]".Contains(c) ? '_' : c).ToArray());
            if (name.Length > maxLength) name = name[..maxLength];
            // Trimmed after truncating, which can leave an apostrophe at the end.
            name = name.Trim().Trim('\'');
            if (name.Length == 0) name = $"Sheet{index}";

            var unique = name;
            for (var i = 2; !used.Add(unique); i++)
            {
                var suffix = $" ({i})";
                unique = name[..Math.Min(name.Length, maxLength - suffix.Length)] + suffix;
            }

            return unique;
        }
    }
}
