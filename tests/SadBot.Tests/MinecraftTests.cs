using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SadBot.Modules.Minecraft;

namespace SadBot.Tests;

public sealed class MinecraftTests
{
    private const string StatusJson =
        """
        {"description":"Hi","players":{"max":20,"online":2,"sample":[{"id":"1","name":"Alex_"},{"id":"2","name":"Steve"}]},
         "version":{"name":"1.21.1","protocol":767},"betterStatus":{"name":"All the Mods 10","version":"8.7"}}
        """;

    private const string Deaths = "== Leaderboard [ Deaths ] ==#01 Alex_: 1,025#02 Steve: 6#03 Herobrine: 3";
    private const string Playtime = "== Leaderboard [ Time Played ] ==\n#01 Steve: 1.23 d\n#02 Alex_: 9.50 h\n";

    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ParsesRowsWithoutLineBreaks() =>
        Assert.Equal(
            [new LeaderboardEntry("Alex_", "1,025"), new("Steve", "6"), new("Herobrine", "3")],
            LeaderboardParser.Parse(Deaths)!);

    [Fact]
    public void ParsesRowsWithLineBreaks() =>
        Assert.Equal([new LeaderboardEntry("Steve", "1.23 d"), new("Alex_", "9.50 h")],
            LeaderboardParser.Parse(Playtime)!);

    [Fact]
    public void ToleratesEmptyAndUnknownReplies()
    {
        Assert.Empty(LeaderboardParser.Parse("== Leaderboard [ Deaths ] ==No data!")!);
        Assert.Null(LeaderboardParser.Parse("Unknown or incomplete command, see below for error"));
        Assert.Null(LeaderboardParser.Parse(""));
    }

    [Fact]
    public async Task ReadsTheServerStatus()
    {
        using var server = new FakeServer(stream => AnswerStatusAsync(stream, StatusJson));

        var status = await ServerListPing.QueryAsync("127.0.0.1", server.Port, CancellationToken.None);

        Assert.Equal((2, 20, "8.7"), (status.Online, status.Max, status.PackVersion));
        Assert.Equal(["Alex_", "Steve"], status.PlayerNames);
    }

    [Fact]
    public async Task ReadsAStatusWithoutPlayersOrPack()
    {
        using var server = new FakeServer(stream =>
            AnswerStatusAsync(stream, """{"players":{"max":20,"online":0},"version":{"name":"1.21.1"}}"""));

        var status = await ServerListPing.QueryAsync("127.0.0.1", server.Port, CancellationToken.None);

        Assert.Equal(0, status.Online);
        Assert.Empty(status.PlayerNames);
        Assert.Null(status.PackVersion);
    }

    [Fact]
    public async Task RunsRconCommands()
    {
        using var server = new FakeServer(stream => AnswerRconAsync(stream, "secret", Reply));

        var replies = await RconClient.ExecuteAsync("127.0.0.1", server.Port, "secret",
            ["leaderboard time_played", "leaderboard deaths"], CancellationToken.None);

        Assert.Equal([Playtime, Deaths], replies);
    }

    [Fact]
    public async Task RejectsAWrongRconPassword()
    {
        using var server = new FakeServer(stream => AnswerRconAsync(stream, "secret", Reply));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RconClient.ExecuteAsync("127.0.0.1", server.Port, "wrong", ["leaderboard deaths"], CancellationToken.None));

        Assert.DoesNotContain("wrong", exception.Message);
    }

    [Fact]
    public async Task KeepsRankingsWhileOfflineAndLimitsRconCalls()
    {
        var rconCalls = 0;
        var time = new FakeTime(Now);
        var query = new FakeServer(stream => AnswerStatusAsync(stream, StatusJson));
        using var rcon = new FakeServer(stream => AnswerRconAsync(stream, "secret", command =>
        {
            rconCalls++;
            return Reply(command);
        }));

        var server = new MinecraftServer(Options.Create(new MinecraftOptions
        {
            Address = "127.0.0.1", Port = query.Port, RconPort = rcon.Port, RconPassword = "secret"
        }), time, NullLogger<MinecraftServer>.Instance);

        var first = await server.RefreshAsync(CancellationToken.None);
        await server.RefreshAsync(CancellationToken.None);

        Assert.True(first.Online);
        Assert.Equal("Steve", first.Playtime![0].Name);
        Assert.Equal("Alex_", first.Deaths![0].Name);
        Assert.Equal(2, rconCalls);

        time.Now += MinecraftServer.RankingInterval;
        await server.RefreshAsync(CancellationToken.None);
        Assert.Equal(4, rconCalls);

        query.Dispose();
        var offline = await server.RefreshAsync(CancellationToken.None);

        Assert.False(offline.Online);
        Assert.Equal("8.7", offline.Status!.PackVersion);
        Assert.Equal("1,025", offline.Deaths![0].Value);
    }

    [Fact]
    public async Task KeepsRankingsWhenTheCommandFails()
    {
        var time = new FakeTime(Now);
        var reply = Reply;
        using var query = new FakeServer(stream => AnswerStatusAsync(stream, StatusJson));
        using var rcon = new FakeServer(stream => AnswerRconAsync(stream, "secret", command => reply(command)));

        var server = new MinecraftServer(Options.Create(new MinecraftOptions
        {
            Address = "127.0.0.1", Port = query.Port, RconPort = rcon.Port, RconPassword = "secret"
        }), time, NullLogger<MinecraftServer>.Instance);

        await server.RefreshAsync(CancellationToken.None);

        reply = _ => "Unknown or incomplete command";
        time.Now += MinecraftServer.RankingInterval;
        var snapshot = await server.RefreshAsync(CancellationToken.None);

        Assert.Equal(3, snapshot.Deaths!.Count);
        Assert.Equal(2, snapshot.Playtime!.Count);
    }

    [Fact]
    public void RendersAnOnlineServer()
    {
        var embed = MinecraftBoardRenderer.Render(
            new MinecraftSnapshot(true, new MinecraftStatus(3, 20, ["Alex_", "Steve"], "8.7"),
                LeaderboardParser.Parse(Playtime), LeaderboardParser.Parse(Deaths)), MinecraftSettings(), Now);

        Assert.Equal("All the Mods 10", embed.Title);
        Assert.Equal("https://example.test/logo.png", embed.Thumbnail?.Url);
        Assert.Equal("🟢 **Online**\n3/20 - Alex\\_, Steve, +1 more", embed.Description);
        Assert.Equal("`mc.example.test`", Field(embed, "Server IP"));
        Assert.Equal("[8.7 - CurseForge](https://www.curseforge.com/minecraft/modpacks/all-the-mods-10)",
            Field(embed, "Modpack version"));
        Assert.Equal(["🥇 Steve - **29.5 h**", "🥈 Alex\\_ - **9.5 h**"], Rows(embed, "⏱️ Most playtime"));
        Assert.Equal("🥇 Alex\\_ - **1,025**", Rows(embed, "💀 Most deaths")[0]);
        Assert.DoesNotContain(embed.Fields, field => field.Value.Contains('·'));
    }

    [Fact]
    public void RendersAnOfflineServerWithoutData()
    {
        var embed = MinecraftBoardRenderer.Render(MinecraftSnapshot.Empty, MinecraftSettings(), Now);

        Assert.Equal("🔴 **Offline**", embed.Description);
        Assert.StartsWith("[CurseForge]", Field(embed, "Modpack version"));
        Assert.Equal(["No data yet"], Rows(embed, "💀 Most deaths"));
    }

    [Fact]
    public void RankingsStopAtTen()
    {
        var entries = Enumerable.Range(1, 20).Select(index => new LeaderboardEntry($"P{index}", "1")).ToArray();

        var embed = MinecraftBoardRenderer.Render(MinecraftSnapshot.Empty with { Deaths = entries },
            MinecraftSettings(), Now);

        var rows = Rows(embed, "💀 Most deaths");

        Assert.Equal(10, rows.Length);
        Assert.Equal(@"10\. P10 - **1**", rows[9]);
    }

    [Fact]
    public void FullRankingsWithLongNamesFitDiscordLimits()
    {
        var entries = Enumerable.Repeat(new LeaderboardEntry(new string('_', 40), "364.99 d"), 20).ToArray();

        var embed = MinecraftBoardRenderer.Render(MinecraftSnapshot.Empty with { Playtime = entries, Deaths = entries },
            MinecraftSettings(), Now);

        Assert.Equal(10, Rows(embed, "⏱️ Most playtime").Length);
    }

    [Theory]
    [InlineData("0.64 d", "15.4 h")]
    [InlineData("1.00 y", "8,760.0 h")]
    [InlineData("8.15 h", "8.2 h")]
    [InlineData("2.55 h", "2.6 h")]
    [InlineData("30.00 m", "0.5 h")]
    [InlineData("1.63 m", "<0.1 h")]
    [InlineData("10.350000000000001 s", "<0.1 h")]
    [InlineData("soon", "soon")]
    public void ShowsPlaytimeInHoursOnly(string value, string expected) =>
        Assert.Equal(expected, MinecraftBoardRenderer.FormatHours(value));

    [Fact]
    public void CommandDefinitionPassesCrovusValidation() =>
        Assert.Equal("minecraft", new MinecraftCommands(null!, null!, Options.Create(MinecraftSettings())).Command.Build().Name);

    private static MinecraftOptions MinecraftSettings() => new()
    {
        Address = "mc.example.test",
        ModpackName = "All the Mods 10",
        ModpackLogoUrl = "https://example.test/logo.png",
        ModpackUrl = "https://www.curseforge.com/minecraft/modpacks/all-the-mods-10"
    };

    private static string Field(Crovus.Models.DiscordEmbed embed, string name) =>
        embed.Fields.Single(field => field.Name == name).Value;

    private static string[] Rows(Crovus.Models.DiscordEmbed embed, string name) =>
        Field(embed, name).TrimStart('\u200b', '\n').Split("\n\n");

    private static string Reply(string command) => command switch
    {
        "leaderboard time_played" => Playtime,
        "leaderboard deaths" => Deaths,
        _ => throw new InvalidOperationException(command)
    };

    private static async Task AnswerStatusAsync(NetworkStream stream, string json)
    {
        await stream.ReadAtLeastAsync(new byte[256], 1);

        using var body = new MemoryStream();
        await using var writer = new BinaryWriter(body);
        writer.Write((byte)0);
        writer.Write(json);

        using var packet = new MemoryStream();
        await using var framed = new BinaryWriter(packet);
        framed.Write7BitEncodedInt((int)body.Length);
        framed.Write(body.ToArray());

        await stream.WriteAsync(packet.ToArray());
    }

    private static async Task AnswerRconAsync(NetworkStream stream, string password, Func<string, string> reply)
    {
        var header = new byte[12];

        while (await stream.ReadAtLeastAsync(header, 12, throwOnEndOfStream: false) == 12)
        {
            var payload = new byte[BinaryPrimitives.ReadInt32LittleEndian(header) - 8];
            await stream.ReadExactlyAsync(payload);

            var id = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            var isLogin = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8)) == 3;
            var text = Encoding.UTF8.GetString(payload).TrimEnd('\0');

            var answer = isLogin ? [] : Encoding.UTF8.GetBytes(reply(text));
            var packet = new byte[14 + answer.Length];
            BinaryPrimitives.WriteInt32LittleEndian(packet, answer.Length + 10);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), isLogin && text != password ? -1 : id);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), isLogin ? 2 : 0);
            answer.CopyTo(packet, 12);

            await stream.WriteAsync(packet);
        }
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeServer(Func<NetworkStream, Task> answer)
        {
            _listener.Start();
            _ = ServeAsync(answer);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Dispose() => _listener.Stop();

        private async Task ServeAsync(Func<NetworkStream, Task> answer)
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync();
                await answer(client.GetStream());
            }
        }
    }
}
