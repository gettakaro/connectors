// Ban end times: the ISO 8601 text Takaro sends as banPlayer's expiresAt, read without SourceMod's
// ParseTime (which throws on bad input and keeps only 32 bits). No SourceMod natives, so the unit
// test plugin can include it alone.

#if defined _takaro_source_bantime_included
  #endinput
#endif
#define _takaro_source_bantime_included

enum BanTime
{
  BanTime_Invalid = 0, // not an ISO 8601 date: never a ban
  BanTime_At,          // a moment that fits a Unix time in 32 bits
  BanTime_FarFuture    // from 2038 on: Unix time in a SourcePawn int ends there (Takaro's permanent ban is year 3021)
};

static bool BanTimeDigits(const char[] text, int start, int count, int &value)
{
  value = 0;
  for (int i = start; i < start + count; i++) {
    if (text[i] < '0' || text[i] > '9') {
      return false;
    }
    value = value * 10 + (text[i] - '0');
  }
  return true;
}

static bool BanTimeLeapYear(int year)
{
  return (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;
}

// Days from 1970-01-01 to a date of the proleptic Gregorian calendar.
static int BanTimeDaysFromCivil(int year, int month, int day)
{
  if (month <= 2) {
    year--;
  }
  int era = (year >= 0 ? year : year - 399) / 400;
  int yearOfEra = year - era * 400;
  int dayOfYear = (153 * (month > 2 ? month - 3 : month + 9) + 2) / 5 + day - 1;
  int dayOfEra = yearOfEra * 365 + yearOfEra / 4 - yearOfEra / 100 + dayOfYear;
  return era * 146097 + dayOfEra - 719468;
}

// Reads YYYY-MM-DD, optionally followed by [T ]HH:MM[:SS[.fraction]] and Z or +HH:MM / -HH:MM / +HHMM.
// No zone means UTC. Anything else, trailing text included, is BanTime_Invalid.
stock BanTime ParseBanTime(const char[] text, int &unixTime)
{
  unixTime = 0;
  int length = strlen(text);
  int year, month, day, hour, minute, second, offsetHours, offsetMinutes;
  if (length < 10 || !BanTimeDigits(text, 0, 4, year) || text[4] != '-' || !BanTimeDigits(text, 5, 2, month)
    || text[7] != '-' || !BanTimeDigits(text, 8, 2, day)) {
    return BanTime_Invalid;
  }

  int offsetSeconds = 0;
  int i = 10;
  if (i < length) {
    if ((text[i] != 'T' && text[i] != 't' && text[i] != ' ') || i + 6 > length
      || !BanTimeDigits(text, i + 1, 2, hour) || text[i + 3] != ':' || !BanTimeDigits(text, i + 4, 2, minute)) {
      return BanTime_Invalid;
    }
    i += 6;
    if (i < length && text[i] == ':') {
      if (i + 3 > length || !BanTimeDigits(text, i + 1, 2, second)) {
        return BanTime_Invalid;
      }
      i += 3;
      if (i < length && text[i] == '.') {
        int fractionStart = ++i;
        while (i < length && text[i] >= '0' && text[i] <= '9') {
          i++;
        }
        if (i == fractionStart) {
          return BanTime_Invalid;
        }
      }
    }
    if (i < length) {
      if (text[i] == 'Z' || text[i] == 'z') {
        i++;
      } else if (text[i] == '+' || text[i] == '-') {
        int sign = text[i] == '-' ? -1 : 1;
        if (!BanTimeDigits(text, i + 1, 2, offsetHours)) {
          return BanTime_Invalid;
        }
        int at = i + 3;
        if (at < length && text[at] == ':') {
          at++;
        }
        if (at + 2 > length || !BanTimeDigits(text, at, 2, offsetMinutes) || offsetHours > 23 || offsetMinutes > 59) {
          return BanTime_Invalid;
        }
        offsetSeconds = sign * (offsetHours * 3600 + offsetMinutes * 60);
        i = at + 2;
      } else {
        return BanTime_Invalid;
      }
    }
    if (i != length) {
      return BanTime_Invalid;
    }
  }

  static const int daysInMonth[] = { 31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31 };
  if (month < 1 || month > 12 || day < 1 || hour > 23 || minute > 59 || second > 59) {
    return BanTime_Invalid;
  }
  int monthDays = daysInMonth[month - 1] + (month == 2 && BanTimeLeapYear(year) ? 1 : 0);
  if (day > monthDays) {
    return BanTime_Invalid;
  }

  if (year >= 2038) {
    return BanTime_FarFuture;
  }
  if (year < 1970) {
    unixTime = 0; // long past; the caller treats it like any past time
    return BanTime_At;
  }
  unixTime = BanTimeDaysFromCivil(year, month, day) * 86400 + hour * 3600 + minute * 60 + second - offsetSeconds;
  return BanTime_At;
}
