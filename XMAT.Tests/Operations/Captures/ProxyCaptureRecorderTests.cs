// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Operations.Captures
{
    public sealed class ProxyCaptureRecorderTests
    {
        [Fact]
        public void OversizedResponseStopsCaptureBeforeEncodingBody()
        {
            string path = Path.Join(Path.GetTempPath(), "XMAT-recorder-" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var recorder = new ProxyCaptureRecorder(path))
                {
                    var response = new ServerResponse
                    {
                        Version = "HTTP/1.1",
                        Status = "200",
                        StatusDescription = "OK",
                        // Base64 of this body alone is just over the per-update limit.
                        BodyBytes = new byte[ProxyCaptureRecorder.MaximumUpdateBytes / 4 * 3 + 3],
                    };

                    long before = GC.GetAllocatedBytesForCurrentThread();
                    bool recorded = recorder.RecordResponse(new ClientRequest { RequestNumber = 1 }, response, DateTime.UtcNow);
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

                    Assert.False(recorded);
                    Assert.True(recorder.Failure.Task.IsCompleted);
                    Assert.True(allocated < 1024 * 1024, $"Allocated {allocated} bytes before rejecting the response.");
                }
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public async Task EditEvidenceIsChargedOnlyOnceAcrossRequestAndResponseUpdates()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "evidence-budget.xmatcap");
            var proxy = new WebServiceProxy();
            var request = new ClientRequest
            {
                RequestNumber = 1,
                Version = "HTTP/1.1",
                Scheme = "http",
                Host = "127.0.0.1",
                Port = 8000,
                Method = "POST",
                Path = "/edited",
            };
            using var recorder = new ProxyCaptureRecorder(path);
            recorder.Attach(proxy);
            Assert.True(await proxy.RaiseReceivedWebRequestAsync(
                1,
                request,
                CancellationToken.None));

            var requestMessage = new BreakpointMessageSnapshot(
                "HTTP/1.1",
                "POST",
                "http://127.0.0.1:8000/edited",
                null,
                null,
                [],
                [],
                ImmutableArray.CreateRange(new byte[1024 * 1024]));
            var responseMessage = new BreakpointMessageSnapshot(
                "HTTP/1.1",
                null,
                null,
                200,
                "OK",
                [],
                [],
                []);
            var snapshot = new BreakpointPauseSnapshot(
                new(
                    Guid.NewGuid(),
                    1,
                    Guid.NewGuid(),
                    1,
                    Guid.NewGuid(),
                    1),
                BreakpointStage.Request,
                EgressProvenance.NotForwarded,
                requestMessage,
                responseMessage,
                0,
                0);
            var evidence = new BreakpointEditEvidence(
                BreakpointStage.Request,
                BreakpointEditActor.Cli,
                snapshot,
                snapshot);
            request.BreakpointEditEvidence = evidence;
            request.BreakpointEditCommitted(evidence);
            typeof(ProxyCaptureRecorder)
                .GetField(
                    "_bytes",
                    System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic)
                .SetValue(
                    recorder,
                    ProxyCaptureRecorder.MaximumCaptureBytes -
                        256 * 1024);

            Assert.True(recorder.RecordResponse(
                request,
                new()
                {
                    Version = "HTTP/1.1",
                    Status = "200",
                    StatusDescription = "OK",
                    BodyBytes = "ok"u8.ToArray(),
                },
                DateTime.UtcNow));
            Assert.False(recorder.Failure.Task.IsCompleted);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ResponseHeadersAreChargedInStoredUtf8Bytes(bool trailers)
        {
            string path = Path.Join(Path.GetTempPath(), "XMAT-recorder-" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                using (var recorder = new ProxyCaptureRecorder(path))
                {
                    var response = new ServerResponse
                    {
                        Version = "HTTP/1.1",
                        Status = "200",
                        StatusDescription = "OK",
                    };
                    // One UTF-16 code unit but three UTF-8 bytes each: only the stored size exceeds the limit.
                    string oversized = new('\u20AC', (int)(ProxyCaptureRecorder.MaximumUpdateBytes / 3) + 1);
                    if (trailers)
                        response.Trailers.Add("X-Trailer", oversized);
                    else
                        response.StatusDescription = oversized;

                    Assert.False(recorder.RecordResponse(new ClientRequest { RequestNumber = 1 }, response, DateTime.UtcNow));
                    Assert.True(recorder.Failure.Task.IsCompleted);
                }
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ForwardedResponsesKeepTrailersTruncationAndHeaderProvenance(bool truncated)
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "stream.xmatcap");
            var response = new ServerResponse
            {
                Version = "HTTP/1.1", Status = "200", StatusDescription = "OK",
                BodyBytes = "captured-prefix"u8.ToArray(),
            };
            response.CaptureTruncatedAt = truncated ? response.BodyBytes.Length : 0;
            response.Trailers.Add("X-Checksum", "synthetic");
            using (var recorder = new ProxyCaptureRecorder(path))
            {
                var proxy = new WebServiceProxy();
                recorder.Attach(proxy);
                var request = new ClientRequest
                {
                    RequestNumber = 1, Version = "HTTP/1.1", Scheme = "http", Host = "localhost",
                    Port = 80, Method = "GET", Path = "/stream",
                };
                Assert.True(await proxy.RaiseReceivedWebRequestAsync(1, request, CancellationToken.None));
                Assert.True(await proxy.RaiseReceivedWebResponseAsync(
                    1, request, response, CancellationToken.None, responseForwarded: true));
            }

            using var saved = new SqLtReadonlyDatabase(path);
            var row = Assert.Single(saved.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
            Assert.Equal(response.CaptureTruncatedAt, WebProxyCaptureSchema.ReadResponseBodyTruncatedAt(row));
            Assert.Equal(response.Trailers.ToString(), WebProxyCaptureSchema.ReadResponseTrailers(row));
            Assert.Equal(ResponseIntervention.None, WebProxyCaptureSchema.ReadResponseIntervention(row));
            Assert.Equal(HeaderProvenance.NoKnownLoss, WebProxyCaptureSchema.ReadHeaderProvenance(row));
            Assert.Equal(response.BodyBytes, Convert.FromBase64String(row.Str(WebServiceCaptureMethod.FieldKey_ResponseBody)));
        }

        [Theory]
        [InlineData(AutoResponderAction.Drop)]
        [InlineData(AutoResponderAction.Reset)]
        public async Task AutoResponderFailureActionsPersistProvenanceWithoutResponseFields(AutoResponderAction action)
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "failure-action.xmatcap");
            var proxy = new WebServiceProxy();
            var request = new ClientRequest
            {
                RequestNumber = 1,
                Version = "HTTP/1.1",
                Scheme = "http",
                Host = "127.0.0.1",
                Port = 12345,
                Method = "GET",
                Path = "/synthetic",
            };
            Guid ruleId = Guid.NewGuid();
            ResponseIntervention intervention = action == AutoResponderAction.Drop
                ? ResponseIntervention.ForAutoResponderDrop(ruleId)
                : ResponseIntervention.ForAutoResponderReset(ruleId);
            using (var recorder = new ProxyCaptureRecorder(path))
            {
                recorder.Attach(proxy);
                Assert.True(await proxy.RaiseReceivedWebRequestAsync(1, request, CancellationToken.None));
                Assert.True(proxy.RaiseRequestIntervention(
                    1, request, intervention, null, CancellationToken.None));
            }

            using var saved = new SqLtReadonlyDatabase(path);
            var row = Assert.Single(saved.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
            Assert.Equal(intervention, WebProxyCaptureSchema.ReadResponseIntervention(row));
            Assert.True(string.IsNullOrEmpty(row.Str(WebServiceCaptureMethod.FieldKey_RequestStatus)));
            Assert.True(string.IsNullOrEmpty(row.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp)));
        }

        [Fact]
        public async Task EgressCorrectionPersistsNotForwardedExactlyOnce()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "egress-correction.xmatcap");
            var proxy = new WebServiceProxy();
            var request = new ClientRequest
            {
                RequestNumber = 1,
                Version = "HTTP/1.1",
                Scheme = "https",
                Host = "example.test",
                Port = 443,
                Method = "GET",
                Path = "/correction",
            };
            int corrections = 0;
            proxy.RequestEgressCorrected += (_, _) => corrections++;
            using (var recorder = new ProxyCaptureRecorder(path))
            {
                recorder.Attach(proxy);
                Assert.True(await proxy.RaiseReceivedWebRequestAsync(1000, request, CancellationToken.None));
                await using var egress = new DirectCaptureEgress();
                Assert.True(
                    proxy.SelectRequestEgress(
                        1000,
                        request,
                        processContext: null,
                        egress: egress,
                        cancellationToken: CancellationToken.None));
                Assert.Equal(
                    RequestEgressCorrectionResult.Corrected,
                    proxy.CorrectRequestEgress(1000, request, processContext: null));
                Assert.Equal(
                    RequestEgressCorrectionResult.NotNeeded,
                    proxy.CorrectRequestEgress(1000, request, processContext: null));
            }

            using var saved = new SqLtReadonlyDatabase(path);
            IDataRecord row = Assert.Single(saved.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
            Assert.Equal(EgressProvenance.NotForwarded, WebProxyCaptureSchema.ReadEgress(row));
            Assert.Equal(1, corrections);
        }

        [Fact]
        public async Task EgressCorrectionPersistenceFailureRemainsVisibleAndStopsForwarding()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "egress-correction-failure.xmatcap");
            var proxy = new WebServiceProxy();
            var logger =
                (Logger)typeof(WebServiceProxy).GetField(
                        "_logger",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                    .GetValue(proxy);
            using var log = new MemoryStream();
            logger.InitLog(log, LogLevel.DEBUG);
            var request = new ClientRequest
            {
                RequestNumber = 1,
                Version = "HTTP/1.1",
                Scheme = "https",
                Host = "example.test",
                Port = 443,
                Method = "GET",
                Path = "/correction-failure",
            };
            var recorder = new ProxyCaptureRecorder(path);
            recorder.Attach(proxy);
            Assert.True(await proxy.RaiseReceivedWebRequestAsync(1000, request, CancellationToken.None));
            await using var egress = new DirectCaptureEgress();
            Assert.True(
                proxy.SelectRequestEgress(
                    1000,
                    request,
                    processContext: null,
                    egress: egress,
                    cancellationToken: CancellationToken.None));
            recorder.Dispose();

            Assert.Equal(
                RequestEgressCorrectionResult.Failed,
                proxy.CorrectRequestEgress(1000, request, processContext: null));
            Assert.Equal(EgressProvenance.NotForwarded, request.Egress);
            Assert.True(recorder.Failure.Task.IsCompleted);
            logger.CloseLog();
            Assert.DoesNotContain(
                "capture.egress-correction",
                System.Text.Encoding.UTF8.GetString(log.ToArray()),
                StringComparison.Ordinal);

            using var saved = new SqLtReadonlyDatabase(path);
            IDataRecord row = Assert.Single(saved.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
            Assert.Equal(EgressProvenance.Direct, WebProxyCaptureSchema.ReadEgress(row));
        }
    }
}
