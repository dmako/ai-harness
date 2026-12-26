using System.Collections.Frozen;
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

    /// <summary>The elements that stand for a part of the moment; zones and fractions are read from their letters.</summary>
    private static readonly FrozenDictionary<string, Func<DateTime, string>> Writers = new Dictionary<
        string,
        Func<DateTime, string>
    >
    {
        ["2006"] = time => Number(time.Year, "0000"),
        ["06"] = time => Number(time.Year % 100, "00"),
        ["January"] = time => time.ToString("MMMM", CultureInfo.InvariantCulture),
        ["Jan"] = time => time.ToString("MMM", CultureInfo.InvariantCulture),
        ["01"] = time => Number(time.Month, "00"),
        ["1"] = time => Number(time.Month, "0"),
        ["Monday"] = time => time.DayOfWeek.ToString(),
        ["Mon"] = time => time.DayOfWeek.ToString()[..3],
        ["02"] = time => Number(time.Day, "00"),
        ["_2"] = time => Number(time.Day, "0").PadLeft(2),
        ["2"] = time => Number(time.Day, "0"),
        ["002"] = time => Number(time.DayOfYear, "000"),
        ["__2"] = time => Number(time.DayOfYear, "0").PadLeft(3),
        ["15"] = time => Number(time.Hour, "00"),
        ["03"] = time => Number(HalfDayHour(time), "00"),
        ["3"] = time => Number(HalfDayHour(time), "0"),
        ["04"] = time => Number(time.Minute, "00"),
        ["4"] = time => Number(time.Minute, "0"),
        ["05"] = time => Number(time.Second, "00"),
        ["5"] = time => Number(time.Second, "0"),
        ["PM"] = time => time.Hour >= 12 ? "PM" : "AM",
        ["pm"] = time => time.Hour >= 12 ? "pm" : "am",
        ["MST"] = _ => "UTC",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static string Write(DateTime time, string element) =>
        element switch
        {
            "" => "",
            ['Z', ..] => "Z",
            ['-', .. var zone] => "+" + zone.Replace('7', '0'),
            _ when Writers.TryGetValue(element, out var write) => write(time),
            _ => Fraction(time, element),
        };

    private static int HalfDayHour(DateTime time) => time.Hour % 12 is 0 ? 12 : time.Hour % 12;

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
        var reading = new DateReading(text);
        for (var at = 0; at < layout.Length; )
        {
            var (before, element) = Next(layout, at);
            at += before.Length + element.Length;
            if (!reading.Literal(before) || !reading.Element(element))
            {
                return null;
            }
        }

        return reading.Date();
    }

    /// <summary>What has been read of a date so far; false and null say the text does not fit the layout.</summary>
    private struct DateReading(string text)
    {
        private int _position;
        private int _year;
        private int _month = 1;
        private int _day = 1;
        private int _hour;
        private int _minute;
        private int _second;
        private bool? _afternoon;

        public bool Literal(string expected)
        {
            if (!text.AsSpan(_position).StartsWith(expected))
            {
                return false;
            }

            _position += expected.Length;
            return true;
        }

        public bool Element(string element) =>
            element switch
            {
                "" => true,
                "PM" or "pm" => HalfDay(element),
                "January" or "Jan" or "Monday" or "Mon" => Name(element),
                "Z07:00" or "Z0700" or "Z07" or "MST" => Zone(element),
                _ => Digits(element),
            };

        private bool HalfDay(string element)
        {
            var rest = text.AsSpan(_position);
            if (rest.StartsWith(element is "PM" ? "PM" : "pm"))
            {
                _afternoon = true;
            }
            else if (rest.StartsWith(element is "PM" ? "AM" : "am"))
            {
                _afternoon = false;
            }
            else
            {
                return false;
            }

            _position += 2;
            return true;
        }

        /// <summary>The name of a month or a day; only a month's says something about the date.</summary>
        private bool Name(string element)
        {
            var names = CultureInfo.InvariantCulture.DateTimeFormat;
            var list = element switch
            {
                "January" => names.MonthNames[..12],
                "Jan" => names.AbbreviatedMonthNames[..12],
                "Monday" => names.DayNames,
                _ => names.AbbreviatedDayNames,
            };
            var remains = text[_position..];
            var found = Array.FindIndex(list, name => remains.StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (found < 0)
            {
                return false;
            }

            _position += list[found].Length;
            _month = element[0] is 'J' ? found + 1 : _month;
            return true;
        }

        private bool Zone(string element)
        {
            if (!Literal(element is "MST" ? "UTC" : "Z"))
            {
                throw HelmException.Unsupported("a date with a time zone other than UTC");
            }

            return true;
        }

        private bool Digits(string element)
        {
            var (least, most) = Width(element);
            var end = _position;
            while (end < text.Length && end - _position < most && char.IsAsciiDigit(text[end]))
            {
                end++;
            }

            if (end - _position < least)
            {
                return false;
            }

            var number = int.Parse(text.AsSpan(_position, end - _position), CultureInfo.InvariantCulture);
            _position = end;
            Set(element, number);
            return true;
        }

        private static (int Least, int Most) Width(string element) =>
            element switch
            {
                "2006" => (4, 4),
                "06" or "01" or "02" or "03" or "04" or "05" or "15" => (2, 2),
                "1" or "2" or "3" or "4" or "5" => (1, 2),
                _ => throw HelmException.Unsupported($"reading a date with the layout element {element}"),
            };

        private void Set(string element, int number)
        {
            switch (element)
            {
                case "2006":
                    _year = number;
                    break;
                case "06":
                    _year = number >= 69 ? 1900 + number : 2000 + number;
                    break;
                case "01" or "1":
                    _month = number;
                    break;
                case "02" or "2":
                    _day = number;
                    break;
                case "15" or "03" or "3":
                    _hour = number;
                    break;
                case "04" or "4":
                    _minute = number;
                    break;
                default:
                    Seconds(number);
                    break;
            }
        }

        private void Seconds(int number)
        {
            _second = number;
            // Go reads a fraction after the seconds without being asked
            if (_position < text.Length && text[_position] is '.' or ',')
            {
                throw HelmException.Unsupported("reading a date with parts of a second");
            }
        }

        public readonly DateTime? Date()
        {
            var hour = _hour;
            if (_afternoon is { } late)
            {
                hour = hour is 12 ? 0 : hour;
                hour += late ? 12 : 0;
            }

            if (_position != text.Length || _month is < 1 or > 12 || hour > 23 || _minute > 59 || _second > 59)
            {
                return null;
            }

            if (_year is 0)
            {
                throw HelmException.Unsupported("a date without a year");
            }

            return _day < 1 || _day > DateTime.DaysInMonth(_year, _month)
                ? null
                : new DateTime(_year, _month, _day, hour, _minute, _second, DateTimeKind.Utc);
        }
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
            if (Term(ref rest) is not { } term)
            {
                return null;
            }

            total += term;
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

    /// <summary>The number and unit at the start, taken off it, as nanoseconds.</summary>
    private static BigInteger? Term(ref ReadOnlySpan<char> rest)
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
        var scale = Nanoseconds(unit);
        if (scale.IsZero)
        {
            return null;
        }

        rest = rest[unit.Length..];
        var point = number.IndexOf('.', StringComparison.Ordinal);
        var decimals = point < 0 ? 0 : number.Length - point - 1;
        var digits = BigInteger.Parse(number.Replace(".", "", StringComparison.Ordinal), CultureInfo.InvariantCulture);
        return digits * scale / BigInteger.Pow(10, decimals);
    }

    /// <summary>The length of a unit of time; zero for what is none.</summary>
    private static BigInteger Nanoseconds(ReadOnlySpan<char> unit) =>
        unit switch
        {
            "ns" => 1,
            "us" or "\u00B5s" or "\u03BCs" => 1000,
            "ms" => 1_000_000,
            "s" => 1_000_000_000,
            "m" => 60_000_000_000,
            "h" => 3_600_000_000_000,
            _ => 0,
        };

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
