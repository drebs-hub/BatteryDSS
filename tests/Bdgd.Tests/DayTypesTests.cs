using System;

using Bdgd.OpenDss;

using Xunit;

namespace Bdgd.Tests;

// Expected values: bdgd2opendss 1.2.5 (model/Count_days.count_day_type, holidays 0.93).
public class DayTypesTests
{
    [Theory]
    [InlineData(2023, new[] { 22, 19, 23, 18, 22, 21, 21, 23, 20, 21, 20, 20 }, new[] { 4, 4, 4, 5, 4, 4, 5, 4, 5, 4, 4, 5 }, new[] { 5, 5, 4, 7, 5, 5, 5, 4, 5, 6, 6, 6 })]
    [InlineData(2024, new[] { 22, 20, 20, 22, 21, 20, 23, 22, 21, 23, 19, 21 }, new[] { 4, 4, 5, 4, 4, 5, 4, 5, 4, 4, 5, 4 }, new[] { 5, 5, 6, 4, 6, 5, 4, 4, 5, 4, 6, 6 })]
    [InlineData(2025, new[] { 22, 20, 20, 20, 21, 20, 23, 21, 22, 23, 19, 22 }, new[] { 4, 4, 5, 4, 5, 4, 4, 5, 4, 4, 5, 4 }, new[] { 5, 4, 6, 6, 5, 6, 4, 5, 4, 4, 6, 5 })]
    public void Counts_match_bdgd2opendss(int year, int[] du, int[] sa, int[] doTotal)
    {
        var days = DayTypes.ForYear(year);
        for (int m = 1; m <= 12; m++)
        {
            Assert.Equal(du[m - 1], days.Count("DU", m));
            Assert.Equal(sa[m - 1], days.Count("SA", m));
            Assert.Equal(doTotal[m - 1], days.Count("DO", m));
            Assert.Equal(DateTime.DaysInMonth(year, m), days.Count("DU", m) + days.Count("SA", m) + days.Count("DO", m));
        }
    }

    [Theory]
    [InlineData(2023, 4, 9)]
    [InlineData(2024, 3, 31)]
    [InlineData(2025, 4, 20)]
    public void Easter(int year, int month, int day) => Assert.Equal(new DateTime(year, month, day), DayTypes.EasterSunday(year));

    [Fact]
    public void Black_awareness_day_is_national_from_2024()
    {
        Assert.DoesNotContain(new DateTime(2023, 11, 20), DayTypes.Holidays(2023));
        Assert.Contains(new DateTime(2024, 11, 20), DayTypes.Holidays(2024));
    }
}
