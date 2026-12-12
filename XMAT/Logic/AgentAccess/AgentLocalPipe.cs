// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using XMAT.AgentConnection;

namespace XMAT.AgentAccess
{
    internal static class AgentLocalPipe
    {
        private const uint RejectRemoteClients = 8;

        internal static NamedPipeServerStream Create(Guid instanceId, int maximumInstances)
        {
            if (instanceId == Guid.Empty || maximumInstances is < 1 or > 254)
                throw new ArgumentOutOfRangeException(nameof(instanceId));
            return CreateNamedPipe($"XMAT.Agent.{instanceId:N}", maximumInstances);
        }

        internal static NamedPipeServerStream CreateNamedPipe(string pipeName, int maximumInstances)
        {
            if (string.IsNullOrWhiteSpace(pipeName) || pipeName.Length > 128 ||
                pipeName.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '.'))
                throw new ArgumentException("The local pipe name is invalid.", nameof(pipeName));
            if (maximumInstances is < 1 or > 254)
                throw new ArgumentOutOfRangeException(nameof(maximumInstances));
            var user = AgentProcessIdentity.Current();
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                $"D:P(A;;GA;;;{user.UserSid})", 1, out var descriptor, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = Marshal.SizeOf<SecurityAttributes>(),
                    Descriptor = descriptor,
                    InheritHandle = false
                };
                var handle = CreateNamedPipe($@"\\.\pipe\{pipeName}",
                    0x40000003, RejectRemoteClients, (uint)maximumInstances, 65536, 65536, 0, ref attributes);
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new Win32Exception(error);
                }
                try
                { return new(PipeDirection.InOut, true, false, handle); }
                catch { handle.Dispose(); throw; }
            }
            finally { LocalFree(descriptor); }
        }

        internal static bool IsAllowedClient(NamedPipeServerStream pipe) =>
            GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId) &&
            AgentProcessIdentity.MatchesCurrentUser(processId);

        internal static bool IsAllowedClientAtSameElevation(NamedPipeServerStream pipe) =>
            GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId) &&
            AgentProcessIdentity.Read(processId) == AgentProcessIdentity.Current();

        internal static bool TryGetClientProcessId(NamedPipeServerStream pipe, out int processId)
        {
            ArgumentNullException.ThrowIfNull(pipe);
            if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id) && id is > 0 and <= int.MaxValue)
            {
                processId = (int)id;
                return true;
            }

            processId = 0;
            return false;
        }

        internal static bool IsAllowedServer(
            NamedPipeClientStream pipe, AgentInstanceRecord instance, AgentInstanceDirectory instances) =>
            GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId) &&
            processId == instance.ProcessId &&
            AgentProcessIdentity.Read(processId) == new AgentProcessIdentity(instance.UserSid, instance.Elevated) &&
            instances.IsIntendedProcess(instance);

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            internal int Length;
            internal IntPtr Descriptor;
            [MarshalAs(UnmanagedType.Bool)]
            internal bool InheritHandle;
        }

        [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
            CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
            string value, uint revision, out IntPtr descriptor, out uint size);

        [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafePipeHandle CreateNamedPipe(
            string name, uint access, uint mode, uint maximumInstances, uint outputSize, uint inputSize,
            uint timeout, ref SecurityAttributes attributes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr value);
    }
}
