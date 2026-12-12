using System.Globalization;

namespace EasyGet.ViewModels;

internal static class DownloadSchedule
{
    internal static bool TryParse(
        string text,
        DateTimeOffset now,
        TimeZoneInfo timeZone,
        out DateTimeOffset scheduledStart,
        out string error)
    {
        scheduledStart = default;
        error = "";
        var formats = new[]
        {
            "yyyy-MM-dd HH:mm",
            "yyyy/M/d H:mm",
            "yyyy-M-d H:mm"
        };
        if (!DateTime.TryParseExact(
                text?.Trim(),
                formats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var localTime))
        {
            error = "请输入有效时间，例如 2026-07-29 18:30。";
            return false;
        }

        localTime = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(localTime))
        {
            error = "该本地时间不存在，请避开夏令时切换时段。";
            return false;
        }

        scheduledStart = new DateTimeOffset(localTime, timeZone.GetUtcOffset(localTime));
        if (scheduledStart <= now)
        {
            error = "计划时间必须晚于当前时间。";
            return false;
        }

        return true;
    }
}
