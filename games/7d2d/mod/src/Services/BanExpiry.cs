using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Takaro.Services
{
    /// <summary>
    /// Converts between Takaro's absolute UTC ban timestamps and the server-local
    /// wall-clock deadlines used by Seven Days to Die's AdminBlacklist.
    /// </summary>
    public static class BanExpiry
    {
        // Only the ISO 8601 shape Takaro sends: DateTimeOffset.TryParse alone also
        // takes "10:00", "Jan 5" or a bare number.
        private static readonly Regex Iso8601Shape = new Regex(
            @"^\d{4}-\d{2}-\d{2}([T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?)?$"
        );

        public static bool TryCreateGameDeadline(
            string expiresAt,
            DateTimeOffset utcNow,
            TimeZoneInfo gameTimeZone,
            out DateTime gameDeadline,
            out string error
        )
        {
            gameDeadline = default(DateTime);
            error = string.Empty;

            // A time without an offset is UTC, never the server's own time zone.
            if (
                expiresAt == null
                || !Iso8601Shape.IsMatch(expiresAt)
                || !DateTimeOffset.TryParse(
                    expiresAt,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out DateTimeOffset absoluteDeadline
                )
            )
            {
                error = "Invalid ban expiration timestamp";
                return false;
            }

            DateTimeOffset utcDeadline = absoluteDeadline.ToUniversalTime();
            if (utcDeadline <= utcNow.ToUniversalTime())
            {
                error = "Ban expiration must be in the future";
                return false;
            }

            DateTimeOffset localDeadline = TimeZoneInfo.ConvertTime(utcDeadline, gameTimeZone);
            gameDeadline = DateTime.SpecifyKind(localDeadline.DateTime, DateTimeKind.Unspecified);
            return true;
        }

        public static string ToTakaroUtc(DateTime gameDeadline, TimeZoneInfo gameTimeZone)
        {
            DateTime localWallClock = DateTime.SpecifyKind(gameDeadline, DateTimeKind.Unspecified);
            DateTime utcDeadline = TimeZoneInfo.ConvertTimeToUtc(localWallClock, gameTimeZone);
            return utcDeadline.ToString("o", CultureInfo.InvariantCulture);
        }
    }
}
