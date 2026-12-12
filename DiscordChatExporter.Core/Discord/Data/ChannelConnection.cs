using System.Collections.Generic;
using System.Linq;

namespace DiscordChatExporter.Core.Discord.Data;

public record ChannelConnection(Channel Channel, IReadOnlyList<ChannelConnection> Children)
{
    public static IReadOnlyList<ChannelConnection> BuildTree(IReadOnlyList<Channel> channels)
    {
        var children = channels.Where(c => c.Parent is not null).ToLookup(c => c.Parent!.Id);
        IReadOnlyList<ChannelConnection> GetChildren(Channel parent) =>
            children[parent.Id]
                .Select(c => new ChannelConnection(c, GetChildren(c)))
                .ToArray();

        return channels
            .Where(c => c.Parent is null)
            .Select(c => new ChannelConnection(c, GetChildren(c)))
            .ToArray();
    }
}
