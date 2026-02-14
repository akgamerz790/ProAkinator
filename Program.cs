using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Discord;
using Discord.WebSocket;
using ProAkinator.Configuration;

const string commandName = "aki";

var token = BotEnvironment.GetDiscordToken();
var guessProgressThreshold = BotEnvironment.GetGuessProgressThreshold();

var config = new DiscordSocketConfig
{
    GatewayIntents = GatewayIntents.Guilds,
    AlwaysDownloadUsers = false,
    LogGatewayIntentWarnings = false
};

var client = new DiscordSocketClient(config);
var akiClient = new AkinatorClient(BotEnvironment.GetAkinatorBaseUri());
var sessions = new ConcurrentDictionary<ulong, AkinatorSessionState>();
var answerMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
{
    ["yes"] = 0,
    ["no"] = 1,
    ["idk"] = 2,
    ["probably"] = 3,
    ["probablynot"] = 4
};

client.Log += message =>
{
    Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {message.Severity}: {message.Message}");
    return Task.CompletedTask;
};

client.Ready += async () =>
{
    Console.WriteLine($"Connected as {client.CurrentUser}.");
    await RegisterOrUpdateAkiCommandAsync(client);
};

client.SlashCommandExecuted += async command =>
{
    if (!string.Equals(command.CommandName, commandName, StringComparison.OrdinalIgnoreCase))
    {
        return;
    }

    var actionOption = command.Data.Options.FirstOrDefault(static option => option.Name == "action")?.Value as string;
    if (string.IsNullOrWhiteSpace(actionOption))
    {
        await command.RespondAsync("Missing action. Use start/yes/no/idk/probably/probablynot/stop.");
        return;
    }

    var action = actionOption.ToLowerInvariant();
    var userId = command.User.Id;

    try
    {
        if (action is "start" or "new")
        {
            var started = await akiClient.StartSessionAsync();
            sessions[userId] = started;
            await command.RespondAsync(FormatQuestion(started));
            return;
        }

        if (action is "stop" or "end" or "quit")
        {
            sessions.TryRemove(userId, out _);
            await command.RespondAsync("Session ended.");
            return;
        }

        if (!sessions.TryGetValue(userId, out var state))
        {
            await command.RespondAsync("No active game. Use `/aki action:start` first.");
            return;
        }

        if (!answerMap.TryGetValue(action, out var answerId))
        {
            await command.RespondAsync("Unknown action. Use start/yes/no/idk/probably/probablynot/stop.");
            return;
        }

        var updated = await akiClient.AnswerAsync(state, answerId);
        sessions[userId] = updated;

        if (updated.Progression >= guessProgressThreshold)
        {
            var guess = await akiClient.GetTopGuessAsync(updated);
            if (guess is null)
            {
                await command.RespondAsync("I am close, but Akinator did not return a guess. Continue answering.");
                return;
            }

            sessions.TryRemove(userId, out _);

            var embed = new EmbedBuilder()
                .WithTitle("My Guess")
                .WithDescription($"**{guess.Name}**\n{guess.Description}")
                .WithColor(Color.Orange)
                .WithFooter($"Progress: {updated.Progression.ToString("0.##", CultureInfo.InvariantCulture)}%")
                .Build();

            await command.RespondAsync(embed: embed);
            return;
        }

        await command.RespondAsync(FormatQuestion(updated));
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex);
        await command.RespondAsync("Akinator request failed. Run `/aki action:start` to try again.");
    }
};

await client.LoginAsync(TokenType.Bot, token);
await client.StartAsync();
await Task.Delay(Timeout.InfiniteTimeSpan);

static string FormatQuestion(AkinatorSessionState state)
{
    var progress = state.Progression.ToString("0.##", CultureInfo.InvariantCulture);
    return $"Q{state.Step + 1}: {state.Question}\nProgress: {progress}%\nUse `/aki action:yes|no|idk|probably|probablynot`";
}

static async Task RegisterOrUpdateAkiCommandAsync(DiscordSocketClient client)
{
    var builder = new SlashCommandBuilder()
        .WithName("aki")
        .WithDescription("Play Akinator")
        .AddOption(new SlashCommandOptionBuilder()
            .WithName("action")
            .WithDescription("Choose your move")
            .WithRequired(true)
            .WithType(ApplicationCommandOptionType.String)
            .AddChoice("start", "start")
            .AddChoice("yes", "yes")
            .AddChoice("no", "no")
            .AddChoice("idk", "idk")
            .AddChoice("probably", "probably")
            .AddChoice("probablynot", "probablynot")
            .AddChoice("stop", "stop"));

    var properties = builder.Build();
    var existingCommands = await client.Rest.GetGlobalApplicationCommands();
    var existing = existingCommands.FirstOrDefault(static cmd => cmd.Name == "aki");

    if (existing is not null)
    {
        await existing.DeleteAsync();
    }

    await client.CreateGlobalApplicationCommandAsync(properties);
    Console.WriteLine("Registered global /aki slash command.");
}

sealed record AkinatorGuess(string Name, string Description);

sealed record AkinatorSessionState(string Session, string Signature, int Step, string Question, double Progression);

sealed class AkinatorClient
{
    private readonly Uri _baseUri;
    private readonly HttpClient _httpClient = new();

    public AkinatorClient(Uri baseUri)
    {
        _baseUri = baseUri;
    }

    public async Task<AkinatorSessionState> StartSessionAsync(CancellationToken cancellationToken = default)
    {
        var response = await GetAsync(
            "/ws/new_session",
            new Dictionary<string, string>
            {
                ["partner"] = "1",
                ["player"] = "website-desktop",
                ["uid_ext_session"] = string.Empty,
                ["frontaddr"] = "10.0.0.1",
                ["constraint"] = "ETAT<>'AV'",
                ["soft_constraint"] = "ETAT<>'AV'",
                ["question_filter"] = "cat=1",
                ["query"] = string.Empty
            },
            cancellationToken);

        var session = GetRequiredString(response, "parameters", "identification", "session");
        var signature = GetRequiredString(response, "parameters", "identification", "signature");
        var step = GetRequiredInt(response, "parameters", "step_information", "step");
        var question = GetRequiredString(response, "parameters", "step_information", "question");
        var progression = GetRequiredDouble(response, "parameters", "step_information", "progression");

        return new AkinatorSessionState(session, signature, step, question, progression);
    }

    public async Task<AkinatorSessionState> AnswerAsync(AkinatorSessionState state, int answer, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync(
            "/ws/answer",
            new Dictionary<string, string>
            {
                ["session"] = state.Session,
                ["signature"] = state.Signature,
                ["step"] = state.Step.ToString(CultureInfo.InvariantCulture),
                ["answer"] = answer.ToString(CultureInfo.InvariantCulture)
            },
            cancellationToken);

        var step = GetRequiredInt(response, "parameters", "step_information", "step");
        var question = GetRequiredString(response, "parameters", "step_information", "question");
        var progression = GetRequiredDouble(response, "parameters", "step_information", "progression");

        return state with { Step = step, Question = question, Progression = progression };
    }

    public async Task<AkinatorGuess?> GetTopGuessAsync(AkinatorSessionState state, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync(
            "/ws/list",
            new Dictionary<string, string>
            {
                ["session"] = state.Session,
                ["signature"] = state.Signature,
                ["step"] = state.Step.ToString(CultureInfo.InvariantCulture),
                ["size"] = "1",
                ["max_pic_width"] = "246",
                ["max_pic_height"] = "294",
                ["pref_photos"] = "VO-OK"
            },
            cancellationToken);

        if (!TryGetProperty(response.RootElement, out var parameters, "parameters") ||
            !TryGetProperty(parameters, out var elements, "elements") ||
            elements.ValueKind != JsonValueKind.Array ||
            elements.GetArrayLength() == 0)
        {
            return null;
        }

        var first = elements[0];
        var name = TryGetString(first, "name") ?? "Unknown";
        var description = TryGetString(first, "description") ?? "No description returned.";

        return new AkinatorGuess(name, description);
    }

    private async Task<JsonDocument> GetAsync(string path, IReadOnlyDictionary<string, string> query, CancellationToken cancellationToken)
    {
        var uri = BuildUri(path, query);
        using var response = await _httpClient.GetAsync(uri, cancellationToken);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var json = ExtractJson(body);

        return JsonDocument.Parse(json);
    }

    private Uri BuildUri(string path, IReadOnlyDictionary<string, string> query)
    {
        var queryString = string.Join("&", query.Select(static kvp => $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));
        var builder = new UriBuilder(new Uri(_baseUri, path))
        {
            Query = queryString
        };

        return builder.Uri;
    }

    private static string ExtractJson(string body)
    {
        var start = body.IndexOf('{');
        var end = body.LastIndexOf('}');

        if (start < 0 || end <= start)
        {
            throw new InvalidOperationException("Akinator response did not contain JSON.");
        }

        return body[start..(end + 1)];
    }

    private static string GetRequiredString(JsonDocument document, params string[] path)
    {
        if (!TryWalk(document.RootElement, path, out var value) || value.ValueKind is not JsonValueKind.String)
        {
            throw new InvalidOperationException($"Missing expected string at {string.Join('.', path)}.");
        }

        return value.GetString()!;
    }

    private static int GetRequiredInt(JsonDocument document, params string[] path)
    {
        if (!TryWalk(document.RootElement, path, out var value))
        {
            throw new InvalidOperationException($"Missing expected number at {string.Join('.', path)}.");
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var numberValue) => numberValue,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stringValue) => stringValue,
            _ => throw new InvalidOperationException($"Invalid number at {string.Join('.', path)}.")
        };
    }

    private static double GetRequiredDouble(JsonDocument document, params string[] path)
    {
        if (!TryWalk(document.RootElement, path, out var value))
        {
            throw new InvalidOperationException($"Missing expected number at {string.Join('.', path)}.");
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var numberValue) => numberValue,
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var stringValue) => stringValue,
            _ => throw new InvalidOperationException($"Invalid number at {string.Join('.', path)}.")
        };
    }

    private static bool TryWalk(JsonElement root, IReadOnlyList<string> path, out JsonElement value)
    {
        value = root;

        foreach (var segment in path)
        {
            if (!TryGetProperty(value, out value, segment))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetProperty(JsonElement element, out JsonElement value, string property)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement element, string property)
    {
        return TryGetProperty(element, out var value, property) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
