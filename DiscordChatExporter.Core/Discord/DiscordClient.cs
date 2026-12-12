using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DiscordChatExporter.Core.Discord.Data;
using DiscordChatExporter.Core.Exceptions;
using DiscordChatExporter.Core.Exporting.Progress;
using DiscordChatExporter.Core.Utils;
using Gress;
using JsonExtensions.Http;
using JsonExtensions.Reading;
using Polly;
using PowerKit.Extensions;

namespace DiscordChatExporter.Core.Discord;

public class DiscordClient(
    string token,
    RateLimitPreference rateLimitPreference = RateLimitPreference.RespectAll
)
{
    private readonly Uri _baseUri = new("https://discord.com/api/v10/", UriKind.Absolute);
    private readonly HttpClient _httpClient = Http.Client;
    private readonly Func<TimeSpan, CancellationToken, ValueTask> _delayAsync = static (
        delay,
        cancellationToken
    ) => new ValueTask(Task.Delay(delay, cancellationToken));
    private TokenKind? _resolvedTokenKind;
    private readonly RequestScheduler _scheduler = new();

    public event EventHandler<RateLimitState>? RateLimitChanged;

    internal DiscordClient(
        string tokenOverride,
        RateLimitPreference rateLimitPreferenceOverride,
        HttpClient httpClient,
        Func<TimeSpan, CancellationToken, ValueTask>? delayAsync = null
    )
        : this(tokenOverride, rateLimitPreferenceOverride)
    {
        _httpClient = httpClient;

        if (delayAsync is not null)
            _delayAsync = delayAsync;
    }

    private async ValueTask WaitForRateLimitAsync(
        TimeSpan delay,
        CancellationToken cancellationToken
    )
    {
        RateLimitChanged?.Invoke(this, new RateLimitState(true, delay));
        try
        {
            await _delayAsync(delay, cancellationToken);
        }
        finally
        {
            RateLimitChanged?.Invoke(this, new RateLimitState(false, TimeSpan.Zero));
        }
    }

    private ValueTask<HttpResponseMessage> GetResponseAsync(
        string url,
        TokenKind tokenKind,
        CancellationToken cancellationToken = default
    ) => SendRequestAsync(HttpMethod.Get, url, tokenKind, null, cancellationToken);

    // configureRequest runs once per attempt (the request is rebuilt on every retry), so it is the
    // place to attach request content and extra headers.
    private async ValueTask<HttpResponseMessage> SendRequestAsync(
        HttpMethod method,
        string url,
        TokenKind tokenKind,
        Action<HttpRequestMessage>? configureRequest,
        CancellationToken cancellationToken = default
    )
    {
        var resilienceContext = ResilienceContextPool.Shared.Get(cancellationToken);
        TimeSpan? retry = null;
        Action? release = null;
        resilienceContext.Properties.Set(Http.RateLimitDelayHandlerKey, async (fallback, ct) =>
        {
            await WaitForRateLimitAsync(retry ?? fallback, ct);
            release?.Invoke();
        });

        try
        {
            return await Http.ResponseResiliencePipeline.ExecuteAsync(
                async innerContext =>
                {
                    using var request = new HttpRequestMessage(method, new Uri(_baseUri, url));

                    // Don't validate because the token can have special characters
                    // https://github.com/Tyrrrz/DiscordChatExporter/issues/828
                    request.Headers.TryAddWithoutValidation(
                        "Authorization",
                        tokenKind == TokenKind.Bot ? $"Bot {token}" : token
                    );

                    configureRequest?.Invoke(request);

                    return await _scheduler.SendAsync(
                        _httpClient, request, rateLimitPreference.IsRespectedFor(tokenKind),
                        WaitForRateLimitAsync, (delay, expire) => (retry, release) = (delay, expire),
                        innerContext.CancellationToken
                    );
                },
                resilienceContext
            );
        }
        finally
        {
            ResilienceContextPool.Shared.Return(resilienceContext);
        }
    }

    private async ValueTask<TokenKind> ResolveTokenKindAsync(
        CancellationToken cancellationToken = default
    )
    {
        if (_resolvedTokenKind is not null)
            return _resolvedTokenKind.Value;

        // Try authenticating as a user
        using var userResponse = await GetResponseAsync(
            "users/@me",
            TokenKind.User,
            cancellationToken
        );

        if (userResponse.IsSuccessStatusCode)
            return (_resolvedTokenKind = TokenKind.User).Value;

        if (userResponse.StatusCode != HttpStatusCode.Unauthorized)
            throw new DiscordChatExporterException(
                $"Token probe failed: {userResponse.StatusCode.ToString().SeparateWords(' ').ToLowerInvariant()}."
            );

        // Try authenticating as a bot
        using var botResponse = await GetResponseAsync(
            "users/@me",
            TokenKind.Bot,
            cancellationToken
        );

        if (botResponse.IsSuccessStatusCode)
            return (_resolvedTokenKind = TokenKind.Bot).Value;

        if (botResponse.StatusCode != HttpStatusCode.Unauthorized)
            throw new DiscordChatExporterException(
                $"Token probe failed: {botResponse.StatusCode.ToString().SeparateWords(' ').ToLowerInvariant()}."
            );

        throw new DiscordChatExporterException("Authentication token is invalid.", true);
    }

    private async ValueTask<HttpResponseMessage> GetResponseAsync(
        string url,
        CancellationToken cancellationToken = default
    ) =>
        await GetResponseAsync(
            url,
            await ResolveTokenKindAsync(cancellationToken),
            cancellationToken
        );

    private async ValueTask<JsonElement> GetJsonResponseAsync(
        string url,
        CancellationToken cancellationToken = default
    )
    {
        using var response = await GetResponseAsync(url, cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw await CreateFailedResponseExceptionAsync(url, response, cancellationToken);

        return await response.Content.ReadAsJsonAsync(cancellationToken);
    }

    private static ValueTask<DiscordChatExporterException> CreateFailedResponseExceptionAsync(
        string url,
        HttpResponseMessage response,
        CancellationToken cancellationToken = default
    ) =>
        ValueTask.FromResult(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new DiscordChatExporterException(
                "Authentication token is invalid.",
                true
            ),

            HttpStatusCode.Forbidden => new DiscordChatExporterException(
                $"Request to '{url}' failed: forbidden."
            ),

            HttpStatusCode.NotFound => new DiscordChatExporterException(
                $"Request to '{url}' failed: not found."
            ),

            _ => new DiscordChatExporterException(
                $"""
                Request to '{url}' failed: {response
                    .StatusCode.ToString()
                    .SeparateWords(' ')
                    .ToLowerInvariant()}.
                """,
                true
            ),
        });

    private async ValueTask<JsonElement?> TryGetJsonResponseAsync(
        string url,
        CancellationToken cancellationToken = default
    )
    {
        using var response = await GetResponseAsync(url, cancellationToken);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadAsJsonAsync(cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        throw await CreateFailedResponseExceptionAsync(url, response, cancellationToken);
    }

    private async ValueTask<(
        HttpStatusCode StatusCode,
        JsonElement? Json
    )> TryGetJsonResponseWithStatusAsync(string url, CancellationToken cancellationToken = default)
    {
        using var response = await GetResponseAsync(url, cancellationToken);
        return response.IsSuccessStatusCode
            ? (response.StatusCode, await response.Content.ReadAsJsonAsync(cancellationToken))
            : (response.StatusCode, null);
    }

    internal static long? TryParseMessageSearchTotal(
        HttpStatusCode statusCode,
        JsonElement? response
    )
    {
        if (statusCode == HttpStatusCode.Accepted || response is null)
            return null;

        if ((int)statusCode is < 200 or >= 300)
            return null;

        try
        {
            return
                response.Value.TryGetProperty("total_results", out var totalResults)
                && totalResults.ValueKind == JsonValueKind.Number
                && totalResults.TryGetInt64(out var count)
                ? count
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async ValueTask<long?> CountMessagesAsync(
        Channel channel,
        Snowflake? after = null,
        Snowflake? before = null,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            if (await ResolveTokenKindAsync(cancellationToken) != TokenKind.User)
                return null;

            var url = new UrlBuilder()
                .SetPath(
                    channel.IsDirect
                        ? $"channels/{channel.Id}/messages/search"
                        : $"guilds/{channel.GuildId}/messages/search"
                )
                .SetQueryParameter("channel_id", channel.IsDirect ? null : channel.Id.ToString())
                .SetQueryParameter("min_id", (after ?? Snowflake.Zero).ToString())
                .SetQueryParameter("max_id", before?.ToString())
                .SetQueryParameter("limit", "1")
                .Build();

            var (statusCode, response) = await TryGetJsonResponseWithStatusAsync(
                url,
                cancellationToken
            );

            return TryParseMessageSearchTotal(statusCode, response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async ValueTask<Application> GetApplicationAsync(
        CancellationToken cancellationToken = default
    )
    {
        var response = await GetJsonResponseAsync("applications/@me", cancellationToken);
        return Application.Parse(response);
    }

    private async ValueTask EnsureMessageContentIntentAsync(
        CancellationToken cancellationToken = default
    )
    {
        if (await ResolveTokenKindAsync(cancellationToken) != TokenKind.Bot)
            return;

        var application = await GetApplicationAsync(cancellationToken);
        if (application.IsMessageContentIntentEnabled)
            return;

        throw new DiscordChatExporterException(
            "Provided bot account is missing the MESSAGE_CONTENT privileged intent.",
            true
        );
    }

    public async ValueTask<User?> TryGetUserAsync(
        Snowflake userId,
        CancellationToken cancellationToken = default
    )
    {
        var response = await TryGetJsonResponseAsync($"users/{userId}", cancellationToken);
        return response?.Pipe(User.Parse);
    }

    public async IAsyncEnumerable<Guild> GetUserGuildsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        yield return Guild.DirectMessages;

        var currentAfter = Snowflake.Zero;
        while (true)
        {
            var url = new UrlBuilder()
                .SetPath("users/@me/guilds")
                .SetQueryParameter("limit", "100")
                .SetQueryParameter("after", currentAfter.ToString())
                .Build();

            var response = await GetJsonResponseAsync(url, cancellationToken);

            var count = 0;
            foreach (var guildJson in response.EnumerateArray())
            {
                var guild = Guild.Parse(guildJson);
                yield return guild;

                currentAfter = guild.Id;
                count++;
            }

            if (count < 100)
                yield break;
        }
    }

    public async ValueTask<Guild> GetGuildAsync(
        Snowflake guildId,
        CancellationToken cancellationToken = default
    )
    {
        if (guildId == Guild.DirectMessages.Id)
            return Guild.DirectMessages;

        var response = await GetJsonResponseAsync($"guilds/{guildId}", cancellationToken);
        return Guild.Parse(response);
    }

    private readonly DiscoveryCache<Channel[]> _channels = new(TimeSpan.FromMinutes(5));
    private readonly DiscoveryCache<Role[]> _roles = new(TimeSpan.FromMinutes(5));
    private readonly DiscoveryCache<Member?> _members = new(TimeSpan.FromMinutes(5));
    private readonly DiscoveryCache<JsonElement> _active = new(TimeSpan.FromSeconds(30));
    private readonly DiscoveryCache<Channel[]> _posts = new(TimeSpan.FromSeconds(30), 128);
    private long _mediaBytes;
    public long MediaBytes => Interlocked.Read(ref _mediaBytes);
    internal void AddMediaBytes(int count) => Interlocked.Add(ref _mediaBytes, count);

    public ValueTask<Channel[]> DiscoverPostsAsync(Channel parent, bool archived, CancellationToken ct) =>
        _posts.GetAsync($"{parent.Id}/{archived}", async () =>
            await GetChannelThreadsAsync([parent], archived, cancellationToken: ct).ToArrayAsync(ct), ct);

    public async IAsyncEnumerable<Channel> GetGuildChannelsAsync(
        Snowflake guildId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        if (guildId == Guild.DirectMessages.Id)
        {
            await foreach (var channel in FetchChannelsAsync(guildId, cancellationToken))
                yield return channel;
            yield break;
        }
        var list = await _channels.GetAsync(guildId.ToString(), async () =>
            await FetchChannelsAsync(guildId, cancellationToken).ToArrayAsync(cancellationToken),
            cancellationToken);
        foreach (var item in list)
            yield return item;
    }

    private async IAsyncEnumerable<Channel> FetchChannelsAsync(
        Snowflake guildId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        if (guildId == Guild.DirectMessages.Id)
        {
            var response = await GetJsonResponseAsync("users/@me/channels", cancellationToken);
            foreach (var channelJson in response.EnumerateArray())
                yield return Channel.Parse(channelJson);
        }
        else
        {
            var response = await GetJsonResponseAsync(
                $"guilds/{guildId}/channels",
                cancellationToken
            );

            var channelsJson = response
                .EnumerateArray()
                .OrderBy(j => j.GetProperty("position").GetInt32())
                .ThenBy(j => j.GetProperty("id").GetNonWhiteSpaceString().Pipe(Snowflake.Parse))
                .ToArray();

            var parentsById = channelsJson
                .Where(j => j.GetProperty("type").GetInt32() == (int)ChannelKind.GuildCategory)
                .Select((j, i) => Channel.Parse(j, null, i + 1))
                .ToDictionary(j => j.Id);

            // Discord channel positions are relative, so we need to normalize them
            // so that the user may refer to them more easily in file name templates.
            var position = 0;

            foreach (var channelJson in channelsJson)
            {
                var parent = channelJson
                    .GetPropertyOrNull("parent_id")
                    ?.GetNonWhiteSpaceStringOrNull()
                    ?.Pipe(Snowflake.Parse)
                    .Pipe(parentsById.GetValueOrDefault);

                yield return Channel.Parse(channelJson, parent, position);
                position++;
            }
        }
    }

    // DM channels (1:1 and group) in the account's open DM list that have the given user as a
    // recipient. 1:1 DMs come first, then group DMs by most recent activity. A DM the account has
    // closed in Discord is not in this list; see OpenDirectMessageChannelAsync.
    public async ValueTask<IReadOnlyList<Channel>> GetDirectMessageChannelsWithUserAsync(
        Snowflake userId,
        CancellationToken cancellationToken = default
    )
    {
        var response = await GetJsonResponseAsync("users/@me/channels", cancellationToken);

        return response
            .EnumerateArray()
            .Where(j => GetRecipientIds(j).Contains(userId))
            .Select(j => Channel.Parse(j))
            .OrderBy(c => c.Kind == ChannelKind.DirectTextChat ? 0 : 1)
            .ThenByDescending(c => c.LastMessageId)
            .ToArray();
    }

    private static IEnumerable<Snowflake> GetRecipientIds(JsonElement channelJson)
    {
        // REST responses carry full user objects in "recipients"; some payloads use "recipient_ids".
        var fromUsers = channelJson
            .GetPropertyOrNull("recipients")
            ?.EnumerateArrayOrNull()
            ?.Select(u => u.GetPropertyOrNull("id")?.GetNonWhiteSpaceStringOrNull())
            ?? [];

        var fromIds = channelJson
            .GetPropertyOrNull("recipient_ids")
            ?.EnumerateArrayOrNull()
            ?.Select(id => id.GetNonWhiteSpaceStringOrNull())
            ?? [];

        foreach (var raw in fromUsers.Concat(fromIds))
        {
            if (ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                yield return new Snowflake(value);
        }
    }

    // Opens the 1:1 DM channel with the given user, as the Discord client's "Message" button does.
    // If the two accounts have talked before, Discord returns the existing channel (history intact)
    // and puts it back in the account's DM list. This is a write to the account, so callers should
    // confirm with the user first. Failures other than an invalid token are non-fatal.
    public async ValueTask<Channel> OpenDirectMessageChannelAsync(
        Snowflake userId,
        CancellationToken cancellationToken = default
    )
    {
        var tokenKind = await ResolveTokenKindAsync(cancellationToken);

        // User accounts send a recipients array (what the official client and discord.py-self send);
        // bots use recipient_id (documented API). The ID is a number, so no escaping is needed.
        var body =
            tokenKind == TokenKind.Bot
                ? $$"""{"recipient_id":"{{userId}}"}"""
                : $$"""{"recipients":["{{userId}}"]}""";

        using var response = await SendRequestAsync(
            HttpMethod.Post,
            "users/@me/channels",
            tokenKind,
            request =>
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

                // The official client sends base64("{}") for DMs opened from a profile.
                if (tokenKind == TokenKind.User)
                    request.Headers.TryAddWithoutValidation("X-Context-Properties", "e30=");
            },
            cancellationToken
        );

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new DiscordChatExporterException("Authentication token is invalid.", true);

        if (!response.IsSuccessStatusCode)
        {
            var reason = (await ReadDiscordErrorReasonAsync(response, cancellationToken)).Replace(token, "[redacted]", StringComparison.Ordinal);
            throw new DiscordChatExporterException(
                $"Discord would not open a DM with user {userId}: {reason}."
            );
        }

        var json = await response.Content.ReadAsJsonAsync(cancellationToken);
        return Channel.Parse(json);
    }

    private static async ValueTask<string> ReadDiscordErrorReasonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("captcha_key", out _))
                    return "Discord wants a captcha. Open the DM once in the Discord app, then search again";

                if (
                    root.TryGetProperty("message", out var message)
                    && message.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(message.GetString())
                )
                {
                    return message.GetString()!.TrimEnd('.');
                }
            }
        }
        catch (JsonException) { }

        return response.StatusCode.ToString().SeparateWords(' ').ToLowerInvariant();
    }

    public async IAsyncEnumerable<Channel> GetGuildThreadsAsync(
        Snowflake guildId,
        bool includeArchived = false,
        Snowflake? before = null,
        Snowflake? after = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        if (guildId == Guild.DirectMessages.Id)
            yield break;

        var channels = await GetGuildChannelsAsync(guildId, cancellationToken);

        foreach (
            var channel in await GetChannelThreadsAsync(
                channels,
                includeArchived,
                before,
                after,
                cancellationToken
            )
        )
        {
            yield return channel;
        }
    }

    public async IAsyncEnumerable<Role> GetGuildRolesAsync(
        Snowflake guildId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        if (guildId == Guild.DirectMessages.Id)
            yield break;

        var url = $"guilds/{guildId}/roles";
        var roles = await _roles.GetAsync(url, async () =>
        {
            var response = await GetJsonResponseAsync(url, cancellationToken);
            return response.EnumerateArray().Select(j => Role.Parse(j)).ToArray();
        }, cancellationToken);
        foreach (var role in roles)
            yield return role;
    }

    public async ValueTask<Member?> TryGetGuildMemberAsync(
        Snowflake guildId,
        Snowflake memberId,
        CancellationToken cancellationToken = default
    )
    {
        if (guildId == Guild.DirectMessages.Id)
            return null;

        var url = $"guilds/{guildId}/members/{memberId}";
        return await _members.GetAsync(url, async () =>
        {
            var response = await TryGetJsonResponseAsync(url, cancellationToken);
            return response?.Pipe(j => Member.Parse(j, guildId));
        }, cancellationToken);
    }

    public async ValueTask<Invite?> TryGetInviteAsync(
        string code,
        CancellationToken cancellationToken = default
    )
    {
        var response = await TryGetJsonResponseAsync($"invites/{code}", cancellationToken);
        return response?.Pipe(Invite.Parse);
    }

    public async ValueTask<Channel> GetChannelAsync(
        Snowflake channelId,
        CancellationToken cancellationToken = default
    )
    {
        var response = await GetJsonResponseAsync($"channels/{channelId}", cancellationToken);

        var parentId = response
            .GetPropertyOrNull("parent_id")
            ?.GetNonWhiteSpaceStringOrNull()
            ?.Pipe(Snowflake.Parse);

        // It's possible for the parent channel to be inaccessible, despite the
        // child channel being accessible.
        // https://github.com/Tyrrrz/DiscordChatExporter/issues/1108
        var parent = parentId is not null
            ? await TryGetChannelAsync(parentId.Value, cancellationToken)
            : null;

        return Channel.Parse(response, parent);
    }

    public async ValueTask<Channel?> TryGetChannelAsync(
        Snowflake channelId,
        CancellationToken cancellationToken = default
    )
    {
        var response = await TryGetJsonResponseAsync($"channels/{channelId}", cancellationToken);
        if (response is null)
            return null;

        var parentId = response
            .Value.GetPropertyOrNull("parent_id")
            ?.GetNonWhiteSpaceStringOrNull()
            ?.Pipe(Snowflake.Parse);

        Channel? parent = null;
        if (parentId is not null)
        {
            // It's possible for the parent channel to be inaccessible, despite the
            // child channel being accessible.
            // https://github.com/Tyrrrz/DiscordChatExporter/issues/1108
            parent = await TryGetChannelAsync(parentId.Value, cancellationToken);
        }

        return Channel.Parse(response.Value, parent);
    }

    public async IAsyncEnumerable<Channel> GetChannelThreadsAsync(
        IReadOnlyList<Channel> channels,
        bool includeArchived = false,
        Snowflake? before = null,
        Snowflake? after = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var filteredChannels = channels
            // Categories cannot have threads
            .Where(c => !c.IsCategory)
            // Voice channels cannot have threads
            .Where(c => !c.IsVoice)
            // Empty channels cannot have threads
            .Where(c => c.IsForum || !c.IsEmpty)
            .Where(c => !c.IsThread)
            // If the 'before' boundary is specified, skip channels that don't have messages
            // for that range, because thread-start event should always be accompanied by a message.
            // Note that we don't perform a similar check for the 'after' boundary, because
            // threads may have messages in range, even if the parent channel doesn't.
            .Where(c => before is null || c.IsForum || c.MayHaveMessagesBefore(before.Value))
            .ToArray();

        // Track yielded thread IDs to avoid duplicates that can occur when a thread transitions
        // from active to archived between the two separate API calls used to fetch threads.
        // https://github.com/Tyrrrz/DiscordChatExporter/issues/1433
        var seenThreadIds = new HashSet<Snowflake>();

        // User accounts can only fetch threads using the search endpoint
        if (await ResolveTokenKindAsync(cancellationToken) == TokenKind.User)
        {
            foreach (var channel in filteredChannels)
            {
                // Either include both active and archived threads, or only active threads
                foreach (
                    var isArchived in includeArchived ? new[] { false, true } : new[] { false }
                )
                {
                    // Offset is just the index of the last thread in the previous batch
                    var currentOffset = 0;
                    var pageStarts = new HashSet<string>();
                    while (true)
                    {
                        var url = new UrlBuilder()
                            .SetPath($"channels/{channel.Id}/threads/search")
                            .SetQueryParameter("sort_by", "last_message_time")
                            .SetQueryParameter("sort_order", "desc")
                            .SetQueryParameter("archived", isArchived.ToString().ToLowerInvariant())
                            .SetQueryParameter("offset", currentOffset.ToString())
                            .Build();

                        // Can be null on channels that the user cannot access or channels without threads
                        var response = await TryGetJsonResponseAsync(url, cancellationToken);
                        if (response is null)
                            break;

                        var page = response.Value.GetProperty("threads");
                        if (response.Value.GetProperty("has_more").GetBoolean()
                            && (page.GetArrayLength() == 0 || !pageStarts.Add(page[0].GetProperty("id").ToString())))
                            throw new DiscordChatExporterException("Thread search stopped advancing. Retry discovery.");

                        var breakOuter = false;

                        foreach (
                            var threadJson in response.Value.GetProperty("threads").EnumerateArray()
                        )
                        {
                            var thread = Channel.Parse(threadJson, channel);

                            // If the 'after' boundary is specified, we can break early,
                            // because threads are sorted by last message timestamp.
                            if (after is not null && !thread.MayHaveMessagesAfter(after.Value))
                            {
                                breakOuter = true;
                                break;
                            }

                            if (seenThreadIds.Add(thread.Id))
                                yield return thread;

                            currentOffset++;
                        }

                        if (breakOuter)
                            break;

                        if (!response.Value.GetProperty("has_more").GetBoolean())
                            break;
                    }
                }
            }
        }
        // Bot accounts can only fetch threads using the threads endpoint
        else
        {
            var guilds = new HashSet<Snowflake>();
            foreach (var channel in filteredChannels)
                guilds.Add(channel.GuildId);

            // Active threads
            foreach (var guildId in guilds)
            {
                var parentsById = filteredChannels.ToDictionary(c => c.Id);

                var url = $"guilds/{guildId}/threads/active";
                var response = await _active.GetAsync(url,
                    () => GetJsonResponseAsync(url, cancellationToken), cancellationToken);

                foreach (var threadJson in response.GetProperty("threads").EnumerateArray())
                {
                    var parent = threadJson
                        .GetPropertyOrNull("parent_id")
                        ?.GetNonWhiteSpaceStringOrNull()
                        ?.Pipe(Snowflake.Parse)
                        .Pipe(parentsById.GetValueOrDefault);

                    if (filteredChannels.Contains(parent))
                    {
                        var thread = Channel.Parse(threadJson, parent);

                        if (seenThreadIds.Add(thread.Id))
                            yield return thread;
                    }
                }
            }

            // Archived threads
            if (includeArchived)
            {
                foreach (var channel in filteredChannels)
                {
                    foreach (var archiveType in channel.IsForum ? new[] { "public" } : new[] { "public", "private" })
                    {
                        string? currentBefore = null;
                        var cursors = new HashSet<string>();

                        while (true)
                        {
                            // Threads are sorted by archive timestamp, not by last message timestamp
                            var url = new UrlBuilder()
                                .SetPath($"channels/{channel.Id}/threads/archived/{archiveType}")
                                .SetQueryParameter("before", currentBefore)
                                .Build();

                            // Can be null on certain channels
                            var response = await TryGetJsonResponseAsync(url, cancellationToken);
                            if (response is null)
                                break;

                            foreach (
                                var threadJson in response
                                    .Value.GetProperty("threads")
                                    .EnumerateArray()
                            )
                            {
                                var thread = Channel.Parse(threadJson, channel);

                                currentBefore = threadJson
                                    .GetProperty("thread_metadata")
                                    .GetProperty("archive_timestamp")
                                    .GetString();

                                if (seenThreadIds.Add(thread.Id))
                                    yield return thread;
                            }

                            if (!response.Value.GetProperty("has_more").GetBoolean())
                                break;
                            if (currentBefore is null || !cursors.Add(currentBefore))
                                throw new DiscordChatExporterException("Archive cursor stopped advancing. Retry discovery.");
                        }
                    }
                }
            }
        }
    }

    private async ValueTask<Message?> TryGetFirstMessageAsync(
        Snowflake channelId,
        Snowflake? after = null,
        CancellationToken cancellationToken = default
    )
    {
        var url = new UrlBuilder()
            .SetPath($"channels/{channelId}/messages")
            .SetQueryParameter("limit", "1")
            .SetQueryParameter("after", (after ?? Snowflake.Zero).ToString())
            .Build();

        var response = await GetJsonResponseAsync(url, cancellationToken);
        var message = response.EnumerateArray().Select(Message.Parse).FirstOrDefault();

        return message;
    }

    private async ValueTask<Message?> TryGetLastMessageAsync(
        Snowflake channelId,
        Snowflake? before = null,
        CancellationToken cancellationToken = default
    )
    {
        var url = new UrlBuilder()
            .SetPath($"channels/{channelId}/messages")
            .SetQueryParameter("limit", "1")
            .SetQueryParameter("before", before?.ToString())
            .Build();

        var response = await GetJsonResponseAsync(url, cancellationToken);
        return response.EnumerateArray().Select(Message.Parse).LastOrDefault();
    }

    public async ValueTask<Message?> TryGetMessageAsync(
        Snowflake channelId,
        Snowflake messageId,
        CancellationToken cancellationToken = default
    )
    {
        var url = new UrlBuilder()
            .SetPath($"channels/{channelId}/messages")
            .SetQueryParameter("around", messageId.ToString())
            .SetQueryParameter("limit", "1")
            .Build();

        var response = await TryGetJsonResponseAsync(url, cancellationToken);
        if (response is null)
            return null;

        return response
            .Value.EnumerateArray()
            .Select(Message.Parse)
            .FirstOrDefault(message => message.Id == messageId);
    }

    private async ValueTask<Message?> ResolveThreadStarterMessageAsync(
        Message message,
        CancellationToken cancellationToken = default
    )
    {
        if (message.Kind != MessageKind.ThreadStarterMessage)
            return message;

        if (message.Reference?.ChannelId is not { } channelId)
            return null;
        if (message.Reference?.MessageId is not { } messageId)
            return null;

        return await TryGetMessageAsync(channelId, messageId, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<Message>> GetMessageProbePageAfterAsync(
        Snowflake channelId,
        Snowflake after,
        Snowflake? before = null,
        CancellationToken cancellationToken = default
    )
    {
        var url = new UrlBuilder()
            .SetPath($"channels/{channelId}/messages")
            .SetQueryParameter("limit", MessageCountEstimator.PageSize.ToString())
            .SetQueryParameter("after", after.ToString())
            .SetQueryParameter("before", before?.ToString())
            .Build();

        var response = await GetJsonResponseAsync(url, cancellationToken);
        return response.EnumerateArray().Select(Message.Parse).Reverse().ToArray();
    }

    private static MessageDensitySample? TryCreateDensitySample(IReadOnlyList<Message> page)
    {
        if (page.Count < 2)
            return null;

        var span = (page[^1].Timestamp - page[0].Timestamp).Duration().TotalSeconds;
        return span > 0 ? new MessageDensitySample(page[0].Timestamp, page.Count / span) : null;
    }

    public async ValueTask<long?> EstimateMessageCountByDensityAsync(
        Channel channel,
        Snowflake? after = null,
        Snowflake? before = null,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var firstPage = await GetMessageProbePageAfterAsync(
                channel.Id,
                after ?? Snowflake.Zero,
                before,
                cancellationToken
            );

            if (firstPage.Count == 0)
                return 0;

            var lastMessage = await TryGetLastMessageAsync(channel.Id, before, cancellationToken);
            if (lastMessage is null || lastMessage.Timestamp < firstPage[0].Timestamp)
                return firstPage.Count;

            var hasMoreMessages = firstPage[^1].Id != lastMessage.Id;
            if (!MessageCountEstimator.ShouldEstimate(firstPage.Count, hasMoreMessages))
                return firstPage.Count;

            var samples = new List<MessageDensitySample>();
            if (TryCreateDensitySample(firstPage) is { } firstSample)
                samples.Add(firstSample);

            const int sampleCount = 10;
            var start = firstPage[0].Timestamp;
            var end = lastMessage.Timestamp;
            var duration = end - start;

            for (var i = 1; i < sampleCount - 1; i++)
            {
                var fraction = i / (double)(sampleCount - 1);
                var sampleTime = start + duration * fraction;
                var page = await GetMessageProbePageAfterAsync(
                    channel.Id,
                    Snowflake.FromDate(sampleTime),
                    before,
                    cancellationToken
                );

                if (TryCreateDensitySample(page) is { } sample)
                    samples.Add(sample);
            }

            if (
                TryCreateDensitySample(
                    await GetMessageProbePageAfterAsync(
                        channel.Id,
                        Snowflake.FromDate(end - TimeSpan.FromSeconds(1)),
                        before,
                        cancellationToken
                    )
                ) is
                { } lastSample
            )
            {
                samples.Add(lastSample);
            }

            var estimated = MessageCountEstimator.EstimateTotal(start, end, samples);
            return estimated is not null ? Math.Max(firstPage.Count, estimated.Value) : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async IAsyncEnumerable<Message> GetMessagesAsync(
        Snowflake channelId,
        Snowflake? after = null,
        Snowflake? before = null,
        IProgress<Percentage>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        // Get the last message in the specified range, so we can later calculate the
        // progress based on the difference between message timestamps.
        // This also snapshots the boundaries, which means that messages posted after
        // the export started will not appear in the output.
        var lastMessage = await TryGetLastMessageAsync(channelId, before, cancellationToken);
        if (lastMessage is null || after is not null && lastMessage.Id.Value <= after.Value.Value)
            yield break;

        // Keep track of the first message in range in order to calculate the progress
        var firstMessage = default(Message);

        var currentAfter = after ?? Snowflake.Zero;
        while (true)
        {
            var url = new UrlBuilder()
                .SetPath($"channels/{channelId}/messages")
                .SetQueryParameter("limit", "100")
                .SetQueryParameter("after", currentAfter.ToString())
                .Build();

            var response = await GetJsonResponseAsync(url, cancellationToken);

            var messages = response
                .EnumerateArray()
                .Select(Message.Parse)
                // Messages are returned from newest to oldest, so we need to reverse them
                .Reverse()
                .ToArray();

            // Break if there are no messages (can happen if messages are deleted during execution)
            if (!messages.Any())
                yield break;

            // If all messages are empty, make sure that it's not because the bot account doesn't
            // have the MESSAGE_CONTENT intent enabled.
            // https://github.com/Tyrrrz/DiscordChatExporter/issues/1106#issuecomment-1741548959
            if (messages.All(m => m.IsEmpty))
                await EnsureMessageContentIntentAsync(cancellationToken);

            var previousAfter = currentAfter;
            foreach (var message in messages)
            {
                if (message.Id.Value <= currentAfter.Value)
                    continue;
                if (message.Id.Value > lastMessage.Id.Value)
                    yield break;
                firstMessage ??= message;

                // Ensure that the messages are in range. Use snowflake IDs instead of
                // timestamps so same-millisecond boundary messages are still excluded.
                if (before is not null && message.Id.Value >= before.Value.Value)
                    yield break;

                // Report progress based on timestamps
                if (progress is not null)
                {
                    var exportedDuration = (message.Timestamp - firstMessage.Timestamp).Duration();
                    var totalDuration = (lastMessage.Timestamp - firstMessage.Timestamp).Duration();

                    progress.Report(
                        Percentage.FromFraction(
                            // Avoid division by zero if all messages have the exact same timestamp
                            // (which happens when there's only one message in the channel)
                            totalDuration > TimeSpan.Zero
                                ? exportedDuration / totalDuration
                                : 1
                        )
                    );
                }

                var resolvedMessage = await ResolveThreadStarterMessageAsync(
                    message,
                    cancellationToken
                );
                if (resolvedMessage is not null)
                    yield return resolvedMessage;

                currentAfter = message.Id;
                if (currentAfter.Value >= lastMessage.Id.Value)
                    yield break;
            }
            if (previousAfter == currentAfter)
                throw new DiscordChatExporterException("Message page stopped advancing. Retry this post.");
        }
    }

    public async IAsyncEnumerable<Message> GetMessagesInReverseAsync(
        Snowflake channelId,
        Snowflake? after = null,
        Snowflake? before = null,
        IProgress<Percentage>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        // Get the first message in the specified range, so we can later calculate the
        // progress based on the difference between message timestamps.
        // Snapshotting is not necessary here because new messages can't appear in the past.
        var firstMessage = await TryGetFirstMessageAsync(channelId, after, cancellationToken);
        if (
            firstMessage is null
            || before is not null && firstMessage.Id.Value >= before.Value.Value
        )
            yield break;

        // Keep track of the last message in range in order to calculate the progress
        var lastMessage = default(Message);

        var currentBefore = before;
        while (true)
        {
            var url = new UrlBuilder()
                .SetPath($"channels/{channelId}/messages")
                .SetQueryParameter("limit", "100")
                .SetQueryParameter("before", currentBefore?.ToString())
                .Build();

            var response = await GetJsonResponseAsync(url, cancellationToken);

            var messages = response.EnumerateArray().Select(Message.Parse).ToArray();

            // Break if there are no messages (can happen if messages are deleted during execution)
            if (!messages.Any())
                yield break;

            // If all messages are empty, make sure that it's not because the bot account doesn't
            // have the MESSAGE_CONTENT intent enabled.
            // https://github.com/Tyrrrz/DiscordChatExporter/issues/1106#issuecomment-1741548959
            if (messages.All(m => m.IsEmpty))
                await EnsureMessageContentIntentAsync(cancellationToken);

            foreach (var message in messages)
            {
                // Reverse exports walk newest to oldest, so once we hit the lower
                // exclusive bound, every later item in the page is also out of range.
                if (after is not null && message.Id.Value <= after.Value.Value)
                    yield break;

                lastMessage ??= message;

                // Report progress based on timestamps
                if (progress is not null)
                {
                    var exportedDuration = (lastMessage.Timestamp - message.Timestamp).Duration();
                    var totalDuration = (lastMessage.Timestamp - firstMessage.Timestamp).Duration();

                    progress.Report(
                        Percentage.FromFraction(
                            // Avoid division by zero if all messages have the exact same timestamp
                            // (which happens when there's only one message in the channel)
                            totalDuration > TimeSpan.Zero
                                ? exportedDuration / totalDuration
                                : 1
                        )
                    );
                }

                var resolvedMessage = await ResolveThreadStarterMessageAsync(
                    message,
                    cancellationToken
                );
                if (resolvedMessage is not null)
                    yield return resolvedMessage;
            }

            currentBefore = messages.Last().Id;
            if (currentBefore.Value.Value <= firstMessage.Id.Value)
                yield break;
        }
    }

    public async IAsyncEnumerable<User> GetMessageReactionsAsync(
        Snowflake channelId,
        Snowflake messageId,
        Emoji emoji,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var reactionName = emoji.Id is not null
            // Custom emoji
            ? emoji.Name + ':' + emoji.Id
            // Standard emoji
            : emoji.Name;

        var currentAfter = Snowflake.Zero;
        while (true)
        {
            var url = new UrlBuilder()
                .SetPath(
                    $"channels/{channelId}/messages/{messageId}/reactions/{Uri.EscapeDataString(reactionName)}"
                )
                .SetQueryParameter("limit", "100")
                .SetQueryParameter("after", currentAfter.ToString())
                .Build();

            // Can be null on reactions with an emoji that has been deleted (?)
            // https://github.com/Tyrrrz/DiscordChatExporter/issues/1226
            var response = await TryGetJsonResponseAsync(url, cancellationToken);
            if (response is null)
                yield break;

            var count = 0;
            foreach (var userJson in response.Value.EnumerateArray())
            {
                var user = User.Parse(userJson);
                yield return user;

                currentAfter = user.Id;
                count++;
            }

            if (count <= 0)
                yield break;
        }
    }
}
