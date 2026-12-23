using System.Globalization;

namespace StravaSync.Core;

/// <summary>Turns the stored Strava activities into the two card sentences.</summary>
public static class CardFormatter
{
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
        };
    }

    public static string FormatKm(double metres) =>
        (Math.Round(metres / 1000.0, 1, MidpointRounding.AwayFromZero)).ToString("0.0", CultureInfo.InvariantCulture);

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
