using System.Linq;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace XFiles.Tests
{
    [TestClass]
    public class BladeThemeTests
    {
        [TestMethod]
        public void ListViewItemPresentersAreTemplateRoots()
        {
            using var source = typeof(BladeThemeTests).Assembly.GetManifestResourceStream("BladeTheme.xaml");
            var theme = XDocument.Load(source);
            XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var presenters = theme.Descendants(xaml + "ListViewItemPresenter").ToArray();
            Assert.IsTrue(presenters.Length > 0);
            foreach (var presenter in presenters)
                Assert.AreEqual(xaml + "ControlTemplate", presenter.Parent.Name,
                    "UWP rejects a presenter nested under another element at runtime.");
        }
    }
}
