// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text;
using XMAT.Operations.Storage;
using XMAT.Tests.Cli;

namespace XMAT.Tests.Storage
{
    public sealed class PrivateFolderPublisherTests
    {
        private const int ErrorAlreadyExists = 183;

        public static TheoryData<string> Paths => new("relative", "dot-dot", "line-break", "nul", "network", "device");

        public static TheoryData<string, string> Names => new()
        {
            { "folder", "dot-dot" },
            { "folder", "dot" },
            { "folder", "backslash" },
            { "folder", "slash" },
            { "folder", "empty" },
            { "folder", "drive" },
            { "folder", "line-break" },
            { "folder", "nul" },
            { "folder", "delete" },
            { "folder", "c1-control" },
            { "folder", "lone-surrogate" },
            { "folder", "device-con" },
            { "folder", "device-nul" },
            { "folder", "device-com" },
            { "name", "dot-dot" },
            { "name", "backslash" },
            { "name", "slash" },
            { "name", "empty" },
            { "name", "line-break" },
            { "name", "nul" },
            { "name", "delete" },
            { "name", "c1-control" },
            { "name", "lone-surrogate" },
            { "name", "device-con" },
            { "name", "device-nul" },
            { "name", "device-com" },
            { "name", "duplicate" },
        };

        [Fact]
        public void Publish_CreatesOnePrivateFolder_WithEveryFile()
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "bundle");

            PrivateFilePublication result = PrivateFolderPublisher.Publish(target, Bundle(), CancellationToken.None);

            Assert.Equal(PrivateFilePublication.Published, result);
            Assert.Equal(new[] { "bundle" }, directory.Entries());
            Assert.Equal(
                new[] { "bodies/00001.bin", "code/00001.py", "summary.json" },
                Directory.GetFiles(target, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(target, file).Replace('\\', '/'))
                    .Order(StringComparer.Ordinal));
            Assert.Equal("print(1)", File.ReadAllText(Path.Join(target, "code", "00001.py")));
            Assert.Equal("body", File.ReadAllText(Path.Join(target, "bodies", "00001.bin")));
            CliAssert.OnlyCurrentUserCanOpen(target);
        }

        [Theory]
        [InlineData("folder")]
        [InlineData("file")]
        [InlineData("junction")]
        public void Publish_NeverReplacesAnything(string kind)
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "bundle");
            string elsewhere = Path.Join(directory.Root, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            switch (kind)
            {
                case "folder":
                    Directory.CreateDirectory(target);
                    break;
                case "file":
                    File.WriteAllText(target, "keep");
                    break;
                default:
                    Links.Junction(target, elsewhere);
                    break;
            }

            bool wrote = false;
            try
            {
                PrivateFilePublication result = PrivateFolderPublisher.Publish(
                    target, [new PrivateFolderFile("code", "00001.py", _ => wrote = true)], CancellationToken.None);

                Assert.Equal(PrivateFilePublication.Exists, result);
                Assert.False(wrote);
                Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
                Assert.Equal(new[] { "bundle", "elsewhere" }, directory.Entries());
                if (kind == "file")
                {
                    Assert.Equal("keep", File.ReadAllText(target));
                }
            }
            finally
            {
                if (kind == "junction")
                {
                    Links.Remove(target);
                }
            }
        }

        [Theory]
        [MemberData(nameof(Paths))]
        public void Publish_RefusesAPathThatIsNoPlainFolderPath(string kind)
        {
            using var directory = new CliTestDirectory();
            string relative = @"..\..\" + directory.Name + "-bundle";
            string target = kind switch
            {
                "relative" => relative,
                "dot-dot" => Path.Join(directory.Root, "bodies", "..", "bundle"),
                "line-break" => Path.Join(directory.Root, "bun\r\ndle"),
                "nul" => Path.Join(directory.Root, "bun\0dle"),
                "network" => @"\\192.0.2.1\share\bundle",
                _ => @"\\.\C:\bundle",
            };
            bool wrote = false;

            PrivateFilePublication result = PrivateFolderPublisher.Publish(
                target, [new PrivateFolderFile("code", "00001.py", _ => wrote = true)], CancellationToken.None);

            Assert.Equal(PrivateFilePublication.Unsupported, result);
            Assert.False(wrote);
            Assert.Empty(directory.Entries());
            Assert.False(Directory.Exists(Path.Join(Environment.CurrentDirectory, relative)));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void Publish_TakesATargetOfAtMostMaxPathChars(int over)
        {
            using var directory = new CliTestDirectory();
            int nameChars = PrivateFolderPublisher.MaxPathChars + over - directory.Root.Length - 1;
            Assert.InRange(nameChars, 1, 255);
            string target = Path.Join(directory.Root, new string('b', nameChars));
            bool wrote = false;

            PrivateFilePublication result = PrivateFolderPublisher.Publish(
                target, [new PrivateFolderFile("code", "00001.py", _ => wrote = true)], CancellationToken.None);

            string[] published = over == 0 ? [Path.GetFileName(target)] : [];
            Assert.Equal(PrivateFolderPublisher.MaxPathChars + over, target.Length);
            Assert.Equal(
                over == 0 ? (PrivateFilePublication.Published, true) : (PrivateFilePublication.Unsupported, false),
                (result, wrote));
            Assert.Equal(published, directory.Entries());
        }

        [Theory]
        [MemberData(nameof(Names))]
        public void Publish_RefusesAFileThatIsNoPlainName(string part, string kind)
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "bundle");
            string hostile = kind switch
            {
                "dot-dot" => "..",
                "dot" => ".",
                "backslash" => @"a\b",
                "slash" => "a/b",
                "empty" => string.Empty,
                "drive" => "C:",
                "line-break" => "a\r\nb",
                "nul" => "a\0b",
                "delete" => "a\u007fb",
                "c1-control" => "a\u0085b",
                "lone-surrogate" => "a\ud800b",
                "device-con" => "CON",
                "device-nul" => "nul.txt",
                "device-com" => "COM\u00b9",
                _ => "00001.py",
            };
            bool wrote = false;
            void Write(Stream stream) => wrote = true;
            PrivateFolderFile[] files = part == "folder"
                ? [new PrivateFolderFile(hostile, "00001.py", Write)]
                : [new PrivateFolderFile("code", hostile, Write), new PrivateFolderFile("code", "00001.py", Write)];

            Assert.Throws<ArgumentException>(
                () => PrivateFolderPublisher.Publish(target, files, CancellationToken.None));

            Assert.False(wrote);
            Assert.Empty(directory.Entries());
        }

        [Fact]
        public void Publish_ThroughALinkInItsParents_IsRefused_AndWritesNothingThere()
        {
            using var directory = new CliTestDirectory();
            string real = Path.Join(directory.Root, "real");
            string link = Path.Join(directory.Root, "link");
            Directory.CreateDirectory(real);
            Links.Junction(link, real);
            try
            {
                PrivateFilePublication result =
                    PrivateFolderPublisher.Publish(Path.Join(link, "bundle"), Bundle(), CancellationToken.None);

                Assert.Equal(PrivateFilePublication.Unsupported, result);
                Assert.Empty(Directory.GetFileSystemEntries(real));
            }
            finally
            {
                Links.Remove(link);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Publish_WhoseWriteIsCancelledOrFails_LeavesNothing(bool cancelled)
        {
            using var directory = new CliTestDirectory();
            using var cancellation = new CancellationTokenSource();
            string target = Path.Join(directory.Root, "bundle");
            PrivateFolderFile[] files =
            [
                Entry("code", "00001.py", "print(1)"),
                new PrivateFolderFile("bodies", "00001.bin", _ =>
                {
                    if (!cancelled)
                    {
                        throw new IOException("The body could not be written.");
                    }

                    cancellation.Cancel();
                    cancellation.Token.ThrowIfCancellationRequested();
                }),
            ];

            PrivateFilePublication result = PrivateFolderPublisher.Publish(target, files, cancellation.Token);

            Assert.Equal(cancelled ? PrivateFilePublication.Cancelled : PrivateFilePublication.Failed, result);
            Assert.Empty(directory.Entries());
        }

        [Theory]
        [InlineData("folder-while-writing")]
        [InlineData("folder-before-commit")]
        [InlineData("junction-before-commit")]
        public void ATargetThatAppearsWhileTheFolderIsStaged_IsNeverReplaced(string kind)
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "bundle");
            string elsewhere = Path.Join(directory.Root, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            void Appear()
            {
                if (kind.StartsWith("junction", StringComparison.Ordinal))
                {
                    Links.Junction(target, elsewhere);
                    return;
                }

                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Join(target, "keep.txt"), "keep");
            }

            bool beforeCommit = kind.EndsWith("commit", StringComparison.Ordinal);
            var hooks = new PrivateFolderPublisherTestHooks(Checkpoint: checkpoint =>
            {
                if (checkpoint == PrivateFilePublisherCheckpoint.BeforeRename && beforeCommit)
                {
                    Appear();
                }
            });
            PrivateFolderFile[] files =
            [
                new PrivateFolderFile("code", "00001.py", stream =>
                {
                    if (kind == "folder-while-writing")
                    {
                        Appear();
                    }

                    stream.Write("print(1)"u8);
                }),
            ];
            try
            {
                PrivateFilePublication result = Publish(target, files, hooks);

                Assert.Equal(PrivateFilePublication.Exists, result);
                Assert.Equal(new[] { "bundle", "elsewhere" }, directory.Entries());
                Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
                if (!kind.StartsWith("junction", StringComparison.Ordinal))
                {
                    Assert.Equal(new[] { "keep.txt" }, Directory.GetFileSystemEntries(target).Select(Path.GetFileName));
                }
            }
            finally
            {
                if (kind.StartsWith("junction", StringComparison.Ordinal))
                {
                    Links.Remove(target);
                }
            }
        }

        [Fact]
        public void TheTargetsParent_IsHeldWhileTheFilesAreWritten()
        {
            using var directory = new CliTestDirectory();
            string parent = Path.Join(directory.Root, "parent");
            string moved = Path.Join(directory.Root, "moved");
            Directory.CreateDirectory(parent);
            Exception attempted = null;
            PrivateFolderFile[] files =
            [
                new PrivateFolderFile("code", "00001.py", stream =>
                {
                    attempted = Record.Exception(() => Directory.Move(parent, moved));
                    stream.Write("print(1)"u8);
                }),
            ];

            PrivateFilePublication result =
                PrivateFolderPublisher.Publish(Path.Join(parent, "bundle"), files, CancellationToken.None);

            Assert.True(attempted is IOException or UnauthorizedAccessException, attempted?.ToString());
            Assert.Equal(PrivateFilePublication.Published, result);
            Assert.False(Directory.Exists(moved));
            Assert.Equal("print(1)", File.ReadAllText(Path.Join(parent, "bundle", "code", "00001.py")));
        }

        [Fact]
        public void AParentThatBecomesALink_IsNeverWrittenThrough()
        {
            using var directory = new CliTestDirectory();
            string parent = Path.Join(directory.Root, "parent");
            string decoy = Path.Join(directory.Root, "decoy");
            Directory.CreateDirectory(parent);
            Directory.CreateDirectory(decoy);
            int converted = -1;
            bool wrote = false;
            var hooks = new PrivateFolderPublisherTestHooks(Checkpoint: checkpoint =>
            {
                if (checkpoint == PrivateFilePublisherCheckpoint.BeforeCreate && converted < 0)
                {
                    converted = Links.Convert(parent, decoy, symbolic: false);
                }
            });
            try
            {
                PrivateFilePublication result = PrivateFolderPublisher.Publish(
                    Path.Join(parent, "bundle"),
                    [new PrivateFolderFile("code", "00001.py", _ => wrote = true)],
                    hooks,
                    CancellationToken.None);

                Assert.Equal(0, converted);
                Assert.True(
                    result is PrivateFilePublication.Unsupported or PrivateFilePublication.Failed, result.ToString());
                Assert.False(wrote);
                Assert.Empty(Directory.GetFileSystemEntries(decoy));
            }
            finally
            {
                Links.Remove(parent);
            }
        }

        [Fact]
        public void TheStagingFolderIsPrivate_BeforeAnyFileIsWritten()
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "bundle");
            string staging = Path.Join(directory.Root, StagingName('A'));
            var observed = new List<string>();
            var hooks = new PrivateFolderPublisherTestHooks(
                StagingName: _ => Path.GetFileName(staging),
                Checkpoint: checkpoint =>
                {
                    if (checkpoint == PrivateFilePublisherCheckpoint.BeforeWrite)
                    {
                        CliAssert.OnlyCurrentUserCanOpen(staging);
                        observed.Add("private before the first write");
                    }
                });
            PrivateFolderFile[] files =
            [
                new PrivateFolderFile("code", "00001.py", stream =>
                {
                    CliAssert.OnlyCurrentUserCanOpen(staging);
                    Assert.False(Directory.Exists(target));
                    observed.Add("writing in the private staging folder");
                    stream.Write("secret"u8);
                }),
            ];

            PrivateFilePublication result = Publish(target, files, hooks);

            Assert.Equal(PrivateFilePublication.Published, result);
            Assert.Equal(new[] { "private before the first write", "writing in the private staging folder" }, observed);
            Assert.Equal(new[] { "bundle" }, directory.Entries());
            CliAssert.OnlyCurrentUserCanOpen(target);
        }

        [Theory]
        [InlineData("folder")]
        [InlineData("junction")]
        public void AStagingCollision_IsNeverAdopted(string kind)
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "bundle");
            string elsewhere = Path.Join(directory.Root, "elsewhere");
            string collision = Path.Join(directory.Root, StagingName('A'));
            Directory.CreateDirectory(elsewhere);
            if (kind == "folder")
            {
                Directory.CreateDirectory(collision);
                File.WriteAllText(Path.Join(collision, "keep.txt"), "keep");
            }
            else
            {
                Links.Junction(collision, elsewhere);
            }

            var hooks = new PrivateFolderPublisherTestHooks(
                StagingName: attempt => attempt == 1 ? Path.GetFileName(collision) : StagingName('B'));
            try
            {
                PrivateFilePublication result = Publish(target, Bundle(), hooks);

                Assert.Equal(PrivateFilePublication.Published, result);
                Assert.Equal("print(1)", File.ReadAllText(Path.Join(target, "code", "00001.py")));
                Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
                Assert.Equal(
                    new[] { Path.GetFileName(collision), "bundle", "elsewhere" }.Order(StringComparer.Ordinal),
                    directory.Entries());
                if (kind == "folder")
                {
                    string[] kept = Directory.GetFileSystemEntries(collision).Select(Path.GetFileName).ToArray();
                    Assert.Equal(new[] { "keep.txt" }, kept);
                }
            }
            finally
            {
                if (kind == "junction")
                {
                    Links.Remove(collision);
                }
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AFailedWrite_LeavesNothing_OrSaysCleanupFailed(bool removable)
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "bundle");
            string staging = Path.Join(directory.Root, StagingName('A'));
            var hooks = new PrivateFolderPublisherTestHooks(
                StagingName: _ => Path.GetFileName(staging),
                RemoveStaging: removable ? null : _ => false);
            PrivateFolderFile[] files =
            [
                Entry("code", "00001.py", "print(1)"),
                new PrivateFolderFile(
                    "bodies", "00001.bin", _ => throw new IOException("The body could not be written.")),
            ];

            PrivateFilePublication result = Publish(target, files, hooks);

            Assert.Equal(removable ? PrivateFilePublication.Failed : PrivateFilePublication.CleanupFailed, result);
            Assert.False(Directory.Exists(target));
            Assert.Equal(removable ? [] : new[] { Path.GetFileName(staging) }, directory.Entries());
            if (!removable)
            {
                Directory.Delete(staging, recursive: true);
            }
        }

        [Fact]
        public void CancellationAfterTheCommit_KeepsThePublishedFolder()
        {
            using var directory = new CliTestDirectory();
            using var cancellation = new CancellationTokenSource();
            string target = Path.Join(directory.Root, "bundle");
            var hooks = new PrivateFolderPublisherTestHooks(Checkpoint: checkpoint =>
            {
                if (checkpoint == PrivateFilePublisherCheckpoint.AfterCommit)
                {
                    cancellation.Cancel();
                }
            });

            PrivateFilePublication result = PrivateFolderPublisher.Publish(target, Bundle(), hooks, cancellation.Token);

            Assert.Equal(PrivateFilePublication.Published, result);
            Assert.Equal(new[] { "bundle" }, directory.Entries());
            Assert.Equal("body", File.ReadAllText(Path.Join(target, "bodies", "00001.bin")));
        }

        [Fact]
        public void ACommitRefusedWhileAStagedFileIsOpen_IsRetried_OnceItIsClosed()
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "bundle");
            string staging = Path.Join(directory.Root, StagingName('A'));
            FileStream scanner = null;
            int refused = 0;
            var hooks = new PrivateFolderPublisherTestHooks(
                StagingName: _ => Path.GetFileName(staging),
                Checkpoint: checkpoint =>
                {
                    if (checkpoint == PrivateFilePublisherCheckpoint.BeforeRename)
                    {
                        scanner = OpenAsAScannerWould(staging);
                    }
                    else if (checkpoint == PrivateFilePublisherCheckpoint.RenameRefused)
                    {
                        refused++;
                        scanner.Dispose();
                    }
                });
            try
            {
                PrivateFilePublication result = Publish(target, Bundle(), hooks);

                Assert.Equal(PrivateFilePublication.Published, result);
                Assert.InRange(refused, 1, RenameRetry.Attempts - 1);
                Assert.Equal(new[] { "bundle" }, directory.Entries());
                Assert.Equal("print(1)", File.ReadAllText(Path.Join(target, "code", "00001.py")));
                Assert.Equal("body", File.ReadAllText(Path.Join(target, "bodies", "00001.bin")));
                Assert.Equal("{}", File.ReadAllText(Path.Join(target, "summary.json")));
            }
            finally
            {
                scanner?.Dispose();
            }
        }

        [Fact]
        public void ACancellationWhileARefusedCommitWaits_EndsCancelled_AndLeavesNothing()
        {
            using var directory = new CliTestDirectory();
            using var cancellation = new CancellationTokenSource();
            string target = Path.Join(directory.Root, "bundle");
            string staging = Path.Join(directory.Root, StagingName('A'));
            FileStream scanner = null;
            var hooks = new PrivateFolderPublisherTestHooks(
                StagingName: _ => Path.GetFileName(staging),
                Checkpoint: checkpoint =>
                {
                    if (checkpoint == PrivateFilePublisherCheckpoint.BeforeRename)
                    {
                        scanner = OpenAsAScannerWould(staging);
                    }
                    else if (checkpoint == PrivateFilePublisherCheckpoint.RenameRefused)
                    {
                        cancellation.Cancel();
                        scanner.Dispose();
                    }
                });
            try
            {
                PrivateFilePublication result =
                    PrivateFolderPublisher.Publish(target, Bundle(), hooks, cancellation.Token);

                Assert.Equal(PrivateFilePublication.Cancelled, result);
                Assert.False(Directory.Exists(target));
                Assert.Empty(directory.Entries());
            }
            finally
            {
                scanner?.Dispose();
            }
        }

        [Fact]
        public void ACommitRefusedOnEveryAttempt_Fails_AfterRenameAttempts_AndLeavesNothing()
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "bundle");
            string staging = Path.Join(directory.Root, StagingName('A'));
            FileStream scanner = null;
            int refused = 0;
            var hooks = new PrivateFolderPublisherTestHooks(
                StagingName: _ => Path.GetFileName(staging),
                Checkpoint: checkpoint =>
                {
                    if (checkpoint == PrivateFilePublisherCheckpoint.BeforeRename)
                    {
                        scanner = OpenAsAScannerWould(staging);
                    }
                    else if (checkpoint == PrivateFilePublisherCheckpoint.RenameRefused &&
                        ++refused == RenameRetry.Attempts)
                    {
                        scanner.Dispose();
                    }
                });
            try
            {
                PrivateFilePublication result = Publish(target, Bundle(), hooks);

                Assert.Equal((PrivateFilePublication.Failed, RenameRetry.Attempts), (result, refused));
                Assert.False(Directory.Exists(target));
                Assert.Empty(directory.Entries());
            }
            finally
            {
                scanner?.Dispose();
            }
        }

        [Fact]
        public void RenameRetry_ReportsANameTakenDuringTheRename_WithoutRetrying()
        {
            int existsCalls = 0;
            int renames = 0;
            int checkpoints = 0;

            bool committed = RenameRetry.TryCommit(
                () =>
                {
                    renames++;
                    throw AlreadyExists();
                },
                _ => false,
                () => ++existsCalls > 1,
                _ => checkpoints++,
                CancellationToken.None);

            Assert.Equal((false, 1, 0, 2), (committed, renames, checkpoints, existsCalls));
        }

        [Fact]
        public void RenameRetry_PropagatesARenameFailure_WhileTheNameIsStillFree()
        {
            int existsCalls = 0;
            int renames = 0;
            int checkpoints = 0;
            IOException failure = AlreadyExists();

            IOException thrown = Assert.Throws<IOException>(() => RenameRetry.TryCommit(
                () =>
                {
                    renames++;
                    throw failure;
                },
                _ => false,
                () =>
                {
                    existsCalls++;
                    return false;
                },
                _ => checkpoints++,
                CancellationToken.None));

            Assert.Same(failure, thrown);
            Assert.Equal((1, 0, 2), (renames, checkpoints, existsCalls));
        }

        private static IOException AlreadyExists() =>
            new("The test destination appeared during the rename.", new Win32Exception(ErrorAlreadyExists));

        private static FileStream OpenAsAScannerWould(string staging) => new(
            Path.Join(staging, "code", "00001.py"), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        private static string StagingName(char hex) =>
            PrivateFilePublisher.StagingPrefix + new string(hex, 32) + PrivateFilePublisher.StagingSuffix;

        private static PrivateFilePublication Publish(
            string target, IReadOnlyList<PrivateFolderFile> files, PrivateFolderPublisherTestHooks hooks) =>
            PrivateFolderPublisher.Publish(target, files, hooks, CancellationToken.None);

        private static PrivateFolderFile[] Bundle() =>
        [
            Entry("code", "00001.py", "print(1)"),
            Entry("bodies", "00001.bin", "body"),
            Entry(null, "summary.json", "{}"),
        ];

        private static PrivateFolderFile Entry(string folder, string name, string text) =>
            new(folder, name, stream => stream.Write(Encoding.UTF8.GetBytes(text)));
    }
}
