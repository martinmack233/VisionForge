using System.Reflection;
using System.Text.Json;
using VisionPlatform.Algorithms.ImageProcessing;
using VisionPlatform.Contracts.Nodes;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Graph;
using VisionPlatform.Editor.Wpf.Localization;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

public sealed class ToolboxSearchTests
{
    [Theory]
    [InlineData("开运算", "Opening")]
    [InlineData("开操作", "Opening")]
    [InlineData("opening", "Opening")]
    [InlineData("morph open", "Opening")]
    [InlineData("闭运算", "Closing")]
    [InlineData("闭操作", "Closing")]
    [InlineData("closing", "Closing")]
    [InlineData("morph close", "Closing")]
    [InlineData("形态学 close", "Closing")]
    [InlineData("closing 形态学", "Closing")]
    [InlineData("腐蚀", "Erosion")]
    [InlineData("erode", "Erosion")]
    [InlineData("erosion", "Erosion")]
    [InlineData("膨胀", "Dilation")]
    [InlineData("dilate", "Dilation")]
    [InlineData("dilation", "Dilation")]
    public void MorphologyOperationsSuggestTheActualParameterValue(string term, string choice)
    {
        using var session = new EditorSession();
        using var state = new GraphEditorState();
        state.Attach(session);
        state.SearchText = term;

        var hit = state.ToolboxResults.First();
        Assert.Equal("Morphology", hit.TypeId);
        Assert.StartsWith("形态学操作 → ", hit.OperationHint);
        Assert.Equal("Morphology operation → " + choice, hit.EnglishOperationHint);
        Assert.Empty(session.Nodes);
        session.AddNode(hit.TypeId);
        var parameters = session.SelectedNode!.Parameters.Deserialize<MorphologyOptions>(JsonDefaults.Options)!;
        Assert.Equal(MorphologyOperation.Open, parameters.Operation);
    }

    [Theory]
    [InlineData("高斯滤波", "GaussianBlur")]
    [InlineData("高斯模糊", "GaussianBlur")]
    [InlineData("高滤", "GaussianBlur")]
    [InlineData("GaussianBlur", "GaussianBlur")]
    [InlineData("gaUSSIAN", "GaussianBlur")]
    [InlineData("gaussian blur", "GaussianBlur")]
    [InlineData("gaussian-blur", "GaussianBlur")]
    [InlineData("GAUSSIAN_BLUR", "GaussianBlur")]
    [InlineData("gausian blur", "GaussianBlur")]
    [InlineData("高斯 blur", "GaussianBlur")]
    [InlineData("blur 高斯", "GaussianBlur")]
    [InlineData("高斯blur", "GaussianBlur")]
    [InlineData("中值滤波", "MedianBlur")]
    [InlineData("median blur", "MedianBlur")]
    [InlineData("二值化", "Threshold")]
    [InlineData("binarization", "Threshold")]
    [InlineData("binary threshold", "Threshold")]
    public void SearchRanksDedicatedOperatorsForCommonTerms(string term, string typeId)
    {
        var session = DispatchProxy.Create<IEditorSession, GraphEditorTests.SessionProbe>();
        using var state = new GraphEditorState();
        state.Attach(session);
        state.SearchText = term;
        Assert.Equal(typeId, state.ToolboxResults.First().TypeId);
    }

    [Fact]
    public void SwitchingLanguageFiltersAndClearingUseTheSameIndex()
    {
        var session = DispatchProxy.Create<IEditorSession, GraphEditorTests.SessionProbe>();
        using var state = new GraphEditorState();
        state.Attach(session);
        var language = UiText.Current.Language;
        try
        {
            UiText.Current.SetLanguage("zh-CN");
            state.SearchText = "closing";
            var chinese = state.ToolboxResults.First();
            UiText.Current.SetLanguage("en-US");
            state.SearchText = "闭运算";
            var english = state.ToolboxResults.First();
            Assert.Same(chinese.Definition, english.Definition);
            Assert.Equal("形态学操作 → 闭运算", chinese.OperationHint);
            Assert.Equal("Morphology operation → Closing", english.EnglishOperationHint);

            state.SelectedCategory = "图像分割";
            Assert.Empty(state.ToolboxResults);
            state.SelectedCategory = "图像预处理";
            Assert.Equal("Morphology", state.ToolboxResults.First().TypeId);
            state.RestrictToolbox(["GaussianBlur", "Threshold"]);
            Assert.False(state.HasToolboxResults);
            state.ClearSearchCommand.Execute(null);
            Assert.Equal("GaussianBlur", Assert.Single(state.ToolboxResults).TypeId);
        }
        finally { UiText.Current.SetLanguage(language); }
    }

    [Fact]
    public void ExactPrefixSubstringAndTypoAreStableAndShortTermsAreNotCorrected()
    {
        var session = DispatchProxy.Create<IEditorSession, GraphEditorTests.SessionProbe>();
        session.Catalog.Register<Empty>("Typo", "Orbut", "Test");
        session.Catalog.Register<Empty>("Infix", "Sub Orbit", "Test");
        session.Catalog.Register<Empty>("Prefix", "Orbital", "Test");
        session.Catalog.Register<Empty>("ExactB", "Orbit", "Test");
        session.Catalog.Register<Empty>("ExactA", "Orbit", "Test");
        using var state = new GraphEditorState();
        state.Attach(session);
        state.SelectedCategory = "Test";
        state.SearchText = "orbit";
        Assert.Equal(["ExactA", "ExactB", "Prefix", "Infix", "Typo"], state.ToolboxResults.Select(item => item.TypeId));
        state.SearchText = "oq";
        Assert.Empty(state.ToolboxResults);
        state.SearchText = "orbit qzx";
        Assert.Empty(state.ToolboxResults);
    }

    [Fact]
    public void RegistryOnlyPluginsAndCatalogAliasesRefreshAnActiveSearch()
    {
        using var session = new EditorSession();
        using var state = new GraphEditorState();
        state.Attach(session);
        state.SearchText = "偏心 spindle";
        Assert.Empty(state.ToolboxResults);

        session.Registry.Register("SpindleProbe", () => new PluginProbe());
        var hit = Assert.Single(state.ToolboxResults);
        Assert.Equal("轴件检测", hit.DisplayName);
        Assert.Equal("Shaft Inspection", hit.EnglishName);
        Assert.Contains("插件", state.Categories);
        session.AddNode(hit.TypeId);
        Assert.Equal("SpindleProbe", session.SelectedNode!.TypeId);

        state.SearchText = "shafts 传感";
        Assert.Empty(state.ToolboxResults);
        session.Catalog.Register<Empty>("SpindleProbe", "传感检测", "自定义", "shafts");
        Assert.Equal("SpindleProbe", Assert.Single(state.ToolboxResults).TypeId);
        state.SearchText = "SpindleProbe";
        Assert.Equal("SpindleProbe", Assert.Single(state.ToolboxResults).TypeId);
    }

    private sealed class PluginProbe : IExecutableNode
    {
        public NodeDescriptor Descriptor { get; } = new("SpindleProbe", "1.0.0", [], [])
        {
            DisplayName = "轴件检测", EnglishDisplayName = "Shaft Inspection", SearchAliases = ["偏心", "runout"]
        };
        public IReadOnlyList<string> ValidateParameters(JsonElement parameters) => [];
        public ValueTask<NodeOutput> ExecuteAsync(NodeExecutionContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    public sealed record Empty;
}
