using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VisionPlatform.Algorithms.AI;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Session;

namespace VisionPlatform.AI.Deployment;

/// <summary>Immutable project/node snapshots. Only the parameter commit mutates the editor.</summary>
public static class DeploymentHistory
{
    private sealed record Snapshot(string Applied, JsonElement Parameters, string ModelHash, string ContractHash);
    private static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static string Key(IEditorSession session,string home) =>
        Path.Combine(home,"rollback",Hash((session.ProjectPath??session.ProjectName)+"\n"+session.SelectedNode?.NodeId)[..24]);
    private static string Signature(YoloInferenceOptions o)=>Hash(JsonSerializer.Serialize(o,JsonDefaults.Options));
    // A quick presentation hint only. RestorePreviewAsync must still verify the matching snapshot and artifacts.
    public static bool HasHistory(IEditorSession session,string home) =>
        session.SelectedNode?.TypeId == "YoloInference" && Directory.Exists(Key(session,home));
    public static YoloInferenceOptions Current(IEditorSession session) =>
        session.SelectedNode?.TypeId=="YoloInference"
        ? session.SelectedNode.Parameters.Deserialize<YoloInferenceOptions>(JsonDefaults.Options) ?? new()
        : throw new InvalidOperationException("请先选中目标 YOLO 节点。");

    private static async Task<VerifiedYoloDeployment> Verify(YoloInferenceOptions options)
    {
        var artifact=await YoloDeploymentVerifier.VerifyAsync(options.ModelPath,options.ImageSize);
        if ((options.ExpectedModelSha256.Length>0 && !String.Equals(artifact.ModelSha256,options.ExpectedModelSha256,StringComparison.OrdinalIgnoreCase))
            || (options.ExpectedDeploymentSha256.Length>0 && !String.Equals(artifact.DeploymentSha256,options.ExpectedDeploymentSha256,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("模型或部署指纹已改变，未写入工程。");
        return artifact;
    }

    public static async Task ReplaceAsync(IEditorSession session,string home,YoloInferenceOptions next)
    {
        var old=Current(session);
        var target=session.SelectedNode!;
        var generation=session.ProjectGeneration;
        var previous=target.Parameters.Clone();
        var key=Key(session,home);
        var snapshot=Path.Combine(key,DateTime.UtcNow.Ticks+"-"+Guid.NewGuid().ToString("N")[..8]);
        if (!string.IsNullOrWhiteSpace(old.ModelPath))
        {
            var source=await Verify(old);
            await Task.Run(async () =>
            {
                Directory.CreateDirectory(snapshot);
                var copy=Path.Combine(snapshot,Path.GetFileName(source.ModelPath));
                File.Copy(source.ModelPath,copy);
                File.Copy(source.DeploymentPath,Path.Combine(snapshot,"deployment.json"));
                var verified=await Verify(old with {ModelPath=copy,ExpectedModelSha256=source.ModelSha256,ExpectedDeploymentSha256=source.DeploymentSha256});
                var entry=new Snapshot(Signature(next),previous,verified.ModelSha256,verified.DeploymentSha256);
                await File.WriteAllTextAsync(Path.Combine(snapshot,"before.json"),JsonSerializer.Serialize(entry));
            });
        }
        await Verify(next);
        if (session.IsBusy || generation!=session.ProjectGeneration || target!=session.SelectedNode ||
            Key(session,home)!=key || previous.GetRawText()!=target.Parameters.GetRawText())
            throw new InvalidOperationException("目标工程或节点已变化，请重新预览。");
        session.CommitParameters(target,JsonDefaults.Element(next));
    }

    // Restore must still work when the candidate was deleted or corrupted.
    public static async Task RestoreAsync(IEditorSession session,string home,YoloInferenceOptions expected)
    {
        var target=session.SelectedNode;
        var generation=session.ProjectGeneration;
        var before=Current(session);
        var restored=await RestorePreviewAsync(session,home);
        if(generation!=session.ProjectGeneration || target!=session.SelectedNode || session.IsBusy ||
            before!=Current(session) || expected!=restored) throw new InvalidOperationException("回退期间目标或快照已变化。");
        session.CommitParameters(target!,JsonDefaults.Element(restored));
    }

    public static async Task<YoloInferenceOptions> RestorePreviewAsync(IEditorSession session,string home)
    {
        var applied=Signature(Current(session));
        var key=Key(session,home);
        if (Directory.Exists(key))
        foreach(var folder in Directory.EnumerateDirectories(key).OrderDescending())
        {
            var path=Path.Combine(folder,"before.json");
            if(!File.Exists(path)) continue;
            var snap=JsonSerializer.Deserialize<Snapshot>(await File.ReadAllTextAsync(path));
            if (snap?.Applied!=applied) continue;
            var old=snap.Parameters.Deserialize<YoloInferenceOptions>(JsonDefaults.Options)!;
            var pinned=old with {ExpectedModelSha256=snap.ModelHash,ExpectedDeploymentSha256=snap.ContractHash};
            try { await Verify(pinned); return old; }
            catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException or JsonException or UnauthorizedAccessException)
            {
                var copy=pinned with {ModelPath=Path.Combine(folder,Path.GetFileName(old.ModelPath))};
                await Verify(copy);
                return copy;
            }
        }
        throw new InvalidOperationException("没有与当前工程、节点及配置匹配的回退记录。");
    }

    public static string Describe(YoloInferenceOptions? old,YoloInferenceOptions next)
    {
        var a=old==null ? default : JsonDefaults.Element(old);
        var b=JsonDefaults.Element(next);
        string Short(string value)=>value.Length>160 ? value[..157]+"…" : value;
        return string.Join("\n",b.EnumerateObject().Select(p=>{
            var before=a.ValueKind==JsonValueKind.Object && a.TryGetProperty(p.Name,out var val) ? val.ToString() : "—";
            return before==p.Value.ToString() ? null : $"{p.Name}  {Short(before)} → {Short(p.Value.ToString())}";
        }).Where(s=>s!=null));
    }
}
