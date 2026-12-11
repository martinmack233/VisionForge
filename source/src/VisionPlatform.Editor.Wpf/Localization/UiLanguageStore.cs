using System.IO;
using VisionPlatform.Editor.Core.Workspace;

namespace VisionPlatform.Editor.Wpf.Localization;

public sealed class UiLanguageStore(string? stateDirectory)
{
    // Older builds still read workspace-v1.json and require its original language value.
    public string FilePath { get; } = Path.Combine(
        Path.GetDirectoryName(new WorkspaceStateStore(stateDirectory).FilePath)!, "ui-language-v1.txt");

    public async Task<string> LoadAsync()
    {
        if (!File.Exists(FilePath)) return "zh-CN";
        var value = (await File.ReadAllTextAsync(FilePath)).Trim();
        return value is "zh-CN" or "en-US" ? value
            : throw new InvalidDataException("Unsupported UI language preference.");
    }

    public async Task SaveAsync(string language)
    {
        if (language is not ("zh-CN" or "en-US")) throw new ArgumentOutOfRangeException(nameof(language));
        var directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".ui-language-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, language);
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
