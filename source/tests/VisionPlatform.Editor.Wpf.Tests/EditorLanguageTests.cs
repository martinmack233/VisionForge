using VisionPlatform.Contracts.Results;
using VisionPlatform.Editor.Core.Models;
using VisionPlatform.Editor.Core.Parameters;
using VisionPlatform.Editor.Core.Session;
using VisionPlatform.Editor.Wpf.Examples;
using VisionPlatform.Editor.Wpf.Localization;
using VisionPlatform.Editor.Wpf.Parameters;
using Xunit;

namespace VisionPlatform.Editor.Wpf.Tests;

[Collection("Application language")]
public class EditorLanguageTests
{
    private const string Chinese = @"[\u3400-\u9fff]";

    [Fact]
    public void BuiltinLabelsAreTranslatedWithoutChangingKeys()
    {
        using var session = new EditorSession();
        Assert.NotEmpty(session.Catalog.Items);
        foreach (var node in session.Catalog.Items)
        {
            Assert.Matches(Chinese, node.DisplayName);
            var descriptor = session.Registry.Create(node.TypeId).Descriptor;
            foreach (var port in descriptor.InputPorts.Concat(descriptor.OutputPorts))
            {
                Assert.Matches(Chinese, UiText.Term(port.Name, false));
                Assert.Matches(Chinese, UiText.Term(port.DataType.Name, false));
                Assert.DoesNotMatch(Chinese, UiText.Term(port.Name, true));
            }
            var draft = new ParameterDraft(node, node.DefaultParameters);
            foreach (var field in draft.Fields.Select(x => x.Descriptor))
            {
                Assert.Matches(Chinese, UiText.Term(field.Label, false));
                if (field.Kind != ParameterKind.Enum) continue;
                var choices = EnumPresentation.Choices(field);
                Assert.Equal(field.Choices, choices.Select(choice => choice.Key));
                foreach (var choice in choices)
                {
                    Assert.Matches(Chinese, choice.Label);
                    Assert.DoesNotMatch(Chinese, choice.EnglishLabel);
                }
            }
        }
    }

    [Fact]
    public void InvalidDecisionKeepsItsReasonInBothLanguages()
    {
        var language = UiText.Current.Language;
        try
        {
            var decision = new InspectionDecision(false, "有效性检查未通过。 / MeasurementA · Not enough points.")
                { IsIndeterminate = true };
            var row = new OutputValueRow("judge", "Decision", "UNKNOWN", decision);
            UiText.Current.SetLanguage("zh-CN");
            Assert.Equal("无有效判定 有效性检查未通过。 / 测量 A · 拟合点数不足。", EditorResultText.Summary(row));
            UiText.Current.SetLanguage("en-US");
            Assert.Equal("Unknown Validity check failed. / Measurement A · Not enough points.", EditorResultText.Summary(row));
        }
        finally { UiText.Current.SetLanguage(language); }
    }

    [Fact]
    public void OutputNamesAndSymbolsSwitchWithoutTranslatingRecognizedText()
    {
        var language = UiText.Current.Language;
        try
        {
            var row = new OutputValueRow("Success", "Success", "True", true);
            var field = Assert.Single(OutputInspector.Describe(row).Fields);
            UiText.Current.SetLanguage("zh-CN");
            Assert.Equal("成功", UiText.Term(row.PortName));
            Assert.Equal("真", EditorResultText.Detail(field));
            Assert.Equal("Success.成功 — 真", EditorResultText.Status(row.Label, null, [row]));
            UiText.Current.SetLanguage("en-US");
            Assert.Equal("Success.True", UiText.Term(row.PortName) + "." + EditorResultText.Detail(field));
            UiText.Current.SetLanguage("zh-CN");
            Assert.Equal("真", EditorResultText.Summary(row));
            Assert.Equal("Success.Success — True", row.Label);
            foreach (var text in new[] { "True", "Success", "ImageFrame", "模板匹配失败。", "Template matching failed." })
            {
                var recognized = new OutputValueRow("n", "Text", text, text);
                var value = Assert.Single(OutputInspector.Describe(recognized).Fields);
                foreach (var locale in new[] { "zh-CN", "en-US" })
                {
                    UiText.Current.SetLanguage(locale);
                    Assert.Equal(text, EditorResultText.Detail(value));
                    Assert.Equal(text, EditorResultText.Summary(recognized));
                }
            }
        }
        finally { UiText.Current.SetLanguage(language); }
    }

    [Fact]
    public void GuideAndViewportUseTranslatedOperatorNamesAndKeepArbitraryLabels()
    {
        var language = UiText.Current.Language;
        try
        {
            UiText.Current.SetLanguage("zh-CN");
            var guide = UiText.Current["logic.Description"];
            Assert.Contains("连通域", ExampleText.Guide(guide, false));
            Assert.DoesNotContain("Skipped", ExampleText.Guide(guide, false));
            Assert.DoesNotMatch(Chinese, ExampleText.Guide(guide, true));
            Assert.Equal("Example Image True", ExampleText.Guide("Example Image True", false));
            Assert.Equal("连通域检测", NodeLabels.Chinese("BlobDetection", "BlobDetection", "Blob 检测"));
            Assert.Equal("Blob", NodeLabels.Chinese("Blob", "BlobDetection", "Blob 检测"));
            Assert.Equal("目标 2", EditorResultText.Overlay(OverlayKind.Blob, "Blob 2"));
            Assert.Equal("Blob custom", EditorResultText.Overlay(OverlayKind.Blob, "Blob custom"));
            UiText.Current.SetLanguage("en-US");
            Assert.Equal("Match 0.889", EditorResultText.Overlay(OverlayKind.Match, "匹配 0.889"));
            Assert.Equal("Blob 2", EditorResultText.Overlay(OverlayKind.Blob, "Blob 2"));
        }
        finally { UiText.Current.SetLanguage(language); }
    }

    [Fact]
    public void RuntimeMessagesTranslatePortsButRetainTheNodeIdAndUnknownErrors()
    {
        var language = UiText.Current.Language;
        try
        {
            UiText.Current.SetLanguage("zh-CN");
            Assert.Equal("缺少必需的输入“图像”。", UiText.Message("Required input 'Image' is missing."));
            Assert.Equal("输入“图像”的类型无效，需要图像帧。", UiText.Message("Invalid input type for 'Image'; expected ImageFrame."));
            Assert.Equal("运行失败 · 0.5 ms · Stage1: 上游节点“Image”未成功执行。; n2: 节点已禁用。",
                EditorResultText.Status("运行失败 · 0.5 ms · Stage1: Upstream node 'Image' did not succeed.; n2: Node is disabled.", null, []));
            Assert.Equal("Camera 'Image' rejected 'True'.", UiText.Message("Camera 'Image' rejected 'True'."));
            UiText.Current.SetLanguage("en-US");
            Assert.Equal(UiText.Current["ResultPreviewDisabled"], UiText.Message("节点已禁用。"));
            Assert.Equal("Node is disabled.", UiText.Message("Node is disabled."));
        }
        finally { UiText.Current.SetLanguage(language); }
    }

    [Theory]
    [InlineData("BlobCount=4; accepted range [0, 1].", "目标数量为 4，允许范围为 [0, 1]。")]
    [InlineData("Template matching failed.", "模板匹配失败。")]
    [InlineData("Device#5: E47", "Device#5: E47")]
    public void DecisionsTranslateKnownReasonsAndKeepOriginalEvidence(string reason, string localized)
    {
        var language = UiText.Current.Language;
        try
        {
            UiText.Current.SetLanguage("zh-CN");
            var decision = new InspectionDecision(false, reason);
            var output = new OutputValueRow("test", "Decision", "NG " + reason, decision);
            var field = OutputInspector.Describe(output).Fields.Single(x => x.Name == "原因");
            Assert.Equal(localized, EditorResultText.Detail(field));
            Assert.Equal("NG " + localized, EditorResultText.Summary(output));
            Assert.Equal(reason, decision.Reason);
            UiText.Current.SetLanguage("en-US");
            Assert.Equal(reason, EditorResultText.Detail(field));
        }
        finally { UiText.Current.SetLanguage(language); }
    }
}
