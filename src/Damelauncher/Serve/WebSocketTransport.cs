using System.Globalization;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Damelauncher.Serve;

/// <summary>
/// Talks to a WebSocket server on this machine, for a program that can't use the standard
/// streams. Each text message holds one or more whole lines, and each flush sends one message.
/// </summary>
internal sealed class WebSocketTransport : IServeTransport
{
    // Far more than a program that keeps reading ever leaves waiting.
    private const int MaxQueuedMessages = 256;
    private const int MaxResponseLength = 8 * 1024;
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(1);

    private readonly WebSocket _socket;
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(MaxQueuedMessages) { SingleReader = true });
    private readonly Task _sending;
    private readonly byte[] _receiveBuffer = new byte[4 * 1024];
    private StringReader _received = new(string.Empty);

    private WebSocketTransport(WebSocket socket)
    {
        _socket = socket;
        Output = new MessageWriter(_outgoing.Writer);
        _sending = Task.Run(SendMessagesAsync);
    }

    public TextWriter Output { get; }

    /// <returns>The connection, or <see langword="null"/> when the URL is malformed or the server can't be reached.</returns>
    internal static WebSocketTransport? Connect(string url, TimeSpan timeout)
    {
        // The results tell what's on this machine, so they don't leave it.
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeWs || !uri.IsLoopback)
        {
            return null;
        }

        try
        {
            using var cancellation = new CancellationTokenSource(timeout);
            return new WebSocketTransport(ConnectAsync(uri, cancellation.Token).GetAwaiter().GetResult());
        }
        catch (Exception exception) when (exception is SocketException || IsDisconnect(exception))
        {
            return null;
        }
    }

    public string? ReadLine()
    {
        while (true)
        {
            if (_received.ReadLine() is { } line)
            {
                return line;
            }

            if (ReceiveMessage() is not { } message)
            {
                return null;
            }

            _received = new StringReader(message);
        }
    }

    public void Dispose()
    {
        // Leaves a moment for what's queued and the closing handshake, unless the server is stuck.
        _outgoing.Writer.TryComplete();
        _sending.Wait(CloseTimeout);
        _socket.Dispose();
    }

    // ClientWebSocket would do this too, but brings the whole HTTP stack into the executable.
    private static async Task<WebSocket> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(uri.IdnHost, uri.Port, cancellationToken).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            await ShakeHandsAsync(stream, uri, cancellationToken).ConfigureAwait(false);
            return WebSocket.CreateFromStream(stream, new WebSocketCreationOptions());
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // The opening handshake of RFC 6455, section 4.1.
    private static async Task ShakeHandsAsync(Stream stream, Uri uri, CancellationToken cancellationToken)
    {
        string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        string request =
            $"GET {uri.PathAndQuery} HTTP/1.1\r\n"
            + $"Host: {uri.Authority}\r\n"
            + "Upgrade: websocket\r\n"
            + "Connection: Upgrade\r\n"
            + $"Sec-WebSocket-Key: {key}\r\n"
            + "Sec-WebSocket-Version: 13\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), cancellationToken).ConfigureAwait(false);

        string[] response = (await ReadResponseAsync(stream, cancellationToken).ConfigureAwait(false)).Split("\r\n");
#pragma warning disable CA5350 // The protocol prescribes SHA-1, and only to recognize a WebSocket server.
        string accept = Convert.ToBase64String(
            SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
        if (!response[0].StartsWith("HTTP/1.1 101", StringComparison.Ordinal)
            || !response.Any(line => IsHeader(line, "Sec-WebSocket-Accept", accept)))
        {
            throw new IOException("The server refused the WebSocket handshake.");
        }
    }

    private static async Task<string> ReadResponseAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] response = new byte[MaxResponseLength];
        for (int length = 0; length < response.Length; length++)
        {
            // One byte at a time, since the first message may follow right behind.
            await stream.ReadExactlyAsync(response.AsMemory(length, 1), cancellationToken).ConfigureAwait(false);
            if (response.AsSpan(0, length + 1).EndsWith("\r\n\r\n"u8))
            {
                return Encoding.ASCII.GetString(response, 0, length + 1);
            }
        }

        throw new IOException("The server's handshake response is too long.");
    }

    private static bool IsHeader(string line, string name, string value)
    {
        int colon = line.IndexOf(':', StringComparison.Ordinal);
        return colon >= 0
            && line.AsSpan(0, colon).Equals(name, StringComparison.OrdinalIgnoreCase)
            && line.AsSpan(colon + 1).Trim().SequenceEqual(value);
    }

    private static bool IsDisconnect(Exception exception) =>
        exception is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException;

    private string? ReceiveMessage()
    {
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                WebSocketReceiveResult received =
                    _socket.ReceiveAsync(_receiveBuffer, CancellationToken.None).GetAwaiter().GetResult();
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(_receiveBuffer, 0, received.Count);
                if (received.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                }
            }
        }
        catch (Exception exception) when (IsDisconnect(exception))
        {
            return null;
        }
    }

    private async Task SendMessagesAsync()
    {
        try
        {
            await foreach (byte[] message in _outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                await _socket.SendAsync(message, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (IsDisconnect(exception))
        {
            _outgoing.Writer.TryComplete();
            // Ends the wait in ReadLine too.
            _socket.Abort();
        }
    }

    // Only queues messages, so whoever writes never waits for the network.
    private sealed class MessageWriter(ChannelWriter<byte[]> messages) : StringWriter(CultureInfo.InvariantCulture)
    {
        public override void Flush()
        {
            StringBuilder text = GetStringBuilder();
            byte[] message = Encoding.UTF8.GetBytes(text.ToString());
            text.Clear();
            if (!messages.TryWrite(message))
            {
                throw new IOException("The server is gone or has stopped reading.");
            }
        }
    }
}
