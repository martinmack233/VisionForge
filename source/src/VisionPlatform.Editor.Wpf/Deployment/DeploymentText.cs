using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Deployment;

internal static class DeploymentText
{
    // Bind to the language, not a translated snapshot. A change of language must never repeat diagnostics.
    private sealed class Render(Func<string> format) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => format();
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }

    internal static void Show(this FrameworkElement target, Func<string> render) =>
        target.SetBinding(target is TextBlock ? TextBlock.TextProperty : TextBox.TextProperty,
            new Binding(nameof(UiText.Language)) { Source = UiText.Current, Mode = BindingMode.OneWay, Converter = new Render(render) });

    internal static void Label(this FrameworkElement target, string key) =>
        target.SetBinding(target is TextBlock ? TextBlock.TextProperty : TextBox.TextProperty, UiText.LabelBinding(key));

    internal static string Resource(string kind) => kind switch
    {
        "Image" or "Model" or "Template" or "VirtualFolder" or "OcrLanguage" or "DataFile" or
        "ColorCalibration" or "CameraCalibration" or "EyeToHandCalibration" or "PlanarCalibration" =>
            UiText.Current["DeployLocResource" + kind],
        _ => kind
    };

    private static string Format(string key, params object[] values) => string.Format(UiText.Current["DeployLoc" + key], values);
    private static string Group(Match match, int index) => match.Groups[index].Value;

    // Parse only complete, known diagnostic templates. Provider IDs, versions, hashes and paths are data.
    internal static string Detail(string text)
    {
        if (text.Contains('\n')) return string.Join('\n', text.Split('\n').Select(Detail));
        if (Regex.Match(text, @"^(检测 Python|检测组件|训练 Python|训练工作区|博峤 Worker|博峤 SDK|厂商驱动目录|数据目录|缓存目录|日志目录)(尚未配置。|必须是完整绝对路径。)$") is { Success: true } setting)
            return Format(Group(setting, 2) == "尚未配置。" ? "MissingConfig" : "FullPath", UiText.Message(Group(setting, 1)));
        if (Regex.Match(text, @"^尚未定义可携带资源规则：(.+)；请显式调整为空或使用受支持资源节点。$") is { Success: true } field)
            return Format("UnsupportedField", Group(field, 1));
        if (Regex.Match(text, @"^标定资源 ([\w.-]+) 的 SHA256 已变化，请重新核对和选用资源。$") is { Success: true } calibration)
            return Format("CalibrationChanged", UiText.Term(Group(calibration, 1)));
        if (Regex.Match(text, @"^算法依赖不兼容：(\S+) requires (.+)。$") is { Success: true } algorithm)
            return Format("AlgorithmVersion", Group(algorithm, 1), Group(algorithm, 2));
        if (Regex.Match(text, @"^虚拟相机共 (\d+) 张，(.+) MiB。(.*)$") is { Success: true } limit)
            return Format("ImageBudget", Group(limit, 1), Group(limit, 2), UiText.Message(Group(limit, 3)));
        if (Regex.Match(text, @"^OpenCV ([\w.-]+)；Tesseract英文引擎及eng字库实际加载/释放成功，未识别业务图片。$") is { Success: true } native)
            return Format("NativeDetail", Group(native, 1));
        if (Regex.Match(text, @"^组件([^/]+) / 协议([^/]+) / Python([^；]+)；依赖版本和源码哈希匹配。$") is { Success: true } component)
            return Format("ComponentDetail", Group(component, 1), Group(component, 2), Group(component, 3));
        if (Regex.Match(text, @"^配置：ONNX CPU；可见Provider：(.*)。不初始化GPU；CUDA训练能力须另在可选训练工作区检查。$") is { Success: true } providers)
            return Format("ProviderDetail", Group(providers, 1));
        if (Regex.Match(text, @"^部署schema1；输入([^；]+)；类别(\d+)；SHA256 ([a-fA-F0-9]+)。(.*)$") is { Success: true } model)
        {
            var input = Group(model, 4);
            var result = Regex.Match(input, @"^实际ONNX输入 (.+) / (.+)；未执行推理。$") is { Success: true } check
                ? Format("ModelInput", Group(check, 1), Group(check, 2)) : UiText.Message(input);
            return Format("ModelDetail", Group(model, 1), Group(model, 2), Group(model, 3), result);
        }
        if (Regex.Match(text, @"^虚拟相机 (\S+) 需原图 (\d+) 张，所选目录有 (\d+) 张。请移出多余图片，恢复缺失图片及原文件名（含大小写）。$") is { Success: true } mismatch)
            return Format("PackageMismatch", Group(mismatch, 1), Group(mismatch, 2), Group(mismatch, 3));
        if (Regex.Match(text, @"^外部资源尚未重定位：(\S+) \((\w+)\)。$") is { Success: true } resource)
            return Format("PackageBinding", Group(resource, 1), Resource(Group(resource, 2)));
        if (Regex.Match(text, @"^重定位资源哈希变化：(\S+)；拒绝沿用旧验证状态，请在源工程重新校验后导出。$") is { Success: true } hash)
            return Format("PackageHashChanged", Group(hash, 1));
        return UiText.Message(text);
    }
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class DeploymentLabelExtension(string path) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        UiValueExtension.CreateBinding(new Binding(path), label: (text, _) => path switch
        {
            "Kind" => DeploymentText.Resource(text),
            "ModeKey" => UiText.Current[text],
            _ => DeploymentText.Detail(text)
        }).ProvideValue(serviceProvider);
}
