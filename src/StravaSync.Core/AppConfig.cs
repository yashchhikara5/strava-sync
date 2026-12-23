namespace StravaSync.Core;

/// <summary>Reads required Lambda settings from environment variables.</summary>
public static class AppConfig
{
    public static string Required(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"Required environment variable '{name}' is missing or empty.");
        }

        return value;
    }

    public static long RequiredLong(string name)
    {
        var raw = Required(name);
        if (!long.TryParse(raw, out var value))
        {
            throw new InvalidOperationException(
                $"Environment variable '{name}' must be a number but was '{raw}'.");
        }

        return value;
    }
}