using System.Net;
using System.Text;
using AdbSharp.Transport.Usb;

namespace AdbSharp.Tests.Transport;

public sealed class UsbDeviceLockOwnerReleaserTests
{
    private static readonly DateTimeOffset StartTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(UsbDeviceLockOwnerKind.AdbServer, UsbDeviceLockOwnerConfidence.Exact, true)]
    [InlineData(UsbDeviceLockOwnerKind.AdbServer, UsbDeviceLockOwnerConfidence.High, false)]
    [InlineData(UsbDeviceLockOwnerKind.AdbServer, UsbDeviceLockOwnerConfidence.Medium, false)]
    [InlineData(UsbDeviceLockOwnerKind.AdbServer, UsbDeviceLockOwnerConfidence.Low, false)]
    [InlineData(UsbDeviceLockOwnerKind.Fastboot, UsbDeviceLockOwnerConfidence.Exact, false)]
    public void SupportsGracefulAdbRelease_requires_exact_adb_owner(
        UsbDeviceLockOwnerKind kind, UsbDeviceLockOwnerConfidence confidence, bool expected)
    {
        Assert.Equal(expected, CreateOwner(kind, confidence).SupportsGracefulAdbRelease);
    }

    [Fact]
    public void SupportsGracefulAdbRelease_rejects_missing_process_identity()
    {
        Assert.False(CreateOwner().WithMissingStartTime().SupportsGracefulAdbRelease);
    }

    [Fact]
    public async Task ReleaseAsync_writes_host_kill_only_for_verified_adb_listener()
    {
        var stream = new FakeDuplexStream("OKAY"u8.ToArray());
        var runtime = new FakeRuntime(stream);
        var releaser = new UsbDeviceLockOwnerReleaser(runtime);
        var verifier = new FakeVerifier(verified: true);

        var result = await releaser.ReleaseAsync(CreateOwner(), Options(verifier));

        Assert.True(result.Succeeded);
        Assert.Equal(UsbDeviceLockReleaseKind.GracefulAdbServerKill, result.Kind);
        Assert.Equal("0009host:kill", stream.WrittenRequest);
        Assert.Equal(1, verifier.Calls);
        Assert.Equal(1, runtime.ConnectCount);
        Assert.Equal(0, runtime.KillCount);
    }

    [Fact]
    public async Task ReleaseAsync_refuses_unrelated_adb_server_without_sending_any_bytes()
    {
        var stream = new FakeDuplexStream("OKAY"u8.ToArray());
        var runtime = new FakeRuntime(stream);
        var verifier = new FakeVerifier(verified: false);

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
            CreateOwner(), Options(verifier));

        Assert.False(result.Succeeded);
        Assert.Contains("unrelated", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(stream.WrittenRequest);
        Assert.Equal(0, runtime.KillCount);
    }

    [Fact]
    public async Task ReleaseAsync_refuses_when_no_listener_verifier_is_registered()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream("OKAY"u8.ToArray()));

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
            CreateOwner(), new UsbDeviceLockReleaseOptions());

        Assert.False(result.Succeeded);
        Assert.Equal(0, runtime.OpenCount);
        Assert.Equal(0, runtime.ConnectCount);
    }

    [Fact]
    public async Task ReleaseAsync_refuses_best_effort_mac_style_owner()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream("OKAY"u8.ToArray()));

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
            CreateOwner(confidence: UsbDeviceLockOwnerConfidence.High),
            Options(new FakeVerifier(verified: true)));

        Assert.False(result.Succeeded);
        Assert.Equal(0, runtime.OpenCount);
        Assert.Equal(0, runtime.ConnectCount);
    }

    [Fact]
    public async Task ReleaseAsync_detects_reused_pid_and_does_not_open_adb_connection()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream("OKAY"u8.ToArray()))
        {
            ProcessStartTimeUtc = StartTime.AddSeconds(10)
        };

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
            CreateOwner(), Options(new FakeVerifier(verified: true)));

        Assert.False(result.Succeeded);
        Assert.Contains("stale", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, runtime.ConnectCount);
        Assert.Equal(0, runtime.KillCount);
    }

    [Fact]
    public async Task ReleaseAsync_rejects_changed_executable_path()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream("OKAY"u8.ToArray()))
        {
            ProcessPath = "/opt/other/adb"
        };

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
            CreateOwner(), Options(new FakeVerifier(verified: true)));

        Assert.False(result.Succeeded);
        Assert.Equal(0, runtime.ConnectCount);
    }

    [Fact]
    public async Task ReleaseAsync_rejects_non_loopback_or_unexpected_remote_socket()
    {
        var stream = new FakeDuplexStream("OKAY"u8.ToArray());
        var runtime = new FakeRuntime(stream) { RemotePort = 7000 };

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
            CreateOwner(), Options(new FakeVerifier(verified: true)));

        Assert.False(result.Succeeded);
        Assert.Empty(stream.WrittenRequest);
    }

    [Fact]
    public async Task ReleaseAsync_rejects_remote_adb_server_host()
    {
        var stream = new FakeDuplexStream("OKAY"u8.ToArray());
        var runtime = new FakeRuntime(stream);
        var options = Options(new FakeVerifier(verified: true));
        options.AdbServerHost = "198.51.100.1";

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(CreateOwner(), options);

        Assert.False(result.Succeeded);
        Assert.Equal(0, runtime.OpenCount);
        Assert.Empty(stream.WrittenRequest);
    }

    [Fact]
    public async Task ReleaseAsync_does_not_treat_eof_as_adb_kill_success_or_repeat_the_request()
    {
        var stream = new FakeDuplexStream([]);
        var runtime = new FakeRuntime(stream);
        var releaser = new UsbDeviceLockOwnerReleaser(runtime);
        var owner = CreateOwner();
        var options = Options(new FakeVerifier(verified: true));

        var first = await releaser.ReleaseAsync(owner, options);
        var second = await releaser.ReleaseAsync(owner, options);

        Assert.False(first.Succeeded);
        Assert.Same(first, second);
        Assert.Contains("unconfirmed", first.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, runtime.ConnectCount);
        Assert.Equal("0009host:kill", stream.WrittenRequest);
    }

    [Fact]
    public async Task ReleaseAsync_serializes_concurrent_attempts_as_one_protocol_write()
    {
        var stream = new FakeDuplexStream("OKAY"u8.ToArray(), holdReads: true);
        var runtime = new FakeRuntime(stream);
        var releaser = new UsbDeviceLockOwnerReleaser(runtime);
        var owner = CreateOwner();
        var options = Options(new FakeVerifier(verified: true));

        var first = releaser.ReleaseAsync(owner, options).AsTask();
        await stream.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = releaser.ReleaseAsync(owner, options).AsTask();
        stream.ReleaseReads();

        var results = await Task.WhenAll(first, second);

        Assert.All(results, static result => Assert.True(result.Succeeded));
        Assert.Equal(1, runtime.ConnectCount);
        Assert.Equal(1, runtime.OpenCount);
        Assert.Equal("0009host:kill", stream.WrittenRequest);
    }

    [Fact]
    public async Task ReleaseAsync_cancellation_before_action_has_no_side_effects()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream("OKAY"u8.ToArray()));
        using var source = new CancellationTokenSource();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
                CreateOwner(), Options(new FakeVerifier(verified: true)), source.Token).AsTask());

        Assert.Equal(0, runtime.OpenCount);
        Assert.Equal(0, runtime.ConnectCount);
    }

    [Fact]
    public async Task ReleaseAsync_cancellation_after_request_cannot_cause_a_second_kill()
    {
        var stream = new FakeDuplexStream("OKAY"u8.ToArray(), holdReads: true);
        var runtime = new FakeRuntime(stream);
        var releaser = new UsbDeviceLockOwnerReleaser(runtime);
        var owner = CreateOwner();
        var options = Options(new FakeVerifier(verified: true));
        using var source = new CancellationTokenSource();
        var first = releaser.ReleaseAsync(owner, options, source.Token).AsTask();
        await stream.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var second = await releaser.ReleaseAsync(owner, options);
        Assert.False(second.Succeeded);
        Assert.Contains("unconfirmed", second.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, runtime.ConnectCount);
        Assert.Equal("0009host:kill", stream.WrittenRequest);
    }

    [Fact]
    public async Task ReleaseAsync_does_not_terminate_process_without_explicit_opt_in()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream([]));

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
            CreateOwner(), new UsbDeviceLockReleaseOptions
            {
                AllowGracefulAdbServerKill = false
            });

        Assert.False(result.Succeeded);
        Assert.Equal(UsbDeviceLockReleaseKind.ProcessTerminate, result.Kind);
        Assert.Contains("not enabled", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, runtime.KillCount);
    }

    [Fact]
    public async Task ReleaseAsync_explicit_termination_uses_verified_identity_only()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream([]));
        var options = new UsbDeviceLockReleaseOptions
        {
            AllowGracefulAdbServerKill = false,
            AllowProcessTermination = true
        };

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(CreateOwner(), options);

        Assert.True(result.Succeeded);
        Assert.Equal(UsbDeviceLockReleaseKind.ProcessTerminate, result.Kind);
        Assert.Equal(1, runtime.KillCount);
        Assert.Equal(0, runtime.ConnectCount);
    }

    [Fact]
    public async Task ReleaseAsync_explicit_termination_refuses_stale_identity()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream([]))
        {
            ProcessStartTimeUtc = StartTime.AddHours(1)
        };

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
            CreateOwner(), new UsbDeviceLockReleaseOptions
            {
                AllowGracefulAdbServerKill = false,
                AllowProcessTermination = true
            });

        Assert.False(result.Succeeded);
        Assert.Equal(0, runtime.KillCount);
    }

    [Fact]
    public async Task ReleaseAsync_does_not_fallback_to_process_kill_if_listener_is_unrelated()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream("OKAY"u8.ToArray()));
        var options = Options(new FakeVerifier(verified: false));
        options.AllowProcessTermination = true;

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(CreateOwner(), options);

        Assert.False(result.Succeeded);
        Assert.Equal(0, runtime.KillCount);
    }


    [Fact]
    public async Task ReleaseAsync_aborts_if_process_identity_changes_while_verifying_listener()
    {
        var stream = new FakeDuplexStream("OKAY"u8.ToArray());
        var runtime = new FakeRuntime(stream);
        var verifier = new FakeVerifier(
            verified: true, beforeReturn: () => runtime.ProcessStartTimeUtc = StartTime.AddSeconds(2));

        var result = await new UsbDeviceLockOwnerReleaser(runtime).ReleaseAsync(
            CreateOwner(), Options(verifier));

        Assert.False(result.Succeeded);
        Assert.Contains("changed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(stream.WrittenRequest);
        Assert.Equal(0, runtime.KillCount);
    }

    [Fact]
    public async Task ReleaseAsync_serializes_two_overlapping_explicit_terminations()
    {
        var runtime = new FakeRuntime(new FakeDuplexStream([]))
        {
            HoldWaitForExit = true
        };
        var releaser = new UsbDeviceLockOwnerReleaser(runtime);
        var owner = CreateOwner();
        var options = new UsbDeviceLockReleaseOptions
        {
            AllowGracefulAdbServerKill = false,
            AllowProcessTermination = true
        };

        var first = releaser.ReleaseAsync(owner, options).AsTask();
        await runtime.KillStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = releaser.ReleaseAsync(owner, options).AsTask();
        runtime.AllowWaitForExit.TrySetResult(true);

        var results = await Task.WhenAll(first, second);

        Assert.All(results, static result => Assert.True(result.Succeeded));
        Assert.Equal(1, runtime.KillCount);
        Assert.Equal(1, runtime.OpenCount);
    }

    [Fact]
    public async Task ReleaseAsync_cancelled_waiter_does_not_interrupt_active_release()
    {
        var stream = new FakeDuplexStream("OKAY"u8.ToArray(), holdReads: true);
        var runtime = new FakeRuntime(stream);
        var releaser = new UsbDeviceLockOwnerReleaser(runtime);
        var owner = CreateOwner();
        var options = Options(new FakeVerifier(verified: true));
        var first = releaser.ReleaseAsync(owner, options).AsTask();
        await stream.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var source = new CancellationTokenSource();
        var second = releaser.ReleaseAsync(owner, options, source.Token).AsTask();

        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        stream.ReleaseReads();
        Assert.True((await first).Succeeded);
        Assert.Equal(1, runtime.ConnectCount);
    }

    private static UsbDeviceLockOwner CreateOwner(
        UsbDeviceLockOwnerKind kind = UsbDeviceLockOwnerKind.AdbServer,
        UsbDeviceLockOwnerConfidence confidence = UsbDeviceLockOwnerConfidence.Exact)
    {
        return new UsbDeviceLockOwner(123, "adb", "/usr/bin/adb", kind, confidence, "fake USB match")
        {
            ProcessStartTimeUtc = StartTime
        };
    }

    private static UsbDeviceLockReleaseOptions Options(FakeVerifier verifier) => new()
    {
        AdbServerIdentityVerifier = verifier,
        AdbServerTimeout = TimeSpan.FromSeconds(5)
    };

    private sealed class FakeVerifier(bool verified, Action? beforeReturn = null) : IUsbDeviceLockAdbServerIdentityVerifier
    {
        public int Calls { get; private set; }

        public ValueTask<bool> IsSameServerAsync(
            UsbDeviceLockOwner owner,
            IPEndPoint localEndPoint,
            IPEndPoint remoteEndPoint,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            beforeReturn?.Invoke();
            return ValueTask.FromResult(verified);
        }
    }

    private sealed class FakeRuntime(FakeDuplexStream stream) : IUsbLockReleaseRuntime
    {
        public DateTimeOffset ProcessStartTimeUtc { get; set; } = StartTime;

        public string ProcessPath { get; set; } = "/usr/bin/adb";

        public int RemotePort { get; set; } = 5037;

        public int OpenCount { get; private set; }

        public int ConnectCount { get; private set; }

        public int KillCount { get; private set; }

        public bool HoldWaitForExit { get; set; }

        public TaskCompletionSource<bool> KillStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> AllowWaitForExit { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public IUsbLockProcessHandle OpenProcess(int processId)
        {
            OpenCount++;
            return new FakeProcessHandle(this);
        }

        public ValueTask<IUsbLockAdbConnection> ConnectAsync(
            string host, int port, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCount++;
            return ValueTask.FromResult<IUsbLockAdbConnection>(
                new FakeConnection(stream, RemotePort));
        }

        private sealed class FakeProcessHandle(FakeRuntime runtime) : IUsbLockProcessHandle
        {
            public bool HasExited => false;

            public DateTimeOffset StartTimeUtc => runtime.ProcessStartTimeUtc;

            public string? ExecutablePath => runtime.ProcessPath;

            public void Kill()
            {
                runtime.KillCount++;
                runtime.KillStarted.TrySetResult(true);
            }

            public Task WaitForExitAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return runtime.HoldWaitForExit
                    ? runtime.AllowWaitForExit.Task.WaitAsync(cancellationToken)
                    : Task.CompletedTask;
            }

            public void Dispose()
            {
            }
        }

        private sealed class FakeConnection(FakeDuplexStream stream, int port) : IUsbLockAdbConnection
        {
            public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 45000);

            public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, port);

            public Stream Stream => stream;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeDuplexStream : Stream
    {
        private readonly byte[] response;
        private readonly MemoryStream writes = new();
        private readonly TaskCompletionSource<bool> readAllowed = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private int position;

        public FakeDuplexStream(byte[] response, bool holdReads = false)
        {
            this.response = response;
            if (!holdReads)
            {
                readAllowed.TrySetResult(true);
            }
        }

        public TaskCompletionSource<bool> ReadStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public string WrittenRequest => Encoding.ASCII.GetString(writes.ToArray());

        public void ReleaseReads() => readAllowed.TrySetResult(true);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult(true);
            await readAllowed.Task.WaitAsync(cancellationToken);
            var count = Math.Min(buffer.Length, response.Length - position);
            response.AsMemory(position, count).CopyTo(buffer);
            position += count;
            return count;
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            writes.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();
    }
}

internal static class UsbDeviceLockOwnerTestExtensions
{
    internal static UsbDeviceLockOwner WithMissingStartTime(this UsbDeviceLockOwner owner) =>
        owner with { ProcessStartTimeUtc = null };
}
