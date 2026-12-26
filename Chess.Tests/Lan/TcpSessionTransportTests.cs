using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Chess.Net;
using Shouldly;
using Xunit;

namespace Chess.Tests.Lan;

/// <summary>The session channel over real loopback sockets.</summary>
public class TcpSessionTransportTests
{
    [Fact]
    public async Task ALineThatIsTooLongClosesTheSocket()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await using var transport = new TcpSessionTransport();
        transport.ConnectionAccepted += connection => connection.StartReceiving();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, transport.ListenPort, timeout.Token);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(new string('x', SessionProtocol.MaxLineLength + 1)), timeout.Token);

        int read;
        try { read = await stream.ReadAsync(new byte[1], timeout.Token); }
        catch (IOException) { read = 0; /* reset rather than closed, as not all we sent was read */ }

        read.ShouldBe(0);
    }
}
