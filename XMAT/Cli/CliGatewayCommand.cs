// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using ModelContextProtocol.Protocol;
using XMAT.AgentAccess;
using XMAT.AgentConnection;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.Cli
{
    internal static class CliGatewayCommand
    {
        private const int MaximumPasswordCharacters = 4096;
        private const int MaximumUserNameCharacters = 256;
        private static readonly FrozenSet<string> Options = new[]
        {
            "--instance", "--capture", "--revision", "--direct", "--upstream-proxy",
            "--upstream-credential", "--gateway-timeout-seconds", "--accept", "--alias",
            "--credential-stdin", "--credential",
        }.ToFrozenSet(StringComparer.Ordinal);
        private static readonly FrozenSet<string> Switches = new[]
        {
            "--direct", "--accept", "--credential-stdin",
        }.ToFrozenSet(StringComparer.Ordinal);

        internal static CliParseResult Parse(IReadOnlyList<string> args)
        {
            const string Command = CliCommands.Gateway;
            var arguments = new CliArguments();
            CliParseResult error = arguments.Read(args, Command, Options, switches: Switches);
            if (error != null)
            {
                return error;
            }
            if (arguments.HelpRequested)
            {
                return CliParseResult.Success(new CliRequest(CliCommands.Help, Topic: Command));
            }
            string action = string.Join(" ", arguments.Positionals);
            if (action is not ("get" or "set" or "credentials list" or "credentials add" or "credentials remove"))
            {
                return Invalid("gateway takes get, set, credentials list, credentials add or credentials remove.");
            }

            if (action == "get")
            {
                if (!TryGuid(arguments, "--instance", out Guid instanceId) ||
                    !TryGuid(arguments, "--capture", out Guid captureId) ||
                    arguments.Options.Keys.Any(option => option is not ("--instance" or "--capture")))
                {
                    return Invalid("gateway get requires --instance ID and --capture ID.");
                }
                return Success(new(action, instanceId, captureId));
            }

            if (action == "set")
            {
                if (arguments.Options.Keys.Any(option => option is not (
                    "--instance" or "--capture" or "--revision" or "--direct" or
                    "--upstream-proxy" or "--upstream-credential" or
                    "--gateway-timeout-seconds" or "--accept")))
                {
                    return Invalid("gateway set received an option that applies to another gateway action.");
                }
                if (!TryGuid(arguments, "--instance", out Guid instanceId) ||
                    !TryGuid(arguments, "--capture", out Guid captureId) ||
                    !TryLong(arguments, "--revision", out long revision) ||
                    !arguments.Options.ContainsKey("--accept"))
                {
                    return Invalid("gateway set requires --instance ID, --capture ID, --revision N and --accept.");
                }
                bool direct = arguments.Options.ContainsKey("--direct");
                arguments.Options.TryGetValue("--upstream-proxy", out string endpoint);
                if (direct == (endpoint != null))
                {
                    return Invalid("gateway set requires exactly one of --direct or --upstream-proxy.");
                }
                arguments.Options.TryGetValue("--upstream-credential", out string credentialText);
                Guid? credentialId = null;
                if (credentialText != null)
                {
                    if (!Guid.TryParse(credentialText, out Guid credential) || credential == Guid.Empty)
                    {
                        return Invalid("--upstream-credential takes a credential reference id.");
                    }
                    credentialId = credential;
                }
                if (direct && credentialId.HasValue)
                {
                    return Invalid("--upstream-credential applies only with --upstream-proxy.");
                }
                if (direct && arguments.Options.ContainsKey("--gateway-timeout-seconds"))
                {
                    return Invalid("--gateway-timeout-seconds applies only with --upstream-proxy.");
                }
                int timeout = UpstreamGatewayConfiguration.DefaultConnectTimeoutSeconds;
                if (arguments.Options.TryGetValue("--gateway-timeout-seconds", out string timeoutText) &&
                    (!int.TryParse(timeoutText, NumberStyles.None, CultureInfo.InvariantCulture, out timeout) ||
                        timeout is < UpstreamGatewayConfiguration.MinimumConnectTimeoutSeconds or
                            > UpstreamGatewayConfiguration.MaximumConnectTimeoutSeconds))
                {
                    return Invalid("--gateway-timeout-seconds takes a number from 1 to 60.");
                }
                CaptureGatewaySettings settings = direct
                    ? new(CaptureGatewayKind.Direct)
                    : new(
                        CaptureGatewayKind.Upstream,
                        endpoint,
                        credentialId.HasValue ? CaptureGatewayAuthentication.Basic : CaptureGatewayAuthentication.None,
                        credentialId,
                        timeout);
                if (!direct &&
                    !UpstreamGatewayConfiguration.TryCreate(
                        settings.Endpoint,
                        (GatewayAuthenticationKind)settings.Authentication,
                        settings.CredentialId,
                        settings.ConnectTimeoutSeconds,
                        out _,
                        out _))
                {
                    return Invalid(
                        "--upstream-proxy needs an explicit HTTP(S) host and port with no credentials, path, query or fragment; Basic credentials require HTTPS.");
                }
                return Success(new(action, instanceId, captureId, revision, settings, Accept: true));
            }

            if (action == "credentials list")
            {
                if (arguments.Options.Count != 0)
                {
                    return Invalid("gateway credentials list takes no options.");
                }
                return Success(new(action));
            }

            if (action == "credentials add")
            {
                if (!arguments.Options.TryGetValue("--alias", out string alias) ||
                    !arguments.Options.TryGetValue("--upstream-proxy", out string endpoint) ||
                    arguments.Options.Keys.Any(option => option is not (
                        "--alias" or "--upstream-proxy" or "--credential-stdin")))
                {
                    return Invalid("gateway credentials add requires --alias and --upstream-proxy.");
                }
                if (!GatewayEndpoint.TryCreate(endpoint, out GatewayEndpoint credentialEndpoint) ||
                    !credentialEndpoint.IsTls)
                {
                    return Invalid("gateway credentials add requires an explicit HTTPS gateway host and port.");
                }
                return Success(new(
                    action,
                    Settings: new(CaptureGatewayKind.Upstream, endpoint),
                    Alias: alias,
                    CredentialFromStandardInput: arguments.Options.ContainsKey("--credential-stdin")));
            }

            if (!TryGuid(arguments, "--credential", out Guid removeId) || !arguments.Options.ContainsKey("--accept") ||
                arguments.Options.Keys.Any(option => option is not ("--credential" or "--accept")))
            {
                return Invalid("gateway credentials remove requires --credential ID and --accept.");
            }
            return Success(new(action, Accept: true, CredentialId: removeId));
        }

        internal static async Task<CliReport> RunAsync(
            CliGatewayRequest request,
            string runId,
            CliConsole console,
            string gatewayStorageRoot,
            CancellationToken cancellationToken)
        {
            var report = new CliReport(CliCommands.Gateway, runId);
            try
            {
                if (request.Action == "credentials list")
                {
                    var store = Store(gatewayStorageRoot);
                    GatewayCredentialFailure failure =
                        store.List(out IReadOnlyList<GatewayCredentialDescriptor> credentials);
                    if (failure != GatewayCredentialFailure.None)
                    {
                        throw new InvalidOperationException("The protected gateway credential store is unavailable.");
                    }
                    report.Gateway = AgentJson.Encode(new
                    {
                        action = request.Action,
                        credentials = credentials.Select(Metadata).ToArray(),
                    });
                }
                else if (request.Action == "credentials add")
                {
                    await AddCredentialAsync(request, report, console, gatewayStorageRoot, cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (request.Action == "credentials remove")
                {
                    RemoveCredential(request, report, gatewayStorageRoot);
                }
                else
                {
                    await RunRemoteAsync(request, report, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                report.Cancel();
            }
            catch (CredentialInputException)
            {
                FailInvalidCredentialInput(report);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                report.Fail(
                    CliExitCodes.Prerequisite,
                    "gateway.unavailable",
                    "The gateway operation could not be completed.");
            }
            return report;
        }

        private static async Task RunRemoteAsync(
            CliGatewayRequest request,
            CliReport report,
            CancellationToken cancellationToken)
        {
            var instances = new AgentInstanceDirectory(
                Path.Join(AppContext.BaseDirectory, "XboxMultiplayerAnalysisTool.exe"));
            var selection = instances.Select(request.InstanceId);
            if (selection.Failure != AgentDiscoveryFailure.None)
            {
                throw new InvalidOperationException("The selected Agent Access host is unavailable.");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await using var client = await AgentHostConnection.ConnectAsync(
                AppContext.BaseDirectory,
                selection.Instance,
                timeout.Token,
                request.Accept
                    ? (_, _) => ValueTask.FromResult(new ElicitResult
                    {
                        Action = "accept",
                        Content = new Dictionary<string, JsonElement>
                        {
                            ["accept"] = AgentJson.Encode(true),
                        },
                    })
                    : null);

            if (request.Action == "get")
            {
                report.Gateway = Payload(await client.CallToolAsync(
                    "xmat_get_upstream_gateway",
                    new Dictionary<string, object>
                    {
                        ["captureId"] = request.CaptureId,
                    },
                    cancellationToken: timeout.Token));
                return;
            }

            CaptureGatewaySettings settings = request.Settings;
            JsonElement submitted = Payload(await client.CallToolAsync(
                "xmat_set_upstream_gateway",
                new Dictionary<string, object>
                {
                    ["captureId"] = request.CaptureId,
                    ["expectedRevision"] = request.ExpectedRevision,
                    ["mode"] = settings.Kind.ToString(),
                    ["authentication"] = settings.Authentication.ToString(),
                    ["idempotencyKey"] = "cli-gateway-" + Guid.NewGuid().ToString("N"),
                    ["credentialId"] = settings.CredentialId,
                    ["connectTimeoutSeconds"] = settings.ConnectTimeoutSeconds,
                    ["endpoint"] = settings.Endpoint,
                },
                cancellationToken: timeout.Token));
            Guid operationId = submitted.GetProperty("id").GetGuid();
            if (submitted.TryGetProperty("confirmation", out JsonElement confirmation))
            {
                Payload(await client.CallToolAsync(
                    "xmat_confirm_operation",
                    new Dictionary<string, object>
                    {
                        ["operationId"] = operationId,
                        ["confirmationToken"] = confirmation.GetProperty("confirmationToken").GetString(),
                        ["accept"] = true,
                    },
                    cancellationToken: timeout.Token));
            }

            while (true)
            {
                JsonElement operation = Payload(await client.CallToolAsync(
                    "xmat_get_operation",
                    new Dictionary<string, object> { ["operationId"] = operationId },
                    cancellationToken: timeout.Token));
                string state = operation.GetProperty("state").GetString();
                if (state == "Succeeded")
                {
                    report.Gateway = Payload(await client.CallToolAsync(
                        "xmat_get_result",
                        new Dictionary<string, object> { ["operationId"] = operationId },
                        cancellationToken: timeout.Token));
                    return;
                }
                if (state == "AwaitingApproval")
                {
                    report.Gateway = operation;
                    report.Fail(
                        CliExitCodes.Prerequisite,
                        "gateway.approval-required",
                        "The connected host requires approval that this CLI session cannot grant.");
                    return;
                }
                if (state is not ("Queued" or "Running" or "CancellationRequested" or "AwaitingConfirmation"))
                {
                    report.Gateway = operation;
                    report.Fail(
                        CliExitCodes.Prerequisite,
                        "gateway.set-failed",
                        "The host did not change the gateway configuration.");
                    return;
                }
                await Task.Delay(50, timeout.Token).ConfigureAwait(false);
            }
        }

        private static async Task AddCredentialAsync(
            CliGatewayRequest request,
            CliReport report,
            CliConsole console,
            string gatewayStorageRoot,
            CancellationToken cancellationToken)
        {
            if (!GatewayEndpoint.TryCreate(request.Settings.Endpoint, out GatewayEndpoint endpoint) || !endpoint.IsTls)
            {
                report.Fail(
                    CliExitCodes.Usage,
                    "gateway.credential.invalid-endpoint",
                    "Basic credentials require an explicit HTTPS gateway endpoint and port.");
                return;
            }
            if (!GatewayCredentialStore.IsValidAlias(request.Alias))
            {
                FailInvalidCredentialInput(report);
                return;
            }
            if (request.CredentialFromStandardInput != console.IsInputRedirected)
            {
                report.Fail(
                    CliExitCodes.Usage,
                    "gateway.credential.stdin-required",
                    "Use --credential-stdin exactly when standard input is redirected.");
                return;
            }
            using CredentialInputReader input = request.CredentialFromStandardInput
                ? new CredentialInputReader(console.CredentialInput ?? Console.OpenStandardInput())
                : null;
            using SensitiveCharBuffer userName = await ReadUserNameAsync(
                request.CredentialFromStandardInput,
                console,
                input,
                cancellationToken).ConfigureAwait(false);
            using SensitiveCharBuffer password = await ReadPasswordAsync(
                request.CredentialFromStandardInput,
                console,
                input,
                cancellationToken).ConfigureAwait(false);
            GatewayCredentialFailure failure = Store(gatewayStorageRoot).Provision(
                request.Alias,
                endpoint,
                userName.Written,
                password.Written,
                out GatewayCredentialDescriptor descriptor);
            if (failure == GatewayCredentialFailure.Invalid)
            {
                FailInvalidCredentialInput(report);
                return;
            }
            if (failure != GatewayCredentialFailure.None)
            {
                report.Fail(
                    CredentialFailureExitCode(failure),
                    "gateway.credential.failed",
                    "The protected gateway credential was not created.");
                return;
            }
            report.Gateway = AgentJson.Encode(new
            {
                action = request.Action,
                credential = Metadata(descriptor),
            });
        }

        internal static int CredentialFailureExitCode(GatewayCredentialFailure failure) =>
            failure == GatewayCredentialFailure.Invalid ? CliExitCodes.Usage : CliExitCodes.Prerequisite;

        private static void RemoveCredential(CliGatewayRequest request, CliReport report, string gatewayStorageRoot)
        {
            var instances = new AgentInstanceDirectory(
                Path.Join(AppContext.BaseDirectory, "XboxMultiplayerAnalysisTool.exe"));
            if (instances.Read().Count != 0)
            {
                report.Fail(
                    CliExitCodes.Conflict,
                    "gateway.credential.host-active",
                    "Stop local XMAT Agent Access hosts before removing a credential reference.");
                return;
            }
            if (SettingsReference(request.CredentialId.Value, gatewayStorageRoot))
            {
                report.Fail(
                    CliExitCodes.Conflict,
                    "gateway.credential.in-use",
                    "The credential is still referenced by a saved capture configuration.");
                return;
            }
            GatewayCredentialFailure failure = Store(gatewayStorageRoot).Remove(request.CredentialId.Value);
            if (failure != GatewayCredentialFailure.None)
            {
                report.Fail(
                    CliExitCodes.Prerequisite,
                    "gateway.credential.remove-failed",
                    "The protected gateway credential was not removed.");
                return;
            }
            report.Gateway = AgentJson.Encode(new
            {
                action = request.Action,
                credentialId = request.CredentialId,
                removed = true,
            });
        }

        private static async Task<SensitiveCharBuffer> ReadPasswordAsync(
            bool fromStandardInput,
            CliConsole console,
            CredentialInputReader input,
            CancellationToken cancellationToken)
        {
            var password = new SensitiveCharBuffer(MaximumPasswordCharacters);
            try
            {
                if (fromStandardInput)
                {
                    bool carriageReturn = false;
                    while (true)
                    {
                        int read = await input.ReadAsync(
                            password.PendingCharacter,
                            cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }
                        char character = password.PendingValue;
                        if (carriageReturn)
                        {
                            password.ClearPending();
                            if (character != '\n')
                            {
                                throw new CredentialInputException();
                            }
                            break;
                        }
                        if (character == '\n')
                        {
                            password.ClearPending();
                            break;
                        }
                        if (character == '\r')
                        {
                            password.ClearPending();
                            carriageReturn = true;
                            continue;
                        }
                        if (!password.CommitPending())
                        {
                            throw new CredentialInputException();
                        }
                    }
                    if (password.Length == 0)
                    {
                        throw new CredentialInputException();
                    }
                    return password;
                }

                console.Error.Write("Gateway password: ");
                while (true)
                {
                    ConsoleKeyInfo key = await ReadKeyAsync(console, cancellationToken).ConfigureAwait(false);
                    if (key.Key == ConsoleKey.Enter)
                    {
                        console.Error.WriteLine();
                        break;
                    }
                    if (key.Key == ConsoleKey.Backspace)
                    {
                        password.RemoveLast();
                        continue;
                    }
                    if (key.KeyChar == '\0')
                    {
                        continue;
                    }
                    if (char.IsControl(key.KeyChar))
                    {
                        throw new CredentialInputException();
                    }
                    if (!password.TryAppend(key.KeyChar))
                    {
                        throw new CredentialInputException();
                    }
                }
                if (password.Length == 0)
                {
                    throw new CredentialInputException();
                }
                return password;
            }
            catch
            {
                password.Dispose();
                throw;
            }
        }

        private static async Task<SensitiveCharBuffer> ReadUserNameAsync(
            bool fromStandardInput,
            CliConsole console,
            CredentialInputReader input,
            CancellationToken cancellationToken)
        {
            var characters = new SensitiveCharBuffer(MaximumUserNameCharacters);
            try
            {
                if (!fromStandardInput)
                {
                    console.Error.Write("Gateway user name: ");
                }
                if (fromStandardInput)
                {
                    bool carriageReturn = false;
                    while (true)
                    {
                        int read = await input.ReadAsync(
                            characters.PendingCharacter,
                            cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }
                        char character = characters.PendingValue;
                        if (carriageReturn)
                        {
                            characters.ClearPending();
                            if (character != '\n')
                            {
                                throw new CredentialInputException();
                            }
                            break;
                        }
                        if (character == '\n')
                        {
                            characters.ClearPending();
                            break;
                        }
                        if (character == '\r')
                        {
                            characters.ClearPending();
                            carriageReturn = true;
                            continue;
                        }
                        if (!characters.CommitPending())
                        {
                            throw new CredentialInputException();
                        }
                    }
                }
                else
                {
                    while (true)
                    {
                        ConsoleKeyInfo key = await ReadKeyAsync(console, cancellationToken).ConfigureAwait(false);
                        if (key.Key == ConsoleKey.Enter)
                        {
                            console.Error.WriteLine();
                            break;
                        }
                        if (key.Key == ConsoleKey.Backspace)
                        {
                            if (characters.RemoveLast() && !console.IsErrorRedirected)
                            {
                                console.Error.Write("\b \b");
                            }
                            continue;
                        }
                        if (key.KeyChar == '\0')
                        {
                            continue;
                        }
                        if (char.IsControl(key.KeyChar))
                        {
                            throw new CredentialInputException();
                        }
                        if (!characters.TryAppend(key.KeyChar))
                        {
                            throw new CredentialInputException();
                        }
                        if (!console.IsErrorRedirected)
                        {
                            console.Error.Write(key.KeyChar);
                        }
                    }
                }
                if (characters.Length == 0 || characters.Written.Contains(':') || !IsValidUserName(characters.Written))
                {
                    throw new CredentialInputException();
                }
                return characters;
            }
            catch
            {
                characters.Dispose();
                throw;
            }
        }

        private static bool IsValidUserName(ReadOnlySpan<char> value)
        {
            foreach (char character in value)
            {
                if (char.IsControl(character) || character > byte.MaxValue)
                {
                    return false;
                }
            }
            return true;
        }

        private static ValueTask<ConsoleKeyInfo> ReadKeyAsync(
            CliConsole console,
            CancellationToken cancellationToken) => console.ReadCredentialKey(cancellationToken);

        internal static async ValueTask<ConsoleKeyInfo> ReadConsoleKeyAsync(CancellationToken cancellationToken)
        {
            while (!Console.KeyAvailable)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return Console.ReadKey(intercept: true);
        }

        private static void FailInvalidCredentialInput(CliReport report) =>
            report.Fail(
                CliExitCodes.Usage,
                "gateway.credential.invalid-input",
                "The gateway credential input is invalid.");

        private static GatewayCredentialStore Store(string gatewayStorageRoot) =>
            new GatewayCredentialStore(
                gatewayStorageRoot == null ? null : Path.Join(gatewayStorageRoot, "GatewayCredentials"));

        private static GatewayCredentialMetadata Metadata(GatewayCredentialDescriptor descriptor) =>
            new(
                descriptor.Id,
                descriptor.Alias,
                descriptor.Endpoint,
                (CaptureGatewayAuthentication)descriptor.Authentication);

        private static bool SettingsReference(Guid id, string gatewayStorageRoot)
        {
            string path = gatewayStorageRoot == null
                ? GatewayCredentialStore.DefaultApplicationSettingsPath
                : Path.Join(gatewayStorageRoot, "app-settings.json");
            try
            {
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length > 4 * 1024 * 1024)
                {
                    return true;
                }
                using JsonDocument document = JsonDocument.Parse(stream);
                return ContainsReference(document.RootElement, id);
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                return true;
            }
        }

        private static bool ContainsReference(JsonElement element, Guid id)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, "GatewayCredentialId", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.String &&
                        property.Value.TryGetGuid(out Guid value) &&
                        value == id)
                    {
                        return true;
                    }
                    if (ContainsReference(property.Value, id))
                    {
                        return true;
                    }
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (ContainsReference(item, id))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static JsonElement Payload(CallToolResult result)
        {
            if (result.IsError == true || !result.StructuredContent.HasValue)
            {
                throw new InvalidOperationException("The Agent Access request failed.");
            }
            return result.StructuredContent.Value;
        }

        private static bool TryGuid(CliArguments arguments, string option, out Guid value)
        {
            value = Guid.Empty;
            return arguments.Options.TryGetValue(option, out string text) && Guid.TryParse(text, out value) &&
                value != Guid.Empty;
        }

        private static bool TryLong(CliArguments arguments, string option, out long value)
        {
            value = 0;
            return arguments.Options.TryGetValue(option, out string text) &&
                long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
                value > 0;
        }

        private static CliParseResult Success(CliGatewayRequest gateway) =>
            CliParseResult.Success(new CliRequest(CliCommands.Gateway, Gateway: gateway));

        private static CliParseResult Invalid(string message) =>
            CliParseResult.UsageError(CliCommands.Gateway, "cli.usage.invalid-value", message);
    }

    internal sealed class SensitiveCharBuffer : IDisposable
    {
        private char[] _buffer;
        private readonly int _maximum;
        private int _length;

        internal SensitiveCharBuffer(int maximum)
        {
            if (maximum <= 0 || maximum == int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(maximum));
            }
            _maximum = maximum;
            _buffer = new char[maximum + 1];
        }

        internal int Length => _length;

        internal ReadOnlySpan<char> Written => Buffer.AsSpan(0, _length);

        internal Memory<char> PendingCharacter => Buffer.AsMemory(_length, 1);

        internal char PendingValue => Buffer[_length];

        internal bool TryAppend(char character)
        {
            if (_length == _maximum)
            {
                return false;
            }
            Buffer[_length++] = character;
            return true;
        }

        internal bool CommitPending()
        {
            if (_length == _maximum)
            {
                ClearPending();
                return false;
            }
            _length++;
            return true;
        }

        internal void ClearPending()
        {
            Buffer[_length] = '\0';
        }

        internal bool RemoveLast()
        {
            if (_length == 0)
            {
                return false;
            }
            Buffer[--_length] = '\0';
            return true;
        }

        public void Dispose()
        {
            char[] buffer = Interlocked.Exchange(ref _buffer, null);
            if (buffer != null)
            {
                Array.Clear(buffer);
            }
            _length = 0;
        }

        private char[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(SensitiveCharBuffer));
    }

    internal sealed class CredentialInputException : Exception
    {
    }

    internal sealed class CredentialDecoderFallback : DecoderFallback
    {
        internal static CredentialDecoderFallback Instance { get; } = new();

        public override int MaxCharCount => 0;

        public override DecoderFallbackBuffer CreateFallbackBuffer() => new CredentialDecoderFallbackBuffer();
    }

    internal sealed class CredentialDecoderFallbackBuffer : DecoderFallbackBuffer
    {
        public override int Remaining => 0;

        public override bool Fallback(byte[] bytesUnknown, int index)
        {
            Array.Clear(bytesUnknown);
            throw new CredentialInputException();
        }

        public override char GetNextChar() => '\0';

        public override bool MovePrevious() => false;
    }

    internal sealed class CredentialInputReader : IDisposable
    {
        private readonly record struct ReadResult(int Count, Exception Error);

        private const uint ThreadTerminate = 0x0001;
        private const int ErrorNotFound = 1168;
        private static readonly TimeSpan CancellationDeadline = TimeSpan.FromSeconds(2);

        [TestSeam]
        internal static Func<SafeWaitHandle, int>
            CancelSynchronousIoOverride { get; set; }

        private readonly Stream _stream;
        private readonly Decoder _decoder;
        private readonly char[] _scratch = new char[2];
        private readonly byte[] _readBuffer = new byte[1];
        private readonly object _readGate = new();
        private readonly AutoResetEvent _readRequested = new(false);
        private readonly ManualResetEventSlim _readerReady = new();
        private readonly Thread _readerThread;
        private SafeWaitHandle _readerHandle;
        private TaskCompletionSource<ReadResult> _pendingRead;
        private Task _lastReadTask = Task.CompletedTask;
        private Exception _readerStartupFailure;
        private bool _stopReader;
        private bool _disposed;
        private bool _ended;
        private bool _firstCharacter = true;

        internal CredentialInputReader(Stream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            Encoding strictEncoding =
                (Encoding)new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).Clone();
            strictEncoding.DecoderFallback = CredentialDecoderFallback.Instance;
            _decoder = strictEncoding.GetDecoder();
            _readerThread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "XMAT credential input",
            };
            _readerThread.Start();
            _readerReady.Wait();
            if (_readerStartupFailure != null)
            {
                Dispose();
                throw new InvalidOperationException(
                    "The credential input reader could not start.",
                    _readerStartupFailure);
            }
        }

        internal async ValueTask<int> ReadAsync(Memory<char> output, CancellationToken cancellationToken)
        {
            if (output.IsEmpty)
            {
                throw new ArgumentException("A credential input character needs storage.", nameof(output));
            }
            if (_ended)
            {
                return 0;
            }
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
                bool flush = read == 0;
                try
                {
                    int characters;
                    _decoder.Convert(_readBuffer.AsSpan(0, read), _scratch, flush, out _, out characters, out _);
                    if (characters != 0)
                    {
                        if (characters != 1 || char.IsSurrogate(_scratch[0]))
                        {
                            throw new CredentialInputException();
                        }
                        char character = _scratch[0];
                        if (_firstCharacter)
                        {
                            _firstCharacter = false;
                            if (character == '\uFEFF')
                            {
                                continue;
                            }
                        }
                        output.Span[0] = character;
                        return 1;
                    }
                    if (flush)
                    {
                        _ended = true;
                        return 0;
                    }
                }
                finally
                {
                    Array.Clear(_scratch);
                    Array.Clear(_readBuffer);
                }
            }
        }

        public void Dispose()
        {
            Task pending;
            lock (_readGate)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                _stopReader = true;
                pending = _pendingRead?.Task ?? (_lastReadTask.IsCompleted ? null : _lastReadTask);
            }
            if (pending != null && !pending.IsCompleted)
            {
                if (!CancelPendingRead(pending))
                {
                    TerminateForUncancelledRead();
                }
            }
            _readRequested.Set();
            _readerThread.Join();
            _readerHandle?.Dispose();
            _readRequested.Dispose();
            _readerReady.Dispose();
            _decoder.Reset();
            Array.Clear(_readBuffer);
            Array.Clear(_scratch);
            _ended = true;
        }

        private async Task<int> ReadByteAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource<ReadResult> completion;
            lock (_readGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_pendingRead != null && !_pendingRead.Task.IsCompleted)
                {
                    throw new InvalidOperationException("A credential input read is already active.");
                }
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingRead = completion;
                _lastReadTask = completion.Task;
                Array.Clear(_readBuffer);
            }
            _readRequested.Set();
            using CancellationTokenRegistration registration =
                cancellationToken.Register(
                    static state =>
                    {
                        var reader = (CredentialInputReader)state;
                        Task pending;
                        lock (reader._readGate)
                        {
                            pending = reader._pendingRead?.Task;
                        }
                        if (pending != null)
                        {
                            if (!reader.CancelPendingRead(pending))
                            {
                                TerminateForUncancelledRead();
                            }
                        }
                    },
                    this);
            ReadResult result = await completion.Task.ConfigureAwait(false);
            lock (_readGate)
            {
                if (ReferenceEquals(_pendingRead, completion))
                {
                    _pendingRead = null;
                }
            }
            if (cancellationToken.IsCancellationRequested || result.Error != null)
            {
                Array.Clear(_readBuffer);
                cancellationToken.ThrowIfCancellationRequested();
                ExceptionDispatchInfo.Capture(result.Error).Throw();
            }
            return result.Count;
        }

        private void ReadLoop()
        {
            try
            {
                _readerHandle = NativeMethods.OpenThread(ThreadTerminate, false, NativeMethods.GetCurrentThreadId());
                if (_readerHandle.IsInvalid)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                _readerStartupFailure = exception;
                _readerReady.Set();
                return;
            }
            _readerReady.Set();

            while (true)
            {
                _readRequested.WaitOne();
                TaskCompletionSource<ReadResult> completion;
                lock (_readGate)
                {
                    if (_stopReader)
                    {
                        return;
                    }
                    completion = _pendingRead;
                }
                if (completion == null)
                {
                    continue;
                }
                try
                {
                    int count = _stream.Read(_readBuffer, 0, 1);
                    completion.TrySetResult(new(count, null));
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    completion.TrySetResult(new(0, exception));
                }
            }
        }

        private bool CancelPendingRead(Task pending)
        {
            var elapsed = Stopwatch.StartNew();
            while (!pending.IsCompleted)
            {
                if (elapsed.Elapsed >= CancellationDeadline)
                {
                    return false;
                }
                int error;
                try
                {
                    error = CancelSynchronousIoOverride?.Invoke(_readerHandle) ?? CancelSynchronousIo(_readerHandle);
                }
                catch (ObjectDisposedException)
                {
                    return true;
                }
                if (error != 0 && error != ErrorNotFound)
                {
                    return false;
                }
                if (!pending.IsCompleted)
                {
                    Thread.Sleep(1);
                }
            }
            return true;
        }

        private static int CancelSynchronousIo(SafeWaitHandle thread) =>
            NativeMethods.CancelSynchronousIo(thread) ? 0 : Marshal.GetLastWin32Error();

        private static void TerminateForUncancelledRead()
        {
            Environment.Exit(CliExitCodes.Cancelled);
            throw new OperationCanceledException();
        }

        private static class NativeMethods
        {
            [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
            internal static extern SafeWaitHandle OpenThread(
                uint desiredAccess,
                [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
                uint threadId);

            [DllImport("kernel32.dll", ExactSpelling = true)]
            internal static extern uint GetCurrentThreadId();

            [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool CancelSynchronousIo(SafeWaitHandle thread);
        }
    }
}
