using DBADashSharedGUI;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;

namespace DBADash.Viewers.GUI.Test
{
    /// <summary>Long column and picker descriptions are word wrapped for their tooltips - see WrapToolTip.</summary>
    [TestClass]
    public class WrapToolTipTests
    {
        private static string[] Lines(string text) => text.Split(Environment.NewLine);

        [TestMethod]
        public void ShortTextAndNullAreLeftAlone()
        {
            Assert.IsNull(((string)null).WrapToolTip());
            Assert.AreEqual(string.Empty, string.Empty.WrapToolTip());
            Assert.AreEqual("Distinct plan shapes.", "Distinct plan shapes.".WrapToolTip());
        }

        [TestMethod]
        public void LongTextIsWrappedBetweenWordsWithinTheLimit()
        {
            var text = string.Join(" ", Enumerable.Repeat("word", 100));

            var lines = Lines(text.WrapToolTip(30));

            Assert.IsTrue(lines.Length > 1);
            Assert.IsTrue(lines.All(l => l.Length <= 30), string.Join("|", lines));
            Assert.IsTrue(lines.All(l => l.Split(' ').All(w => w == "word")), "No word is split");
            Assert.AreEqual(text, string.Join(" ", lines), "Nothing but the spaces at the breaks is changed");
        }

        [TestMethod]
        public void SentenceSpacingIsKeptWithinALineAndDroppedAtABreak()
        {
            var wrapped = "One sentence here.  Another sentence that follows it.".WrapToolTip(20);

            Assert.AreEqual(string.Join(Environment.NewLine, "One sentence here.", "Another sentence", "that follows it."), wrapped);
            Assert.AreEqual("A.  B.", "A.  B.".WrapToolTip(20), "Within the limit: unchanged");
        }

        [TestMethod]
        public void ExistingLineBreaksAreKept()
        {
            var wrapped = "First line\nSecond line that is quite a lot longer than the limit".WrapToolTip(25);

            var lines = Lines(wrapped);
            Assert.AreEqual("First line", lines[0]);
            Assert.IsTrue(lines.Skip(1).All(l => l.Length <= 25));
            Assert.IsFalse(wrapped.Replace(Environment.NewLine, "").Contains('\n'), "Line breaks are normalised");
        }

        [TestMethod]
        public void AWordLongerThanTheLimitGetsALineOfItsOwn()
        {
            var url = "https://dbadash.com/docs/help/query-stats/a-very-long-page-name";

            var lines = Lines($"See {url} for more".WrapToolTip(20));

            CollectionAssert.AreEqual(new[] { "See", url, "for more" }, lines);
        }
    }
}
