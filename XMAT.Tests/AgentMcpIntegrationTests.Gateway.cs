// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Windows.Threading;
using ModelContextProtocol.Client;
using XMAT.AgentAccess;
using XMAT.ApplicationServices;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;

namespace XMAT.Tests
{
    public partial class AgentMcpIntegrationTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UpstreamGatewayToolsCoverSuccessAndGuardedFailuresOnBothPolicyHosts(bool headless)
        {
            _application.Run(_ =>
            {
                using var directory = new CliTestDirectory();
                var setup = new CaptureDeviceTestData();
                CaptureDeviceChange added = setup.Add(new(CaptureDeviceKind.GenericProxyDevice, CaptureType.WebProxy));
                var store = new MetadataCredentialStore();
                var operations = new CaptureGatewayOperations(setup.Model, store, () => Task.CompletedTask);
                var policy = new AgentAccessPolicyService(new(Path.Join(directory.Root, "policy.json")));
                setup.Model.ConfigureAgentPolicy(policy, headless);
                var host = new AgentAccessHost(
                    setup.Model,
                    Dispatcher.CurrentDispatcher,
                    gatewayOperations: operations,
                    policy: policy);
                McpClient client = null;
                try
                {
                    Complete(policy.SaveAsync(new()
                    {
                        Enabled = true,
                        Actions = AgentActionAccess.FullControl,
                        DataSharing = AgentDataSharing.Complete,
                    }, 0));
                    host.MarkReady();
                    Finish(host.SynchronizePolicyAsync());
                    client = Complete(Connect(host, "gateway parity"));
                    AgentSession owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    var tools = Complete(client.ListToolsAsync().AsTask());
                    var get = tools.Single(tool => tool.Name == "xmat_get_upstream_gateway").ProtocolTool;
                    var set = tools.Single(tool => tool.Name == "xmat_set_upstream_gateway").ProtocolTool;
                    var list = tools.Single(tool => tool.Name == "xmat_list_upstream_gateway_credentials").ProtocolTool;
                    Assert.True(get.Annotations.ReadOnlyHint);
                    Assert.True(list.Annotations.ReadOnlyHint);
                    Assert.False(set.Annotations.ReadOnlyHint);
                    Assert.True(set.Annotations.IdempotentHint);

                    JsonElement state = Payload(Complete(client.CallToolAsync(
                        "xmat_get_upstream_gateway",
                        new Dictionary<string, object>
                        {
                            ["captureId"] = added.CaptureId,
                        }).AsTask()));
                    Assert.Equal("Direct", state.GetProperty("settings").GetProperty("kind").GetString());
                    JsonElement credentials = Payload(Complete(client.CallToolAsync(
                        "xmat_list_upstream_gateway_credentials",
                        new Dictionary<string, object> { ["offset"] = 0 }).AsTask()));
                    Assert.Equal(
                        store.Descriptor.Id,
                        credentials.GetProperty("credentials")[0].GetProperty("id").GetGuid());
                    Assert.DoesNotContain(
                        MetadataCredentialStore.Canary,
                        credentials.GetRawText(),
                        StringComparison.Ordinal);

                    var arguments = new Dictionary<string, object>
                    {
                        ["captureId"] = added.CaptureId,
                        ["expectedRevision"] = added.Revision,
                        ["mode"] = "Upstream",
                        ["authentication"] = "Basic",
                        ["endpoint"] = store.Descriptor.Endpoint,
                        ["credentialId"] = store.Descriptor.Id,
                        ["connectTimeoutSeconds"] = 15,
                        ["idempotencyKey"] = "gateway-set",
                    };
                    JsonElement requested = RequestConfirmation(client, "xmat_set_upstream_gateway", arguments);
                    Guid operation = requested.GetProperty("id").GetGuid();
                    Assert.DoesNotContain(
                        MetadataCredentialStore.Canary,
                        host.Runtime.GetApprovalDetails(operation),
                        StringComparison.Ordinal);
                    ConfirmThroughClient(client, requested, accept: true);
                    Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                    Assert.Equal(AgentOperationState.Succeeded, host.Runtime.GetOperation(owner, operation).State);
                    JsonElement receipt = Payload(Complete(client.CallToolAsync(
                        "xmat_get_result",
                        new Dictionary<string, object>
                        {
                            ["operationId"] = operation,
                        }).AsTask()));
                    Assert.True(receipt.GetProperty("changed").GetBoolean());
                    Assert.Equal("Upstream", receipt.GetProperty("settings").GetProperty("kind").GetString());
                    Assert.DoesNotContain(
                        MetadataCredentialStore.Canary,
                        receipt.GetRawText(),
                        StringComparison.Ordinal);

                    JsonElement replay = Payload(Complete(client.CallToolAsync(
                        "xmat_set_upstream_gateway",
                        arguments).AsTask()));
                    Assert.Equal(operation, replay.GetProperty("id").GetGuid());
                    Assert.DoesNotContain(
                        MetadataCredentialStore.Canary,
                        replay.GetRawText(),
                        StringComparison.Ordinal);
                    long currentRevision = receipt.GetProperty("revision").GetInt64();
                    Dictionary<string, object> DirectArguments(long revision, string key) => new()
                    {
                        ["captureId"] = added.CaptureId,
                        ["expectedRevision"] = revision,
                        ["mode"] = "Direct",
                        ["authentication"] = "None",
                        ["connectTimeoutSeconds"] = 15,
                        ["idempotencyKey"] = key,
                    };

                    var stale = Complete(client.CallToolAsync(
                        "xmat_set_upstream_gateway",
                        DirectArguments(added.Revision, "gateway-stale")).AsTask());
                    Assert.True(stale.IsError);
                    Assert.Equal("SourceChanged", Payload(stale).GetProperty("error").GetString());

                    JsonElement ReadState() =>
                        Payload(Complete(client.CallToolAsync(
                            "xmat_get_upstream_gateway",
                            new Dictionary<string, object>
                            {
                                ["captureId"] = added.CaptureId,
                            }).AsTask()));
                    long ReadRevision() => ReadState().GetProperty("revision").GetInt64();
                    void AssertGatewayUnchanged()
                    {
                        JsonElement state = ReadState();
                        Assert.Equal("Upstream", state.GetProperty("settings").GetProperty("kind").GetString());
                        Assert.Equal(
                            receipt.GetProperty("settings").GetRawText(),
                            state.GetProperty("settings").GetRawText());
                    }
                    Assert.Equal(currentRevision, ReadRevision());
                    AssertGatewayUnchanged();

                    JsonElement denied = RequestConfirmation(
                        client,
                        "xmat_set_upstream_gateway",
                        DirectArguments(currentRevision, "gateway-denied"));
                    Guid deniedId = denied.GetProperty("id").GetGuid();
                    ConfirmThroughClient(client, denied, accept: false);
                    Finish(host.Runtime.WaitForCompletionAsync(owner, deniedId));
                    Assert.Equal(AgentOperationState.Denied, host.Runtime.GetOperation(owner, deniedId).State);
                    AssertGatewayUnchanged();

                    setup.Created[0].Proxy.IsRunning = true;
                    long runningRevision = ReadRevision();
                    Assert.NotEqual(currentRevision, runningRevision);
                    var startedStale = Complete(client.CallToolAsync(
                        "xmat_set_upstream_gateway",
                        DirectArguments(currentRevision, "gateway-started-stale")).AsTask());
                    Assert.True(startedStale.IsError);
                    Assert.Equal("SourceChanged", Payload(startedStale).GetProperty("error").GetString());

                    JsonElement running = RequestConfirmation(
                        client,
                        "xmat_set_upstream_gateway",
                        DirectArguments(runningRevision, "gateway-running"));
                    Guid runningId = running.GetProperty("id").GetGuid();
                    ConfirmThroughClient(client, running, accept: true);
                    Finish(host.Runtime.WaitForCompletionAsync(owner, runningId));
                    Assert.Equal(AgentOperationState.SourceChanged, host.Runtime.GetOperation(owner, runningId).State);
                    AssertGatewayUnchanged();
                    setup.Created[0].Proxy.IsRunning = false;
                    currentRevision = ReadRevision();

                    var reducedPolicy = policy.Current.Settings with
                    {
                        Actions = AgentActionAccess.InspectAndExport,
                    };
                    Complete(policy.SaveAsync(reducedPolicy, reducedPolicy.Revision));
                    Finish(host.SynchronizePolicyAsync());
                    var insufficient = Complete(client.CallToolAsync(
                        "xmat_set_upstream_gateway",
                        DirectArguments(currentRevision, "gateway-insufficient")).AsTask());
                    Assert.True(insufficient.IsError);
                    Assert.Equal("PermissionDenied", Payload(insufficient).GetProperty("error").GetString());
                    var restoredPolicy = policy.Current.Settings with
                    {
                        Actions = AgentActionAccess.FullControl,
                    };
                    Complete(policy.SaveAsync(restoredPolicy, restoredPolicy.Revision));
                    Finish(host.SynchronizePolicyAsync());

                    JsonElement revoked = RequestConfirmation(
                        client,
                        "xmat_set_upstream_gateway",
                        DirectArguments(currentRevision, "gateway-revoked"));
                    Guid revokedId = revoked.GetProperty("id").GetGuid();
                    Finish(host.RevokeAsync(owner.Id));
                    Assert.Equal(
                        AgentOperationState.Cancelled,
                        host.Runtime.GetOperations().Single(item => item.Id == revokedId).State);
                    Assert.Equal(1, store.ResolveCount);
                }
                finally
                {
                    if (client != null)
                    {
                        Finish(client.DisposeAsync().AsTask());
                    }
                    Finish(host.DisposeAsync().AsTask());
                    setup.Dispose();
                    Finish(policy.DisposeAsync().AsTask());
                }
            });
        }

        private sealed class MetadataCredentialStore : IGatewayCredentialStore
        {
            internal const string Canary = "gateway-password-canary";
            internal GatewayCredentialDescriptor Descriptor { get; } = new(
                Guid.Parse("73c4c9f3-6dd1-4ad4-a275-4c1ab81aef17"),
                "Synthetic",
                "https://127.0.0.1:18443",
                GatewayAuthenticationKind.Basic);
            internal int ResolveCount { get; private set; }

            public GatewayCredentialFailure Provision(
                string alias,
                GatewayEndpoint endpoint,
                string userName,
                ReadOnlySpan<char> password,
                out GatewayCredentialDescriptor descriptor)
            {
                descriptor = null;
                return GatewayCredentialFailure.StoreUnavailable;
            }

            public GatewayCredentialFailure List(out IReadOnlyList<GatewayCredentialDescriptor> descriptors)
            {
                descriptors = [Descriptor];
                return GatewayCredentialFailure.None;
            }

            public GatewayCredentialFailure Resolve(
                Guid id,
                GatewayEndpoint endpoint,
                out GatewayCredentialSnapshot snapshot)
            {
                ResolveCount++;
                if (id == Descriptor.Id &&
                    string.Equals(endpoint.Display, Descriptor.Endpoint, StringComparison.OrdinalIgnoreCase))
                {
                    snapshot = new(Descriptor, "synthetic-user", Canary.ToCharArray());
                    return GatewayCredentialFailure.None;
                }
                snapshot = null;
                return GatewayCredentialFailure.NotFound;
            }

            public GatewayCredentialFailure Remove(Guid id) => GatewayCredentialFailure.NotFound;
        }
    }
}
