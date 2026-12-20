// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using XMAT.AgentAccess;
using XMAT.ApplicationServices;
using XMAT.DataAbstractionLayer;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;

namespace XMAT.Tests
{
    public class AgentDataApplicationParityTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RedactedProjectionUsesTrailerSecretsAndHeaderProvenance(bool uninspectable)
        {
            await using var runtime = new AgentRuntime();
            var projection = new AgentCaptureProjection(new AgentDataPolicy(runtime), 1024 * 1024);
            string[] names =
            [
                WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_RequestBody,
                WebServiceCaptureMethod.FieldKey_ResponseBody,
                WebServiceCaptureMethod.FieldKey_RequestMethod,
                WebProxyCaptureSchema.ResponseTrailers,
                WebProxyCaptureSchema.HeadersUninspectable,
            ];
            var columns = names.Select((name, index) => new QuerySchemaColumn(index, name, "TEXT", true, false, false)).ToArray();
            var table = new QueryTable(WebServiceCaptureMethod.TableName, "table", columns);
            const string secret = "trailer-secret-556";
            object[] values =
            [
                "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n",
                "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\n",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)),
                Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)),
                "GET",
                uninspectable ? string.Empty : $"Authorization: {secret}\r\n",
                uninspectable ? 1L : 0L,
            ];
            object[] result = projection.Project(table, values, CancellationToken.None);
            Assert.Equal(string.Empty, result[5]);
            Assert.DoesNotContain(secret, Encoding.UTF8.GetString(Convert.FromBase64String((string)result[2])));
            Assert.DoesNotContain(secret, Encoding.UTF8.GetString(Convert.FromBase64String((string)result[3])));
        }

        [Fact]
        public async Task RedactedProjectionSanitizesBreakpointEvidenceStructurally()
        {
            using var directory = new CliTestDirectory();
            await using var settings = new AgentAccessPolicyService(
                new(Path.Join(directory.Root, "policy.json")));
            await using var runtime = new AgentRuntime(settings);
            await settings.SaveAsync(
                settings.Current.Settings with
                {
                    Enabled = true,
                    DataSharing = AgentDataSharing.Redacted,
                },
                settings.Current.Settings.Revision);
            await runtime.ApplyPolicyAsync();
            var policy = new AgentDataPolicy(runtime);
            var projection = new AgentCaptureProjection(policy, 1024 * 1024);
            const string CookieSecret = "S3cr3tValue42";
            const string HeaderSecret = "HeaderEchoSecret84";
            const string TargetSecret = "TargetQuerySecret62";
            var evidence = new Dictionary<string, object>
            {
                [WebProxyCaptureSchema.BreakpointEditStage] = "OriginResponse",
                [WebProxyCaptureSchema.BreakpointEditActor] = "Desktop",
                [WebProxyCaptureSchema.BreakpointEditProvenance] = "direct",
                [WebProxyCaptureSchema.BreakpointOriginalRequestMethod] = "GET",
                [WebProxyCaptureSchema.BreakpointOriginalRequestTarget] =
                    $"https://example.test/items?access_token={TargetSecret}",
                [WebProxyCaptureSchema.BreakpointOriginalRequestHeaders] =
                    $"Cookie: sid={CookieSecret}\r\n" +
                    "X-Forwarded-For: 192.0.2.44\r\n" +
                    "Forwarded: for=192.0.2.45\r\n" +
                    "X-Real-IP: 192.0.2.46\r\n",
                [WebProxyCaptureSchema.BreakpointOriginalRequestBody] =
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(CookieSecret)),
                [WebProxyCaptureSchema.BreakpointOriginalResponseStatus] = "200",
                [WebProxyCaptureSchema.BreakpointOriginalResponseReason] = "OK",
                [WebProxyCaptureSchema.BreakpointOriginalResponseHeaders] =
                    $"X-Session-Echo: {CookieSecret}\r\n",
                [WebProxyCaptureSchema.BreakpointOriginalResponseTrailers] =
                    $"X-Session-Trailer: {CookieSecret}\r\n",
                [WebProxyCaptureSchema.BreakpointOriginalResponseBody] =
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(CookieSecret)),
                [WebProxyCaptureSchema.BreakpointEffectiveRequestMethod] = "GET",
                [WebProxyCaptureSchema.BreakpointEffectiveRequestTarget] =
                    $"https://example.test/items?echo={HeaderSecret}",
                [WebProxyCaptureSchema.BreakpointEffectiveRequestHeaders] =
                    $"Authorization: Bearer {HeaderSecret}\r\n",
                [WebProxyCaptureSchema.BreakpointEffectiveRequestBody] = string.Empty,
                [WebProxyCaptureSchema.BreakpointEffectiveResponseStatus] = "201",
                [WebProxyCaptureSchema.BreakpointEffectiveResponseReason] = "Created",
                [WebProxyCaptureSchema.BreakpointEffectiveResponseHeaders] =
                    $"X-Token-Echo: {HeaderSecret}\r\n",
                [WebProxyCaptureSchema.BreakpointEffectiveResponseTrailers] = string.Empty,
                [WebProxyCaptureSchema.BreakpointEffectiveResponseBody] = string.Empty,
            };
            string[] names =
            [
                WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_RequestBody,
                WebServiceCaptureMethod.FieldKey_ResponseBody,
                WebServiceCaptureMethod.FieldKey_RequestMethod,
                .. evidence.Keys,
            ];
            var table = new QueryTable(
                WebServiceCaptureMethod.TableName,
                "table",
                names.Select((name, index) =>
                    new QuerySchemaColumn(index, name, "TEXT", true, false, false)).ToArray());
            object[] values =
            [
                "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n",
                "HTTP/1.1 200 OK\r\n\r\n",
                string.Empty,
                string.Empty,
                "GET",
                .. evidence.Values,
            ];

            object[] projected = projection.Project(
                table,
                values,
                CancellationToken.None);
            string combined = string.Join(
                "\n",
                projected.Select(value => value?.ToString() ?? string.Empty));

            Assert.DoesNotContain(CookieSecret, combined, StringComparison.Ordinal);
            Assert.DoesNotContain(HeaderSecret, combined, StringComparison.Ordinal);
            Assert.DoesNotContain(TargetSecret, combined, StringComparison.Ordinal);
            Assert.DoesNotContain("192.0.2.44", combined, StringComparison.Ordinal);
            Assert.DoesNotContain("192.0.2.45", combined, StringComparison.Ordinal);
            Assert.DoesNotContain("192.0.2.46", combined, StringComparison.Ordinal);
            Assert.Equal(
                string.Empty,
                projected[Array.IndexOf(
                    names,
                    WebProxyCaptureSchema.BreakpointOriginalRequestBody)]);
            Assert.Null(
                projected[Array.IndexOf(
                    names,
                    WebProxyCaptureSchema.BreakpointOriginalResponseTrailers)]);

            JsonElement direct = new AgentResponseProjection(
                policy,
                CancellationToken.None).Project(
                    JsonSerializer.SerializeToElement(evidence),
                    "xmat_get_data_details");
            Assert.DoesNotContain(CookieSecret, direct.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(HeaderSecret, direct.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(TargetSecret, direct.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("192.0.2.44", direct.GetRawText(), StringComparison.Ordinal);

            JsonElement detail = new AgentResponseProjection(
                policy,
                CancellationToken.None).Project(
                    JsonSerializer.SerializeToElement(new
                    {
                        columns = new[]
                        {
                            new { name = "field" },
                            new { name = "value" },
                        },
                        rows = evidence.Select(item => new
                        {
                            cells = new[]
                            {
                                new
                                {
                                    kind = "Text",
                                    value = (object)item.Key,
                                    byteLength = item.Key.Length,
                                    isTruncated = false,
                                },
                                new
                                {
                                    kind = "Text",
                                    value = item.Value,
                                    byteLength = item.Value
                                        .ToString()
                                        .Length,
                                    isTruncated = false,
                                },
                            },
                        }),
                    }),
                    "xmat_get_data_details");
            Assert.DoesNotContain(CookieSecret, detail.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(HeaderSecret, detail.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(TargetSecret, detail.GetRawText(), StringComparison.Ordinal);

            var invalid = new Dictionary<string, object>
            {
                [WebProxyCaptureSchema.BreakpointEditStage] = "pause stage",
                [WebProxyCaptureSchema.BreakpointEditActor] = "operator notes",
                [WebProxyCaptureSchema.BreakpointEditProvenance] = "configured route",
                [WebProxyCaptureSchema.BreakpointOriginalRequestMethod] = "GET /",
                [WebProxyCaptureSchema.BreakpointOriginalResponseStatus] = "success",
            };
            string[] invalidNames =
            [
                WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_RequestBody,
                WebServiceCaptureMethod.FieldKey_ResponseBody,
                .. invalid.Keys,
            ];
            var invalidTable = new QueryTable(
                WebServiceCaptureMethod.TableName,
                "table",
                invalidNames.Select((name, index) =>
                    new QuerySchemaColumn(
                        index,
                        name,
                        "TEXT",
                        true,
                        false,
                        false)).ToArray());
            object[] invalidValues =
            [
                "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n",
                "HTTP/1.1 200 OK\r\n\r\n",
                string.Empty,
                string.Empty,
                .. invalid.Values,
            ];
            object[] invalidProjected = new AgentCaptureProjection(
                policy,
                1024 * 1024).Project(
                    invalidTable,
                    invalidValues,
                    CancellationToken.None);
            foreach (string name in invalid.Keys)
            {
                Assert.Null(
                    invalidProjected[Array.IndexOf(invalidNames, name)]);
            }

            JsonElement invalidDirect = new AgentResponseProjection(
                policy,
                CancellationToken.None).Project(
                    JsonSerializer.SerializeToElement(invalid),
                    "xmat_get_data_details");
            foreach (string name in invalid.Keys)
            {
                Assert.Equal(
                    JsonValueKind.Null,
                    invalidDirect.GetProperty(name).ValueKind);
            }

            var nonString = invalid.Keys.ToDictionary(
                name => name,
                _ => (object)17);
            object[] nonStringValues =
            [
                "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n",
                "HTTP/1.1 200 OK\r\n\r\n",
                string.Empty,
                string.Empty,
                .. nonString.Values,
            ];
            object[] nonStringProjected = new AgentCaptureProjection(
                policy,
                1024 * 1024).Project(
                    invalidTable,
                    nonStringValues,
                    CancellationToken.None);
            foreach (string name in nonString.Keys)
            {
                Assert.Null(
                    nonStringProjected[Array.IndexOf(invalidNames, name)]);
            }

            JsonElement nonStringDirect = new AgentResponseProjection(
                policy,
                CancellationToken.None).Project(
                    JsonSerializer.SerializeToElement(nonString),
                    "xmat_get_data_details");
            foreach (string name in nonString.Keys)
            {
                Assert.Equal(
                    JsonValueKind.Null,
                    nonStringDirect.GetProperty(name).ValueKind);
            }
        }

        [Fact]
        public async Task EmptyBreakpointEvidenceStaysAbsentOnEveryProjectionPath()
        {
            using var directory = new CliTestDirectory();
            await using var settings = new AgentAccessPolicyService(
                new(Path.Join(directory.Root, "empty-policy.json")));
            await using var runtime = new AgentRuntime(settings);
            await EnableRedactionAsync(settings, runtime);
            AgentDataPolicy policy = runtime.DataPolicy;
            Dictionary<string, object> evidence = EmptyBreakpointEvidence();

            EvidenceProjectionResult sql = ProjectEvidence(policy, evidence);
            Assert.All(
                sql.Values,
                value => Assert.Equal(string.Empty, value.Value));
            Assert.Equal((0L, 0L), (sql.Redacted, sql.Omitted));
            foreach (string name in evidence.Keys)
            {
                Assert.True(
                    policy.TryProjectBreakpointEvidence(
                        name,
                        string.Empty,
                        CancellationToken.None,
                        out string projected,
                        out bool omitted));
                Assert.Equal(string.Empty, projected);
                Assert.False(omitted);
            }

            JsonElement direct = ProjectDirect(policy, evidence);
            Assert.All(
                evidence.Keys,
                name => Assert.Equal(
                    string.Empty,
                    direct.GetProperty(name).GetString()));
            AssertCounts(direct, redacted: 0, omitted: 0);

            JsonElement detail = ProjectDetail(policy, evidence);
            Assert.All(
                detail.GetProperty("rows").EnumerateArray(),
                row => Assert.Equal(
                    string.Empty,
                    row.GetProperty("cells")[1]
                        .GetProperty("value")
                        .GetString()));
            AssertCounts(detail, redacted: 0, omitted: 0);

            using var database = new SqLtDatabase();
            database.Initialize();
            IDataTable table = database.CreateTable(
                WebServiceCaptureMethod.TableName,
                WebProxyCaptureSchema.CreateFields());
            Dictionary<string, object> stored =
                WebProxyCaptureSchema.Fields.ToDictionary(
                    field => field.Name,
                    field => field.ValueType == typeof(long)
                        ? (object)0L
                        : string.Empty);
            stored[WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders] =
                "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n";
            stored[WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders] =
                "HTTP/1.1 200 OK\r\n\r\n";
            stored[WebServiceCaptureMethod.FieldKey_RequestMethod] = "GET";
            table.AddRow(
                WebProxyCaptureSchema.Fields
                    .Select(field => stored[field.Name])
                    .ToArray());
            var projection = new AgentCaptureProjection(
                policy,
                2 * 1024 * 1024);
            await using IQuerySession complete =
                await database.CreateQuerySessionAsync();
            await using IQuerySession redacted =
                await database.CreateQuerySessionAsync(projection);
            string columns = string.Join(
                ",",
                evidence.Keys.Select(name => $"\"{name}\""));
            const string Filter = " WHERE BreakpointEditStage = ''";
            await using IQueryResult completeRow =
                await complete.ExecuteAsync(
                    $"SELECT {columns} FROM WebProxyConnections",
                    QueryOptions());
            await using IQueryResult redactedRow =
                await redacted.ExecuteAsync(
                    $"SELECT {columns} FROM WebProxyConnections",
                    QueryOptions());
            QueryPage completePage =
                await completeRow.ReadPageAsync(0, 1, 64 * 1024);
            QueryPage redactedPage =
                await redactedRow.ReadPageAsync(0, 1, 64 * 1024);
            Assert.Equal(
                completePage.Rows[0].Cells.Select(cell => cell.Value),
                redactedPage.Rows[0].Cells.Select(cell => cell.Value));
            await using IQueryResult completeFiltered =
                await complete.ExecuteAsync(
                    "SELECT count(*) FROM WebProxyConnections" + Filter,
                    QueryOptions());
            await using IQueryResult redactedFiltered =
                await redacted.ExecuteAsync(
                    "SELECT count(*) FROM WebProxyConnections" + Filter,
                    QueryOptions());
            long completeCount = (long)(await completeFiltered.ReadPageAsync(
                0,
                1,
                64 * 1024)).Rows[0].Cells[0].Value;
            long redactedCount = (long)(await redactedFiltered.ReadPageAsync(
                0,
                1,
                64 * 1024)).Rows[0].Cells[0].Value;
            Assert.Equal(1L, completeCount);
            Assert.Equal(completeCount, redactedCount);
            Assert.Equal((0L, 0L), (
                projection.RedactedValues,
                projection.OmittedValues));
        }

        [Fact]
        public async Task ResponseEvidenceWithoutAStatusFailsClosed()
        {
            using var directory = new CliTestDirectory();
            await using var settings = new AgentAccessPolicyService(
                new(Path.Join(directory.Root, "status-policy.json")));
            await using var runtime = new AgentRuntime(settings);
            await EnableRedactionAsync(settings, runtime);
            AgentDataPolicy policy = runtime.DataPolicy;
            const string Secret = "missing-status-secret-947";
            Dictionary<string, object> evidence = EmptyBreakpointEvidence();
            evidence[WebProxyCaptureSchema.BreakpointEditStage] =
                "OriginResponse";
            evidence[WebProxyCaptureSchema.BreakpointEditActor] =
                "Desktop";
            evidence[WebProxyCaptureSchema.BreakpointEditProvenance] =
                "direct";
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestMethod] =
                "GET";
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestTarget] =
                "https://example.test/items";
            evidence[WebProxyCaptureSchema.BreakpointOriginalResponseHeaders] =
                $"Set-Cookie: sid={Secret}\r\n";

            EvidenceProjectionResult sql = ProjectEvidence(policy, evidence);
            Assert.DoesNotContain(
                Secret,
                string.Join("\n", sql.Values.Values),
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                Secret,
                ProjectDirect(policy, evidence).GetRawText(),
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                Secret,
                ProjectDetail(policy, evidence).GetRawText(),
                StringComparison.Ordinal);
        }

        [Fact]
        public async Task EditedBreakpointEvidenceCountsEachProjectionOnce()
        {
            using var directory = new CliTestDirectory();
            await using var settings = new AgentAccessPolicyService(
                new(Path.Join(directory.Root, "counts-policy.json")));
            await using var runtime = new AgentRuntime(settings);
            await EnableRedactionAsync(settings, runtime);
            AgentDataPolicy policy = runtime.DataPolicy;
            Dictionary<string, object> evidence = EmptyBreakpointEvidence();
            evidence[WebProxyCaptureSchema.BreakpointEditStage] = "Request";
            evidence[WebProxyCaptureSchema.BreakpointEditActor] = "Desktop";
            evidence[WebProxyCaptureSchema.BreakpointEditProvenance] =
                "not-forwarded";
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestMethod] =
                "GET";
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestTarget] =
                "https://example.test/items?access_token=count-secret-318";

            EvidenceProjectionResult sql = ProjectEvidence(policy, evidence);
            Assert.Equal((1L, 0L), (sql.Redacted, sql.Omitted));
            AssertCounts(
                ProjectDirect(policy, evidence),
                redacted: 1,
                omitted: 0);
            AssertCounts(
                ProjectDetail(policy, evidence),
                redacted: 1,
                omitted: 0);
        }

        [Theory]
        [InlineData("invalid")]
        [InlineData("encoded-length")]
        [InlineData("decoded-length")]
        public async Task UnreadableBreakpointBodyKeepsSanitizedHeads(
            string scenario)
        {
            using var directory = new CliTestDirectory();
            await using var settings = new AgentAccessPolicyService(
                new(Path.Join(directory.Root, "body-policy.json")));
            await using var runtime = new AgentRuntime(settings);
            await EnableRedactionAsync(settings, runtime);
            const string TargetSecret = "body-target-secret-719";
            const string HeaderSecret = "body-header-secret-284";
            int maximumEncoded = checked((int)(
                (SazSanitizer.MaximumBodyBytes + 2L) / 3 * 4));
            string body = scenario switch
            {
                "encoded-length" =>
                    new string('A', maximumEncoded + 4),
                "decoded-length" =>
                    new string('A', maximumEncoded),
                _ => "not-valid-base64%%%",
            };
            Dictionary<string, object> evidence =
                EmptyBreakpointEvidence();
            evidence[WebProxyCaptureSchema.BreakpointEditStage] = "Request";
            evidence[WebProxyCaptureSchema.BreakpointEditActor] = "Desktop";
            evidence[WebProxyCaptureSchema.BreakpointEditProvenance] =
                "not-forwarded";
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestMethod] =
                "GET";
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestTarget] =
                $"https://example.test/items?access_token={TargetSecret}";
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestHeaders] =
                $"Authorization: Bearer {HeaderSecret}\r\n" +
                (scenario == "decoded-length"
                    ? "Transfer-Encoding: chunked\r\n"
                    : string.Empty);
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestBody] =
                body;

            EvidenceProjectionResult projected =
                ProjectEvidence(runtime.DataPolicy, evidence);
            string target = (string)projected.Values[
                WebProxyCaptureSchema.BreakpointOriginalRequestTarget];
            string headers = (string)projected.Values[
                WebProxyCaptureSchema.BreakpointOriginalRequestHeaders];
            Assert.NotNull(target);
            Assert.NotNull(headers);
            Assert.StartsWith(
                "https://example.test/items",
                target,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                TargetSecret,
                target,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                HeaderSecret,
                headers,
                StringComparison.Ordinal);
            Assert.Equal(
                string.Empty,
                projected.Values[
                    WebProxyCaptureSchema
                        .BreakpointOriginalRequestBody]);
            Assert.Equal(1L, projected.Omitted);
        }

        [Fact]
        public async Task UnreadableResponseEvidenceBodyKeepsSanitizedHeaders()
        {
            using var directory = new CliTestDirectory();
            await using var settings = new AgentAccessPolicyService(
                new(Path.Join(directory.Root, "response-body-policy.json")));
            await using var runtime = new AgentRuntime(settings);
            await EnableRedactionAsync(settings, runtime);
            const string Secret = "response-body-secret-591";
            Dictionary<string, object> evidence =
                EmptyBreakpointEvidence();
            evidence[WebProxyCaptureSchema.BreakpointEditStage] =
                "OriginResponse";
            evidence[WebProxyCaptureSchema.BreakpointEditActor] =
                "Desktop";
            evidence[WebProxyCaptureSchema.BreakpointEditProvenance] =
                "direct";
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestMethod] =
                "GET";
            evidence[WebProxyCaptureSchema.BreakpointOriginalRequestTarget] =
                "https://example.test/items";
            evidence[WebProxyCaptureSchema.BreakpointOriginalResponseStatus] =
                "200";
            evidence[WebProxyCaptureSchema.BreakpointOriginalResponseHeaders] =
                $"Set-Cookie: sid={Secret}\r\n";
            evidence[WebProxyCaptureSchema.BreakpointOriginalResponseBody] =
                "not-valid-base64%%%";

            EvidenceProjectionResult projected =
                ProjectEvidence(runtime.DataPolicy, evidence);
            string headers = (string)projected.Values[
                WebProxyCaptureSchema
                    .BreakpointOriginalResponseHeaders];
            Assert.NotNull(headers);
            Assert.DoesNotContain(
                Secret,
                headers,
                StringComparison.Ordinal);
            Assert.Equal(
                string.Empty,
                projected.Values[
                    WebProxyCaptureSchema
                        .BreakpointOriginalResponseBody]);
            Assert.Equal(1L, projected.Omitted);
        }

        [Fact]
        public async Task FutureBreakpointEvidenceFieldsFailClosed()
        {
            await using var runtime = new AgentRuntime();
            Assert.All(
                AgentDataPolicy.BreakpointEvidenceNames,
                name => Assert.NotEqual(
                    BreakpointEvidenceKind.Unknown,
                    AgentDataPolicy.ClassifyBreakpointEvidence(name)));
            AgentDataPolicy.ProjectBreakpointEvidenceValue(
                BreakpointEvidenceKind.Unknown,
                "private future value",
                out string projected,
                out bool omitted);
            Assert.Null(projected);
            Assert.True(omitted);
            const string Future = "BreakpointFutureEvidence";
            BreakpointEvidenceProjection grouped =
                runtime.DataPolicy.ProjectBreakpointEvidence(
                    new Dictionary<string, object>
                    {
                        [Future] = "private future value",
                    },
                    CancellationToken.None);
            Assert.Null(grouped.Values[Future]);
            Assert.Equal(1L, grouped.Omitted);
            HashSet<string> schema = WebProxyCaptureSchema.Fields
                .Select(field => field.Name)
                .Where(name => name.StartsWith(
                    "Breakpoint",
                    StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
            HashSet<string> classified =
                AgentDataPolicy.BreakpointEvidenceNames.ToHashSet(
                    StringComparer.Ordinal);
            Assert.True(schema.SetEquals(classified));
        }

        [Fact]
        public async Task CraftedBreakpointDetailRowsAreNotTrustedAsProjected()
        {
            using var directory = new CliTestDirectory();
            await using var settings = new AgentAccessPolicyService(
                new(Path.Join(directory.Root, "crafted-policy.json")));
            await using var runtime = new AgentRuntime(settings);
            await EnableRedactionAsync(settings, runtime);
            const string FirstSecret = "crafted-detail-secret-625";
            const string SecondSecret = "crafted-detail-secret-846";
            const string ThirdSecret = "crafted-detail-secret-173";
            const string ExtraSecret = "crafted-detail-extra-904";
            JsonElement input = JsonSerializer.SerializeToElement(new
            {
                columns = new[]
                {
                    new { name = "field" },
                    new { name = "value" },
                },
                rows = new object[]
                {
                    new
                    {
                        ordinal = 1L,
                        debug = $"Authorization: Bearer {ExtraSecret}",
                        cells = new object[]
                        {
                            new
                            {
                                kind = "Text",
                                value =
                                    WebProxyCaptureSchema
                                        .BreakpointEditStage,
                                debug = ExtraSecret,
                            },
                            new
                            {
                                kind = "Text",
                                value = "Request",
                                debug = ExtraSecret,
                            },
                        },
                    },
                    new
                    {
                        ordinal = 2L,
                        cells = new object[]
                        {
                            new
                            {
                                kind = "Text",
                                value =
                                    WebProxyCaptureSchema
                                        .BreakpointOriginalRequestHeaders,
                            },
                            $"Authorization: Bearer {FirstSecret}",
                        },
                    },
                    new
                    {
                        ordinal = 3L,
                        cells = new object[]
                        {
                            new
                            {
                                kind = "Text",
                                value =
                                    WebProxyCaptureSchema
                                        .BreakpointEffectiveRequestHeaders,
                            },
                            new
                            {
                                kind = "Text",
                                value =
                                    $"Cookie: sid={SecondSecret}",
                            },
                            new
                            {
                                kind = "Text",
                                value = "extra",
                            },
                        },
                    },
                    new
                    {
                        ordinal = 4L,
                        cells = new object[]
                        {
                            WebProxyCaptureSchema
                                .BreakpointOriginalRequestTarget,
                            new
                            {
                                kind = "Text",
                                value =
                                    $"https://example.test/?token={ThirdSecret}",
                            },
                        },
                    },
                },
            });

            JsonElement projected = new AgentResponseProjection(
                runtime.DataPolicy,
                CancellationToken.None).Project(
                    input,
                    "xmat_get_data_details");

            Assert.DoesNotContain(
                FirstSecret,
                projected.GetRawText(),
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                SecondSecret,
                projected.GetRawText(),
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                ThirdSecret,
                projected.GetRawText(),
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                ExtraSecret,
                projected.GetRawText(),
                StringComparison.Ordinal);
            JsonElement safeRow = projected.GetProperty("rows")[0];
            Assert.Equal(1L, safeRow.GetProperty("ordinal").GetInt64());
            Assert.False(safeRow.TryGetProperty("debug", out _));
            Assert.False(
                safeRow.GetProperty("cells")[0]
                    .TryGetProperty("debug", out _));
            Assert.False(
                safeRow.GetProperty("cells")[1]
                    .TryGetProperty("debug", out _));
            foreach (int index in new[] { 1, 2, 3 })
            {
                JsonElement cells =
                    projected.GetProperty("rows")[index]
                        .GetProperty("cells");
                Assert.Equal(2, cells.GetArrayLength());
                Assert.Equal(
                    "Null",
                    cells[1].GetProperty("kind").GetString());
                Assert.Equal(
                    JsonValueKind.Null,
                    cells[1].GetProperty("value").ValueKind);
                Assert.Equal(
                    0,
                    cells[1].GetProperty("byteLength").GetInt32());
                Assert.False(
                    cells[1].GetProperty("isTruncated").GetBoolean());
            }
            Assert.Equal(
                WebProxyCaptureSchema.BreakpointOriginalRequestTarget,
                projected.GetProperty("rows")[3]
                    .GetProperty("cells")[0]
                    .GetProperty("value")
                    .GetString());
            Assert.Equal(
                3L,
                projected.GetProperty("dataSharing")
                    .GetProperty("omittedValues")
                    .GetInt64());
        }

        [Fact]
        public async Task OrdinaryDetailRowsStayRedactedBesideEvidenceRows()
        {
            using var directory = new CliTestDirectory();
            await using var settings = new AgentAccessPolicyService(
                new(Path.Join(directory.Root, "mixed-detail-policy.json")));
            await using var runtime = new AgentRuntime(settings);
            await EnableRedactionAsync(settings, runtime);
            const string Secret = "ordinary-detail-secret-428";
            string original = $"Authorization: Bearer {Secret}";

            JsonElement withEvidence = Project(includeEvidence: true);
            JsonElement withoutEvidence = Project(includeEvidence: false);
            string projected = withEvidence.GetProperty("rows")[1]
                .GetProperty("cells")[1]
                .GetProperty("value")
                .GetString();
            string baseline = withoutEvidence.GetProperty("rows")[0]
                .GetProperty("cells")[1]
                .GetProperty("value")
                .GetString();

            Assert.DoesNotContain(
                Secret,
                projected,
                StringComparison.Ordinal);
            Assert.NotEqual(original, projected);
            Assert.Equal(baseline, projected);

            JsonElement Project(bool includeEvidence)
            {
                object ordinary = Row(
                    2,
                    "RequestLineAndHeaders",
                    original);
                object[] rows = includeEvidence
                    ? new object[]
                    {
                        Row(
                            1,
                            WebProxyCaptureSchema.BreakpointEditStage,
                            "Request"),
                        ordinary,
                    }
                    : new object[] { ordinary };
                JsonElement input = JsonSerializer.SerializeToElement(new
                {
                    columns = new[]
                    {
                        new { name = "field" },
                        new { name = "value" },
                    },
                    rows,
                });
                return new AgentResponseProjection(
                    runtime.DataPolicy,
                    CancellationToken.None).Project(
                        input,
                        "xmat_get_data_details");
            }

            static object Row(
                long ordinal,
                string name,
                string value) =>
                new
                {
                    ordinal,
                    cells = new[]
                    {
                        new
                        {
                            kind = "Text",
                            value = name,
                            byteLength =
                                Encoding.UTF8.GetByteCount(name),
                            isTruncated = false,
                        },
                        new
                        {
                            kind = "Text",
                            value,
                            byteLength =
                                Encoding.UTF8.GetByteCount(value),
                            isTruncated = false,
                        },
                    },
                };
        }

        // Redaction keeps an exact XMAT-recorded hop value, a null and an empty one; any other value could be anything, so
        // it is redacted and counted once.
        [Theory]
        [MemberData(nameof(ManagedReplayValues))]
        public async Task RedactedProjectionKeepsOnlyTheManagedReplayHopsThatXmatRecords(object value, bool kept)
        {
            await using var runtime = new AgentRuntime();
            var projection = new AgentCaptureProjection(new AgentDataPolicy(runtime), 1024 * 1024);
            string[] names =
            [
                WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_RequestBody,
                WebServiceCaptureMethod.FieldKey_ResponseBody,
                WebProxyCaptureSchema.ManagedReplay,
            ];
            var columns = names.Select((name, index) => new QuerySchemaColumn(index, name, "TEXT", true, false, false)).ToArray();
            var table = new QueryTable(WebServiceCaptureMethod.TableName, "table", columns);

            object projected = projection.Project(
                table,
                ["GET / HTTP/1.1\r\nHost: example.test\r\n\r\n", "HTTP/1.1 200 OK\r\n\r\n", string.Empty, string.Empty, value],
                CancellationToken.None)[4];

            Assert.Equal(kept ? value : SazSanitizer.Redacted, projected);
            Assert.Equal(kept ? 0L : 1L, projection.RedactedValues);
        }

        public static IEnumerable<object[]> ManagedReplayValues()
        {
            string hop = new ManagedReplayProvenance(new Guid("5b0f5d0e-8c1a-4b7e-9d3f-2a6c4e8b1f07"), 4).ToStoredValue();
            yield return new object[] { hop, true };
            yield return new object[] { string.Empty, true };
            yield return new object[] { null, true };
            yield return new object[] { "send:replay-secret-731;hop:1", false };
            yield return new object[] { hop.ToUpperInvariant(), false };
            yield return new object[] { hop.Replace(";hop:4", ";hop:04", StringComparison.Ordinal), false };
            yield return new object[] { hop + " ", false };
            yield return new object[] { 731L, false };
            yield return new object[] { 7.31, false };
            yield return new object[] { Encoding.UTF8.GetBytes(hop), false };
        }

        [Fact]
        public async Task RawDetailsRequireBothExactGrantsAndConnectionOwnershipAndBindCursorsToTheItem()
        {
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("owner");
            var borrower = runtime.Connect("borrower");
            var investigation = new Investigation();
            var application = new AgentDataApplication(runtime, investigation, () => true);
            await Grant(runtime, owner, investigation.SourceId, raw: false, new(responseRows: 1, responseBytes: 4096));
            var result = await Run(application, runtime, owner, investigation.SourceId);
            var denied = await Assert.ThrowsAsync<AgentAccessException>(() =>
                application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, null, default));
            Assert.Equal(AgentAccessError.PermissionDenied, denied.Error);
            await runtime.SetPermissionsAsync(owner,
                [Summary(investigation.SourceId), Raw(Guid.NewGuid())], new(responseRows: 1, responseBytes: 4096));
            Assert.Equal(AgentAccessError.PermissionDenied, (await Assert.ThrowsAsync<AgentAccessException>(() =>
                application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, null, default))).Error);
            await Grant(runtime, owner, investigation.SourceId, raw: true, new(responseRows: 1, responseBytes: 4096));
            var page = await application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, null, default);
            Assert.Equal("private", page.GetProperty("rows")[0].GetProperty("cells")[1].GetProperty("value").GetString());
            Assert.Equal(investigation.SourceId, page.GetProperty("sourceId").GetGuid());
            Assert.True(Encoding.UTF8.GetByteCount(page.GetRawText()) <= 4096);
            var cursor = application.ReadPage(owner, result, CaptureDataSection.Records, null).GetProperty("nextCursor").GetString();
            Assert.Equal(AgentAccessError.OperationNotFound, (await Assert.ThrowsAsync<AgentAccessException>(() =>
                application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, cursor, default))).Error);
            await Grant(runtime, borrower, investigation.SourceId, raw: true);
            Assert.Equal(AgentAccessError.OperationNotFound, (await Assert.ThrowsAsync<AgentAccessException>(() =>
                application.ReadDetailsAsync(borrower, result, CaptureDetailKind.Record, 1, null, default))).Error);
            await application.ReleaseAsync(owner, result);
            Assert.True(investigation.Instances.Single().Disposed);
            Assert.Empty(runtime.GetOwnedResources());
        }

        [Fact]
        public async Task ReleasingAResultDrainsAnAlreadyAdmittedRawReaderInsteadOfClosingItsSnapshot()
        {
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("reader drain");
            var investigation = new Investigation { BlockReads = true };
            var application = new AgentDataApplication(runtime, investigation, () => true);
            await Grant(runtime, owner, investigation.SourceId, raw: true);
            var result = await Run(application, runtime, owner, investigation.SourceId);
            var read = application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, null, default);
            var details = investigation.Instances.Single();
            await details.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var release = application.ReleaseAsync(owner, result);
            await Task.Delay(50);
            Assert.False(release.IsCompleted);
            Assert.False(details.Disposed);
            details.Continue.TrySetResult();
            await read.WaitAsync(TimeSpan.FromSeconds(5));
            await release.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(details.Disposed);
            Assert.False(details.DisposedDuringRead);
            Assert.Empty(runtime.GetOwnedResources());
        }

        [Fact]
        public async Task ReleaseDuringInitialRawBindingCannotStrandALateOwnedSnapshotResource()
        {
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("raw binding race");
            var investigation = new Investigation();
            var application = new AgentDataApplication(runtime, investigation, () => true);
            await Grant(runtime, owner, investigation.SourceId, raw: true);
            var result = await Run(application, runtime, owner, investigation.SourceId);
            using var started = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            using var submitting = new ThreadLocal<bool>();
            var paused = 0;
            EventHandler handler = (_, _) =>
            {
                if (submitting.Value)
                    return;
                if (runtime.GetOperations().Any(operation => operation.Action == "data.bind_details" &&
                    operation.State == AgentOperationState.Running) && Interlocked.Exchange(ref paused, 1) == 0)
                {
                    started.Set();
                    resume.Wait(TimeSpan.FromSeconds(10));
                }
            };
            runtime.Changed += handler;
            try
            {
                submitting.Value = true;
                var read = application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, null, default);
                submitting.Value = false;
                Assert.True(await Task.Run(() => started.Wait(TimeSpan.FromSeconds(5))));
                var release = application.ReleaseAsync(owner, result);
                await Task.Delay(50);
                Assert.False(release.IsCompleted);
                resume.Set();
                try
                { await read.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (AgentAccessException exception)
                { Assert.Contains(exception.Error, new[] { AgentAccessError.OperationNotFound, AgentAccessError.SourceChanged }); }
                await release.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(investigation.Instances.Single().Disposed);
                Assert.Empty(runtime.GetOwnedResources());
            }
            finally { resume.Set(); runtime.Changed -= handler; }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DisconnectOrRevocationCancelsAndDrainsRawReadersBeforeDisposal(bool revokeSession)
        {
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("raw reader cleanup");
            var investigation = new Investigation { BlockReads = true };
            var application = new AgentDataApplication(runtime, investigation, () => true);
            await Grant(runtime, owner, investigation.SourceId, raw: true);
            var result = await Run(application, runtime, owner, investigation.SourceId);
            var read = application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, null, default);
            var details = investigation.Instances.Single();
            await details.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await runtime.EndSessionAsync(owner, revokeSession).WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<Exception>(() => read);
            Assert.True(details.Disposed);
            Assert.False(details.DisposedDuringRead);
            Assert.Empty(runtime.GetOwnedResources());
            await application.DisposeResultsAsync();
        }

        [Fact]
        public async Task RevokingOnlyRawAccessKeepsSafeSummariesButRegrantCannotResurrectTheOriginalDetails()
        {
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("raw invalidation");
            var investigation = new Investigation();
            var application = new AgentDataApplication(runtime, investigation, () => true);
            await Grant(runtime, owner, investigation.SourceId, raw: true);
            var result = await Run(application, runtime, owner, investigation.SourceId);
            await application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, null, default);
            await Grant(runtime, owner, investigation.SourceId, raw: false);
            Assert.True(investigation.Instances.Single().Disposed);
            Assert.Equal(2, application.ReadPage(owner, result, CaptureDataSection.Records, null).GetProperty("rows").GetArrayLength());
            Assert.Single(runtime.GetOwnedResources());
            await Grant(runtime, owner, investigation.SourceId, raw: true);
            Assert.Equal(AgentAccessError.OperationNotFound, (await Assert.ThrowsAsync<AgentAccessException>(() =>
                application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, null, default))).Error);
            await application.ReleaseAsync(owner, result);
            Assert.Empty(runtime.GetOwnedResources());
        }

        [Fact]
        public async Task FailedResultReceiptPublicationDisposesTheUnannouncedSnapshotAndRestoresAdmission()
        {
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("small receipt");
            var investigation = new Investigation();
            var application = new AgentDataApplication(runtime, investigation, () => true);
            await Grant(runtime, owner, investigation.SourceId, raw: false, new(responseBytes: 256, maximumQueryResults: 1));
            foreach (var key in new[] { "first", "second" })
            {
                var operation = application.Run(owner, investigation.SourceId, CaptureDataKind.WebProxy, null, key, false, null, null);
                await runtime.WaitForCompletionAsync(owner, operation).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(AgentAccessError.LimitExceeded, runtime.GetOperation(owner, operation).Error);
                Assert.Empty(runtime.GetOwnedResources());
            }
            Assert.Equal(2, investigation.Instances.Count);
            Assert.All(investigation.Instances, details => Assert.True(details.Disposed));
        }

        [Fact]
        public async Task ApprovedReportPublicationPinsTheWholeResultAndReplayNeverPublishesTwice()
        {
            using var directory = new InvestigationDirectory();
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("report export");
            var sourceId = Guid.NewGuid();
            var files = new InvestigationReportFiles(Path.Combine(directory.Path, "source"), sourceId);
            var investigation = new Investigation(sourceId) { Files = files };
            var exports = new PausedExports();
            var destinationPath = Path.Combine(directory.Path, "destination");
            Directory.CreateDirectory(destinationPath);
            var folder = await exports.RegisterFolderAsync(destinationPath);
            var application = new AgentDataApplication(runtime, investigation, () => true, exports);
            await GrantExport(runtime, owner, sourceId, folder.Id);
            var result = await Run(application, runtime, owner, sourceId, analyze: true);
            var operation = await application.ExportReportAsync(owner, result, folder.Id, "report", "export", default);
            Assert.Equal(AgentOperationState.AwaitingApproval, runtime.GetOperation(owner, operation).State);
            Assert.False(Directory.Exists(Path.Combine(destinationPath, "report")));
            Assert.True(runtime.Approve(operation));
            await exports.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var release = application.ReleaseAsync(owner, result);
            await Task.Delay(50);
            Assert.False(release.IsCompleted);
            Assert.False(investigation.Instances.Single().Disposed);
            exports.Continue.TrySetResult();
            await runtime.WaitForCompletionAsync(owner, operation).WaitAsync(TimeSpan.FromSeconds(5));
            await release.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AgentOperationState.Succeeded, runtime.GetOperation(owner, operation).State);
            var receipt = runtime.GetResult(owner, operation);
            Assert.True(receipt.GetProperty("published").GetBoolean());
            Assert.Equal(files.Report.SnapshotId, receipt.GetProperty("snapshotId").GetGuid());
            Assert.True(files.Disposed);
            Assert.True(investigation.Instances.Single().Disposed);
            Assert.Equal(operation, await application.ExportReportAsync(owner, result, folder.Id, "report", "export", default));
            Assert.Equal(AgentAccessError.IdempotencyConflict, (await Assert.ThrowsAsync<AgentAccessException>(() =>
                application.ExportReportAsync(owner, result, folder.Id, "different", "export", default))).Error);
            Assert.Equal(1, exports.SaveCount);
            await runtime.EndSessionAsync(owner);
            await application.DisposeResultsAsync();
            Assert.True(Directory.Exists(Path.Combine(destinationPath, "report")));
            Assert.Empty(runtime.GetOwnedResources());
        }

        [Fact]
        public async Task PublishedReportCleanupFailuresRemainOwnedAndDoNotConsumeLaterExportAdmission()
        {
            using var directory = new InvestigationDirectory();
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("report cleanup");
            var sourceId = Guid.NewGuid();
            var original = new InvestigationReportFiles(Path.Combine(directory.Path, "source"), sourceId);
            var files = new FailingReportFiles(original);
            var investigation = new Investigation(sourceId) { Files = files };
            var exports = new PausedExports { PublishDirectly = true };
            exports.Continue.TrySetResult();
            var destinationPath = Path.Combine(directory.Path, "destination");
            Directory.CreateDirectory(destinationPath);
            var folder = await exports.RegisterFolderAsync(destinationPath);
            var application = new AgentDataApplication(runtime, investigation, () => true, exports);
            await GrantExport(runtime, owner, sourceId, folder.Id);
            await runtime.SetPermissionsAsync(owner, runtime.GetSession(owner).Permissions,
                new AgentLimits(maximumQueryResults: 1));
            try
            {
                var result = await Run(application, runtime, owner, sourceId, analyze: true);
                for (var index = 0; index < 5; index++)
                {
                    var operation = await application.ExportReportAsync(owner, result, folder.Id,
                        $"report{index}", $"export{index}", default);
                    Assert.True(runtime.Approve(operation));
                    await runtime.WaitForCompletionAsync(owner, operation).WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal(AgentOperationState.Succeeded, runtime.GetOperation(owner, operation).State);
                    var receipt = runtime.GetResult(owner, operation);
                    Assert.True(receipt.GetProperty("published").GetBoolean());
                    Assert.True(receipt.GetProperty("cleanupRequired").GetBoolean());
                }
                Assert.Equal(5, runtime.GetOwnedResources().Count(item => item.Resource.Kind == AgentResourceKind.Artifact));
                Assert.Equal(5, exports.SaveCount);
            }
            finally
            {
                files.FailDisposal = false;
                await runtime.EndSessionAsync(owner);
                await application.DisposeResultsAsync();
            }
            Assert.Empty(runtime.GetOwnedResources());
            Assert.True(original.Disposed);
            Assert.Equal(5, Directory.EnumerateDirectories(destinationPath).Count());
        }

        [Fact]
        public async Task UnpublishedReportResidueKeepsItsProtectedReceiptAndOwnedCleanup()
        {
            using var directory = new InvestigationDirectory();
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("report residue");
            var sourceId = Guid.NewGuid();
            var files = new InvestigationReportFiles(Path.Combine(directory.Path, "source"), sourceId);
            var investigation = new Investigation(sourceId) { Files = files };
            var exports = new PausedExports();
            exports.Continue.TrySetResult();
            var destinationPath = Path.Combine(directory.Path, "destination");
            Directory.CreateDirectory(destinationPath);
            var folder = await exports.RegisterFolderAsync(destinationPath);
            var application = new AgentDataApplication(runtime, investigation, () => true, exports);
            FileStream locked = null;
            exports.BeforePublish = () =>
            {
                var staging = Directory.GetDirectories(destinationPath).Single();
                locked = File.Open(Path.Combine(staging, "calls.js"), FileMode.Open, FileAccess.Read, FileShare.None);
                throw new IOException("The report could not be published.");
            };
            try
            {
                await GrantExport(runtime, owner, sourceId, folder.Id);
                var result = await Run(application, runtime, owner, sourceId, analyze: true);
                var operation = await application.ExportReportAsync(owner, result, folder.Id, "report", "residue", default);
                Assert.True(runtime.Approve(operation));
                await runtime.WaitForCompletionAsync(owner, operation).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(AgentOperationState.RecoveryRequired, runtime.GetOperation(owner, operation).State);
                var receipt = runtime.GetResult(owner, operation);
                Assert.False(receipt.GetProperty("published").GetBoolean());
                Assert.True(receipt.GetProperty("cleanupRequired").GetBoolean());
                Assert.Single(runtime.GetOwnedResources(), item => item.Resource.Kind == AgentResourceKind.Artifact);
                Assert.False(Directory.Exists(Path.Combine(destinationPath, "report")));
            }
            finally
            {
                locked?.Dispose();
                await runtime.EndSessionAsync(owner);
                await application.DisposeResultsAsync();
            }
            Assert.Empty(runtime.GetOwnedResources());
            Assert.Empty(Directory.GetFileSystemEntries(destinationPath));
        }

        [Fact]
        public async Task UncertainPublicationReceiptSurvivesASecondPrivateCleanupFailure()
        {
            using var directory = new InvestigationDirectory();
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("uncertain report cleanup");
            var sourceId = Guid.NewGuid();
            var files = new FailingReportFiles(new InvestigationReportFiles(Path.Combine(directory.Path, "source"), sourceId));
            var investigation = new Investigation(sourceId) { Files = files };
            var exports = new PausedExports();
            var destinationPath = Path.Combine(directory.Path, "destination");
            Directory.CreateDirectory(destinationPath);
            var folder = await exports.RegisterFolderAsync(destinationPath);
            using var pinned = new WindowsExportFolder(destinationPath);
            var residue = pinned.CreateTemporaryDirectory();
            exports.Failure = new AnalysisReportExportException(AnalysisReportExportFailureKind.PublishFailed,
                "Publication could not be verified.", publicationState: AnalysisReportPublicationState.Unknown)
            { ResiduePath = residue.Path, OwnedResidue = residue };
            var application = new AgentDataApplication(runtime, investigation, () => true, exports);
            try
            {
                await GrantExport(runtime, owner, sourceId, folder.Id);
                var result = await Run(application, runtime, owner, sourceId, analyze: true);
                var operation = await application.ExportReportAsync(owner, result, folder.Id, "report", "unknown", default);
                Assert.True(runtime.Approve(operation));
                await runtime.WaitForCompletionAsync(owner, operation).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(AgentOperationState.RecoveryRequired, runtime.GetOperation(owner, operation).State);
                var receipt = runtime.GetResult(owner, operation);
                Assert.Equal(System.Text.Json.JsonValueKind.Null, receipt.GetProperty("published").ValueKind);
                Assert.Equal("Unknown", receipt.GetProperty("publicationState").GetString());
                Assert.Equal(Path.GetFileName(residue.Path), receipt.GetProperty("residueDirectory").GetString());
                Assert.True(receipt.GetProperty("cleanupRequired").GetBoolean());
                Assert.Equal(2, runtime.GetOwnedResources().Count(item => item.Resource.Kind == AgentResourceKind.Artifact));
            }
            finally
            {
                files.FailDisposal = false;
                await runtime.EndSessionAsync(owner);
                await application.DisposeResultsAsync();
            }
            Assert.Empty(runtime.GetOwnedResources());
            Assert.Empty(Directory.GetFileSystemEntries(destinationPath));
        }

        [Fact]
        public async Task RevokingRawDuringReportCopyCancelsUnpublishedOutputAndInvalidatesItsDetails()
        {
            using var directory = new InvestigationDirectory();
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("report cancellation");
            var sourceId = Guid.NewGuid();
            var files = new InvestigationReportFiles(Path.Combine(directory.Path, "source"), sourceId);
            var investigation = new Investigation(sourceId) { Files = files };
            var exports = new PausedExports();
            var destinationPath = Path.Combine(directory.Path, "destination");
            Directory.CreateDirectory(destinationPath);
            var folder = await exports.RegisterFolderAsync(destinationPath);
            var application = new AgentDataApplication(runtime, investigation, () => true, exports);
            await GrantExport(runtime, owner, sourceId, folder.Id);
            var result = await Run(application, runtime, owner, sourceId, analyze: true);
            var operation = await application.ExportReportAsync(owner, result, folder.Id, "report", "export", default);
            Assert.True(runtime.Approve(operation));
            await exports.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Grant(runtime, owner, sourceId, raw: false).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AgentOperationState.Cancelled, runtime.GetOperation(owner, operation).State);
            Assert.Empty(Directory.GetFileSystemEntries(destinationPath));
            Assert.True(files.Disposed);
            Assert.True(investigation.Instances.Single().Disposed);
            await Grant(runtime, owner, sourceId, raw: true);
            Assert.Equal(AgentAccessError.OperationNotFound, (await Assert.ThrowsAsync<AgentAccessException>(() =>
                application.ReadDetailsAsync(owner, result, CaptureDetailKind.Record, 1, null, default))).Error);
            await application.ReleaseAsync(owner, result);
            Assert.Empty(runtime.GetOwnedResources());
        }

        [Fact]
        public async Task BreakpointsReachASessionOnlyForTheCaptureItAskedAboutAndWhileItsGrantLasts()
        {
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("breakpoints");
            var investigation = new Investigation();
            var application = new AgentDataApplication(runtime, investigation, () => true);
            var sourceId = investigation.SourceId;
            var captureId = Guid.NewGuid();
            static CaptureBreakpointState State(Guid source, Guid capture) => new(source, capture, 1,
                CaptureBreakpointAvailability.NotConfigured, null, false, null, null, null, null, null, []);
            await Grant(runtime, owner, sourceId, raw: false);

            // The grant ends while the capture is read, so what was read does not reach the session.
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var read = new TaskCompletionSource<CaptureBreakpointState>(TaskCreationOptions.RunContinuationsAsynchronously);
            investigation.Breakpoints = (_, _) =>
            {
                reading.TrySetResult();
                return read.Task;
            };
            var revoked = application.GetBreakpointsAsync(owner, sourceId, captureId, default);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await runtime.SetPermissionsAsync(owner, [Summary(Guid.NewGuid())]);
            read.TrySetResult(State(sourceId, captureId));
            Assert.Equal(AgentAccessError.PermissionDenied,
                (await Assert.ThrowsAsync<AgentAccessException>(() => revoked)).Error);

            // The state of another source or capture, or none, never stands for the capture asked about.
            await Grant(runtime, owner, sourceId, raw: false);
            foreach (var other in new[] { State(Guid.NewGuid(), captureId), State(sourceId, Guid.NewGuid()), null })
            {
                investigation.Breakpoints = (_, _) => Task.FromResult(other);
                Assert.Equal(AgentAccessError.SourceChanged, (await Assert.ThrowsAsync<AgentAccessException>(() =>
                    application.GetBreakpointsAsync(owner, sourceId, captureId, default))).Error);
            }

            investigation.Breakpoints = (source, capture) => Task.FromResult(State(source, capture));
            var state = await application.GetBreakpointsAsync(owner, sourceId, captureId, default);
            Assert.Equal(captureId, state.GetProperty("captureId").GetGuid());
            Assert.Equal("NotConfigured", state.GetProperty("availability").GetString());
            Assert.Equal(JsonValueKind.Null, state.GetProperty("stages").ValueKind);

            // A pause whose route nobody recorded is shown as Unknown, never as one that was not forwarded.
            investigation.Breakpoints = (source, capture) => Task.FromResult(State(source, capture) with
            {
                Availability = CaptureBreakpointAvailability.Armed,
                Pending = [new(1, 0, 30) { Stage = CaptureBreakpointStage.OriginResponse }],
            });
            var pause = Assert.Single((await application.GetBreakpointsAsync(owner, sourceId, captureId, default))
                .GetProperty("pending").EnumerateArray());
            Assert.Equal("OriginResponse", pause.GetProperty("stage").GetString());
            Assert.Equal("Unknown", pause.GetProperty("egress").GetString());
        }

        private static Dictionary<string, object> EmptyBreakpointEvidence() =>
            WebProxyCaptureSchema.Fields
                .Select(field => field.Name)
                .Where(AgentDataPolicy.IsBreakpointEvidenceField)
                .ToDictionary(
                    name => name,
                    _ => (object)string.Empty,
                    StringComparer.OrdinalIgnoreCase);

        private static EvidenceProjectionResult ProjectEvidence(
            AgentDataPolicy policy,
            IReadOnlyDictionary<string, object> evidence)
        {
            string[] names =
            [
                WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders,
                WebServiceCaptureMethod.FieldKey_RequestBody,
                WebServiceCaptureMethod.FieldKey_ResponseBody,
                WebServiceCaptureMethod.FieldKey_RequestMethod,
                .. evidence.Keys,
            ];
            var table = new QueryTable(
                WebServiceCaptureMethod.TableName,
                "table",
                names.Select((name, index) =>
                    new QuerySchemaColumn(
                        index,
                        name,
                        "TEXT",
                        true,
                        false,
                        false)).ToArray());
            object[] values =
            [
                "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n",
                "HTTP/1.1 200 OK\r\n\r\n",
                string.Empty,
                string.Empty,
                "GET",
                .. evidence.Values,
            ];
            var projection = new AgentCaptureProjection(
                policy,
                2 * 1024 * 1024);
            object[] projected = projection.Project(
                table,
                values,
                CancellationToken.None);
            IReadOnlyDictionary<string, object> projectedEvidence =
                evidence.Keys.ToDictionary(
                    name => name,
                    name => projected[Array.IndexOf(names, name)],
                    StringComparer.OrdinalIgnoreCase);
            return new(
                projectedEvidence,
                projection.RedactedValues,
                projection.OmittedValues);
        }

        private static JsonElement ProjectDirect(
            AgentDataPolicy policy,
            IReadOnlyDictionary<string, object> evidence) =>
            new AgentResponseProjection(
                policy,
                CancellationToken.None).Project(
                    JsonSerializer.SerializeToElement(evidence),
                    "xmat_get_data_details");

        private static JsonElement ProjectDetail(
            AgentDataPolicy policy,
            IReadOnlyDictionary<string, object> evidence) =>
            new AgentResponseProjection(
                policy,
                CancellationToken.None).Project(
                    JsonSerializer.SerializeToElement(new
                    {
                        columns = new[]
                        {
                            new { name = "field" },
                            new { name = "value" },
                        },
                        rows = evidence.Select(item => new
                        {
                            cells = new[]
                            {
                                new
                                {
                                    kind = "Text",
                                    value = (object)item.Key,
                                    byteLength = item.Key.Length,
                                    isTruncated = false,
                                },
                                new
                                {
                                    kind = "Text",
                                    value = item.Value,
                                    byteLength = item.Value == null
                                        ? 0
                                        : item.Value.ToString().Length,
                                    isTruncated = false,
                                },
                            },
                        }),
                    }),
                    "xmat_get_data_details");

        private static void AssertCounts(
            JsonElement value,
            long redacted,
            long omitted)
        {
            JsonElement sharing = value.GetProperty("dataSharing");
            Assert.Equal(
                redacted,
                sharing.GetProperty("redactedValues").GetInt64());
            Assert.Equal(
                omitted,
                sharing.GetProperty("omittedValues").GetInt64());
        }

        private static QueryExecutionOptions QueryOptions() =>
            new(TimeSpan.FromSeconds(10), 2 * 1024 * 1024);

        private static async Task EnableRedactionAsync(
            AgentAccessPolicyService settings,
            AgentRuntime runtime)
        {
            await settings.SaveAsync(
                settings.Current.Settings with
                {
                    Enabled = true,
                    DataSharing = AgentDataSharing.Redacted,
                },
                settings.Current.Settings.Revision);
            await runtime.ApplyPolicyAsync();
        }

        private sealed record EvidenceProjectionResult(
            IReadOnlyDictionary<string, object> Values,
            long Redacted,
            long Omitted);

        private static AgentPermission Summary(Guid source) => new(AgentCapability.SummaryRead, AgentScope.Source(source));
        private static AgentPermission Raw(Guid source) => new(AgentCapability.RawDataRead, AgentScope.Source(source));
        private static Task Grant(AgentRuntime runtime, AgentSession owner, Guid source, bool raw, AgentLimits limits = null) =>
            runtime.SetPermissionsAsync(owner, raw ? [Summary(source), Raw(source)] : [Summary(source)], limits);

        private static Task GrantExport(AgentRuntime runtime, AgentSession owner, Guid source, Guid folder)
        {
            Assert.True(Enum.TryParse<AgentCapability>("AnalysisReportExport", out var capability),
                "The host must register the distinct exact-source report export capability.");
            return runtime.SetPermissionsAsync(owner,
                [Summary(source), Raw(source), new(capability, AgentScope.Source(source)),
                    new(AgentCapability.FileWrite, AgentScope.ExportFolder(folder))]);
        }

        private static async Task<Guid> Run(
            AgentDataApplication application, AgentRuntime runtime, AgentSession owner, Guid sourceId, bool analyze = false)
        {
            var operation = application.Run(owner, sourceId, CaptureDataKind.WebProxy, null, Guid.NewGuid().ToString("N"), analyze, null, null);
            await runtime.WaitForCompletionAsync(owner, operation).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AgentOperationState.Succeeded, runtime.GetOperation(owner, operation).State);
            return runtime.GetResult(owner, operation).GetProperty("resultId").GetGuid();
        }

        private sealed class Investigation(Guid? sourceId = null) : ICaptureInvestigation
        {
            internal Guid SourceId { get; } = sourceId ?? Guid.NewGuid();
            internal bool BlockReads { get; set; }
            internal ICaptureReportFiles Files { get; set; }
            internal List<Details> Instances { get; } = new();
            internal Func<Guid, Guid, Task<CaptureBreakpointState>> Breakpoints { get; set; }
            public Task<CaptureBreakpointState> GetBreakpointsAsync(
                Guid sourceId, Guid captureId, CancellationToken cancellationToken = default) => Breakpoints(sourceId, captureId);
            public Task<IReadOnlyList<CaptureAnalyzerDescriptor>> GetAnalyzersAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<CaptureAnalyzerDescriptor>>([]);
            public Task<CaptureDataResult> SearchAsync(
                Guid sourceId, CaptureDataKind kind, CaptureDataFilter filter, QueryExecutionOptions options,
                CancellationToken cancellationToken = default) => Create(kind, false);
            public Task<CaptureDataResult> AnalyzeAsync(
                Guid sourceId, CaptureDataKind kind, CaptureDataFilter filter, QueryExecutionOptions options,
                CancellationToken cancellationToken = default) => Create(kind, true);

            private Task<CaptureDataResult> Create(CaptureDataKind kind, bool analyze)
            {
                var details = new Details(BlockReads, Files);
                Instances.Add(details);
                return Task.FromResult(new CaptureDataResult(Guid.NewGuid(), SourceId, details.SnapshotId, DateTimeOffset.UtcNow, kind,
                    analyze, 2, 2, 0, 0, null, null,
                    Enumerable.Range(1, 2).Select(id => new CaptureRecordSummary(id, "device", DateTimeOffset.UtcNow,
                        id, "api.xboxlive.com", "GET", 200, 1, null, null, null, null, false, false)).ToArray(), [], [], new Dictionary<long, IReadOnlyList<CaptureEvidence>>())
                { Details = details });
            }
        }

        private sealed class Details(bool block, ICaptureReportFiles files) : ICaptureDataDetails
        {
            private int _disposed;
            private int _readers;
            internal Guid SnapshotId { get; } = files?.Report.SnapshotId ?? Guid.NewGuid();
            internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool Disposed => Volatile.Read(ref _disposed) != 0;
            internal bool DisposedDuringRead { get; private set; }
            public CaptureCompletedReportDescriptor Report => files?.Report;

            public async Task<QueryPage> ReadPageAsync(
                CaptureDetailTarget target, long offset, int maximumRows, int maximumBytes, QueryExecutionOptions options,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _readers);
                try
                {
                    Started.TrySetResult();
                    if (block)
                        await Continue.Task.WaitAsync(cancellationToken);
                    ObjectDisposedException.ThrowIf(Disposed, this);
                    await using var table = new CaptureDetailTable(SnapshotId, ["field", "value"], [["test", "private"]]);
                    return await table.ReadPageAsync(offset, maximumRows, maximumBytes, cancellationToken);
                }
                finally { Interlocked.Decrement(ref _readers); }
            }

            public Task<QueryValueChunk> ReadValueAsync(
                CaptureDetailTarget target, long row, int column, long byteOffset, int maximumBytes, QueryExecutionOptions options,
                CancellationToken cancellationToken = default) =>
                Task.FromResult(new QueryValueChunk(QueryValueKind.Text, 0, 7, Encoding.UTF8.GetBytes("private"), false));
            public Task<ICaptureReportFiles> CreateReportFilesAsync(long maximumBytes, CancellationToken cancellationToken = default) =>
                Task.FromResult<ICaptureReportFiles>(files);
            public Task<IReadOnlyList<CaptureReportArtifact>> GetReportManifestAsync(long maximumBytes, CancellationToken cancellationToken = default) =>
                Task.FromResult(files.Manifest);
            public ValueTask DisposeAsync()
            {
                DisposedDuringRead |= Volatile.Read(ref _readers) != 0;
                Interlocked.Exchange(ref _disposed, 1);
                return ValueTask.CompletedTask;
            }
        }

        private sealed class FailingReportFiles(ICaptureReportFiles original) : ICaptureReportFiles
        {
            public string SourceDirectory => original.SourceDirectory;
            public CaptureCompletedReportDescriptor Report => original.Report;
            public IReadOnlyList<CaptureReportArtifact> Manifest => original.Manifest;
            internal bool FailDisposal { get; set; } = true;
            public ValueTask DisposeAsync() => FailDisposal
                ? ValueTask.FromException(new IOException("The temporary report files are locked."))
                : original.DisposeAsync();
        }

        private sealed class PausedExports : ICaptureFileExports
        {
            private readonly CaptureFileExports _files = new();
            internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int SaveCount { get; private set; }
            internal Action BeforePublish { get; set; }
            internal AnalysisReportExportException Failure { get; set; }
            internal bool PublishDirectly { get; set; }
            public Task<ExportFolderDescriptor> RegisterFolderAsync(string path, CancellationToken cancellationToken = default) =>
                _files.RegisterFolderAsync(path, cancellationToken);
            public IReadOnlyList<ExportFolderDescriptor> GetFolders() => _files.GetFolders();
            public Task ValidateReportAsync(CaptureReportDestination destination, CancellationToken cancellationToken = default) =>
                _files.ValidateReportAsync(destination, cancellationToken);
            public Task<CaptureReportExportReceipt> SaveReportAsync(
                ICaptureReportFiles files, CaptureReportDestination destination, long maximumBytes,
                Func<CancellationToken, Task> beforePublish, CancellationToken cancellationToken = default)
            {
                SaveCount++;
                if (Failure != null)
                    return Task.FromException<CaptureReportExportReceipt>(Failure);
                if (PublishDirectly)
                    return PublishDirectlyAsync(files, destination, beforePublish, cancellationToken);
                return _files.SaveReportAsync(files, destination, maximumBytes, async token =>
                {
                    Started.TrySetResult();
                    await Continue.Task.WaitAsync(token);
                    await beforePublish(token);
                    BeforePublish?.Invoke();
                }, cancellationToken);
            }
            private async Task<CaptureReportExportReceipt> PublishDirectlyAsync(
                ICaptureReportFiles files, CaptureReportDestination destination,
                Func<CancellationToken, Task> beforePublish, CancellationToken cancellationToken)
            {
                await beforePublish(cancellationToken);
                // Keep adapter-cleanup tests independent of the separately tested native directory rename.
                var folder = GetFolders().Single(item => item.Id == destination.FolderId);
                var path = Path.Combine(folder.Path, destination.DirectoryName);
                Directory.CreateDirectory(path);
                foreach (var artifact in files.Manifest)
                    File.Copy(Path.Combine(files.SourceDirectory, artifact.RelativePath), Path.Combine(path, artifact.RelativePath));
                return new(files.Report.Id, files.Report.SourceId, files.Report.SnapshotId,
                    destination.FolderId, destination.DirectoryName, files.Manifest.Sum(item => item.Length), files.Manifest.Count, true);
            }
            public Task ValidateAsync(QueryFileDestination destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task ValidateCaptureAsync(CaptureFileDestination destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task ValidateScriptAsync(ScriptFileDestination destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<ScriptFileExportReceipt> SaveScriptAsync(
                CaptureScriptSource source, ScriptFileDestination destination, long maximumBytes,
                Func<CancellationToken, Task> beforePublish, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<long> SaveCaptureAsync(
                ICaptureArchive archive, CaptureFileDestination destination, long maximumBytes,
                Func<CancellationToken, Task> beforePublish, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<QueryFileExportReceipt> SaveQueryAsync(
                IQueryResult result, QueryFileDestination destination, long maximumBytes,
                Func<CancellationToken, Task> beforePublish, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }
    }
}
