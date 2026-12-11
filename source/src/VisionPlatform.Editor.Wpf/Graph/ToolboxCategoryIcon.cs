using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace VisionPlatform.Editor.Wpf.Graph;

/// <summary>Line icons keyed by the catalog category, in a common 24-unit view box.</summary>
public sealed class ToolboxCategoryIcon : IValueConverter
{
    private static readonly Geometry Fallback = Parse("M3,7 L12,2 21,7 21,17 12,22 3,17Z M3,7 L12,12 21,7 M12,12 V22");
    private static readonly IReadOnlyDictionary<string, Geometry> Icons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["图像输入"] = "M2,7 H7 L9,4 H15 L17,7 H22 V20 H2Z M12,9 A4,4 0 1 0 12,17 A4,4 0 1 0 12,9",
        ["图像预处理"] = "M3,5 H21 L15,12 V19 L9,22 V12Z M8,8 H16",
        ["图像分割"] = "M3,3 H21 V21 H3Z M3,17 L9,11 13,15 21,7",
        ["图像变换"] = "M5,10 A7,7 0 0 1 18,6 L21,9 M21,4 V9 H16 M19,14 A7,7 0 0 1 6,18 L3,15 M3,20 V15 H8",
        ["目标检测"] = "M3,9 V3 H9 M15,3 H21 V9 M21,15 V21 H15 M9,21 H3 V15 M9,9 H15 V15 H9Z",
        ["模板匹配"] = "M5,3 H15 V13 H5Z M9,7 H19 V17 H9Z M13,11 H23 V21 H13Z",
        ["ROI 工具"] = "M6,5 H18 V19 H6Z M2,5 H9 M6,1 V8 M15,19 H22 M18,16 V23",
        ["逻辑控制"] = "M2,12 H8 M8,12 L14,5 H22 M8,12 L14,19 H22 M18,1 L22,5 18,9 M18,15 L22,19 18,23",
        ["通信"] = "M3,9 A13,13 0 0 1 21,9 M6,12 A9,9 0 0 1 18,12 M9,15 A4,4 0 0 1 15,15 M12,17 A2,2 0 1 0 12,21 A2,2 0 1 0 12,17",
        ["结果显示"] = "M2,4 H22 V17 H2Z M7,21 H17 M12,17 V21 M6,10 L9,13 15,7",
        ["几何测量"] = "M2,15 L15,2 22,9 9,22Z M6,11 L9,14 M10,7 L13,10 M14,3 L17,6",
        ["字符与条码"] = "M2,5 V19 M6,5 V19 M9,5 V19 M14,5 V19 M17,5 V19 M22,5 V19",
        ["AI 推理"] = "M5,5 H19 V19 H5Z M8,2 V5 M16,2 V5 M8,19 V22 M16,19 V22 M2,8 H5 M2,16 H5 M19,8 H22 M19,16 H22 M9,15 L12,9 15,15 M10,13 H14",
        ["集合与子流程"] = "M2,3 H9 V10 H2Z M15,3 H22 V10 H15Z M8,15 H16 V22 H8Z M5,10 V13 H19 V10 M12,13 V15",
        ["矩阵与坐标"] = "M3,3 H21 V21 H3Z M3,9 H21 M3,15 H21 M9,3 V21 M15,3 V21",
        ["数据与文件"] = "M3,2 H14 L21,9 V22 H3Z M14,2 V9 H21 M7,13 H17 M7,17 H17",
        ["导出 Excel"] = "M3,3 H17 L21,7 V21 H3Z M17,3 V7 H21 M6,8 L12,16 M12,8 L6,16 M14,12 H18 M14,16 H18",
        ["颜色与相机标定"] = "M2,2 H22 V22 H2Z M7,2 V22 M12,2 V22 M17,2 V22 M2,7 H22 M2,12 H22 M2,17 H22 M3,3 L6,6 M8,8 L11,11 M13,13 L16,16 M18,18 L21,21",
        ["机器人"] = "M3,22 H21 M6,22 V18 H11 L8,12 13,8 M12,4 A3,3 0 1 0 12,10 A3,3 0 1 0 12,4 M15,5 L19,3 22,6 M19,3 V8",
    }.ToDictionary(pair => pair.Key, pair => Parse(pair.Value), StringComparer.Ordinal);

    public static Geometry ForCategory(string? category) => category is not null && Icons.TryGetValue(category, out var icon) ? icon : Fallback;

    private static Geometry Parse(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => ForCategory(value as string);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
