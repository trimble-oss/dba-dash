#nullable enable
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace DBADash
{
    /// <summary>
    /// The passwords security check 68 (No common passwords) tries against SQL logins.  The SecurityConfig collection compares them with the
    /// password hashes on the instance (PWDCOMPARE, which needs CONTROL SERVER) and returns only whether each login matched - never which password.
    /// The list isn't logged.
    ///
    /// <para>The built-in list (WeakPasswordsDefault.txt) is tried as written.  Variants are generated for a few stems - seasons, months and words like
    /// password and welcome - and for the words in <see cref="FileName"/>: each as written, in lower case and capitalised, with each of
    /// <see cref="Suffixes"/> (123, !, the year...).  The collection also tries each login's name with the same suffixes.</para>
    ///
    /// <para><see cref="FileName"/> in the service folder adds to the built-in list - one password per line, # for comments.  With a line #replace it
    /// replaces the built-in words and stems instead (login name variants are still tried).  Up to <see cref="MaxPasswords"/> are tried, custom
    /// words first: each one costs a hash comparison per SQL login.</para>
    /// </summary>
    public static class WeakPasswords
    {
        public const string FileName = "WeakPasswords.txt";
        public const int MaxPasswords = 10000;
        private const int MaxLength = 128; // PWDCOMPARE's clear text password is a sysname
        private const string DefaultResource = "DBADash.WeakPasswordsDefault.txt";
        private const string ReplaceDirective = "#replace";

        private static readonly string[] Stems =
        {
            "spring", "summer", "autumn", "fall", "winter",
            "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december",
            "password", "passw0rd", "p@ssw0rd", "welcome", "admin", "letmein", "changeme", "qwerty", "sql", "sqlserver", "database", "test"
        };

        public static string FilePath => Path.Combine(AppContext.BaseDirectory, FileName);

        /// <summary>Suffixes for the generated variants: common numbers & symbols, then this year and the last two (2025, 2025!, @2025, 25).</summary>
        public static IReadOnlyList<string> Suffixes(int year)
        {
            var suffixes = new List<string> { "", "1", "12", "123", "1234", "12345", "!", "1!", "123!", "@123", "#1", "01" };
            for (var y = year; y > year - 3; y--)
            {
                suffixes.AddRange(new[] { $"{y}", $"{y}!", $"@{y}", $"{y % 100:00}" });
            }
            return suffixes;
        }

        /// <summary>The passwords to try, from the built-in list and <see cref="FileName"/> if it's in the service folder.</summary>
        public static IReadOnlyList<string> Load(DateTime today)
        {
            string? custom = null;
            try
            {
                if (File.Exists(FilePath))
                {
                    custom = File.ReadAllText(FilePath);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Unable to read {File}.  Using the built-in list of common passwords.", FilePath);
            }
            var passwords = Build(Utility.GetResourceString(DefaultResource), custom, today.Year);
            if (passwords.Count >= MaxPasswords)
            {
                Log.Warning("{File} with its variants has more than {Max} passwords.  Only the first {Max} are tried.", FilePath, MaxPasswords);
            }
            return passwords;
        }

        /// <summary>Custom words and their variants first, then the built-in list and the stems' variants unless the custom list has #replace.  No duplicates (case-sensitive).</summary>
        public static IReadOnlyList<string> Build(string builtIn, string? custom, int year)
        {
            var passwords = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var suffixes = Suffixes(year);

            void Add(string password)
            {
                if (passwords.Count < MaxPasswords && password.Length is > 0 and <= MaxLength && IsXmlText(password) && seen.Add(password))
                {
                    passwords.Add(password);
                }
            }

            var customWords = Words(custom).ToList();
            customWords.ForEach(Add);
            foreach (var word in customWords)
            {
                Variants(word, suffixes).ToList().ForEach(Add);
            }

            var replace = custom != null && Lines(custom).Any(line => line.Equals(ReplaceDirective, StringComparison.OrdinalIgnoreCase));
            if (!replace)
            {
                Words(builtIn).ToList().ForEach(Add);
                foreach (var stem in Stems)
                {
                    Variants(stem, suffixes).ToList().ForEach(Add);
                }
            }
            return passwords;
        }

        /// <summary>The @WeakPasswords parameter of SQLSecurityConfig.sql: &lt;p&gt;&lt;w&gt;password&lt;/w&gt;...&lt;s&gt;suffix&lt;/s&gt;...&lt;/p&gt;.  The suffixes are for the login name variants.</summary>
        public static string ToXml(IEnumerable<string> passwords, IEnumerable<string> suffixes) =>
            new XElement("p",
                passwords.Select(p => new XElement("w", p)),
                suffixes.Where(s => s.Length > 0).Select(s => new XElement("s", s))
            ).ToString(SaveOptions.DisableFormatting);

        /// <summary>The word as written, in lower case and capitalised, with each suffix.</summary>
        private static IEnumerable<string> Variants(string word, IReadOnlyList<string> suffixes)
        {
            var forms = new[] { word, word.ToLowerInvariant(), char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant() }.Distinct(StringComparer.Ordinal);
            return forms.SelectMany(form => suffixes.Select(suffix => form + suffix));
        }

        private static IEnumerable<string> Lines(string? text) =>
            (text ?? "").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0);

        private static IEnumerable<string> Words(string? text) => Lines(text).Where(line => !line.StartsWith('#'));

        /// <summary>Characters that can't be sent in XML (control characters) can't be in a password typed at a login prompt either.</summary>
        private static bool IsXmlText(string password)
        {
            try
            {
                XmlConvert.VerifyXmlChars(password);
                return true;
            }
            catch (XmlException)
            {
                return false;
            }
        }
    }
}
