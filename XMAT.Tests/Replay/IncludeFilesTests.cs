// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Operations.Replay;
using XMAT.Tests.Cli;

namespace XMAT.Tests.Replay
{
    // The guarded read of an included file (IncludeFiles): a regular file on a local NTFS or ReFS drive, reached
    // without a junction or symbolic link anywhere on its path, read once while nothing else can write it, and never
    // longer than what it is offered. Files are made under the test output, and junctions need no privilege.
    public sealed class IncludeFilesTests
    {
        [Fact]
        public async Task Read_ReadsARegularLocalFile_Exactly()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "a.bin");
            File.WriteAllBytes(path, new byte[] { 0, 1, 255 });

            ReplayBodyRead read = await IncludeFiles.ReadAsync(path, 3, CancellationToken.None);

            Assert.Null(read.Code);
            Assert.Equal(new byte[] { 0, 1, 255 }, read.Body);
        }

        // A junction on the way to the file, as its folder or further up, is refused, and what it points to is not
        // read, although the same file can be read by its own path.
        [Theory]
        [InlineData("folder")]
        [InlineData("ancestor")]
        public async Task Read_RefusesAPathThroughAJunction(string where)
        {
            using var directory = new CliTestDirectory();
            string real = Directory.CreateDirectory(Path.Join(directory.Root, "real", "inner")).FullName;
            File.WriteAllBytes(Path.Join(real, "a.bin"), new byte[] { 1 });
            string link = Path.Join(directory.Root, "link");
            Links.Junction(link, where == "folder" ? real : Path.Join(directory.Root, "real"));
            string through = where == "folder" ? Path.Join(link, "a.bin") : Path.Join(link, "inner", "a.bin");

            ReplayBodyRead refused = await IncludeFiles.ReadAsync(through, 10, CancellationToken.None);
            ReplayBodyRead direct = await IncludeFiles.ReadAsync(Path.Join(real, "a.bin"), 10, CancellationToken.None);

            Assert.Equal((null, IncludeCodes.UnsupportedFile), (refused.Body, refused.Code));
            Assert.Equal(new byte[] { 1 }, direct.Body);
        }

        [SymbolicLinkFact]
        public async Task Read_RefusesASymbolicLinkToAFile()
        {
            using var directory = new CliTestDirectory();
            string target = Path.Join(directory.Root, "target.bin");
            File.WriteAllBytes(target, new byte[] { 1 });
            string link = Path.Join(directory.Root, "link.bin");
            File.CreateSymbolicLink(link, target);

            ReplayBodyRead read = await IncludeFiles.ReadAsync(link, 10, CancellationToken.None);

            Assert.Equal((null, IncludeCodes.UnsupportedFile), (read.Body, read.Code));
        }

        // A short 8.3 alias names the same file by another spelling, the file's or a folder's on its path, the last or
        // one further up: none is read, while each file reads by its own names.
        [ShortNameFact]
        public async Task Read_RefusesAShortAlias_OfTheFileOrOfAFolderOnItsPath()
        {
            using var directory = new CliTestDirectory();
            string folder = Directory.CreateDirectory(Path.Join(directory.Root, "folder-with-a-long-name")).FullName;
            string file = Path.Join(folder, "file-with-a-long-name.bin");
            string plain = Path.Join(folder, "a.bin");
            string inner = Path.Join(Directory.CreateDirectory(Path.Join(folder, "inner")).FullName, "b.bin");
            File.WriteAllBytes(file, new byte[] { 1 });
            File.WriteAllBytes(plain, new byte[] { 2 });
            File.WriteAllBytes(inner, new byte[] { 3 });
            (string Alias, string Long)[] aliases =
            {
                (Path.Join(folder, Path.GetFileName(ShortNames.Of(file))), file),
                (Path.Join(ShortNames.Of(folder), "a.bin"), plain),
                (Path.Join(directory.Root, Path.GetFileName(ShortNames.Of(folder)), "inner", "b.bin"), inner),
            };

            foreach ((string alias, string path) in aliases)
            {
                ReplayBodyRead read = await IncludeFiles.ReadAsync(alias, 10, CancellationToken.None);
                ReplayBodyRead named = await IncludeFiles.ReadAsync(path, 10, CancellationToken.None);

                Assert.NotEqual(path, alias, StringComparer.OrdinalIgnoreCase);
                Assert.Equal((null, IncludeCodes.UnsupportedFile), (read.Body, read.Code));
                Assert.Equal(File.ReadAllBytes(path), named.Body);
            }
        }

        // A missing file or folder is not found; a folder where the file should be cannot be read.
        [Theory]
        [InlineData("missing-file", IncludeCodes.NotFound)]
        [InlineData("missing-folder", IncludeCodes.NotFound)]
        [InlineData("folder", IncludeCodes.Unreadable)]
        public async Task Read_SaysWhyAPathIsNotAFileItCanRead(string kind, string code)
        {
            using var directory = new CliTestDirectory();
            string path = kind == "missing-folder"
                ? Path.Join(directory.Root, "missing", "a.bin")
                : Path.Join(directory.Root, "a.bin");
            if (kind == "folder")
            {
                Directory.CreateDirectory(path);
            }

            ReplayBodyRead read = await IncludeFiles.ReadAsync(path, 10, CancellationToken.None);

            Assert.Equal((null, code), (read.Body, read.Code));
        }

        // A file longer than its offer is refused before it is read; one of exactly its offer is read.
        [Fact]
        public async Task Read_RefusesAFileLongerThanItsOffer()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "a.bin");
            IncludeTestSupport.Sized(path, 1024);

            ReplayBodyRead over = await IncludeFiles.ReadAsync(path, 1023, CancellationToken.None);
            ReplayBodyRead exact = await IncludeFiles.ReadAsync(path, 1024, CancellationToken.None);

            Assert.Equal((null, IncludeCodes.TooLarge), (over.Body, over.Code));
            Assert.Equal(1024, exact.Body.Length);
        }

        // The file is read only while nothing else can write it: one that another program holds open for writing is not
        // read, and one held only for reading is.
        [Fact]
        public async Task Read_RefusesAFileThatAnotherProgramCanWrite()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "a.bin");
            File.WriteAllBytes(path, new byte[] { 1, 2 });
            ReplayBodyRead written;
            ReplayBodyRead shared;

            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                written = await IncludeFiles.ReadAsync(path, 10, CancellationToken.None);
            }

            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                shared = await IncludeFiles.ReadAsync(path, 10, CancellationToken.None);
            }

            Assert.Equal((null, IncludeCodes.Unreadable), (written.Body, written.Code));
            Assert.Equal(new byte[] { 1, 2 }, shared.Body);
        }

        // A path outside the grammar is refused as it is, also when it names a file that can be read another way.
        [Fact]
        public async Task Read_RefusesAPathOutsideTheGrammar()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "a.bin");
            File.WriteAllBytes(path, new byte[] { 1 });

            foreach (string other in new[]
            {
                @"\\?\" + path,
                Path.Join(directory.Root, "..", Path.GetFileName(directory.Root), "a.bin"),
                path.Replace('\\', '/'),
                @"\\localhost\xmat-include-none\a.bin",
                "a.bin",
            })
            {
                ReplayBodyRead read = await IncludeFiles.ReadAsync(other, 10, CancellationToken.None);

                Assert.Equal((null, IncludeCodes.UnsupportedFile), (read.Body, read.Code));
            }
        }

        [Fact]
        public async Task Read_StopsWhenCancelled()
        {
            using var directory = new CliTestDirectory();
            string path = Path.Join(directory.Root, "a.bin");
            File.WriteAllBytes(path, new byte[16]);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => IncludeFiles.ReadAsync(path, 16, cancellation.Token));
        }
    }
}
