using System.Globalization;
using System.Numerics;
using System.Text;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>Go's dates and durations: a layout is the moment 2006-01-02 15:04:05 written as wanted. All in UTC.</summary>
internal static class GoDates
{
    private static readonly string[] Elements =
    [
        "January",
        "Jan",
        "Monday",
        "Mon",
        "MST",
        "2006",
        "-07:00:00",
        "-07:00",
        "-070000",
        "-0700",
        "-07",
        "Z07:00:00",
        "Z07:00",
        "Z070000",
        "Z0700",
        "Z07",
        "002",
        "01",
        "02",
        "03",
        "04",
        "05",
        "06",
        "15",
        "__2",
        "_2",
        "PM",
        "pm",
        "1",
        "2",
        "3",
        "4",
        "5",
    ];

    /// <summary>The next element of a layout: what stands before it, and itself ("" at the end).</summary>
    private static (string Before, string Element) Next(string layout, int at)
    {
        for (var start = at; start < layout.Length; start++)
        {
            var rest = layout.AsSpan(start);
            if (rest[0] is '.' or ',' && rest.Length > 1 && rest[1] is '0' or '9')
            {
                var end = 1;
                while (end < rest.Length && rest[end] == rest[1])
                {
                    end++;
                }

                if (end == rest.Length || !char.IsAsciiDigit(rest[end]))
                {
                    return (layout[at..start], rest[..end].ToString());
                }
            }

            foreach (var element in Elements)
            {
                // "Jan" and "Mon" are not elements at the start of a longer word in small letters
                if (
                    rest.StartsWith(element, StringComparison.Ordinal)
                    && !(element is "Jan" or "Mon" && rest.Length > 3 && char.IsAsciiLetterLower(rest[3]))
                    && !(element is "_2" && rest.StartsWith("_2006", StringComparison.Ordinal))
                )
                {
                    return (layout[at..start], element);
                }
            }
        }

        return (layout[at..], "");
    }

    public static string Format(DateTime time, string layout)
    {
        var text = new StringBuilder();
        for (var at = 0; at < layout.Length; )
        {
            var (before, element) = Next(layout, at);
            text.Append(before).Append(Write(time, element));
            at += before.Length + element.Length;
        }

        return text.ToString();
    }

    private static string Write(DateTime time, string element)
    {
        var hour = time.Hour % 12 is 0 ? 12 : time.Hour % 12;
        return element switch
        {
            "" => "",
            "2006" => Number(time.Year, "0000"),
            "06" => Number(time.Year % 100, "00"),
            "January" => time.ToString("MMMM", CultureInfo.InvariantCulture),
            "Jan" => time.ToString("MMM", CultureInfo.InvariantCulture),
            "01" => Number(time.Month, "00"),
            "1" => Number(time.Month, "0"),
            "Monday" => time.DayOfWeek.ToString(),
            "Mon" => time.DayOfWeek.ToString()[..3],
            "02" => Number(time.Day, "00"),
            "_2" => Number(time.Day, "0").PadLeft(2),
            "2" => Number(time.Day, "0"),
            "002" => Number(time.DayOfYear, "000"),
            "__2" => Number(time.DayOfYear, "0").PadLeft(3),
            "15" => Number(time.Hour, "00"),
            "03" => Number(hour, "00"),
            "3" => Number(hour, "0"),
            "04" => Number(time.Minute, "00"),
            "4" => Number(time.Minute, "0"),
            "05" => Number(time.Second, "00"),
            "5" => Number(time.Second, "0"),
            "PM" => time.Hour >= 12 ? "PM" : "AM",
            "pm" => time.Hour >= 12 ? "pm" : "am",
            "MST" => "UTC",
            ['Z', ..] => "Z",
            ['-', .. var zone] => "+" + zone.Replace('7', '0'),
            _ => Fraction(time, element),
        };
    }

    private static string Number(int number, string format) => number.ToString(format, CultureInfo.InvariantCulture);

    private static string Fraction(DateTime time, string element)
    {
        var digits = (time.Ticks % TimeSpan.TicksPerSecond).ToString("0000000", CultureInfo.InvariantCulture) + "00";
        digits = digits.PadRight(element.Length, '0')[..(element.Length - 1)];
        if (element[1] is '9')
        {
            digits = digits.TrimEnd('0');
        }

        return digits.Length is 0 ? "" : element[0] + digits;
    }

    /// <summary>A date in a layout; null when it does not fit.</summary>
    public static DateTime? Parse(string layout, string text)
    {
        var (year, month, day, hour, minute, second) = (0, 1, 1, 0, 0, 0);
        bool? afternoon = null;
        var position = 0;
        for (var at = 0; at < layout.Length; )
        {
            var (before, element) = Next(layout, at);
            at += before.Length + element.Length;
            if (!text.AsSpan(position).StartsWith(before))
            {
                return null;
            }

            position += before.Length;
            var rest = text.AsSpan(position);
            switch (element)
            {
                case "":
                    continue;
                case "PM" or "pm":
                    if (rest.StartsWith(element is "PM" ? "PM" : "pm"))
                    {
                        afternoon = true;
                    }
                    else if (rest.StartsWith(element is "PM" ? "AM" : "am"))
                    {
                        afternoon = false;
                    }
                    else
                    {
                        return null;
                    }

                    position += 2;
                    continue;
                case "January" or "Jan" or "Monday" or "Mon":
                    var names = CultureInfo.InvariantCulture.DateTimeFormat;
                    var list = element switch
                    {
                        "January" => names.MonthNames[..12],
                        "Jan" => names.AbbreviatedMonthNames[..12],
                        "Monday" => names.DayNames,
                        _ => names.AbbreviatedDayNames,
                    };
                    var remains = rest.ToString();
                    var found = Array.FindIndex(
                        list,
                        name => remains.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                    );
                    if (found < 0)
                    {
                        return null;
                    }

                    position += list[found].Length;
                    month = element[0] is 'J' ? found + 1 : month;
                    continue;
                case "Z07:00" or "Z0700" or "Z07" or "MST":
                    var utc = element is "MST" ? "UTC" : "Z";
                    if (!text.AsSpan(position).StartsWith(utc))
                    {
                        throw HelmException.Unsupported("a date with a time zone other than UTC");
                    }

                    position += utc.Length;
                    continue;
            }

            var (least, most) = element switch
            {
                "2006" => (4, 4),
                "06" or "01" or "02" or "03" or "04" or "05" => (2, 2),
                "15" or "1" or "2" or "3" or "4" or "5" => (1, 2),
                _ => throw HelmException.Unsupported($"reading a date with the layout element {element}"),
            };
            least = element is "15" ? 2 : least;
            var end = position;
            while (end < text.Length && end - position < most && char.IsAsciiDigit(text[end]))
            {
                end++;
            }

            if (end - position < least)
            {
                return null;
            }

            var number = int.Parse(text.AsSpan(position, end - position), CultureInfo.InvariantCulture);
            position = end;
            switch (element)
            {
                case "2006":
                    year = number;
                    break;
                case "06":
                    year = number >= 69 ? 1900 + number : 2000 + number;
                    break;
                case "01" or "1":
                    month = number;
                    break;
                case "02" or "2":
                    day = number;
                    break;
                case "15" or "03" or "3":
                    hour = number;
                    break;
                case "04" or "4":
                    minute = number;
                    break;
                default:
                    second = number;
                    // Go reads a fraction after the seconds without being asked
                    if (position < text.Length && text[position] is '.' or ',')
                    {
                        throw HelmException.Unsupported("reading a date with parts of a second");
                    }

                    break;
            }
        }

        if (afternoon is { } late)
        {
            hour = hour is 12 ? 0 : hour;
            hour += late ? 12 : 0;
        }

        if (position != text.Length || month is < 1 or > 12 || hour > 23 || minute > 59 || second > 59)
        {
            return null;
        }

        if (year is 0)
        {
            throw HelmException.Unsupported("a date without a year");
        }

        return day < 1 || day > DateTime.DaysInMonth(year, month)
            ? null
            : new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc);
    }

    /// <summary>1h30m, -1.5h, 300ms as nanoseconds; null when it is no duration.</summary>
    public static long? Duration(string text)
    {
        var rest = text.AsSpan(text is ['+' or '-', ..] ? 1 : 0);
        if (rest is "0")
        {
            return 0;
        }

        var total = BigInteger.Zero;
        if (rest.IsEmpty)
        {
            return null;
        }

        while (!rest.IsEmpty)
        {
            var end = rest.IndexOfAnyExcept("0123456789.");
            if (end <= 0 || rest[..end].Count('.') > 1 || rest[..end] is "." || end > 40)
            {
                return null;
            }

            var number = rest[..end].ToString();
            rest = rest[end..];
            end = rest.IndexOfAny("0123456789.");
            var unit = end < 0 ? rest : rest[..end];
            BigInteger scale = unit switch
            {
                "ns" => 1,
                "us" or "\u00B5s" or "\u03BCs" => 1000,
                "ms" => 1_000_000,
                "s" => 1_000_000_000,
                "m" => 60_000_000_000,
                "h" => 3_600_000_000_000,
                _ => 0,
            };
            if (scale.IsZero)
            {
                return null;
            }

            rest = rest[unit.Length..];
            var point = number.IndexOf('.', StringComparison.Ordinal);
            var decimals = point < 0 ? 0 : number.Length - point - 1;
            var digits = BigInteger.Parse(
                number.Replace(".", "", StringComparison.Ordinal),
                CultureInfo.InvariantCulture
            );
            total += digits * scale / BigInteger.Pow(10, decimals);
        }

        total = text is ['-', ..] ? -total : total;
        return total >= long.MinValue && total <= long.MaxValue ? (long)total : null;
    }

    /// <summary>A duration as Go prints it: 1h2m3s, 1.5s, 0s.</summary>
    public static string Duration(long nanoseconds)
    {
        if (nanoseconds is 0)
        {
            return "0s";
        }

        var sign = nanoseconds < 0 ? "-" : "";
        var size = Math.Abs((decimal)nanoseconds);
        if (size < 1_000_000_000)
        {
            var (scale, unit) = size switch
            {
                < 1000 => (1m, "ns"),
                < 1_000_000 => (1000m, "\u00B5s"),
                _ => (1_000_000m, "ms"),
            };
            return sign + (size / scale).ToString("0.#########", CultureInfo.InvariantCulture) + unit;
        }

        var seconds = size / 1_000_000_000m;
        var minutes = decimal.Floor(seconds / 60);
        var hours = decimal.Floor(minutes / 60);
        var text = (seconds % 60).ToString("0.#########", CultureInfo.InvariantCulture) + "s";
        if (minutes > 0)
        {
            text = (minutes % 60).ToString("0", CultureInfo.InvariantCulture) + "m" + text;
        }

        return sign + (hours > 0 ? hours.ToString("0", CultureInfo.InvariantCulture) + "h" : "") + text;
    }

    private const ulong Second = 1_000_000_000;

    /// <summary>sprig's durationRound: only the largest unit, 3mo or 5d.</summary>
    public static string Round(long nanoseconds)
    {
        var size = nanoseconds < 0 ? unchecked(0UL - (ulong)nanoseconds) : (ulong)nanoseconds;
        foreach (
            var (unit, name) in new (ulong, string)[]
            {
                (Second * 3600 * 24 * 365, "y"),
                (Second * 3600 * 24 * 30, "mo"),
                (Second * 3600 * 24, "d"),
                (Second * 3600, "h"),
                (Second * 60, "m"),
                (Second, "s"),
            }
        )
        {
            if (size > unit)
            {
                return (size / unit).ToString(CultureInfo.InvariantCulture) + name;
            }
        }

        return "0s";
    }
}
