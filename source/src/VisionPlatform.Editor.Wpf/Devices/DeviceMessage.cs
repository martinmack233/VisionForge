using VisionPlatform.Editor.Wpf.Localization;

namespace VisionPlatform.Editor.Wpf.Devices;

internal sealed record DeviceMessage(string Key, params object?[] Arguments)
{
    public override string ToString() => string.Format(UiText.Current[Key], Arguments);

    internal static ArgumentException InvalidInput(string key, params object?[] arguments)
    {
        var message = new DeviceMessage(key, arguments);
        var error = new ArgumentException(message.ToString());
        error.Data[typeof(DeviceMessage)] = message;
        return error;
    }
}

// Vendor and transport details can include identifiers and paths. Only translate known messages.
internal sealed class DeviceDiagnostic(IReadOnlyList<string> details)
{
    internal DeviceDiagnostic(string detail) : this([detail]) { }

    internal DeviceDiagnostic(Exception error) : this(error.Message)
    {
        Localized = error.Data[typeof(DeviceMessage)] as DeviceMessage;
    }

    private DeviceMessage? Localized { get; }
    public override string ToString()
    {
        var text = Localized?.ToString() ?? string.Join(" ", details.Select(Translate));
        return text.Length <= 4096 ? text : text[..4096] + "…";
    }

    private static string Translate(string detail)
    {
        if (UiText.Current.Language != "en-US") return detail;
        const string cameraUnavailable = "博峤相机不可用：";
        const string adapterUnavailable = "博峤适配器不可用：";
        if (detail.StartsWith(cameraUnavailable, StringComparison.Ordinal))
            return new DeviceMessage("CameraBoqUnavailable", UiText.Get(detail[cameraUnavailable.Length..])).ToString();
        if (detail.StartsWith(adapterUnavailable, StringComparison.Ordinal))
            return new DeviceMessage("CameraBoqAdapterUnavailable", UiText.Get(detail[adapterUnavailable.Length..])).ToString();
        return UiText.Get(detail);
    }
}
