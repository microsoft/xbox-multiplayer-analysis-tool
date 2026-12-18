// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using XMAT.AgentAccess;
using XMAT.ApplicationServices;
using XMAT.Cli;
using XMAT.DataAbstractionLayer;
using XMAT.Hosting;
using XMAT.Models;
using XMAT.NetworkTrace;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests
{
    // Executed only from an owned test installation, never a production startup bypass.
    internal static class TestAgentHostProgram
    {
        internal const string DirectoryPrefix = "XMAT.AgentHost.Tests.";
        internal const string RuntimeDiagnosticsName = "runtime.log";
        internal const string CancelAttemptsPrefix = "cancel-attempts=";
        internal static string StateDirectory(string installation) => Path.Combine(installation, "HostState");

        [STAThread]
        private static int Main(string[] args)
        {
            if (args is ["--test-credential-terminal", string root, string canary, string cancelError])
            {
                return RunTerminalCredentialCancellationAsync(
                    root,
                    canary,
                    int.Parse(cancelError, System.Globalization.CultureInfo.InvariantCulture)).GetAwaiter().GetResult();
            }
            var installation = AppContext.BaseDirectory;
            if (!new DirectoryInfo(installation).Name.StartsWith(DirectoryPrefix, StringComparison.Ordinal) ||
                !File.Exists(Path.Combine(installation, "test-owned.marker")))
                return 2;
            var state = StateDirectory(installation);
            if (args is ["--test-launch"])
                return LaunchAsync(installation, state).GetAwaiter().GetResult();
            Directory.CreateDirectory(state);
            using var diagnostics = new TextWriterTraceListener(Path.Combine(state, RuntimeDiagnosticsName));
            Trace.Listeners.Add(diagnostics);
            Trace.AutoFlush = true;
            if (args is ["--test-runtime-failure"])
                return ApplicationDispatch.RunRuntime(_ => throw new InvalidOperationException("Synthetic private startup detail."));
            if (!AgentHostArguments.TryParse(args, out var host))
                return 2;
            HeadlessStorage.Configure(Path.Combine(state, "Application"));
            var policy = new AgentAccessPolicyService(new(Path.Combine(state, "policy.json")));
            try
            {
                return StatefulAgentHost.Run(host, dispatcher => new(
                    dispatcher, host.Mode, new CaptureAppModel(dispatcher), policy,
                    initializeDatabase: InitializeDatabase,
                    initializeMethods: (_, _) => { },
                    loadPreferences: _ => { },
                    analyzers: Array.Empty<ICaptureAnalyzer>(), shutdownMethods: () => { },
                    instances: new(Environment.ProcessPath, Path.Combine(state, "instances")),
                    instanceId: host.InstanceId), async runtime =>
                    {
                        var dispatcherThread = Environment.CurrentManagedThreadId;
                        var callback = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                        await Task.Run(() => PublicUtilities.SafeInvoke(() => callback.SetResult(Environment.CurrentManagedThreadId)));
                        var publishedThread = await callback.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        var observationPath = Path.Combine(state, "observed.json");
                        var stagedObservationPath = observationPath + ".tmp";
                        File.WriteAllText(stagedObservationPath, JsonSerializer.Serialize(new
                        {
                            hasApplication = Application.Current != null,
                            dispatcherThread,
                            publishedThread,
                            sta = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA,
                            proxyInitialized = WebServiceProxy.IsInitialized,
                            devices = runtime.Model.CaptureDeviceContexts.Count,
                            windows = CountWindows(),
                            webViewLoaded = AppDomain.CurrentDomain.GetAssemblies().Any(assembly =>
                                assembly.GetName().Name.Contains("WebView", StringComparison.OrdinalIgnoreCase))
                        }));
                        File.Move(stagedObservationPath, observationPath);
                    });
            }
            finally { policy.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }

        private static async Task<int>
            RunTerminalCredentialCancellationAsync(string root, string canary, int cancelError)
        {
            int attempts = 0;
            CredentialInputReader.CancelSynchronousIoOverride = _ =>
            {
                Interlocked.Increment(ref attempts);
                return cancelError;
            };
            AppDomain.CurrentDomain.ProcessExit +=
                (_, _) => Console.Error.WriteLine(
                    CancelAttemptsPrefix +
                    Volatile.Read(ref attempts).ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var input = new NeverEndingCredentialStream(canary);
            using var output = new MemoryStream();
            using var error = new StringWriter();
            var console = new CliConsole(
                output,
                error,
                credentialInput: input,
                isInputRedirected: true,
                isErrorRedirected: true);
            CliParseResult parsed = CliCommandLine.Parse(
            [
                "gateway",
                "credentials",
                "add",
                "--alias",
                "xmat-test-" + Guid.NewGuid().ToString("N"),
                "--upstream-proxy",
                "https://127.0.0.1:18443",
                "--credential-stdin",
            ]);
            if (!parsed.Succeeded)
            {
                return 92;
            }
            using var cancellation = new CancellationTokenSource();
            Task<CliReport> running =
                CliGatewayCommand.RunAsync(
                    parsed.Request.Gateway,
                    "terminal-cancellation",
                    console,
                    root,
                    cancellation.Token);
            await input.Started.WaitAsync(TimeSpan.FromSeconds(5));
            await cancellation.CancelAsync();
            _ = await running.WaitAsync(TimeSpan.FromSeconds(5));
            return 91;
        }

        private static int CountWindows()
        {
            var count = 0;
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out var process);
                if (process == Environment.ProcessId)
                    count++;
                return true;
            }, IntPtr.Zero);
            return count;
        }

        private sealed class NeverEndingCredentialStream(string canary) : Stream
        {
            private readonly byte _canary = Encoding.UTF8.GetBytes(canary)[0];
            private readonly ManualResetEventSlim _release = new();
            private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Started => _started.Task;

            public override int Read(byte[] buffer, int offset, int count)
            {
                buffer[offset] = _canary;
                _started.TrySetResult();
                _release.Wait();
                return 1;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _release.Set();
                    _release.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private delegate bool WindowCallback(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        private static void InitializeDatabase(CaptureAppModel model)
        {
            var database = new SqLtDatabase();
            database.Initialize();
            model.ActiveDatabase = database;
            model.CaptureDevicesTable = CaptureDatabaseSchema.CreateDevices(database);
            WebServiceCaptureMethod.CreateDataTable(database);
            NetworkTraceCaptureMethod.CreateDataTable(database);
        }

        private static async Task<int> LaunchAsync(string installation, string state)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var report = await CliAgentCommand.RunAsync(new("start"), Guid.NewGuid().ToString("N"), timeout.Token,
                installation, new(Path.Combine(state, "policy.json")),
                new(Path.Combine(installation, "XboxMultiplayerAnalysisTool.exe"), Path.Combine(state, "instances")));
            CliApplication.Write(new(Console.OpenStandardOutput(), Console.Error), report);
            return report.ExitCode;
        }
    }
}
