using System.Diagnostics;
using System.IO;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Plugins.Builtin;

namespace VisionPlatform.Editor.Wpf.Deployment;

internal static class DeliveryGuide
{
    internal static string Decision(IEditorSession session)
    {
        if (session.InvalidStationSettings) return UiText.Current["StationInvalidSettings"];
        var options = session.StationSettings?.Options;
        if (options is { DecisionId: null }) return UiText.Current["DeliverDataOnly"];
        var candidates = StationPolicy.DecisionNodes(session.SnapshotProject(), options?.InputId)
            .Where(n => options == null || n.NodeId == options.DecisionId).ToArray();
        if (candidates.Length == 0)
            return options == null ? UiText.Current["DeliverDataOnly"]
                : string.Format(UiText.Current["DeliverStale"], options.DecisionId);
        var names = string.Join(", ", candidates.Select(n => $"{n.Name} ({n.NodeId})"));
        return string.Format(UiText.Current[candidates.Length > 1 ? "DeliverAmbiguous" : "DeliverExpected"], names);
    }

    internal static void OpenTest(string directory, string launcher)
    {
        var executable = Path.Combine(directory, launcher);
        if (!File.Exists(executable) || (File.GetAttributes(executable) & FileAttributes.ReparsePoint) != 0)
            throw new IOException(UiText.Current["DeliverFileChanged"]);
        using var process = Process.Start(new ProcessStartInfo(executable)
            { WorkingDirectory = directory, UseShellExecute = false });
    }
}
