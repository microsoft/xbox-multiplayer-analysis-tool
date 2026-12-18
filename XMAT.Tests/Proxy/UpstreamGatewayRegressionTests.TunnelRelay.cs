// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Runtime.ExceptionServices;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public sealed partial class UpstreamGatewayRegressionTests
    {
        private static readonly byte[] RelayBytes = "relay"u8.ToArray();

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TunnelRelay_EitherSideEndingWaitsForBothPumps(bool clientEnds)
        {
            ForceFinalization();
            using var unobserved = new UnobservedExceptionScope();
            using var client = new ControlledRelayStream(clientEnds ? null : RelayBytes, blockWrites: clientEnds);
            var server = new ControlledRelayStream(clientEnds ? RelayBytes : null, blockWrites: !clientEnds);
            var tunnel = new CaptureEgressTunnel(server);
            ControlledRelayStream blockedWriter = clientEnds ? client : server;

            Task relay = TunnelRelay.RelayOpaqueAsync(client, tunnel, CancellationToken.None);
            await blockedWriter.WriteStarted.WaitAsync(Deadline);
            bool completedBeforeRelease = relay.IsCompleted;
            bool disposedBeforeRelease = server.IsDisposed;

            blockedWriter.ReleaseWrite();
            await blockedWriter.WriteExited.WaitAsync(Deadline);
            await relay.WaitAsync(Deadline);
            tunnel.Dispose();
            ForceFinalization();

            Assert.False(completedBeforeRelease);
            Assert.False(disposedBeforeRelease);
            Assert.True(server.IsDisposed);
            Assert.Equal(0, client.PostDisposeCallCount);
            Assert.Equal(0, server.PostDisposeCallCount);
            Assert.Empty(unobserved.Exceptions);
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public async Task TunnelRelay_EitherSideClosingCancelsTheOtherRead(bool intercepted, bool clientEnds)
        {
            using var client = new ControlledRelayStream(
                clientEnds ? null : RelayBytes,
                blockWrites: false,
                blockReadsAfterFirst: !clientEnds);
            using var server = new ControlledRelayStream(
                clientEnds ? RelayBytes : null,
                blockWrites: false,
                blockReadsAfterFirst: clientEnds);
            ControlledRelayStream blockedReader = clientEnds ? server : client;

            Task relay = intercepted
                ? TunnelRelay.RelayInterceptedAsync(
                    client,
                    server,
                    ReadOnlyMemory<byte>.Empty,
                    prefixWriteFailure: null,
                    CancellationToken.None)
                : TunnelRelay.RelayOpaqueAsync(client, new CaptureEgressTunnel(server), CancellationToken.None);

            await relay.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(blockedReader.ReadCancellationObserved);
        }

        [Fact]
        public async Task TunnelRelay_PreCanceledCallerWaitsForBothPumps()
        {
            ForceFinalization();
            using var unobserved = new UnobservedExceptionScope();
            using var client = new ControlledRelayStream(RelayBytes, blockWrites: false, ignoreReadCancellation: true);
            var server = new ControlledRelayStream(firstRead: null, blockWrites: true);
            var tunnel = new CaptureEgressTunnel(server);
            using var stopping = new CancellationTokenSource();
            stopping.Cancel();

            Task relay = TunnelRelay.RelayOpaqueAsync(client, tunnel, stopping.Token);
            await server.WriteStarted.WaitAsync(Deadline);
            bool completedBeforeRelease = relay.IsCompleted;
            bool disposedBeforeRelease = server.IsDisposed;
            server.ReleaseWrite();
            await server.WriteExited.WaitAsync(Deadline);
            await relay.WaitAsync(Deadline);
            tunnel.Dispose();
            ForceFinalization();

            Assert.True(server.ReadCancellationObserved);
            Assert.True(server.WriteCancellationObserved);
            Assert.False(completedBeforeRelease);
            Assert.False(disposedBeforeRelease);
            Assert.True(server.IsDisposed);
            Assert.Equal(0, client.PostDisposeCallCount);
            Assert.Equal(0, server.PostDisposeCallCount);
            Assert.Empty(unobserved.Exceptions);
        }

        [Theory]
        [InlineData(true, false, 1)]
        [InlineData(false, false, 0)]
        [InlineData(true, true, 0)]
        public async Task TunnelRelay_PrefixWriteFailureReportsOnlyTlsAndCleansUp(
            bool tls,
            bool cancellation,
            int expectedFailures)
        {
            var proxy = new WebServiceProxy();
            int failures = 0;
            proxy.FailedSslConnectionRequest += (_, _) => Interlocked.Increment(ref failures);
            using var stopping = new CancellationTokenSource();
            if (cancellation)
            {
                stopping.Cancel();
            }
            var server =
                new PrefixWriteFailureStream(
                    cancellation
                        ? new IOException("Injected cancellation race.")
                        : new IOException("Injected prefix write failure."));

            using (server)
            {
                Action<Exception> report =
                    tls ? exception => proxy.RaiseFailedSslConnectionRequest(1000, exception) : null;
                await Assert.ThrowsAsync<IOException>(
                    () => TunnelRelay.RelayInterceptedAsync(
                        Stream.Null,
                        server,
                        "p"u8.ToArray(),
                        report,
                        stopping.Token).WaitAsync(Deadline));
            }

            Assert.Equal(1, server.WriteAttempts);
            Assert.Equal(expectedFailures, failures);
        }

        [Fact]
        public async Task ForwardProxyPrefixWriteFailureReporterIsTlsOnly()
        {
            await using ProxyTestHarness harness = await ProxyTestHarness.StartAsync().WaitAsync(Deadline);
            int failures = 0;
            harness.Proxy.FailedSslConnectionRequest += (_, _) => Interlocked.Increment(ref failures);

            var tlsTunnel = new TestInterceptedTunnelProtocol(InterceptedTunnelProtocol.Tls);
            var clearTunnel = new TestInterceptedTunnelProtocol(InterceptedTunnelProtocol.Http1);
            Action<Exception> tls = harness.ConnectionHandler.CreatePrefixWriteFailureReporter(
                1000,
                tlsTunnel,
                processContext: null);
            Action<Exception> clear = harness.ConnectionHandler.CreatePrefixWriteFailureReporter(
                1000,
                clearTunnel,
                processContext: null);

            Assert.NotNull(tls);
            Assert.Null(clear);
            tls(new IOException("Injected prefix write failure."));
            Assert.Equal(1, failures);
        }

        [Theory]
        [InlineData(true, "TLS")]
        [InlineData(false, "HTTP")]
        public async Task DirectInterceptedRelayFailureUsesBaselineErrorText(bool tls, string protocol)
        {
            await using var harness = await RegressionProxyHarness.StartAsync(
                new DirectCaptureEgress()).WaitAsync(Deadline);
            int failures = 0;
            harness.Proxy.FailedSslConnectionRequest += (_, _) => Interlocked.Increment(ref failures);
            var failure = new IOException("synthetic relay write failure");

            harness.ConnectionHandler.ReportInterceptedRelayFailure(
                1000,
                tls ? InterceptedTunnelProtocol.Tls : InterceptedTunnelProtocol.Http1,
                failure);

            Assert.Contains(
                harness.Logs,
                entry => entry.Level == LogLevel.ERROR &&
                    entry.Message == $"Failed opening intercepted {protocol} tunnel: {failure.Message}");
            Assert.Equal(0, failures);
        }

        [Fact]
        public async Task UpstreamInterceptedRelayFailureIsDataFree()
        {
            const string Canary = "relay-failure-canary";
            await using var harness = await RegressionProxyHarness.StartAsync(
                new FailingUpstreamWebSocketEgress(new IOException("unused"))).WaitAsync(Deadline);

            harness.ConnectionHandler.ReportInterceptedRelayFailure(
                1000,
                InterceptedTunnelProtocol.Tls,
                new IOException(Canary));

            Assert.Contains(
                harness.Logs,
                entry => entry.Level == LogLevel.ERROR &&
                    entry.Message == "The local TLS interception tunnel relay failed " + "(interception.relay).");
            Assert.DoesNotContain(harness.Logs, entry => entry.Message.Contains(Canary, StringComparison.Ordinal));
        }

        [Fact]
        public async Task InterceptedPrefixWriteIOExceptionLogsExactlyOnce()
        {
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using var server = new PrefixWriteFailureStream(new IOException("relay-diagnostic"));

            await harness.ConnectionHandler.RelayInterceptedAsync(
                    1000,
                    new TestInterceptedTunnelProtocol(InterceptedTunnelProtocol.Tls),
                    Stream.Null,
                    server,
                    "p"u8.ToArray(),
                    processContext: null,
                    CancellationToken.None)
                .WaitAsync(Deadline);

            Assert.Equal(
                1,
                harness.Logs.Count(
                    entry =>
                        entry.Level == LogLevel.ERROR &&
                        entry.Message == "Failed opening intercepted TLS tunnel: " + "relay-diagnostic"));
            Assert.Equal(1, server.WriteAttempts);
        }

        [Fact]
        public async Task InterceptedCanceledPrefixWriteIOExceptionLogsNoError()
        {
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using var server = new PrefixWriteFailureStream(new IOException("cancellation-race"));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await harness.ConnectionHandler.RelayInterceptedAsync(
                    1000,
                    new TestInterceptedTunnelProtocol(InterceptedTunnelProtocol.Tls),
                    Stream.Null,
                    server,
                    "p"u8.ToArray(),
                    processContext: null,
                    cancellation.Token)
                .WaitAsync(Deadline);

            Assert.DoesNotContain(harness.Logs, entry => entry.Level == LogLevel.ERROR);
            Assert.Equal(1, server.WriteAttempts);
        }

        [Fact]
        public async Task InterceptedRelayCancellationObservesBothPumpsWithoutErrors()
        {
            await using var harness =
                await RegressionProxyHarness.StartAsync(new DirectCaptureEgress()).WaitAsync(Deadline);
            using var client = new MidRelayFailureStream(new IOException("cancellation-race"));
            using var server = new MidRelayFailureStream(readFailure: null);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await harness.ConnectionHandler.RelayInterceptedAsync(
                    1000,
                    new TestInterceptedTunnelProtocol(InterceptedTunnelProtocol.Tls),
                    client,
                    server,
                    ReadOnlyMemory<byte>.Empty,
                    processContext: null,
                    cancellation.Token)
                .WaitAsync(Deadline);
            await client.ReadExited.WaitAsync(Deadline);
            await server.ReadExited.WaitAsync(Deadline);

            Assert.DoesNotContain(harness.Logs, entry => entry.Level == LogLevel.ERROR);
        }

        [Fact]
        public async Task InterceptedRelayUnexpectedPumpFailurePropagatesAfterBothPumps()
        {
            using var client = new MidRelayFailureStream(new InvalidOperationException("unexpected-relay-failure"));
            using var server = new MidRelayFailureStream(readFailure: null);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () =>
                    TunnelRelay.RelayInterceptedAsync(
                        client,
                        server,
                        ReadOnlyMemory<byte>.Empty,
                        prefixWriteFailure: null,
                        CancellationToken.None));
            await client.ReadExited.WaitAsync(Deadline);
            await server.ReadExited.WaitAsync(Deadline);
        }

        private sealed record TestInterceptedTunnelProtocol(InterceptedTunnelProtocol Protocol) :
            IInterceptedTunnelProtocol;

        private sealed class MidRelayFailureStream : Stream
        {
            private readonly Exception _readFailure;
            private readonly TaskCompletionSource _readExited = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal MidRelayFailureStream(Exception readFailure)
            {
                _readFailure = readFailure;
            }

            internal Task ReadExited => _readExited.Task;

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

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                try
                {
                    if (_readFailure != null)
                    {
                        ExceptionDispatchInfo.Throw(_readFailure);
                    }
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return 0;
                }
                finally
                {
                    _readExited.TrySetResult();
                }
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
            }

            public override ValueTask WriteAsync(
                ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        }

        private sealed class ControlledRelayStream : Stream
        {
            private readonly byte[] _firstRead;
            private readonly bool _blockWrites;
            private readonly bool _ignoreReadCancellation;
            private readonly bool _blockReadsAfterFirst;
            private readonly TaskCompletionSource _writeStarted =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _writeRelease = new();
            private readonly TaskCompletionSource _writeExited =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _readCount;
            private int _disposed;
            private int _postDisposeCallCount;
            private int _readCancellationObserved;
            private int _writeCancellationObserved;

            internal ControlledRelayStream(
                byte[] firstRead,
                bool blockWrites,
                bool ignoreReadCancellation = false,
                bool blockReadsAfterFirst = false)
            {
                _firstRead = firstRead;
                _blockWrites = blockWrites;
                _ignoreReadCancellation = ignoreReadCancellation;
                _blockReadsAfterFirst = blockReadsAfterFirst;
            }

            internal Task WriteStarted => _writeStarted.Task;

            internal Task WriteExited => _writeExited.Task;

            internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

            internal int PostDisposeCallCount => Volatile.Read(ref _postDisposeCallCount);

            internal bool ReadCancellationObserved => Volatile.Read(ref _readCancellationObserved) != 0;

            internal bool WriteCancellationObserved => Volatile.Read(ref _writeCancellationObserved) != 0;

            public override bool CanRead => !IsDisposed;

            public override bool CanSeek => false;

            public override bool CanWrite => !IsDisposed;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            internal void ReleaseWrite()
            {
                _writeRelease.TrySetResult();
            }

            public override async ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                RecordPostDisposeCall();
                ObserveReadCancellation(cancellationToken);
                if (!_ignoreReadCancellation)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                int read = Interlocked.Increment(ref _readCount);
                if (read == 1)
                {
                    if (_firstRead == null)
                    {
                        return 0;
                    }
                    _firstRead.AsSpan().CopyTo(buffer.Span);
                    return _firstRead.Length;
                }
                if (!_blockReadsAfterFirst)
                {
                    return 0;
                }
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    ObserveReadCancellation(cancellationToken);
                    throw;
                }
                return 0;
            }

            public override async ValueTask WriteAsync(
                ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                RecordPostDisposeCall();
                ObserveWriteCancellation(cancellationToken);
                if (!_blockWrites)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return;
                }

                _writeStarted.TrySetResult();
                try
                {
                    await _writeRelease.Task.ConfigureAwait(false);
                    RecordPostDisposeCall();
                    ObserveWriteCancellation(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally
                {
                    _writeExited.TrySetResult();
                }
            }

            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                RecordPostDisposeCall();
                ObserveWriteCancellation(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Interlocked.Exchange(ref _disposed, 1);
                }
                base.Dispose(disposing);
            }

            public override ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            private void RecordPostDisposeCall()
            {
                if (IsDisposed)
                {
                    Interlocked.Increment(ref _postDisposeCallCount);
                }
            }

            private void ObserveReadCancellation(CancellationToken cancellationToken)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _readCancellationObserved, 1);
                }
            }

            private void ObserveWriteCancellation(CancellationToken cancellationToken)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref _writeCancellationObserved, 1);
                }
            }
        }

        private sealed class PrefixWriteFailureStream : Stream
        {
            private readonly Exception _failure;
            private int _writeAttempts;

            internal PrefixWriteFailureStream(Exception failure)
            {
                _failure = failure;
            }

            internal int WriteAttempts => Volatile.Read(ref _writeAttempts);

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                return ValueTask.FromResult(0);
            }

            public override ValueTask WriteAsync(
                ReadOnlyMemory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _writeAttempts);
                return new ValueTask(Task.FromException(_failure));
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

        }
    }
}
