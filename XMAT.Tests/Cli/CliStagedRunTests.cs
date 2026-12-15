// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using XMAT.Cli;
using XMAT.Operations;
using XMAT.Tests.Proxy;

namespace XMAT.Tests.Cli
{
    // The publication boundary of a run (CliStagedRun), in process with a synthetic producer and deterministic barriers
    // instead of timing: cancellation is checked before each commit attempt (the atomic rename of the staging folder to
    // --out), a published run keeps its result, and a cleanup failure (exit code 7) wins over everything. XmatSignalTests
    // sends a real console signal. Also what a run reports when its staging folder is not private, or when its report
    // cannot be serialized.
    [Collection(IsolatedProxyTests.Name)]
    public class CliStagedRunTests
    {
        private const string Results = "results";
        private static readonly TimeSpan ConcurrencyTimeout = TimeSpan.FromSeconds(30);

        [Theory]
        [InlineData("while-producing")]
        [InlineData("before-commit")]
        public async Task CancellationBeforeTheCommit_PublishesNothingAndReturns130(string point)
        {
            using var directory = new CliTestDirectory();
            using var cancellation = new CancellationTokenSource();
            var report = NewReport();
            CliOutputFolder output = Reserve(directory, report);
            var observer = new CommitObserver
            {
                Before = () =>
                {
                    if (point == "before-commit")
                    {
                        cancellation.Cancel();
                    }
                },
            };

            await CliStagedRun.CompleteAsync(
                report,
                output,
                _ =>
                {
                    // A producer that ignores cancellation: the boundary still checks before it writes and commits.
                    if (point == "while-producing")
                    {
                        cancellation.Cancel();
                    }

                    return Produce(report, CliExitCodes.FindingsFound);
                },
                observer,
                cancellation.Token);

            Assert.Equal(CliExitCodes.Cancelled, report.ExitCode);
            Assert.Equal("cancelled", report.Status);
            Assert.Equal(new[] { "cli.cancelled" }, Codes(report));
            Assert.Empty(report.Artifacts);
            Assert.Equal(CliCleanupStates.Completed, report.CleanupState);
            Assert.False(observer.Committed);
            Assert.Empty(directory.Entries());
        }

        [Theory]
        [InlineData(CliExitCodes.Success, "succeeded")]
        [InlineData(CliExitCodes.FindingsFound, "findingsFound")]
        public async Task ASignalAfterTheCommit_ChangesNothing(int exitCode, string status)
        {
            using var directory = new CliTestDirectory();
            using var cancellation = new CancellationTokenSource();
            var report = NewReport();
            CliOutputFolder output = Reserve(directory, report);
            var observer = new CommitObserver { After = cancellation.Cancel };

            await CliStagedRun.CompleteAsync(report, output, _ => Produce(report, exitCode), observer, cancellation.Token);

            Assert.True(cancellation.IsCancellationRequested);
            Assert.True(observer.Committed);
            Assert.Equal(exitCode, report.ExitCode);
            Assert.Equal(status, report.Status);
            Assert.Empty(report.Errors);
            Assert.Equal(
                new[] { "summary:summary.json" },
                report.Artifacts.Select(artifact => artifact.Kind + ":" + artifact.Path));
            Assert.Equal(CliCleanupStates.Completed, report.CleanupState);
            Assert.Equal(new[] { Results }, directory.Entries());
            Assert.Equal("{}", File.ReadAllText(Path.Combine(directory.Root, Results, "summary.json")));
        }

        // A file that is open in the staging folder blocks the rename, as antivirus scanners briefly do, and xmat retries.
        // Cancellation during the retries wins at once, even after the original one-second retry window: no further attempt
        // and nothing published.
        [Theory]
        [InlineData(1)]
        [InlineData(12)]
        public async Task CancellationWhileTheCommitIsRetried_StopsAndPublishesNothing(int cancelAfterAttempt)
        {
            using var directory = new CliTestDirectory();
            using var cancellation = new CancellationTokenSource();
            var report = NewReport();
            CliOutputFolder output = Reserve(directory, report);
            FileStream blocker = null;
            var observer = new CommitObserver
            {
                AttemptFailed = attempt =>
                {
                    if (attempt == cancelAfterAttempt)
                    {
                        cancellation.Cancel();
                        blocker.Dispose();
                    }
                },
            };

            try
            {
                await CliStagedRun.CompleteAsync(
                    report,
                    output,
                    _ =>
                    {
                        blocker = OpenBlocker(output);
                        return Produce(report, CliExitCodes.Success);
                    },
                    observer,
                    cancellation.Token);
            }
            finally
            {
                blocker?.Dispose();
            }

            Assert.Equal(cancelAfterAttempt, observer.FailedAttempts);
            Assert.False(observer.Committed);
            Assert.Equal(CliExitCodes.Cancelled, report.ExitCode);
            Assert.Equal(new[] { "cli.cancelled" }, Codes(report));
            Assert.Empty(report.Artifacts);
            Assert.Equal(CliCleanupStates.Completed, report.CleanupState);
            Assert.Empty(directory.Entries());
        }

        [Fact]
        public void ReleasingACommitBlockerPublishesTheOriginalStagingFolder()
        {
            using var directory = new CliTestDirectory();
            using var output = Reserve(directory, NewReport());
            using var blocker = OpenBlocker(output);
            var observer = new CommitObserver { AttemptFailed = _ => blocker.Dispose() };
            Assert.True(output.TryCommit(observer, CancellationToken.None));
            Assert.Equal(1, observer.FailedAttempts);
            Assert.True(File.Exists(Path.Join(directory.Root, Results, "blocker.bin")));
        }

        [Fact]
        public void PassingTheElapsedDeadlineDoesNotRetryEvenWhenTheBlockerHasReleased()
        {
            using var directory = new CliTestDirectory();
            using var output = Reserve(directory, NewReport());
            using var blocker = OpenBlocker(output);
            var clock = new CommitClock();
            var observer = new CommitObserver
            {
                AttemptFailed = _ =>
                {
                    blocker.Dispose();
                    clock.Advance(TimeSpan.FromSeconds(6));
                },
            };
            Assert.Throws<IOException>(() => output.TryCommit(observer, CancellationToken.None, clock));
            Assert.Equal(1, observer.FailedAttempts);
            Assert.False(Directory.Exists(Path.Join(directory.Root, Results)));
            Assert.True(output.TryDiscard());
        }

        [Theory]
        [InlineData(32, true)]
        [InlineData(33, true)]
        [InlineData(5, true)]
        [InlineData(112, false)]
        public void DirectoryRenameRetriesOnlyErrorsConsistentWithAnOpenHandle(int error, bool retry)
        {
            Assert.Equal(retry, CliOutputFolder.IsRetryableDirectoryRename(new IOException("rename failed", new Win32Exception(error))));
        }

        private sealed class CommitClock : TimeProvider
        {
            private long _timestamp;
            public override long TimestampFrequency => TimeSpan.TicksPerSecond;
            public override long GetTimestamp() => _timestamp;
            internal void Advance(TimeSpan by) => _timestamp += by.Ticks;
        }

        // The staging folder cannot be removed after the cancellation: exit code 7, and the cancellation is still reported.
        [Fact]
        public async Task ACleanupFailure_WinsOverCancellation()
        {
            using var directory = new CliTestDirectory();
            using var cancellation = new CancellationTokenSource();
            var report = NewReport();
            CliOutputFolder output = Reserve(directory, report);
            FileStream blocker = null;
            var observer = new CommitObserver { AttemptFailed = _ => cancellation.Cancel() };

            try
            {
                await CliStagedRun.CompleteAsync(
                    report,
                    output,
                    _ =>
                    {
                        blocker = OpenBlocker(output);
                        return Produce(report, CliExitCodes.Success);
                    },
                    observer,
                    cancellation.Token);
            }
            finally
            {
                blocker?.Dispose();
            }

            Assert.Equal(CliExitCodes.CleanupFailed, report.ExitCode);
            Assert.Equal("failed", report.Status);
            Assert.Equal(new[] { "cli.cancelled", "cli.cleanup.failed" }, Codes(report));
            Assert.Equal(CliCleanupStates.Failed, report.CleanupState);
            Assert.Empty(report.Artifacts);
            Assert.False(Directory.Exists(Path.Combine(directory.Root, Results)));
            Assert.True(Directory.Exists(output.StagingPath));
        }

        // The operation reported that it could not clean up (exit code 7); a cancellation that follows does not replace it.
        [Fact]
        public async Task ACleanupFailureOfTheOperation_StandsWhenTheRunIsCancelled()
        {
            using var directory = new CliTestDirectory();
            using var cancellation = new CancellationTokenSource();
            var report = NewReport();
            CliOutputFolder output = Reserve(directory, report);

            await CliStagedRun.CompleteAsync(
                report,
                output,
                token =>
                {
                    report.Fail(CliExitCodes.CleanupFailed, "test.cleanup.failed", "The operation could not clean up.");
                    cancellation.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Produce(report, CliExitCodes.Success);
                },
                null,
                cancellation.Token);

            Assert.Equal(CliExitCodes.CleanupFailed, report.ExitCode);
            Assert.Equal(new[] { "test.cleanup.failed", "cli.cancelled" }, Codes(report));
            Assert.Empty(report.Artifacts);
            Assert.Empty(directory.Entries());
        }

        [Fact]
        public void ExitCode7_IsNeverReplaced()
        {
            var report = NewReport();
            report.Cancel();
            report.Fail(CliExitCodes.CleanupFailed, "cli.cleanup.failed", "Cleanup failed.");

            report.Cancel();
            report.SetExitCode(CliExitCodes.FindingsFound);
            report.Fail(CliExitCodes.Failed, "cli.output.write-failed", "Write failed.");

            Assert.Equal(CliExitCodes.CleanupFailed, report.ExitCode);
            Assert.Equal("failed", report.Status);
        }

        // Storage without Windows permissions (FAT, exFAT) is refused by its file system, but storage that maps permissions
        // imperfectly can still drop the access control that Reserve sets, or its inheritance. A staging folder whose access
        // control changed after Reserve stands in for that: the run refuses before it produces anything, publishes nothing
        // and removes the staging folder. The folder as Reserve made it reads back as private.
        [Theory]
        [InlineData("inherits")]
        [InlineData("grants-everyone")]
        [InlineData("not-inheritable")]
        public async Task AStagingFolderThatIsNotPrivate_FailsClosedBeforeAnythingIsProduced(string change)
        {
            using var directory = new CliTestDirectory();
            var report = NewReport();
            CliOutputFolder output = Reserve(directory, report);
            Assert.True(output.IsPrivate());
            var staging = new DirectoryInfo(output.StagingPath);
            DirectorySecurity security = staging.GetAccessControl();
            if (change == "inherits")
            {
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
            }
            else if (change == "grants-everyone")
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    FileSystemRights.ReadAndExecute,
                    AccessControlType.Allow));
            }
            else
            {
                // The same user and rights, but files created in the folder no longer inherit them.
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                security.PurgeAccessRules(identity.User);
                security.AddAccessRule(new FileSystemAccessRule(
                    identity.User,
                    FileSystemRights.FullControl,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            staging.SetAccessControl(security);
            bool produced = false;

            await CliStagedRun.CompleteAsync(
                report,
                output,
                _ =>
                {
                    produced = true;
                    return Produce(report, CliExitCodes.Success);
                },
                null,
                CancellationToken.None);

            Assert.False(produced);
            Assert.Equal(CliExitCodes.Failed, report.ExitCode);
            Assert.Equal(new[] { "cli.output.unprotected" }, Codes(report));
            Assert.Empty(report.Artifacts);
            Assert.Equal(CliCleanupStates.Completed, report.CleanupState);
            Assert.Empty(directory.Entries());
        }

        [Fact]
        public async Task PrivateFolder_IsPrivateAndHasExactlyOneOwner()
        {
            using var directory = new CliTestDirectory();
            string parentPath = Path.Join(directory.Root, "broad");
            Directory.CreateDirectory(parentPath);
            var parent = new DirectoryInfo(parentPath);
            DirectorySecurity security = parent.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            parent.SetAccessControl(security);
            string privatePath = Path.Join(parentPath, "private");

            PrivateFolder.Create(privatePath);

            Assert.True(PrivateFolder.IsPrivate(privatePath));
            string sentinel = Path.Join(privatePath, "sentinel.txt");
            File.WriteAllText(sentinel, "keep");
            Assert.Throws<IOException>(() => PrivateFolder.Create(privatePath));
            Assert.Equal("keep", File.ReadAllText(sentinel));

            string concurrentPath = Path.Join(parentPath, "concurrent");
            using var barrier = new Barrier(9);
            Task<bool>[] creators = Enumerable.Range(0, 8).Select(_ =>
                Task.Factory.StartNew(
                    () =>
                    {
                        Assert.True(
                            barrier.SignalAndWait(ConcurrencyTimeout),
                            "A private-folder creator did not reach the barrier.");
                        try
                        {
                            PrivateFolder.Create(concurrentPath);
                            return true;
                        }
                        catch (IOException)
                        {
                            return false;
                        }
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default)).ToArray();
            Task<bool[]> allCreators = Task.WhenAll(creators);
            try
            {
                Assert.True(
                    barrier.SignalAndWait(ConcurrencyTimeout),
                    "The private-folder test did not reach the barrier.");
                bool[] owners = await allCreators.WaitAsync(ConcurrencyTimeout);
                Assert.Single(owners, owner => owner);
                Assert.True(PrivateFolder.IsPrivate(concurrentPath));
            }
            finally
            {
                try
                {
                    await allCreators.WaitAsync(ConcurrencyTimeout);
                }
                catch (Exception exception) when (
                    exception is not TimeoutException &&
                    !ExceptionUtilities.IsFatal(exception))
                {
                    // The primary test path owns worker failures; this wait drains them before barrier disposal.
                }
            }
        }

        [Fact]
        public void PrivateFolder_UsesExtendedLengthNativePaths()
        {
            Assert.Equal(@"\\?\C:\a\b", PrivateFolder.NativePath(@"C:\a\b"));
            Assert.Equal(@"\\?\UNC\server\share\x", PrivateFolder.NativePath(@"\\server\share\x"));
            Assert.Equal(@"\\?\C:\x", PrivateFolder.NativePath(@"\\?\C:\x"));
            Assert.Equal(@"\\.\x", PrivateFolder.NativePath(@"\\.\x"));
            string relative = Path.Join("relative", "x");
            Assert.Equal(@"\\?\" + Path.GetFullPath(relative), PrivateFolder.NativePath(relative));
        }

        [Fact]
        public void StreamingWrite_CreatesOneNewFileWithoutBuildingItsContents()
        {
            using var directory = new CliTestDirectory();
            var report = NewReport();
            using CliOutputFolder output = Reserve(
                directory,
                report);
            byte[] expected =
                Encoding.ASCII.GetBytes(
                    "streamed");

            output.WriteFile(
                "nested/streamed.bin",
                stream =>
                    stream.Write(
                        expected,
                        0,
                        expected.Length));

            Assert.Equal(
                expected,
                File.ReadAllBytes(
                    Path.Join(
                        output.StagingPath,
                        "nested",
                        "streamed.bin")));
            Assert.True(output.TryDiscard());
        }

        [Fact]
        public async Task AFileWrittenDuringTheRun_IsPublishedWithoutBeingWrittenAgain()
        {
            using var directory = new CliTestDirectory();
            var report = NewReport();
            CliOutputFolder output = Reserve(directory, report);
            byte[] capture = Encoding.ASCII.GetBytes("capture");
            byte[] summary = Encoding.ASCII.GetBytes("{}");

            await CliStagedRun.CompleteAsync(
                report,
                output,
                _ =>
                {
                    using (FileStream stream =
                        output.CreateFile(
                            "capture.xmatcap"))
                    {
                        stream.Write(
                            capture,
                            0,
                            capture.Length);
                        stream.Flush(
                            flushToDisk: true);
                    }
                    report.SetExitCode(
                        CliExitCodes.Success);
                    return Task.FromResult<IReadOnlyList<CliStagedFile>>(
                        new[]
                        {
                            new CliStagedFile(
                                "capture",
                                "capture.xmatcap",
                                null),
                            new CliStagedFile(
                                "summary",
                                "summary.json",
                                summary),
                        });
                },
                null,
                CancellationToken.None);

            string published =
                Path.Join(
                    directory.Root,
                    Results);
            Assert.Equal(
                capture,
                File.ReadAllBytes(
                    Path.Join(
                        published,
                        "capture.xmatcap")));
            Assert.Equal(
                summary,
                File.ReadAllBytes(
                    Path.Join(
                        published,
                        "summary.json")));
            Assert.False(
                Directory.Exists(
                    Path.Join(
                        published,
                        "work")));
            Assert.Equal(
                new[]
                {
                    "capture:capture.xmatcap",
                    "summary:summary.json",
                },
                report.Artifacts.Select(
                    artifact =>
                        artifact.Kind +
                        ":" +
                        artifact.Path));
        }

        // A report that cannot be serialized (here a null warning, which also breaks the text on standard error) is replaced
        // by the fixed fallback document. Exit code 7 stays, and a published run keeps its result and lists its artifacts;
        // only a run whose document was its result, such as --version, becomes an internal error.
        [Theory]
        [InlineData("published", CliExitCodes.Success)]
        [InlineData("published-findings", CliExitCodes.FindingsFound)]
        [InlineData("cleanup-failed", CliExitCodes.CleanupFailed)]
        [InlineData("version", CliExitCodes.Internal)]
        public void AReportThatCannotBeSerialized_IsReplacedByTheFallbackDocument(string run, int exitCode)
        {
            CliReport report = run == "version" ? CliReport.ForVersion(Guid.NewGuid().ToString("N")) : NewReport();
            bool published = run.StartsWith("published", StringComparison.Ordinal);
            if (published)
            {
                report.SetExitCode(exitCode);
                report.Artifacts.Add(new CliArtifact("summary", "summary.json"));
                report.CleanupState = CliCleanupStates.Completed;
            }
            else if (run == "cleanup-failed")
            {
                report.Fail(CliExitCodes.CleanupFailed, "cli.cleanup.failed", "Cleanup failed.");
                report.CleanupState = CliCleanupStates.Failed;
            }

            report.Warnings.Add(null);
            using var output = new MemoryStream();
            using var error = new StringWriter();

            CliApplication.Write(new CliConsole(output, error), report);

            Assert.Equal(exitCode, report.ExitCode);
            string text = Encoding.UTF8.GetString(output.ToArray());
            Assert.EndsWith("\r\n", text, StringComparison.Ordinal);
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement json = document.RootElement;
            Assert.Equal(
                new[] { "schema", "command", "runId", "status", "exitCode", "artifacts", "cleanup", "warnings", "errors" },
                json.EnumerateObject().Select(property => property.Name));
            Assert.Equal("xmat-cli/1", json.GetProperty("schema").GetString());
            Assert.Equal(report.Command, json.GetProperty("command").GetString());
            Assert.Equal(report.RunId, json.GetProperty("runId").GetString());
            Assert.Equal(CliExitCodes.Status(exitCode), json.GetProperty("status").GetString());
            Assert.Equal(exitCode, json.GetProperty("exitCode").GetInt32());
            Assert.Equal(
                published ? new[] { "summary:summary.json" } : Array.Empty<string>(),
                json.GetProperty("artifacts").EnumerateArray()
                    .Select(artifact => artifact.GetProperty("kind").GetString() + ":" + artifact.GetProperty("path").GetString()));
            Assert.Equal(report.CleanupState, json.GetProperty("cleanup").GetProperty("state").GetString());
            Assert.Empty(json.GetProperty("warnings").EnumerateArray());
            Assert.Equal(
                new[] { "cli.internal.output" },
                json.GetProperty("errors").EnumerateArray().Select(diagnostic => diagnostic.GetProperty("code").GetString()));
            Assert.Contains("xmat: internal error (System.NullReferenceException).", error.ToString(), StringComparison.Ordinal);
        }

        private static CliReport NewReport() => new(CliCommands.Analyze, Guid.NewGuid().ToString("N"));

        private static CliOutputFolder Reserve(CliTestDirectory directory, CliReport report) =>
            CliTestOutput.Reserve(Path.Join(directory.Root, Results), report.RunId);

        private static Task<IReadOnlyList<CliStagedFile>> Produce(CliReport report, int exitCode)
        {
            report.SetExitCode(exitCode);
            return Task.FromResult<IReadOnlyList<CliStagedFile>>(new[]
            {
                new CliStagedFile("summary", "summary.json", Encoding.UTF8.GetBytes("{}")),
            });
        }

        // An open file without delete sharing: the staging folder can be neither renamed nor removed while it is open.
        private static FileStream OpenBlocker(CliOutputFolder output) =>
            new(Path.Combine(output.StagingPath, "blocker.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);

        private static string[] Codes(CliReport report) => report.Errors.Select(error => error.Code).ToArray();

        private sealed class CommitObserver : ICliCommitObserver
        {
            internal Action Before { get; init; }

            internal Action<int> AttemptFailed { get; init; }

            internal Action After { get; init; }

            internal int FailedAttempts { get; private set; }

            internal bool Committed { get; private set; }

            public void BeforeCommit() => Before?.Invoke();

            public void CommitAttemptFailed(int attempt)
            {
                FailedAttempts = attempt;
                AttemptFailed?.Invoke(attempt);
            }

            public void AfterCommit()
            {
                Committed = true;
                After?.Invoke();
            }
        }
    }
}
