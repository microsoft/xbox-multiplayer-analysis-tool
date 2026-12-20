// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;

namespace XMAT.Tests.Replay
{
    internal static class CodeExports
    {
        internal static CodeLanguage Language(string name) => name switch
        {
            "powershell" => CodeLanguage.PowerShell,
            "csharp" => CodeLanguage.CSharp,
            "python" => CodeLanguage.Python,
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        internal static string Extension(CodeLanguage language) => language switch
        {
            CodeLanguage.PowerShell => ".ps1",
            CodeLanguage.CSharp => ".cs",
            _ => ".py",
        };

        internal static string Literal(CodeLanguage language, string value) => language switch
        {
            CodeLanguage.PowerShell => PowerShellCodeRenderer.Literal(value),
            CodeLanguage.CSharp => CSharpCodeRenderer.Literal(value),
            _ => PythonCodeRenderer.Literal(value),
        };

        internal static CodeExportRequest Request(
            RequestReplayDraft draft,
            CodeLanguage language,
            ReplayHttpVersion version = ReplayHttpVersion.Auto,
            bool inline = true) =>
            new(draft, new ReplayTransportOptions(version), 0, language, inline);

        internal static Task<OperationResult<CodeExport>> ExecuteAsync(
            CodeExportRequest request, CancellationToken cancellationToken = default) =>
            new RequestCodeExportOperation().ExecuteAsync(request, OperationContext.None, cancellationToken);

        internal static async Task<CodeExport> PrepareAsync(
            RequestReplayDraft draft,
            CodeLanguage language,
            ReplayHttpVersion version = ReplayHttpVersion.Auto,
            bool inline = true)
        {
            OperationResult<CodeExport> result = await ExecuteAsync(Request(draft, language, version, inline));
            Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(diagnostic => diagnostic.Code)));
            return result.Value;
        }

        internal static byte[] Render(CodeExport export, CodeBodyFile bodyFile = null, CodeExportTestHooks hooks = null)
        {
            using var stream = new MemoryStream();
            if (hooks == null)
            {
                RequestCodeRenderer.Write(export, bodyFile, stream, CancellationToken.None);
            }
            else
            {
                RequestCodeRenderer.WriteWithTestHooks(export, bodyFile, hooks, stream, CancellationToken.None);
            }

            return stream.ToArray();
        }

        internal static string Text(
            CodeExport export, CodeBodyFile bodyFile = null, CodeExportTestHooks hooks = null) =>
            Encoding.UTF8.GetString(Render(export, bodyFile, hooks)).TrimStart('\uFEFF');

        internal static CodeExportTestHooks Trusting(TestCertificateAuthority authority) =>
            new(authority.Root.ExportCertificatePem());

        internal static string WriteProgram(
            string folder, string name, CodeExport export, bool bodyFile, CodeExportTestHooks hooks = null)
        {
            string program = Path.Join(folder, name, "code", "00001" + Extension(export.Language));
            Directory.CreateDirectory(Path.GetDirectoryName(program));
            CodeBodyFile body = null;
            if (bodyFile)
            {
                body = new CodeBodyFile(1);
                string path = Path.Join(folder, name, "bodies", "00001.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, export.Body.ToArray());
            }

            File.WriteAllBytes(program, Render(export, body, hooks));
            return program;
        }
    }

    internal sealed record RuntimeProbe(
        Func<string, bool> Exists,
        Func<string, string> AliasTarget,
        Func<string, (string Product, Version Version)> Describe)
    {
        internal static RuntimeProbe Current { get; } = new(File.Exists, AppExecutionAlias.TargetOf, DescribeFile);

        private static (string Product, Version Version) DescribeFile(string path)
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
            return (info.ProductName, new Version(info.FileMajorPart, info.FileMinorPart));
        }
    }

    internal sealed record CodeRunPhase(
        string Name,
        string Executable,
        string[] Arguments,
        IReadOnlyDictionary<string, string> Environment,
        TimeSpan Timeout);

    internal sealed class CodeBuildException : Exception
    {
        internal CodeBuildException(string message, Exception inner = null)
            : base(message, inner)
        {
        }
    }

    internal static class CodeRuntimes
    {
        internal static readonly TimeSpan ProgramTimeout = TimeSpan.FromSeconds(120);

        internal static readonly TimeSpan BuildTimeout = TimeSpan.FromSeconds(300);

        private static readonly Lazy<string> PwshPath = new(() => FindPwsh(RuntimeProbe.Current, PathFolders()));
        private static readonly Lazy<string> DotnetPath = new(FindDotnet);
        private static readonly Lazy<string> PythonPath = new(() => FindPython(RuntimeProbe.Current, PathFolders()));

        private static readonly ConcurrentDictionary<string, string> Built = new(StringComparer.OrdinalIgnoreCase);

        internal static string Pwsh => PwshPath.Value;

        internal static string Dotnet => DotnetPath.Value;

        internal static string Python => PythonPath.Value;

        internal static string WindowsPowerShell =>
            Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

        internal static string Missing(CodeLanguage language) => language switch
        {
            CodeLanguage.PowerShell => Pwsh == null ? "PowerShell 7.4 or later (pwsh.exe) was not found." : null,
            CodeLanguage.CSharp => Dotnet == null ? "The .NET 10 SDK (dotnet.exe) was not found." : null,
            _ => Python == null ? "Python 3.10 or later (python.exe) was not found." : null,
        };

        internal static bool OnCi => CurlScripts.OnCi || IsTrue("CI");

        internal static string SkipReason(CodeLanguage language) => OnCi ? null : Missing(language);

        internal static string Describe(CodeLanguage language)
        {
            string executable = language switch
            {
                CodeLanguage.PowerShell => Pwsh,
                CodeLanguage.CSharp => Dotnet,
                _ => Python,
            };
            if (executable == null)
            {
                return Missing(language);
            }

            if (language == CodeLanguage.CSharp)
            {
                return executable + " (.NET SDK " + NewestSdk(executable) + ")";
            }

            FileVersionInfo info = FileVersionInfo.GetVersionInfo(
                RuntimeProbe.Current.AliasTarget(executable) ?? executable);
            return executable + " (" + info.ProductName + " " + info.ProductVersion + ")";
        }

        internal static string FindPwsh(RuntimeProbe probe, IEnumerable<string> folders) =>
            Find("pwsh.exe", "PowerShell", new Version(7, 4), probe, folders.Append(Path.Join(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7")));

        internal static string FindPython(RuntimeProbe probe, IEnumerable<string> folders) =>
            Find("python.exe", "Python", new Version(3, 10), probe, folders.Concat(PythonInstallFolders()));

        internal static string Find(
            string executable, string product, Version minimum, RuntimeProbe probe, IEnumerable<string> folders) =>
            folders.Select(folder => Path.Join(folder, executable))
                .FirstOrDefault(candidate => probe.Exists(candidate) && Resolves(candidate, product, minimum, probe));

        internal static IReadOnlyList<CodeRunPhase> Phases(
            CodeLanguage language,
            string program,
            Action<IDictionary<string, string>> environment = null,
            string host = null)
        {
            Dictionary<string, string> variables = language switch
            {
                CodeLanguage.PowerShell => PowerShellEnvironment(),
                CodeLanguage.CSharp => SdkEnvironment(),
                _ => JobProcess.CurrentEnvironment(),
            };
            environment?.Invoke(variables);
            CodeRunPhase Run(string executable, params string[] arguments) =>
                new("run", executable, arguments, variables, ProgramTimeout);

            return language switch
            {
                CodeLanguage.PowerShell => new[]
                {
                    Run(host ?? Pwsh, "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                        program),
                },
                CodeLanguage.CSharp => new[]
                {
                    new CodeRunPhase(
                        "build", Dotnet, ["build", program, "-p:NuGetAudit=false"], SdkEnvironment(), BuildTimeout),
                    Run(Dotnet, "run", "--file", program, "--no-build"),
                },
                _ => new[] { Run(Python, program) },
            };
        }

        internal static async Task<JobRun> RunAsync(
            CodeLanguage language,
            string program,
            string folder,
            Action<IDictionary<string, string>> environment = null,
            string host = null,
            Action<string> log = null)
        {
            IReadOnlyList<CodeRunPhase> phases = Phases(language, program, environment, host);
            if (phases.Any(phase => phase.Executable == null))
            {
                throw new InvalidOperationException(Missing(language));
            }

            foreach (CodeRunPhase build in phases.Where(phase => phase.Name == "build"))
            {
                await BuildAsync(build, program, folder, log);
            }

            CodeRunPhase run = phases.Single(phase => phase.Name == "run");
            return await JobProcess.RunAsync(run.Executable, run.Arguments, folder, run.Environment, run.Timeout);
        }

        internal static async Task BuildAsync(
            CodeRunPhase build, string program, string folder, Action<string> log = null)
        {
            string content = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(program)));
            if (Built.TryGetValue(program, out string built) && built == content)
            {
                log?.Invoke("C# build: up to date");
                return;
            }

            string limit = build.Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture);
            var clock = Stopwatch.StartNew();
            JobRun run;
            try
            {
                run = await JobProcess.RunAsync(
                    build.Executable, build.Arguments, folder, build.Environment, build.Timeout);
            }
            catch (TimeoutException ex)
            {
                throw new CodeBuildException(
                    $"C# build: the .NET SDK did not build {program} in {limit} seconds; its job was ended, and the " +
                    "program never ran.",
                    ex);
            }
            catch (Exception ex)
            {
                throw new CodeBuildException($"C# build: {ex.Message} The program never ran.", ex);
            }

            string seconds = clock.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture);
            log?.Invoke($"C# build ({string.Join(' ', build.Arguments)}): {seconds} s; {run}");
            if (run.ExitCode != 0)
            {
                throw new CodeBuildException(
                    $"C# build: the .NET SDK could not build {program}, which never ran; {run}");
            }

            Built[program] = content;
        }

        internal static IEnumerable<string> PathFolders() =>
            (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator)
                .Select(folder => folder.Trim('"'))
                .Where(folder => folder.Length != 0);

        private static bool Resolves(string candidate, string product, Version minimum, RuntimeProbe probe)
        {
            try
            {
                (string name, Version version) = probe.Describe(probe.AliasTarget(candidate) ?? candidate);
                return string.Equals(name, product, StringComparison.Ordinal) && version >= minimum;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static IEnumerable<string> PythonInstallFolders()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] roots =
            [
                Path.Join(local, "Programs", "Python"),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Path.GetPathRoot(Environment.SystemDirectory),
            ];
            return roots.Where(Directory.Exists)
                .SelectMany(root => Directory.EnumerateDirectories(root, "Python3*"))
                .OrderByDescending(folder => folder, StringComparer.OrdinalIgnoreCase);
        }

        private static string FindDotnet()
        {
            IEnumerable<string> candidates = new[] { Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") }
                .Concat(PathFolders().Select(folder => Path.Join(folder, "dotnet.exe")))
                .Append(Path.Join(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"));
            return candidates.FirstOrDefault(candidate =>
                !string.IsNullOrEmpty(candidate) && File.Exists(candidate) && NewestSdk(candidate)?.Major >= 10);
        }

        private static Version NewestSdk(string dotnet)
        {
            string sdks = Path.Join(Path.GetDirectoryName(dotnet), "sdk");
            return Directory.Exists(sdks)
                ? Directory.EnumerateDirectories(sdks)
                    .Select(folder => Version.TryParse(Path.GetFileName(folder).Split('-')[0], out Version version)
                        ? version
                        : null)
                    .Max()
                : null;
        }

        private static Dictionary<string, string> SdkEnvironment()
        {
            Dictionary<string, string> variables = JobProcess.CurrentEnvironment();
            foreach (string name in variables.Keys
                .Where(name => name.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                variables.Remove(name);
            }

            variables["MSBUILDDISABLENODEREUSE"] = "1";
            variables["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
            variables["UseSharedCompilation"] = "false";
            variables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            variables["DOTNET_NOLOGO"] = "1";
            variables["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
            variables["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
            variables["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
            variables["DOTNET_CLI_DISABLE_FILE_BASED_APP_ARTIFACTS_AUTOMATIC_CLEANUP"] = "true";
            return variables;
        }

        private static Dictionary<string, string> PowerShellEnvironment()
        {
            Dictionary<string, string> variables = JobProcess.CurrentEnvironment();
            variables["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
            variables["POWERSHELL_UPDATECHECK"] = "Off";
            return variables;
        }

        private static bool IsTrue(string variable) =>
            string.Equals(Environment.GetEnvironmentVariable(variable), "true", StringComparison.OrdinalIgnoreCase);
    }

    internal static class AppExecutionAlias
    {
        private const uint AppExecLinkTag = 0x8000001B;
        private const uint GetReparsePoint = 0x000900A8;
        private const uint ShareAll = 0x7;
        private const uint OpenExisting = 3;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint BackupSemantics = 0x02000000;

        internal static string TargetOf(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                return null;
            }

            using SafeFileHandle handle = NativeMethods.CreateFileW(
                path, 0, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
            var buffer = new byte[16 * 1024];
            if (handle.IsInvalid || !NativeMethods.DeviceIoControl(
                handle, GetReparsePoint, IntPtr.Zero, 0, buffer, buffer.Length, out int returned, IntPtr.Zero))
            {
                throw new IOException("The reparse point could not be read.", Marshal.GetHRForLastWin32Error());
            }

            if (returned < 8 || BinaryPrimitives.ReadUInt32LittleEndian(buffer) != AppExecLinkTag)
            {
                return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName;
            }

            int length = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4));
            return Target(buffer.AsSpan(8, Math.Min(length, returned - 8)));
        }

        internal static string Target(ReadOnlySpan<byte> data)
        {
            if (data.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 3 || data.Length % 2 != 0)
            {
                throw new IOException("The alias is not of a known version.");
            }

            string[] strings = Encoding.Unicode.GetString(data[4..]).Split('\0');
            if (strings.Length < 4 || !Path.IsPathFullyQualified(strings[2]))
            {
                throw new IOException("The alias names no file that it starts.");
            }

            return strings[2];
        }

        private static class NativeMethods
        {
            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
            internal static extern SafeFileHandle CreateFileW(
                string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool DeviceIoControl(
                SafeFileHandle device,
                uint code,
                IntPtr input,
                int inputLength,
                [Out] byte[] output,
                int outputLength,
                out int returned,
                IntPtr overlapped);
        }
    }

    internal sealed class HookedLoopback : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        internal HookedLoopback()
        {
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Origin = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
        }

        internal string Origin { get; }

        internal bool HasPendingConnection => _listener.Pending();

        internal async Task<byte[]> AcceptBodyAsync(Action accepted, int timeoutSeconds = 300)
        {
            TimeSpan timeout = TimeSpan.FromSeconds(timeoutSeconds);
            using TcpClient client = await _listener.AcceptTcpClientAsync().WaitAsync(timeout);
            accepted();
            NetworkStream stream = client.GetStream();
            using var received = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int headEnd = -1;
            long length = -1;
            while (headEnd < 0 || received.Length < headEnd + length)
            {
                int read = await stream.ReadAsync(chunk).AsTask().WaitAsync(timeout);
                if (read == 0)
                {
                    break;
                }

                received.Write(chunk, 0, read);
                int index = headEnd < 0
                    ? received.GetBuffer().AsSpan(0, (int)received.Length).IndexOf("\r\n\r\n"u8)
                    : -1;
                if (index >= 0)
                {
                    headEnd = index + 4;
                    string head = Encoding.ASCII.GetString(received.GetBuffer(), 0, headEnd);
                    Match match = Regex.Match(head, @"(?im)^Content-Length:[ \t]*(\d+)\r$");
                    length = match.Success ? long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                }
            }

            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
            return received.ToArray()[Math.Max(0, headEnd)..];
        }

        public void Dispose() => _listener.Stop();
    }

    internal sealed class ProxyTrap : IDisposable
    {
        private static readonly byte[] Refused =
            "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();

        private static readonly byte[] Answered =
            "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<string> _lines = new();
        private int _connections;

        internal ProxyTrap()
        {
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Origin = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
            _ = AcceptAsync();
        }

        internal string Origin { get; }

        internal int Connections => Volatile.Read(ref _connections);

        internal string[] RequestLines => _lines.ToArray();

        internal void Proxies(IDictionary<string, string> environment)
        {
            foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
            {
                environment[name] = Origin;
            }

            environment["NO_PROXY"] = string.Empty;
        }

        public void Dispose() => _listener.Stop();

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch (Exception ex)
                    when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                Interlocked.Increment(ref _connections);
                _ = AnswerAsync(client);
            }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    NetworkStream stream = client.GetStream();
                    var head = new byte[64 * 1024];
                    int length = 0;
                    while (length < head.Length && head.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0)
                    {
                        int read = await stream.ReadAsync(head.AsMemory(length), timeout.Token);
                        if (read == 0)
                        {
                            break;
                        }

                        length += read;
                    }

                    string line = Encoding.ASCII.GetString(head, 0, length).Split("\r\n")[0];
                    _lines.Enqueue(line);
                    bool tunnel = line.StartsWith("CONNECT ", StringComparison.OrdinalIgnoreCase);
                    await stream.WriteAsync(tunnel ? Refused : Answered, timeout.Token);
                    client.Client.Shutdown(SocketShutdown.Send);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
                {
                    _lines.Enqueue("(" + ex.GetType().Name + ")");
                }
            }
        }
    }

    internal sealed class HashingSink : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        internal long Written { get; private set; }

        internal string Sha256 => Convert.ToHexString(_hash.GetCurrentHash());

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            Written += buffer.Length;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    public sealed class PowerShellCodeFactAttribute : FactAttribute
    {
        public PowerShellCodeFactAttribute() => Skip = CodeRuntimes.SkipReason(CodeLanguage.PowerShell);
    }

    public sealed class PowerShellCodeTheoryAttribute : TheoryAttribute
    {
        public PowerShellCodeTheoryAttribute() => Skip = CodeRuntimes.SkipReason(CodeLanguage.PowerShell);
    }

    public sealed class CSharpCodeFactAttribute : FactAttribute
    {
        public CSharpCodeFactAttribute() => Skip = CodeRuntimes.SkipReason(CodeLanguage.CSharp);
    }

    public sealed class CSharpCodeTheoryAttribute : TheoryAttribute
    {
        public CSharpCodeTheoryAttribute() => Skip = CodeRuntimes.SkipReason(CodeLanguage.CSharp);
    }

    public sealed class PythonCodeFactAttribute : FactAttribute
    {
        public PythonCodeFactAttribute() => Skip = CodeRuntimes.SkipReason(CodeLanguage.Python);
    }

    public sealed class PythonCodeTheoryAttribute : TheoryAttribute
    {
        public PythonCodeTheoryAttribute() => Skip = CodeRuntimes.SkipReason(CodeLanguage.Python);
    }
}
