// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;
using XMAT.Cli;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;

namespace XMAT.Tests.Cli
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class XmatGatewayCredentialTests
    {
        private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(20);

        [Fact]
        public void CredentialInputBufferIsBoundedAndClearsRemovedAndOwnedCharacters()
        {
            var input = new SensitiveCharBuffer(3);
            Assert.True(input.TryAppend('a'));
            Assert.True(input.TryAppend('b'));
            Assert.True(input.TryAppend('c'));
            Assert.False(input.TryAppend('d'));
            input.PendingCharacter.Span[0] = 'd';
            Assert.False(input.CommitPending());
            Assert.Equal('\0', Storage(input)[3]);
            input.RemoveLast();

            char[] storage = Storage(input);
            Assert.Equal('\0', storage[2]);
            Assert.Equal(4, storage.Length);

            input.Dispose();

            Assert.All(storage, character => Assert.Equal('\0', character));
        }

        [Fact]
        public async Task InvalidAliasIsRejectedBeforePromptOrInputRead()
        {
            using var directory = new CliTestDirectory();
            using var input = new ThrowingCredentialStream();
            using var output = new MemoryStream();
            using var error = new StringWriter();
            int exitCode = await CliApplication.RunAsync(
                Command(" bad alias "),
                new CliConsole(output, error, credentialInput: input, isInputRedirected: true, isErrorRedirected: true),
                directory.Root);

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.False(input.ReadAttempted);
            Assert.DoesNotContain("Gateway user name", error.ToString(), StringComparison.Ordinal);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [Fact]
        public async Task InvalidCredentialInputReturnsUsageWithoutEchoOrPublication()
        {
            const string UserCanary = "gateway-user-canary";
            const string PasswordCanary = "gateway-password-canary-1234567890";
            using var directory = new CliTestDirectory();
            (int exitCode, JsonElement report, string stdout, string stderr) =
                await RunInProcessAsync(
                    directory.Root,
                    "valid alias",
                    new MemoryStream(Encoding.UTF8.GetBytes(UserCanary + "\n" + PasswordCanary + "€\n")));

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.Equal(
                new[] { "gateway.credential.invalid-input" },
                report.GetProperty("errors").EnumerateArray().Select(error => error.GetProperty("code").GetString()));
            Assert.DoesNotContain(UserCanary, stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordCanary, stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(UserCanary, stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordCanary, stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(UserCanary, report.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordCanary, report.GetRawText(), StringComparison.Ordinal);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [Theory]
        [InlineData("user\npass\rword\n")]
        [InlineData("user\rname\npass\n")]
        public async Task EmbeddedCarriageReturnIsRejected(string input)
        {
            using var directory = new CliTestDirectory();

            var (exitCode, _, _, _) = await RunInProcessAsync(
                directory.Root,
                "invalid carriage return",
                new MemoryStream(Encoding.UTF8.GetBytes(input)));

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [Theory]
        [InlineData("user\r\npass\r\n")]
        [InlineData("user\r\npass\r")]
        public async Task CrLfAndTrailingCarriageReturnAreAccepted(string input)
        {
            using var directory = new CliTestDirectory();

            var (exitCode, _, _, _) = await RunInProcessAsync(
                directory.Root,
                "valid carriage return",
                new MemoryStream(Encoding.UTF8.GetBytes(input)));

            Assert.Equal(CliExitCodes.Success, exitCode);
            AssertStoredCredential(directory.Root, "user", "pass");
        }

        [Fact]
        public async Task ValidInjectedCredentialInputPublishesExactlyOneProtectedCredential()
        {
            const string UserName = "gateway-user-positive-control";
            const string Password = "gateway-password-positive-control";
            using var directory = new CliTestDirectory();

            (int exitCode, JsonElement report, string stdout, string stderr) =
                await RunInProcessAsync(
                    directory.Root,
                    "positive control",
                    new MemoryStream(Encoding.UTF8.GetBytes(UserName + "\n" + Password + "\n")));

            Assert.Equal(CliExitCodes.Success, exitCode);
            Assert.Empty(report.GetProperty("errors").EnumerateArray());
            string credential = Assert.Single(CredentialFiles(directory.Root));
            string stored = Encoding.UTF8.GetString(File.ReadAllBytes(credential));
            Assert.DoesNotContain(UserName, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(Password, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(UserName, stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(Password, stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(UserName, stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(Password, stderr, StringComparison.Ordinal);
        }

        [NonUtf8ConsoleFact]
        public async Task Utf8CredentialWithoutFinalNewlineIsPublished()
        {
            using var directory = new CliTestDirectory();

            var (exitCode, _, _, _) = await RunInProcessAsync(
                directory.Root,
                "utf8-eof",
                new MemoryStream(Encoding.UTF8.GetBytes("user\npass")));

            Assert.Equal(CliExitCodes.Success, exitCode);
            AssertStoredCredential(directory.Root, "user", "pass");
        }

        [NonUtf8ConsoleFact]
        public async Task OneLeadingUtf8BomIsRemovedFromTheCredentialStream()
        {
            using var directory = new CliTestDirectory();
            byte[] credential =
            [
                0xef,
                0xbb,
                0xbf,
                .. Encoding.UTF8.GetBytes("user\npass\n"),
            ];

            var (exitCode, _, _, _) = await RunInProcessAsync(directory.Root, "utf8-bom", new MemoryStream(credential));

            Assert.Equal(CliExitCodes.Success, exitCode);
            AssertStoredCredential(directory.Root, "user", "pass");
        }

        [Fact]
        public async Task ASecondLeadingUtf8BomIsNotRemoved()
        {
            using var directory = new CliTestDirectory();
            byte[] credential =
            [
                0xef,
                0xbb,
                0xbf,
                0xef,
                0xbb,
                0xbf,
                .. Encoding.UTF8.GetBytes("user\npass\n"),
            ];

            var (exitCode, _, _, _) = await RunInProcessAsync(
                directory.Root,
                "second-bom",
                new MemoryStream(credential));

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [NonUtf8ConsoleTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MidStreamUtf8BomIsNotRemoved(bool password)
        {
            using var directory = new CliTestDirectory();
            string input = password ? "user\n\uFEFFpass\n" : "u\uFEFFser\npass\n";

            var (exitCode, _, _, _) = await RunInProcessAsync(
                directory.Root,
                "midstream-bom",
                new MemoryStream(Encoding.UTF8.GetBytes(input)));

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [NonUtf8ConsoleTheory]
        [InlineData("80")]
        [InlineData("c3")]
        [InlineData("757365720a70617373c3")]
        [InlineData("8386")]
        public async Task InvalidUtf8CredentialInputReturnsUsage(string bytes)
        {
            using var directory = new CliTestDirectory();

            var (exitCode, _, _, _) = await RunInProcessAsync(
                directory.Root,
                "invalid-utf8",
                new MemoryStream(Convert.FromHexString(bytes)));

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [NonUtf8ConsoleFact]
        public async Task AllowedNonAsciiUtf8UserNameRoundTripsExactly()
        {
            using var directory = new CliTestDirectory();

            var (exitCode, _, _, _) = await RunInProcessAsync(
                directory.Root,
                "utf8-latin1",
                new MemoryStream(Encoding.UTF8.GetBytes("caf\u00E9\npass\n")));

            Assert.Equal(CliExitCodes.Success, exitCode);
            AssertStoredCredential(directory.Root, "caf\u00E9", "pass");
        }

        [Fact]
        public async Task SupplementaryPlaneCredentialInputIsRejected()
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes("😀\n"));
            using var reader = new CredentialInputReader(input);
            var output = new char[1];

            await Assert.ThrowsAsync<CredentialInputException>(
                () => reader.ReadAsync(output, CancellationToken.None).AsTask());

            Assert.Equal('\0', output[0]);
            Assert.All(ReaderScratch(reader), character => Assert.Equal('\0', character));
        }

        [Fact]
        public async Task InvalidEncodedCredentialInputIsRejected()
        {
            using var input = new MemoryStream(new byte[] { 0xc3, 0x28 });
            using var reader = new CredentialInputReader(input);
            var output = new char[1];

            await Assert.ThrowsAsync<CredentialInputException>(
                () => reader.ReadAsync(output, CancellationToken.None).AsTask());

            Assert.Equal('\0', output[0]);
            Assert.All(ReaderScratch(reader), character => Assert.Equal('\0', character));
        }

        [Fact]
        public async Task StrictCredentialDecoderRejectsStandaloneInvalidByte()
        {
            using var input = new MemoryStream(new byte[] { 0x80, 0x0a });
            using var reader = new CredentialInputReader(input);
            var output = new char[1];

            await Assert.ThrowsAsync<CredentialInputException>(
                () => reader.ReadAsync(output, CancellationToken.None).AsTask());

            Assert.Equal('\0', output[0]);
            Assert.All(ReaderScratch(reader), character => Assert.Equal('\0', character));
            Assert.Null(Record.Exception(reader.Dispose));
        }

        [Fact]
        public void CredentialInputReaderUsesDataFreeFallback()
        {
            using var input = new MemoryStream();
            using var reader = new CredentialInputReader(input);
            Decoder decoder = (Decoder)typeof(CredentialInputReader).GetField(
                    "_decoder",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(reader);

            Assert.Equal("CredentialDecoderFallback", decoder.Fallback.GetType().Name);
        }

        [Fact]
        public void CredentialDecoderFallbackClearsRejectedBytes()
        {
            var fallback = new CredentialDecoderFallbackBuffer();
            byte[] rejected =
            [
                0xc3,
                0x28,
            ];

            Assert.Throws<CredentialInputException>(() => fallback.Fallback(rejected, 0));

            Assert.All(rejected, value => Assert.Equal(0, value));
        }

        [Fact]
        public async Task CredentialInputReaderClearsItsByteBufferAfterSuccessfulRead()
        {
            using var input = new RecordingCredentialStream(throwOnRead: false);
            using var reader = new CredentialInputReader(input);
            var output = new char[1];

            Assert.Equal(1, await reader.ReadAsync(output, CancellationToken.None));

            Assert.Equal('x', output[0]);
            Assert.Single(input.Buffers);
            Assert.All(input.Buffers, buffer => Assert.All(buffer, value => Assert.Equal(0, value)));
            Assert.Null(Record.Exception(reader.Dispose));
        }

        [Fact]
        public async Task CredentialInputReaderClearsItsByteBufferAfterFailedRead()
        {
            using var input = new RecordingCredentialStream(throwOnRead: true);
            using var reader = new CredentialInputReader(input);
            var output = new char[1];

            await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync(output, CancellationToken.None).AsTask());

            Assert.Single(input.Buffers);
            Assert.All(input.Buffers, buffer => Assert.All(buffer, value => Assert.Equal(0, value)));
        }

        [Fact]
        public async Task CredentialInputReaderClearsAByteThatArrivesAfterCancellation()
        {
            using var input = new GatedCredentialStream();
            using var reader = new CredentialInputReader(input);
            using var cancellation = new CancellationTokenSource();
            var output = new char[1];
            Task<int> reading;
            try
            {
                reading = reader.ReadAsync(output, cancellation.Token).AsTask();
                await input.Started.WaitAsync(ChildTimeout);
                Task cancelling = cancellation.CancelAsync();
                input.Release();
                await cancelling.WaitAsync(ChildTimeout);
            }
            finally
            {
                input.Release();
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            Assert.Equal('\0', output[0]);
            Assert.All(ReaderByteBuffer(reader), value => Assert.Equal(0, value));
            Assert.Null(Record.Exception(reader.Dispose));
        }

        [Fact]
        public async Task CredentialInputReaderCancellationCompletesAndDisposesCleanly()
        {
            using var writer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            using var input = new AnonymousPipeClientStream(PipeDirection.In, writer.ClientSafePipeHandle);
            using var reader = new CredentialInputReader(input);
            using var cancellation = new CancellationTokenSource();
            var output = new char[1];

            Task<int> reading = reader.ReadAsync(output, cancellation.Token).AsTask();
            await WaitUntilAsync(
                () => !ReaderLastReadTask(reader).IsCompleted,
                ChildTimeout,
                "The credential input read did not start.");
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            Assert.True(ReaderLastReadTask(reader).IsCompleted);
            Assert.All(ReaderByteBuffer(reader), value => Assert.Equal(0, value));
            Assert.Null(Record.Exception(reader.Dispose));
            Assert.False(ReaderThread(reader).IsAlive);
        }

        [Fact]
        public async Task InteractiveCredentialCanariesAreNotEchoedWhenErrorIsRedirected()
        {
            const string UserCanary = "interactive-user-canary";
            const string PasswordCanary = "interactive-password-canary";
            using var directory = new CliTestDirectory();
            using var output = new MemoryStream();
            using var error = new StringWriter();
            Queue<ConsoleKeyInfo> keys = InteractiveKeys(UserCanary, PasswordCanary + "€");
            var console = new CliConsole(
                output,
                error,
                isInputRedirected: false,
                isErrorRedirected: true,
                readCredentialKey: _ => ValueTask.FromResult(keys.Dequeue()));

            int exitCode = await CliApplication.RunAsync(InteractiveCommand("valid alias"), console, directory.Root);
            string stdout = Encoding.UTF8.GetString(output.ToArray());
            using JsonDocument document = JsonDocument.Parse(stdout);

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.DoesNotContain(UserCanary, stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordCanary, stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(UserCanary, error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordCanary, error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(UserCanary, document.RootElement.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordCanary, document.RootElement.GetRawText(), StringComparison.Ordinal);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [Fact]
        public async Task InvalidInteractiveAliasIsRejectedBeforePromptOrKeyRead()
        {
            using var directory = new CliTestDirectory();
            using var output = new MemoryStream();
            using var error = new StringWriter();
            int keyReads = 0;
            var console = new CliConsole(
                output,
                error,
                isInputRedirected: false,
                isErrorRedirected: true,
                readCredentialKey: _ =>
                {
                    Interlocked.Increment(ref keyReads);
                    return ValueTask.FromResult(Key('x', ConsoleKey.X));
                });

            int exitCode = await CliApplication.RunAsync(InteractiveCommand(" bad alias "), console, directory.Root);

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.Equal(0, keyReads);
            Assert.DoesNotContain("Gateway user name", error.ToString(), StringComparison.Ordinal);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [Fact]
        public async Task InteractivePasswordControlCharacterReturnsUsageWithoutPublication()
        {
            using var directory = new CliTestDirectory();
            using var output = new MemoryStream();
            using var error = new StringWriter();
            Queue<ConsoleKeyInfo> keys = InteractiveKeys("valid-user", "password", '\t');
            var console = new CliConsole(
                output,
                error,
                isInputRedirected: false,
                isErrorRedirected: true,
                readCredentialKey: _ => ValueTask.FromResult(keys.Dequeue()));

            int exitCode = await CliApplication.RunAsync(InteractiveCommand("valid alias"), console, directory.Root);

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task InteractiveNonCharacterKeysAreIgnored(bool password)
        {
            using var directory = new CliTestDirectory();
            using var output = new MemoryStream();
            using var error = new StringWriter();
            Queue<ConsoleKeyInfo> keys = InteractiveKeys(
                "valid-user",
                "valid-password",
                zeroBeforeUserName: !password,
                zeroBeforePassword: password);
            var console = new CliConsole(
                output,
                error,
                isInputRedirected: false,
                isErrorRedirected: true,
                readCredentialKey: _ => ValueTask.FromResult(keys.Dequeue()));

            int exitCode = await CliApplication.RunAsync(InteractiveCommand("ignored key"), console, directory.Root);

            Assert.Equal(CliExitCodes.Success, exitCode);
            AssertStoredCredential(directory.Root, "valid-user", "valid-password");
        }

        [Fact]
        public async Task StdinPasswordControlCharacterReturnsUsageWithoutPublication()
        {
            using var directory = new CliTestDirectory();

            var (exitCode, _, _, _) = await RunInProcessAsync(
                directory.Root,
                "valid alias",
                new MemoryStream(Encoding.UTF8.GetBytes("valid-user\npass\tword\n")));

            Assert.Equal(CliExitCodes.Usage, exitCode);
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [RedirectedConsoleFact]
        public void CliEntryConsoleFactoryReflectsProcessRedirection()
        {
            CliConsole console = CliEntry.CreateConsole();

            Assert.Equal(Console.IsInputRedirected, console.IsInputRedirected);
            Assert.Equal(Console.IsErrorRedirected, console.IsErrorRedirected);
            Assert.NotNull(console.ReadCredentialKey);
        }

        [Fact]
        public async Task CancellingIdleInteractiveKeyReadReturns130WithoutPublication()
        {
            using var directory = new CliTestDirectory();
            using var output = new MemoryStream();
            using var error = new StringWriter();
            using var cancellation = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var console = new CliConsole(
                output,
                error,
                isInputRedirected: false,
                isErrorRedirected: true,
                readCredentialKey: token => WaitForCredentialKeyAsync(started, token));

            Task<CliReport> running = CliGatewayCommand.RunAsync(
                InteractiveRequest("valid alias"),
                "cancelled",
                console,
                directory.Root,
                cancellation.Token);
            await started.Task.WaitAsync(ChildTimeout);
            await cancellation.CancelAsync();
            CliReport report = await running.WaitAsync(ChildTimeout);

            Assert.Equal(CliExitCodes.Cancelled, report.ExitCode);
            Assert.Equal(new[] { "cli.cancelled" }, report.Errors.Select(item => item.Code));
            Assert.Empty(CredentialFiles(directory.Root));
        }

        [Theory]
        [InlineData(nameof(GatewayCredentialFailure.Invalid), CliExitCodes.Usage)]
        [InlineData(nameof(GatewayCredentialFailure.StoreUnavailable), CliExitCodes.Prerequisite)]
        [InlineData(nameof(GatewayCredentialFailure.CapacityExceeded), CliExitCodes.Prerequisite)]
        public void InvalidCredentialAndStoreFailuresKeepDistinctExitCodes(string failure, int expected) =>
            Assert.Equal(
                expected,
                CliGatewayCommand.CredentialFailureExitCode(Enum.Parse<GatewayCredentialFailure>(failure)));

        [Fact]
        public async Task CtrlBreakWhileRedirectedCredentialInputIsIdleReturns130()
        {
            using var directory = new CliTestDirectory();
            using var helperDirectory = new CliTestDirectory();
            await using GatewayCredentialStoreGuard store = GatewayCredentialStoreGuard.Create(directory.Root);
            using ConsoleSignal signal = await ConsoleSignal.StartAsync(helperDirectory.Root);
            using XmatChild child = StartChild(directory, store.Alias);
            await Task.Delay(250);
            Assert.False(child.HasExited);

            await signal.SendAsync(child.Id, ConsoleSignal.CtrlBreak);
            XmatRun run = await child.CompleteAsync().WaitAsync(ChildTimeout);

            CliAssert.ExitCode(CliExitCodes.Cancelled, run);
            Assert.Equal(new[] { "cli.cancelled" }, run.ErrorCodes());
        }

        [Fact]
        public async Task CtrlBreakWhileInteractiveUserNamePromptIsIdleReturns130()
        {
            using var directory = new CliTestDirectory();
            using var helperDirectory = new CliTestDirectory();
            await using GatewayCredentialStoreGuard store = GatewayCredentialStoreGuard.Create(directory.Root);
            using ConsoleSignal signal = await ConsoleSignal.StartAsync(helperDirectory.Root);
            using XmatConsoleChild child =
                XmatProcess.StartInteractiveConsole(
                    XmatProcess.CliDirectory,
                    directory.Root,
                    InteractiveCommand(store.Alias));

            await signal.SendAsync(child.Id, ConsoleSignal.CtrlBreak, "Gateway user name: ", TimeSpan.FromSeconds(20));
            int exitCode = await child.CompleteAsync().WaitAsync(ChildTimeout);

            Assert.Equal(CliExitCodes.Cancelled, exitCode);
        }

        [Fact]
        public async Task ChildGatewayCommandNeverEchoesCredentialCanaries()
        {
            const string UserCanary = "gateway-user-canary";
            const string PasswordCanary = "gateway-password-canary-1234567890";
            using var directory = new CliTestDirectory();
            await using GatewayCredentialStoreGuard store = GatewayCredentialStoreGuard.Create(directory.Root);
            using XmatChild child = StartChild(directory, store.Alias);
            await child.StandardInput.WriteAsync($"{UserCanary}\r\n{PasswordCanary}\u0001\r\n");
            await child.StandardInput.FlushAsync();
            child.StandardInput.Close();

            XmatRun run = await child.CompleteAsync().WaitAsync(ChildTimeout);

            CliAssert.ExitCode(CliExitCodes.Usage, run);
            Assert.DoesNotContain(UserCanary, run.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordCanary, run.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(UserCanary, run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordCanary, run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(UserCanary, run.Json().GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(PasswordCanary, run.Json().GetRawText(), StringComparison.Ordinal);
        }

        private const int ErrorNotFound = 1168;
        private const int ErrorAccessDenied = 5;

        [Theory]
        [InlineData(ErrorNotFound, false)]
        [InlineData(ErrorAccessDenied, true)]
        public async Task TerminalCredentialCancellationExits130WithoutPublication(int cancelError, bool singleAttempt)
        {
            const string Canary = "terminal-canary";
            using var directory = new CliTestDirectory();
            var start = new ProcessStartInfo(Path.Join(AppContext.BaseDirectory, "XMAT.Tests.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = directory.Root,
            };
            start.ArgumentList.Add("--test-credential-terminal");
            start.ArgumentList.Add(directory.Root);
            start.ArgumentList.Add(Canary);
            start.ArgumentList.Add(cancelError.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using Process child = Process.Start(start);
            Assert.NotNull(child);
            Task<string> stdout = child.StandardOutput.ReadToEndAsync();
            Task<string> stderr = child.StandardError.ReadToEndAsync();

            try
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
                throw;
            }

            Assert.Equal(CliExitCodes.Cancelled, child.ExitCode);
            Assert.DoesNotContain(Canary, await stdout, StringComparison.Ordinal);
            string errorText = await stderr;
            Assert.DoesNotContain(Canary, errorText, StringComparison.Ordinal);
            Assert.Empty(CredentialFiles(directory.Root));
            string attemptsLine = Assert.Single(
                errorText.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries),
                line => line.StartsWith(TestAgentHostProgram.CancelAttemptsPrefix, StringComparison.Ordinal));
            int attempts = int.Parse(
                attemptsLine[TestAgentHostProgram.CancelAttemptsPrefix.Length..],
                System.Globalization.CultureInfo.InvariantCulture);
            if (singleAttempt)
            {
                Assert.Equal(1, attempts);
            }
            else
            {
                Assert.True(attempts > 1, $"Expected retries until the deadline, saw {attempts}.");
            }
        }

        [Fact]
        public async Task CancellingIdleInjectedPipeReturns130AfterReadCompletionWithoutPublication()
        {
            using var directory = new CliTestDirectory();
            using var writer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            var client = new AnonymousPipeClientStream(PipeDirection.In, writer.ClientSafePipeHandle);
            using var input = new ObservedCredentialStream(client);
            CliGatewayRequest request = Request("valid alias");
            using var cancellation = new CancellationTokenSource();
            using var output = new MemoryStream();
            using var error = new StringWriter();
            var console = new CliConsole(output, error, credentialInput: input, isInputRedirected: true);

            Task<CliReport> running = CliGatewayCommand.RunAsync(
                request,
                "cancelled",
                console,
                directory.Root,
                cancellation.Token);
            await input.Started.WaitAsync(ChildTimeout);
            await cancellation.CancelAsync();
            CliReport report = await running.WaitAsync(ChildTimeout);

            Assert.Equal(CliExitCodes.Cancelled, report.ExitCode);
            Assert.Equal(new[] { "cli.cancelled" }, report.Errors.Select(item => item.Code));
            Assert.Empty(CredentialFiles(directory.Root));
            await input.Returned.WaitAsync(ChildTimeout);
        }

        private static async Task<(int ExitCode, JsonElement Report, string Stdout, string Stderr)> RunInProcessAsync(
            string root,
            string alias,
            Stream input)
        {
            using (input)
            {
                using var output = new MemoryStream();
                using var error = new StringWriter();
                int exitCode = await CliApplication.RunAsync(
                    Command(alias),
                    new CliConsole(
                        output,
                        error,
                        credentialInput: input,
                        isInputRedirected: true,
                        isErrorRedirected: true),
                    root);
                string stdout = Encoding.UTF8.GetString(output.ToArray());
                using JsonDocument document = JsonDocument.Parse(stdout);
                return (exitCode, document.RootElement.Clone(), stdout, error.ToString());
            }
        }

        private static XmatChild StartChild(CliTestDirectory directory, string alias) =>
            XmatProcess.StartWithInput(XmatProcess.CliDirectory, directory.Root, Command(alias));

        private static CliGatewayRequest Request(string alias)
        {
            CliParseResult parsed = CliCommandLine.Parse(Command(alias));
            Assert.True(parsed.Succeeded, parsed.Error?.Message);
            return parsed.Request.Gateway;
        }

        private static CliGatewayRequest InteractiveRequest(string alias)
        {
            CliParseResult parsed = CliCommandLine.Parse(InteractiveCommand(alias));
            Assert.True(parsed.Succeeded, parsed.Error?.Message);
            return parsed.Request.Gateway;
        }

        private static string[] Command(string alias) =>
        [
            "gateway",
            "credentials",
            "add",
            "--alias",
            alias,
            "--upstream-proxy",
            "https://127.0.0.1:18443",
            "--credential-stdin",
        ];

        private static string[] InteractiveCommand(string alias) =>
        [
            "gateway",
            "credentials",
            "add",
            "--alias",
            alias,
            "--upstream-proxy",
            "https://127.0.0.1:18443",
        ];

        private static ConsoleKeyInfo Key(char character, ConsoleKey key) => new(character, key, false, false, false);

        private static Queue<ConsoleKeyInfo> InteractiveKeys(
            string userName,
            string password,
            char? passwordControl = null,
            bool zeroBeforeUserName = false,
            bool zeroBeforePassword = false)
        {
            var keys = new Queue<ConsoleKeyInfo>();
            if (zeroBeforeUserName)
            {
                keys.Enqueue(Key('\0', ConsoleKey.LeftArrow));
            }
            foreach (char character in userName)
            {
                keys.Enqueue(Key(character, ConsoleKey.A));
            }
            keys.Enqueue(Key('\r', ConsoleKey.Enter));
            if (zeroBeforePassword)
            {
                keys.Enqueue(Key('\0', ConsoleKey.F1));
            }
            foreach (char character in password)
            {
                keys.Enqueue(Key(character, ConsoleKey.A));
            }
            if (passwordControl.HasValue)
            {
                keys.Enqueue(Key(passwordControl.Value, ConsoleKey.Tab));
            }
            keys.Enqueue(Key('\r', ConsoleKey.Enter));
            return keys;
        }

        private static async ValueTask<ConsoleKeyInfo> WaitForCredentialKeyAsync(
            TaskCompletionSource started,
            CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return default;
        }

        private static string[] CredentialFiles(string root)
        {
            string folder = Path.Join(root, "GatewayCredentials");
            return Directory.Exists(folder)
                ? Directory.GetFiles(folder, "*.credential", SearchOption.AllDirectories)
                : Array.Empty<string>();
        }

        private static void AssertStoredCredential(string root, string expectedUserName, string expectedPassword)
        {
            var store = new GatewayCredentialStore(Path.Join(root, "GatewayCredentials"));
            Assert.Equal(
                GatewayCredentialFailure.None,
                store.List(out IReadOnlyList<GatewayCredentialDescriptor> descriptors));
            GatewayCredentialDescriptor descriptor = Assert.Single(descriptors);
            Assert.True(GatewayEndpoint.TryCreate(descriptor.Endpoint, out GatewayEndpoint endpoint));
            Assert.Equal(
                GatewayCredentialFailure.None,
                store.Resolve(descriptor.Id, endpoint, out GatewayCredentialSnapshot snapshot));
            using (snapshot)
            {
                Assert.Equal(expectedUserName, snapshot.UserName);
                Assert.Equal(expectedPassword, new string(snapshot.Password));
            }
        }

        private static char[] Storage(SensitiveCharBuffer input) =>
            (char[])typeof(SensitiveCharBuffer).GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(input);

        private static char[] ReaderScratch(CredentialInputReader input) =>
            (char[])typeof(CredentialInputReader).GetField("_scratch", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(input);

        private static byte[] ReaderByteBuffer(CredentialInputReader input) =>
            (byte[])typeof(CredentialInputReader).GetField(
                    "_readBuffer",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(input);

        private static Task ReaderLastReadTask(CredentialInputReader input) =>
            (Task)typeof(CredentialInputReader).GetField(
                    "_lastReadTask",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(input);

        private static Thread ReaderThread(CredentialInputReader input) =>
            (Thread)typeof(CredentialInputReader).GetField(
                    "_readerThread",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(input);

        private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string failure)
        {
            var elapsed = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(elapsed.Elapsed < timeout, failure);
                await Task.Delay(10);
            }
        }

        private sealed class ObservedCredentialStream(Stream inner) : Stream
        {
            private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _returned = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Started => _started.Task;
            internal Task Returned => _returned.Task;

            public override int Read(byte[] buffer, int offset, int count)
            {
                _started.TrySetResult();
                try
                {
                    return inner.Read(buffer, offset, count);
                }
                finally
                {
                    _returned.TrySetResult();
                }
            }

            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => inner.CanSeek;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => inner.Length;
            public override long Position
            {
                get => inner.Position;
                set => inner.Position = value;
            }

            public override void Flush() => inner.Flush();

            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

            public override void SetLength(long value) => inner.SetLength(value);

            public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private sealed class ThrowingCredentialStream : Stream
        {
            internal bool ReadAttempted { get; private set; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                ReadAttempted = true;
                throw new InvalidOperationException("Credential input must not be read.");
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
        }

        private sealed class RecordingCredentialStream(bool throwOnRead) : Stream
        {
            internal List<byte[]> Buffers { get; } = new();

            public override int Read(byte[] buffer, int offset, int count)
            {
                Buffers.Add(buffer);
                buffer[offset] = (byte)'x';
                if (throwOnRead)
                {
                    throw new IOException("Synthetic credential read failure.");
                }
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
        }

        private sealed class GatedCredentialStream : Stream
        {
            private readonly ManualResetEventSlim _release = new();
            private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Started => _started.Task;

            internal void Release() => _release.Set();

            public override int Read(byte[] buffer, int offset, int count)
            {
                buffer[offset] = (byte)'x';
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
    }
}
