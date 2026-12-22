using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Damelauncher.Serve;

namespace Damelauncher.Tests.Serve;

[TestClass]
public sealed class WebSocketTransportTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task AsksForThePathOfTheUrl()
    {
        using Host host = await Host.ConnectAsync();

        StringAssert.StartsWith(host.Request, "GET /to%20ken?a=b HTTP/1.1\r\n");
    }

    [TestMethod]
    [DataRow("query\t1\ta\nquit\n")]
    [DataRow("query\t1\ta\nquit")]
    [DataRow("query\t1\ta\r\nquit\r\n")]
    public async Task ReadsEveryLineOfAMessage(string message)
    {
        using Host host = await Host.ConnectAsync();

        await host.SendAsync(message);
        await host.SendAsync("next");

        Assert.AreEqual("query\t1\ta", host.ReadLine());
        Assert.AreEqual("quit", host.ReadLine());
        Assert.AreEqual("next", host.ReadLine());
    }

    [TestMethod]
    public async Task JoinsAMessageThatArrivesInPieces()
    {
        using Host host = await Host.ConnectAsync();
        byte[] message = Encoding.UTF8.GetBytes("query\t1\t" + new string('č', 5000));

        // Splits a character in two.
        await host.Socket.SendAsync(message.AsMemory(0, 101), WebSocketMessageType.Text, endOfMessage: false, default);
        await host.Socket.SendAsync(message.AsMemory(101), WebSocketMessageType.Text, endOfMessage: true, default);

        Assert.AreEqual("query\t1\t" + new string('č', 5000), host.ReadLine());
    }

    [TestMethod]
    public async Task ReadsAMessageSentRightBehindTheHandshake()
    {
        // An unmasked text frame holding "quit".
        using Host host = await Host.ConnectAsync([0x81, 4, .. "quit"u8]);

        Assert.AreEqual("quit", host.ReadLine());
    }

    [TestMethod]
    public async Task SendsOneMessagePerFlushInOrder()
    {
        using Host host = await Host.ConnectAsync();
        string batch = "begin\t1\n" + string.Concat(Enumerable.Repeat("result\tč\n", 20_000)) + "end\t1\n";

        host.Transport.Output.Write("ready\n");
        host.Transport.Output.Flush();
        foreach (string line in batch.Split('\n')[..^1])
        {
            host.Transport.Output.Write(line);
            host.Transport.Output.Write('\n');
        }

        host.Transport.Output.Flush();
        host.Transport.Output.Write("toggle\n");
        host.Transport.Output.Flush();

        Assert.AreEqual("ready\n", await host.ReceiveAsync());
        Assert.AreEqual(batch, await host.ReceiveAsync());
        Assert.AreEqual("toggle\n", await host.ReceiveAsync());
    }

    [TestMethod]
    public async Task EndsWhenTheServerCloses()
    {
        using Host host = await Host.ConnectAsync();

        await host.SendAsync("last");
        await host.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);

        Assert.AreEqual("last", host.ReadLine());
        Assert.IsNull(host.ReadLine());
    }

    [TestMethod]
    public async Task EndsWhenTheConnectionDrops()
    {
        using Host host = await Host.ConnectAsync();
        Task<string?> reading = Task.Run(host.Transport.ReadLine);

        host.Drop();

        Assert.IsNull(await reading.WaitAsync(Timeout));
    }

    [TestMethod]
    public async Task ClosingSendsWhatIsQueuedAndSaysGoodbye()
    {
        using Host host = await Host.ConnectAsync();

        host.Transport.Output.Write("ready\n");
        host.Transport.Output.Flush();
        host.Transport.Dispose();

        Assert.AreEqual("ready\n", await host.ReceiveAsync());
        Assert.IsNull(await host.ReceiveAsync());
        Assert.AreEqual(WebSocketCloseStatus.NormalClosure, host.Socket.CloseStatus);
    }

    [TestMethod]
    public async Task AServerThatStopsReadingCountsAsGoneWithoutBlocking()
    {
        using Host host = await Host.ConnectAsync();
        string message = new('x', 1024 * 1024);

        var flooding = Task.Run(() =>
        {
            while (true)
            {
                host.Transport.Output.Write(message);
                host.Transport.Output.Flush();
            }
        });

        await Assert.ThrowsExactlyAsync<IOException>(() => flooding.WaitAsync(Timeout));
        await Task.Run(host.Transport.Dispose).WaitAsync(Timeout);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("nonsense")]
    [DataRow("127.0.0.1:5000/token")]
    [DataRow("ws://")]
    [DataRow("ws://127.0.0.1:port/token")]
    [DataRow("http://127.0.0.1:5000/token")]
    [DataRow("wss://127.0.0.1:5000/token")]
    [DataRow("ws://192.0.2.1:5000/token")]
    public void RefusesAnythingButALocalWebSocketUrl(string url) =>
        Assert.IsNull(WebSocketTransport.Connect(url, Timeout));

    [TestMethod]
    public void GivesUpWhenNothingListens()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string url = Host.UrlOf(listener);
        listener.Stop();

        Assert.IsNull(WebSocketTransport.Connect(url, Timeout));
    }

    [TestMethod]
    public async Task GivesUpOnAServerThatNeverAnswers()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        Assert.IsNull(await Task.Run(
            () => WebSocketTransport.Connect(Host.UrlOf(listener), TimeSpan.FromMilliseconds(200))).WaitAsync(Timeout));
    }

    [TestMethod]
    [DataRow("HTTP/1.1 403 Forbidden\r\n\r\n")]
    [DataRow("HTTP/1.1 101 Switching Protocols\r\nSec-WebSocket-Accept: wrong\r\n\r\n")]
    [DataRow("HTTP/1.1 101 Switching")]
    public async Task GivesUpWhenTheHandshakeIsRefused(string response)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<WebSocketTransport?> connecting = Task.Run(() => WebSocketTransport.Connect(Host.UrlOf(listener), Timeout));
        using (TcpClient client = await listener.AcceptTcpClientAsync())
        {
            await Host.ReadRequestAsync(client.GetStream());
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(response));
        }

        Assert.IsNull(await connecting.WaitAsync(Timeout));
    }

    /// <summary>The program at the other end, with the transport connected to it.</summary>
    private sealed class Host : IDisposable
    {
        private readonly TcpClient _client;

        private Host(TcpClient client, string request, WebSocketTransport transport)
        {
            _client = client;
            Request = request;
            Transport = transport;
            Socket = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = true });
        }

        internal string Request { get; }

        internal WebSocketTransport Transport { get; }

        internal WebSocket Socket { get; }

        internal static string UrlOf(TcpListener listener) =>
            $"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/to ken?a=b";

        internal static async Task<Host> ConnectAsync(byte[]? firstFrame = null)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            string url = UrlOf(listener);
            Task<WebSocketTransport?> connecting = Task.Run(() => WebSocketTransport.Connect(url, Timeout));
            TcpClient client = await listener.AcceptTcpClientAsync();
            string request = await ReadRequestAsync(client.GetStream());
            string key = request.Split("\r\n").Single(line => line.StartsWith("Sec-WebSocket-Key: ", StringComparison.Ordinal))[19..];
#pragma warning disable CA5350 // The protocol prescribes SHA-1.
            string accept = Convert.ToBase64String(
                SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
            byte[] response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + $"sec-websocket-accept: {accept}\r\n\r\n");
            await client.GetStream().WriteAsync((byte[])[.. response, .. firstFrame ?? []]);
            WebSocketTransport? transport = await connecting.WaitAsync(Timeout);
            Assert.IsNotNull(transport);
            return new Host(client, request, transport);
        }

        internal static async Task<string> ReadRequestAsync(NetworkStream stream)
        {
            var request = new StringBuilder();
            byte[] buffer = new byte[1024];
            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                int read = await stream.ReadAsync(buffer);
                Assert.AreNotEqual(0, read);
                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            return request.ToString();
        }

        internal string? ReadLine()
        {
            Task<string?> reading = Task.Run(Transport.ReadLine);
            Assert.IsTrue(reading.Wait(Timeout), "No line arrived.");
            return reading.Result;
        }

        internal Task SendAsync(string message) =>
            Socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, endOfMessage: true, default);

        /// <returns>The next whole message, or <see langword="null"/> once the transport closed.</returns>
        internal async Task<string?> ReceiveAsync()
        {
            using var message = new MemoryStream();
            byte[] buffer = new byte[4096];
            while (true)
            {
                WebSocketReceiveResult received = await Socket.ReceiveAsync(buffer, default).WaitAsync(Timeout);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, received.Count);
                if (received.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(message.ToArray());
                }
            }
        }

        // Resets the connection, as when the program dies.
        internal void Drop()
        {
            _client.LingerState = new LingerOption(true, 0);
            _client.Close();
        }

        public void Dispose()
        {
            Transport.Dispose();
            Socket.Dispose();
            _client.Dispose();
        }
    }
}
