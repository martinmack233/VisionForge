using System.IO;
using System.Windows;
using System.Windows.Controls;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Deployment;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Plugins.Deployment;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public sealed class RecipeWindowTests
{
    private static RecipeWindow Open(ProjectDocument doc, string path, string root, string theme, int width)
    {
        var window = new RecipeWindow(doc,path,root)
        {
            WindowStartupLocation=WindowStartupLocation.Manual, Left=-20000, Top=-20000,
            Width=width, ShowInTaskbar=false
        };
        window.Resources.MergedDictionaries.Add(new()
        {
            Source = new Uri($"pack://application:,,,/VisionStudio;component/Themes/{theme}.xaml")
        });
        window.Show();
        window.UpdateLayout();
        return window;
    }

    [Theory]
    [InlineData("en-US","Dark",490,"Publish recipe")]
    [InlineData("zh-CN","LightBlue",635,"一键发布")]
    public void UnknownProjectNeverPublishesAndActionsFit(string language,string theme,int width,string title)
        => StationWindowTests.Sta(root =>
        {
            UiText.Current.SetLanguage(language);
            var window = Open(new(),Path.Combine(root,"new.json"),root,theme,width);
            try
            {
                Assert.Equal(title,window.Title);
                Assert.False(window.Publish.IsEnabled);
                Assert.False(window.Rollback.IsEnabled);
                Assert.True(window.Choose.IsEnabled);
                Assert.Equal(UiText.Current["RecipeBrowseHint"],window.Message.Text);
                foreach(var button in new[]{ window.Publish, window.Rollback, window.UndoPending, window.Choose })
                {
                    Assert.InRange(button.ActualWidth,20,window.ActualWidth);
                    var point = button.TranslatePoint(new Point(button.ActualWidth,button.ActualHeight),window);
                    Assert.InRange(point.X,1,window.ActualWidth);
                    Assert.InRange(point.Y,1,window.ActualHeight);
                }
            }
            finally { window.Close(); }
            return Task.CompletedTask;
        });

    private sealed class LocalKitTheoryAttribute : TheoryAttribute
    {
        public LocalKitTheoryAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VF_RECIPE_KIT"))) Skip="Requires local offline recipe fixtures.";
        }
    }

    [LocalKitTheory]
    [InlineData("VF-01","offline.project.json")]
    [InlineData("VF-02","panel.json")]
    public void OpenRunPublishAndRestoreOfflineDraft(string profile,string filename) => StationWindowTests.Sta(async root =>
    {
        string kit = Environment.GetEnvironmentVariable("VF_RECIPE_KIT")!;
        // Never run the UI test against the original kit. VF-02 verifies its runtime before committing.
        foreach (var group in new[]{"调试","后端"})
        {
            var origin = Path.Combine(kit,group,profile);
            foreach (var file in Directory.EnumerateFiles(origin,"*",SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(origin,file);
                var folder = relative.Split(Path.DirectorySeparatorChar)[0];
                if (folder is "VF-Publish" or "licenses") continue;
                if (folder == "Runtime" ? profile != RecipeChannel.Panel :
                    Path.GetExtension(file) is not (".json" or ".bmp" or ".png")) continue;
                var target = Path.Combine(root,group,profile,relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file,target);
            }
        }
        var path=Path.Combine(root,"调试",profile,filename);
        var channel = new RecipeChannel(RecipeWindow.Suggest(path)!);
        using var session = new EditorSession();
        await session.OpenAsync(path);
        await session.RunAsync();
        Assert.NotEmpty(session.Results);
        Assert.All(session.Results,row=>Assert.Equal("Success",row.Status));
        await session.SaveAsync(path);
        Assert.False(File.Exists(channel.StatePath));
        var window=Open(session.SnapshotProject(),path,root,"LightBlue",635);
        async Task Until(Func<bool> predicate)
        {
            for(int i=0;i<1800 && !predicate();i++) await Task.Delay(50);
            Assert.True(predicate(),window.Message.Text);
        }
        try
        {
            await Until(()=>window.Publish.IsEnabled || window.Choose.IsEnabled && window.Profile.Text.Length==0);
            Assert.True(window.Publish.IsEnabled,window.Message.Text);
            if (profile == RecipeChannel.Panel)
            {
                Assert.Equal(7,window.WaveRows.Children.Count);
                var low=(TextBox)((Panel)window.WaveRows.Children[2]).Children[1];
                low.Text="258";
                window.Publish.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Contains(UiText.Current["RecipeBadWave"],window.Message.Text);
                Assert.False(File.Exists(channel.StatePath));
                low.Text="160";
            }
            window.Publish.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>window.UndoPending.IsEnabled || window.Publish.IsEnabled);
            if (profile == RecipeChannel.Panel)
            {
                var state = channel.State();
                Assert.True(state.Pending == null && state.Active != "factory", window.Message.Text);
                Assert.Equal(160,channel.Load(state.Active).Recipe!.Value.GetProperty("waveforms")
                    .GetProperty("dim-white").GetProperty("minMeanV").GetInt32());
                Assert.True(window.Rollback.IsEnabled);
                Assert.Contains(state.Active[..12], window.Message.Text);
                window.Rollback.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else
            {
                Assert.True(window.UndoPending.IsEnabled,window.Message.Text);
                Assert.Equal("factory",channel.State().Active);
                Assert.NotNull(channel.State().Pending);
                window.UndoPending.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            await Until(()=>window.Publish.IsEnabled);
            Assert.Null(channel.State().Pending);
            Assert.Equal("factory",channel.State().Active);
        }
        finally { window.Close(); }
    });
}
