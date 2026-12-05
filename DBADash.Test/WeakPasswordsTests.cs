using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;
using System.Xml.Linq;

namespace DBADash.Test
{
    /// <summary>The list of common passwords security check 68 tries: the built-in list, generated variants and WeakPasswords.txt (append or #replace).</summary>
    [TestClass]
    public class WeakPasswordsTests
    {
        private const string BuiltIn = "# comment\npassword\nWelcome123!\n";

        [TestMethod]
        public void BuiltInListAndStemVariants()
        {
            var passwords = WeakPasswords.Build(BuiltIn, null, 2026);
            CollectionAssert.Contains(passwords.ToList(), "password");
            CollectionAssert.Contains(passwords.ToList(), "Welcome123!");
            CollectionAssert.Contains(passwords.ToList(), "Summer2026!", "Season, capitalised, with the year");
            CollectionAssert.Contains(passwords.ToList(), "january24", "Month with the year two years ago, 2 digits");
            CollectionAssert.DoesNotContain(passwords.ToList(), "Summer2023", "Only this year and the last two");
            CollectionAssert.DoesNotContain(passwords.ToList(), "# comment");
            Assert.AreEqual(passwords.Count, passwords.Distinct().Count(), "No duplicates");
            Assert.IsTrue(passwords.Count < 3000, $"Each one is a hash comparison per login: {passwords.Count}");
        }

        [TestMethod]
        public void CustomWordsAreAddedWithVariants()
        {
            var passwords = WeakPasswords.Build(BuiltIn, "Contoso\r\n  # a comment\r\n\r\nFabrikam!\r\n", 2026).ToList();
            Assert.AreEqual("Contoso", passwords[0], "Custom words first, so they're kept if the list is too long");
            CollectionAssert.Contains(passwords, "Fabrikam!");
            CollectionAssert.Contains(passwords, "contoso123");
            CollectionAssert.Contains(passwords, "Contoso2026!");
            CollectionAssert.Contains(passwords, "Contoso@123");
            CollectionAssert.Contains(passwords, "password", "Appended to the built-in list");
            CollectionAssert.DoesNotContain(passwords, "# a comment");
        }

        [TestMethod]
        public void ReplaceDropsTheBuiltInList()
        {
            var passwords = WeakPasswords.Build(BuiltIn, "#Replace\nContoso\n", 2026).ToList();
            CollectionAssert.Contains(passwords, "Contoso123");
            CollectionAssert.DoesNotContain(passwords, "password");
            CollectionAssert.DoesNotContain(passwords, "Summer2026!");
        }

        [TestMethod]
        public void PasswordsAreCaseSensitive()
        {
            var passwords = WeakPasswords.Build("password\nPassword\nPASSWORD\n", "#replace", 2026);
            Assert.AreEqual(0, passwords.Count, "Replaced");
            passwords = WeakPasswords.Build("password\nPassword\nPASSWORD\npassword\n", null, 2026);
            Assert.AreEqual(1, passwords.Count(p => p == "password"));
            Assert.AreEqual(1, passwords.Count(p => p == "PASSWORD"));
        }

        [TestMethod]
        public void ListIsCapped()
        {
            var custom = string.Join("\n", Enumerable.Range(0, 1000).Select(i => $"word{i}"));
            var passwords = WeakPasswords.Build(BuiltIn, custom, 2026);
            Assert.AreEqual(WeakPasswords.MaxPasswords, passwords.Count);
            Assert.AreEqual("word0", passwords[0]);
        }

        [TestMethod]
        public void UnusablePasswordsAreSkipped()
        {
            var passwords = WeakPasswords.Build("", "ok\nbad\u0001\n" + new string('x', 129) + "\n#replace", 2026);
            CollectionAssert.Contains(passwords.ToList(), "ok");
            Assert.IsFalse(passwords.Any(p => p.Contains('\u0001') || p.Length > 128));
        }

        [TestMethod]
        public void BuiltInListIsEmbedded()
        {
            var passwords = WeakPasswords.Load(new System.DateTime(2026, 6, 1));
            CollectionAssert.Contains(passwords.ToList(), "P@ssw0rd");
            CollectionAssert.Contains(passwords.ToList(), "sqlserver");
        }

        [TestMethod]
        public void XmlCarriesPasswordsAndSuffixes()
        {
            var xml = XElement.Parse(WeakPasswords.ToXml(new[] { "a<b&c", "Welcome1" }, WeakPasswords.Suffixes(2026)));
            CollectionAssert.AreEqual(new[] { "a<b&c", "Welcome1" }, xml.Elements("w").Select(e => e.Value).ToList());
            var suffixes = xml.Elements("s").Select(e => e.Value).ToList();
            CollectionAssert.Contains(suffixes, "123");
            CollectionAssert.Contains(suffixes, "2026!");
            CollectionAssert.DoesNotContain(suffixes, "", "The collection adds the name with no suffix itself");
        }
    }
}
