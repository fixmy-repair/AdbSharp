using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AdbSharp.Transport.Usb;

/// <summary>
/// Releases USB lock owners only after checking stable process and server identities.
/// Coordinating attempts prevents concurrent calls from issuing duplicate release commands.
/// </summary>
public sealed class UsbDeviceLockOwnerReleaser : IUsbDeviceLockOwnerReleaser
{
    private const string AdbKillServerRequest = "host:kill";
    private const int MaxCachedAttempts = 128;

    private readonly IUsbLockReleaseRuntime runtime;
    private readonly SemaphoreSlim releaseGate = new(1, 1);
    private readonly Dictionary<ReleaseKey, UsbDeviceLockReleaseResult> attemptedReleases = [];
    private readonly Queue<ReleaseKey> attemptOrder = [];

    /// <summary>Gets the default lock owner releaser.</summary>
    public static IUsbDeviceLockOwnerReleaser Default { get; } = new UsbDeviceLockOwnerReleaser();

    /// <summary>Initializes the releaser with host process and TCP access.</summary>
    public UsbDeviceLockOwnerReleaser()
        : this(new SystemUsbLockReleaseRuntime())
    {
    }

    internal UsbDeviceLockOwnerReleaser(IUsbLockReleaseRuntime runtime)
    {
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    /// <inheritdoc/>
    public async ValueTask<UsbDeviceLockReleaseResult> ReleaseAsync(
        UsbDeviceLockOwner owner,
        UsbDeviceLockReleaseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        cancellationToken.ThrowIfCancellationRequested();

        // Callers may mutate their options while we are awaiting the release gate.
        var snapshot = CopyOptions(options ?? new UsbDeviceLockReleaseOptions());
        var key = new ReleaseKey(
            owner.ProcessId,
            owner.ProcessStartTimeUtc?.UtcTicks ?? 0,
            owner.ExecutablePath,
            owner.Kind,
            owner.Confidence,
            snapshot.AdbServerHost,
            snapshot.AdbServerPort,
            snapshot.AllowGracefulAdbServerKill,
            snapshot.AllowProcessTermination,
            snapshot.AdbServerIdentityVerifier);

        await releaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (attemptedReleases.TryGetValue(key, out var previous))
            {
                return previous;
            }

            var irreversibleAttemptStarted = false;
            try
            {
                var result = await ReleaseCoreAsync(
                    owner, snapshot, () => irreversibleAttemptStarted = true, cancellationToken).ConfigureAwait(false);

                // Remember any operation that might have performed an irreversible action,
                // even if its acknowledgment was lost. A retry must first re-resolve the
                // process, not silently send another kill for the same snapshot.
                if (irreversibleAttemptStarted)
                {
                    RememberAttempt(key, result);
                }

                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (irreversibleAttemptStarted)
                {
                    RememberAttempt(key, Failure(owner,
                        snapshot.AllowGracefulAdbServerKill && owner.Kind == UsbDeviceLockOwnerKind.AdbServer
                            ? UsbDeviceLockReleaseKind.GracefulAdbServerKill
                            : UsbDeviceLockReleaseKind.ProcessTerminate,
                        "Release was canceled after an irreversible action may have started; outcome is unconfirmed."));
                }

                throw;
            }
        }
        finally
        {
            releaseGate.Release();
        }
    }

    private void RememberAttempt(ReleaseKey key, UsbDeviceLockReleaseResult result)
    {
        attemptedReleases.Add(key, result);
        attemptOrder.Enqueue(key);
        while (attemptOrder.Count > MaxCachedAttempts)
        {
            attemptedReleases.Remove(attemptOrder.Dequeue());
        }
    }

    private static UsbDeviceLockReleaseOptions CopyOptions(UsbDeviceLockReleaseOptions source) => new()
    {
        AllowGracefulAdbServerKill = source.AllowGracefulAdbServerKill,
        AllowProcessTermination = source.AllowProcessTermination,
        AdbServerHost = source.AdbServerHost,
        AdbServerPort = source.AdbServerPort,
        AdbServerTimeout = source.AdbServerTimeout,
        AdbServerIdentityVerifier = source.AdbServerIdentityVerifier
    };

    private async Task<UsbDeviceLockReleaseResult> ReleaseCoreAsync(
        UsbDeviceLockOwner owner,
        UsbDeviceLockReleaseOptions options,
        Action markIrreversibleAttempt,
        CancellationToken cancellationToken)
    {
        if (options.AllowGracefulAdbServerKill && owner.Kind == UsbDeviceLockOwnerKind.AdbServer)
        {
            if (!owner.SupportsGracefulAdbRelease)
            {
                return Failure(owner, UsbDeviceLockReleaseKind.GracefulAdbServerKill,
                    "Exact USB ownership and a stable process identity are required for graceful release.");
            }

            ValidateAdbServerOptions(options);
            // No implicit fallback to process kill: callers must explicitly choose
            // termination in a distinct invocation if graceful release fails.
            return await TryKillAdbServerAsync(owner, options, markIrreversibleAttempt, cancellationToken)
                .ConfigureAwait(false);
        }

        return options.AllowProcessTermination
            ? await TryTerminateProcessAsync(owner, markIrreversibleAttempt, cancellationToken).ConfigureAwait(false)
            : Failure(owner, UsbDeviceLockReleaseKind.ProcessTerminate,
                "Process termination was not enabled by the caller.");
    }

    private static void ValidateAdbServerOptions(UsbDeviceLockReleaseOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.AdbServerHost);
        if (options.AdbServerPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(options),
                "ADB server port must be in the range 1 through 65535.");
        }

        if (options.AdbServerTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ADB server timeout must be positive.");
        }
    }

    private async Task<UsbDeviceLockReleaseResult> TryKillAdbServerAsync(
        UsbDeviceLockOwner owner,
        UsbDeviceLockReleaseOptions options,
        Action markIrreversibleAttempt,
        CancellationToken cancellationToken)
    {
        const UsbDeviceLockReleaseKind kind = UsbDeviceLockReleaseKind.GracefulAdbServerKill;
        if (!IPAddress.TryParse(options.AdbServerHost, out var host) || !IPAddress.IsLoopback(host))
        {
            return Failure(owner, kind, "Graceful ADB release requires a numeric loopback address.");
        }

        if (options.AdbServerIdentityVerifier is null)
        {
            return Failure(owner, kind,
                "No OS-backed ADB listener identity verifier was configured; no command was sent.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.AdbServerTimeout);
        try
        {
            // Retain the process handle across verification and the release request.
            using var process = runtime.OpenProcess(owner.ProcessId);
            if (!IsSameProcess(process, owner))
            {
                return Failure(owner, kind, "Detected process identity is missing or stale.");
            }

            await using var connection = await runtime.ConnectAsync(
                options.AdbServerHost, options.AdbServerPort, timeout.Token).ConfigureAwait(false);
            if (!IPAddress.IsLoopback(connection.LocalEndPoint.Address)
                || !IPAddress.IsLoopback(connection.RemoteEndPoint.Address)
                || connection.RemoteEndPoint.Port != options.AdbServerPort)
            {
                return Failure(owner, kind, "Connected endpoint is not the expected loopback listener.");
            }

            if (!await options.AdbServerIdentityVerifier.IsSameServerAsync(
                owner, connection.LocalEndPoint, connection.RemoteEndPoint, timeout.Token).ConfigureAwait(false))
            {
                return Failure(owner, kind, "ADB listener is unrelated to the detected USB owner.");
            }

            if (!IsSameProcess(process, owner))
            {
                return Failure(owner, kind, "Detected owner identity changed before ADB release.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var stream = connection.Stream;
            markIrreversibleAttempt();
            await stream.WriteAsync(EncodeAdbServerRequest(AdbKillServerRequest), timeout.Token).ConfigureAwait(false);
            await stream.FlushAsync(timeout.Token).ConfigureAwait(false);

            var response = new byte[4];
            var count = await ReadAtMostAsync(stream, response, timeout.Token).ConfigureAwait(false);
            return count == 4 && response.AsSpan().SequenceEqual("OKAY"u8)
                ? new UsbDeviceLockReleaseResult(owner, kind, true,
                    "The verified ADB server acknowledged the kill request.")
                : Failure(owner, kind, count == 0
                    ? "ADB server closed without an acknowledgment; release is unconfirmed."
                    : $"ADB server returned '{Encoding.ASCII.GetString(response.AsSpan(0, count))}'.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
            or OperationCanceledException or ArgumentException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException)
        {
            return new UsbDeviceLockReleaseResult(owner, kind, false,
                ex is OperationCanceledException
                    ? "Timed out while verifying or contacting the ADB server."
                    : ex.Message, ex);
        }
    }

    private async Task<UsbDeviceLockReleaseResult> TryTerminateProcessAsync(
        UsbDeviceLockOwner owner,
        Action markIrreversibleAttempt,
        CancellationToken cancellationToken)
    {
        const UsbDeviceLockReleaseKind kind = UsbDeviceLockReleaseKind.ProcessTerminate;
        if (owner.ProcessId <= 0 || owner.ProcessStartTimeUtc is null
            || string.IsNullOrWhiteSpace(owner.ExecutablePath)
            || owner.Confidence != UsbDeviceLockOwnerConfidence.Exact)
        {
            return Failure(owner, kind, "Exact ownership and a recorded process identity are required to terminate.");
        }

        try
        {
            using var process = runtime.OpenProcess(owner.ProcessId);
            if (!IsSameProcess(process, owner))
            {
                return Failure(owner, kind, "Process identity is stale; refusing to terminate.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            markIrreversibleAttempt();
            process.Kill();
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return new UsbDeviceLockReleaseResult(owner, kind, true, "The verified owner process was terminated.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException)
        {
            return new UsbDeviceLockReleaseResult(owner, kind, false, ex.Message, ex);
        }
    }

    private static bool IsSameProcess(IUsbLockProcessHandle process, UsbDeviceLockOwner owner)
    {
        try
        {
            return !process.HasExited
                && owner.ProcessStartTimeUtc.HasValue
                && process.StartTimeUtc.ToUniversalTime() == owner.ProcessStartTimeUtc.Value.ToUniversalTime()
                && !string.IsNullOrWhiteSpace(owner.ExecutablePath)
                && string.Equals(process.ExecutablePath, owner.ExecutablePath,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
            or IOException or Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static UsbDeviceLockReleaseResult Failure(
        UsbDeviceLockOwner owner, UsbDeviceLockReleaseKind kind, string message) =>
        new(owner, kind, false, message);

    private static async ValueTask<int> ReadAtMostAsync(
        Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer[total..], cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            total += count;
        }

        return total;
    }

    private static byte[] EncodeAdbServerRequest(string request)
    {
        var requestBytes = Encoding.UTF8.GetBytes(request);
        var prefix = requestBytes.Length.ToString("x4", CultureInfo.InvariantCulture);
        var buffer = new byte[4 + requestBytes.Length];
        Encoding.ASCII.GetBytes(prefix, buffer);
        requestBytes.CopyTo(buffer.AsSpan(4));
        return buffer;
    }

    private readonly record struct ReleaseKey(
        int ProcessId,
        long ProcessStartTimeTicks,
        string? ExecutablePath,
        UsbDeviceLockOwnerKind Kind,
        UsbDeviceLockOwnerConfidence Confidence,
        string Host,
        int Port,
        bool Graceful,
        bool Termination,
        IUsbDeviceLockAdbServerIdentityVerifier? Verifier);
}
