// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations.Replay;

namespace XMAT.Tests.Replay
{
    public class ManagedReplayRouteTests
    {
        private static ReplayProxy LoopbackProxy()
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
            return proxy;
        }

        [Fact]
        public void InvalidationCancelsExistingLeasesAndRefusesNewOnes()
        {
            var state = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), LoopbackProxy());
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
            var state = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), LoopbackProxy());
            ManagedReplayRouteLease first = state.Acquire();
            ManagedReplayRouteLease second = state.Acquire();

            first.Dispose();

            Assert.False(second.CancellationToken.IsCancellationRequested);
            Assert.True(second.IsCurrent);
            second.Dispose();
        }

        [Fact]
        public async Task ProtocolUsesBoundedLengthPrefixedJsonFrames()
        {
            using var stream = new MemoryStream();
            var expected = new ManagedReplayPipeResponse("route", Guid.NewGuid(), Guid.NewGuid(), "http://127.0.0.1:8080");

            await ManagedReplayPipeProtocol.WriteAsync(stream, expected, CancellationToken.None);

            byte[] written = stream.ToArray();
            Assert.Equal(written.Length - sizeof(int), BinaryPrimitives.ReadInt32LittleEndian(written));
            stream.Position = 0;
            Assert.Equal(expected, await ManagedReplayPipeProtocol.ReadAsync(stream, CancellationToken.None));

            using var oversized = new MemoryStream();
            byte[] invalidLength = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(invalidLength, 32 * 1024 + 1);
            oversized.Write(invalidLength);
            oversized.Position = 0;
            await Assert.ThrowsAsync<IOException>(() =>
                ManagedReplayPipeProtocol.ReadAsync(oversized, CancellationToken.None));
        }

        [Fact]
        public void ReadRoutes_AcceptsOnlyAProxyAddressReachedByItsListener()
        {
            Guid instanceId = Guid.NewGuid();
            Guid captureId = Guid.NewGuid();
            Guid runId = Guid.NewGuid();
            var response = new ManagedReplayPipeResponse(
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
                "route",
                captureId,
                runId,
                "http://127.0.0.1:8080",
                ListenAddress: "127.0.0.2");

            ManagedReplayRouteException exception = Assert.Throws<ManagedReplayRouteException>(() =>
                ManagedReplayRouteClient.ReadRoute(response, captureId, runId, out _, out _));

            Assert.Equal("replay.managed-route-not-found", exception.Code);
        }

        [Fact]
        public void ReadRoute_AcceptsTheListedRunAndListener()
        {
            Guid captureId = Guid.NewGuid();
            Guid runId = Guid.NewGuid();
            var response = new ManagedReplayPipeResponse(
                "route",
                captureId,
                runId,
                "http://127.0.0.1:8080",
                ListenAddress: "0.0.0.0");

            ManagedReplayRouteClient.ReadRoute(
                response, captureId, runId, out ReplayProxy proxy, out IPAddress listenAddress);

            Assert.Equal("http://127.0.0.1:8080", proxy.ToString());
            Assert.Equal(IPAddress.Any, listenAddress);
        }
    }
}
