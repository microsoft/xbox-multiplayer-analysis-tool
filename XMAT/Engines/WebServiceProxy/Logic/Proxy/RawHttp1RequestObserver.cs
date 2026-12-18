// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace XMAT.WebServiceCapture.Proxy
{
    internal sealed record RawHttp1Header(string Name, string Value);

    internal enum RawHttp1RequestObservationFailure
    {
        None,
        Rejected,
        BufferBudgetExhausted,
        UnexpectedObserverFault,
    }

    internal sealed class RawHttp1RequestHead : IDisposable
    {
        private ProxyRequestBufferLease _retainedBuffer;

        internal RawHttp1RequestHead(
            long sequence,
            string method,
            string target,
            string version,
            IReadOnlyList<RawHttp1Header> headers,
            IReadOnlySet<string> connectionHeaderNames,
            bool upgradeCandidate,
            long? contentLength,
            ProxyRequestBufferLease retainedBuffer)
        {
            Sequence = sequence;
            Method = method;
            Target = target;
            Version = version;
            Headers = headers;
            ConnectionHeaderNames = connectionHeaderNames;
            UpgradeCandidate = upgradeCandidate;
            ContentLength = contentLength;
            _retainedBuffer = retainedBuffer;
        }

        internal long Sequence { get; }
        internal string Method { get; }
        internal string Target { get; }
        internal string Version { get; }
        internal IReadOnlyList<RawHttp1Header> Headers { get; }
        internal IReadOnlySet<string> ConnectionHeaderNames { get; }
        internal bool UpgradeCandidate { get; }
        internal long? ContentLength { get; }

        internal bool Matches(HttpRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            string rawTarget = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (!string.Equals(Method, request.Method, StringComparison.Ordinal) ||
                !string.Equals(Target, rawTarget, StringComparison.Ordinal) ||
                !string.Equals(Version, request.Protocol, StringComparison.Ordinal))
            {
                return false;
            }

            Dictionary<string, string> expected =
                Headers.Where(header =>
                        !header.Name.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                        !header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(header => header.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        group => group.Key,
                        group => string.Join(",", group.Select(header => header.Value)),
                        StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> actual =
                request.Headers.Where(header =>
                        !header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                        !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(
                        header => header.Key,
                        header => string.Join(
                            ",",
                            header.Value.Select(value => value?.Trim(' ', '\t') ?? string.Empty)),
                        StringComparer.OrdinalIgnoreCase);
            return TryGetContentLength(request.Headers, out long? actualContentLength) &&
                ContentLength == actualContentLength &&
                expected.Count == actual.Count &&
                expected.All(item =>
                    actual.TryGetValue(item.Key, out string value) &&
                    string.Equals(item.Value, value, StringComparison.Ordinal));
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _retainedBuffer, null)?.Dispose();
        }

        private static bool TryGetContentLength(IHeaderDictionary headers, out long? contentLength)
        {
            contentLength = null;
            if (!headers.TryGetValue("Content-Length", out Microsoft.Extensions.Primitives.StringValues values))
            {
                return true;
            }
            long? parsed = null;
            foreach (string value in values)
            {
                foreach (string item in value.Split(','))
                {
                    if (!long.TryParse(
                            item.Trim(),
                            NumberStyles.AllowLeadingSign,
                            CultureInfo.InvariantCulture,
                            out long current) ||
                        current < 0 ||
                        parsed.HasValue && parsed.Value != current)
                    {
                        return false;
                    }
                    parsed = current;
                }
            }
            contentLength = parsed;
            return true;
        }
    }

    internal sealed class RawHttp1RequestObservation : IDisposable
    {
        private readonly RawHttp1RequestParser _parser;
        private readonly Func<RawHttp1RequestObservationFailure> _failure;
        private readonly Action<RawHttp1RequestObservationFailure, int> _refused;
        private int _resolved;

        internal RawHttp1RequestObservation(
            RawHttp1RequestParser parser,
            RawHttp1RequestHead head,
            Func<RawHttp1RequestObservationFailure> failure,
            Action<RawHttp1RequestObservationFailure, int> refused)
        {
            _parser = parser;
            Head = head;
            _failure = failure ?? throw new ArgumentNullException(nameof(failure));
            _refused = refused ?? throw new ArgumentNullException(nameof(refused));
        }

        internal RawHttp1RequestHead Head { get; }
        internal IReadOnlySet<string> ConnectionHeaderNames => Head.ConnectionHeaderNames;
        internal RawHttp1RequestObservationFailure Failure => _failure();
        internal bool Failed => Failure != RawHttp1RequestObservationFailure.None;

        internal void ReportRefusal(int connectionId)
        {
            _refused(Failure, connectionId);
        }

        internal void AcceptUpgrade()
        {
            if (Interlocked.Exchange(ref _resolved, 1) == 0 && Head.UpgradeCandidate)
            {
                _parser.ResolveUpgrade(Head.Sequence, accepted: true);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _resolved, 1) == 0 && Head.UpgradeCandidate)
            {
                _parser.ResolveUpgrade(Head.Sequence, accepted: false);
            }
            Head.Dispose();
        }
    }

    internal sealed class RawHttp1RequestRegistry
    {
        private const string FailureDiagnostic =
            "The intercepted HTTP/1.1 wire stream was rejected " + "(interception.http1).";
        private const string UnexpectedFailureDiagnostic =
            "The intercepted HTTP/1.x observer failed " + "(interception.http1.observer).";

        private readonly ConcurrentDictionary<string, ObservedConnection> _connections = new(StringComparer.Ordinal);
        private readonly Action<int, string> _logFailure;
        private readonly ProxyRequestBufferBudget _bufferBudget;

        internal RawHttp1RequestRegistry(Action<int, string> logFailure, ProxyRequestBufferBudget bufferBudget = null)
        {
            _logFailure = logFailure ?? throw new ArgumentNullException(nameof(logFailure));
            _bufferBudget = bufferBudget;
        }

        internal RawHttp1RequestParser Register(
            string connectionId,
            ProxyRequestReadPolicy policy,
            int maximumHeadBytes = 0)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
            ArgumentNullException.ThrowIfNull(policy);
            int headBytes = maximumHeadBytes > 0 ? maximumHeadBytes : policy.MaxHeaderBytes;
            var connection =
                new ObservedConnection(
                    Math.Max(
                        1,
                        (int)Math.Min(
                            int.MaxValue,
                            (_bufferBudget?.MaximumBytes ?? policy.MaxAggregateBufferedBytes) / headBytes)));
            if (!_connections.TryAdd(connectionId, connection))
            {
                throw new InvalidOperationException("The HTTP/1.1 connection is already observed.");
            }
            RawHttp1RequestParser parser = null;
            parser =
                new RawHttp1RequestParser(
                    policy,
                    head =>
                    {
                        if (!connection.TryEnqueue(head))
                        {
                            head.Dispose();
                            Fail(connection, head.Sequence, RawHttp1RequestObservationFailure.Rejected);
                            parser.RequestStopAfterQueueOverflow(head.Sequence);
                        }
                    },
                    _ => Fail(connection, parser.FailureSequence, parser.Failure),
                    headBytes,
                    _bufferBudget,
                    unexpectedFault: _ => ReportUnexpected(connection));
            connection.Parser = parser;
            return parser;
        }

        internal void Unregister(string connectionId)
        {
            if (_connections.TryRemove(connectionId, out ObservedConnection connection))
            {
                while (connection.Heads.TryDequeue(out RawHttp1RequestHead head))
                {
                    head.Dispose();
                }
                connection.Parser?.Dispose();
            }
        }

        internal bool TryConsume(HttpContext context, out RawHttp1RequestObservation observation)
        {
            return TryConsume(context, connectionId: 0, out observation, out _);
        }

        internal bool TryConsume(
            HttpContext context,
            out RawHttp1RequestObservation observation,
            out RawHttp1RequestObservationFailure failure)
        {
            return TryConsume(context, connectionId: 0, out observation, out failure);
        }

        internal bool TryConsume(
            HttpContext context,
            int connectionId,
            out RawHttp1RequestObservation observation,
            out RawHttp1RequestObservationFailure failure)
        {
            ArgumentNullException.ThrowIfNull(context);
            observation = null;
            failure = RawHttp1RequestObservationFailure.None;
            if (!_connections.TryGetValue(context.Connection.Id, out ObservedConnection connection))
            {
                _logFailure(connectionId, FailureDiagnostic);
                failure = RawHttp1RequestObservationFailure.Rejected;
                return false;
            }
            long expected = Interlocked.Increment(ref connection.Consumed);
            if (!connection.Heads.TryDequeue(out RawHttp1RequestHead head))
            {
                Fail(connection, expected, RawHttp1RequestObservationFailure.Rejected);
                failure = connection.GetFailure(expected);
                ReportRefusal(connection, failure, connectionId);
                return false;
            }
            Interlocked.Decrement(ref connection.Pending);
            if (head.Sequence != expected)
            {
                head.Dispose();
                Fail(connection, Math.Min(head.Sequence, expected), RawHttp1RequestObservationFailure.Rejected);
                failure = connection.GetFailure(expected);
                ReportRefusal(connection, failure, connectionId);
                return false;
            }
            if (!head.Matches(context.Request))
            {
                head.Dispose();
                Fail(connection, head.Sequence, RawHttp1RequestObservationFailure.Rejected);
                failure = connection.GetFailure(head.Sequence);
                ReportRefusal(connection, failure, connectionId);
                return false;
            }
            observation =
                new RawHttp1RequestObservation(
                    connection.Parser,
                    head,
                    () => connection.GetFailure(head.Sequence),
                    (refusedFailure, connectionId) => ReportRefusal(connection, refusedFailure, connectionId));
            return true;
        }

        private void Fail(
            ObservedConnection connection,
            long? failureSequence,
            RawHttp1RequestObservationFailure failure)
        {
            long boundary = failureSequence ?? long.MinValue;
            connection.RecordFailure(boundary, failure);
            if (failure == RawHttp1RequestObservationFailure.UnexpectedObserverFault &&
                Interlocked.Exchange(ref connection.UnexpectedFailureLogged, 1) == 0)
            {
                _logFailure(0, UnexpectedFailureDiagnostic);
            }
        }

        private void ReportRefusal(
            ObservedConnection connection,
            RawHttp1RequestObservationFailure failure,
            int connectionId)
        {
            if (failure == RawHttp1RequestObservationFailure.Rejected &&
                Interlocked.Exchange(ref connection.ProtocolFailureLogged, 1) == 0)
            {
                _logFailure(connectionId, FailureDiagnostic);
            }
        }

        private void ReportUnexpected(ObservedConnection connection)
        {
            if (Interlocked.Exchange(ref connection.UnexpectedFailureLogged, 1) == 0)
            {
                _logFailure(0, UnexpectedFailureDiagnostic);
            }
        }

        private sealed class ObservedConnection(int maximumPending)
        {
            internal ConcurrentQueue<RawHttp1RequestHead> Heads { get; } = new();
            private readonly object _failureGate = new();
            internal RawHttp1RequestParser Parser { get; set; }
            internal long Consumed;
            private long _failureSequence = long.MaxValue;
            private RawHttp1RequestObservationFailure _failure;
            internal int ProtocolFailureLogged;
            internal int UnexpectedFailureLogged;
            internal int Pending;

            internal bool TryEnqueue(RawHttp1RequestHead head)
            {
                int pending = Interlocked.Increment(ref Pending);
                if (pending > maximumPending)
                {
                    Interlocked.Decrement(ref Pending);
                    return false;
                }
                Heads.Enqueue(head);
                return true;
            }

            internal RawHttp1RequestObservationFailure GetFailure(long sequence)
            {
                lock (_failureGate)
                {
                    return _failureSequence <= sequence ? _failure : RawHttp1RequestObservationFailure.None;
                }
            }

            internal void RecordFailure(long sequence, RawHttp1RequestObservationFailure failure)
            {
                lock (_failureGate)
                {
                    if (sequence < _failureSequence)
                    {
                        _failureSequence = sequence;
                        _failure = failure;
                    }
                }
            }
        }
    }

    internal sealed class RawHttp1RequestParser : IDisposable
    {
        private const int InitialBufferBytes = 256;

        [TestSeam]
        internal static Func<int, byte[]> BufferAllocatorOverride { get; set; }

        private enum ParseState
        {
            Head,
            ContentLengthBody,
            ChunkSize,
            ChunkData,
            ChunkTerminator,
            Trailers,
            UpgradePending,
            Stopped,
            Failed,
        }

        private readonly ProxyRequestReadPolicy _policy;
        private readonly Action<RawHttp1RequestHead> _observed;
        private readonly Action<string> _failed;
        private readonly Action<string> _unexpectedFault;
        private readonly ProxyRequestBufferBudget _bufferBudget;
        private readonly ProxyRequestBufferLease _parserBuffer;
        private readonly int _maximumHeadBytes;
        private readonly int _maximumLineBytes;
        private readonly object _gate = new();
        private byte[] _head;
        private byte[] _line;
        private byte[] _upgradePending;
        private ParseState _state;
        private int _headLength;
        private int _headLineStart;
        private int _lineLength;
        private int _terminatorBytes;
        private int _trailerBytes;
        private int _trailerFields;
        private int _upgradePendingLength;
        private long _bodyRemaining;
        private long _chunkRemaining;
        private long _sequence;
        private long _upgradeSequence;
        private bool _chunkExtension;
        private bool _chunkSawCr;
        private RawHttp1RequestObservationFailure _pendingUpgradeFailure;
        private string _pendingUpgradeFailureReason;
        private long _stopAfterSequence = long.MaxValue;

        internal RawHttp1RequestParser(
            ProxyRequestReadPolicy policy,
            Action<RawHttp1RequestHead> observed,
            Action<string> failed,
            int maximumHeadBytes = 0,
            ProxyRequestBufferBudget bufferBudget = null,
            Action<string> unexpectedFault = null)
        {
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _policy.Validate();
            _observed = observed ?? throw new ArgumentNullException(nameof(observed));
            _failed = failed ?? throw new ArgumentNullException(nameof(failed));
            _unexpectedFault = unexpectedFault ?? _failed;
            _maximumHeadBytes = maximumHeadBytes > 0 ? maximumHeadBytes : _policy.MaxHeaderBytes;
            _maximumLineBytes = Math.Max(_policy.MaxChunkLineBytes, _policy.MaxTrailerBytes);
            _bufferBudget = bufferBudget ?? new ProxyRequestBufferBudget(policy);
            _parserBuffer = _bufferBudget.CreateLease();
        }

        internal long? FailureSequence { get; private set; }
        internal RawHttp1RequestObservationFailure Failure { get; private set; }

        internal bool Observe(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                return Process(bytes);
            }
        }

        internal void ResolveUpgrade(long sequence, bool accepted)
        {
            lock (_gate)
            {
                if (_state != ParseState.UpgradePending || sequence != _upgradeSequence)
                {
                    return;
                }
                if (accepted)
                {
                    _pendingUpgradeFailure = RawHttp1RequestObservationFailure.None;
                    _pendingUpgradeFailureReason = null;
                    ClearBuffers();
                    _state = ParseState.Stopped;
                    return;
                }

                if (_pendingUpgradeFailure != RawHttp1RequestObservationFailure.None)
                {
                    RawHttp1RequestObservationFailure failure = _pendingUpgradeFailure;
                    string reason = _pendingUpgradeFailureReason;
                    _pendingUpgradeFailure = RawHttp1RequestObservationFailure.None;
                    _pendingUpgradeFailureReason = null;
                    _ = Fail(reason, _upgradeSequence == long.MaxValue ? null : _upgradeSequence + 1, failure);
                    return;
                }

                int pendingLength = _upgradePendingLength;
                _upgradePendingLength = 0;
                _state = ParseState.Head;
                if (pendingLength != 0)
                {
                    _ = Process(_upgradePending.AsSpan(0, pendingLength));
                }
                int retainedLength = _state == ParseState.UpgradePending ? _upgradePendingLength : 0;
                if (_upgradePending != null && pendingLength > retainedLength)
                {
                    Array.Clear(_upgradePending, retainedLength, pendingLength - retainedLength);
                }
            }
        }

        internal bool Complete()
        {
            lock (_gate)
            {
                return _state is ParseState.Stopped or ParseState.UpgradePending ||
                    (_state == ParseState.Head && _headLength == 0) ||
                    Fail("incomplete-message");
            }
        }

        internal void ReportUnexpectedFault(string reason)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            lock (_gate)
            {
                if (_state is ParseState.Stopped or ParseState.Failed)
                {
                    _unexpectedFault(reason);
                    return;
                }
                _ = Fail(reason, null, RawHttp1RequestObservationFailure.UnexpectedObserverFault);
            }
        }

        internal void RequestStopAfterQueueOverflow(long sequence)
        {
            while (true)
            {
                long current = Interlocked.Read(ref _stopAfterSequence);
                if (sequence >= current ||
                    Interlocked.CompareExchange(ref _stopAfterSequence, sequence, current) == current)
                {
                    return;
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                ClearBuffers();
                _state = ParseState.Stopped;
            }
        }

        private bool Process(ReadOnlySpan<byte> bytes)
        {
            if (_state == ParseState.Failed)
            {
                return false;
            }
            if (_state == ParseState.Stopped)
            {
                return true;
            }

            var offset = 0;
            while (offset < bytes.Length)
            {
                if (_state == ParseState.UpgradePending)
                {
                    if (_pendingUpgradeFailure != RawHttp1RequestObservationFailure.None)
                    {
                        return false;
                    }
                    int appendLength = bytes.Length - offset;
                    if (appendLength > _maximumHeadBytes - _upgradePendingLength)
                    {
                        DeferUpgradeFailure("upgrade-pending", RawHttp1RequestObservationFailure.Rejected);
                        return false;
                    }
                    if (!EnsureUpgradeBuffer(_upgradePendingLength + appendLength))
                    {
                        return false;
                    }
                    bytes[offset..].CopyTo(_upgradePending.AsSpan(_upgradePendingLength));
                    _upgradePendingLength += appendLength;
                    return true;
                }

                switch (_state)
                {
                    case ParseState.Head:
                        if (!AppendHead(bytes[offset++]))
                        {
                            return false;
                        }
                        break;

                    case ParseState.ContentLengthBody:
                        int bodyBytes = (int)Math.Min(_bodyRemaining, bytes.Length - offset);
                        _bodyRemaining -= bodyBytes;
                        offset += bodyBytes;
                        if (_bodyRemaining == 0)
                        {
                            _state = ParseState.Head;
                        }
                        break;

                    case ParseState.ChunkSize:
                        if (!AppendChunkSize(bytes[offset++]))
                        {
                            return false;
                        }
                        break;

                    case ParseState.ChunkData:
                        int chunkBytes = (int)Math.Min(_chunkRemaining, bytes.Length - offset);
                        _chunkRemaining -= chunkBytes;
                        offset += chunkBytes;
                        if (_chunkRemaining == 0)
                        {
                            _state = ParseState.ChunkTerminator;
                            _terminatorBytes = 0;
                        }
                        break;

                    case ParseState.ChunkTerminator:
                        byte expected = _terminatorBytes == 0 ? (byte)'\r' : (byte)'\n';
                        if (bytes[offset++] != expected)
                        {
                            return Fail("chunk-terminator");
                        }
                        _terminatorBytes++;
                        if (_terminatorBytes == 2)
                        {
                            _state = ParseState.ChunkSize;
                            _lineLength = 0;
                        }
                        break;

                    case ParseState.Trailers:
                        _trailerBytes++;
                        if (_trailerBytes > _policy.MaxTrailerBytes)
                        {
                            return Fail("trailers-too-large");
                        }
                        if (!AppendLine(
                                bytes[offset++],
                                _policy.MaxTrailerBytes,
                                allowBareLf: true,
                                out bool trailerComplete))
                        {
                            return false;
                        }
                        if (trailerComplete && !CompleteTrailer())
                        {
                            return false;
                        }
                        break;
                }
            }
            return true;
        }

        private bool AppendHead(byte value)
        {
            if (_headLength == 0 && value is ((byte)'\r' or (byte)'\n'))
            {
                return true;
            }
            if (_headLength >= _maximumHeadBytes)
            {
                return Fail("head-too-large");
            }
            if (!EnsureHeadBuffer(_headLength + 1))
            {
                return false;
            }
            _head[_headLength++] = value;
            if (_headLength >= 2 && _head[_headLength - 2] == '\r' && value != '\n')
            {
                return Fail("bare-cr");
            }
            if (value != '\n')
            {
                return _headLength < _maximumHeadBytes || Fail("head-too-large");
            }
            int lineEnd = _headLength - 1;
            if (lineEnd > _headLineStart && _head[lineEnd - 1] == '\r')
            {
                lineEnd--;
            }
            int lineLength = lineEnd - _headLineStart;
            _headLineStart = _headLength;
            if (lineLength != 0)
            {
                return true;
            }
            if (_headLineStart == _headLength && _headLength <= 2)
            {
                Array.Clear(_head, 0, _headLength);
                _headLength = 0;
                _headLineStart = 0;
                return true;
            }
            return CompleteHead();
        }

        private bool CompleteHead()
        {
            string text = Encoding.UTF8.GetString(_head, 0, _headLength);
            Array.Clear(_head, 0, _headLength);
            _headLength = 0;
            _headLineStart = 0;
            string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
            string[] lines = normalized.Split('\n', StringSplitOptions.None);
            if (lines.Length == 0 || lines.Length - 1 > _policy.MaxHeaderFields ||
                !TryParseRequestLine(lines[0], out string method, out string target, out string version))
            {
                return Fail("malformed-head");
            }

            var headers = new List<RawHttp1Header>(lines.Length - 1);
            for (var index = 1; index < lines.Length; index++)
            {
                int separator = lines[index].IndexOf(':');
                if (separator <= 0 || !IsHeaderName(lines[index].AsSpan(0, separator)))
                {
                    return Fail("malformed-header");
                }
                headers.Add(
                    new RawHttp1Header(lines[index][..separator], lines[index][(separator + 1)..].Trim(' ', '\t')));
            }

            HashSet<string> connectionNames =
                ProxyHeaderUtilities.ParseConnectionTokens(
                    headers.Where(header => header.Name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                        .Select(header => header.Value));
            bool upgrade =
                connectionNames.Contains("upgrade") &&
                headers.Any(header =>
                    header.Name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) && header.Value.Length != 0);
            if (!TryGetFraming(headers, out bool chunked, out long contentLength))
            {
                return false;
            }
            upgrade = upgrade && !chunked && contentLength == 0;

            long retainedBytes;
            try
            {
                retainedBytes =
                    checked((long)text.Length * sizeof(char) + (headers.Count + connectionNames.Count + 1L) * 64L);
            }
            catch (OverflowException)
            {
                return Fail("retained-head-overflow");
            }
            if (!_bufferBudget.TryReserve(retainedBytes, out ProxyRequestBufferLease retainedBuffer))
            {
                return Fail("buffer-budget", RawHttp1RequestObservationFailure.BufferBudgetExhausted);
            }

            long sequence;
            try
            {
                sequence = checked(_sequence + 1);
                _sequence = sequence;
            }
            catch (OverflowException)
            {
                retainedBuffer.Dispose();
                return Fail("request-sequence-overflow");
            }
            var head =
                new RawHttp1RequestHead(
                    sequence,
                    method,
                    target,
                    version,
                    headers,
                    connectionNames,
                    upgrade,
                    headers.Any(header => header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        ? contentLength
                        : null,
                    retainedBuffer);
            try
            {
                _observed(head);
            }
            catch
            {
                head.Dispose();
                throw;
            }
            if (Interlocked.Read(ref _stopAfterSequence) <= sequence)
            {
                FailureSequence = sequence;
                Failure = RawHttp1RequestObservationFailure.Rejected;
                _state = ParseState.Failed;
                ClearBuffers();
                return false;
            }
            ResetBody();
            if (upgrade)
            {
                _upgradeSequence = sequence;
                _state = ParseState.UpgradePending;
            }
            else if (chunked)
            {
                _state = ParseState.ChunkSize;
            }
            else if (contentLength != 0)
            {
                _bodyRemaining = contentLength;
                _state = ParseState.ContentLengthBody;
            }
            else
            {
                _state = ParseState.Head;
            }
            return true;
        }

        private bool TryGetFraming(IReadOnlyList<RawHttp1Header> headers, out bool chunked, out long contentLength)
        {
            chunked = false;
            contentLength = 0;
            string[] transferCodings =
                ProxyHeaderUtilities.SplitListTokens(
                    headers.Where(header => header.Name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                        .Select(header => header.Value))
                    .ToArray();
            string[] lengths =
                headers.Where(header => header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(header => header.Value.Split(','))
                    .Select(value => value.Trim())
                    .ToArray();
            if (transferCodings.Length != 0 && lengths.Length != 0)
            {
                return Fail("ambiguous-framing");
            }
            if (transferCodings.Length != 0)
            {
                if (!transferCodings[^1].Equals("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    return Fail("unsupported-framing");
                }
                chunked = true;
                return true;
            }
            if (lengths.Length == 0)
            {
                return true;
            }
            if (!long.TryParse(
                    lengths[0],
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out long firstLength) ||
                firstLength < 0 ||
                lengths.Any(value =>
                    !long.TryParse(
                        value,
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture,
                        out long current) ||
                    current != firstLength))
            {
                return Fail("invalid-content-length");
            }
            contentLength = firstLength;
            return true;
        }

        private bool AppendLine(byte value, int maximum, bool allowBareLf, out bool complete)
        {
            complete = false;
            if (_lineLength >= maximum)
            {
                return Fail("line-too-large");
            }
            if (!EnsureLineBuffer(_lineLength + 1))
            {
                return false;
            }
            _line[_lineLength++] = value;
            if (allowBareLf)
            {
                if (_lineLength >= 2 && _line[_lineLength - 2] == '\r' && value != '\n')
                {
                    return Fail("bare-cr");
                }
                complete = value == '\n';
                return true;
            }
            complete = _lineLength >= 2 && _line[_lineLength - 2] == '\r' && _line[_lineLength - 1] == '\n';
            return true;
        }

        private bool AppendChunkSize(byte value)
        {
            if (_chunkSawCr)
            {
                if (value != '\n')
                {
                    return Fail("chunk-size-terminator");
                }
                _chunkSawCr = false;
                return CompleteChunkSize();
            }
            if (value == '\r')
            {
                _chunkSawCr = true;
                return true;
            }
            if (value == '\n')
            {
                return Fail("chunk-size-terminator");
            }
            if (_chunkExtension)
            {
                return true;
            }
            if (value == ';')
            {
                _chunkExtension = true;
                return true;
            }
            if (_lineLength >= _policy.MaxChunkLineBytes)
            {
                return Fail("line-too-large");
            }
            if (!EnsureLineBuffer(_lineLength + 1))
            {
                return false;
            }
            _line[_lineLength++] = value;
            return true;
        }

        private bool CompleteChunkSize()
        {
            string line = Encoding.ASCII.GetString(_line ?? Array.Empty<byte>(), 0, _lineLength);
            if (_line != null)
            {
                Array.Clear(_line, 0, _lineLength);
            }
            _lineLength = 0;
            _chunkExtension = false;
            _chunkSawCr = false;
            string sizeText = line.Trim();
            if (!long.TryParse(sizeText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long size) ||
                    size < 0)
            {
                return Fail("invalid-chunk");
            }
            if (size == 0)
            {
                _state = ParseState.Trailers;
                _trailerBytes = 0;
                _trailerFields = 0;
                return true;
            }
            _chunkRemaining = size;
            _state = ParseState.ChunkData;
            return true;
        }

        private bool CompleteTrailer()
        {
            int length = _lineLength - 1;
            if (length > 0 && _line[length - 1] == '\r')
            {
                length--;
            }
            if (length == 0)
            {
                Array.Clear(_line, 0, _lineLength);
                _lineLength = 0;
                _state = ParseState.Head;
                ResetBody();
                return true;
            }
            string line = Encoding.Latin1.GetString(_line, 0, length);
            Array.Clear(_line, 0, _lineLength);
            _lineLength = 0;
            int separator = line.IndexOf(':');
            if (++_trailerFields > _policy.MaxTrailerFields || separator <= 0 ||
                !IsHeaderName(line.AsSpan(0, separator)))
            {
                return Fail("invalid-trailer");
            }
            return true;
        }

        private void ResetBody()
        {
            _bodyRemaining = 0;
            _chunkRemaining = 0;
            _lineLength = 0;
            _terminatorBytes = 0;
            _trailerBytes = 0;
            _trailerFields = 0;
            _chunkExtension = false;
            _chunkSawCr = false;
        }

        private bool Fail(string reason)
        {
            return Fail(reason, RawHttp1RequestObservationFailure.Rejected);
        }

        private bool Fail(string reason, RawHttp1RequestObservationFailure failure)
        {
            long? failureSequence =
                _state == ParseState.Head
                    ? _sequence == long.MaxValue ? null : _sequence + 1
                    : _sequence == 0 ? null : _sequence;
            return Fail(reason, failureSequence, failure);
        }

        private bool Fail(string reason, long? failureSequence)
        {
            return Fail(reason, failureSequence, RawHttp1RequestObservationFailure.Rejected);
        }

        private bool Fail(string reason, long? failureSequence, RawHttp1RequestObservationFailure failure)
        {
            if (_state != ParseState.Failed)
            {
                FailureSequence = failureSequence;
                Failure = failure;
                _state = ParseState.Failed;
                ClearBuffers();
                _failed(reason);
            }
            return false;
        }

        private static bool TryParseRequestLine(string line, out string method, out string target, out string version)
        {
            method = null;
            target = null;
            version = null;
            int first = line.IndexOf(' ');
            int targetEnd = first < 0 ? -1 : line.IndexOf(' ', first + 1);
            int versionStart = targetEnd;
            while (versionStart >= 0 && versionStart < line.Length && line[versionStart] == ' ')
            {
                versionStart++;
            }
            if (first <= 0 || targetEnd <= first + 1 || versionStart >= line.Length ||
                line.IndexOf(' ', versionStart) >= 0)
            {
                return false;
            }
            method = line[..first];
            target = line[(first + 1)..targetEnd];
            version = line[versionStart..];
            return version is "HTTP/1.0" or "HTTP/1.1";
        }

        private void ClearBuffers()
        {
            ReturnBuffer(ref _head);
            ReturnBuffer(ref _line);
            ReturnBuffer(ref _upgradePending);
            _parserBuffer.Dispose();
            _headLength = 0;
            _headLineStart = 0;
            _lineLength = 0;
            _upgradePendingLength = 0;
            _pendingUpgradeFailure = RawHttp1RequestObservationFailure.None;
            _pendingUpgradeFailureReason = null;
        }

        private bool EnsureHeadBuffer(int requiredLength) => EnsureBuffer(ref _head, requiredLength, _maximumHeadBytes);

        private bool EnsureLineBuffer(int requiredLength) => EnsureBuffer(ref _line, requiredLength, _maximumLineBytes);

        private bool EnsureUpgradeBuffer(int requiredLength) =>
            EnsureBuffer(ref _upgradePending, requiredLength, _maximumHeadBytes, deferUpgradeFailure: true);

        private bool EnsureBuffer(
            ref byte[] buffer,
            int requiredLength,
            int maximumLength,
            bool deferUpgradeFailure = false)
        {
            if (buffer?.Length >= requiredLength)
            {
                return true;
            }
            if (requiredLength > maximumLength)
            {
                if (deferUpgradeFailure)
                {
                    DeferUpgradeFailure("buffer-limit", RawHttp1RequestObservationFailure.Rejected);
                    return false;
                }
                return Fail("buffer-limit");
            }

            int newLength = buffer?.Length ?? Math.Min(InitialBufferBytes, maximumLength);
            while (newLength < requiredLength)
            {
                newLength = newLength > maximumLength / 2 ? maximumLength : newLength * 2;
            }
            if (!_parserBuffer.TryGrow(newLength))
            {
                if (deferUpgradeFailure)
                {
                    DeferUpgradeFailure("buffer-budget", RawHttp1RequestObservationFailure.BufferBudgetExhausted);
                    return false;
                }
                return Fail("buffer-budget", RawHttp1RequestObservationFailure.BufferBudgetExhausted);
            }
            byte[] replacement;
            try
            {
                replacement = BufferAllocatorOverride?.Invoke(newLength) ?? new byte[newLength];
            }
            catch (OutOfMemoryException)
            {
                _parserBuffer.Shrink(newLength);
                throw;
            }
            byte[] previous = buffer;
            int previousLength = 0;
            if (previous != null)
            {
                previous.AsSpan().CopyTo(replacement);
                previousLength = previous.Length;
                Array.Clear(previous);
            }
            buffer = replacement;
            if (previousLength != 0)
            {
                _parserBuffer.Shrink(previousLength);
            }
            return true;
        }

        private void DeferUpgradeFailure(string reason, RawHttp1RequestObservationFailure failure)
        {
            if (_pendingUpgradeFailure == RawHttp1RequestObservationFailure.None)
            {
                _pendingUpgradeFailure = failure;
                _pendingUpgradeFailureReason = reason;
                ReleaseBuffer(ref _upgradePending);
                _upgradePendingLength = 0;
            }
        }

        private void ReleaseBuffer(ref byte[] buffer)
        {
            byte[] allocated = buffer;
            buffer = null;
            if (allocated == null)
            {
                return;
            }
            Array.Clear(allocated);
            _parserBuffer.Shrink(allocated.Length);
        }

        private static void ReturnBuffer(ref byte[] buffer)
        {
            byte[] allocated = buffer;
            buffer = null;
            if (allocated != null)
            {
                Array.Clear(allocated);
            }
        }

        private static bool IsHeaderName(ReadOnlySpan<char> name)
        {
            if (name.IsEmpty)
            {
                return false;
            }
            foreach (char character in name)
            {
                if (character is '\0' or '\t' or ' ' or ':' or '\r' or '\n' || character > '\u007f')
                {
                    return false;
                }
            }
            return true;
        }
    }

    internal static class RawHttp1ConnectionMiddleware
    {
        private enum PumpTermination
        {
            Completed,
            StopCancellation,
            SourceTeardown,
            UnexpectedFault,
            FatalFault,
        }

        private sealed class PumpState
        {
            internal PumpTermination Termination { get; set; }
            internal PumpTermination ExpectedTermination { get; set; }
            internal Exception ExpectedFailure { get; set; }
            internal Exception Failure { get; set; }
            internal long FailureOrder { get; set; }
        }

        private sealed class FailureAccumulator
        {
            private Exception _fatal;
            private long _fatalOrder = long.MaxValue;
            private Exception _nonFatal;
            private long _nonFatalOrder = long.MaxValue;

            internal void Capture(Exception exception, long order)
            {
                if (exception == null)
                {
                    return;
                }
                if (ExceptionUtilities.IsFatal(exception))
                {
                    if (order < _fatalOrder)
                    {
                        _fatal = exception;
                        _fatalOrder = order;
                    }
                }
                else if (order < _nonFatalOrder)
                {
                    _nonFatal = exception;
                    _nonFatalOrder = order;
                }
            }

            internal Exception Failure => _fatal ?? _nonFatal;
        }

        private static long _failureOrder;

        private static long NextFailureOrder() => Interlocked.Increment(ref _failureOrder);

        private static bool ContainsFailure(Exception candidate, Exception expected)
        {
            if (candidate == null || expected == null)
            {
                return false;
            }
            if (ReferenceEquals(candidate, expected))
            {
                return true;
            }
            if (candidate is AggregateException aggregate)
            {
                return aggregate.InnerExceptions.Count != 0 &&
                    aggregate.InnerExceptions.All(inner => ContainsFailure(inner, expected));
            }
            return ContainsFailure(candidate.InnerException, expected);
        }

        private static void ConsiderFailure(
            ref Exception failure,
            ref long failureOrder,
            Exception candidate,
            long candidateOrder)
        {
            if (failure == null || !ExceptionUtilities.IsFatal(failure) && ExceptionUtilities.IsFatal(candidate))
            {
                failure = candidate;
                failureOrder = candidateOrder;
            }
        }

        private static void ReportUnexpectedFaultGuarded(
            RawHttp1RequestParser parser,
            string reason,
            ref Exception failure,
            ref long failureOrder,
            ref PumpTermination termination)
        {
            try
            {
                parser.ReportUnexpectedFault(reason);
            }
            catch (Exception exception)
            {
                ConsiderFailure(ref failure, ref failureOrder, exception, NextFailureOrder());
                termination =
                    ExceptionUtilities.IsFatal(failure) ? PumpTermination.FatalFault : PumpTermination.UnexpectedFault;
            }
        }

        internal static IConnectionBuilder UseRawHttp1Observation(
            this IConnectionBuilder builder,
            RawHttp1RequestRegistry registry,
            ProxyRequestReadPolicy policy,
            int maximumHeadBytes,
            bool tls)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(registry);
            ArgumentNullException.ThrowIfNull(policy);
            return builder.Use(next => context => RunAsync(context, next, registry, policy, maximumHeadBytes, tls));
        }

        internal static async Task RunAsync(
            ConnectionContext context,
            ConnectionDelegate next,
            RawHttp1RequestRegistry registry,
            ProxyRequestReadPolicy policy,
            int maximumHeadBytes,
            bool tls)
        {
            ITlsApplicationProtocolFeature protocol = context.Features.Get<ITlsApplicationProtocolFeature>();
            if (tls && protocol != null &&
                protocol.ApplicationProtocol.Span.SequenceEqual(SslApplicationProtocol.Http2.Protocol.Span))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            RawHttp1RequestParser parser = registry.Register(context.ConnectionId, policy, maximumHeadBytes);
            IDuplexPipe original = context.Transport;
            long pauseThreshold = Math.Max((long)policy.MaxHeaderBytes * 2, 64L * 1024);
            var observed =
                new Pipe(
                    new PipeOptions(
                        pauseWriterThreshold: pauseThreshold,
                        resumeWriterThreshold: pauseThreshold / 2,
                        useSynchronizationContext: false));
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.ConnectionClosed);
            var pumpState = new PumpState();
            Task pump = PumpAsync(original.Input, observed.Writer, parser, pumpState, stopping.Token);
            context.Transport = new ObservedPipe(observed.Reader, original.Output);
            Exception executionFailure = null;
            long executionFailureOrder = 0;
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                executionFailure = exception;
                executionFailureOrder = NextFailureOrder();
            }
            var failures = new FailureAccumulator();
            try
            {
                await stopping.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failures.Capture(exception, NextFailureOrder());
            }
            try
            {
                original.Input.CancelPendingRead();
            }
            catch (Exception exception)
            {
                failures.Capture(exception, NextFailureOrder());
            }
            Exception pumpObservedFailure = null;
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                pumpObservedFailure = exception;
            }

            bool suppressExecution =
                executionFailure != null && !ExceptionUtilities.IsFatal(executionFailure) &&
                (pumpState.ExpectedTermination == PumpTermination.SourceTeardown &&
                 ContainsFailure(executionFailure, pumpState.ExpectedFailure) ||
                 pumpState.ExpectedTermination == PumpTermination.StopCancellation &&
                 executionFailure is OperationCanceledException);
            if (!suppressExecution)
            {
                failures.Capture(executionFailure, executionFailureOrder);
            }
            if (pumpState.Termination is PumpTermination.UnexpectedFault or PumpTermination.FatalFault)
            {
                failures.Capture(pumpState.Failure, pumpState.FailureOrder);
            }
            else if (pumpObservedFailure != null && pumpState.Termination == PumpTermination.Completed)
            {
                failures.Capture(pumpObservedFailure, NextFailureOrder());
            }
            try
            {
                context.Transport = original;
            }
            catch (Exception exception)
            {
                failures.Capture(exception, NextFailureOrder());
            }
            try
            {
                registry.Unregister(context.ConnectionId);
            }
            catch (Exception exception)
            {
                failures.Capture(exception, NextFailureOrder());
            }
            try
            {
                await observed.Reader.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (ExceptionUtilities.IsFatal(exception) ||
                    pumpState.ExpectedTermination is not (
                        PumpTermination.SourceTeardown or
                        PumpTermination.StopCancellation))
                {
                    failures.Capture(exception, NextFailureOrder());
                }
            }
            if (failures.Failure != null)
            {
                ExceptionDispatchInfo.Capture(failures.Failure).Throw();
            }
        }

        internal static Task PumpAsync(
            PipeReader source,
            PipeWriter destination,
            RawHttp1RequestParser parser,
            CancellationToken cancellationToken) =>
            PumpAsync(source, destination, parser, new PumpState(), cancellationToken);

        private static async Task PumpAsync(
            PipeReader source,
            PipeWriter destination,
            RawHttp1RequestParser parser,
            PumpState state,
            CancellationToken cancellationToken)
        {
            Exception failure = null;
            long failureOrder = 0;
            PumpTermination termination = PumpTermination.Completed;
            PumpTermination expectedTermination = PumpTermination.Completed;
            Exception expectedFailure = null;
            bool sourceTransportFailure = false;
            try
            {
                while (true)
                {
                    ReadResult result;
                    try
                    {
                        result = await source.ReadAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (
                        !ExceptionUtilities.IsFatal(exception) && IsSourceTransportFailure(exception))
                    {
                        failure = exception;
                        sourceTransportFailure = true;
                        throw;
                    }
                    ReadOnlySequence<byte> buffer = result.Buffer;
                    if (result.IsCanceled)
                    {
                        termination = PumpTermination.StopCancellation;
                        expectedTermination = termination;
                        source.AdvanceTo(buffer.End, buffer.End);
                        break;
                    }
                    foreach (ReadOnlyMemory<byte> segment in buffer)
                    {
                        _ = parser.Observe(segment.Span);
                    }
                    if (result.IsCompleted)
                    {
                        _ = parser.Complete();
                    }
                    foreach (ReadOnlyMemory<byte> segment in buffer)
                    {
                        segment.Span.CopyTo(destination.GetSpan(segment.Length));
                        destination.Advance(segment.Length);
                    }
                    source.AdvanceTo(buffer.End);
                    FlushResult flushed = await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                    if (result.IsCompleted || flushed.IsCompleted || flushed.IsCanceled)
                    {
                        if (flushed.IsCanceled)
                        {
                            termination = PumpTermination.StopCancellation;
                            expectedTermination = termination;
                        }
                        break;
                    }
                }
            }
            catch (OperationCanceledException exception) when (
                cancellationToken.IsCancellationRequested && !ExceptionUtilities.IsFatal(exception))
            {
                failure = exception;
                failureOrder = NextFailureOrder();
                termination = PumpTermination.StopCancellation;
                expectedTermination = termination;
                expectedFailure = exception;
            }
            catch (Exception exception) when (sourceTransportFailure)
            {
                failure = exception;
                failureOrder = NextFailureOrder();
                termination = PumpTermination.SourceTeardown;
                expectedTermination = termination;
                expectedFailure = exception;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                failure = exception;
                failureOrder = NextFailureOrder();
                termination = PumpTermination.UnexpectedFault;
                ReportUnexpectedFaultGuarded(parser, "pump-failure", ref failure, ref failureOrder, ref termination);
            }
            catch (Exception exception) when (ExceptionUtilities.IsFatal(exception))
            {
                failure = exception;
                failureOrder = NextFailureOrder();
                termination = PumpTermination.FatalFault;
            }
            Exception completionFailure = null;
            try
            {
                await destination.CompleteAsync(failure).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                completionFailure = exception;
                long completionOrder = NextFailureOrder();
                if (!ReferenceEquals(exception, failure))
                {
                    if (ReferenceEquals(failure, expectedFailure) && !ExceptionUtilities.IsFatal(exception))
                    {
                        failure = exception;
                        failureOrder = completionOrder;
                    }
                    else
                    {
                        ConsiderFailure(ref failure, ref failureOrder, exception, completionOrder);
                    }
                    termination =
                        ExceptionUtilities.IsFatal(failure)
                            ? PumpTermination.FatalFault
                            : PumpTermination.UnexpectedFault;
                    if (!ExceptionUtilities.IsFatal(exception))
                    {
                        ReportUnexpectedFaultGuarded(
                            parser,
                            "destination-completion",
                            ref failure,
                            ref failureOrder,
                            ref termination);
                    }
                }
            }
            if (completionFailure != null)
            {
                try
                {
                    destination.Complete(failure);
                }
                catch (Exception exception)
                {
                    long fallbackOrder = NextFailureOrder();
                    if (!ReferenceEquals(exception, failure))
                    {
                        if (ReferenceEquals(failure, expectedFailure) && !ExceptionUtilities.IsFatal(exception))
                        {
                            failure = exception;
                            failureOrder = fallbackOrder;
                        }
                        else
                        {
                            ConsiderFailure(ref failure, ref failureOrder, exception, fallbackOrder);
                        }
                        termination =
                            ExceptionUtilities.IsFatal(failure)
                                ? PumpTermination.FatalFault
                                : PumpTermination.UnexpectedFault;
                        if (!ExceptionUtilities.IsFatal(exception))
                        {
                            ReportUnexpectedFaultGuarded(
                                parser,
                                "destination-completion",
                                ref failure,
                                ref failureOrder,
                                ref termination);
                        }
                    }
                }
            }
            state.Termination = termination;
            state.ExpectedTermination = expectedTermination;
            state.ExpectedFailure = expectedFailure;
            state.Failure = failure;
            state.FailureOrder = failureOrder;
            if (failure != null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }

        private static bool IsSourceTransportFailure(Exception exception)
        {
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (current is IOException or SocketException or ConnectionAbortedException or ObjectDisposedException)
                {
                    return true;
                }
            }
            return false;
        }

        private sealed class ObservedPipe(PipeReader input, PipeWriter output) : IDuplexPipe
        {
            public PipeReader Input { get; } = input;
            public PipeWriter Output { get; } = output;
        }
    }
}
