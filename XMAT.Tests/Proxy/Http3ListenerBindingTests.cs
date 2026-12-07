// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public class Http3ListenerBindingTests
    {
        [Fact]
        public async Task TransientAddressConflict_RetriesTheSameEndpointAndPreservesFeatures()
        {
            var endpoint = new IPEndPoint(IPAddress.Loopback, 8888);
            var features = new FeatureCollection();
            var expected = new TestListener(endpoint);
            int calls = 0;
            var factory = new Http3ListenerFactory(new TestFactory((actualEndpoint, actualFeatures, _) =>
            {
                Assert.Same(endpoint, actualEndpoint);
                Assert.Same(features, actualFeatures);
                if (++calls == 1)
                    throw new AddressInUseException("Closing listener.");
                return ValueTask.FromResult<IMultiplexedConnectionListener>(expected);
            }), new Logger());

            Assert.Same(expected, await factory.BindAsync(endpoint, features));
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task PersistentAddressConflict_ReportsTheOriginalFailureAfterBoundedRetries()
        {
            var expected = new AddressInUseException("Occupied UDP port.");
            int calls = 0;
            var factory = new Http3ListenerFactory(new TestFactory((_, _, _) =>
            {
                calls++;
                throw expected;
            }), new Logger());

            Assert.Same(expected, await Assert.ThrowsAsync<AddressInUseException>(() =>
                factory.BindAsync(new IPEndPoint(IPAddress.Loopback, 8888)).AsTask()));
            Assert.Equal(10, calls);
        }

        [Fact]
        public async Task CancellationDuringRetry_StopsWithoutAnotherBindAttempt()
        {
            using var cancellation = new CancellationTokenSource();
            int calls = 0;
            var factory = new Http3ListenerFactory(new TestFactory((_, _, token) =>
            {
                Assert.Equal(cancellation.Token, token);
                calls++;
                cancellation.Cancel();
                throw new AddressInUseException("Closing listener.");
            }), new Logger());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                factory.BindAsync(new IPEndPoint(IPAddress.Loopback, 8888), cancellationToken: cancellation.Token).AsTask());
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task OtherBindFailures_AreNotRetried()
        {
            var expected = new IOException("Transport failed.");
            int calls = 0;
            var factory = new Http3ListenerFactory(new TestFactory((_, _, _) =>
            {
                calls++;
                throw expected;
            }), new Logger());

            Assert.Same(expected, await Assert.ThrowsAsync<IOException>(() =>
                factory.BindAsync(new IPEndPoint(IPAddress.Loopback, 8888)).AsTask()));
            Assert.Equal(1, calls);
        }

        private sealed class TestFactory(
            Func<EndPoint, IFeatureCollection, CancellationToken, ValueTask<IMultiplexedConnectionListener>> bind)
            : IMultiplexedConnectionListenerFactory
        {
            public ValueTask<IMultiplexedConnectionListener> BindAsync(
                EndPoint endpoint, IFeatureCollection features = null, CancellationToken cancellationToken = default) =>
                bind(endpoint, features, cancellationToken);
        }

        private sealed class TestListener(EndPoint endpoint) : IMultiplexedConnectionListener
        {
            public EndPoint EndPoint => endpoint;
            public ValueTask<MultiplexedConnectionContext> AcceptAsync(
                IFeatureCollection features = null, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
            public ValueTask UnbindAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
