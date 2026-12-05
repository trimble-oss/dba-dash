using System;
using System.Collections.Generic;

namespace DBADash
{
    /// <summary>
    /// Compares strings with their runs of digits as numbers, so control IDs sort as people number them: 1.2 before 1.10, AC-2 before AC-10,
    /// A.5.9 before A.5.10.  The text between is compared ignoring case, and digits come before other characters.  Leading zeros don't change
    /// a number's value - 01 and 1 are only ordered by the zeros, and the strings by ordinal, when everything else is equal.
    /// </summary>
    public sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new();

        private NaturalStringComparer()
        {
        }

        public int Compare(string x, string y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            int i = 0, j = 0, zeros = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
                {
                    var xStart = i;
                    var yStart = j;
                    while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                    while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                    var xDigits = x.AsSpan(xStart, i - xStart).TrimStart('0');
                    var yDigits = y.AsSpan(yStart, j - yStart).TrimStart('0');
                    // Without leading zeros, the longer number is the larger, and numbers of the same length compare by their digits
                    var result = xDigits.Length != yDigits.Length ? xDigits.Length.CompareTo(yDigits.Length) : xDigits.SequenceCompareTo(yDigits);
                    if (result != 0) return result;
                    if (zeros == 0) zeros = (i - xStart).CompareTo(j - yStart);
                    continue;
                }

                var compared = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                if (compared != 0) return compared;
                i++;
                j++;
            }

            // One is the start of the other - the shorter first
            var remaining = (x.Length - i).CompareTo(y.Length - j);
            if (remaining != 0) return remaining;
            return zeros != 0 ? zeros : string.CompareOrdinal(x, y);
        }
    }
}
