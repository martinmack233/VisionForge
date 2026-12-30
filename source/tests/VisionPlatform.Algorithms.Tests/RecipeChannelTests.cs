using System.Security.Cryptography;
using System.Text.Json;
using VisionPlatform.Contracts.Build;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Plugins.Deployment;
using VisionPlatform.Runtime.Projects;
using Xunit;

namespace VisionPlatform.Algorithms.Tests;

public sealed class RecipeChannelTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("vf-channel-");
    private readonly RecipeChannel _channel;
    private readonly RecipeSnapshot _first;

    public RecipeChannelTests()
    {
        var root = _root.FullName;
        var path = Directory.CreateDirectory(Path.Combine(root,"Recipes")).FullName;
        var nodes = new List<NodeSpecification>
        {
            new("image","ImageInput","Image",JsonDefaults.Element(new { Path = "" })),
            new("judge","ResultDecision","Judge",JsonDefaults.Element(new { }))
        };
        // No vendor algorithms or pictures are needed to test the lease and revision protocol.
        foreach (var id in new[]{"value","bgr","light","bright","solids","rings"})
            nodes.Add(new(id,"GenerateImage",id,JsonDefaults.Element(new { })));
        var project = new ProjectDocument { ProjectName="old", Nodes=nodes, Connections=[new("image","Width","judge","BlobCount")] };
        string Save(string name, object value)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonDefaults.Options);
            File.WriteAllBytes(Path.Combine(path,name),bytes);
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        var samplePath = Directory.CreateDirectory(Path.Combine(root,"Tests")).FullName;
        var checks = new Dictionary<string,string>();
        void Fixture(string name,string content)
        {
            var file = Path.Combine(samplePath,name);
            File.WriteAllText(file,content);
            checks.Add("Tests/"+name,Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))));
        }
        var samples = Enumerable.Range(0, 8).Select(i => new { file = i+".png" }).ToArray();
        foreach (var row in samples) Fixture(row.file,"fixture");
        Fixture("expected.json",JsonSerializer.Serialize(samples));
        var target = new RecipeTarget(RecipeChannel.Panel,project.ProjectId,ProductBuild.SourceHash,
            Save("panel.json",project), Save("panel-v1.json",new { recipeId="panel-v1",recipeVersion="1.0.0" }), checks);
        File.WriteAllText(Path.Combine(root,RecipeChannel.Marker),JsonSerializer.Serialize(target,JsonDefaults.Options));
        _channel = new RecipeChannel(root);
        _first = _channel.Load(RecipeChannel.Factory);
    }
    public void Dispose() => _root.Delete(true);

    private RecipeSnapshot Next(string name) => _first with { Project = _first.Project with { ProjectName = name } };
    private sealed class Worker(string name) : IAsyncDisposable
    {
        public string Name { get; } = name;
        public bool Disposed;
        public ValueTask DisposeAsync() { Disposed = true; return default; }
    }
    private static Task<Worker> Create(RecipeSnapshot snapshot, CancellationToken ct) =>
        Task.FromResult(new Worker(snapshot.Project.ProjectName));
    private static async Task Until(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready()) await Task.Delay(30,deadline.Token);
    }

    [Fact]
    public async Task InFlightRequestIsPinnedAndRestartsAndRollbackUseCommittedRevision()
    {
        Assert.False(_channel.WorkerRunning());
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var live = await LiveWorker<Worker>.StartAsync(_channel,(s,t) =>
        {
            if(s.Project.ProjectName=="new") prepared.TrySetResult();
            return Create(s,t);
        }))
        {
            Assert.True(_channel.WorkerRunning());
            await Assert.ThrowsAsync<IOException>(() => LiveWorker<Worker>.StartAsync(_channel,Create));
            var request = live.UseAsync(async w => { await finish.Task.WaitAsync(TimeSpan.FromSeconds(12)); return w; });
            try
            {
                var state = _channel.Stage(Next("new"),0);
                Assert.Throws<InvalidOperationException>(()=>_channel.Cancel(0));
                Assert.Throws<InvalidOperationException>(()=>_channel.Stage(Next("other"),state.Generation));
                await prepared.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Assert.Equal("factory",_channel.State().Active);
            }
            finally { finish.SetResult(); }
            var old = await request;
            Assert.Equal("old",old.Name);
            await Until(()=>old.Disposed);
            Assert.Equal("new",await live.UseAsync(w=>Task.FromResult(w.Name)));
        }
        Assert.False(_channel.WorkerRunning());
        await using var restarted = await LiveWorker<Worker>.StartAsync(_channel,Create);
        Assert.Equal("new",await restarted.UseAsync(w=>Task.FromResult(w.Name)));
        var active = _channel.State();
        Assert.Equal(active,_channel.Stage(Next("new"),active.Generation));
        _channel.Rollback(active.Generation);
        await Until(()=>_channel.State().Pending==null);
        Assert.Equal("old",await restarted.UseAsync(w=>Task.FromResult(w.Name)));
    }

    [Fact]
    public async Task CanceledCandidateCannotOvertakeNextReleaseAndQualificationFailureKeepsCurrent()
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var live = await LiveWorker<Worker>.StartAsync(_channel,async (s,t) =>
        {
            if(s.Project.ProjectName=="late") { started.TrySetResult(); await stop.Task.WaitAsync(t); }
            if(s.Project.ProjectName=="bad") throw new InvalidDataException("fixture rejected");
            return await Create(s,t);
        });
        var pending = _channel.Stage(Next("late"),0);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
        var canceled = _channel.Cancel(pending.Generation);
        _channel.Stage(Next("bad"),canceled.Generation);
        stop.SetResult();
        await Until(()=>_channel.State().Pending==null);
        Assert.Equal("fixture rejected",_channel.State().Error);
        Assert.Equal("factory",_channel.State().Active);
        Assert.Equal("old",await live.UseAsync(w=>Task.FromResult(w.Name)));
    }

    [Fact]
    public async Task OfflineCheckNeverConsumesQueueOrAcceptsTamperedRevision()
    {
        var state = _channel.Stage(Next("offline"),0);
        await using (var check = await LiveWorker<Worker>.StartAsync(_channel,Create,monitor:false))
        {
            Assert.False(_channel.WorkerRunning());
            Assert.Equal("factory",check.Revision);
        }
        Assert.Equal(state,_channel.State());
        var file = Path.Combine(_root.FullName,"VF-Publish",state.Pending!.Revision+".json");
        Assert.True(RecipeChannel.IsManagedPath(file));
        File.AppendAllText(file," ");
        await using var live = await LiveWorker<Worker>.StartAsync(_channel,Create);
        await Until(()=>_channel.State().Pending==null);
        Assert.NotNull(_channel.State().Error);
        Assert.Equal("factory",_channel.State().Active);
        Assert.Throws<InvalidDataException>(()=>_channel.Load("../state"));
        Assert.Throws<InvalidDataException>(()=>new RecipeChannel(_root.FullName,RecipeChannel.Film));
    }

    [Fact]
    public void CorruptOrMissingStateAfterActivationNeverFallsBackSilently()
    {
        var queued = _channel.Stage(Next("new"),0);
        Assert.True(_channel.Complete(queued.Pending!,null));
        File.WriteAllText(_channel.StatePath,"{}");
        Assert.Throws<InvalidDataException>(()=>_channel.State());
        File.Delete(_channel.StatePath);
        Assert.Throws<InvalidDataException>(()=>_channel.State());
    }

    [Fact]
    public async Task RejectsOtherProjectMissingNodeExternalDependencyAndChangedFactory()
    {
        var p = _first.Project;
        await Assert.ThrowsAsync<InvalidDataException>(()=>_channel.PublishAsync(p with { ProjectId=Guid.NewGuid() },0));
        await Assert.ThrowsAsync<InvalidDataException>(()=>_channel.PublishAsync(p with { Nodes=[..p.Nodes.Skip(1)] },0));
        await Assert.ThrowsAsync<InvalidDataException>(()=>_channel.PublishAsync(p with
        {
            Nodes=[..p.Nodes,new("disk","ImageInput","disk",JsonDefaults.Element(new { Path="input.bmp" }))]
        },0));
        File.AppendAllText(_channel.RecipePath," ");
        Assert.Throws<InvalidDataException>(()=>_channel.Load("factory"));
        Assert.False(File.Exists(_channel.StatePath));
    }
}
