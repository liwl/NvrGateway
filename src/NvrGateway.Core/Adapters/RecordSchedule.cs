namespace NvrGateway.Core;

/// <summary>
/// 录像计划中的一段时间，单位为一天内的分钟数；结束时间 1440 表示 24:00。
/// </summary>
public sealed record RecordScheduleSegment(int StartMinute, int EndMinute);

/// <summary>
/// 单日录像计划。AllDay 为 true 时使用全天录像并忽略该日 Segments。
/// </summary>
public sealed record RecordScheduleDay(bool AllDay, IReadOnlyList<RecordScheduleSegment> Segments);

/// <summary>
/// 整周录像计划。Days 固定 7 项，下标 0=周日、1=周一、…、6=周六。
/// </summary>
public sealed record RecordSchedulePlan(bool RecordEnabled, IReadOnlyList<RecordScheduleDay> Days);

/// <summary>
/// 录像计划的规范化、语义比较与审计摘要辅助。
/// </summary>
public static class RecordScheduleRules
{
    public const int DaysPerWeek = 7;
    public const int MinutesPerDay = 1440;
    public const int MaxSegmentsPerDay = 8;

    private static readonly RecordScheduleDay EmptyDay =
        new(false, Array.Empty<RecordScheduleSegment>());

    /// <summary>
    /// 按 HH:MM 严格解析一天内分钟数；结束时间允许 24:00（仅当 allowEndOfDay 为 true）。
    /// </summary>
    public static bool TryParseTimeOfDay(string? text, bool allowEndOfDay, out int minute)
    {
        minute = 0;
        if (string.IsNullOrEmpty(text) || text.Length != 5 || text[2] != ':')
        {
            return false;
        }

        if (!IsDigit(text[0]) || !IsDigit(text[1]) || !IsDigit(text[3]) || !IsDigit(text[4]))
        {
            return false;
        }

        var hour = (text[0] - '0') * 10 + (text[1] - '0');
        var minuteOfHour = (text[3] - '0') * 10 + (text[4] - '0');
        if (minuteOfHour > 59)
        {
            return false;
        }

        if (hour == 24)
        {
            if (!allowEndOfDay || minuteOfHour != 0)
            {
                return false;
            }

            minute = MinutesPerDay;
            return true;
        }

        if (hour > 23)
        {
            return false;
        }

        minute = hour * 60 + minuteOfHour;
        return true;
    }

    public static string FormatTimeOfDay(int minute)
    {
        if (minute == MinutesPerDay)
        {
            return "24:00";
        }

        return $"{minute / 60:00}:{minute % 60:00}";
    }

    /// <summary>归一化单日计划：全天优先并清空分段；单个 00:00-24:00 视为全天；其余按开始时间排序。</summary>
    public static RecordScheduleDay NormalizeDay(RecordScheduleDay? day)
    {
        if (day is null)
        {
            return EmptyDay;
        }

        if (day.AllDay)
        {
            return new RecordScheduleDay(true, Array.Empty<RecordScheduleSegment>());
        }

        var segments = day.Segments ?? Array.Empty<RecordScheduleSegment>();
        if (segments.Count == 0)
        {
            return EmptyDay;
        }

        var sorted = segments
            .OrderBy(segment => segment.StartMinute)
            .ThenBy(segment => segment.EndMinute)
            .ToArray();

        if (sorted.Length == 1 && sorted[0].StartMinute == 0 && sorted[0].EndMinute == MinutesPerDay)
        {
            return new RecordScheduleDay(true, Array.Empty<RecordScheduleSegment>());
        }

        return new RecordScheduleDay(false, sorted);
    }

    /// <summary>返回语义生效的 7 天计划：关闭录像时所有日期都不录像；全天日期忽略分段。</summary>
    public static RecordScheduleDay[] GetEffectiveDays(RecordSchedulePlan? plan)
    {
        var result = new RecordScheduleDay[DaysPerWeek];
        for (var day = 0; day < DaysPerWeek; day++)
        {
            result[day] = EmptyDay;
        }

        if (plan is null || !plan.RecordEnabled)
        {
            return result;
        }

        for (var day = 0; day < DaysPerWeek; day++)
        {
            var dayPlan = plan.Days is not null && day < plan.Days.Count ? plan.Days[day] : null;
            result[day] = NormalizeDay(dayPlan);
        }

        return result;
    }

    public static RecordSchedulePlan Canonicalize(RecordSchedulePlan plan)
        => new(plan.RecordEnabled, GetEffectiveDays(plan));

    public static RecordSchedulePlan CreateEmpty()
        => new(false, new[] { EmptyDay, EmptyDay, EmptyDay, EmptyDay, EmptyDay, EmptyDay, EmptyDay });

    /// <summary>按语义比较两个计划：仅比较生效的 7 天全部录像/分段；关闭录像与空计划等价。</summary>
    public static bool AreEquivalent(RecordSchedulePlan? expected, RecordSchedulePlan? actual)
    {
        var left = GetEffectiveDays(expected);
        var right = GetEffectiveDays(actual);
        for (var day = 0; day < DaysPerWeek; day++)
        {
            var leftDay = left[day];
            var rightDay = right[day];
            if (leftDay.AllDay != rightDay.AllDay)
            {
                return false;
            }

            if (leftDay.AllDay)
            {
                continue;
            }

            if (leftDay.Segments.Count != rightDay.Segments.Count)
            {
                return false;
            }

            for (var index = 0; index < leftDay.Segments.Count; index++)
            {
                if (leftDay.Segments[index].StartMinute != rightDay.Segments[index].StartMinute ||
                    leftDay.Segments[index].EndMinute != rightDay.Segments[index].EndMinute)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>生成审计摘要用的录像计划描述，例如 record=1, 全天=[0,1], 分段=[4:01:20-02:20]。</summary>
    public static string Describe(RecordSchedulePlan? plan)
    {
        if (plan is null)
        {
            return "record=-, 关闭";
        }

        if (!plan.RecordEnabled)
        {
            return "record=0, 关闭";
        }

        var days = GetEffectiveDays(plan);
        var allDay = new List<int>();
        var segments = new List<string>();
        for (var day = 0; day < DaysPerWeek; day++)
        {
            if (days[day].AllDay)
            {
                allDay.Add(day);
                continue;
            }

            foreach (var segment in days[day].Segments)
            {
                segments.Add(
                    $"{day}:{FormatTimeOfDay(segment.StartMinute)}-{FormatTimeOfDay(segment.EndMinute)}");
            }
        }

        return $"record=1, 全天=[{string.Join(",", allDay)}], 分段=[{string.Join(";", segments)}]";
    }

    private static bool IsDigit(char value) => value is >= '0' and <= '9';
}
