using System.Text.RegularExpressions;

namespace EasyGet.Services;

internal static partial class SensitiveText
{
    internal static string Redact(string text)
    {
        var redacted = UrlUserInfoRegex().Replace(text, "${scheme}[已隐藏]@");
        redacted = UrlCredentialQueryRegex().Replace(redacted, "${prefix}[已隐藏]");
        redacted = WindowsLocalPathRegex().Replace(redacted, "[已隐藏]");
        redacted = CredentialHeaderRegex().Replace(redacted, "[已隐藏]");
        return CredentialAssignmentRegex().Replace(redacted, "[已隐藏]");
    }

    [GeneratedRegex(@"(?i)(?:(?<![A-Za-z0-9])[A-Z]:[\\/]|\\\\)[^;\r\n""']+")]
    private static partial Regex WindowsLocalPathRegex();

    [GeneratedRegex(@"(?i)(?<scheme>\b(?:https?|socks4a?|socks5h?)://)[^\s/@]+@")]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(@"(?i)(?<prefix>[?&](?:access_token|auth_token|token|signature|sig|password|api_key|key)=)[^&\s""']+")]
    private static partial Regex UrlCredentialQueryRegex();

    [GeneratedRegex(@"(?i)\b(?:cookie|authorization|access_token|auth_token|token|sessionid|sid|hsid|ssid|apisid|sapisid)\s*[:=]\s*[^;\s,]+")]
    private static partial Regex CredentialAssignmentRegex();

    [GeneratedRegex(@"(?im)\b(?:cookie|authorization)\s*:\s*[^\r\n]+")]
    private static partial Regex CredentialHeaderRegex();
}
