// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations.Replay;
using XMAT.Tests.HeadlessParity;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    public class ManagedReplayRouteTests
    {
        private static readonly ManagedReplayOpener Unopened =
            static (_, _, _) => throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteClosedCode);

        private static ReplayProxy LoopbackProxy()
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
            return proxy;
        }

        private static ManagedReplayHop Hop() => new("GET", new Uri("http://127.0.0.1:8081/"), Guid.NewGuid(), 0);

        [Fact]
        public void InvalidationCancelsExistingLeasesAndRefusesNewOnes()
        {
            var state = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), LoopbackProxy(), Unopened);
            ManagedReplayRouteLease lease = state.Acquire();
            CancellationToken token = lease.CancellationToken;

            state.Invalidate();

            Assert.True(token.IsCancellationRequested);
            Assert.False(lease.IsCurrent);
            Assert.Throws<InvalidOperationException>(() => state.Acquire());
            lease.Dispose();
            lease.Dispose();
        }

        [Fact]
        public void DisposingLeaseDoesNotInvalidateOtherLeases()
        {
            var state = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), LoopbackProxy(), Unopened);
            ManagedReplayRouteLease first = state.Acquire();
            ManagedReplayRouteLease second = state.Acquire();

            first.Dispose();

            Assert.False(second.CancellationToken.IsCancellationRequested);
            Assert.True(second.IsCurrent);
            second.Dispose();
        }

        // A throwing cancellation callback must not escape: every callback still runs, the route ends and refuses new
        // leases, and the leases are released; a fatal failure escapes, but only after all of that.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Invalidation_EndsTheRoute_WhenALeasesCallbackThrows(bool fatal)
        {
            var state = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), LoopbackProxy(), Unopened);
            ManagedReplayRouteLease throwing = state.Acquire();
            ManagedReplayRouteLease other = state.Acquire();
            var observed = new List<string>();
            other.CancellationToken.Register(() => observed.Add("other"));
            throwing.CancellationToken.Register(() => throw CallbackFailure(fatal));
            throwing.CancellationToken.Register(() => observed.Add("throwing"));

            if (fatal)
            {
                AggregateException failure = Assert.Throws<AggregateException>(state.Invalidate);
                Assert.IsType<InvalidProgramException>(Assert.Single(failure.Flatten().InnerExceptions));
            }
            else
            {
                state.Invalidate();
            }

            Assert.Equal(new[] { "other", "throwing" }, observed.Order(StringComparer.Ordinal));
            Assert.Equal((false, false, false), (state.IsCurrent, throwing.IsCurrent, other.IsCurrent));
            Assert.Throws<InvalidOperationException>(() => state.Acquire());
            throwing.Dispose();
            other.Dispose();
        }

        // It still aborts its connections and is released, and the route can end; a fatal failure escapes afterwards.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DisposingALease_AbortsItsConnectionsAndReleasesIt_WhenItsCallbackThrows(bool fatal)
        {
            var open = new IdleStream();
            var state = new ManagedReplayRouteState(
                Guid.NewGuid(), Guid.NewGuid(), LoopbackProxy(), (_, _, _) => ValueTask.FromResult<ManagedReplayStream>(open));
            ManagedReplayRouteLease lease = state.Acquire();
            Assert.Same(open, await lease.OpenStreamAsync(Hop(), client: null, CancellationToken.None));
            lease.CancellationToken.Register(() => throw CallbackFailure(fatal));

            if (fatal)
            {
                AggregateException failure = Assert.Throws<AggregateException>(lease.Dispose);
                Assert.IsType<InvalidProgramException>(Assert.Single(failure.Flatten().InnerExceptions));
            }
            else
            {
                lease.Dispose();
            }

            Assert.Equal((true, false, true), (open.Aborted, lease.IsCurrent, state.IsCurrent));
            state.Invalidate();
            Assert.False(state.IsCurrent);
            Assert.Throws<InvalidOperationException>(() => state.Acquire());
        }

        private static Exception CallbackFailure(bool fatal) => fatal
            ? new InvalidProgramException("A callback failed fatally.")
            : new InvalidOperationException("A callback failed.");

        // Ending the lease or route aborts every still-open connection and opens no more; a closed connection is dropped
        // once the next one opens, so a long run holds only its open connections.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheEndOfALease_AbortsItsOpenConnections_AndOpensNoMore(bool invalidate)
        {
            var opened = new List<IdleStream>();
            var state = new ManagedReplayRouteState(
                Guid.NewGuid(),
                Guid.NewGuid(),
                LoopbackProxy(),
                (_, _, _) =>
                {
                    var stream = new IdleStream();
                    opened.Add(stream);
                    return ValueTask.FromResult<ManagedReplayStream>(stream);
                });
            ManagedReplayRouteLease lease = state.Acquire();
            ManagedReplayStream closed = await lease.OpenStreamAsync(Hop(), client: null, CancellationToken.None);
            closed.Dispose();
            ManagedReplayStream open = await lease.OpenStreamAsync(Hop(), client: null, CancellationToken.None);

            if (invalidate)
            {
                state.Invalidate();
            }
            else
            {
                lease.Dispose();
            }

            ManagedReplayRouteException refused = await Assert.ThrowsAsync<ManagedReplayRouteException>(
                async () => await lease.OpenStreamAsync(Hop(), client: null, CancellationToken.None));
            Assert.Equal(ReplayOperation.ManagedRouteClosedCode, refused.Code);
            Assert.Equal((2, false, true), (opened.Count, opened[0].Aborted, opened[1].Aborted));
            Assert.Same(open, opened[1]);
            lease.Dispose();
        }

        // Aborted and closed at once, never handed to the replay.
        [Fact]
        public async Task AConnectionThatOpensAfterItsLeaseEnded_IsAbortedAndRefused()
        {
            var opening = new TaskCompletionSource<ManagedReplayStream>(TaskCreationOptions.RunContinuationsAsynchronously);
            var state = new ManagedReplayRouteState(
                Guid.NewGuid(), Guid.NewGuid(), LoopbackProxy(), (_, _, _) => new ValueTask<ManagedReplayStream>(opening.Task));
            using ManagedReplayRouteLease lease = state.Acquire();
            Task<ManagedReplayStream> open = lease.OpenStreamAsync(Hop(), client: null, CancellationToken.None).AsTask();

            state.Invalidate();
            var late = new IdleStream();
            opening.SetResult(late);

            ManagedReplayRouteException refused = await Assert.ThrowsAsync<ManagedReplayRouteException>(() => open);
            Assert.Equal(ReplayOperation.ManagedRouteClosedCode, refused.Code);
            Assert.Equal((true, true), (late.Aborted, late.Disposed));
        }

        // The caller's cancellation only when the caller cancelled; after the lease ended, it is the route's closing.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ACancelledOpening_IsTheCallersCancellation_OnlyWhenTheCallerCancelled(bool callerCancels)
        {
            var state = new ManagedReplayRouteState(
                Guid.NewGuid(),
                Guid.NewGuid(),
                LoopbackProxy(),
                async (_, _, cancellationToken) =>
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return null;
                });
            using ManagedReplayRouteLease lease = state.Acquire();
            using var caller = new CancellationTokenSource();
            Task<ManagedReplayStream> open = lease.OpenStreamAsync(Hop(), client: null, caller.Token).AsTask();

            if (callerCancels)
            {
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);
            }
            else
            {
                state.Invalidate();
                ManagedReplayRouteException refused = await Assert.ThrowsAsync<ManagedReplayRouteException>(() => open);
                Assert.Equal(ReplayOperation.ManagedRouteClosedCode, refused.Code);
            }
        }

        [Fact]
        public async Task ProtocolUsesBoundedLengthPrefixedJsonFrames()
        {
            using var stream = new MemoryStream();
            var expected = new ManagedReplayPipeResponse(
                ManagedReplayPipeProtocol.Version, "route", Guid.NewGuid(), Guid.NewGuid(), "http://127.0.0.1:8080");

            await ManagedReplayPipeProtocol.WriteAsync(stream, expected, CancellationToken.None);

            byte[] written = stream.ToArray();
            Assert.Equal(written.Length - sizeof(int), BinaryPrimitives.ReadInt32LittleEndian(written));
            stream.Position = 0;
            Assert.Equal(
                expected, await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeResponse>(stream, CancellationToken.None));

            using var oversized = new MemoryStream();
            byte[] invalidLength = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(invalidLength, 32 * 1024 + 1);
            oversized.Write(invalidLength);
            oversized.Position = 0;
            await Assert.ThrowsAsync<ManagedReplayProtocolException>(() =>
                ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeResponse>(oversized, CancellationToken.None));
        }

        [Fact]
        public void ReadRoutes_AcceptsOnlyAProxyAddressReachedByItsListener()
        {
            Guid instanceId = Guid.NewGuid();
            Guid captureId = Guid.NewGuid();
            Guid runId = Guid.NewGuid();
            var response = new ManagedReplayPipeResponse(
                ManagedReplayPipeProtocol.Version,
                "routes",
                Routes:
                [
                    new ManagedReplayPipeRoute(captureId, runId, "http://127.0.0.1:8080", "0.0.0.0"),
                ]);

            ManagedReplayRouteInfo[] routes = ManagedReplayRouteClient.ReadRoutes(instanceId, response);

            Assert.Equal([new ManagedReplayRouteInfo(instanceId, captureId, runId, "http://127.0.0.1:8080")], routes);
        }

        [Fact]
        public void ReadRoutes_RejectsAListenerThatCannotAcceptItsProxyAddress()
        {
            var response = new ManagedReplayPipeResponse(
                ManagedReplayPipeProtocol.Version,
                "routes",
                Routes:
                [
                    new ManagedReplayPipeRoute(
                        Guid.NewGuid(), Guid.NewGuid(), "http://127.0.0.1:8080", "127.0.0.2"),
                ]);

            ManagedReplayRouteException exception = Assert.Throws<ManagedReplayRouteException>(() =>
                ManagedReplayRouteClient.ReadRoutes(Guid.NewGuid(), response));

            Assert.Equal("replay.route-broker-invalid-response", exception.Code);
        }

        [Fact]
        public void ReadRoute_ValidatesTheListedRunAndListenerBeforeAcquiring()
        {
            Guid captureId = Guid.NewGuid();
            Guid runId = Guid.NewGuid();
            var response = new ManagedReplayPipeResponse(
                ManagedReplayPipeProtocol.Version,
                "route",
                captureId,
                runId,
                "http://127.0.0.1:8080",
                ListenAddress: "127.0.0.2",
                Token: ManagedReplayPipeProtocol.NewToken());

            ManagedReplayRouteException exception = Assert.Throws<ManagedReplayRouteException>(() =>
                ManagedReplayRouteClient.ReadRoute(response, captureId, runId, out _, out _, out _));

            Assert.Equal("replay.managed-route-not-found", exception.Code);
        }

        [Fact]
        public void ReadRoute_AcceptsTheListedRunAndListener_WithItsToken()
        {
            Guid captureId = Guid.NewGuid();
            Guid runId = Guid.NewGuid();
            string token = ManagedReplayPipeProtocol.NewToken();
            var response = new ManagedReplayPipeResponse(
                ManagedReplayPipeProtocol.Version,
                "route",
                captureId,
                runId,
                "http://127.0.0.1:8080",
                ListenAddress: "0.0.0.0",
                Token: token);

            ManagedReplayRouteClient.ReadRoute(
                response, captureId, runId, out ReplayProxy proxy, out IPAddress listenAddress, out string granted);

            Assert.Equal("http://127.0.0.1:8080", proxy.ToString());
            Assert.Equal(IPAddress.Any, listenAddress);
            Assert.Equal(token, granted);
        }

        // A route without a well-formed token for its connections is no broker's answer.
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("too-short")]
        [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
        [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/")]
        public void ReadRoute_RefusesARouteWithoutAWellFormedToken(string token)
        {
            Guid captureId = Guid.NewGuid();
            Guid runId = Guid.NewGuid();
            var response = new ManagedReplayPipeResponse(
                ManagedReplayPipeProtocol.Version,
                "route",
                captureId,
                runId,
                "http://127.0.0.1:8080",
                ListenAddress: "127.0.0.1",
                Token: token);

            ManagedReplayRouteException exception = Assert.Throws<ManagedReplayRouteException>(() =>
                ManagedReplayRouteClient.ReadRoute(response, captureId, runId, out _, out _, out _));

            Assert.Equal(ManagedReplayRouteClient.InvalidResponseCode, exception.Code);
        }

        // All but the refusal of a run that its caller didn't allow, which the command line reports as a usage error first.
        [Fact]
        public void TheDocs_NameEveryManagedReplayCode()
        {
            static IEnumerable<FieldInfo> Codes(Type type) =>
                type.GetFields(BindingFlags.Static | BindingFlags.NonPublic).Where(field =>
                    field.IsLiteral && field.FieldType == typeof(string) &&
                    field.Name.EndsWith("Code", StringComparison.Ordinal));

            string docs = File.ReadAllText(Path.Join(RepositoryPaths.Root, "docs", "cli.md"));
            string[] codes = Codes(typeof(ManagedReplayRouteClient))
                .Concat(Codes(typeof(ReplayOperation))
                    .Where(field => field.Name.StartsWith("ManagedRoute", StringComparison.Ordinal)))
                .Where(field => field.Name != nameof(ReplayOperation.ManagedRoutePolicyCode))
                .Select(field => (string)field.GetRawConstantValue())
                .Concat(Enum.GetValues<ManagedReplayRefusal>().Select(ManagedReplayRefusals.ToCode))
                .ToArray();

            Assert.Contains(ManagedReplayRouteClient.DiscoveryFailedCode, codes);
            Assert.Contains(ReplayOperation.ManagedRouteRefusedCode, codes);
            Assert.Contains("rejected", codes);
            Assert.DoesNotContain(ReplayOperation.ManagedRoutePolicyCode, codes);
            Assert.All(codes, code => Assert.Contains("`" + code + "`", docs, StringComparison.Ordinal));
        }

        // A connection that carries nothing, and records whether it was aborted or disposed.
        private sealed class IdleStream : ManagedReplayStream
        {
            internal bool Aborted { get; private set; }

            internal bool Disposed { get; private set; }

            internal override ManagedReplayRefusal? Refusal => null;

            internal override bool IsClosed => Aborted || Disposed;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            internal override void Abort() => Aborted = true;

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => 0;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
            }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
        }
    }
}
