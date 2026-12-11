using VisionPlatform.Algorithms.ImageProcessing;
using VisionPlatform.Algorithms.Transforms;
using VisionPlatform.Contracts.Images;
using VisionPlatform.Plugins.Builtin;

namespace VisionPlatform.Editor.Core.Catalog;

public sealed partial class NodeAuthoringCatalog
{
    private void AddSearchOperations()
    {
        // Option labels come from parameter metadata. Here we only declare commonly used search terms.
        Set("Morphology",
            new(nameof(MorphologyOptions.Operation), nameof(MorphologyOperation.Open), "开操作", "opening"),
            new(nameof(MorphologyOptions.Operation), nameof(MorphologyOperation.Close), "闭操作", "closing"),
            new(nameof(MorphologyOptions.Operation), nameof(MorphologyOperation.Erode), "erosion"),
            new(nameof(MorphologyOptions.Operation), nameof(MorphologyOperation.Dilate), "dilation"),
            new(nameof(MorphologyOptions.Operation), nameof(MorphologyOperation.Gradient), "morphological gradient"));
        Set("ImageFilter",
            new(nameof(ImageFilterOptions.Method), nameof(ImageFilterMethod.Mean), "均值滤波", "mean filter", "box blur"),
            new(nameof(ImageFilterOptions.Method), nameof(ImageFilterMethod.BoxSum), "方框求和", "box sum"),
            new(nameof(ImageFilterOptions.Method), nameof(ImageFilterMethod.Gaussian), "高斯模糊", "gaussian blur"),
            new(nameof(ImageFilterOptions.Method), nameof(ImageFilterMethod.Median), "中值模糊", "median blur"),
            new(nameof(ImageFilterOptions.Method), nameof(ImageFilterMethod.Bilateral), "bilateral filter"),
            new(nameof(ImageFilterOptions.Method), nameof(ImageFilterMethod.Directional), "方向滤波", "directional smoothing"));
        Set("Threshold",
            new(nameof(ThresholdOptions.ThresholdType), nameof(ThresholdMode.Binary), "二值化", "binary threshold", "binarization", "binarize"),
            new(nameof(ThresholdOptions.ThresholdType), nameof(ThresholdMode.BinaryInv), "反相二值化", "反向二值", "inverse binary", "inverted threshold"),
            new(nameof(ThresholdOptions.ThresholdType), nameof(ThresholdMode.Trunc), "截断阈值", "truncate threshold"),
            new(nameof(ThresholdOptions.ThresholdType), nameof(ThresholdMode.ToZero), "低于阈值置零", "threshold to zero"),
            new(nameof(ThresholdOptions.ThresholdType), nameof(ThresholdMode.ToZeroInv), "高于阈值置零", "inverse threshold to zero"));
        Set("OtsuThreshold",
            new(nameof(OtsuThresholdOptions.ThresholdType), nameof(BinaryThresholdType.Binary), "大津二值化", "otsu binarization"),
            new(nameof(OtsuThresholdOptions.ThresholdType), nameof(BinaryThresholdType.BinaryInv), "大津反相二值化", "inverse otsu threshold"));
        Set("AdaptiveThreshold",
            new(nameof(AdaptiveThresholdOptions.Method), nameof(AdaptiveThresholdMethod.Mean), "自适应均值", "adaptive mean"),
            new(nameof(AdaptiveThresholdOptions.Method), nameof(AdaptiveThresholdMethod.Gaussian), "自适应高斯", "adaptive gaussian"),
            new(nameof(AdaptiveThresholdOptions.ThresholdType), nameof(BinaryThresholdType.Binary), "自适应二值化", "adaptive binarization"),
            new(nameof(AdaptiveThresholdOptions.ThresholdType), nameof(BinaryThresholdType.BinaryInv), "自适应反相二值化", "inverse adaptive threshold"));
        Set("PixelFormatConvert",
            new NodeSearchOperation(nameof(PixelFormatConvertParameters.TargetFormat), nameof(PixelFormat.Mono8),
                "灰度转换", "灰度化", "转灰度", "gray", "grayscale", "greyscale"));
        Set("ImageArithmetic",
            new(nameof(ImageArithmeticOptions.Operation), nameof(ImageArithmeticOperation.AbsoluteDifference), "图像差分", "absdiff"),
            new(nameof(ImageArithmeticOptions.Operation), nameof(ImageArithmeticOperation.Add), "图像加法", "add images"),
            new(nameof(ImageArithmeticOptions.Operation), nameof(ImageArithmeticOperation.Subtract), "图像减法", "subtract images"),
            new(nameof(ImageArithmeticOptions.Operation), nameof(ImageArithmeticOperation.Weighted), "图像加权", "weighted sum"));
        Set("ColorSpaceConvert",
            new(nameof(ColorConversionOptions.ColorSpace), nameof(WorkingColorSpace.Hsv8), "转 HSV", "convert to HSV"),
            new(nameof(ColorConversionOptions.ColorSpace), nameof(WorkingColorSpace.Lab8), "转 Lab", "convert to Lab"));
        Set("FlipImage",
            new(nameof(FlipImageOptions.Direction), nameof(FlipDirection.Horizontal), "水平镜像", "flip horizontal"),
            new(nameof(FlipImageOptions.Direction), nameof(FlipDirection.Vertical), "垂直镜像", "flip vertical"),
            new(nameof(FlipImageOptions.Direction), nameof(FlipDirection.Both), "双向翻转", "flip both"));
    }

    private void Set(string typeId, params NodeSearchOperation[] operations) =>
        _items[typeId] = _items[typeId] with { SearchOperations = Array.AsReadOnly(operations) };
}
