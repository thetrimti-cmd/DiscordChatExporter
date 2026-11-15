using System;
using System.IO;
using DiscordChatExporter.Core.Discord;
using DiscordChatExporter.Core.Discord.Data;
using DiscordChatExporter.Core.Exporting;
using DiscordChatExporter.Core.Exporting.Filtering;
using DiscordChatExporter.Core.Exporting.Partitioning;
using FluentAssertions;
using Xunit;

namespace DiscordChatExporter.Cli.Tests.Specs;

public sealed class ExportRequestPathSpecs : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(),
        "DceExportPath_" + Guid.NewGuid().ToString("N")
    );

    public ExportRequestPathSpecs() => Directory.CreateDirectory(_dir);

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

    private static ExportRequest CreateRequest(string outputPath, string channelName)
    {
        var guild = new Guild(new Snowflake(1), "Test Guild", "");
        var channel = new Channel(
            new Snowflake(2),
            ChannelKind.GuildTextChat,
            guild.Id,
            null,
            channelName,
            null,
            null,
            null,
            false,
            null
        );

        return new ExportRequest(
            guild,
            channel,
            outputPath,
            null,
            ExportFormat.Json,
            null,
            null,
            PartitionLimit.Null,
            MessageFilter.Null,
            false,
            true,
            false,
            false,
            "en-US",
            true
        );
    }

    [Fact]
    public void Dots_introduced_by_template_values_do_not_turn_directories_into_files()
    {
        var request = CreateRequest(Path.Combine(_dir, "%C"), "general.archive");

        request.OutputDirPath.Should().Be(Path.Combine(_dir, "general.archive"));
        Path.GetFileName(request.OutputFilePath)
            .Should()
            .Be("Test Guild - general.archive [2].json");
    }

    [Fact]
    public void Extensions_in_the_original_template_still_produce_file_paths()
    {
        var request = CreateRequest(Path.Combine(_dir, "%C.json"), "general.archive");

        request.OutputFilePath.Should().Be(Path.Combine(_dir, "general.archive.json"));
    }
}
