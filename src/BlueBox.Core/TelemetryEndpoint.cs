namespace BlueBox.Core;

public static class TelemetryEndpoint
{
    public const string DefaultUrl = "https://telemetry.keetlebluebox.com/v1/events";

    public static Uri Resolve(string? configured) => Resolve(configured, allowHttp: false);

    internal static Uri Resolve(string? configured, bool allowHttp)
    {
        if (!Uri.TryCreate(string.IsNullOrEmpty(configured) ? DefaultUrl : configured, UriKind.Absolute, out var uri)
            || !uri.IsWellFormedOriginalString() || uri.Host.Length == 0
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || (uri.Scheme != Uri.UriSchemeHttps && !(allowHttp && uri.Scheme == Uri.UriSchemeHttp)))
            throw new ArgumentException("遥测端点必须是有效的 HTTPS URL，且不含账号、密码或片段。");
        return uri;
    }
}
