# Device Lock Owner Resolver

AdbSharp can optionally identify host processes that may be holding an Android
USB interface when opening fails with `Busy`, `ExclusiveAccess`, or
`PermissionDenied`.

This feature is intentionally separate from the core transport factories. Normal
USB opens still fail fast. Applications decide whether to prompt the user,
retry, gracefully release an ADB server, terminate a process, or ignore the
conflict.

## Public API

- `IUsbDeviceLockOwnerResolver` resolves owners for a `UsbDeviceDescriptor`.
- `UsbDeviceLockOwnerResolverRegistry` stores platform resolvers.
- `UsbDeviceLockOwnerResolution` reports status, platform path, message, and owners.
- `UsbDeviceLockOwner` reports process name, PID, executable path, owner kind,
  confidence, evidence, and optional process creation time (`ProcessStartTimeUtc`).
- `IUsbDeviceLockAdbServerIdentityVerifier` is an injectable, trusted OS-backed
  verifier for the ownership of an established local ADB TCP connection.
- `IUsbDeviceLockOwnerReleaser` releases a selected owner.
- `UsbDeviceLockOwnerReleaser.Default` supports graceful ADB server release and
  explicit PID termination.
- `UsbDeviceLockConflictOptions` enables opt-in conflict handling for
  `AdbClientOptions` and `FastbootClientOptions`.

Example owner reporting:

```csharp
DefaultTransportProvider.RegisterBuiltInTransports();

var resolution = await UsbDeviceLockOwnerResolverRegistry.ResolveAsync(device.Usb);
foreach (var owner in resolution.Owners)
{
    Console.WriteLine(
        $"{owner.ProcessId}\t{owner.ProcessName}\t{owner.Kind}\t{owner.Confidence}\t{owner.ExecutablePath}");
}
```

Example opt-in ADB open retry after graceful ADB server release:

```csharp
await using var adb = await AdbClient.ConnectAsync(
    device,
    new AdbClientOptions
    {
        LockConflictHandling = new UsbDeviceLockConflictOptions
        {
            ResolveOwners = true,
            ReleaseAdbServer = true,
            RetryAfterRelease = true,
            ReleaseOptions = new UsbDeviceLockReleaseOptions
            {
                // Must be supplied by the host. No unsafe default is provided.
                AdbServerIdentityVerifier = myTrustedOsBackedVerifier
            }
        }
    });
```

Forced process termination is never used by automatic open retry. Callers that
want it must call `IUsbDeviceLockOwnerReleaser.ReleaseAsync` with
`AllowGracefulAdbServerKill = false` and `AllowProcessTermination = true` for a
specific owner. The releaser refuses explicit termination if the owner lacks an
exact USB-device match and a stable process identity (PID, start time, and
executable path). The caller should ask for confirmation before opting in.

> **Important:** The example uses `myTrustedOsBackedVerifier`, which is an
> application-provided implementation of `IUsbDeviceLockAdbServerIdentityVerifier`.
> There is **no built-in OS-backed socket verifier** in this change. Without one,
> `ReleaseAdbServer = true` safely reports refusal rather than sending `host:kill`.
> Resolving owners for diagnostics continues to work without a verifier.

## Platform Behavior

Windows uses system handle enumeration for the decoded WinUSB device interface
path. Exact path matches return `Confidence.Exact`. Processes that cannot be
inspected due to host permissions produce partial results instead of failing the
whole resolution.

Linux resolves the libusb transport id to `/dev/bus/usb/<bus>/<device>` and
scans `/proc/<pid>/fd`. It matches fd symlink targets directly and uses `statx`
device/inode identity when available.

macOS uses best-effort process detection through `libproc`. It focuses on known
Android tooling processes such as ADB, Fastboot, Android Studio, and scrcpy.
macOS results are intentionally not marked exact because the platform does not
provide the same stable public interface-owner mapping. Consequently, a macOS
process-name match **cannot automatically trigger `host:kill`**. Windows captures
process creation time from the same handle used to match USB ownership; Linux
compares process creation time before and after `/proc` scanning, discarding a
match if the PID changes while scanning. An exact match without process identity
remains diagnostic-only.

## Release Behavior

Graceful ADB release is **opt-in** and only sends `host:kill` to a *numeric
loopback endpoint* (for example `127.0.0.1:5037`) when **all** of these are true:

1. The resolver found an `AdbServer` owner with `Confidence.Exact` and a recorded
   process creation time and executable path.
2. A fresh process handle still has the recorded creation time and executable path.
3. The connected TCP peer is loopback and a trusted OS-backed
   `IUsbDeviceLockAdbServerIdentityVerifier` establishes that the connection is
   owned by the same process. A matching name, TCP port, or `adb` protocol banner
   **alone is not proof** of socket ownership.
4. The process identity still matches immediately before the command is written.

`host:kill` is **global to the selected server**: it can disconnect unrelated
USB and TCP ADB clients served by that same process. The library does not run
external Android SDK tools. Only a full `OKAY` acknowledgment is reported as
success; EOF, partial acknowledgment, timeout, and `FAIL` are reported as
unconfirmed or unsuccessful. A failed graceful attempt never implicitly falls
back to process termination.

Process termination is explicit, not part of automatic connection recovery.
The current implementation reopens the PID and validates the recorded start
time and executable path. A process could still exit between verification and
an OS-level PID-based kill on platforms lacking a generation-safe process handle;
production users needing strict race-free termination should use a native
handle-based mechanism (e.g. Linux pidfd or a Windows process handle) before
trusting that final step.

Release attempts on one `UsbDeviceLockOwnerReleaser` instance are serialized.
Once a request may have been written or a kill may have started, a bounded
per-instance cache prevents duplicate actions for the same identity and release
configuration. A fresh owner resolution is needed before retrying an ambiguous
outcome. Caller cancellation is respected, including while waiting for the
release gate; if cancellation arrives after the action may have begun, the
outcome is cached as unconfirmed.

## Sample Commands

```sh
dotnet run --project samples/AdbSharp.Console -- usb-lock-owners
dotnet run --project samples/AdbSharp.Console -- usb-open-diagnostics
```

`usb-open-diagnostics` prints lock owner details only after lock-like open
failures. `usb-lock-owners` reports likely owners for discovered devices without
opening, releasing, or terminating anything.
