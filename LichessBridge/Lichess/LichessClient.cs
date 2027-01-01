using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using DotNetLab.LichessBridge.Configuration;
using DotNetLab.LichessBridge.Diagnostics;
using DotNetLab.LichessBridge.Domain;
using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetLab.LichessBridge.Lichess;

public sealed class LichessClient(HttpClient httpClient, IOptions<LichessOptions> options, ILogger<LichessClient> logger, TimeProvider? timeProvider = null, NetworkStatus? networkStatus = null) : ILichessClient
{
    private readonly LichessOptions _options = options.Value;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _mutationLock = new(1, 1);
    private readonly Lock _rateLimitLock = new();
    private readonly Dictionary<string, RateLimitState> _rateLimits = new(StringComparer.Ordinal);

    public async Task<LichessAccount> GetAccountAsync(CancellationToken cancellationToken)
    {
        using var response = await SendGetWithRateLimitAsync("/api/account", "application/json", cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;

        return new LichessAccount(RequiredString(root, "id"), RequiredString(root, "username")) { Ratings = ParseRatings(root) };
    }

    public async IAsyncEnumerable<AccountEvent> StreamAccountEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var json in ReadNdjsonAsync("/api/stream/event", cancellationToken))
        {
            yield return ParseAccountEvent(json.Json);
        }
    }

    public async IAsyncEnumerable<GameStreamEvent> StreamGameAsync(string gameId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var receiving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var events = Channel.CreateBounded<GameStreamEvent>(new BoundedChannelOptions(256) { SingleReader = true, SingleWriter = true });
        var pump = ReceiveGameEventsAsync(gameId, events.Writer, receiving.Token);
        try
        {
            await foreach (var streamEvent in events.Reader.ReadAllAsync(cancellationToken))
            {
                yield return streamEvent;
            }
        }
        finally
        {
            await receiving.CancelAsync();
            await pump;
        }
    }

    private async Task ReceiveGameEventsAsync(string gameId, ChannelWriter<GameStreamEvent> writer, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var json in ReadNdjsonAsync($"/api/bot/game/stream/{Uri.EscapeDataString(gameId)}", cancellationToken))
            {
                await writer.WriteAsync(ParseGameEvent(json.Json) with { ReceivedTimestamp = json.Timestamp, ReceivedUtc = json.Utc }, cancellationToken);
            }

            writer.TryComplete();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            writer.TryComplete();
        }
        catch (Exception exception)
        {
            writer.TryComplete(exception);
        }
    }

    public Task AcceptChallengeAsync(string challengeId, CancellationToken cancellationToken) => SendMutationAsync($"/api/challenge/{Uri.EscapeDataString(challengeId)}/accept", null, cancellationToken, failOnRateLimit: true);

    public Task DeclineChallengeAsync(string challengeId, string reason, CancellationToken cancellationToken) => SendMutationAsync($"/api/challenge/{Uri.EscapeDataString(challengeId)}/decline", new Dictionary<string, string> { ["reason"] = reason }, cancellationToken, failOnRateLimit: true);

    public Task SendChatMessageAsync(string gameId, string message, CancellationToken cancellationToken) => SendMutationAsync($"/api/bot/game/{Uri.EscapeDataString(gameId)}/chat", new Dictionary<string, string> { ["room"] = "player", ["text"] = message }, cancellationToken);

    public Task PlayMoveAsync(string gameId, ChessMove move, CancellationToken cancellationToken) => SendMutationAsync($"/api/bot/game/{Uri.EscapeDataString(gameId)}/move/{move.Value}", null, cancellationToken);

    public Task AbortGameAsync(string gameId, CancellationToken cancellationToken) => SendMutationAsync($"/api/bot/game/{Uri.EscapeDataString(gameId)}/abort", null, cancellationToken);

    public Task ResignGameAsync(string gameId, CancellationToken cancellationToken) => SendMutationAsync($"/api/bot/game/{Uri.EscapeDataString(gameId)}/resign", null, cancellationToken);

    public async Task<IReadOnlyList<OnlineBot>> GetOnlineBotsAsync(CancellationToken cancellationToken)
    {
        var bots = new List<OnlineBot>();

        await foreach (var bot in ReadNdjsonAsync("/api/bot/online?nb=512", cancellationToken, logPayload: false, failOnRateLimit: true))
        {
            bots.Add(new OnlineBot(RequiredString(bot.Json, "id"), RequiredString(bot.Json, "username")) { Ratings = ParseRatings(bot.Json) });
        }

        return bots;
    }

    public async Task<string> CreateChallengeAsync(string username, BotChallengeRequest challenge, CancellationToken cancellationToken)
    {
        var form = new Dictionary<string, string>
        {
            ["rated"] = challenge.Rated ? "true" : "false",
            ["variant"] = challenge.Variant,
            ["clock.limit"] = challenge.InitialSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["clock.increment"] = challenge.IncrementSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["color"] = "random"
        };
        var responseBody = await SendMutationForJsonAsync($"/api/challenge/{Uri.EscapeDataString(username)}", form, cancellationToken);
        using var document = JsonDocument.Parse(responseBody);

        return RequiredString(document.RootElement, "id");
    }

    public Task CancelChallengeAsync(string challengeId, CancellationToken cancellationToken) => SendMutationAsync($"/api/challenge/{Uri.EscapeDataString(challengeId)}/cancel", null, cancellationToken, failOnRateLimit: true);

    public async Task<string> ExportPgnAsync(string gameId, CancellationToken cancellationToken)
    {
        using var response = await SendGetWithRateLimitAsync($"/game/export/{Uri.EscapeDataString(gameId)}?literate=0&clocks=1", "application/x-chess-pgn", cancellationToken);

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private async IAsyncEnumerable<(JsonElement Json, long Timestamp, DateTimeOffset Utc)> ReadNdjsonAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken, bool logPayload = true, bool failOnRateLimit = false)
    {
        if (failOnRateLimit)
        {
            ThrowIfRateLimited(path);
        }
        else
        {
            await WaitForRateLimitAsync(path, cancellationToken);
        }

        using var request = CreateRequest(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/x-ndjson"));
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.StatusCode is HttpStatusCode.TooManyRequests)
        {
            throw await RegisterRateLimitAsync(path, response, cancellationToken);
        }

        response.EnsureSuccessStatusCode();
        ResetRateLimitBackoff(path);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var silenceTimeout = TimeSpan.FromSeconds(_options.StreamSilenceTimeoutSeconds);
        while (cancellationToken.IsCancellationRequested is false)
        {
            string? line;
            long receivedTimestamp;
            DateTimeOffset receivedUtc;
            using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                readTimeout.CancelAfter(silenceTimeout);
                try
                {
                    line = await reader.ReadLineAsync(readTimeout.Token);
                    receivedTimestamp = Stopwatch.GetTimestamp();
                    receivedUtc = DateTimeOffset.UtcNow;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is false && readTimeout.IsCancellationRequested)
                {
                    throw new TimeoutException($"Lichess stream '{path}' was silent for {silenceTimeout.TotalSeconds:0} seconds.");
                }
            }

            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                logger.LogTrace("Lichess < {Path}: keepalive", path);
                continue;
            }

            if (logPayload)
            {
                logger.LogDebug("Lichess < {Path}: {Payload}", path, line);
            }

            using var document = JsonDocument.Parse(line);

            yield return (document.RootElement.Clone(), receivedTimestamp, receivedUtc);
        }
    }

    private async Task SendMutationAsync(string path, IReadOnlyDictionary<string, string>? form, CancellationToken cancellationToken, bool failOnRateLimit = false)
    {
        while (true)
        {
            var queueStarted = Stopwatch.GetTimestamp();

            if (failOnRateLimit)
            {
                ThrowIfRateLimited(path);
            }
            else
            {
                await WaitForRateLimitAsync(path, cancellationToken);
            }

            await _mutationLock.WaitAsync(cancellationToken);

            if (MoveTiming.Current is { } timing)
            {
                timing.HttpQueueMilliseconds += Stopwatch.GetElapsedTime(queueStarted).TotalMilliseconds;
            }

            try
            {
                if (failOnRateLimit)
                {
                    ThrowIfRateLimited(path);
                }
                else if (GetRateLimitDelay(path) > TimeSpan.Zero)
                {
                    continue;
                }

                using var request = CreateRequest(HttpMethod.Post, path);

                if (form is not null)
                {
                    request.Content = new FormUrlEncodedContent(form);
                }

                logger.LogDebug("Lichess > POST {Path}", path);
                using var response = await SendTimedMutationAsync(request, cancellationToken);

                if (response.StatusCode is HttpStatusCode.TooManyRequests)
                {
                    var exception = await RegisterRateLimitAsync(path, response, cancellationToken);

                    if (failOnRateLimit)
                    {
                        throw exception;
                    }

                    continue;
                }

                response.EnsureSuccessStatusCode();
                ResetRateLimitBackoff(path);

                return;
            }
            finally
            {
                _mutationLock.Release();
            }
        }
    }

    private async Task<HttpResponseMessage> SendTimedMutationAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var timing = MoveTiming.Current;
        using var transportTiming = timing is not null && (logger.IsEnabled(LogLevel.Debug) || networkStatus is not null) ? HttpTransportTiming.Start() : null;
        HttpResponseMessage? response = null;

        if (timing is not null)
        {
            timing.HttpAttempts++;
        }

        try
        {
            response = await httpClient.SendAsync(request, cancellationToken);

            return response;
        }
        finally
        {
            if (timing is not null)
            {
                var elapsedMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                timing.HttpMilliseconds += elapsedMilliseconds;
                var statusCode = response is null ? (int?)null : (int)response.StatusCode;
                networkStatus?.RecordHttp(elapsedMilliseconds, transportTiming?.PoolQueueMilliseconds ?? double.NaN, statusCode);

                if (logger.IsEnabled(LogLevel.Debug))
                {
                    transportTiming?.Log(logger, timing, timing.HttpAttempts, statusCode, response?.Version.ToString(), elapsedMilliseconds);
                }
            }
        }
    }

    private async Task<string> SendMutationForJsonAsync(string path, IReadOnlyDictionary<string, string> form, CancellationToken cancellationToken)
    {
        ThrowIfRateLimited(path);
        await _mutationLock.WaitAsync(cancellationToken);
        try
        {
            ThrowIfRateLimited(path);
            using var request = CreateRequest(HttpMethod.Post, path);
            request.Content = new FormUrlEncodedContent(form);
            logger.LogDebug("Lichess > POST {Path}", path);
            using var response = await httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode is HttpStatusCode.TooManyRequests)
            {
                throw await RegisterRateLimitAsync(path, response, cancellationToken);
            }

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode is false)
            {
                throw new ChallengeCreationException(response.StatusCode, ParseApiError(responseBody));
            }

            ResetRateLimitBackoff(path);

            return responseBody;
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    private static string ParseApiError(string responseBody)
    {
        try
        {
            using var document = JsonDocument.Parse(responseBody);

            if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind is JsonValueKind.String)
            {
                return error.GetString() ?? responseBody;
            }
        }
        catch (JsonException)
        {
        }

        return string.IsNullOrWhiteSpace(responseBody) ? "no error details were returned" : responseBody;
    }

    private async Task<HttpResponseMessage> SendGetWithRateLimitAsync(string path, string accept, CancellationToken cancellationToken)
    {
        while (true)
        {
            await WaitForRateLimitAsync(path, cancellationToken);
            using var request = CreateRequest(HttpMethod.Get, path);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            var response = await httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode is not HttpStatusCode.TooManyRequests)
            {
                response.EnsureSuccessStatusCode();
                ResetRateLimitBackoff(path);

                return response;
            }

            await RegisterRateLimitAsync(path, response, cancellationToken);
            response.Dispose();
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(_options.BaseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.Token);
        request.Headers.UserAgent.ParseAdd("LichessBridge/1.0");

        return request;
    }

    private TimeSpan GetRateLimitDelay(string path)
    {
        lock (_rateLimitLock)
        {
            return _rateLimits.TryGetValue(GetRateLimitScope(path), out var state) ? state.RetryAt - _timeProvider.GetUtcNow() : TimeSpan.Zero;
        }
    }

    private void ThrowIfRateLimited(string path)
    {
        lock (_rateLimitLock)
        {
            if (_rateLimits.TryGetValue(GetRateLimitScope(path), out var state) && state.RetryAt > _timeProvider.GetUtcNow())
            {
                throw new LichessRateLimitException(state.RetryAt);
            }
        }
    }

    private async Task WaitForRateLimitAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            var delay = GetRateLimitDelay(path);

            if (delay <= TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(delay, _timeProvider, cancellationToken);
        }
    }

    private async Task<LichessRateLimitException> RegisterRateLimitAsync(string path, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var serverDelay = response.Headers.RetryAfter?.Delta;

        if (serverDelay is null && response.Headers.RetryAfter?.Date is { } retryDate)
        {
            serverDelay = retryDate - _timeProvider.GetUtcNow();
        }

        TimeSpan retryAfter;
        DateTimeOffset retryAt;
        int consecutiveRateLimits;
        lock (_rateLimitLock)
        {
            var scope = GetRateLimitScope(path);
            _rateLimits.TryGetValue(scope, out var previous);
            consecutiveRateLimits = (previous?.ConsecutiveRateLimits ?? 0) + 1;
            retryAfter = CalculateRateLimitDelay(consecutiveRateLimits, serverDelay);
            retryAt = _timeProvider.GetUtcNow().Add(retryAfter);

            if (previous is not null && previous.RetryAt > retryAt)
            {
                retryAt = previous.RetryAt;
            }

            _rateLimits[scope] = new RateLimitState(retryAt, consecutiveRateLimits);
        }

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        logger.LogWarning("Lichess rate limit reached {Count} consecutive times for {Path}; pausing API calls for {Scope} for {Delay} until {RetryAt}. Retry-After: {RetryAfter}. Response: {ResponseBody}", consecutiveRateLimits, path, GetRateLimitScope(path), retryAfter, StatusFormatter.FormatDateTime(retryAt), response.Headers.RetryAfter?.ToString(), responseBody);

        return new LichessRateLimitException(retryAt, isServerResponse: true);
    }

    private void ResetRateLimitBackoff(string path)
    {
        lock (_rateLimitLock)
        {
            var scope = GetRateLimitScope(path);

            if (_rateLimits.TryGetValue(scope, out var state) && _timeProvider.GetUtcNow() >= state.RetryAt)
            {
                _rateLimits.Remove(scope);
            }
        }
    }

    private sealed record RateLimitState(DateTimeOffset RetryAt, int ConsecutiveRateLimits);

    private static string GetRateLimitScope(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) switch
    {
        ["api", "challenge", _] => "/api/challenge",
        ["api", "challenge", _, var action] => $"/api/challenge/{action}",
        ["api", "bot", "game", "stream", _] => "/api/bot/game/stream",
        ["api", "bot", "game", _, "move", _] => "/api/bot/game/move",
        ["api", "bot", "game", _, var action] => $"/api/bot/game/{action}",
        ["game", "export", _] => "/game/export",
        _ => path
    };

    private static TimeSpan CalculateRateLimitDelay(int consecutiveRateLimits, TimeSpan? serverDelay)
    {
        var exponent = Math.Clamp(consecutiveRateLimits - 1, 0, 5);
        var exponentialDelay = TimeSpan.FromMinutes(Math.Pow(2, exponent)) + TimeSpan.FromSeconds(2);

        return serverDelay is { } configuredDelay && configuredDelay > exponentialDelay ? configuredDelay : exponentialDelay;
    }

    private static AccountEvent ParseAccountEvent(JsonElement root)
    {
        var type = RequiredString(root, "type");

        return type switch
        {
            "challenge" => new ChallengeEvent(ParseChallenge(root.GetProperty("challenge"))),
            "challengeCanceled" => new ChallengeEndedEvent(RequiredString(root.GetProperty("challenge"), "id"), "canceled"),
            "challengeDeclined" => ParseDeclinedChallenge(root.GetProperty("challenge")),
            "gameStart" => new GameStartEvent(RequiredString(root.GetProperty("game"), "id")),
            "gameFinish" => new GameFinishEvent(RequiredString(root.GetProperty("game"), "id")),
            _ => new UnknownAccountEvent(type)
        };
    }

    private static ChallengeEndedEvent ParseDeclinedChallenge(JsonElement challenge) => new(RequiredString(challenge, "id"), "declined", OptionalString(challenge, "declineReasonKey") ?? string.Empty);

    private static LichessChallenge ParseChallenge(JsonElement challenge)
    {
        var challenger = challenge.GetProperty("challenger");
        var destination = challenge.TryGetProperty("destUser", out var destinationUser) && destinationUser.ValueKind is JsonValueKind.Object
            ? OptionalString(destinationUser, "name") ?? string.Empty
            : string.Empty;
        var timeControl = ParseChallengeTimeControl(challenge);

        var challengerIsBot = string.Equals(OptionalString(challenger, "title"), "BOT", StringComparison.OrdinalIgnoreCase);

        return new LichessChallenge(RequiredString(challenge, "id"), OptionalString(challenger, "name") ?? "Anonymous", challenge.GetProperty("rated").GetBoolean(), RequiredString(challenge.GetProperty("variant"), "key"), RequiredString(challenge, "speed"), OptionalString(challenger, "id") ?? string.Empty, destination, timeControl.Display, challengerIsBot, timeControl.InitialSeconds, timeControl.IncrementSeconds, OptionalInt32(challenger, "rating"));
    }

    private static (string Display, int? InitialSeconds, int? IncrementSeconds) ParseChallengeTimeControl(JsonElement challenge)
    {
        if (challenge.TryGetProperty("timeControl", out var timeControl) is false)
        {
            return (string.Empty, null, null);
        }

        var display = OptionalString(timeControl, "show");
        var limit = OptionalInt32(timeControl, "limit");
        var increment = OptionalInt32(timeControl, "increment");

        if (string.IsNullOrWhiteSpace(display) is false)
        {
            return (display, limit, increment);
        }

        return (limit is null || increment is null ? string.Empty : $"{limit / 60}+{increment}", limit, increment);
    }

    private static GameStreamEvent ParseGameEvent(JsonElement root)
    {
        return RequiredString(root, "type") switch
        {
            "gameFull" => ParseGameFull(root),
            "gameState" => new GameStateEvent(ParseGameState(root)),
            var type => new UnknownGameEvent(type)
        };
    }

    private static GameState ParseGameState(JsonElement root)
    {
        var moves = (OptionalString(root, "moves") ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => new ChessMove(value))
            .ToArray();
        ChessColor? winner = OptionalString(root, "winner") switch
        {
            "white" => ChessColor.White,
            "black" => ChessColor.Black,
            _ => null
        };

        return new GameState(moves, root.GetProperty("wtime").GetInt32(), root.GetProperty("btime").GetInt32(), RequiredString(root, "status"), winner) { WhiteIncrementMilliseconds = OptionalInt32(root, "winc"), BlackIncrementMilliseconds = OptionalInt32(root, "binc") };
    }

    private static GameFullEvent ParseGameFull(JsonElement root)
    {
        var white = root.GetProperty("white");
        var black = root.GetProperty("black");
        var clock = root.GetProperty("clock");

        return new GameFullEvent(RequiredString(root, "id"), PlayerId(white), PlayerName(white), PlayerId(black), PlayerName(black), OptionalString(root, "initialFen") ?? "startpos", MillisecondsToSeconds(clock.GetProperty("initial").GetInt32()), MillisecondsToSeconds(clock.GetProperty("increment").GetInt32()), ParseGameState(root.GetProperty("state")), OptionalBoolean(root, "rated"), OptionalString(root, "speed") ?? "unknown", OptionalInt32(white, "rating"), OptionalInt32(black, "rating"), OptionalString(white, "title"), OptionalString(black, "title"))
        {
            Variant = root.TryGetProperty("variant", out var variant) ? RequiredString(variant, "key") : "standard"
        };
    }

    private static string PlayerId(JsonElement player) =>
        OptionalString(player, "id") ??
        (player.TryGetProperty("user", out var user) ? OptionalString(user, "id") : null) ??
        string.Empty;

    private static string PlayerName(JsonElement player) =>
        OptionalString(player, "name") ??
        (player.TryGetProperty("user", out var user) ? OptionalString(user, "name") : null) ??
        "Anonymous";

    private static string RequiredString(JsonElement element, string property) =>
        OptionalString(element, property) ?? throw new JsonException($"Missing property '{property}'.");

    private static string? OptionalString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.String
            ? value.GetString()
            : null;

    private static int MillisecondsToSeconds(int milliseconds) => milliseconds / 1000;

    private static bool OptionalBoolean(JsonElement element, string property) => element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True;

    private static int? OptionalInt32(JsonElement element, string property) => element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.Number ? value.GetInt32() : null;

    private static IReadOnlyList<LichessRating> ParseRatings(JsonElement account)
    {
        if (account.TryGetProperty("perfs", out var perfs) is false)
        {
            return [];
        }

        var ratings = new List<LichessRating>();

        foreach (var property in perfs.EnumerateObject())
        {
            if (property.Value.TryGetProperty("rating", out var rating) is false)
            {
                continue;
            }

            ratings.Add(new LichessRating(property.Name, rating.GetInt32(), OptionalInt32(property.Value, "games")));
        }

        return ratings;
    }
}
