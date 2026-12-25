namespace NvrGateway.Core;

/// <summary>
/// 设备校时用到的日期换算辅助：UTC 与设备本地时间换算、时区偏移取整以及
/// 按"每月第几个星期几"规则解析夏令时起止时间。不依赖任何厂商 SDK。
/// </summary>
internal static class DeviceTimeMath
{
    /// <summary>把网关 UTC 时间截断到秒，得到不带时区的 UTC 墙上时间。</summary>
    public static DateTime TruncateToUtcSecond(DateTimeOffset utcNow)
    {
        var utc = utcNow.ToUniversalTime();
        return new DateTime(
            utc.Year,
            utc.Month,
            utc.Day,
            utc.Hour,
            utc.Minute,
            utc.Second,
            DateTimeKind.Unspecified);
    }

    /// <summary>把设备本地墙上时间与偏移组合为带偏移的时间点。</summary>
    public static DateTimeOffset AtOffset(DateTime localWall, TimeSpan offset)
        => new(localWall, offset);

    /// <summary>把时间差四舍五入到 15 分钟，用于从设备本地时间与 UTC 差值推导时区偏移。</summary>
    public static TimeSpan RoundToQuarterHour(TimeSpan value)
    {
        var quarterTicks = TimeSpan.TicksPerMinute * 15;
        var ticks = (long)Math.Round(value.Ticks / (double)quarterTicks, MidpointRounding.AwayFromZero)
                    * quarterTicks;
        return TimeSpan.FromTicks(ticks);
    }

    /// <summary>
    /// 解析某年某月按"N 个星期几"规则指定的时间点。
    /// weekIndex 为 0 基（0=第一个，3=第四个，4=最后一周），dayOfWeek 以周日为 0。
    /// </summary>
    public static DateTime ResolveMonthlyPoint(
        int year,
        int month,
        int weekIndex,
        int dayOfWeek,
        int hour,
        int minute)
    {
        var normalizedDayOfWeek = ((dayOfWeek % 7) + 7) % 7;
        hour = Math.Clamp(hour, 0, 23);
        minute = Math.Clamp(minute, 0, 59);

        var daysInMonth = DateTime.DaysInMonth(year, month);
        int day;
        if (weekIndex >= 4)
        {
            // 最后一周：取该月最后一次出现的星期几。
            var lastDayOfWeek = (int)new DateTime(year, month, daysInMonth).DayOfWeek;
            var back = (lastDayOfWeek - normalizedDayOfWeek + 7) % 7;
            day = daysInMonth - back;
        }
        else
        {
            var firstDayOfWeek = (int)new DateTime(year, month, 1).DayOfWeek;
            var forward = (normalizedDayOfWeek - firstDayOfWeek + 7) % 7;
            day = 1 + forward + (Math.Max(0, weekIndex) * 7);
        }

        return new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
    }

    /// <summary>
    /// 判断时间点是否落在 [begin, end) 区间内；begin 晚于 end 时按跨年区间处理（南半球夏令时）。
    /// </summary>
    public static bool IsWithinWindow(DateTime point, DateTime begin, DateTime end)
        => begin <= end
            ? point >= begin && point < end
            : point >= begin || point < end;
}
