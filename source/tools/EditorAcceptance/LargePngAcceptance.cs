using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VisionPlatform.Contracts.Geometry;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Contracts.Matching;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Core.Workspace;
using VisionPlatform.Editor.Wpf;
using VisionPlatform.Editor.Wpf.Imaging;
using VisionPlatform.Plugins.Builtin;

namespace EditorAcceptance;

internal static partial class Program
{
    private sealed record LargePngReference(int[] Roi, string Sha256, byte BottomRight, int[] Texture);

    private static async Task VerifyLargePngAsync(string sampleDirectory, string evidence, string referenceFile)
    {
        Directory.CreateDirectory(evidence);
        var reference = JsonSerializer.Deserialize<LargePngReference>(File.ReadAllText(referenceFile),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var samples = new[] { "1416.png", "1328.png", "1330.png", "1421.png", "1427.png", "1431.png" };
        var originalVersions = samples.ToDictionary(name => name, name => ImageFileVersion.Read(Path.Combine(sampleDirectory, name)));
        var roi = new RectRoi(reference.Roi[0], reference.Roi[1], reference.Roi[2] - reference.Roi[0], reference.Roi[3] - reference.Roi[1]);
        var texture = new RectRoi(reference.Texture[0], reference.Texture[1], reference.Texture[2], reference.Texture[3]);
        var sourceBytes = FrameHandle.ActiveBytes;
        using var session = new EditorSession();
        var window = new MainWindow(session, Path.Combine(evidence, "state")) { Width = 1460, Height = 1000 };
        window.Show();
        await window.WorkspaceReady;
        window.Navigate(WorkspacePage.Editor);
        var viewport = (ImageViewportControl)window.FindName("Viewport");
        using var process = Process.GetCurrentProcess();
        long peakPrivate = 0, peakImageBytes = 0;
        var ticks = 0;
        var lastTick = Stopwatch.GetTimestamp();
        var maxTickGap = 0d;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) =>
        {
            process.Refresh();
            peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
            peakImageBytes = Math.Max(peakImageBytes, FrameHandle.ActiveBytes - sourceBytes);
            maxTickGap = Math.Max(maxTickGap, Stopwatch.GetElapsedTime(lastTick).TotalMilliseconds);
            lastTick = Stopwatch.GetTimestamp();
            ticks++;
        };
        timer.Start();

        try
        {
            await session.NewAsync();
            session.AddNode("ImageInput", 50, 60);
            var input = session.SelectedNode!;
            var results = new List<object>();
            foreach (var name in samples)
            {
                var elapsed = await PickAndWait(name);
                process.Refresh();
                results.Add(new { File = name, FirstVisiblePreviewMilliseconds = elapsed,
                    PrivateBytesAfterPreview = process.PrivateMemorySize64, LiveFrameBytes = FrameHandle.ActiveBytes - sourceBytes });
                if (name == "1416.png")
                    SaveWindow(window, Path.Combine(evidence, "01-full-image.png"));
            }

            var beforeCancel = ticks;
            var cancel = Pick("1416.png");
            await WaitForLoad("1416.png");
            Check(!cancel.IsCompleted && session.IsBusy, "Cancellation did not occur during decode.");
            session.Cancel();
            await cancel;
            await viewport.DrainAsync();
            Check(ticks > beforeCancel && session.StatusMessage.Contains("已取消") &&
                session.DisplayImage is null && FrameHandle.ActiveBytes == sourceBytes &&
                input.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)!.Path.EndsWith("1431.png", StringComparison.Ordinal),
                "Cancellation left a stale image, pending allocation, or changed the formal filename.");

            var first = Pick("1421.png");
            await WaitForLoad("1421.png");
            var second = Pick("1427.png");
            var last = Pick("1416.png");
            await Task.WhenAll(first, second, last);
            await viewport.WaitForDisplayAsync();
            await viewport.DrainAsync();
            Check(input.Parameters.Deserialize<ImageInputParameters>(JsonDefaults.Options)!.Path.EndsWith("1416.png", StringComparison.Ordinal) &&
                FrameHandle.ActiveBytes - sourceBytes == 16384L * 45000, "Rapid selection retained stale or additional full frames.");
            var frameId = session.DisplayImage!.FrameId;

            var project = Path.Combine(evidence, "positioning.json");
            await session.SaveAsync(project);
            session.AddNode("CropImage", 325, 60);
            var crop = session.SelectedNode!;
            Check(session.TryConnect(input.Outputs.Single(p => p.Name == "Image"), crop.Inputs.Single(p => p.Name == "Image"), out var reason), reason ?? "Cannot connect crop.");
            session.UpdateRoi(roi.ToRotated());
            session.BindRoiToSelectedNode();

            session.AddNode("TemplateMatching", 325, 270);
            var matcher = session.SelectedNode!;
            Check(session.TryConnect(input.Outputs.Single(p => p.Name == "Image"), matcher.Inputs.Single(p => p.Name == "Image"), out reason), reason ?? "Cannot connect matcher.");
            session.CommitParameters(matcher, JsonDefaults.Element(new TemplateMatchingParameters
            {
                Options = new() { MinimumScore = .9, AngleMinDegrees = 0, AngleMaxDegrees = 0, ScaleMin = 1, ScaleMax = 1, CoarseScale = 1 }
            }));
            session.UpdateRoi(texture.ToRotated());
            await session.TeachTemplateAsync();

            // Run the unrestricted search once to verify its actionable guard, then bind a local search ROI.
            await session.RunAsync();
            Check(!Match().Success && Match().FailureReason!.Contains("16384×45000") && Match().FailureReason!.Contains("ROI"),
                "Whole-image template budget did not report its dimensions and ROI.");
            var search = new RectRoi(texture.X - 40, texture.Y - 40, texture.Width + 80, texture.Height + 80);
            session.UpdateRoi(search.ToRotated());
            session.BindRoiToSelectedNode();
            await session.RunAsync();
            var match = Match();
            Check(match.Success && Math.Abs(match.CenterX - (texture.X + (texture.Width - 1) / 2)) < 2 &&
                Math.Abs(match.CenterY - (texture.Y + (texture.Height - 1) / 2)) < 2, "Template match landed outside the independently chosen patch.");
            var values = session.CurrentOutputs[input.NodeId];
            Check((int)values["Width"] == 16384 && (int)values["Height"] == 45000 &&
                (PixelFormat)values["PixelFormat"] == PixelFormat.Mono8 &&
                ((ImageFrame)values["Image"]).FrameId == frameId, "Runtime did not report the original decoded source.");

            var cropped = (ImageFrame)session.CurrentOutputs[crop.NodeId]["CroppedImage"];
            using (var lease = cropped.Lease())
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                Check(cropped.Width == roi.Width && cropped.Height == roi.Height && cropped.PixelFormat == PixelFormat.Mono8, "Unexpected crop dimensions or format.");
                for (var y = 0; y < cropped.Height; y++) hash.AppendData(lease.GetRowSpan(y));
                Check(Convert.ToHexStringLower(hash.GetHashAndReset()) == reference.Sha256, "Crop pixels differ from the independent decoder.");
            }

            session.BrowseResult(input);
            Check(session.ResultPreview?.Status == ResultPreviewStatus.Ready, "Full image was evicted by the result cache.");
            session.BrowseResult(crop);
            Check(session.ResultPreview?.Status == ResultPreviewStatus.Ready && session.DisplayImage?.Width == roi.Width,
                "ROI result was evicted by the result cache.");
            session.BrowseResult(matcher, "MatchResult");
            Check(session.ResultPreview?.Status == ResultPreviewStatus.Ready && session.DisplayImage?.Width == 16384 &&
                session.Overlays.Any(o => o.Kind == OverlayKind.Match && o.Region.CenterY > 32767), "Match was not overlaid on the original source.");

            ((Button)window.FindName("MaximizeImageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            viewport.ShowOneToOne();
            var bottomRight = viewport.ImageToScreen(new(16384, 45000));
            viewport.ViewTransform.Pan(viewport.ViewportWidth - 20 - bottomRight.X, viewport.ViewportHeight - 20 - bottomRight.Y);
            await viewport.WaitForDisplayAsync();
            Check(viewport.IsNativeResolutionReady, "Level-zero tiles were not ready at 1:1.");
            var tile = viewport.VisibleTiles.Single(t => t.Region.X <= 16383 && t.Region.X + t.Region.Width > 16383 &&
                t.Region.Y <= 44999 && t.Region.Y + t.Region.Height > 44999);
            var pixel = new byte[1];
            tile.Preview.Bitmap.CopyPixels(new Int32Rect(16383 - (int)tile.Region.X, 44999 - (int)tile.Region.Y, 1, 1), pixel, 1, 0);
            Check(pixel[0] == reference.BottomRight, "Right-bottom native tile pixel differs from the independent decoder.");
            var inverse = viewport.ScreenToImage(viewport.ImageToScreen(new(16383, 44999)));
            Check(Math.Abs(inverse.X - 16383) < 1e-6 && Math.Abs(inverse.Y - 44999) < 1e-6, "Viewport truncated the bottom-right coordinate.");
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            SaveWindow(window, Path.Combine(evidence, "02-native-bottom-match.png"));

            session.ReturnToEditing();
            session.SelectedNode = input;
            session.UpdateRoi(roi.ToRotated());
            viewport.ShowOneToOne();
            bottomRight = viewport.ImageToScreen(new(16384, 45000));
            viewport.ViewTransform.Pan(viewport.ViewportWidth - 20 - bottomRight.X, viewport.ViewportHeight - 20 - bottomRight.Y);
            await viewport.WaitForDisplayAsync();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            SaveWindow(window, Path.Combine(evidence, "03-bottom-roi.png"));

            window.Width = 820; window.Height = 520;
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            ((Button)window.FindName("ToggleInspectorButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((Button)window.FindName("CompactImageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            viewport.FocusRegion(new RotatedRectRoi(16140, 44720, 680, 560));
            await viewport.WaitForDisplayAsync();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Check(((FrameworkElement)window.FindName("CompactSplitButton")).IsVisible && viewport.ViewportHeight > 100 &&
                session.EditedRoi == roi.ToRotated(), "The compact view lost its split entry or original ROI.");
            SaveWindow(window, Path.Combine(evidence, "04-compact-bottom-roi.png"));
            ((Button)window.FindName("CompactSplitButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Check(((FrameworkElement)window.FindName("FlowPane")).IsVisible && ((FrameworkElement)window.FindName("ImagePane")).IsVisible,
                "Compact workspace could not restore split view.");
            SaveWindow(window, Path.Combine(evidence, "05-compact-split.png"));
            window.Width = 1460; window.Height = 1000;

            await session.SaveAsync(project);
            var reopen = Stopwatch.StartNew();
            await session.OpenAsync(project);
            viewport.FitToWindow();
            await viewport.WaitForPreviewAsync();
            var reopenMs = reopen.Elapsed.TotalMilliseconds;
            Check(session.DisplayImage is { Width: 16384, Height: 45000, PixelFormat: PixelFormat.Mono8 }, "Reopened project lost the large source.");
            await session.RunAsync();
            Check(Match().Success && Math.Abs(Match().CenterY - match.CenterY) < 1e-6, "Reopened project returned a different match.");

            var lowerBudget = JsonDefaults.Element(new ImageInputParameters { Path = originalVersions["1416.png"].Path, MaximumPixels = 99_000_000 });
            try
            {
                await session.SelectImageFileAsync(session.Nodes.Single(n => n.TypeId == "ImageInput"), lowerBudget);
                throw new InvalidOperationException("A lower custom decode budget was ignored.");
            }
            catch (InvalidDataException ex) { Check(ex.Message.Contains("99000000"), "Incorrect lower budget diagnostic."); }

            await session.NewAsync();
            var importWatch = Stopwatch.StartNew();
            await session.ImportImageAsync(originalVersions["1416.png"].Path);
            viewport.FitToWindow();
            await viewport.WaitForPreviewAsync();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
            Check(session.DisplayImage is { Width: 16384, Height: 45000, PixelFormat: PixelFormat.Mono8 },
                "The toolbar import path changed the source size or format.");
            var toolbarImportMs = importWatch.Elapsed.TotalMilliseconds;

            var small = Path.Combine(evidence, "small.png");
            using (var builder = new ImageFrameBuilder(16, 12, PixelFormat.Mono8))
            {
                builder.GetRowSpan(11)[15] = 91;
                using var image = builder.Build();
                using var stream = File.Create(small);
                VisionPlatform.Imaging.ImageFile.Save(image, stream, ".png");
            }
            await session.NewAsync();
            await session.ImportImageAsync(small);
            viewport.FitToWindow();
            await viewport.WaitForPreviewAsync();
            Check(session.DisplayImage is { Width: 16, Height: 12, PixelFormat: PixelFormat.Mono8 }, "Ordinary PNG regression.");
            using (var lease = session.DisplayImage!.Lease()) Check(lease.GetRowSpan(11)[15] == 91, "Small PNG pixel changed.");

            foreach (var original in originalVersions.Values) Check(original == ImageFileVersion.Read(original.Path), "An original sample changed.");
            var retained = new { Timings = results, ReopenFirstVisibleMilliseconds = reopenMs, ToolbarImportFirstVisibleMilliseconds = toolbarImportMs,
                Roi = roi, reference.Sha256, Match = match,
                BottomRight = new { X = 16383, Y = 44999, Value = pixel[0] }, CancelPassed = true, RapidSwitchPassed = true,
                LowBudgetPassed = true, SmallPngPassed = true, DispatcherTicks = ticks, MaximumDispatcherGapMilliseconds = maxTickGap,
                PeakPrivateBytes = peakPrivate, PeakLiveImageBytes = peakImageBytes, Memory = ProcessMemory() };
            await window.CloseEditorAsync(true);
            Check(FrameHandle.ActiveBytes == sourceBytes, "Closing the editor retained image buffers.");
            var report = JsonSerializer.Serialize(retained, JsonDefaults.Options);
            File.WriteAllText(Path.Combine(evidence, "summary.json"), report);
            System.Console.WriteLine(report);

            TemplateMatchResult Match() => (TemplateMatchResult)session.CurrentOutputs[matcher.NodeId]["MatchResult"];
            Task Pick(string name) => session.SelectImageFileAsync(input, JsonDefaults.Element(new ImageInputParameters { Path = originalVersions[name].Path }));
            async Task WaitForLoad(string name)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!session.IsBusy || !session.StatusMessage.Contains(name, StringComparison.Ordinal))
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, timeout.Token);
                }
            }
            async Task<double> PickAndWait(string name)
            {
                viewport.FitToWindow();
                var watch = Stopwatch.StartNew();
                await Pick(name);
                await viewport.WaitForPreviewAsync();
                await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Render);
                Check(session.DisplayImage is { Width: 16384, Height: 45000, PixelFormat: PixelFormat.Mono8 } &&
                    viewport.PreviewWidth > 0 && viewport.PreviewBytes <= viewport.MaxPreviewBytes, name + " did not present a valid bounded preview.");
                return watch.Elapsed.TotalMilliseconds;
            }
        }
        finally { timer.Stop(); }
    }
}
