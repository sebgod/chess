using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Chess.Net;

/// <summary>
/// The real <see cref="ISessionTransport"/>: a TCP listener on an OS-assigned port for game sessions,
/// plus the dialer for outbound invites. The port is what the LAN.Lib discovery beacon advertises as
/// our service port, so a peer that sees us knows exactly where to dial.
///
/// <para>The UDP half this class used to own moved out to <c>LAN.Lib.UdpLanTransport</c> when
/// discovery was extracted — including the two socket-setup details that mattered (<c>ReuseAddress</c>
/// so several instances on one host can share the discovery port, <c>EnableBroadcast</c> for
/// 255.255.255.255).</para>
/// </summary>
public sealed class TcpSessionTransport : ISessionTransport
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public int ListenPort { get; }

    public event Action<ISessionConnection>? ConnectionAccepted;

    public TcpSessionTransport()
    {
        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _ = AcceptLoopAsync(_cts.Token);
    }

    public async Task<ISessionConnection> ConnectAsync(IPEndPoint endPoint, CancellationToken ct = default)
    {
        var client = new TcpClient();
        await client.ConnectAsync(endPoint.Address, endPoint.Port, ct);
        return new TcpSessionConnection(client);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; /* transient — keep accepting */ }

            try
            {
                ConnectionAccepted?.Invoke(new TcpSessionConnection(client));
            }
            catch
            {
                client.Dispose(); // whoever it was is gone again: the next one is still let in
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A real TCP-backed <see cref="ISessionConnection"/> — one background reader raising a line at
/// a time, and a locked writer with newline framing.</summary>
internal sealed class TcpSessionConnection : ISessionConnection
{
    private readonly TcpClient _client;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _writeLock = new();
    private int _closed;
    private int _reading;

    public IPEndPoint RemoteEndPoint { get; }
    public bool IsConnected => _client.Connected && _closed == 0;

    public event Action<string>? LineReceived;
    public event Action? Closed;

    public TcpSessionConnection(TcpClient client)
    {
        _client = client;
        _client.NoDelay = true; // moves are tiny and latency-sensitive — don't Nagle-buffer them
        RemoteEndPoint = (IPEndPoint)client.Client.RemoteEndPoint!;
        var stream = client.GetStream();
        _reader = new StreamReader(stream, Encoding.UTF8);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        // NOT started here — see ISessionConnection.StartReceiving.
    }

    public void StartReceiving()
    {
        if (Interlocked.Exchange(ref _reading, 1) == 0)
            _ = ReadLoopAsync(_cts.Token);
    }

    public void Send(string line)
    {
        try
        {
            lock (_writeLock)
            {
                _writer.WriteLine(line);
            }
        }
        catch
        {
            RaiseClosed();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        await ReadToEndAsync(_reader, _client, line => LineReceived?.Invoke(line), ct);
        RaiseClosed();
    }

    /// <summary>
    /// Reads the lines of a connection until nothing more is read, then disposes <paramref name="connection"/>.
    /// Also when it was we who stopped (a line that is too long): the socket is closed, or the other side
    /// never learns of it. Apart from the socket, so a test can hand it a reader of its own.
    /// </summary>
    internal static async Task ReadToEndAsync(TextReader reader, IDisposable connection, Action<string> onLine, CancellationToken ct)
    {
        try
        {
            await SessionProtocol.ReadLinesAsync(reader, onLine, ct);
        }
        catch { /* socket error == peer gone */ }
        finally
        {
            try { connection.Dispose(); } catch { }
        }
    }

    private void RaiseClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            Closed?.Invoke();
    }

    public void Dispose()
    {
        _cts.Cancel();
        RaiseClosed();
        try { _client.Dispose(); } catch { }
        _cts.Dispose();
    }
}
