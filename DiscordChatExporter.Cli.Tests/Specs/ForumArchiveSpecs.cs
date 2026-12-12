using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Discord.Data;
using DiscordChatExporter.Core.Exporting;
using DiscordChatExporter.Core.Exporting.Filtering;
using DiscordChatExporter.Core.Exporting.Partitioning;
using FluentAssertions;
using Xunit;

namespace DiscordChatExporter.Cli.Tests.Specs;

public class ForumArchiveSpecs
{
    private sealed class NoRequestsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException($"Unexpected API request: {request.RequestUri}");
    }

    private sealed class ForumHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            Calls.Add(path);
            var json = path switch
            {
                "/api/v10/users/@me" => "{}",
                "/api/v10/guilds/1/channels" =>
                    """[{"id":"2","guild_id":"1","position":0,"name":"Builds","type":15,"available_tags":[{"id":"8","name":"Mage"}]},{"id":"5","guild_id":"1","position":1,"type":15}]""",
                _ when path.StartsWith("/api/v10/channels/2/threads/search", StringComparison.Ordinal)
                    && path.Contains("archived=true", StringComparison.Ordinal) =>
                    """{"has_more":false,"threads":[{"id":"3","type":11},{"id":"4","type":11,"thread_metadata":{"archived":true}}]}""",
                _ when path.StartsWith("/api/v10/channels/2/threads/search", StringComparison.Ordinal) =>
                    """{"has_more":false,"threads":[{"id":"3","type":11,"applied_tags":["8"],"owner_id":"7"}]}""",
                _ => throw new InvalidOperationException("Unexpected route")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    [Fact]
    public async Task Guild_browsing_and_repeated_discovery_only_request_selected_forum_once()
    {
        var handler = new ForumHandler();
        using var http = new HttpClient(handler);
        var client = new DiscordClient("fixture", RateLimitPreference.RespectAll, http);
        var guild = new Snowflake(1);
        var parents = await client.GetGuildChannelsAsync(guild).ToArrayAsync();
        await client.GetGuildChannelsAsync(guild).ToArrayAsync();
        handler.Calls.Should().Equal("/api/v10/users/@me", "/api/v10/guilds/1/channels");
        var posts = await client.DiscoverPostsAsync(parents[0], true, default);
        await client.DiscoverPostsAsync(parents[0], true, default);
        handler.Calls.Should().HaveCount(4);
        posts.Select(p => p.Id.Value).Should().Equal(3UL, 4UL);
        posts[0].AppliedTags!["8"].Should().Be("Mage");
        posts[0].OwnerId.Should().Be("7");
        posts[1].IsArchived.Should().BeTrue();
    }

    private sealed class BotForumHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (Calls == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            var path = request.RequestUri!.PathAndQuery;
            var body = path switch
            {
                "/api/v10/users/@me" => "{}",
                "/api/v10/guilds/1/threads/active" =>
                    """{"threads":[{"type":11,"parent_id":"2","id":"3"},{"type":11,"parent_id":"5","id":"6"}]}""",
                _ when path.StartsWith("/api/v10/channels/2/threads/archived/public", StringComparison.Ordinal) =>
                    """{"threads":[{"type":11,"parent_id":"2","id":"4","thread_metadata":{"archived":true,"archive_timestamp":"2026-01-01T00:00:00Z"}}],"has_more":false}""",
                _ => throw new InvalidOperationException("Unnecessary or private archive request")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Bot_reuses_guild_active_page_and_only_checks_public_archives_for_forums()
    {
        var handler = new BotForumHandler();
        using var http = new HttpClient(handler);
        var client = new DiscordClient("fixture", RateLimitPreference.RespectAll, http);
        var forum = new Channel(new Snowflake(2), ChannelKind.GuildForum, new Snowflake(1),
            null, "Guides", null, null, null, false, null);
        var first = await client.DiscoverPostsAsync(forum, true, default);
        var second = await client.DiscoverPostsAsync(forum with { Id = new Snowflake(5) }, false, default);
        first.Select(p => p.Id.Value).Should().Equal(3UL, 4UL);
        second.Select(p => p.Id.Value).Should().Equal(6UL);
        handler.Calls.Should().Be(4);
    }

    [Theory]
    [InlineData(ChannelKind.GuildForum)]
    [InlineData(ChannelKind.GuildMedia)]
    public async Task Forum_posts_preserve_parent_and_starter_and_skip_reaction_requests_by_default(
        ChannelKind kind
    )
    {
        var guild = new Guild(new Snowflake(1), "Test", "");
        var parent = new Channel(
            new Snowflake(2),
            kind,
            guild.Id,
            null,
            "Builds",
            null,
            null,
            null,
            false,
            null
        );
        var thread = new Channel(
            new Snowflake(3),
            ChannelKind.GuildPublicThread,
            guild.Id,
            parent,
            "Build guide",
            null,
            null,
            null,
            true,
            new Snowflake(3)
        );
        var request = new ExportRequest(
            guild,
            thread,
            Path.Combine(Path.GetTempPath(), "guide.json"),
            null,
            ExportFormat.Json,
            null,
            null,
            PartitionLimit.Null,
            MessageFilter.Null,
            false,
            false,
            false,
            false,
            null,
            true
        );
        using var http = new HttpClient(new NoRequestsHandler());
        var discord = new DiscordClient(
            "not-a-real-token",
            RateLimitPreference.RespectAll,
            http,
            (_, _) => default
        );
        var context = new ExportContext(discord, request);
        var author = new User(new Snowflake(4), false, null, "alice", "Alice", "");
        var message = new Message(
            thread.Id,
            MessageKind.Default,
            MessageFlags.None,
            author,
            DateTimeOffset.UnixEpoch,
            null,
            null,
            false,
            "**Build**",
            [],
            [],
            [],
            [new Reaction(new Emoji(null, "👍", false), 7)],
            [],
            null,
            null,
            null,
            null
        );

        using var stream = new MemoryStream();
        await using (var writer = new JsonMessageWriter(stream, context))
        {
            await writer.WritePreambleAsync();
            await writer.WriteMessageAsync(message);
            await writer.WritePostambleAsync();
        }

        using var json = JsonDocument.Parse(stream.ToArray());
        var channel = json.RootElement.GetProperty("channel");
        channel.GetProperty("starterMessageId").GetString().Should().Be("3");
        channel.GetProperty("parentType").GetString().Should().Be(kind.ToString());
        channel.GetProperty("isArchived").GetBoolean().Should().BeTrue();
        var reaction = json.RootElement.GetProperty("messages")[0].GetProperty("reactions")[0];
        reaction.GetProperty("count").GetInt32().Should().Be(7);
        reaction.GetProperty("usersFetched").GetBoolean().Should().BeFalse();
        reaction.GetProperty("users").GetArrayLength().Should().Be(0);
    }
}
