// -----------------------------------------------------------------------
// <copyright file="FreezingProxy.cs" company="Sassy Solutions">
//     Copyright (c) 2026 Sassy Solutions. Licensed under the MIT License.
//     See LICENSE in the project root for license information.
// </copyright>
// -----------------------------------------------------------------------

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Compendium.IntegrationTests.Fixtures;

/// <summary>
/// Stands between a client and PostgreSQL. Once the server has answered an INSERT, nothing the client sends goes through any more:
/// seen from the server, the process has been frozen right after its INSERT, with its connection open.
/// </summary>
internal sealed class FreezingProxy : IAsyncDisposable
{
    private static readonly byte[] _inserted = Encoding.ASCII.GetBytes("INSERT 0 ");

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _frozen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _accepting;

    public FreezingProxy(string host, int port)
    {
        _listener.Start();
        _accepting = AcceptAsync(host, port);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Completes when the server has answered the INSERT.</summary>
    public Task Frozen => _frozen.Task;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Dispose();
        await _accepting; // the source has no timer to give back, and this method may run twice
    }

    private async Task AcceptAsync(string host, int port)
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                connections.Add(ForwardAsync(await _listener.AcceptTcpClientAsync(_stop.Token), host, port));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Disposed.
        }

        await Task.WhenAll(connections);
    }

    private async Task ForwardAsync(TcpClient client, string host, int port)
    {
        using (client)
        using (var server = new TcpClient())
        {
            await server.ConnectAsync(host, port, _stop.Token);
            await Task.WhenAll(
                CopyAsync(client.GetStream(), server.GetStream(), fromServer: false),
                CopyAsync(server.GetStream(), client.GetStream(), fromServer: true));
        }
    }

    private async Task CopyAsync(NetworkStream from, NetworkStream to, bool fromServer)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (await from.ReadAsync(buffer, _stop.Token) is > 0 and var count)
            {
                if (fromServer && buffer.AsSpan(0, count).IndexOf(_inserted) >= 0)
                {
                    _frozen.TrySetResult(); // before the client hears of it: its next message is already lost
                }

                if (fromServer || !_frozen.Task.IsCompleted)
                {
                    await to.WriteAsync(buffer.AsMemory(0, count), _stop.Token);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            // The end of one side.
        }
    }
}
