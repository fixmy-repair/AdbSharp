using System.Net;

namespace AdbSharp.Transport.Usb;

/// <summary>
/// Verifies that an established local TCP connection reaches the selected ADB process.
/// Implementations must correlate the connected TCP tuple with the listening/accepted
/// socket's owning PID and its process creation identity; process names are insufficient.
/// </summary>
public interface IUsbDeviceLockAdbServerIdentityVerifier
{
    /// <summary>
    /// Determines whether the specified connection reaches the exact detected process.
    /// </summary>
    /// <param name="owner">The previously resolved USB lock owner, including process start time.</param>
    /// <param name="localEndPoint">The connected client socket's local TCP endpoint.</param>
    /// <param name="remoteEndPoint">The connected server socket's remote TCP endpoint.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>True only if OS socket ownership and the recorded process identity are verified.</returns>
    ValueTask<bool> IsSameServerAsync(
        UsbDeviceLockOwner owner,
        IPEndPoint localEndPoint,
        IPEndPoint remoteEndPoint,
        CancellationToken cancellationToken = default);
}
