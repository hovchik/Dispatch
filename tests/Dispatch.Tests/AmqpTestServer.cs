using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Dispatch.Tests;

/// <summary>
/// Just enough of an AMQP 0-9-1 broker to test the executor without RabbitMQ: confirms publishes, closes the channel for the
/// exchange "missing", returns messages routed to "nowhere", and serves <see cref="Queue"/> respecting prefetch and acks.
/// </summary>
internal sealed class AmqpTestServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly int _total;
    private int _prefetch;
    private int _unacked;
    private bool _autoAck;
    private ulong _tag;

    public AmqpTestServer(params string[] queue)
    {
        Queue = new Queue<string>(queue);
        _total = queue.Length;
        _listener.Start();
        _ = ServeAsync();
    }

    public Queue<string> Queue { get; }
    public int Acked { get; private set; }

    /// <summary>What a real broker would still hold: everything not acknowledged (or not handed out with auto-ack).</summary>
    public int Kept => _autoAck ? Queue.Count : _total - Acked;
    public bool DropAfterConsume { get; init; }
    public string Url => $"amqp://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public void Dispose() => _listener.Stop();

    private async Task ServeAsync()
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await stream.ReadExactlyAsync(new byte[8]);
            await Method(stream, 0, 10, 10, [0, 9, .. Int(0), .. Long("PLAIN"), .. Long("en_US")]);
            (string Exchange, string Key, byte[] Raw)? publishing = null;
            byte[] header = [];
            while (true)
            {
                var head = new byte[7];
                await stream.ReadExactlyAsync(head);
                var channel = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1));
                var payload = new byte[BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(3))];
                await stream.ReadExactlyAsync(payload);
                await stream.ReadExactlyAsync(new byte[1]);
                if (head[0] == 2)
                    header = payload;
                if (head[0] == 3 && publishing is { } p)
                {
                    publishing = null;
                    if (p.Exchange == "missing")
                    {
                        await Method(stream, channel, 20, 40, [.. Short(404), .. Str("NOT_FOUND - no exchange 'missing'"), .. Short(60), .. Short(40)]);
                        continue;
                    }
                    if (p.Key == "nowhere" && (p.Raw[^1] & 1) == 1) // mandatory
                    {
                        await Method(stream, channel, 60, 50, [.. Short(312), .. Str("NO_ROUTE"), .. Str(p.Exchange), .. Str(p.Key)]);
                        await Frame(stream, 2, channel, header);
                        await Frame(stream, 3, channel, payload);
                    }
                    await Method(stream, channel, 60, 80, [.. BigEndian(++_tag), 0]);
                }
                if (head[0] != 1)
                    continue;

                var body = payload[4..];
                switch (BinaryPrimitives.ReadUInt16BigEndian(payload), BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(2)))
                {
                    case (10, 11): await Method(stream, 0, 10, 30, [.. Short(2047), .. Int(131072), .. Short(0)]); break;
                    case (10, 40): await Method(stream, 0, 10, 41, [0]); break;
                    case (10, 50): await Method(stream, 0, 10, 51, []); return;
                    case (20, 10): await Method(stream, channel, 20, 11, Int(0)); break;
                    case (20, 40): await Method(stream, channel, 20, 41, []); break;
                    case (85, 10): await Method(stream, channel, 85, 11, []); break;
                    case (60, 10):
                        _prefetch = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(4));
                        await Method(stream, channel, 60, 11, []);
                        break;
                    case (60, 20):
                        var at = 2;
                        Read(body, ref at);
                        Read(body, ref at);
                        _autoAck = (body[at] & 2) != 0;
                        await Method(stream, channel, 60, 21, Str("c1"));
                        if (DropAfterConsume)
                        {
                            await Task.Delay(300);
                            return;
                        }
                        await DeliverAsync(stream, channel);
                        break;
                    case (60, 80):
                        Acked++;
                        _unacked--;
                        await DeliverAsync(stream, channel);
                        break;
                    case (60, 40):
                        var i = 2;
                        publishing = (Read(body, ref i), Read(body, ref i), body);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            // The client went away.
        }
    }

    private async Task DeliverAsync(NetworkStream stream, ushort channel)
    {
        while (Queue.Count > 0 && (_autoAck || _prefetch == 0 || _unacked < _prefetch))
        {
            var message = Encoding.UTF8.GetBytes(Queue.Dequeue());
            _unacked++;
            await Method(stream, channel, 60, 60, [.. Str("c1"), .. BigEndian(++_tag), 0, .. Str(""), .. Str("q")]);
            await Frame(stream, 2, channel, [.. Short(60), .. Short(0), .. BigEndian((ulong)message.Length), .. Short(0)]);
            await Frame(stream, 3, channel, message);
        }
    }

    private static Task Method(NetworkStream stream, ushort channel, int classId, int methodId, byte[] arguments) =>
        Frame(stream, 1, channel, [.. Short(classId), .. Short(methodId), .. arguments]);

    private static async Task Frame(NetworkStream stream, byte type, ushort channel, byte[] payload) =>
        await stream.WriteAsync((byte[])[type, .. Short(channel), .. Int(payload.Length), .. payload, 0xCE]);

    private static string Read(byte[] data, ref int at)
    {
        var text = Encoding.UTF8.GetString(data, at + 1, data[at]);
        at += 1 + data[at];
        return text;
    }

    private static byte[] Short(int value) => [(byte)(value >> 8), (byte)value];
    private static byte[] Int(int value) => [.. Short(value >> 16), .. Short(value)];
    private static byte[] BigEndian(ulong value) => [.. Int((int)(value >> 32)), .. Int((int)value)];
    private static byte[] Str(string text) => [(byte)text.Length, .. Encoding.UTF8.GetBytes(text)];
    private static byte[] Long(string text) => [.. Int(text.Length), .. Encoding.UTF8.GetBytes(text)];
}
