using System;
using System.IO;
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
