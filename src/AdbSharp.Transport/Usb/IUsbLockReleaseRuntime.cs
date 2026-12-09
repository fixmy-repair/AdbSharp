using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace AdbSharp.Transport.Usb;

// Internal seams keep every unit test independent of actual processes and network sockets.
internal interface IUsbLockReleaseRuntime
{
    IUsbLockProcessHandle OpenProcess(int processId);

    ValueTask<IUsbLockAdbConnection> ConnectAsync(string host, int port, CancellationToken cancellationToken);
}

internal interface IUsbLockProcessHandle : IDisposable
{
    bool HasExited { get; }

    DateTimeOffset StartTimeUtc { get; }

    string? ExecutablePath { get; }

    void Kill();

    Task WaitForExitAsync(CancellationToken cancellationToken);
}

internal interface IUsbLockAdbConnection : IAsyncDisposable
{
    IPEndPoint LocalEndPoint { get; }

    IPEndPoint RemoteEndPoint { get; }

    Stream Stream { get; }
}

internal sealed class SystemUsbLockReleaseRuntime : IUsbLockReleaseRuntime
{
    public IUsbLockProcessHandle OpenProcess(int processId)
    {
        return new SystemUsbLockProcessHandle(Process.GetProcessById(processId));
    }

    public async ValueTask<IUsbLockAdbConnection> ConnectAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            return new SystemUsbLockAdbConnection(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private sealed class SystemUsbLockProcessHandle(Process process) : IUsbLockProcessHandle
    {
        public bool HasExited => process.HasExited;

        public DateTimeOffset StartTimeUtc => new(process.StartTime.ToUniversalTime());

        public string? ExecutablePath => process.MainModule?.FileName;

        public void Kill() => process.Kill(entireProcessTree: false);

        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            process.WaitForExitAsync(cancellationToken);

        public void Dispose() => process.Dispose();
    }

    private sealed class SystemUsbLockAdbConnection(TcpClient client) : IUsbLockAdbConnection
    {
        public IPEndPoint LocalEndPoint => (IPEndPoint)client.Client.LocalEndPoint!;

        public IPEndPoint RemoteEndPoint => (IPEndPoint)client.Client.RemoteEndPoint!;

        public Stream Stream => client.GetStream();

        public ValueTask DisposeAsync()
        {
            client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
