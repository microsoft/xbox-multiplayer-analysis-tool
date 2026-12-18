// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace XMAT.WebServiceCapture.Proxy
{
    internal static class TunnelRelay
    {
        internal static async Task RelayOpaqueAsync(
            Stream clientStream,
            CaptureEgressTunnel tunnel,
            CancellationToken cancellationToken)
        {
            await using (tunnel.ConfigureAwait(false))
            {
                Stream serverStream = tunnel.Stream;
                using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task clientToServer = PumpAsync(clientStream, serverStream, relayCancellation.Token);
                Task serverToClient = PumpAsync(serverStream, clientStream, relayCancellation.Token);

                await Task.WhenAny(clientToServer, serverToClient).ConfigureAwait(false);
                await relayCancellation.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(clientToServer, serverToClient).ConfigureAwait(false);
            }
        }

        internal static async Task RelayInterceptedAsync(
            Stream clientStream,
            Stream serverStream,
            ReadOnlyMemory<byte> prefix,
            Action<Exception> prefixWriteFailure,
            CancellationToken cancellationToken)
        {
            try
            {
                if (!prefix.IsEmpty)
                {
                    await serverStream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
                    await serverStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    prefixWriteFailure?.Invoke(exception);
                }
                throw;
            }
            using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task clientToServer = PumpAsync(clientStream, serverStream, relayCancellation.Token);
            Task serverToClient = PumpAsync(serverStream, clientStream, relayCancellation.Token);

            await Task.WhenAny(clientToServer, serverToClient).ConfigureAwait(false);
            await relayCancellation.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(clientToServer, serverToClient).ConfigureAwait(false);
        }

        private static async Task PumpAsync(Stream from, Stream to, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[8192];
            try
            {
                int bytesRead;
                while ((bytesRead = await from.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await to.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                    await to.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Connection closed or cancelled — expected during tunnel teardown
            }
            catch (IOException)
            {
                // Connection closed or cancelled — expected during tunnel teardown
            }
            catch (ObjectDisposedException)
            {
                // Connection closed or cancelled — expected during tunnel teardown
            }
        }
    }
}
