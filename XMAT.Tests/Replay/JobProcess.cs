// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace XMAT.Tests.Replay
{
    internal sealed record JobRun(int ExitCode, string Output, string Error, int Leftovers)
    {
        public override string ToString() =>
            $"exit {ExitCode}; leftovers {Leftovers}; output: {Output}; error: {Error}";
    }

    internal static class JobProcess
    {
        private const uint KillOnJobClose = 0x2000;
        private const int ExtendedLimitInformationClass = 9;
        private const int BasicProcessIdListClass = 3;
        private const int MaxListedProcesses = 1024;
        private const uint CreateSuspended = 0x4;
        private const uint CreateUnicodeEnvironment = 0x400;
        private const uint ExtendedStartupInfoPresent = 0x80000;
        private const uint CreateNoWindow = 0x8000000;
        private const int UseStdHandles = 0x100;
        private const int HandleListAttribute = 0x20002;
        private const uint Synchronize = 0x100000;
        private const uint ProcessQueryLimitedInformation = 0x1000;

        private static readonly TimeSpan Cleanup = TimeSpan.FromSeconds(30);

        internal static async Task<JobRun> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string folder,
            IReadOnlyDictionary<string, string> environment,
            TimeSpan timeout,
            Func<SafeHandle, bool> endJob = null)
        {
            using KernelHandle job = KillOnCloseJob();
            using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            (SafeProcessHandle process, int processId) = Start(
                executable, arguments, folder, environment, job,
                [input.ClientSafePipeHandle, output.ClientSafePipeHandle, error.ClientSafePipeHandle]);
            using (process)
            {
                input.DisposeLocalCopyOfClientHandle();
                output.DisposeLocalCopyOfClientHandle();
                error.DisposeLocalCopyOfClientHandle();
                input.Dispose();
                using var outputReader = new StreamReader(output, Encoding.UTF8);
                using var errorReader = new StreamReader(error, Encoding.UTF8);
                Task<string> outputText = outputReader.ReadToEndAsync();
                Task<string> errorText = errorReader.ReadToEndAsync();

                bool exited = await ExitsAsync(process, timeout);
                List<(int Id, SafeProcessHandle Handle)> members = Members(job);
                int leftovers = members.Count(member => member.Id != processId);
                bool ended = (endJob ?? (handle => NativeMethods.TerminateJobObject(handle, 1)))(job);
                if (!ended)
                {
                    job.Dispose();
                }

                bool stuck = false;
                foreach ((int Id, SafeProcessHandle Handle) member in members)
                {
                    using (member.Handle)
                    {
                        stuck |= !await ExitsAsync(member.Handle, Cleanup);
                    }
                }

                stuck |= !await ExitsAsync(process, Cleanup);
                string text = null;
                string errors = null;
                try
                {
                    text = await outputText.WaitAsync(Cleanup);
                    errors = await errorText.WaitAsync(Cleanup);
                }
                catch (TimeoutException)
                {
                    stuck = true;
                }

                if (!ended || stuck)
                {
                    throw new InvalidOperationException(
                        "The program's job could not be ended: its processes, or its output, outlived it.");
                }

                if (!exited)
                {
                    throw new TimeoutException(
                        $"The program did not finish in {timeout.TotalSeconds} seconds; its job was ended.");
                }

                if (!NativeMethods.GetExitCodeProcess(process, out uint exitCode))
                {
                    throw new Win32Exception();
                }

                return new JobRun(unchecked((int)exitCode), text, errors, leftovers);
            }
        }

        internal static Dictionary<string, string> CurrentEnvironment()
        {
            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                variables[(string)entry.Key] = (string)entry.Value;
            }

            return variables;
        }

        private static string Quote(string argument)
        {
            if (argument.Length != 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
            {
                return argument;
            }

            var quoted = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char character in argument)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }

                quoted.Append('\\', character == '"' ? (backslashes * 2) + 1 : backslashes).Append(character);
                backslashes = 0;
            }

            return quoted.Append('\\', backslashes * 2).Append('"').ToString();
        }

        private static KernelHandle KillOnCloseJob()
        {
            KernelHandle job = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
            var limits = new ExtendedLimitInformation();
            limits.BasicLimitInformation.LimitFlags = KillOnJobClose;
            if (job.IsInvalid || !NativeMethods.SetInformationJobObject(
                job, ExtendedLimitInformationClass, ref limits, Marshal.SizeOf<ExtendedLimitInformation>()))
            {
                int failure = Marshal.GetLastWin32Error();
                job.Dispose();
                throw new Win32Exception(failure);
            }

            return job;
        }

        private static (SafeProcessHandle Process, int Id) Start(
            string executable,
            IReadOnlyList<string> arguments,
            string folder,
            IReadOnlyDictionary<string, string> environment,
            KernelHandle job,
            SafeHandle[] standard)
        {
            string commandLine = string.Join(' ', arguments.Prepend(executable).Select(Quote));
            string block = string.Concat(environment
                .OrderBy(variable => variable.Key, StringComparer.OrdinalIgnoreCase)
                .Select(variable => variable.Key + "=" + variable.Value + "\0")) + "\0";
            IntPtr[] inherited = standard.Select(handle => handle.DangerousGetHandle()).ToArray();
            IntPtr size = IntPtr.Zero;
            _ = NativeMethods.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            IntPtr list = Marshal.AllocHGlobal(size);
            IntPtr handles = Marshal.AllocHGlobal(IntPtr.Size * inherited.Length);
            IntPtr command = Marshal.StringToHGlobalUni(commandLine);
            IntPtr variables = Marshal.StringToHGlobalUni(block);
            bool initialized = false;
            try
            {
                Marshal.Copy(inherited, 0, handles, inherited.Length);
                initialized = NativeMethods.InitializeProcThreadAttributeList(list, 1, 0, ref size);
                if (!initialized || !NativeMethods.UpdateProcThreadAttribute(
                    list, 0, HandleListAttribute, handles, IntPtr.Size * inherited.Length, IntPtr.Zero, IntPtr.Zero))
                {
                    throw new Win32Exception();
                }

                var startup = new StartupInfoEx { AttributeList = list };
                startup.StartupInfo.Size = Marshal.SizeOf<StartupInfoEx>();
                startup.StartupInfo.Flags = UseStdHandles;
                startup.StartupInfo.StandardInput = inherited[0];
                startup.StartupInfo.StandardOutput = inherited[1];
                startup.StartupInfo.StandardError = inherited[2];
                uint flags = CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | CreateNoWindow;
                if (!NativeMethods.CreateProcessW(
                    null, command, IntPtr.Zero, IntPtr.Zero, true, flags, variables, folder, ref startup,
                    out ProcessInformation created))
                {
                    throw new Win32Exception();
                }

                var process = new SafeProcessHandle(created.Process, ownsHandle: true);
                using var thread = new KernelHandle(created.Thread);
                if (!NativeMethods.AssignProcessToJobObject(job, process) ||
                    NativeMethods.ResumeThread(thread) == uint.MaxValue)
                {
                    int failure = Marshal.GetLastWin32Error();
                    _ = NativeMethods.TerminateProcess(process, 1);
                    process.Dispose();
                    throw new Win32Exception(failure);
                }

                return (process, created.ProcessId);
            }
            finally
            {
                if (initialized)
                {
                    NativeMethods.DeleteProcThreadAttributeList(list);
                }

                Marshal.FreeHGlobal(list);
                Marshal.FreeHGlobal(handles);
                Marshal.FreeHGlobal(command);
                Marshal.FreeHGlobal(variables);
            }
        }

        private static List<(int Id, SafeProcessHandle Handle)> Members(KernelHandle job)
        {
            int length = 8 + (MaxListedProcesses * IntPtr.Size);
            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!NativeMethods.QueryInformationJobObject(job, BasicProcessIdListClass, buffer, length, IntPtr.Zero))
                {
                    throw new Win32Exception();
                }

                var members = new List<(int Id, SafeProcessHandle Handle)>();
                int count = Marshal.ReadInt32(buffer, 4);
                for (int index = 0; index < count; index++)
                {
                    int id = checked((int)Marshal.ReadIntPtr(buffer, 8 + (index * IntPtr.Size)));
                    SafeProcessHandle handle =
                        NativeMethods.OpenProcess(Synchronize | ProcessQueryLimitedInformation, false, id);
                    if (handle.IsInvalid)
                    {
                        handle.Dispose();
                    }
                    else
                    {
                        members.Add((id, handle));
                    }
                }

                return members;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static async Task<bool> ExitsAsync(SafeProcessHandle process, TimeSpan timeout)
        {
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var wait = new ExitWait(process);
            RegisteredWaitHandle registration = ThreadPool.RegisterWaitForSingleObject(
                wait, (_, _) => exited.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
            try
            {
                await exited.Task.WaitAsync(timeout);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
            finally
            {
                registration.Unregister(null);
            }
        }

        private sealed class ExitWait : WaitHandle
        {
            internal ExitWait(SafeProcessHandle process) =>
                SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
        }

        private sealed class KernelHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public KernelHandle()
                : base(ownsHandle: true)
            {
            }

            internal KernelHandle(IntPtr handle)
                : base(ownsHandle: true) => SetHandle(handle);

            protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            internal long PerProcessUserTimeLimit;
            internal long PerJobUserTimeLimit;
            internal uint LimitFlags;
            internal UIntPtr MinimumWorkingSetSize;
            internal UIntPtr MaximumWorkingSetSize;
            internal uint ActiveProcessLimit;
            internal UIntPtr Affinity;
            internal uint PriorityClass;
            internal uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            internal ulong ReadOperationCount;
            internal ulong WriteOperationCount;
            internal ulong OtherOperationCount;
            internal ulong ReadTransferCount;
            internal ulong WriteTransferCount;
            internal ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            internal BasicLimitInformation BasicLimitInformation;
            internal IoCounters IoInfo;
            internal UIntPtr ProcessMemoryLimit;
            internal UIntPtr JobMemoryLimit;
            internal UIntPtr PeakProcessMemoryUsed;
            internal UIntPtr PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            internal int Size;
            internal IntPtr Reserved;
            internal IntPtr Desktop;
            internal IntPtr Title;
            internal int X;
            internal int Y;
            internal int XSize;
            internal int YSize;
            internal int XCountChars;
            internal int YCountChars;
            internal int FillAttribute;
            internal int Flags;
            internal short ShowWindow;
            internal short Reserved2Size;
            internal IntPtr Reserved2;
            internal IntPtr StandardInput;
            internal IntPtr StandardOutput;
            internal IntPtr StandardError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            internal StartupInfo StartupInfo;
            internal IntPtr AttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            internal IntPtr Process;
            internal IntPtr Thread;
            internal int ProcessId;
            internal int ThreadId;
        }

        private static class NativeMethods
        {
            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
            internal static extern KernelHandle CreateJobObjectW(IntPtr attributes, string name);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool SetInformationJobObject(
                KernelHandle job, int informationClass, ref ExtendedLimitInformation information, int length);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool QueryInformationJobObject(
                KernelHandle job, int informationClass, IntPtr information, int length, IntPtr returnLength);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool AssignProcessToJobObject(KernelHandle job, SafeProcessHandle process);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool TerminateJobObject(SafeHandle job, uint exitCode);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool InitializeProcThreadAttributeList(
                IntPtr list, int count, int flags, ref IntPtr size);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool UpdateProcThreadAttribute(
                IntPtr list, uint flags, nint attribute, IntPtr value, nint size, IntPtr previous, IntPtr returned);

            [DllImport("kernel32.dll", ExactSpelling = true)]
            internal static extern void DeleteProcThreadAttributeList(IntPtr list);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool CreateProcessW(
                string applicationName,
                IntPtr commandLine,
                IntPtr processAttributes,
                IntPtr threadAttributes,
                [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
                uint creationFlags,
                IntPtr environment,
                string currentDirectory,
                ref StartupInfoEx startupInfo,
                out ProcessInformation processInformation);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            internal static extern uint ResumeThread(KernelHandle thread);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            internal static extern SafeProcessHandle OpenProcess(
                uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool CloseHandle(IntPtr handle);
        }
    }
}
