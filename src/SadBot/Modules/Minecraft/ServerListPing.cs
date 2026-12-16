using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;

namespace SadBot.Modules.Minecraft;

public sealed record MinecraftStatus(int Online, int Max, IReadOnlyList<string> PlayerNames, string? PackVersion);

public static class ServerListPing
{
    private const int ProtocolVersion = 767;
    private const int StatusState = 1;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public static async Task<MinecraftStatus> QueryAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, timeout.Token);

        await using var stream = tcp.GetStream();
        await stream.WriteAsync(BuildRequest(host, port), timeout.Token);

        var packet = new byte[await ReadLengthAsync(stream, timeout.Token)];
        await stream.ReadExactlyAsync(packet, timeout.Token);

        using var reader = new BinaryReader(new MemoryStream(packet));
        reader.Read7BitEncodedInt();

        return Parse(reader.ReadString());
    }

    private static MinecraftStatus Parse(string json)
    {
        var response = JsonSerializer.Deserialize<Response>(json, JsonSerializerOptions.Web);

        return new MinecraftStatus(
            response?.Players?.Online ?? 0,
            response?.Players?.Max ?? 0,
            response?.Players?.Sample?.Select(player => player.Name).ToArray() ?? [],
            response?.BetterStatus?.Version);
    }

    private static byte[] BuildRequest(string host, int port)
    {
        using var handshake = new MemoryStream();
        using var body = new BinaryWriter(handshake);

        body.Write7BitEncodedInt(0);
        body.Write7BitEncodedInt(ProtocolVersion);
        body.Write(host);
        body.Write(BinaryPrimitives.ReverseEndianness((ushort)port));
        body.Write7BitEncodedInt(StatusState);

        using var request = new MemoryStream();
        using var writer = new BinaryWriter(request);

        writer.Write7BitEncodedInt((int)handshake.Length);
        writer.Write(handshake.ToArray());
        writer.Write7BitEncodedInt(1);
        writer.Write7BitEncodedInt(0);

        return request.ToArray();
    }

    private static async Task<int> ReadLengthAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        var length = 0;

        for (var shift = 0; shift < 21; shift += 7)
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken);
            length |= (buffer[0] & 0x7F) << shift;

            if ((buffer[0] & 0x80) == 0)
                return length;
        }

        throw new InvalidDataException("The status response has an invalid length.");
    }

    private sealed record Response(PlayerList? Players, Pack? BetterStatus);

    private sealed record PlayerList(int Online, int Max, IReadOnlyList<Player>? Sample);

    private sealed record Player(string Name);

    private sealed record Pack(string? Version);
}
