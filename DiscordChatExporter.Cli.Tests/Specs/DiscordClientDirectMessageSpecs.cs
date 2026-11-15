using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Discord.Data;
using DiscordChatExporter.Core.Exceptions;
using FluentAssertions;
using Xunit;

namespace DiscordChatExporter.Cli.Tests.Specs;

// Finding DMs by user ID: the lookup reads the account's DM list, and opening a closed DM POSTs to
// users/@me/channels with the payload shape each token kind uses. These run against a recorded fake
// HTTP handler, so they prove the request shape we send, not that Discord accepts it.
public sealed class DiscordClientDirectMessageSpecs
{
    private static readonly Snowflake TargetUserId = new(222222222222222222);

    [Fact]
    public async Task Lookup_returns_one_to_one_dms_before_group_dms_and_skips_other_users()
    {
        var handler = new RecordingHttpMessageHandler([
            Json(HttpStatusCode.OK, UserJson("123456789012345678", "me")),
            Json(
                HttpStatusCode.OK,
                $$"""
                [
                  {{GroupDmJson(
                    "300",
                    "Group with target",
                    "900",
                    TargetUserId.ToString(),
                    "333"
                )}},
                  {{DirectDmJson("100", "500", "333333333333333333", "someone-else")}},
                  {{DirectDmJson("200", "400", TargetUserId.ToString(), "target")}},
                  {{GroupDmJson("301", "Group without target", "950", "333")}}
                ]
                """
            ),
        ]);
        var discord = CreateClient(handler);

        var channels = await discord.GetDirectMessageChannelsWithUserAsync(TargetUserId);

        channels.Select(c => c.Id.Value).Should().Equal(200UL, 300UL);
        channels[0].Kind.Should().Be(ChannelKind.DirectTextChat);
        channels[0].Name.Should().Be("Target");
        handler.Requests.Last().Method.Should().Be(HttpMethod.Get);
        handler.Requests.Last().Path.Should().Be("/api/v10/users/@me/channels");
    }

    [Fact]
    public async Task Lookup_reads_recipient_ids_when_full_recipient_objects_are_absent()
    {
        var handler = new RecordingHttpMessageHandler([
            Json(HttpStatusCode.OK, UserJson("123456789012345678", "me")),
            Json(
                HttpStatusCode.OK,
                $$"""
                [{ "id": "200", "type": 1, "last_message_id": "400", "recipient_ids": ["{{TargetUserId}}"] }]
                """
            ),
        ]);

        var channels = await CreateClient(handler)
            .GetDirectMessageChannelsWithUserAsync(TargetUserId);

        channels.Should().ContainSingle().Which.Id.Should().Be(new Snowflake(200));
    }

    [Fact]
    public async Task Opening_a_dm_with_a_user_token_posts_a_recipients_array()
    {
        var handler = new RecordingHttpMessageHandler([
            Json(HttpStatusCode.OK, UserJson("123456789012345678", "me")),
            Json(HttpStatusCode.OK, DirectDmJson("200", "400", TargetUserId.ToString(), "target")),
        ]);

        var channel = await CreateClient(handler).OpenDirectMessageChannelAsync(TargetUserId);

        channel.Id.Should().Be(new Snowflake(200));
        channel.Kind.Should().Be(ChannelKind.DirectTextChat);

        var post = handler.Requests.Last();
        post.Method.Should().Be(HttpMethod.Post);
        post.Path.Should().Be("/api/v10/users/@me/channels");
        post.Body.Should().Be($$"""{"recipients":["{{TargetUserId}}"]}""");
        post.ContentType.Should().Be("application/json");
        post.Authorization.Should().Be("test-token");
        post.ContextProperties.Should().Be("e30=");
    }

    [Fact]
    public async Task Opening_a_dm_with_a_bot_token_posts_a_recipient_id()
    {
        var handler = new RecordingHttpMessageHandler([
            // The user-token probe fails, so the client retries the probe as a bot.
            Json(HttpStatusCode.Unauthorized, """{"message": "401: Unauthorized", "code": 0}"""),
            Json(HttpStatusCode.OK, UserJson("123456789012345678", "bot")),
            Json(HttpStatusCode.OK, DirectDmJson("200", "400", TargetUserId.ToString(), "target")),
        ]);

        await CreateClient(handler).OpenDirectMessageChannelAsync(TargetUserId);

        var post = handler.Requests.Last();
        post.Method.Should().Be(HttpMethod.Post);
        post.Body.Should().Be($$"""{"recipient_id":"{{TargetUserId}}"}""");
        post.Authorization.Should().Be("Bot test-token");
        post.ContextProperties.Should().BeNull();
    }

    [Fact]
    public async Task A_refused_dm_open_is_a_non_fatal_error_carrying_discords_message()
    {
        var handler = new RecordingHttpMessageHandler([
            Json(HttpStatusCode.OK, UserJson("123456789012345678", "me")),
            Json(HttpStatusCode.BadRequest, """{"message": "Unknown User", "code": 10013}"""),
        ]);

        var act = async () =>
            await CreateClient(handler).OpenDirectMessageChannelAsync(TargetUserId);

        var error = (await act.Should().ThrowAsync<DiscordChatExporterException>()).Which;
        error.IsFatal.Should().BeFalse();
        error.Message.Should().Contain("Unknown User").And.Contain(TargetUserId.ToString());
    }

    [Fact]
    public async Task A_captcha_challenge_explains_how_to_get_past_it()
    {
        var handler = new RecordingHttpMessageHandler([
            Json(HttpStatusCode.OK, UserJson("123456789012345678", "me")),
            Json(
                HttpStatusCode.BadRequest,
                """{"captcha_key": ["captcha-required"], "captcha_sitekey": "x", "captcha_service": "hcaptcha"}"""
            ),
        ]);

        var act = async () =>
            await CreateClient(handler).OpenDirectMessageChannelAsync(TargetUserId);

        var error = (await act.Should().ThrowAsync<DiscordChatExporterException>()).Which;
        error.IsFatal.Should().BeFalse();
        error.Message.Should().Contain("captcha");
    }

    private static DiscordClient CreateClient(HttpMessageHandler handler) =>
        new(
            "test-token",
            RateLimitPreference.IgnoreAll,
            new HttpClient(handler),
            (_, _) => ValueTask.CompletedTask
        );

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json) =>
        new(statusCode) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string UserJson(string id, string username) =>
        $$"""
            { "id": "{{id}}", "username": "{{username}}", "global_name": null, "discriminator": "0", "avatar": null }
            """;

    // A recipient's display name is their username with the first letter capitalized.
    private static string RecipientJson(string id, string username) =>
        $$"""
            {
              "id": "{{id}}",
              "username": "{{username}}",
              "global_name": "{{char.ToUpperInvariant(username[0]) + username[1..]}}",
              "discriminator": "0",
              "avatar": null
            }
            """;

    private static string DirectDmJson(
        string channelId,
        string lastMessageId,
        string recipientId,
        string recipientName
    ) =>
        $$"""
            {
              "id": "{{channelId}}",
              "type": 1,
              "last_message_id": "{{lastMessageId}}",
              "recipients": [{{RecipientJson(recipientId, recipientName)}}]
            }
            """;

    private static string GroupDmJson(
        string channelId,
        string name,
        string lastMessageId,
        params string[] recipientIds
    )
    {
        var recipients = string.Join(",", recipientIds.Select(id => RecipientJson(id, "u" + id)));

        return $$"""
            {
              "id": "{{channelId}}",
              "type": 3,
              "name": "{{name}}",
              "last_message_id": "{{lastMessageId}}",
              "recipients": [{{recipients}}]
            }
            """;
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Path,
        string? Body,
        string? ContentType,
        string? Authorization,
        string? ContextProperties
    );

    private sealed class RecordingHttpMessageHandler(
        IReadOnlyCollection<HttpResponseMessage> responses
    ) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            // Read everything now: the client disposes the request (and its content) after sending.
            Requests.Add(
                new RecordedRequest(
                    request.Method,
                    request.RequestUri!.AbsolutePath,
                    request.Content is null
                        ? null
                        : await request.Content.ReadAsStringAsync(cancellationToken),
                    request.Content?.Headers.ContentType?.MediaType,
                    request.Headers.TryGetValues("Authorization", out var auth)
                        ? auth.Single()
                        : null,
                    request.Headers.TryGetValues("X-Context-Properties", out var props)
                        ? props.Single()
                        : null
                )
            );

            if (!_responses.TryDequeue(out var response))
                throw new InvalidOperationException("Unexpected HTTP request.");

            return response;
        }
    }
}
