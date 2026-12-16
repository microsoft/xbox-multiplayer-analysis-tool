// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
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

    internal sealed class ManagedReplayProtocolException(string message) : IOException(message);

    // CLI route authority is bound to broker token, process, capture run, control-pipe lifetime, and route lifetime.
    internal sealed class ManagedReplayRouteSession : IDisposable
    {
        private readonly Stream _pipe;
        private readonly string _token;
        private readonly Func<CancellationToken, Task<Stream>> _connect;
        private readonly ManagedReplayRouteState _state;
        private readonly Task _monitor;
        private int _disposed;

        internal ManagedReplayRouteSession(
            Stream pipe, Guid instanceId, Guid captureId, Guid runId, ReplayProxy proxy, IPAddress listenAddress,
            string token, Func<CancellationToken, Task<Stream>> connect)
        {
            ArgumentNullException.ThrowIfNull(pipe);
            ArgumentNullException.ThrowIfNull(connect);
            if (!ManagedReplayPipeProtocol.IsToken(token))
            {
                throw new ArgumentException("A managed route session needs the token that its broker granted.", nameof(token));
            }

            _pipe = pipe;
            _token = token;
            _connect = connect;
            InstanceId = instanceId;
            _state = new ManagedReplayRouteState(
                captureId, runId, proxy, (hop, _, cancellationToken) => OpenAsync(hop, cancellationToken), listenAddress);
            Lease = _state.Acquire();
            _monitor = MonitorAsync();
        }

        internal ManagedReplayRouteLease Lease { get; }

        internal Guid InstanceId { get; }

        // Any control-pipe message/end invalidates the route.
        private async Task MonitorAsync()
        {
            try
            {
                _ = await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeResponse>(_pipe, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                // Any end of the control pipe invalidates the route below.
            }
            finally
            {
                _state.Invalidate();
            }
        }

        // Broker authenticates the pipe peer; client process identity is never sent over the pipe.
        private async ValueTask<ManagedReplayStream> OpenAsync(ManagedReplayHop hop, CancellationToken cancellationToken)
        {
            try
            {
                return await OpenPipeStreamAsync(hop, cancellationToken).ConfigureAwait(false);
            }
            catch (ManagedReplayRouteException exception) when (
                exception.Code != ReplayOperation.ManagedRouteClosedCode && !_state.IsCurrent)
            {
                throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteClosedCode);
            }
        }

        private async Task<ManagedReplayPipeStream> OpenPipeStreamAsync(
            ManagedReplayHop hop, CancellationToken cancellationToken)
        {
            Stream pipe = await _connect(cancellationToken).ConfigureAwait(false);
            try
            {
                ManagedReplayPipeResponse response = await ManagedReplayRouteClient.ExchangeAsync(
                    pipe,
                    new ManagedReplayStreamRequest(
                        ManagedReplayPipeProtocol.Version,
                        ManagedReplayPipeProtocol.StreamOperation,
                        _state.CaptureId,
                        _state.RunId,
                        _token,
                        hop.Method,
                        hop.Origin.ToString(),
                        hop.SendId,
                        hop.Hop),
                    ManagedReplayRouteClient.StreamTimeout,
                    cancellationToken).ConfigureAwait(false);
                if (response.Type != ManagedReplayPipeProtocol.StreamOperation)
                {
                    throw new ManagedReplayRouteException(
                        ManagedReplayRouteClient.RefusalCode(response, ManagedReplayRouteClient.StreamRefusals));
                }

                return new ManagedReplayPipeStream(pipe, _state.Invalidate);
            }
            catch
            {
                pipe.Dispose();
                throw;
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
        internal const string UnavailableCode = "replay.route-broker-unavailable";
        internal const string DisconnectedCode = "replay.route-broker-disconnected";
        internal const string IncompatibleCode = "replay.route-broker-incompatible";
        internal const string InvalidRequestCode = "replay.route-broker-invalid-request";
        internal const string InvalidResponseCode = "replay.route-broker-invalid-response";
        internal const string IdentityInvalidCode = "replay.route-broker-identity-invalid";
        internal const string FailedCode = "replay.route-broker-failed";
        internal const string NotFoundCode = "replay.managed-route-not-found";
        internal const string AmbiguousCode = "replay.managed-route-ambiguous";

        internal const string DiscoveryFailedCode = "replay.route-discovery-failed";

        internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(10);
        internal static readonly TimeSpan StreamTimeout = TimeSpan.FromSeconds(5);

        // Only allow-listed refusal codes are accepted as broker responses.
        internal static readonly string[] ControlRefusals =
            [InvalidRequestCode, NotFoundCode, FailedCode, IncompatibleCode, UnavailableCode];
        internal static readonly string[] StreamRefusals =
        [
            ReplayOperation.ManagedRouteClosedCode,
            ReplayOperation.ManagedRouteBusyCode,
            InvalidRequestCode,
            FailedCode,
            IncompatibleCode,
        ];

        internal static async Task<IReadOnlyList<ManagedReplayRouteInfo>> ListAsync(
            AgentInstanceDirectory instances, Guid? instanceId, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(instances);
            var routes = new List<ManagedReplayRouteInfo>();
            foreach (AgentInstanceRecord instance in DesktopInstances(instances, instanceId))
            {
                using NamedPipeClientStream pipe = await ConnectAsync(
                    instance, instances, ManagedReplayPipeProtocol.PipeName(instance.InstanceId), cancellationToken)
                    .ConfigureAwait(false);
                ManagedReplayPipeResponse response = await ExchangeAsync(
                    pipe,
                    new ManagedReplayPipeRequest(ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.ListOperation),
                    ControlTimeout,
                    cancellationToken).ConfigureAwait(false);
                routes.AddRange(ReadRoutes(instance.InstanceId, response));
            }

            return routes.OrderBy(route => route.InstanceId).ThenBy(route => route.CaptureId).ToArray();
        }

        // One unsafe route invalidates the whole broker list.
        internal static ManagedReplayRouteInfo[] ReadRoutes(Guid instanceId, ManagedReplayPipeResponse response)
        {
            if (response?.Type != "routes" || response.Routes == null)
            {
                throw new ManagedReplayRouteException(RefusalCode(response, ControlRefusals));
            }

            var routes = new ManagedReplayRouteInfo[response.Routes.Length];
            for (int index = 0; index < routes.Length; index++)
            {
                ManagedReplayPipeRoute route = response.Routes[index];
                if (route == null ||
                    !TryReadRoute(route.CaptureId, route.RunId, route.ProxyUrl, route.ListenAddress, out _, out _))
                {
                    throw new ManagedReplayRouteException(InvalidResponseCode);
                }

                routes[index] = new(instanceId, route.CaptureId, route.RunId, route.ProxyUrl);
            }

            return routes;
        }

        // Acquired identity/run/proxy must match the listing and include a connection token.
        internal static void ReadRoute(
            ManagedReplayPipeResponse response, Guid captureId, Guid runId, out ReplayProxy proxy,
            out IPAddress listenAddress, out string token)
        {
            if (response?.Type != "route")
            {
                throw new ManagedReplayRouteException(RefusalCode(response, ControlRefusals));
            }

            if (response.CaptureId != captureId || response.RunId != runId ||
                !TryReadRoute(captureId, runId, response.ProxyUrl, response.ListenAddress, out proxy, out listenAddress))
            {
                throw new ManagedReplayRouteException(NotFoundCode);
            }

            if (!ManagedReplayPipeProtocol.IsToken(response.Token))
            {
                throw new ManagedReplayRouteException(InvalidResponseCode);
            }

            token = response.Token;
        }

        internal static string RefusalCode(ManagedReplayPipeResponse response, string[] allowed) =>
            response?.Type == "error" && response.Code != null && Array.IndexOf(allowed, response.Code) >= 0
                ? response.Code
                : InvalidResponseCode;

        private static bool TryReadRoute(
            Guid captureId, Guid runId, string proxyUrl, string listenAddress, out ReplayProxy proxy,
            out IPAddress listen)
        {
            if (captureId == Guid.Empty || runId == Guid.Empty ||
                !ReplayProxy.TryParse(proxyUrl, out proxy) ||
                !IPAddress.TryParse(proxy.Host, out IPAddress address) ||
                !IPAddress.IsLoopback(address) ||
                !IPAddress.TryParse(listenAddress, out listen) ||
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
                throw new ManagedReplayRouteException(NotFoundCode);
            }

            if (matches.Length != 1)
            {
                throw new ManagedReplayRouteException(AmbiguousCode);
            }

            ManagedReplayRouteInfo route = matches[0];
            AgentInstanceRecord instance = DesktopInstances(instances, route.InstanceId).SingleOrDefault();
            if (instance == null)
            {
                throw new ManagedReplayRouteException(NotFoundCode);
            }

            NamedPipeClientStream pipe = await ConnectAsync(
                instance, instances, ManagedReplayPipeProtocol.PipeName(instance.InstanceId), cancellationToken)
                .ConfigureAwait(false);
            try
            {
                ManagedReplayPipeResponse response = await ExchangeAsync(
                    pipe,
                    new ManagedReplayPipeRequest(
                        ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.AcquireOperation, captureId),
                    ControlTimeout,
                    cancellationToken).ConfigureAwait(false);
                ReadRoute(
                    response, captureId, route.RunId, out ReplayProxy proxy, out IPAddress listen, out string token);
                return new ManagedReplayRouteSession(
                    pipe,
                    instance.InstanceId,
                    captureId,
                    route.RunId,
                    proxy,
                    listen,
                    token,
                    async connectCancellation => await ConnectDataAsync(instance, instances, connectCancellation)
                        .ConfigureAwait(false));
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        // Only caller cancellation escapes as OperationCanceledException; broker failures are typed route errors.
        internal static async Task<ManagedReplayPipeResponse> ExchangeAsync<TRequest>(
            Stream pipe, TRequest request, TimeSpan timeout, CancellationToken cancellationToken)
        {
            ManagedReplayPipeResponse response;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadline.CancelAfter(timeout);
                try
                {
                    await ManagedReplayPipeProtocol.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
                    response = await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeResponse>(pipe, deadline.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw new ManagedReplayRouteException(UnavailableCode);
                }
                catch (Exception exception) when (exception is ManagedReplayProtocolException or JsonException)
                {
                    throw new ManagedReplayRouteException(InvalidResponseCode);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                {
                    throw new ManagedReplayRouteException(DisconnectedCode);
                }
            }

            if (response == null)
            {
                throw new ManagedReplayRouteException(InvalidResponseCode);
            }

            if (response.Version != ManagedReplayPipeProtocol.Version)
            {
                throw new ManagedReplayRouteException(IncompatibleCode);
            }

            return response;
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

        // Data-pipe timeout is reported as broker capacity/busy.
        private static async Task<NamedPipeClientStream> ConnectDataAsync(
            AgentInstanceRecord instance, AgentInstanceDirectory instances, CancellationToken cancellationToken)
        {
            try
            {
                return await ConnectAsync(
                    instance, instances, ManagedReplayPipeProtocol.DataPipeName(instance.InstanceId), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ManagedReplayRouteException exception) when (exception.Code == UnavailableCode)
            {
                throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteBusyCode);
            }
        }

        private static async Task<NamedPipeClientStream> ConnectAsync(
            AgentInstanceRecord instance, AgentInstanceDirectory instances, string pipeName,
            CancellationToken cancellationToken)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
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

                throw new ManagedReplayRouteException(UnavailableCode);
            }

            if (!AgentLocalPipe.IsAllowedServer(pipe, instance, instances))
            {
                pipe.Dispose();
                throw new ManagedReplayRouteException(IdentityInvalidCode);
            }

            return pipe;
        }
    }

    internal sealed record ManagedReplayPipeRequest(int Version, string Operation, Guid? CaptureId = null);

    internal sealed record ManagedReplayStreamRequest(
        int Version, string Operation, Guid CaptureId, Guid RunId, string Token, string Method, string Origin, Guid SendId,
        int Hop)
    {
        // The token is a secret: it is never printed.
        public override string ToString() =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"{nameof(ManagedReplayStreamRequest)} {{ Version = {Version}, Operation = {Operation}, CaptureId = {CaptureId}, RunId = {RunId}, Method = {Method}, Origin = {Origin}, SendId = {SendId}, Hop = {Hop} }}");
    }

    internal sealed record ManagedReplayPipeRoute(Guid CaptureId, Guid RunId, string ProxyUrl, string ListenAddress);

    internal sealed record ManagedReplayPipeResponse(
        int Version, string Type, Guid? CaptureId = null, Guid? RunId = null, string ProxyUrl = null,
        string Code = null, ManagedReplayPipeRoute[] Routes = null, string ListenAddress = null, string Token = null)
    {
        // The token is a secret: it is never printed.
        public override string ToString() =>
            string.Create(
                CultureInfo.InvariantCulture,
                $"{nameof(ManagedReplayPipeResponse)} {{ Version = {Version}, Type = {Type}, CaptureId = {CaptureId}, RunId = {RunId}, ProxyUrl = {ProxyUrl}, Code = {Code}, Routes = {Routes?.Length}, ListenAddress = {ListenAddress} }}");
    }

    internal sealed record ManagedReplayPipeOutcome(string Reason);

    // Version 2 uses same-user/elevation control JSON and per-connection data pipes.
    internal static class ManagedReplayPipeProtocol
    {
        internal const int Version = 2;
        internal const string ListOperation = "list";
        internal const string AcquireOperation = "acquire";
        internal const string StreamOperation = "stream";
        internal const int MaximumMessageBytes = 32 * 1024;

        // Frames are type + little-endian length + payload;
        // refusal precedes data and exactly one terminal frame ends output.
        internal const int FrameHeaderBytes = 5;
        internal const int MaximumDataBytes = 64 * 1024;
        internal const int MaximumOutcomeBytes = 256;
        internal const byte DataFrame = 1;
        internal const byte OutcomeFrame = 2;
        internal const byte EndFrame = 3;
        internal const byte ClosedFrame = 4;
        internal const byte AbortedFrame = 5;

        internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

        private const int TokenBytes = 32;
        private const int TokenLength = 43;

        internal static JsonSerializerOptions Options { get; } = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            MaxDepth = 4,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };

        internal static string PipeName(Guid instanceId) => $"XMAT.Replay.{instanceId:N}";

        internal static string DataPipeName(Guid instanceId) => $"XMAT.ReplayData.{instanceId:N}";

        // Route token is 32 random bytes encoded base64url without padding.
        internal static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));

        internal static bool IsToken(string value) =>
            value is { Length: TokenLength } &&
            value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

        // Broker stores only the token's SHA-256.
        internal static string TokenKey(string token) =>
            Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

        internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, Options);
            if (payload.Length > MaximumMessageBytes)
            {
                throw new ManagedReplayProtocolException("The route broker message is too large.");
            }

            byte[] message = new byte[sizeof(int) + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(message, payload.Length);
            payload.CopyTo(message, sizeof(int));
            await stream.WriteAsync(message, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
        {
            byte[] header = new byte[sizeof(int)];
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 1 or > MaximumMessageBytes)
            {
                throw new ManagedReplayProtocolException("The route broker message has an invalid length.");
            }

            byte[] payload = new byte[length];
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(payload, Options);
        }

        internal static byte[] Frame(byte type, ReadOnlySpan<byte> payload)
        {
            byte[] frame = new byte[FrameHeaderBytes + payload.Length];
            frame[0] = type;
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), payload.Length);
            payload.CopyTo(frame.AsSpan(FrameHeaderBytes));
            return frame;
        }

        internal static byte[] OutcomeFrameOf(ManagedReplayRefusal refusal) =>
            Frame(
                OutcomeFrame,
                JsonSerializer.SerializeToUtf8Bytes(
                    new ManagedReplayPipeOutcome(ManagedReplayRefusals.ToCode(refusal)), Options));
    }
}
