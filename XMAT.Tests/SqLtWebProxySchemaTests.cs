// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using XMAT.DataAbstractionLayer;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.Tests
{
    public sealed class SqLtWebProxySchemaTests
    {
        [Fact]
        public void WritableWebProxyTableAppendsTypedOptionalColumns()
        {
            using var database = new SqLtDatabase();
            database.Initialize();
            var app = new TestAppModel(database);
            var method = (WebServiceCaptureMethod) RuntimeHelpers.GetUninitializedObject(
                typeof(WebServiceCaptureMethod));
            typeof(WebServiceCaptureMethod).GetField("_captureAppModel", BindingFlags.Instance |
                BindingFlags.NonPublic).SetValue(method, app);

            typeof(WebServiceCaptureMethod).GetMethod("InitializeDataTables", BindingFlags.Instance |
                BindingFlags.NonPublic).Invoke(method, null);

            IFieldDefinition[] fields = method.WebProxyConnectionsTable.Dataset.FieldDefs.ToArray();
            Assert.Equal(48, fields.Length);
            Assert.Collection(
                fields.Skip(16),
                field => AssertField(field, WebProxyCaptureSchema.ClientProcessName, FieldValueType.String),
                field => AssertField(field, WebProxyCaptureSchema.ClientProcessId, FieldValueType.Integer),
                field => AssertField(field, WebProxyCaptureSchema.ClientProcessStartTime, FieldValueType.String),
                field => AssertField(field, WebProxyCaptureSchema.ClientProcessStatus, FieldValueType.String),
                field => AssertField(field, WebProxyCaptureSchema.ResponseTrailers, FieldValueType.String),
                field => AssertField(field, WebProxyCaptureSchema.ResponseBodyTruncatedAt, FieldValueType.Integer),
                field => AssertField(field, WebProxyCaptureSchema.ResponseInterventionField, FieldValueType.String),
                field => AssertField(field, "HeadersUninspectable", FieldValueType.Integer),
                field => AssertField(field, "ManagedReplay", FieldValueType.String),
                field => AssertField(field, WebProxyCaptureSchema.Egress, FieldValueType.String),
                field => AssertField(field, WebProxyCaptureSchema.HarMetadata, FieldValueType.String),
                field => AssertField(field, WebProxyCaptureSchema.BreakpointEditStage, FieldValueType.String),
                field => AssertField(field, WebProxyCaptureSchema.BreakpointEditActor, FieldValueType.String),
                field => AssertField(field, WebProxyCaptureSchema.BreakpointEditProvenance, FieldValueType.String),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointOriginalRequestMethod),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointEffectiveRequestMethod),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointOriginalRequestTarget),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointEffectiveRequestTarget),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointOriginalRequestHeaders),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointEffectiveRequestHeaders),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointOriginalRequestBody),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointEffectiveRequestBody),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointOriginalResponseStatus),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointEffectiveResponseStatus),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointOriginalResponseReason),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointEffectiveResponseReason),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointOriginalResponseHeaders),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointEffectiveResponseHeaders),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointOriginalResponseTrailers),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointEffectiveResponseTrailers),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointOriginalResponseBody),
                field => AssertStringField(field, WebProxyCaptureSchema.BreakpointEffectiveResponseBody));
        }

        [Fact]
        public void BreakpointEvidenceColumnsAreKnownOptionalText()
        {
            string[] names =
            [
                WebProxyCaptureSchema.BreakpointEditStage,
                WebProxyCaptureSchema.BreakpointEditActor,
                WebProxyCaptureSchema.BreakpointEditProvenance,
                WebProxyCaptureSchema.BreakpointOriginalRequestMethod,
                WebProxyCaptureSchema.BreakpointEffectiveRequestMethod,
                WebProxyCaptureSchema.BreakpointOriginalRequestTarget,
                WebProxyCaptureSchema.BreakpointEffectiveRequestTarget,
                WebProxyCaptureSchema.BreakpointOriginalRequestHeaders,
                WebProxyCaptureSchema.BreakpointEffectiveRequestHeaders,
                WebProxyCaptureSchema.BreakpointOriginalRequestBody,
                WebProxyCaptureSchema.BreakpointEffectiveRequestBody,
                WebProxyCaptureSchema.BreakpointOriginalResponseStatus,
                WebProxyCaptureSchema.BreakpointEffectiveResponseStatus,
                WebProxyCaptureSchema.BreakpointOriginalResponseReason,
                WebProxyCaptureSchema.BreakpointEffectiveResponseReason,
                WebProxyCaptureSchema.BreakpointOriginalResponseHeaders,
                WebProxyCaptureSchema.BreakpointEffectiveResponseHeaders,
                WebProxyCaptureSchema.BreakpointOriginalResponseTrailers,
                WebProxyCaptureSchema.BreakpointEffectiveResponseTrailers,
                WebProxyCaptureSchema.BreakpointOriginalResponseBody,
                WebProxyCaptureSchema.BreakpointEffectiveResponseBody,
            ];

            Assert.All(names, name =>
            {
                SqLtExpectedColumn column = SqLtSchemaProfile.GetKnownOptionalColumn(
                    WebServiceCaptureMethod.TableName,
                    name);
                Assert.NotNull(column);
                Assert.Equal(SqLtDeclaredType.Text, column.DeclaredType);
            });
        }

        // Any change by a file or a person, or a hop that a name or an empty send would make, reads as no hop.
        [Theory]
        [InlineData("send:0123456789abcdef0123456789abcdef;hop:0", true)]
        [InlineData("send:0123456789abcdef0123456789abcdef;hop:2147483647", true)]
        [InlineData("send:0123456789ABCDEF0123456789ABCDEF;hop:0", false)]
        [InlineData("send:01234567-89ab-cdef-0123-456789abcdef;hop:0", false)]
        [InlineData("send:00000000000000000000000000000000;hop:0", false)]
        [InlineData("send:0123456789abcdef0123456789abcdef;hop:01", false)]
        [InlineData("send:0123456789abcdef0123456789abcdef;hop:-1", false)]
        [InlineData("send:0123456789abcdef0123456789abcdef;hop:+1", false)]
        [InlineData("send:0123456789abcdef0123456789abcdef;hop: 1", false)]
        [InlineData("send:0123456789abcdef0123456789abcdef;hop:2147483648", false)]
        [InlineData("send:0123456789abcdef0123456789abcdef;hop:", false)]
        [InlineData("send:0123456789abcdef0123456789abcdef;hop:1;hop:2", false)]
        [InlineData("send:0123456789abcdef0123456789abcdef", false)]
        [InlineData(" send:0123456789abcdef0123456789abcdef;hop:0", false)]
        [InlineData("SEND:0123456789abcdef0123456789abcdef;hop:0", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void ManagedReplay_ReadsOnlyTheExactStoredForm(string value, bool valid)
        {
            Assert.Equal(valid, ManagedReplayProvenance.TryParse(value, out ManagedReplayProvenance provenance));
            Assert.Equal(valid ? value : null, valid ? provenance.ToStoredValue() : null);
            Assert.Equal(
                valid ? provenance : (ManagedReplayProvenance?)null,
                WebProxyCaptureSchema.ManagedReplayOf(new Dictionary<string, object> { ["ManagedReplay"] = value }));
        }

        [Fact]
        public void ManagedReplay_NeedsASendAndAHopOfZeroOrMore()
        {
            Assert.Throws<ArgumentException>(() => new ManagedReplayProvenance(Guid.Empty, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ManagedReplayProvenance(Guid.NewGuid(), -1));
            Assert.Null(WebProxyCaptureSchema.ManagedReplayOf(new Dictionary<string, object>()));
            Assert.Null(WebProxyCaptureSchema.ManagedReplayOf(null));
            Assert.Null(WebProxyCaptureSchema.ManagedReplayOf(
                new Dictionary<string, object> { ["ManagedReplay"] = 7L }));
        }

        [Theory]
        [InlineData("not-forwarded", "NotForwarded")]
        [InlineData("direct", "Direct")]
        [InlineData("upstream", "Upstream")]
        [InlineData("Direct", "Unknown")]
        [InlineData("", "Unknown")]
        [InlineData(null, "Unknown")]
        public void Egress_ReadsOnlySmallDescriptiveValues(string value, string expectedName)
        {
            EgressProvenance expected = Enum.Parse<EgressProvenance>(expectedName);
            Assert.Equal(expected, EgressProvenanceStorage.ParseStoredValue(value));
            Assert.Equal(expected, WebProxyCaptureSchema.EgressOf(new Dictionary<string, object>
            {
                [WebProxyCaptureSchema.Egress] = value,
            }));
        }

        [Theory]
        [InlineData("none", "None")]
        [InlineData("proxy-generated", "ProxyGenerated")]
        [InlineData("breakpoint-edited", "BreakpointEdited")]
        public void ResponseIntervention_ParsesKnownStates(string serialized, string expected)
        {
            ResponseIntervention parsed = ResponseIntervention.ParseStoredValue(serialized);
            Assert.Equal(expected, parsed.Kind.ToString());
            Assert.Equal(serialized, parsed.ToStoredValue());
        }

        [Fact]
        public void ResponseIntervention_PreservesAutoResponderRuleIdentityAndUnknownLegacyValues()
        {
            Guid ruleId = Guid.NewGuid();

            Assert.Equal(
                ResponseIntervention.ForAutoResponder(ruleId),
                ResponseIntervention.ParseStoredValue($"auto-responder:{ruleId:D}"));
            Assert.Equal(ResponseInterventionKind.Unknown, ResponseIntervention.ParseStoredValue(null).Kind);
            Assert.Equal(ResponseInterventionKind.Unknown, ResponseIntervention.ParseStoredValue("invalid").Kind);
        }

        [Theory]
        [InlineData("auto-responder-drop:")]
        [InlineData("auto-responder-reset:")]
        public void ResponseIntervention_RoundTripsTerminalAutoResponderActions(string prefix)
        {
            Guid ruleId = Guid.NewGuid();
            ResponseIntervention expected = prefix.EndsWith("drop:", StringComparison.Ordinal)
                ? ResponseIntervention.ForAutoResponderDrop(ruleId)
                : ResponseIntervention.ForAutoResponderReset(ruleId);
            string value = prefix + ruleId.ToString("D");

            Assert.Equal(value, expected.ToStoredValue());
            Assert.Equal(expected, ResponseIntervention.ParseStoredValue(value));
        }

        private static void AssertField(IFieldDefinition field, string name, FieldValueType type)
        {
            Assert.Equal(name, field.Name);
            Assert.Equal(type, field.ValueType);
        }

        private static void AssertStringField(IFieldDefinition field, string name) =>
            AssertField(field, name, FieldValueType.String);

        private sealed class TestAppModel(IDatabase database) : ICaptureAppModel
        {
            public IDatabase ActiveDatabase { get; } = database;
            public IReadonlyDatabase LoadedDatabase => null;
            public ObservableCollection<ICaptureDeviceContext> CaptureDeviceContexts { get; } = new();
            public ObservableCollection<ICaptureAnalysisRun> AnalysisRuns { get; } = new();
        }
    }
}
