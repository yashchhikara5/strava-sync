using System.Globalization;

namespace StravaSync.Core;

/// <summary>Turns the stored Strava activities into card sentences and numeric stats.</summary>
public static class CardFormatter
{
    /// <summary>Number of weeks the portfolio chart shows, including the current week.</summary>
    public const int ChartWeeks = 12;

    /// <summary>
    /// Best road efforts, the single source of truth for both the card
    /// sentence and stats.best_efforts. Strava's activity list does not
    /// carry PRs (they only appear on a detailed single-activity fetch),
    /// so update this list by hand when one falls.
    /// </summary>
    public static IReadOnlyList<BestEffort> BestEffortList { get; } =
    [
        new BestEffort { Label = "5K", Time = "24:15" },
        new BestEffort { Label = "10K", Time = "49:19" },
        new BestEffort { Label = "Half", Time = "1:46:21" },
    ];

    /// <summary>The best-efforts sentence used in the runner card, derived from <see cref="BestEffortList"/>.</summary>
    public static string BestEffortsSentence =>
        "Best efforts: " +
        string.Join(", ", BestEffortList.Take(BestEffortList.Count - 1).Select(Describe)) +
        " and " + Describe(BestEffortList[^1]) + ".";

    private static string Describe(BestEffort effort) =>
        effort.Label == "Half"
            ? $"a half marathon in {effort.Time}"
            : $"{effort.Label} in {effort.Time}";

    // Activities bucket by athlete-local start time, so "this year" and the
    // current week must be computed in the athlete's timezone too, not UTC.
    // Asia/Kolkata has no DST; the fixed offset is the fallback if the tz
    // database is unavailable in the Lambda runtime.
    private static readonly TimeZoneInfo AthleteTimeZone = LoadAthleteTimeZone();

    private static TimeZoneInfo LoadAthleteTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.CreateCustomTimeZone(
                "Asia/Kolkata", TimeSpan.FromMinutes(330), "India Standard Time", "IST");
        }
    }

    /// <summary>Athlete-local wall-clock time for a UTC instant.</summary>
    public static DateTime AthleteLocalNow(DateTime utcNow) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), AthleteTimeZone);

    public static CardPayload Build(IEnumerable<StravaActivity> activities, DateTime utcNow)
    {
        var all = activities.ToList();
        var localNow = AthleteLocalNow(utcNow);
        var year = localNow.Year;

        var runs = new List<StravaActivity>();
        var rides = new List<StravaActivity>();
        var strength = new List<StravaActivity>();
        var other = new List<StravaActivity>();

        foreach (var activity in all)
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
                default:
                    other.Add(activity);
                    break;
            }
        }

        var runsThisYear = runs.Where(a => a.StartDateLocal.Year == year).ToList();
        var strengthThisYear = strength.Where(a => a.StartDateLocal.Year == year).ToList();
        var elevation = runs.Concat(rides).Sum(a => a.TotalElevationGainMeters);
        var elevationThisYear = runsThisYear
            .Concat(rides.Where(a => a.StartDateLocal.Year == year))
            .Sum(a => a.TotalElevationGainMeters);

        var fitness =
            $"{strengthThisYear.Count} weight-training sessions in {year}, " +
            $"{FormatDuration(strengthThisYear.Sum(a => a.MovingTimeSeconds))} in total. " +
            $"On the bike: {rides.Count} rides and {FormatKm(rides.Sum(a => a.DistanceMeters))} km all time.";

        var runner =
            $"{runs.Count} runs and {FormatKm(runs.Sum(a => a.DistanceMeters))} km on Strava all time, " +
            $"{FormatKm(runsThisYear.Sum(a => a.DistanceMeters))} km of it in {year}. {BestEffortsSentence}";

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
                BestEfforts = BestEffortList,
                Weeks = BuildWeeks(runs, rides, strength, localNow),
                OtherSessions = other.Count(a => a.StartDateLocal.Year == year),
                ElevationGainM = Math.Round(elevation, 0, MidpointRounding.AwayFromZero),
                ElevationGainMThisYear = Math.Round(elevationThisYear, 0, MidpointRounding.AwayFromZero),
                CurrentStreakDays = CurrentStreakDays(all, localNow.Date),
                LatestActivity = Latest(all),
            },
        };
    }

    private static LatestActivity? Latest(IReadOnlyList<StravaActivity> all)
    {
        var latest = all.MaxBy(a => a.StartDateLocal);
        if (latest is null)
        {
            return null;
        }

        return new LatestActivity
        {
            Kind = ActivityClassifier.Classify(latest).ToString().ToLowerInvariant(),
            SportType = latest.SportType ?? latest.Type,
            DistanceKm = Km(latest.DistanceMeters),
            MovingSeconds = latest.MovingTimeSeconds,
            StartDateLocal = latest.StartDateLocal.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Consecutive athlete-local days with at least one activity, ending
    /// today. A streak that ended yesterday still counts (today is not over
    /// yet); anything older is broken.
    /// </summary>
    private static int CurrentStreakDays(IEnumerable<StravaActivity> all, DateTime localToday)
    {
        var days = all.Select(a => a.StartDateLocal.Date).ToHashSet();
        var cursor = days.Contains(localToday) ? localToday : localToday.AddDays(-1);
        var streak = 0;
        while (days.Contains(cursor))
        {
            streak++;
            cursor = cursor.AddDays(-1);
        }

        return streak;
    }

    /// <summary>Counts activities per week for the last <see cref="ChartWeeks"/> weeks, oldest first.</summary>
    private static List<WeekStat> BuildWeeks(
        IEnumerable<StravaActivity> runs,
        IEnumerable<StravaActivity> rides,
        IEnumerable<StravaActivity> strength,
        DateTime localNow)
    {
        var thisWeek = StartOfWeek(localNow.Date);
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
