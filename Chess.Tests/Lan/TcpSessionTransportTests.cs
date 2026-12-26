using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Chess.Net;
using Shouldly;
using Xunit;

namespace Chess.Tests.Lan;

/// <summary>The reading of a real session connection, with a reader of our own in place of the socket.</summary>
public class TcpSessionTransportTests
{
    [Fact]
    public async Task ALineThatIsTooLongClosesTheConnection()
    {
        var connection = new Disposable();
        // Collected, not failed on: ReadToEndAsync swallows whatever the callback throws.
        var lines = new List<string>();

        await TcpSessionConnection.ReadToEndAsync(
            new StringReader(new string('x', SessionProtocol.MaxLineLength + 1)), connection,
            lines.Add, TestContext.Current.CancellationToken);

        lines.ShouldBeEmpty();
        connection.Disposed.ShouldBeTrue();
    }

    private sealed class Disposable : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
