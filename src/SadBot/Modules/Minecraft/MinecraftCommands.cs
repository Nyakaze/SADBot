using System.Net;
using Crovus.Client;
using Crovus.Factory;
using Crovus.Models;
using Crovus.Rest;
using Microsoft.Extensions.Options;
using SadBot.Discord;
using SadBot.Modules.Birthdays;

namespace SadBot.Modules.Minecraft;

public sealed class MinecraftCommands(
    CrovusClient client,
    MinecraftBoard board,
    IOptions<MinecraftOptions> options) : ICommandModule
{
    private const string Channel = "channel";

    public SlashCommandFactory Command { get; } = SlashCommandFactory.Slash("minecraft", "Manage the Minecraft board")
        .GuildOnly()
        .RequiringPermissions(DiscordPermissions.ManageGuild)
        .AddSubCommand("board", "Post the live Minecraft server board in a channel",
            sub => sub.AddOption(CommandOptionFactory.Channel(Channel, "Where the board is posted").AsRequired()
                .WithChannelTypes(ChannelType.GuildText, ChannelType.GuildAnnouncement)))
        .AddSubCommand("board-remove", "Delete the live Minecraft server board");

    public Task ExecuteAsync(DiscordInteraction interaction, CancellationToken cancellationToken)
    {
        if (interaction.GuildId is not { } guildId)
            return client.ReplyAsync(interaction, "This command only works on a server.", cancellationToken);

        if (!BirthdayAdminCommands.IsAdmin(interaction))
            return client.ReplyAsync(interaction, "You need the **Manage Server** permission for this.",
                cancellationToken);

        return interaction.SubCommand switch
        {
            "board" => PublishAsync(interaction, guildId, cancellationToken),
            "board-remove" => RemoveAsync(interaction, guildId, cancellationToken),
            _ => client.ReplyAsync(interaction, "Unknown command.", cancellationToken)
        };
    }

    private async Task PublishAsync(DiscordInteraction interaction, ulong guildId, CancellationToken cancellationToken)
    {
        if (!options.Value.IsConfigured)
        {
            await client.ReplyAsync(interaction, "No Minecraft server is configured. Set `MINECRAFT_ADDRESS` first.",
                cancellationToken);
            return;
        }

        var channelId = interaction.GetSnowflake(Channel)!.Value.Value;

        await client.Interactions.DeferAsync(interaction, ephemeral: true, cancellationToken);

        try
        {
            await board.PublishAsync(guildId, channelId, cancellationToken);

            var reply = $"The Minecraft board is live in <#{channelId}> and updates automatically.";

            if (!options.Value.HasRcon)
                reply += "\n⚠️ `RCON_PASSWORD` is not set, so playtime and deaths stay empty.";

            await client.EditReplyAsync(interaction, reply, cancellationToken);
        }
        catch (DiscordRestException exception) when (exception.StatusCode is HttpStatusCode.Forbidden
                                                          or HttpStatusCode.NotFound)
        {
            await client.EditReplyAsync(interaction,
                $"I can't post in <#{channelId}>. I need **View Channel**, **Send Messages** and **Embed Links** there.",
                cancellationToken);
        }
    }

    private async Task RemoveAsync(DiscordInteraction interaction, ulong guildId, CancellationToken cancellationToken)
    {
        await client.Interactions.DeferAsync(interaction, ephemeral: true, cancellationToken);
        await board.RemoveAsync(guildId, cancellationToken);
        await client.EditReplyAsync(interaction, "The Minecraft board was removed.", cancellationToken);
    }
}
