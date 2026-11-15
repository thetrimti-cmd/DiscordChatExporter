using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using CliFx;
using CliFx.Infrastructure;
using DiscordChatExporter.Cli.Commands.Base;
using DiscordChatExporter.Cli.Commands.Shared;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Discord.Data;
using FluentAssertions;
using Xunit;

namespace DiscordChatExporter.Cli.Tests.Specs;

public sealed class ExportCommandOutputPathSpecs
{
    private sealed class TestExportCommand : ExportCommandBase
    {
        public ValueTask RunAsync(IConsole console, IReadOnlyList<Channel> channels) =>
            ExportAsync(console, channels);
    }

    private static Channel CreateChannel() =>
        new(
            new Snowflake(2),
            ChannelKind.GuildTextChat,
            new Snowflake(1),
            null,
            "general",
            null,
            null,
            null,
            false,
            new Snowflake(3)
        );

    [Fact]
    public async Task Ambiguous_thread_export_path_is_rejected_before_fetching_threads()
    {
        var command = new TestExportCommand
        {
            Token = "not-used-before-validation",
            OutputPath = Path.Combine(Path.GetTempPath(), "single-output.json"),
            ThreadInclusionMode = ThreadInclusionMode.All,
        };

        var act = async () => await command.RunAsync(new FakeConsole(), [CreateChannel()]);

        await act.Should()
            .ThrowAsync<CommandException>()
            .WithMessage("*output path is neither a directory nor a template*");
    }
}
