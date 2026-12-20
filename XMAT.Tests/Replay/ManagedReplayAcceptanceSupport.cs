// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Replay;
using XMAT.Scripting;
using XMAT.SharedInterfaces;
using XMAT.Tests.Fixtures;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    // Additions to the gate helpers: armed pausing captures, sends held in a phase, a row's stored fields and broker
    // frames. Nothing reaches the network.
    internal static class AcceptanceCapture
    {
        // Long enough that no send that a test holds in a phase times out before the test ends the phase.
        internal static readonly TimeSpan SendTimeout = TimeSpan.FromMinutes(2);

        // A capture script compiles in process, which a slow runner with coverage takes long to do the first time.
        private static readonly TimeSpan CompileBudget = TimeSpan.FromMinutes(2);

        // Armed, on 127.0.0.1 only, pausing URL at STAGE; its proxy reaches servers through UPSTREAM's handlers.
        internal static async Task<LiveProxyCapture> StartPausingAsync(
            X509Certificate2 certificate, Func<HttpMessageHandler> upstream, string url, BreakpointStage stage)
        {
            return await StartPausingAsync(
                certificate,
                upstream,
                new BreakpointConfiguration(
                    LocalTestCapture: true,
                    PauseEnabled: true,
                    Target: BreakpointTarget.Create(url, stage, nameof(url))));
        }

        internal static Task<LiveProxyCapture> StartPausingAsync(
            X509Certificate2 certificate,
            Func<HttpMessageHandler> upstream,
            BreakpointPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            return StartPausingAsync(
                certificate,
                upstream,
                new BreakpointConfiguration(
                    LocalTestCapture: true,
                    PauseEnabled: true,
                    Target: null,
                    Plan: plan));
        }

        private static async Task<LiveProxyCapture> StartPausingAsync(
            X509Certificate2 certificate,
            Func<HttpMessageHandler> upstream,
            BreakpointConfiguration configuration)
        {
            LiveProxyCapture capture = LiveProxyCapture.Create(certificate, upstream);
            try
            {
                capture.Controller.ApplyBreakpointConfiguration(configuration);
                await capture.StartBreakpointProxyAsync();
                return capture;
            }
            catch
            {
                await capture.DisposeAsync();
                throw;
            }
        }

        internal static async Task<BreakpointOperatorView> PausesAsync(
            LiveProxyCapture capture, Func<BreakpointOperatorView, bool> expected)
        {
            BreakpointOperatorView view = null;
            await GateCapture.UntilAsync(() => (view = capture.Controller.Breakpoints.View) != null && expected(view));
            return view;
        }

        // A decision is all that a pause takes.
        internal static BreakpointDecisionStatus Resume(
            LiveProxyCapture capture, BreakpointOperatorView view, BreakpointPause pause) =>
            BreakpointDecisionOperation.Decide(
                new BreakpointDecisionRequest(capture.Controller.Breakpoints.Operator, view.Generation, pause.Id, Resume: true),
                CancellationToken.None).Value;

        internal static async Task EnableScriptAsync(
            LiveProxyCapture capture, WebServiceCaptureScriptableEventType eventType, string script)
        {
            ScriptModel model = capture.Controller.Scripts[eventType];
            model.Script = script;
            Assert.Equal(
                ScriptActivationResult.Enabled,
                await model.EnableScriptAsync<WebServiceCaptureScriptParams>().WaitAsync(CompileBudget));
        }

        // Started now; the caller awaits it once it has held the send in a phase.
        internal static Task<OperationResult<ReplayResult>> StartRun(
            ReplayOperation operation, ManagedReplayRouteLease lease, RequestReplayDraft draft, bool allowUnsafeMethods = false) =>
            operation.ExecuteAsync(
                GateCapture.Managed(
                    ReplaySource.FromDraft(draft),
                    lease,
                    new ReplayOptions(Timeout: SendTimeout, AllowUnsafeMethods: allowUnsafeMethods)),
                OperationContext.None,
                CancellationToken.None);

        // As a run makes an admitted send once its checks passed; awaited once the send is held in a phase.
        internal static async Task<ReplayExchange> StartAdmittedAsync(ManagedReplayRouteLease lease, RequestReplayDraft draft)
        {
            using var sender = new ReplaySender(new ReplaySenderSetup(ManagedRoute: lease));
            return await sender.SendAsync(
                draft, new ReplaySendOptions(SendTimeout, ReplaySendOptions.DefaultMaxResponseBytes), CancellationToken.None);
        }

        // Every stored field of ROW, as text, in column order: what a byte-for-byte comparison of the row compares.
        internal static IReadOnlyList<KeyValuePair<string, string>> Stored(IDataRecord row) =>
            WebProxyCaptureSchema.Fields
                .Select(field => new KeyValuePair<string, string>(
                    field.Name,
                    field.ValueType == typeof(long)
                        ? row.Int(field.Name).ToString(CultureInfo.InvariantCulture)
                        : row.Str(field.Name)))
                .ToArray();
    }

    // The script runs in this process but sees none of the tests' types, so both wait through named events.
    internal sealed class ScriptSignal : IDisposable
    {
        private readonly EventWaitHandle _event;

        internal ScriptSignal()
        {
            Name = "XMAT.ManagedReplayAcceptance." + Guid.NewGuid().ToString("N");
            _event = new EventWaitHandle(false, EventResetMode.ManualReset, Name);
        }

        internal string Name { get; }

        internal string Open => $"System.Threading.EventWaitHandle.OpenExisting(\"{Name}\")";

        internal void Set() => _event.Set();

        internal Task<bool> WaitAsync() => Task.Run(() => _event.WaitOne(GateCapture.Wait));

        public void Dispose() => _event.Dispose();
    }

    // An origin's response body that sends PREFIX, then breaks off: every later read fails.
    internal sealed class InterruptedBody(byte[] prefix) : Stream
    {
        private int _reads;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reads) > 1)
            {
                return ValueTask.FromException<int>(new IOException("The origin broke off its response."));
            }

            prefix.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(prefix.Length);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Close-delimited: no Content-Length, ended by the connection's end, over four frames. Large final chunk: sixteen
    // full 64 KiB frames and a seventeenth three bytes short.
    internal sealed record FramedAnswer(byte[] Response, byte[] Body)
    {
        internal const string CloseDelimited = "close-delimited";
        internal const string LargeFinalChunk = "large-final-chunk";
        internal const int FrameBytes = ManagedReplayPipeProtocol.MaximumDataBytes;

        internal static FramedAnswer Of(string shape)
        {
            if (shape == CloseDelimited)
            {
                byte[] body = Pattern(3 * FrameBytes + 1001);
                return new(
                    Join("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n", body), body);
            }

            Assert.Equal(LargeFinalChunk, shape);
            const int total = 17 * FrameBytes - 3;
            static string Head(int length) =>
                "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: " +
                length.ToString(CultureInfo.InvariantCulture) + "\r\n\r\n";
            byte[] content = Pattern(total - Head(1_000_000).Length);
            byte[] response = Join(Head(content.Length), content);
            Assert.Equal(total, response.Length);
            return new(response, content);
        }

        // Bytes that no shift or repeat of a frame could reproduce in place.
        private static byte[] Pattern(int length)
        {
            byte[] bytes = new byte[length];
            for (int index = 0; index < length; index++)
            {
                bytes[index] = (byte)((index * 31) + (index >> 16) + 7);
            }

            return bytes;
        }

        private static byte[] Join(string head, byte[] body) => Encoding.ASCII.GetBytes(head).Concat(body).ToArray();
    }

    // Read as raw frames after the acknowledgement: each data frame's length, their bytes, and the ending frame's type.
    internal static class BrokerFrames
    {
        internal static async Task<(IReadOnlyList<int> Lengths, byte[] Data, byte Ending)> ReadAsync(Stream pipe)
        {
            using var deadline = new CancellationTokenSource(GateCapture.Wait);
            var lengths = new List<int>();
            using var data = new MemoryStream();
            byte[] header = new byte[ManagedReplayPipeProtocol.FrameHeaderBytes];
            while (true)
            {
                await pipe.ReadExactlyAsync(header, deadline.Token);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
                Assert.InRange(length, 0, ManagedReplayPipeProtocol.MaximumDataBytes);
                byte[] payload = new byte[length];
                await pipe.ReadExactlyAsync(payload, deadline.Token);
                if (header[0] != ManagedReplayPipeProtocol.DataFrame)
                {
                    return (lengths, data.ToArray(), header[0]);
                }

                lengths.Add(length);
                data.Write(payload);
            }
        }
    }

    // A folder of a test's own under the test output, removed with everything in it once the test ends.
    internal sealed class AcceptanceFolder : IDisposable
    {
        internal AcceptanceFolder()
        {
            Root = Path.Join(
                AppContext.BaseDirectory, "HeadlessTestArtifacts", "ManagedReplayAcceptance-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        internal string Root { get; }

        public void Dispose() => TestFolderCleanup.Delete(Root);
    }
}
