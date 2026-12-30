using System.Text.RegularExpressions;
using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Calibration;

// Resolve errors at display time. The saved task and diagnostic codes keep the original values.
internal readonly record struct CalibrationMessage(string Text)
{
    public override string ToString() => Resolve(Text);

    internal static string Resolve(string detail)
    {
        if (detail is "CalPoseFrameConflict" or "CalPoseToolConflict" or "CalTcpOffsetIncomplete")
            return UiText.Current[detail];
        if (UiText.Current.Language == "en-US" && detail.Length < 4096)
        {
            if (detail.StartsWith("位姿模板的 ", StringComparison.Ordinal) && detail.EndsWith(" 格式无效。", StringComparison.Ordinal))
                return CalibrationTaskPage.T("CalLocTemplateKey", detail["位姿模板的 ".Length..^" 格式无效。".Length]);
            if (detail.StartsWith("位姿模板缺少 ", StringComparison.Ordinal) && detail.EndsWith('。'))
                return CalibrationTaskPage.T("CalLocTemplateMissing", detail["位姿模板缺少 ".Length..^1]);
            if (detail.StartsWith("位姿近乎重复：", StringComparison.Ordinal) && detail.EndsWith("。请采集不同姿态或排除其中一张。", StringComparison.Ordinal))
                return CalibrationTaskPage.T("CalLocDuplicatePose", detail["位姿近乎重复：".Length..^"。请采集不同姿态或排除其中一张。".Length]);
            var duplicate = Regex.Match(detail, @"^对应点 (\S+) 和 (\S+) 重复或过近，验证点必须独立。$");
            if (duplicate.Success)
                return CalibrationTaskPage.T("CalLocDuplicatePair", duplicate.Groups[1].Value, duplicate.Groups[2].Value);
            var size = Regex.Match(detail, @"^请输入标定时完整未裁剪、未缩放、未去畸变的原图 \((\d+×\d+), image, 原点 0,0\)。$");
            if (size.Success)
                return CalibrationTaskPage.T("CalLocPlanarImage", size.Groups[1].Value);
        }
        return UiText.Message(detail);
    }
}
