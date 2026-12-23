using System.Globalization;

namespace StravaSync.Core;

/// <summary>Turns the stored Strava activities into card sentences and numeric stats.</summary>
public static class CardFormatter
{
    /// <summary>Number of weeks the portfolio chart shows, including the current week.</summary>
    public const int ChartWeeks = 12;

    /// <summary>Best road efforts. Strava's activity list does not carry PRs, so keep them here.</summary>
    public const string BestEfforts =
        "Best efforts: 5K in 24:15, 10K in 49:19 and a half marathon in 1:46:21.";

    public static CardPayload Build(IEnumerable<StravaActivity> activities, int year, DateTime utcNow)
    {
        var runs = new List<StravaActivity>();
        var rides = new List<StravaActivity>();
        var strength = new List<StravaActivity>();

        foreach (var activity in activities)
        {
            switch (ActivityClassifier.Classify(activity))
            {
                case ActivityKind.Run:
                    runs.Add(activity);
                    break;
                case ActivityKind.Ride:
                    rides.Add(activity);
                    break;
                case ActivityKind.Strength:
                    strength.Add(activity);
                    break;
            }
        }

        var runsThisYear = runs.Where(a => a.StartDateLocal.Year == year).ToList();
        var strengthThisYear = strength.Where(a => a.StartDateLocal.Year == year).ToList();

        var fitness =
            $"{strengthThisYear.Count} weight-training sessions in {year}, " +
            $"{FormatDuration(strengthThisYear.Sum(a => a.MovingTimeSeconds))} in total. " +
            $"On the bike: {rides.Count} rides and {FormatKm(rides.Sum(a => a.DistanceMeters))} km all time.";

        var runner =
            $"{runs.Count} runs and {FormatKm(runs.Sum(a => a.DistanceMeters))} km on Strava all time, " +
            $"{FormatKm(runsThisYear.Sum(a => a.DistanceMeters))} km of it in {year}. {BestEfforts}";

        return new CardPayload
        {
            UpdatedAt = utcNow.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            Source = "strava",
            Cards = new Dictionary<string, string>
            {
                ["fitness"] = fitness,
                ["runner"] = runner,
            },
            Stats = new StravaStats
            {
                Year = year,
                StrengthSessions = strengthThisYear.Count,
                StrengthSeconds = strengthThisYear.Sum(a => a.MovingTimeSeconds),
                Runs = runs.Count,
                RunKm = Km(runs.Sum(a => a.DistanceMeters)),
                RunKmThisYear = Km(runsThisYear.Sum(a => a.DistanceMeters)),
                Rides = rides.Count,
                RideKm = Km(rides.Sum(a => a.DistanceMeters)),
                BestEfforts =
                [
                    new BestEffort { Label = "5K", Time = "24:15" },
                    new BestEffort { Label = "10K", Time = "49:19" },
                    new BestEffort { Label = "Half", Time = "1:46:21" },
                ],
                Weeks = BuildWeeks(runs, rides, strength, utcNow),
            },
        };
    }

    /// <summary>Counts activities per week for the last <see cref="ChartWeeks"/> weeks, oldest first.</summary>
    private static List<WeekStat> BuildWeeks(
        IEnumerable<StravaActivity> runs,
        IEnumerable<StravaActivity> rides,
        IEnumerable<StravaActivity> strength,
        DateTime utcNow)
    {
        var thisWeek = StartOfWeek(utcNow.Date);
        var firstWeek = thisWeek.AddDays(-7 * (ChartWeeks - 1));

        var buckets = new int[ChartWeeks, 3]; // runs, rides, strength

        void Add(IEnumerable<StravaActivity> items, int slot)
        {
            foreach (var activity in items)
            {
                var index = (StartOfWeek(activity.StartDateLocal.Date) - firstWeek).Days / 7;
                if (index >= 0 && index < ChartWeeks)
                {
                    buckets[index, slot]++;
                }
            }
        }

        Add(runs, 0);
        Add(rides, 1);
        Add(strength, 2);

        var weeks = new List<WeekStat>(ChartWeeks);
        for (var i = 0; i < ChartWeeks; i++)
        {
            weeks.Add(new WeekStat
            {
                Start = firstWeek.AddDays(i * 7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Runs = buckets[i, 0],
                Rides = buckets[i, 1],
                Strength = buckets[i, 2],
            });
        }

        return weeks;
    }

    private static DateTime StartOfWeek(DateTime date)
    {
        var offset = ((int)date.DayOfWeek + 6) % 7; // Monday = 0
        return date.Date.AddDays(-offset);
    }

    private static double Km(double metres) =>
        Math.Round(metres / 1000.0, 1, MidpointRounding.AwayFromZero);

    public static string FormatKm(double metres) =>
        Km(metres).ToString("0.0", CultureInfo.InvariantCulture);

    public static string FormatDuration(double seconds)
    {
        var hours = (int)(seconds / 3600);
        var minutes = (int)Math.Round((seconds % 3600) / 60.0, MidpointRounding.AwayFromZero);
        if (minutes == 60)
        {
            hours++;
            minutes = 0;
        }

        return $"{hours}h {minutes}m";
    }
}
