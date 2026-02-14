using System.Globalization;

namespace ProAkinator.Configuration;

public static class BotEnvironment
{
    public const string DiscordTokenName = "DISCORD_TOKEN";
    public const string AkinatorBaseUrlName = "AKINATOR_BASE_URL";
    public const string GuessProgressThresholdName = "AKI_GUESS_PROGRESS";

    public const double DefaultGuessProgressThreshold = 85.0;

    public static string GetDiscordToken()
    {
        var token = Environment.GetEnvironmentVariable(DiscordTokenName);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"Missing required environment variable: {DiscordTokenName}");
        }

        return token;
    }

    public static Uri GetAkinatorBaseUri()
    {
        var value = Environment.GetEnvironmentVariable(AkinatorBaseUrlName);
        if (string.IsNullOrWhiteSpace(value))
        {
            value = "https://srv2.akinator.com:9152";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException($"Invalid URL in environment variable: {AkinatorBaseUrlName}");
        }

        return uri;
    }

    public static double GetGuessProgressThreshold()
    {
        var value = Environment.GetEnvironmentVariable(GuessProgressThresholdName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultGuessProgressThreshold;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold))
        {
            throw new InvalidOperationException($"Invalid number in environment variable: {GuessProgressThresholdName}");
        }

        return threshold;
    }
}
