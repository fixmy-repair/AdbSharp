namespace AdbSharp.Transport.Usb;

/// <summary>
/// Describes a host process that may hold a USB device interface lock.
/// </summary>
/// <param name="ProcessId">The host process identifier.</param>
/// <param name="ProcessName">The process name when available.</param>
/// <param name="ExecutablePath">The executable path when available.</param>
/// <param name="Kind">The detected owner kind.</param>
/// <param name="Confidence">The owner confidence level.</param>
/// <param name="Evidence">Short platform-specific evidence for the match.</param>
public sealed record UsbDeviceLockOwner(
    int ProcessId,
    string? ProcessName,
    string? ExecutablePath,
    UsbDeviceLockOwnerKind Kind,
    UsbDeviceLockOwnerConfidence Confidence,
    string? Evidence)
{
    /// <summary>
    /// Gets the UTC process creation time observed during resolution. A null value means that
    /// the process identity could not be captured and release must fail closed.
    /// </summary>
    public DateTimeOffset? ProcessStartTimeUtc { get; init; }

    /// <summary>
    /// Gets a value indicating whether the owner has sufficient evidence to be considered
    /// for verified graceful ADB release. Endpoint identity must still be verified separately.
    /// </summary>
    public bool SupportsGracefulAdbRelease =>
        Kind == UsbDeviceLockOwnerKind.AdbServer
        && Confidence == UsbDeviceLockOwnerConfidence.Exact
        && ProcessId > 0
        && ProcessStartTimeUtc.HasValue
        && !string.IsNullOrWhiteSpace(ExecutablePath);
}
