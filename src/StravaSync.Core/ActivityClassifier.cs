namespace StravaSync.Core;

public enum ActivityKind
{
    Other,
    Run,
    Ride,
    Strength,
}

/// <summary>
/// Groups Strava sport types into the three cards on the portfolio.
/// Deliberate decisions (2026-12 review):
/// - EBikeRide counts as a ride: it is still cycling volume, and the card
///   says "rides", not "unassisted rides".
/// - Crossfit counts as strength: it is gym training, same bucket as the
///   Hevy weight-training sessions.
/// - Workout stays Other: Strava uses it as a catch-all, so guessing
///   "strength" would inflate the gym count. Swim, Yoga and everything
///   else also land in Other; other sessions are counted in the payload
///   (stats.other_sessions) so nothing logged is invisible.
/// </summary>
public static class ActivityClassifier
{
    public static ActivityKind Classify(StravaActivity activity) =>
        Classify(activity.SportType, activity.Type);

    public static ActivityKind Classify(string? sportType, string? type)
    {
        // Strava added sport_type (Run, TrailRun, WeightTraining, GravelRide) next to the older type.
        foreach (var raw in new[] { sportType, type })
        {
            var key = Normalize(raw);
            if (key.Length == 0)
            {
                continue;
            }

            if (key.EndsWith("run", StringComparison.Ordinal))
            {
                return ActivityKind.Run; // Run, TrailRun, VirtualRun, TreadmillRun...
            }

            if (key.EndsWith("ride", StringComparison.Ordinal) || key.Contains("bike", StringComparison.Ordinal) || key.Contains("cycl", StringComparison.Ordinal))
            {
                return ActivityKind.Ride; // Ride, VirtualRide, EBikeRide, GravelRide, MountainBikeRide...
            }

            if (key is "weighttraining" or "strengthtraining" or "crossfit")
            {
                return ActivityKind.Strength; // Hevy logs arrive as Weight Training
            }
        }

        return ActivityKind.Other;
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        Span<char> buffer = stackalloc char[value.Length];
        var length = 0;
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer[length++] = char.ToLowerInvariant(ch);
            }
        }

        return new string(buffer[..length]);
    }
}
