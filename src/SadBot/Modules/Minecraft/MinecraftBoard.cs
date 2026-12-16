using System.Net;
using Crovus.Client;
using Crovus.Models;
using Crovus.Rest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SadBot.Data;

namespace SadBot.Modules.Minecraft;

public sealed class MinecraftBoard(
    IDbContextFactory<SadBotDbContext> contexts,
    CrovusClient client,
    MinecraftServer server,
    IOptions<MinecraftOptions> options,
    TimeProvider time,
    ILogger<MinecraftBoard> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task PublishAsync(ulong guildId, ulong channelId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            var sent = await SendAsync(channelId, await RenderAsync(cancellationToken), cancellationToken);

            await using var db = await contexts.CreateDbContextAsync(cancellationToken);

            var board = await db.MinecraftBoardMessages.FindAsync([guildId], cancellationToken);

            if (board is null)
                db.MinecraftBoardMessages.Add(board = new MinecraftBoardMessage { GuildId = guildId });
            else
                await TryDeleteAsync(board, cancellationToken);

            board.ChannelId = channelId;
            board.MessageId = sent.Id;

            await db.SaveChangesAsync(cancellationToken);

            logger.LogInformation("Published the Minecraft board in guild {GuildId}", guildId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(ulong guildId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);

            if (await db.MinecraftBoardMessages.FindAsync([guildId], cancellationToken) is not { } board)
                return;

            await TryDeleteAsync(board, cancellationToken);

            db.MinecraftBoardMessages.Remove(board);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RefreshAllAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);

            var boards = await db.MinecraftBoardMessages.ToListAsync(cancellationToken);

            if (boards.Count == 0)
                return;

            var embed = await RenderAsync(cancellationToken);

            foreach (var board in boards)
            {
                try
                {
                    await RefreshAsync(db, board, embed, cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Could not refresh the Minecraft board of guild {GuildId}",
                        board.GuildId);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshAsync(SadBotDbContext db, MinecraftBoardMessage board, DiscordEmbed embed,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.Messages.EditAsync(board.ChannelId, board.MessageId,
                new MessageEditRequest(Embeds: [embed], AllowedMentions: DiscordAllowedMentions.None),
                cancellationToken);

            return;
        }
        catch (DiscordRestException exception) when (exception.StatusCode is HttpStatusCode.NotFound)
        {
            logger.LogInformation("The Minecraft board of guild {GuildId} is gone, posting it again", board.GuildId);
        }

        try
        {
            board.MessageId = (await SendAsync(board.ChannelId, embed, cancellationToken)).Id;
        }
        catch (DiscordRestException exception) when (exception.StatusCode is HttpStatusCode.NotFound)
        {
            logger.LogInformation("The channel of the Minecraft board of guild {GuildId} is gone, removing the board",
                board.GuildId);

            db.MinecraftBoardMessages.Remove(board);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<DiscordEmbed> RenderAsync(CancellationToken cancellationToken) =>
        MinecraftBoardRenderer.Render(await server.RefreshAsync(cancellationToken), options.Value, time.GetUtcNow());

    private Task<DiscordMessage> SendAsync(ulong channelId, DiscordEmbed embed, CancellationToken cancellationToken) =>
        client.Messages.SendAsync(channelId,
            new MessageCreateRequest(Embeds: [embed], AllowedMentions: DiscordAllowedMentions.None),
            cancellationToken);

    private async Task TryDeleteAsync(MinecraftBoardMessage board, CancellationToken cancellationToken)
    {
        try
        {
            await client.Messages.DeleteAsync(board.ChannelId, board.MessageId, cancellationToken: cancellationToken);
        }
        catch (DiscordRestException exception) when (exception.StatusCode is HttpStatusCode.NotFound
                                                          or HttpStatusCode.Forbidden)
        {
            logger.LogDebug("Could not delete Minecraft board message {MessageId}: {Status}", board.MessageId,
                exception.StatusCode);
        }
    }
}

public sealed class MinecraftBoardWorker(
    MinecraftBoard board,
    IOptions<MinecraftOptions> options,
    TimeProvider time,
    ILogger<MinecraftBoardWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.IsConfigured)
            return;

        using var timer = new PeriodicTimer(Interval, time);

        do
        {
            try
            {
                await board.RefreshAllAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not refresh the Minecraft boards");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
