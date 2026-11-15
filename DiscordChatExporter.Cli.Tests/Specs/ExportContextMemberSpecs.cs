using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Discord.Data;
using DiscordChatExporter.Core.Exceptions;
using DiscordChatExporter.Core.Exporting;
using DiscordChatExporter.Core.Exporting.Filtering;
using DiscordChatExporter.Core.Exporting.Partitioning;
using FluentAssertions;
using Xunit;

namespace DiscordChatExporter.Cli.Tests.Specs;

public sealed class ExportContextMemberSpecs : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(),
        "DceMembers_" + Guid.NewGuid().ToString("N")
    );

    public ExportContextMemberSpecs() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class QueueHttpMessageHandler(IReadOnlyCollection<HttpResponseMessage> responses)
        : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            _responses.Should().NotBeEmpty($"a response is required for {request.RequestUri}");
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private ExportContext CreateContext(HttpClient httpClient)
    {
        var guild = new Guild(new Snowflake(1), "Test Guild", "");
        var channel = new Channel(
            new Snowflake(2),
            ChannelKind.GuildTextChat,
            guild.Id,
            null,
            "general",
            null,
            null,
            null,
            false,
            null
        );
        var request = new ExportRequest(
            guild,
            channel,
            Path.Combine(_dir, "chat.json"),
            null,
            ExportFormat.Json,
            null,
            null,
            PartitionLimit.Null,
            MessageFilter.Null,
            isReverseMessageOrder: false,
            shouldFormatMarkdown: true,
            shouldDownloadAssets: false,
            shouldReuseAssets: false,
            locale: "en-US",
            isUtcNormalizationEnabled: true
        );
        var discord = new DiscordClient(
            "fake-token",
            RateLimitPreference.RespectAll,
            httpClient,
            (_, _) => default
        );
        return new ExportContext(discord, request);
    }

    [Fact]
    public async Task Populate_member_treats_forbidden_optional_lookups_as_unresolved()
    {
        using var httpClient = new HttpClient(
            new QueueHttpMessageHandler([
                new HttpResponseMessage(HttpStatusCode.OK),
                new HttpResponseMessage(HttpStatusCode.NotFound),
                new HttpResponseMessage(HttpStatusCode.Forbidden),
            ])
        );
        var context = CreateContext(httpClient);
        var missingUserId = new Snowflake(3);

        await context.PopulateMemberAsync(missingUserId);

        context.TryGetMember(missingUserId).Should().BeNull();
    }

    [Fact]
    public async Task Populate_member_uses_message_user_when_guild_lookup_is_forbidden()
    {
        using var httpClient = new HttpClient(
            new QueueHttpMessageHandler([
                new HttpResponseMessage(HttpStatusCode.OK),
                new HttpResponseMessage(HttpStatusCode.Forbidden),
            ])
        );
        var context = CreateContext(httpClient);
        var user = new User(new Snowflake(3), false, 1, "fallback", "Fallback User", "");

        await context.PopulateMemberAsync(user);

        context.TryGetMember(user.Id)!.User.Should().Be(user);
    }

    [Fact]
    public async Task Populate_member_preserves_fatal_lookup_failures()
    {
        using var httpClient = new HttpClient(
            new QueueHttpMessageHandler([
                new HttpResponseMessage(HttpStatusCode.OK),
                new HttpResponseMessage(HttpStatusCode.NotFound),
                new HttpResponseMessage(HttpStatusCode.Unauthorized),
            ])
        );
        var context = CreateContext(httpClient);

        var act = async () => await context.PopulateMemberAsync(new Snowflake(3));

        var exception = await act.Should().ThrowAsync<DiscordChatExporterException>();
        exception.Which.IsFatal.Should().BeTrue();
    }
}
