using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace SadBot.Modules.Minecraft;

public static class RconClient
{
    private const int LoginType = 3;
    private const int CommandType = 2;
    private const int RejectedId = -1;
    private const int HeaderLength = 12;
    private const int MinimumLength = 10;
    private const int MaximumLength = 64 * 1024;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password,
        IReadOnlyList<string> commands, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, timeout.Token);

        await using var stream = tcp.GetStream();

        var login = await SendAsync(stream, 1, LoginType, password, timeout.Token);

        if (login.Id == RejectedId)
            throw new InvalidOperationException("The Minecraft server rejected the RCON password.");

        var replies = new List<string>();

        foreach (var command in commands)
            replies.Add((await SendAsync(stream, replies.Count + 2, CommandType, command, timeout.Token)).Text);

        return replies;
    }

    private static async Task<(int Id, string Text)> SendAsync(Stream stream, int id, int type, string text,
        CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        var request = new byte[HeaderLength + payload.Length + 2];

        BinaryPrimitives.WriteInt32LittleEndian(request, request.Length - 4);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), id);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(8), type);
        payload.CopyTo(request, HeaderLength);

        await stream.WriteAsync(request, cancellationToken);

        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, cancellationToken);

        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);

        if (length is < MinimumLength or > MaximumLength)
            throw new InvalidDataException($"The RCON response has an invalid length of {length}.");

        var response = new byte[length];
        await stream.ReadExactlyAsync(response, cancellationToken);

        return (BinaryPrimitives.ReadInt32LittleEndian(response), Encoding.UTF8.GetString(response.AsSpan(8, length - 10)));
    }
}
