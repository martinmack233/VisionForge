using System.Text.Json;

namespace VisionPlatform.Plugins.Deployment.Panel;

/// <summary>The draft lives next to the editable graph. Never rewrite a protected backend recipe.</summary>
public sealed class PanelDraft
{
    private readonly string _path;
    private readonly Recipe _recipe;
    private byte[] _original;

    public PanelDraft(string path)
    {
        _path = Path.GetFullPath(path);
        if (!string.Equals(Path.GetFileName(_path),"panel-v1.json",StringComparison.OrdinalIgnoreCase) ||
            RecipeChannel.IsManagedPath(_path)) throw new InvalidDataException("请选择调试副本 / Select the debug copy.");
        _original = RecipeChannel.Read(_path);
        _recipe = Detector.ParseRecipe(RecipeChannel.Decode<JsonElement>(_original));
    }
    public IReadOnlyDictionary<string,Wave> Waves => _recipe.Waveforms;

    public void Save(IReadOnlyDictionary<string,Wave> edits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!RecipeChannel.Read(_path).AsSpan().SequenceEqual(_original))
            throw new InvalidDataException("配方已在外部修改，请重新打开发布窗口 / Recipe changed. Reopen the publish window.");
        if (edits.Count == _recipe.Waveforms.Count && edits.All(p => _recipe.Waveforms.GetValueOrDefault(p.Key) == p.Value))
            return;
        var next = _recipe with { Waveforms = new Dictionary<string,Wave>(edits) };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next,new JsonSerializerOptions(JsonSerializerDefaults.Web){ WriteIndented=true });
        _ = Detector.ParseRecipe(RecipeChannel.Decode<JsonElement>(bytes));
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary,bytes);
            ct.ThrowIfCancellationRequested();
            if (RecipeChannel.IsManagedPath(_path) || !RecipeChannel.Read(_path).AsSpan().SequenceEqual(_original))
                throw new IOException("调试配方已改变 / Draft changed.");
            File.Move(temporary,_path,true);
            _original=bytes;
            foreach (var item in edits) _recipe.Waveforms[item.Key]=item.Value;
        }
        finally { File.Delete(temporary); }
    }
}
