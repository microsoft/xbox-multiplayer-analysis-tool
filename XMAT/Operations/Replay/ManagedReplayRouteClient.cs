// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using XMAT.AgentAccess;
using XMAT.AgentConnection;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Replay
{
    internal sealed record ManagedReplayRouteInfo(Guid InstanceId, Guid CaptureId, Guid RunId, string ProxyUrl);
    internal sealed record ManagedReplayRouteDescriptor(Guid CaptureId, Guid RunId, string ProxyUrl, string ListenAddress);

    internal sealed class ManagedReplayRouteException(string code) : IOException(code)
    {
        internal string Code { get; } = code;
    }

    internal sealed class ManagedReplayRouteSession : IDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly ManagedReplayRouteState _state;
        private readonly Task _monitor;
        private int _disposed;

        internal ManagedReplayRouteSession(
            NamedPipeClientStream pipe, Guid instanceId, Guid captureId, Guid runId, ReplayProxy proxy,
            System.Net.IPAddress listenAddress)
        {
            _pipe = pipe;
            InstanceId = instanceId;
            _state = new ManagedReplayRouteState(captureId, runId, proxy, listenAddress);
            Lease = _state.Acquire();
            _monitor = MonitorAsync();
        }

        internal ManagedReplayRouteLease Lease { get; }
        internal Guid InstanceId { get; }

        private async Task MonitorAsync()
        {
            try
            {
                ManagedReplayPipeResponse response = await ManagedReplayPipeProtocol.ReadAsync(
                    _pipe, CancellationToken.None).ConfigureAwait(false);
                _ = response;
                _state.Invalidate();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or JsonException)
            {
                _state.Invalidate();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _pipe.Dispose();
            _state.Invalidate();
            Lease.Dispose();
            _monitor.GetAwaiter().GetResult();
        }
    }

    internal static class ManagedReplayRouteClient
    {
        private const int ConnectTimeoutMilliseconds = 2000;
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            MaxDepth = 4,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };

        internal static async Task<IReadOnlyList<ManagedReplayRouteInfo>> ListAsync(
            AgentInstanceDirectory instances, Guid? instanceId, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(instances);
            var routes = new List<ManagedReplayRouteInfo>();
            foreach (AgentInstanceRecord instance in DesktopInstances(instances, instanceId))
            {
                using NamedPipeClientStream pipe = await ConnectAsync(instance, instances, cancellationToken)
                    .ConfigureAwait(false);
                await ManagedReplayPipeProtocol.WriteAsync(
                    pipe, new ManagedReplayPipeRequest("list"), cancellationToken).ConfigureAwait(false);
                ManagedReplayPipeResponse response = await ManagedReplayPipeProtocol.ReadAsync(pipe, cancellationToken)
                    .ConfigureAwait(false);
                routes.AddRange(ReadRoutes(instance.InstanceId, response));
            }

            return routes.OrderBy(route => route.InstanceId).ThenBy(route => route.CaptureId).ToArray();
        }

        // One unsafe route invalidates the whole broker list.
        internal static ManagedReplayRouteInfo[] ReadRoutes(Guid instanceId, ManagedReplayPipeResponse response)
        {
            if (response?.Type != "routes" || response.Routes == null)
            {
                throw new ManagedReplayRouteException(response?.Code ?? "replay.route-broker-invalid-response");
            }

            var routes = new ManagedReplayRouteInfo[response.Routes.Length];
            for (int index = 0; index < routes.Length; index++)
            {
                ManagedReplayPipeRoute route = response.Routes[index];
                if (route == null ||
                    !TryReadRoute(route.CaptureId, route.RunId, route.ProxyUrl, route.ListenAddress, out _, out _))
                {
                    throw new ManagedReplayRouteException("replay.route-broker-invalid-response");
                }

                routes[index] = new(instanceId, route.CaptureId, route.RunId, route.ProxyUrl);
            }

            return routes;
        }

        // An acquired route must be the capture run that was listed, through a usable loopback proxy.
        internal static void ReadRoute(
            ManagedReplayPipeResponse response, Guid captureId, Guid runId, out ReplayProxy proxy,
            out System.Net.IPAddress listenAddress)
        {
            if (response?.Type != "route" || response.CaptureId != captureId || response.RunId != runId ||
                !TryReadRoute(captureId, runId, response.ProxyUrl, response.ListenAddress, out proxy, out listenAddress))
            {
                throw new ManagedReplayRouteException(response?.Code ?? "replay.managed-route-not-found");
            }
        }

        private static bool TryReadRoute(
            Guid captureId, Guid runId, string proxyUrl, string listenAddress, out ReplayProxy proxy,
            out System.Net.IPAddress listen)
        {
            if (captureId == Guid.Empty || runId == Guid.Empty ||
                !ReplayProxy.TryParse(proxyUrl, out proxy) ||
                !System.Net.IPAddress.TryParse(proxy.Host, out System.Net.IPAddress address) ||
                !System.Net.IPAddress.IsLoopback(address) ||
                !System.Net.IPAddress.TryParse(listenAddress, out listen) ||
                !ProxySelfTarget.IsOwnListener(proxy.Host, proxy.Port, listen, proxy.Port))
            {
                proxy = null;
                listen = null;
                return false;
            }

            return true;
        }

        internal static async Task<ManagedReplayRouteSession> AcquireAsync(
            AgentInstanceDirectory instances, Guid captureId, CancellationToken cancellationToken)
        {
            IReadOnlyList<ManagedReplayRouteInfo> routes = await ListAsync(instances, null, cancellationToken)
                .ConfigureAwait(false);
            ManagedReplayRouteInfo[] matches = routes.Where(candidate => candidate.CaptureId == captureId).ToArray();
            if (matches.Length == 0)
            {
                throw new ManagedReplayRouteException("replay.managed-route-not-found");
            }

            if (matches.Length != 1)
            {
                throw new ManagedReplayRouteException("replay.managed-route-ambiguous");
            }

            ManagedReplayRouteInfo route = matches[0];
            AgentInstanceRecord instance = DesktopInstances(instances, route.InstanceId).SingleOrDefault();
            if (instance == null)
            {
                throw new ManagedReplayRouteException("replay.managed-route-not-found");
            }

            NamedPipeClientStream pipe = await ConnectAsync(instance, instances, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                await ManagedReplayPipeProtocol.WriteAsync(
                    pipe, new ManagedReplayPipeRequest("acquire", captureId), cancellationToken).ConfigureAwait(false);
                ManagedReplayPipeResponse response = await ManagedReplayPipeProtocol.ReadAsync(pipe, cancellationToken)
                    .ConfigureAwait(false);
                ReadRoute(response, captureId, route.RunId, out ReplayProxy proxy, out System.Net.IPAddress listen);
                return new ManagedReplayRouteSession(pipe, instance.InstanceId, captureId, route.RunId, proxy, listen);
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        private static IEnumerable<AgentInstanceRecord> DesktopInstances(
            AgentInstanceDirectory instances, Guid? instanceId)
        {
            AgentProcessIdentity current = AgentProcessIdentity.Current();
            return instances.Read().Where(record =>
                record.Mode == "desktop" &&
                record.State is "ready" or "disabled" &&
                record.Elevated == current.Elevated &&
                (!instanceId.HasValue || record.InstanceId == instanceId.Value));
        }

        private static async Task<NamedPipeClientStream> ConnectAsync(
            AgentInstanceRecord instance, AgentInstanceDirectory instances, CancellationToken cancellationToken)
        {
            var pipe = new NamedPipeClientStream(
                ".", ManagedReplayPipeProtocol.PipeName(instance.InstanceId),
                PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeoutMilliseconds);
            try
            {
                await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException or IOException)
            {
                pipe.Dispose();
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                throw new ManagedReplayRouteException("replay.route-broker-unavailable");
            }

            if (!AgentLocalPipe.IsAllowedServer(pipe, instance, instances))
            {
                pipe.Dispose();
                throw new ManagedReplayRouteException("replay.route-broker-identity-invalid");
            }

            return pipe;
        }

        internal static JsonSerializerOptions ProtocolOptions => JsonOptions;
    }

    internal sealed record ManagedReplayPipeRequest(string Operation, Guid? CaptureId = null);
    internal sealed record ManagedReplayPipeRoute(Guid CaptureId, Guid RunId, string ProxyUrl, string ListenAddress);
    internal sealed record ManagedReplayPipeResponse(
        string Type, Guid? CaptureId = null, Guid? RunId = null, string ProxyUrl = null,
        string Code = null, ManagedReplayPipeRoute[] Routes = null, string ListenAddress = null);

    internal static class ManagedReplayPipeProtocol
    {
        private const int MaximumMessageBytes = 32 * 1024;

        internal static string PipeName(Guid instanceId) => $"XMAT.Replay.{instanceId:N}";

        internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, ManagedReplayRouteClient.ProtocolOptions);
            if (payload.Length is < 1 or > MaximumMessageBytes)
            {
                throw new IOException("replay.route-broker-message-invalid");
            }

            byte[] header = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        internal static async Task<ManagedReplayPipeResponse> ReadAsync(
            Stream stream, CancellationToken cancellationToken)
        {
            byte[] payload = await ReadPayloadAsync(stream, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<ManagedReplayPipeResponse>(
                payload, ManagedReplayRouteClient.ProtocolOptions);
        }

        internal static async Task<ManagedReplayPipeRequest> ReadRequestAsync(
            Stream stream, CancellationToken cancellationToken)
        {
            byte[] payload = await ReadPayloadAsync(stream, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<ManagedReplayPipeRequest>(
                payload, ManagedReplayRouteClient.ProtocolOptions);
        }

        private static async Task<byte[]> ReadPayloadAsync(Stream stream, CancellationToken cancellationToken)
        {
            byte[] header = new byte[sizeof(int)];
            await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 1 or > MaximumMessageBytes)
            {
                throw new IOException("replay.route-broker-message-invalid");
            }

            byte[] payload = new byte[length];
            await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false);
            return payload;
        }

        private static async Task ReadExactlyAsync(
            Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("replay.route-broker-disconnected");
                }

                offset += read;
            }
        }
    }
}
