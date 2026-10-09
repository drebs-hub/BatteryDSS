using System;
using System.Collections.Generic;
using System.Linq;

namespace Bdgd.OpenDss;

// Days of each type per month, as in bdgd2opendss (model/Count_days.py) and the ANEEL ProgGeoPerdas:
// DU = weekdays minus the holidays on weekdays; SA = Saturdays; DO = Sundays plus the holidays on weekdays.
// Holidays: the national ones of the Python "holidays" package (Brazil) plus Carnival (Tuesday) and Corpus Christi.
public sealed class DayTypes
{
    public static readonly string[] All = ["DU", "SA", "DO"];

    private readonly int[,] days = new int[3, 12];

    public int Year { get; }

    private DayTypes(int year) => Year = year;

    // Days of the type ("DU", "SA" or "DO") in the month (1-12).
    public int Count(string dayType, int month) => days[Index(dayType), month - 1];

    public static DayTypes ForYear(int year)
    {
        var result = new DayTypes(year);
        var holidays = Holidays(year);
        for (int m = 1; m <= 12; m++)
        {
            int weekdays = 0, saturdays = 0, sundays = 0;
            for (int d = 1; d <= DateTime.DaysInMonth(year, m); d++)
            {
                switch (new DateTime(year, m, d).DayOfWeek)
                {
                    case DayOfWeek.Saturday: saturdays++; break;
                    case DayOfWeek.Sunday: sundays++; break;
                    default: weekdays++; break;
                }
            }
            int holidaysOnWeekdays = holidays.Count(h => h.Month == m
                                                         && h.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
            result.days[0, m - 1] = weekdays - holidaysOnWeekdays;
            result.days[1, m - 1] = saturdays;
            result.days[2, m - 1] = sundays + holidaysOnWeekdays;
        }
        return result;
    }

    // Brazilian national holidays (distinct dates).
    public static IReadOnlyList<DateTime> Holidays(int year)
    {
        var easter = EasterSunday(year);
        var list = new List<DateTime>
        {
            new(year, 1, 1),                 // Confraternização Universal
            easter.AddDays(-47),             // Carnaval (terça-feira)
            easter.AddDays(-2),              // Sexta-feira Santa
            new(year, 4, 21),                // Tiradentes
            new(year, 5, 1),                 // Dia do Trabalhador
            easter.AddDays(60),              // Corpus Christi
            new(year, 9, 7),                 // Independência
            new(year, 10, 12),               // Nossa Senhora Aparecida
            new(year, 11, 2),                // Finados
            new(year, 11, 15),               // Proclamação da República
            new(year, 12, 25),               // Natal
        };
        if (year >= 2024) list.Add(new DateTime(year, 11, 20));   // Consciência Negra (Lei 14.759/2023)
        return [.. list.Distinct().Order()];
    }

    // Gregorian Easter (anonymous algorithm, same as Count_days.calcula_carnaval).
    public static DateTime EasterSunday(int year)
    {
        int a = year % 19, b = year / 100, c = year % 100, d = b / 4, e = b % 4;
        int f = (b + 8) / 25, g = (b - f + 1) / 3, h = ((19 * a) + b - d - g + 15) % 30;
        int i = c / 4, k = c % 4, l = (32 + (2 * e) + (2 * i) - h - k) % 7, m = (a + (11 * h) + (22 * l)) / 451;
        int month = (h + l - (7 * m) + 114) / 31, day = ((h + l - (7 * m) + 114) % 31) + 1;
        return new DateTime(year, month, day);
    }

    private static int Index(string dayType) => dayType switch
    {
        "DU" => 0,
        "SA" => 1,
        _ => 2,
    };
}
