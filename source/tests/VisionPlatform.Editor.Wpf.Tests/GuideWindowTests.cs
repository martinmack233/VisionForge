using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Graph;
using VisionPlatform.Plugins.Samples;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class GuideWindowTests
{
    [Fact]
    public void CanvasDefersFitWhenTheTabHasWidthButNoHeight()
    {
        var extent = new Rect(50, 25, 360, 200);
        Assert.Null(GraphEditorView.FitArea(extent, new Size(800, 0)));
        Assert.Null(GraphEditorView.FitArea(extent, new Size(0, 500)));
        Assert.Null(GraphEditorView.FitArea(Rect.Empty, new Size(800, 500)));
        Assert.Null(GraphEditorView.FitArea(new Rect(0, 0, 10, double.PositiveInfinity), new Size(800, 500)));
        for (int i = 0; i < 1000; i++)
        {
            var restored = GraphEditorView.FitArea(extent, new Size(800, 11 + i));
            Assert.True(restored?.Contains(extent));
        }
    }

    [Theory]
    [InlineData("zh-CN", "新手助手", "计数暗目标")]
    [InlineData("en-US", "Quick guide", "Count dark")]
    public void PreviewWiringAndMeasuredParametersInSmallWindow(string language, string title, string button) =>
        StationWindowTests.Sta(async root =>
        {
            UiText.Current.SetLanguage(language);
            using var session = new EditorSession();
            DemoProjectFactory.CreateResources(root);
            await session.ImportImageAsync(System.IO.Path.Combine(root, "sample.png"));
            var guide = new WorkflowGuideWindow(session) { ShowActivated = false, ShowInTaskbar = false, Width = 560, Height = 460 };
            try
            {
                guide.Show();
                guide.UpdateLayout();
                Assert.Equal(title, guide.Title);
                var scroll = Descendants(guide).OfType<ScrollViewer>().First();
                Assert.True(scroll.ScrollableHeight > 0);
                Assert.Equal(0d, scroll.ScrollableWidth);
                var chosen = Assert.Single(Descendants(guide).OfType<Button>(), b => AutomationProperties.GetName(b) == button);
                chosen.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("canvas", guide.Request);
                Assert.Equal("BlobDetection", session.SelectedNode!.TypeId);
                Assert.Equal(session.Nodes.Count - 1, session.Connections.Count);
                session.Undo();
                Assert.Single(session.Nodes);
            }
            finally { guide.Close(); }
        });

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
