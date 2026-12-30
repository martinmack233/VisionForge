using System.Text.RegularExpressions;
using VisionPlatform.AI.Inspection;
using VisionPlatform.Editor.Core.Catalog;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.AI;

/// <summary>Display only the fixed fields produced by ReplayEvidence. Retain node IDs,
/// camera identifiers, coordinate-space names, box labels and exported evidence verbatim.</summary>
internal static class ReplayDisplay
{
    internal static string Kind(NodeAuthoringCatalog catalog, string typeId)
    {
        if (typeId == "BlobDetection") return UiText.Current["AiLocDemoBlobs"];
        if (typeId == "BlobFilter") return UiText.Current["AiLocDemoFilter"];
        if (UiText.Current.Language == "en-US") return UiText.EnglishLabel(typeId);
        return NodeLabels.DefaultName(catalog, typeId) ?? typeId;
    }

    private static readonly Regex Fields = new(
        @"(?<!\S)(?<field>T|dark|width|height|ratio|circularity|area|in|outside|sort|max|conf|iou|classes|size|post-NMS|tiles|BlobCount|BlobResults|FilteredBlobs|IsOk|Count)(?==| \[)",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    internal static string Evidence(ReplayStep step, bool example = false)
    {
        string Field(string part)
        {
            if (part.StartsWith("Image ", StringComparison.Ordinal) || part.StartsWith("Mask ", StringComparison.Ordinal) ||
                part.StartsWith("FilteredMask ", StringComparison.Ordinal))
            {
                var first = part.IndexOf(' ');
                var metadata = part[first..];
                if (example)
                    metadata = metadata.Replace(" Mono8 @ image ", $" {UiText.Current["AiLocDemoPixel"]} @ {UiText.Current["AiLocDemoSpace"]} ");
                return AiDisplay.Token(part[..first]) + metadata;
            }
            if (!Fields.IsMatch(part)) return AiDisplay.Token(UiText.Message(part));
            return Fields.Replace(part, match => AiDisplay.Token(match.Value))
                .Replace("=True", "=" + AiDisplay.Token("True"))
                .Replace("=False", "=" + AiDisplay.Token("False"))
                .Replace("accepted range", UiText.Current["AiLocRange"])
                .Replace("2147483647]", "∞]");
        }
        var parts = step.Evidence.Split(" · ");
        if (step.Kind is "CameraInput" or "ImageInput" or "VirtualCamera")
            return UiText.Current["InspectFrozen"] + " · " + Field(parts.FirstOrDefault(v => v.StartsWith("Image ", StringComparison.Ordinal)) ?? "");
        if (step.Kind == "BlobFilter") parts = parts.TakeWhile(v => !v.StartsWith("FilteredMask ", StringComparison.Ordinal)).ToArray();
        return string.Join(" · ", parts.Select(Field));
    }

    internal static string Excluded(NodeAuthoringCatalog catalog, string text)
    {
        var position = text.LastIndexOf(" · ", StringComparison.Ordinal);
        return position < 0 ? text : text[..(position + 3)] + Kind(catalog, text[(position + 3)..]);
    }
}
