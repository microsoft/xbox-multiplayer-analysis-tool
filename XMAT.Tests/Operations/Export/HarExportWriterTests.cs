// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.Tests.Fixtures;
using XMAT.WebServiceCapture;
using static XMAT.Tests.Operations.Export.ExportTestData;

namespace XMAT.Tests.Operations.Export
{
    public sealed class HarExportWriterTests
    {
        [Fact]
        public void WriterFlushesBoundedOutputBeforeCompletion()
        {
            using var directory = new ExportTestDirectory();
            string path = directory.PathOf("bounded.har");
            using var writer = new HarExportWriter(
                path,
                sanitized: false,
                timingPolicy: HarTimingPolicy.ZeroPlaceholder);
            var flushed = false;
            for (var index = 1; index <= 1000 && !flushed; index++)
            {
                writer.Write(
                    new RawExportRow(Key(index), index, 1, Values(index)),
                    CancellationToken.None);
                flushed = new FileInfo(path).Length != 0;
            }

            Assert.True(flushed);
            ExportWriteSummary summary = writer.Complete(CancellationToken.None);
            Assert.True(summary.RowsWritten > 0);
        }

        [Fact]
        public void WriterRejectsUnrecognizedBodyReasonEvenWithPrevalidatedFacts()
        {
            using var directory = new ExportTestDirectory();
            string path = directory.PathOf("invalid-reason.har");
            JsonObject claims = SyntheticHar.Entry();
            claims["timings"] = new JsonObject();
            claims["request"].AsObject()["bodySize"] = -1;
            JsonObject metadata = new()
            {
                ["schema"] = SyntheticHar.Schema,
                ["claims"] = claims,
                ["availability"] = new JsonObject
                {
                    ["requestHead"] = "synthesized-har-decoded",
                    ["responseHead"] = "synthesized-har-decoded",
                    ["requestVersion"] = "reported",
                    ["responseVersion"] = "reported",
                    ["responseMimeType"] = "reported",
                    ["requestBody"] = new JsonObject
                    {
                        ["state"] = "unavailable",
                        ["shape"] = "no-post-data",
                        ["reason"] = SyntheticHar.Secret,
                    },
                    ["responseBody"] = new JsonObject
                    {
                        ["state"] = "available",
                        ["shape"] = "content-text",
                        ["byteLength"] = 8,
                        ["representation"] = "utf8-transcoded",
                        ["storage"] = "session-body",
                    },
                    ["timing"] = "unavailable",
                    ["harTimings"] = "missing",
                    ["wireFraming"] = "unavailable",
                    ["transferSizes"] = "har-claimed",
                },
            };
            string text = metadata.ToJsonString();
            Dictionary<string, object> values = Values(1);
            values[WebProxyCaptureSchema.HarMetadata] = text;
            var facts = new HarCaptureReader.MetadataFacts(true, false, false, false, false);
            HarCaptureReader.MetadataReference reference =
                HarCaptureReader.MetadataReference.FromFactsForTest(text, facts);
            using var writer = new HarExportWriter(
                path,
                sanitized: false,
                timingPolicy: HarTimingPolicy.ZeroPlaceholder);

            CaptureExportException error = Assert.Throws<CaptureExportException>(() =>
                writer.Write(
                    new RawExportRow(Key(1), 1, 1, values, reference),
                    CancellationToken.None));

            Assert.Equal(CaptureExportErrorCodes.InvalidBody, error.Code);
            Assert.DoesNotContain(SyntheticHar.Secret, error.Message, StringComparison.Ordinal);
        }
    }
}
