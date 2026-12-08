using System;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Documents;
using DS4WinWPF.DS4Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DS4WindowsTests;

[TestClass]
public class ProfileEditorSearchHighlighterTests
{
    // Regression: the highlight adorner set IsHitTestVisible before its
    // visual collection existed. WPF walks the adorner's visual children on
    // that change, hit a null collection, and the unhandled exception closed
    // Thrum whenever a profile editor search result was opened.
    [TestMethod]
    public void HighlightingASearchResultDoesNotThrow()
    {
        RunOnStaThread(() =>
        {
            var target = new Button();
            var decorator = new AdornerDecorator { Child = target };
            var highlighter = new ProfileEditorSearchHighlighter();

            highlighter.Highlight(target);

            Adorner[] adorners =
                AdornerLayer.GetAdornerLayer(target).GetAdorners(target);
            Assert.IsNotNull(adorners);
            Assert.AreEqual(1, adorners.Length);
            Assert.IsFalse(adorners[0].IsHitTestVisible);

            highlighter.Clear();
            Assert.IsNull(AdornerLayer.GetAdornerLayer(target)
                .GetAdorners(target));
            GC.KeepAlive(decorator);
        });
    }

    private static void RunOnStaThread(Action body)
    {
        Exception failure = null;
        Thread thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(15)),
            "Search highlighter test did not finish.");
        if (failure != null)
        {
            Assert.Fail(failure.ToString());
        }
    }
}
