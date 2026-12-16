// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using XMAT.ApplicationServices;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;

namespace XMAT.Tests
{
    public class CaptureFileInputTests
    {
        [Fact]
        public async Task ScriptInputBindsOriginalBytesAndUsesBomAwareDesktopDecoding()
        {
            using var directory = new CaptureFileExportTests.DirectoryFixture();
            var path = Path.Combine(directory.Path, "source.txt");
            const string text = "// \u03bb\U0001F600\r\nParams.Continue = false;\n";
            await File.WriteAllTextAsync(path, text, Encoding.Unicode);
            var bytes = await File.ReadAllBytesAsync(path);
            var inputs = new CaptureFileInputs();
            var descriptor = await inputs.RegisterAsync(path, 65536);
            var source = await inputs.ReadScriptAsync(descriptor.Id, 65536);
            Assert.Equal(text, source.Source);
            Assert.Equal(descriptor, source.File);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), descriptor.Sha256);
            Assert.Equal(bytes.Length, descriptor.Length);
            Assert.Equal("source.txt", descriptor.FileName);
            Assert.Equal(descriptor.Id, (await inputs.RegisterAsync(path, 65536)).Id);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }

        [Fact]
        public async Task ChangedOrReplacedInputsCannotReuseTheReviewedIdentity()
        {
            using var directory = new CaptureFileExportTests.DirectoryFixture();
            var path = Path.Combine(directory.Path, "source.txt");
            await File.WriteAllTextAsync(path, "original source");
            var inputs = new CaptureFileInputs();
            var original = await inputs.RegisterAsync(path, 65536);
            await File.WriteAllTextAsync(path, "modified source");
            Assert.Equal(CaptureFileFailure.InputChanged, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.ReadScriptAsync(original.Id, 65536))).Failure);
            var changed = await inputs.RegisterAsync(path, 65536);
            Assert.NotEqual(original.Id, changed.Id);
            var replacement = Path.Combine(directory.Path, "replacement.txt");
            await File.WriteAllTextAsync(replacement, "modified source");
            File.Move(replacement, path, overwrite: true);
            Assert.Equal(CaptureFileFailure.InputChanged, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.ValidateAsync(changed.Id, 65536))).Failure);
            Assert.NotEqual(changed.Id, (await inputs.RegisterAsync(path, 65536)).Id);
        }

        [Fact]
        public async Task CaptureInputsCopyOnlyTheReviewedBytesAndCannotBeDecodedAsScriptSources()
        {
            using var directory = new CaptureFileExportTests.DirectoryFixture();
            var path = Path.Combine(directory.Path, "capture.xmatcap");
            CaptureFileLoadTests.WriteCapture(path, [("loaded", CaptureType.WebProxy)]);
            var bytes = await File.ReadAllBytesAsync(path);
            var inputs = new CaptureFileInputs();
            var input = await inputs.RegisterAsync(path, 65536);
            using var output = new MemoryStream();
            Assert.Equal(input, await inputs.CopyCaptureAsync(input.Id, output, 65536));
            Assert.Equal(bytes, output.ToArray());
            Assert.Equal(CaptureFileFailure.InvalidPath, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.ReadScriptAsync(input.Id, 65536))).Failure);
            Assert.Equal(QueryError.ResultLimit, (await Assert.ThrowsAsync<QueryException>(() =>
                inputs.CopyCaptureAsync(input.Id, output, 1))).Error);
            var scriptPath = Path.Combine(directory.Path, "script.txt");
            await File.WriteAllTextAsync(scriptPath, "// source");
            var script = await inputs.RegisterAsync(scriptPath, 65536);
            Assert.Equal(CaptureFileFailure.InvalidPath, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.CopyCaptureAsync(script.Id, output, 65536))).Failure);
            await File.WriteAllBytesAsync(path, [0, 0xff, 0x80, 1, 2, 0, 4]);
            Assert.Equal(CaptureFileFailure.InputChanged, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.CopyCaptureAsync(input.Id, output, 65536))).Failure);
        }

        [Fact]
        public void InputHandlePinsTheReviewedFileAgainstWritesAndReplacement()
        {
            using var directory = new CaptureFileExportTests.DirectoryFixture();
            var path = Path.Combine(directory.Path, "source.txt");
            var replacement = Path.Combine(directory.Path, "replacement.txt");
            File.WriteAllText(path, "reviewed");
            File.WriteAllText(replacement, "changed");
            using (var folder = new WindowsExportFolder(directory.Path))
            using (var file = folder.OpenInput("source.txt", out _))
            {
                Assert.Throws<IOException>(() => File.WriteAllText(path, "changed"));
                var blocked = Record.Exception(() => File.Move(replacement, path, overwrite: true));
                Assert.True(blocked is IOException or UnauthorizedAccessException);
                using var reader = new StreamReader(file, leaveOpen: true);
                Assert.Equal("reviewed", reader.ReadToEnd());
            }
            File.Move(replacement, path, overwrite: true);
            Assert.Equal("changed", File.ReadAllText(path));
        }

        [Fact]
        public async Task BothOriginalAndDecodedInputsMustFitTheApprovedBudget()
        {
            using var directory = new CaptureFileExportTests.DirectoryFixture();
            var path = Path.Combine(directory.Path, "source.txt");
            await File.WriteAllTextAsync(path, new string('x', 5000));
            var inputs = new CaptureFileInputs();
            Assert.Equal(QueryError.ResultLimit, (await Assert.ThrowsAsync<QueryException>(() =>
                inputs.RegisterAsync(path, 100))).Error);
            Assert.Empty(inputs.GetInputs());
            await File.WriteAllBytesAsync(path, [0xff]);
            var input = await inputs.RegisterAsync(path, 1);
            Assert.Equal(QueryError.ResultLimit, (await Assert.ThrowsAsync<QueryException>(() =>
                inputs.ReadScriptAsync(input.Id, 1))).Error);
            Assert.Equal(new byte[] { 0xff }, await File.ReadAllBytesAsync(path));
        }

        // Only the summary reader reads a replay summary, from the reviewed bytes, and never over its own 32 MiB bound.
        [Fact]
        public async Task ReplaySummaryInputsAreReadOnlyAsSummariesAndWithinTheirOwnBound()
        {
            using var directory = new CaptureFileExportTests.DirectoryFixture();
            var path = Path.Join(directory.Path, "summary.json");
            const string text = "{\"schema\":\"xmat-replay/1\"}";
            await File.WriteAllTextAsync(path, text);
            var inputs = new CaptureFileInputs();
            var input = await inputs.RegisterAsync(path, long.MaxValue);
            Assert.Equal(CaptureInputKind.ReplaySummary, input.Kind);
            var read = await inputs.ReadReplaySummaryAsync(input.Id, long.MaxValue, async (descriptor, stream, token) =>
            {
                using var reader = new StreamReader(stream, leaveOpen: true);
                return (descriptor, await reader.ReadToEndAsync(token));
            });
            Assert.Equal((input, text), read);

            // No other reader takes it, and its reader takes nothing else.
            using var output = new MemoryStream();
            Assert.Equal(CaptureFileFailure.InvalidPath, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.ReadScriptAsync(input.Id, 65536))).Failure);
            Assert.Equal(CaptureFileFailure.InvalidPath, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.CopyCaptureAsync(input.Id, output, 65536))).Failure);
            Assert.Equal(CaptureFileFailure.InvalidPath, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.CopySazAsync(input.Id, output, 65536))).Failure);
            Assert.Empty(output.ToArray());
            var scriptPath = Path.Join(directory.Path, "script.txt");
            await File.WriteAllTextAsync(scriptPath, "// source");
            var script = await inputs.RegisterAsync(scriptPath, 65536);
            Assert.Equal(CaptureFileFailure.InvalidPath, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.ReadReplaySummaryAsync(script.Id, 65536, (_, _, _) => Task.FromResult(true)))).Failure);

            // Changed bytes are never read as the reviewed summary.
            await File.WriteAllTextAsync(path, "{\"schema\":\"xmat-replay/2\"}");
            var called = false;
            Assert.Equal(CaptureFileFailure.InputChanged, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                inputs.ReadReplaySummaryAsync(input.Id, 65536, (_, _, _) =>
                {
                    called = true;
                    return Task.FromResult(true);
                }))).Failure);
            Assert.False(called);

            // One byte over 32 MiB is refused as a summary, whatever the caller allows, but not as a script.
            var large = Path.Join(directory.Path, "large.json");
            using (var file = File.Create(large))
                file.SetLength(ReplaySummaryReader.MaximumInputBytes + 1);
            Assert.Equal(QueryError.ResultLimit, (await Assert.ThrowsAsync<QueryException>(() =>
                inputs.RegisterAsync(large, long.MaxValue))).Error);
            var largeScript = Path.Join(directory.Path, "large.txt");
            File.Move(large, largeScript);
            Assert.Equal(CaptureInputKind.ScriptSource, (await inputs.RegisterAsync(largeScript, long.MaxValue)).Kind);
            File.Delete(largeScript);

            // At exactly 32 MiB it is registered, and read only within the bound that the reader is given.
            var bounded = Path.Join(directory.Path, "bounded.json");
            using (var file = File.Create(bounded))
                file.SetLength(ReplaySummaryReader.MaximumInputBytes);
            var exact = await inputs.RegisterAsync(bounded, long.MaxValue);
            Assert.Equal(ReplaySummaryReader.MaximumInputBytes, exact.Length);
            Assert.Equal(QueryError.ResultLimit, (await Assert.ThrowsAsync<QueryException>(() =>
                inputs.ReadReplaySummaryAsync(exact.Id, ReplaySummaryReader.MaximumInputBytes - 1,
                    (_, _, _) => Task.FromResult(true)))).Error);
            Assert.True(await inputs.ReadReplaySummaryAsync(exact.Id, long.MaxValue, (_, stream, _) =>
                Task.FromResult(stream.Length == ReplaySummaryReader.MaximumInputBytes)));
        }

        [Fact]
        public async Task ReplacedParentDirectoryCannotReuseAnApprovedInput()
        {
            using var directory = new CaptureFileExportTests.DirectoryFixture();
            var path = Path.Combine(directory.Path, "source.txt");
            await File.WriteAllTextAsync(path, "// reviewed");
            var inputs = new CaptureFileInputs();
            var input = await inputs.RegisterAsync(path, 65536);
            var previous = directory.Path + ".previous";
            Directory.Move(directory.Path, previous);
            Directory.CreateDirectory(directory.Path);
            try
            {
                await File.WriteAllTextAsync(path, "// reviewed");
                Assert.Equal(CaptureFileFailure.InputChanged, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                    inputs.ReadScriptAsync(input.Id, 65536))).Failure);
                Assert.NotEqual(input.Id, (await inputs.RegisterAsync(path, 65536)).Id);
            }
            finally { Directory.Delete(previous, recursive: true); }
        }

        [Theory]
        [InlineData(@"\\server\share\script.txt")]
        [InlineData(@"\\?\C:\script.txt")]
        [InlineData(@"C:script.txt")]
        [InlineData(@"relative\script.txt")]
        [InlineData(@"C:\script.txt:stream")]
        [InlineData(@"C:\capture.zip")]
        public async Task NonLocalOrUntypedPathsCannotBeRegistered(string path)
        {
            Assert.Equal(CaptureFileFailure.InvalidPath, (await Assert.ThrowsAsync<CaptureFileException>(() =>
                new CaptureFileInputs().RegisterAsync(path, 65536))).Failure);
        }
    }
}
