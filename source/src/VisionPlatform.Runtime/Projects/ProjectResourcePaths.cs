using System.Text.Json;
using System.Text.Json.Nodes;
using VisionPlatform.Contracts.Nodes;

namespace VisionPlatform.Runtime.Projects;

/// <summary>Known project input references. Generated outputs and machine configuration stay outside this mapping.</summary>
public static class ProjectResourcePaths
{
    internal static (string Key, string Kind)? NodeResource(string nodeType) => nodeType switch
    {
        "FileRead" => ("Path", "DataFile"),
        "ImageInput" => ("Path", "Image"),
        "TemplateMatching" => ("TemplatePath", "Template"),
        "LoadColorCalibration" => ("Path", "ColorCalibration"),
        "LoadCameraCalibration" => ("Path", "CameraCalibration"),
        "LoadEyeToHandCalibration" => ("Path", "EyeToHandCalibration"),
        "LoadPlanarCalibration" => ("Path", "PlanarCalibration"),
        "LoadFrameRobotPose" => ("Path", "DataFile"),
        "YoloInference" => ("ModelPath", "Model"),
        "OCR" => ("DataPath", "OcrLanguage"),
        "VirtualCamera" => ("FolderPath", "VirtualFolder"),
        _ => null
    };

    public static bool HasConnectedImageInput(ProjectDocument document, NodeSpecification node) =>
        document.Connections.Any(edge => edge.TargetNodeId == node.NodeId && edge.TargetPort is "Image" or "FilePath");

    public static ProjectDocument Rebase(ProjectDocument document, string oldRoot, string newRoot, bool useAbsolutePaths = false)
    {
        oldRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldRoot));
        newRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newRoot));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!useAbsolutePaths && string.Equals(oldRoot, newRoot, comparison)) return document;
        static bool OutsideRoot(string relative) => relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);

        string Map(string value, bool restrictRelativePath = false)
        {
            if (string.IsNullOrWhiteSpace(value)) return value;
            var resolved = ProjectStore.ResolveResourcePath(oldRoot, value);
            if (restrictRelativePath && !Path.IsPathFullyQualified(value) &&
                (Path.IsPathRooted(value) || OutsideRoot(Path.GetRelativePath(oldRoot, resolved))))
                return value;
            var relative = Path.GetRelativePath(newRoot, resolved);
            // FileRead rejects paths that escape the project root. Keep the same validated source as an
            // explicit absolute reference when the new project root no longer contains the resource.
            return useAbsolutePaths || restrictRelativePath && OutsideRoot(relative) ? resolved : relative;
        }

        bool MapNode(string type, JsonObject parameters)
        {
            if (NodeResource(type) is { } field && parameters[field.Key] is JsonValue resource &&
                resource.TryGetValue<string>(out var path) && !string.IsNullOrWhiteSpace(path))
            {
                var mapped = Map(path, field.Kind == "DataFile");
                if (path == mapped) return false;
                parameters[field.Key] = mapped;
                return true;
            }
            if (type != "ForEach" || parameters["Body"]?["Nodes"] is not JsonArray children) return false;
            var changed = false;
            foreach (var child in children.OfType<JsonObject>())
                if (child["NodeTypeId"]?.GetValue<string>() is { } childType && child["Parameters"] is JsonObject childParameters)
                    changed |= MapNode(childType, childParameters);
            return changed;
        }

        return document with
        {
            Nodes = document.Nodes.Select(node =>
            {
                if ((NodeResource(node.NodeTypeId) is null && node.NodeTypeId != "ForEach") || node.Parameters.ValueKind != JsonValueKind.Object) return node;
                var parameters = JsonNode.Parse(node.Parameters.GetRawText(), new JsonNodeOptions { PropertyNameCaseInsensitive = true })!.AsObject();
                return MapNode(node.NodeTypeId, parameters) ? node with { Parameters = JsonDefaults.Element(parameters) } : node;
            }).ToList(),
            TemplateResources = document.TemplateResources.Select(resource => resource with { Path = Map(resource.Path) }).ToList()
        };
    }
}
