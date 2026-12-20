// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using XMAT.Cli;
using XMAT.Operations;
using XMAT.Operations.Captures;

namespace XMAT.Tests.Cli
{
    public sealed class BreakpointEditCliTests
    {
        [Fact]
        public void EditCommandBindsPauseRevisionAndPatchFile()
        {
            Guid pauseId = Guid.NewGuid();

            OperationResult<CliBreakpointEditCommand> result =
                CliBreakpointEditCommand.Parse($"edit {pauseId:N} 7 patch.json");

            Assert.True(result.Succeeded);
            Assert.Equal((pauseId, 7L, "patch.json", BreakpointEditConsent.None), (
                result.Value.PauseId,
                result.Value.Revision,
                result.Value.PatchPath,
                result.Value.Consent));
        }

        [Fact]
        public void EditCommandParsesQuotedPathAndExplicitConsentFlags()
        {
            Guid pauseId = Guid.NewGuid();

            OperationResult<CliBreakpointEditCommand> result = CliBreakpointEditCommand.Parse(
                $"edit {pauseId:N} 9 \"patch file.json\" --allow-method-change --allow-origin-change");

            Assert.True(result.Succeeded);
            Assert.Equal("patch file.json", result.Value.PatchPath);
            Assert.Equal(
                BreakpointEditConsent.MethodChange | BreakpointEditConsent.OriginChange,
                result.Value.Consent);
        }

        [Theory]
        [InlineData("edit")]
        [InlineData("edit not-a-guid 7 patch.json")]
        [InlineData("edit 00000000000000000000000000000000 7 patch.json")]
        [InlineData("edit 00112233445566778899aabbccddeeff -1 patch.json")]
        [InlineData("edit 00112233445566778899aabbccddeeff 0 patch.json")]
        [InlineData("edit 00112233445566778899aabbccddeeff 9223372036854775808 patch.json")]
        [InlineData("edit 00112233445566778899aabbccddeeff 7")]
        [InlineData("edit 00112233445566778899aabbccddeeff 7 patch.json extra")]
        [InlineData("resume 00112233445566778899aabbccddeeff 7 patch.json")]
        public void EditCommandRejectsInvalidSyntax(string command)
        {
            OperationResult<CliBreakpointEditCommand> result =
                CliBreakpointEditCommand.Parse(command);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(
                CliBreakpointEditCommand.InvalidCode,
                Assert.Single(result.Diagnostics).Code);
        }

        [Fact]
        public void PatchFileAcceptsOneTypedRequestPatch()
        {
            OperationResult<BreakpointPatch> result = Read(
                """
                {
                  "version": 1,
                  "request": {
                    "headers": {
                      "remove": ["X-Remove"],
                      "set": [
                        { "name": "X-Set", "values": ["one", "two"] }
                      ]
                    },
                    "body": {
                      "representation": "identity",
                      "mediaType": "text/plain",
                      "base64": "Y2hhbmdlZA=="
                    }
                  }
                }
                """);

            Assert.True(result.Succeeded);
            BreakpointRequestPatch request = Assert.IsType<BreakpointRequestPatch>(result.Value.Request);
            Assert.Null(result.Value.Response);
            Assert.Collection(
                request.Headers.Remove,
                value => Assert.Equal("X-Remove", value));
            BreakpointHeaderValue header = Assert.Single(request.Headers.Set);
            Assert.Equal("X-Set", header.Name);
            Assert.Collection(
                header.Values,
                value => Assert.Equal("one", value),
                value => Assert.Equal("two", value));
            Assert.Equal(BreakpointBodyRepresentation.Identity, request.Body.Representation);
            Assert.Equal("text/plain", request.Body.MediaType);
            Assert.Equal("changed", Encoding.UTF8.GetString(request.Body.Bytes));
        }

        [Fact]
        public void PatchFileAcceptsTypedResponseTrailersAndRawBody()
        {
            OperationResult<BreakpointPatch> result = Read(
                """
                {
                  "version": 1,
                  "response": {
                    "statusCode": 201,
                    "reason": "Edited",
                    "trailers": {
                      "set": [{ "name": "X-Finished", "values": ["yes"] }]
                    },
                    "body": {
                      "representation": "raw",
                      "mediaType": "application/octet-stream",
                      "contentEncoding": "gzip",
                      "base64": "H4sI"
                    }
                  }
                }
                """);

            Assert.True(result.Succeeded);
            BreakpointResponsePatch response = Assert.IsType<BreakpointResponsePatch>(
                result.Value.Response);
            Assert.Null(result.Value.Request);
            Assert.Equal(201, response.StatusCode);
            Assert.Equal("Edited", response.Reason);
            BreakpointHeaderValue trailer = Assert.Single(response.Trailers.Set);
            Assert.Equal("X-Finished", trailer.Name);
            Assert.Equal("yes", Assert.Single(trailer.Values));
            Assert.Equal(BreakpointBodyRepresentation.Raw, response.Body.Representation);
            Assert.Equal("application/octet-stream", response.Body.MediaType);
            Assert.Equal("gzip", response.Body.ContentEncoding);
            Assert.Equal(new byte[] { 0x1f, 0x8b, 0x08 }, response.Body.Bytes);
        }

        [Theory]
        [InlineData("""{ "version": 2, "request": { "method": "GET" } }""")]
        [InlineData("""{ "version": 1 }""")]
        [InlineData(
            """
            {
              "version": 1,
              "request": { "method": "GET" },
              "response": { "statusCode": 200 }
            }
            """)]
        [InlineData("""{ "version": 1, "request": "invalid" }""")]
        [InlineData("""{ "version": 1, "unknown": true, "request": { "method": "GET" } }""")]
        [InlineData(
            """
            {
              "version": 1,
              "request": {
                "trailers": { "set": [{ "name": "X-Test", "values": ["yes"] }] }
              }
            }
            """)]
        [InlineData("""{ "version": 1, "response": { "method": "GET" } }""")]
        [InlineData("""{ "version": 1, "response": { "target": "http://127.0.0.1/" } }""")]
        [InlineData(
            """
            {
              "version": 1,
              "request": {
                "headers": { "set": [{ "name": "Bad Name", "values": ["yes"] }] }
              }
            }
            """)]
        [InlineData("""{ "version": 1, "response": { "statusCode": "200" } }""")]
        [InlineData(
            """
            {
              "version": 1,
              "request": {
                "body": { "mediaType": "text/plain", "base64": "YQ==" }
              }
            }
            """)]
        [InlineData(
            """
            {
              "version": 1,
              "response": {
                "body": { "representation": "identity", "base64": "YQ==" }
              }
            }
            """)]
        [InlineData(
            """
            {
              "version": 1,
              "request": {
                "body": {
                  "representation": "identity",
                  "mediaType": "text/plain",
                  "base64": "not-base64"
                }
              }
            }
            """)]
        [InlineData(
            """
            {
              "version": 1,
              "identity": {
                "pauseId": "00112233-4455-6677-8899-aabbccddeeff"
              },
              "request": { "method": "GET" }
            }
            """)]
        [InlineData(
            """
            {
              "version": 1,
              "allowOriginChange": true,
              "request": { "target": "http://127.0.0.1:8001/changed" }
            }
            """)]
        [InlineData(
            """
            {
              "version": 1,
              "allowMethodChange": true,
              "request": { "method": "PUT" }
            }
            """)]
        [InlineData(
            """
            {
              "version": 1,
              "version": 1,
              "request": { "method": "GET" }
            }
            """)]
        [InlineData(
            """
            {
              "version": 1,
              "request": {
                "headers": {
                  "remove": ["X-Test"],
                  "set": [{ "name": "x-test", "values": ["yes"] }]
                }
              }
            }
            """)]
        public void PatchFileRejectsInvalidOrAmbiguousSchema(string json)
        {
            OperationResult<BreakpointPatch> result = Read(json);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(
                BreakpointPatchFileReader.InvalidCode,
                Assert.Single(result.Diagnostics).Code);
        }

        [Fact]
        public void PatchFileRejectsDepthAndSizeLimits()
        {
            string deep = new string('[', BreakpointPatchFileReader.MaximumDepth + 1) +
                "0" +
                new string(']', BreakpointPatchFileReader.MaximumDepth + 1);
            OperationResult<BreakpointPatch> depth = Read(deep);
            using var oversized = new MemoryStream(new byte[BreakpointPatchFileReader.MaximumFileBytes + 1]);

            OperationResult<BreakpointPatch> size =
                BreakpointPatchFileReader.Read(oversized, CancellationToken.None);

            Assert.Equal(OperationOutcome.InvalidInput, depth.Outcome);
            Assert.Equal(
                BreakpointPatchFileReader.DepthExceededCode,
                Assert.Single(depth.Diagnostics).Code);
            Assert.Equal(OperationOutcome.InvalidInput, size.Outcome);
            Assert.Equal(
                BreakpointPatchFileReader.TooLargeCode,
                Assert.Single(size.Diagnostics).Code);
        }

        [Fact]
        public void PatchFileReportsUnreadablePath()
        {
            using var directory = new CliTestDirectory();
            string missing = Path.Join(directory.Root, "missing.json");

            OperationResult<BreakpointPatch> result =
                BreakpointPatchFileReader.Read(missing, CancellationToken.None);

            Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
            Assert.Equal(
                BreakpointPatchFileReader.UnreadableCode,
                Assert.Single(result.Diagnostics).Code);
        }

        [Fact]
        public void PatchFileAcceptsUtf8BomAndRefusesDevicePath()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "bom.json");
            byte[] json = Encoding.UTF8.GetBytes(
                """{"version":1,"request":{"method":"GET"}}""");
            File.WriteAllBytes(path, [.. Encoding.UTF8.Preamble, .. json]);

            OperationResult<BreakpointPatch> accepted =
                BreakpointPatchFileReader.Read(path, CancellationToken.None);
            OperationResult<BreakpointPatch> refused =
                BreakpointPatchFileReader.Read(
                    @"\\.\NUL",
                    CancellationToken.None);

            Assert.True(accepted.Succeeded);
            Assert.Equal(OperationOutcome.InvalidInput, refused.Outcome);
            Assert.Equal(
                BreakpointPatchFileReader.UnreadableCode,
                Assert.Single(refused.Diagnostics).Code);
        }

        private static OperationResult<BreakpointPatch> Read(string json)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return BreakpointPatchFileReader.Read(stream, CancellationToken.None);
        }
    }
}
