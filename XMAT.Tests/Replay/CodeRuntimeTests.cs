// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text;
using XMAT.Operations.Replay;
using XMAT.Tests.Cli;

namespace XMAT.Tests.Replay
{
    public sealed class CodeRuntimeTests
    {
        private const string Aliases = @"C:\Users\someone\AppData\Local\Microsoft\WindowsApps";

        private const string Launcher = @"C:\Program Files\WindowsApps\" +
            @"Microsoft.DesktopAppInstaller_1.30.320.0_x64__8wekyb3d8bbwe\AppInstallerPythonRedirector.exe";

        private const string StorePython = @"C:\Program Files\WindowsApps\" +
            @"PythonSoftwareFoundation.Python.3.12_3.12.2800.0_x64__qbz5n2kfra8p0\python.exe";

        private static readonly string Cmd = Path.Join(Environment.SystemDirectory, "cmd.exe");

        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(40);

        internal static string StoreAlias => Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps",
            "python.exe");

        [Fact]
        public void TheStoresLauncher_IsPassedOver_ForAPythonInALaterFolder()
        {
            RuntimeProbe probe = Probe(
                (Path.Join(Aliases, "python.exe"), Launcher, null, null),
                (Launcher, null, "Microsoft Desktop App Installer", "1.30"),
                (@"D:\Python312\python.exe", null, "Python", "3.12"));

            Assert.Equal(@"D:\Python312\python.exe", CodeRuntimes.FindPython(probe, [Aliases, @"D:\Python312"]));
            Assert.Null(CodeRuntimes.FindPython(probe, [Aliases]));
        }

        [Fact]
        public void AStorePython_IsTaken_AndItsAliasIsWhatRuns()
        {
            RuntimeProbe probe = Probe(
                (Path.Join(Aliases, "python.exe"), StorePython, null, null),
                (StorePython, null, "Python", "3.12"));

            Assert.Equal(Path.Join(Aliases, "python.exe"), CodeRuntimes.FindPython(probe, [Aliases]));
        }

        [Fact]
        public void APythonInAFolderNamedWindowsApps_IsTaken()
        {
            const string Folder = @"D:\Tools\WindowsApps\Python311";
            RuntimeProbe probe = Probe((Path.Join(Folder, "python.exe"), null, "Python", "3.11"));

            Assert.Equal(Path.Join(Folder, "python.exe"), CodeRuntimes.FindPython(probe, [Folder]));
        }

        [Theory]
        [InlineData("3.9", false)]
        [InlineData("3.10", true)]
        [InlineData("3.14", true)]
        public void Python_IsTakenFrom310(string version, bool taken)
        {
            RuntimeProbe probe = Probe((@"D:\Python\python.exe", null, "Python", version));

            Assert.Equal(taken ? @"D:\Python\python.exe" : null, CodeRuntimes.FindPython(probe, [@"D:\Python"]));
        }

        [Fact]
        public void AnAliasThatCannotBeRead_IsPassedOver()
        {
            RuntimeProbe probe = Probe(
                (Path.Join(Aliases, "python.exe"), string.Empty, null, null),
                (@"D:\Python312\python.exe", null, "Python", "3.12"));

            Assert.Equal(@"D:\Python312\python.exe", CodeRuntimes.FindPython(probe, [Aliases, @"D:\Python312"]));
        }

        [Theory]
        [InlineData("PowerShell", "7.3", false)]
        [InlineData("PowerShell", "7.4", true)]
        [InlineData("PowerShell", "7.6", true)]
        [InlineData("Microsoft\u00ae Windows\u00ae Operating System", "10.0", false)]
        public void PowerShell_IsTakenFrom74_AndWindowsPowerShellNever(string product, string version, bool taken)
        {
            RuntimeProbe probe = Probe((@"D:\PowerShell\pwsh.exe", null, product, version));

            Assert.Equal(taken ? @"D:\PowerShell\pwsh.exe" : null, CodeRuntimes.FindPwsh(probe, [@"D:\PowerShell"]));
        }

        [Fact]
        public void AnAliasTarget_IsReadFromItsReparseData()
        {
            static byte[] Data(int version, string strings) =>
                [.. BitConverter.GetBytes(version), .. Encoding.Unicode.GetBytes(strings)];

            Assert.Equal(
                StorePython, AppExecutionAlias.Target(Data(3, "Package\0Package!App\0" + StorePython + "\0" + "0\0")));
            Assert.Throws<IOException>(() => AppExecutionAlias.Target(Data(2, "P\0A\0" + StorePython + "\0" + "0\0")));
            Assert.Throws<IOException>(() => AppExecutionAlias.Target(Data(3, "P\0A\0python.exe\0" + "0\0")));
            Assert.Throws<IOException>(() => AppExecutionAlias.Target(Data(3, "P\0A\0")));
            Assert.Throws<IOException>(() => AppExecutionAlias.Target([3, 0]));
        }

        [StorePythonAliasFact]
        public void TheInstalledStoreAlias_IsTakenOnlyForAPython()
        {
            string target = AppExecutionAlias.TargetOf(StoreAlias);
            (string product, Version version) = RuntimeProbe.Current.Describe(target);
            bool python = product == "Python" && version >= new Version(3, 10);
            string[] aliases = [Path.GetDirectoryName(StoreAlias)];

            Assert.True(Path.IsPathFullyQualified(target), target);
            Assert.Equal(
                python ? StoreAlias : null,
                CodeRuntimes.Find("python.exe", "Python", new Version(3, 10), RuntimeProbe.Current, aliases));
            if (Path.GetFileName(target).Equals("AppInstallerPythonRedirector.exe", StringComparison.OrdinalIgnoreCase))
            {
                Assert.False(python);
            }
        }

        [Fact]
        public void CSharp_IsBuiltWithoutTheTestsEnvironment_ThenRunsWithIt()
        {
            const string Program = @"C:\work\code\00001.cs";
            const string Value = "http://127.0.0.1:9/test-only";
            string[] names =
            [
                "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "SSL_CERT_FILE", "SSL_CERT_DIR",
                "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE", "SSLKEYLOGFILE",
            ];

            IReadOnlyList<CodeRunPhase> phases = CodeRuntimes.Phases(
                CodeLanguage.CSharp, Program, environment => Array.ForEach(names, name => environment[name] = Value));

            Assert.Equal(new[] { "build", "run" }, phases.Select(phase => phase.Name));
            CodeRunPhase build = phases[0];
            CodeRunPhase run = phases[1];
            Assert.Equal(new[] { "build", Program, "-p:NuGetAudit=false" }, build.Arguments);
            Assert.Equal(new[] { "run", "--file", Program, "--no-build" }, run.Arguments);
            Assert.Equal((CodeRuntimes.BuildTimeout, CodeRuntimes.ProgramTimeout), (build.Timeout, run.Timeout));
            Assert.DoesNotContain(build.Environment, variable => variable.Value == Value);
            Assert.All(names, name => Assert.Equal(Value, run.Environment[name]));
            foreach (CodeRunPhase phase in phases)
            {
                Assert.Equal(
                    ("1", "0", "false", "1", "true", "true"),
                    (phase.Environment["MSBUILDDISABLENODEREUSE"], phase.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"],
                        phase.Environment["UseSharedCompilation"], phase.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"],
                        phase.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"],
                        phase.Environment["DOTNET_CLI_DISABLE_FILE_BASED_APP_ARTIFACTS_AUTOMATIC_CLEANUP"]));
                Assert.DoesNotContain(
                    phase.Environment.Keys,
                    name => name.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("MSBUILDDISABLENODEREUSE", StringComparison.OrdinalIgnoreCase));
            }
        }

        [Theory]
        [InlineData("powershell")]
        [InlineData("python")]
        public void PowerShellAndPython_RunTheProgramAlone_WithTheTestsEnvironment(string name)
        {
            const string Program = @"C:\work\code\00001";
            const string Value = "http://127.0.0.1:9/test-only";

            CodeRunPhase run = Assert.Single(CodeRuntimes.Phases(
                CodeExports.Language(name), Program, environment => environment["HTTPS_PROXY"] = Value));

            Assert.Equal(("run", Program, CodeRuntimes.ProgramTimeout), (run.Name, run.Arguments[^1], run.Timeout));
            Assert.Equal(Value, run.Environment["HTTPS_PROXY"]);
            if (name == "powershell")
            {
                Assert.Equal(
                    ("1", "Off"),
                    (run.Environment["POWERSHELL_TELEMETRY_OPTOUT"], run.Environment["POWERSHELL_UPDATECHECK"]));
            }
        }

        [Fact]
        public async Task ARunThatTimesOut_EndsEveryProcessOfItsJob_AndNoOther()
        {
            using var directory = new CliTestDirectory();
            string work = Path.Join(directory.Root, "work");
            Directory.CreateDirectory(work);
            using Process unrelated = StartUnrelated();
            try
            {
                var clock = Stopwatch.StartNew();

                await Assert.ThrowsAsync<TimeoutException>(() => JobProcess.RunAsync(
                    Cmd,
                    ["/d", "/c", "start /b ping -n 60 127.0.0.1 > held.txt & ping -n 60 127.0.0.1 >nul"],
                    work,
                    JobProcess.CurrentEnvironment(),
                    TimeSpan.FromSeconds(2)));

                Assert.True(clock.Elapsed < Bound, clock.Elapsed.ToString());
                File.Delete(Path.Join(work, "held.txt"));
                Directory.Delete(work);
                Assert.False(unrelated.HasExited);
            }
            finally
            {
                unrelated.Kill();
                await unrelated.WaitForExitAsync();
            }
        }

        [Fact]
        public async Task AProcessThatOutlivesItsProgram_IsEnded_AndItsProgramsOutputIsDrained()
        {
            using var directory = new CliTestDirectory();
            string work = Path.Join(directory.Root, "work");
            Directory.CreateDirectory(work);
            var clock = Stopwatch.StartNew();

            JobRun run = await JobProcess.RunAsync(
                Cmd,
                ["/d", "/c", "start /b ping -n 60 127.0.0.1 > held.txt & echo drained& exit 3"],
                work,
                JobProcess.CurrentEnvironment(),
                TimeSpan.FromSeconds(50));

            Assert.True(clock.Elapsed < Bound, clock.Elapsed.ToString());
            Assert.Equal((3, "drained"), (run.ExitCode, run.Output.Trim()));
            Assert.True(run.Leftovers >= 1, run.ToString());
            File.Delete(Path.Join(work, "held.txt"));
            Directory.Delete(work);
        }

        [Fact]
        public async Task AJobThatCannotBeEnded_FailsTheRun_AndClosingItEndsItsProcesses()
        {
            using var directory = new CliTestDirectory();
            string work = Path.Join(directory.Root, "work");
            Directory.CreateDirectory(work);
            var clock = Stopwatch.StartNew();

            await Assert.ThrowsAsync<InvalidOperationException>(() => JobProcess.RunAsync(
                Cmd,
                ["/d", "/c", "start /b ping -n 60 127.0.0.1 > held.txt & exit 0"],
                work,
                JobProcess.CurrentEnvironment(),
                TimeSpan.FromSeconds(50),
                endJob: _ => false));

            Assert.True(clock.Elapsed < Bound, clock.Elapsed.ToString());
            File.Delete(Path.Join(work, "held.txt"));
            Directory.Delete(work);
        }

        private static Process StartUnrelated()
        {
            var start = new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "PING.EXE"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.SystemDirectory,
            };
            foreach (string argument in new[] { "-n", "60", "127.0.0.1" })
            {
                start.ArgumentList.Add(argument);
            }

            return Process.Start(start);
        }

        private static RuntimeProbe Probe(params (string Path, string Alias, string Product, string Version)[] files)
        {
            Dictionary<string, (string Path, string Alias, string Product, string Version)> known =
                files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
            return new RuntimeProbe(
                known.ContainsKey,
                path => known[path].Alias?.Length == 0
                    ? throw new IOException("The alias cannot be read.")
                    : known[path].Alias,
                path => known.TryGetValue(path, out var file) && file.Product != null
                    ? (file.Product, new Version(file.Version))
                    : throw new FileNotFoundException("No such file.", path));
        }
    }

    public sealed class StorePythonAliasFactAttribute : FactAttribute
    {
        public StorePythonAliasFactAttribute()
        {
            string alias = CodeRuntimeTests.StoreAlias;
            if (!File.Exists(alias) || (File.GetAttributes(alias) & FileAttributes.ReparsePoint) == 0)
            {
                Skip = "No app execution alias of python.exe is installed here.";
            }
        }
    }
}
