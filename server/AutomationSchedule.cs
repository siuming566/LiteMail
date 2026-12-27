interface IAutomationClock
{
    DateTimeOffset UtcNow { get; }
}

sealed class SystemAutomationClock : IAutomationClock
{
    public static readonly SystemAutomationClock Instance = new();
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

sealed class ManualAutomationClock(DateTimeOffset initial) : IAutomationClock
{
    public DateTimeOffset UtcNow { get; set; } = initial;
}

static class AutomationSchedule
{
    public static TimeZoneInfo ResolveTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Utc;
        if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var tz)) return tz;
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var winId) &&
            TimeZoneInfo.TryFindSystemTimeZoneById(winId, out var winTz)) return winTz;
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var ianaId) &&
            TimeZoneInfo.TryFindSystemTimeZoneById(ianaId, out var ianaTz)) return ianaTz;
        throw new ArgumentException($"Unsupported time zone: {id}");
    }

    public static bool TryParseLocalTime(string? value, out TimeOnly time)
    {
        time = default;
        return !string.IsNullOrWhiteSpace(value) &&
               TimeOnly.TryParseExact(value.Trim(), "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                   System.Globalization.DateTimeStyles.None, out time);
    }

    public static (DateTimeOffset NextUtc, string OccurrenceKey) ComputeNextOccurrence(
        string frequency, string localTime, TimeZoneInfo tz, DateTimeOffset afterUtc)
    {
        if (!TryParseLocalTime(localTime, out var targetTime))
            throw new ArgumentException($"Invalid local time: {localTime}");
        if (frequency is not ("daily" or "weekdays"))
            throw new ArgumentException($"Unsupported schedule frequency: {frequency}");

        var localNow = TimeZoneInfo.ConvertTime(afterUtc, tz);
        var date = DateOnly.FromDateTime(localNow.DateTime);

        for (int i = 0; i < 14; i++)
        {
            var candidateDate = date.AddDays(i);
            if (frequency == "weekdays" &&
                candidateDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;

            var utc = ResolveLocalToUtc(candidateDate, targetTime, tz);
            if (utc > afterUtc)
            {
                var key = candidateDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                return (utc, key);
            }
        }
        throw new InvalidOperationException("Could not compute next schedule occurrence.");
    }

    // DST-safe conversion:
    // - Nonexistent spring-forward time -> next valid instant after the gap.
    // - Ambiguous fall-back time -> earliest offset (run once, never duplicate).
    public static DateTimeOffset ResolveLocalToUtc(DateOnly date, TimeOnly time, TimeZoneInfo tz)
    {
        var unspecified = DateTime.SpecifyKind(date.ToDateTime(time), DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(unspecified))
        {
            // Advance minute-by-minute past the DST gap (at most 180 minutes).
            for (int m = 1; m <= 180; m++)
            {
                var shifted = unspecified.AddMinutes(m);
                if (!tz.IsInvalidTime(shifted))
                {
                    var offset = tz.GetUtcOffset(shifted);
                    return new DateTimeOffset(shifted, offset).ToUniversalTime();
                }
            }
        }
        if (tz.IsAmbiguousTime(unspecified))
        {
            var offsets = tz.GetAmbiguousTimeOffsets(unspecified);
            var firstOffset = offsets.Max(); // Standard is smaller offset; DST (first occurrence) is larger offset.
            return new DateTimeOffset(unspecified, firstOffset).ToUniversalTime();
        }
        return new DateTimeOffset(unspecified, tz.GetUtcOffset(unspecified)).ToUniversalTime();
    }

    // Strictly before (localNow minus 1 calendar year). Handles leap days (Feb 29 -> Feb 28).
    public static bool IsOlderThanOneCalendarYear(long deliveryEpochMs, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, tz).DateTime;
        var cutoff = localNow.AddYears(-1);
        var localDelivery = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(deliveryEpochMs), tz).DateTime;
        return localDelivery < cutoff;
    }

    public static string LocalDeliveryYearFolder(long deliveryEpochMs, TimeZoneInfo tz)
    {
        var localDelivery = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(deliveryEpochMs), tz);
        return $"year{localDelivery.Year:D4}";
    }

    public static DateTimeOffset StartOfLocalDayUtc(DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, tz);
        var date = DateOnly.FromDateTime(localNow.DateTime);
        return ResolveLocalToUtc(date, TimeOnly.MinValue, tz);
    }

    public static long NextBackoffMs(int attempts, int? retryAfterSeconds = null)
    {
        if (retryAfterSeconds is > 0)
            return Math.Min(retryAfterSeconds.Value, 3600) * 1000L;
        // 1 min, 5 min, 30 min with small deterministic jitter bounded to +/-10%.
        long baseMs = attempts switch
        {
            <= 1 => 60_000L,
            2 => 300_000L,
            _ => 1_800_000L
        };
        var jitter = (Random.Shared.NextDouble() * 0.2 - 0.1) * baseMs;
        return (long)(baseMs + jitter);
    }
}
