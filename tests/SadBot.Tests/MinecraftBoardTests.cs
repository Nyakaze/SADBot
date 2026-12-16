using System.Net;
using System.Text;
using Crovus.Client;
using Crovus.Gateway;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SadBot.Data;
using SadBot.Modules.Minecraft;

namespace SadBot.Tests;

public sealed class MinecraftBoardTests : IAsyncLifetime
{
    private const ulong Guild = 1;

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly FakeDiscord _discord = new();
    private ContextFactory _contexts = null!;
    private CrovusClient _client = null!;
    private MinecraftBoard _board = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();

        _contexts = new ContextFactory(new DbContextOptionsBuilder<SadBotDbContext>().UseSqlite(_connection).Options);

        await using (var db = _contexts.CreateDbContext())
            await db.Database.EnsureCreatedAsync();

        var options = Options.Create(new MinecraftOptions { Address = "127.0.0.1", Port = -1 });

        _client = new CrovusClient(CrovusClientOptions.For("token", GatewayIntents.Guilds),
            httpClient: new HttpClient(_discord) { BaseAddress = new Uri("https://discord.test/api/v10/") });
        _board = new MinecraftBoard(_contexts, _client,
            new MinecraftServer(options, TimeProvider.System, NullLogger<MinecraftServer>.Instance), options,
            TimeProvider.System, NullLogger<MinecraftBoard>.Instance);
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task PublishingAgainReplacesTheOldMessage()
    {
        await _board.PublishAsync(Guild, 10, CancellationToken.None);
        await _board.PublishAsync(Guild, 20, CancellationToken.None);

        Assert.Equal(["POST 10", "POST 20", "DELETE 10/101"], _discord.Calls);
        Assert.Equal((20UL, 102UL), await StoredAsync());
    }

    [Fact]
    public async Task RefreshEditsTheMessage()
    {
        await _board.PublishAsync(Guild, 10, CancellationToken.None);
        await _board.RefreshAllAsync(CancellationToken.None);

        Assert.Equal(["POST 10", "PATCH 10/101"], _discord.Calls);
    }

    [Fact]
    public async Task RefreshPostsADeletedMessageAgain()
    {
        await _board.PublishAsync(Guild, 10, CancellationToken.None);
        _discord.Missing.Add("PATCH 10/101");
        await _board.RefreshAllAsync(CancellationToken.None);

        Assert.Equal((10UL, 102UL), await StoredAsync());
    }

    [Fact]
    public async Task RefreshForgetsABoardWhoseChannelIsGone()
    {
        await _board.PublishAsync(Guild, 10, CancellationToken.None);
        _discord.Missing.UnionWith(["PATCH 10/101", "POST 10"]);
        await _board.RefreshAllAsync(CancellationToken.None);

        Assert.Null(await StoredAsync());
    }

    [Fact]
    public async Task RemoveDeletesTheMessage()
    {
        await _board.PublishAsync(Guild, 10, CancellationToken.None);
        await _board.RemoveAsync(Guild, CancellationToken.None);

        Assert.Equal(["POST 10", "DELETE 10/101"], _discord.Calls);
        Assert.Null(await StoredAsync());
    }

    private async Task<(ulong ChannelId, ulong MessageId)?> StoredAsync()
    {
        await using var db = _contexts.CreateDbContext();
        var board = await db.MinecraftBoardMessages.SingleOrDefaultAsync();

        return board is null ? null : (board.ChannelId, board.MessageId);
    }

    private sealed class ContextFactory(DbContextOptions<SadBotDbContext> options) : IDbContextFactory<SadBotDbContext>
    {
        public SadBotDbContext CreateDbContext() => new(options);
    }

    private sealed class FakeDiscord : HttpMessageHandler
    {
        private int _lastMessageId = 100;

        public List<string> Calls { get; } = [];

        public HashSet<string> Missing { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Split("/channels/")[1].Replace("/messages", string.Empty);
            var call = $"{request.Method} {path}";
            Calls.Add(call);

            if (Missing.Contains(call))
                return Respond(HttpStatusCode.NotFound, """{"message":"Unknown","code":10008}""");

            if (request.Method == HttpMethod.Delete)
                return Respond(HttpStatusCode.NoContent, string.Empty);

            var id = request.Method == HttpMethod.Post ? ++_lastMessageId : _lastMessageId;

            return Respond(HttpStatusCode.OK,
                $$"""
                {"id":"{{id}}","channel_id":"{{path.Split('/')[0]}}","content":"","timestamp":"2026-12-16T12:00:00+00:00",
                 "author":{"id":"5","username":"bot","discriminator":"0"},"embeds":[],"attachments":[],"mentions":[]}
                """);
        }

        private static Task<HttpResponseMessage> Respond(HttpStatusCode status, string json) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }
}
