// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using XMAT.Operations;
using XMAT.Operations.Storage;

namespace XMAT.WebServiceCapture
{
    internal enum GatewayCredentialFailure
    {
        None,
        Invalid,
        StoreUnavailable,
        CapacityExceeded,
        AlreadyExists,
        NotFound,
        EndpointMismatch,
        ProtectionFailed,
    }

    internal sealed record GatewayCredentialDescriptor(
        Guid Id,
        string Alias,
        string Endpoint,
        GatewayAuthenticationKind Authentication);

    internal sealed class GatewayCredentialSnapshot : IDisposable
    {
        private char[] _password;

        internal GatewayCredentialSnapshot(GatewayCredentialDescriptor descriptor, string userName, char[] password)
        {
            Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
            UserName = !string.IsNullOrEmpty(userName)
                ? userName
                : throw new ArgumentException("A gateway user name is required.", nameof(userName));
            _password = password is { Length: > 0 }
                ? password
                : throw new ArgumentException("A gateway password is required.", nameof(password));
        }

        internal GatewayCredentialDescriptor Descriptor { get; }
        internal string UserName { get; }
        internal ReadOnlySpan<char> Password =>
            _password ?? throw new ObjectDisposedException(nameof(GatewayCredentialSnapshot));

        public void Dispose()
        {
            char[] password = Interlocked.Exchange(ref _password, null);
            if (password != null)
            {
                Array.Clear(password);
            }
        }
    }

    internal interface IGatewayCredentialStore
    {
        GatewayCredentialFailure Provision(
            string alias,
            GatewayEndpoint endpoint,
            string userName,
            ReadOnlySpan<char> password,
            out GatewayCredentialDescriptor descriptor);

        GatewayCredentialFailure List(out IReadOnlyList<GatewayCredentialDescriptor> descriptors);

        GatewayCredentialFailure Resolve(Guid id, GatewayEndpoint endpoint, out GatewayCredentialSnapshot snapshot);

        GatewayCredentialFailure Remove(Guid id);
    }

    internal static class GatewayCredentialStores
    {
        internal static IGatewayCredentialStore CreateDefault() =>
            new DeferredGatewayCredentialStore(() => new GatewayCredentialStore());
    }

    internal sealed class DeferredGatewayCredentialStore : IGatewayCredentialStore
    {
        private readonly Lazy<IGatewayCredentialStore> _store;

        internal DeferredGatewayCredentialStore(Func<IGatewayCredentialStore> create)
        {
            ArgumentNullException.ThrowIfNull(create);
            _store = new(create);
        }

        public GatewayCredentialFailure Provision(
            string alias,
            GatewayEndpoint endpoint,
            string userName,
            ReadOnlySpan<char> password,
            out GatewayCredentialDescriptor descriptor)
        {
            try
            {
                return _store.Value.Provision(alias, endpoint, userName, password, out descriptor);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                descriptor = null;
                return GatewayCredentialFailure.StoreUnavailable;
            }
        }

        public GatewayCredentialFailure List(out IReadOnlyList<GatewayCredentialDescriptor> descriptors)
        {
            try
            {
                return _store.Value.List(out descriptors);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                descriptors = Array.Empty<GatewayCredentialDescriptor>();
                return GatewayCredentialFailure.StoreUnavailable;
            }
        }

        public GatewayCredentialFailure Resolve(
            Guid id,
            GatewayEndpoint endpoint,
            out GatewayCredentialSnapshot snapshot)
        {
            try
            {
                return _store.Value.Resolve(id, endpoint, out snapshot);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                snapshot = null;
                return GatewayCredentialFailure.StoreUnavailable;
            }
        }

        public GatewayCredentialFailure Remove(Guid id)
        {
            try
            {
                return _store.Value.Remove(id);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                return GatewayCredentialFailure.StoreUnavailable;
            }
        }
    }

    internal sealed class GatewayCredentialStore : IGatewayCredentialStore
    {
        private sealed record StoredCredential(
            int Version,
            Guid Id,
            string Alias,
            string Endpoint,
            string Authentication,
            string ProtectedSecret);

        private const int FormatVersion = 1;
        private const int MaximumRecords = 64;
        private const int MaximumAliasLength = 80;
        private const int MaximumUserNameLength = 256;
        private const int MaximumPasswordLength = 4096;
        private const int MaximumProtectedRecordBytes = 32 * 1024;
        private const string FolderName = "GatewayCredentials";
        private const string ProductName = "Xbox Multiplayer Analysis Tool";
        private const string Extension = ".credential";
        private readonly object _gate = new();
        private readonly string _folder;
        private readonly string _mutexName;

        internal static string DefaultDirectory => Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            ProductName,
            FolderName);

        internal static string DefaultApplicationSettingsPath => Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft",
            ProductName,
            "app-settings.json");

        internal GatewayCredentialStore(string directory = null)
        {
            directory ??= DefaultDirectory;
            ArgumentException.ThrowIfNullOrWhiteSpace(directory);
            _folder = Path.GetFullPath(directory);
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_folder.ToUpperInvariant())));
            _mutexName = string.Concat(@"Local\XMAT.GatewayCredentials.", hash.AsSpan(0, 24));
        }

        public GatewayCredentialFailure Provision(
            string alias,
            GatewayEndpoint endpoint,
            string userName,
            ReadOnlySpan<char> password,
            out GatewayCredentialDescriptor descriptor) =>
            Provision(alias, endpoint, userName.AsSpan(), password, out descriptor);

        internal GatewayCredentialFailure Provision(
            string alias,
            GatewayEndpoint endpoint,
            ReadOnlySpan<char> userName,
            ReadOnlySpan<char> password,
            out GatewayCredentialDescriptor descriptor)
        {
            descriptor = null;
            if (endpoint == null || !endpoint.IsTls || !IsValidAlias(alias) || userName.IsEmpty ||
                userName.Length > MaximumUserNameLength ||
                userName.Contains(':') ||
                !IsValidUserName(userName) ||
                password.IsEmpty ||
                password.Length > MaximumPasswordLength ||
                !IsValidPassword(password))
            {
                return GatewayCredentialFailure.Invalid;
            }

            using StoreMutex processLock = TryAcquire();
            if (processLock == null)
            {
                return GatewayCredentialFailure.StoreUnavailable;
            }
            lock (_gate)
            {
                GatewayCredentialFailure folder = EnsureFolder();
                if (folder != GatewayCredentialFailure.None)
                {
                    return folder;
                }
                try
                {
                    if (Directory.EnumerateFiles(
                            _folder,
                            "*" + Extension).Take(MaximumRecords + 1).Count() >= MaximumRecords)
                    {
                        return GatewayCredentialFailure.CapacityExceeded;
                    }
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    return GatewayCredentialFailure.StoreUnavailable;
                }

                Guid id = Guid.NewGuid();
                descriptor = new(id, alias, endpoint.Display, GatewayAuthenticationKind.Basic);
                byte[] clear = null;
                byte[] entropy = null;
                byte[] protectedBytes = null;
                byte[] recordBytes = null;
                try
                {
                    clear = EncodeSecret(userName, password);
                    entropy = Entropy(id, alias, endpoint.Display, nameof(GatewayAuthenticationKind.Basic));
                    protectedBytes = ProtectedData.Protect(clear, entropy, DataProtectionScope.CurrentUser);
                    var stored = new StoredCredential(
                        FormatVersion,
                        id,
                        alias,
                        endpoint.Display,
                        nameof(GatewayAuthenticationKind.Basic),
                        Convert.ToBase64String(protectedBytes));
                    recordBytes = JsonSerializer.SerializeToUtf8Bytes(stored);
                    PrivateFilePublication publication = PrivateFilePublisher.Publish(
                        CredentialPath(id),
                        stream => stream.Write(recordBytes),
                        CancellationToken.None);
                    if (publication == PrivateFilePublication.Published)
                    {
                        return GatewayCredentialFailure.None;
                    }
                    descriptor = null;
                    return publication == PrivateFilePublication.Exists
                        ? GatewayCredentialFailure.AlreadyExists
                        : GatewayCredentialFailure.StoreUnavailable;
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    descriptor = null;
                    return exception is CryptographicException
                        ? GatewayCredentialFailure.ProtectionFailed
                        : GatewayCredentialFailure.StoreUnavailable;
                }
                finally
                {
                    if (clear != null)
                    {
                        CryptographicOperations.ZeroMemory(clear);
                    }
                    if (entropy != null)
                    {
                        CryptographicOperations.ZeroMemory(entropy);
                    }
                    if (protectedBytes != null)
                    {
                        CryptographicOperations.ZeroMemory(protectedBytes);
                    }
                    if (recordBytes != null)
                    {
                        CryptographicOperations.ZeroMemory(recordBytes);
                    }
                }
            }
        }

        internal static bool IsValidAlias(string alias) =>
            !string.IsNullOrWhiteSpace(alias) && string.Equals(alias, alias.Trim(), StringComparison.Ordinal) &&
            alias.Length <= MaximumAliasLength &&
            !alias.Any(char.IsControl);

        private static bool IsValidUserName(ReadOnlySpan<char> userName)
        {
            foreach (char character in userName)
            {
                if (character > byte.MaxValue || char.IsControl(character))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsValidPassword(ReadOnlySpan<char> password)
        {
            foreach (char character in password)
            {
                if (character > byte.MaxValue || char.IsControl(character))
                {
                    return false;
                }
            }
            return true;
        }

        public GatewayCredentialFailure List(out IReadOnlyList<GatewayCredentialDescriptor> descriptors)
        {
            descriptors = Array.Empty<GatewayCredentialDescriptor>();
            using StoreMutex processLock = TryAcquire();
            if (processLock == null)
            {
                return GatewayCredentialFailure.StoreUnavailable;
            }
            lock (_gate)
            {
                if (!Directory.Exists(_folder))
                {
                    return GatewayCredentialFailure.None;
                }
                if (!PrivateFolder.IsPrivate(_folder))
                {
                    return GatewayCredentialFailure.ProtectionFailed;
                }

                try
                {
                    var values = new List<GatewayCredentialDescriptor>();
                    foreach (string path in Directory.EnumerateFiles(_folder, "*" + Extension).Take(MaximumRecords + 1))
                    {
                        if (!TryReadEnvelope(path, out StoredCredential stored) ||
                            !TryDescriptor(stored, out GatewayCredentialDescriptor descriptor))
                        {
                            descriptors = Array.Empty<GatewayCredentialDescriptor>();
                            return GatewayCredentialFailure.ProtectionFailed;
                        }
                        values.Add(descriptor);
                        if (values.Count > MaximumRecords)
                        {
                            descriptors = Array.Empty<GatewayCredentialDescriptor>();
                            return GatewayCredentialFailure.CapacityExceeded;
                        }
                    }
                    descriptors = values.OrderBy(item => item.Alias, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(item => item.Id)
                        .ToArray();
                    return GatewayCredentialFailure.None;
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    return GatewayCredentialFailure.StoreUnavailable;
                }
            }
        }

        public GatewayCredentialFailure Resolve(
            Guid id,
            GatewayEndpoint endpoint,
            out GatewayCredentialSnapshot snapshot)
        {
            snapshot = null;
            if (id == Guid.Empty || endpoint == null)
            {
                return GatewayCredentialFailure.Invalid;
            }

            using StoreMutex processLock = TryAcquire();
            if (processLock == null)
            {
                return GatewayCredentialFailure.StoreUnavailable;
            }
            lock (_gate)
            {
                string path = CredentialPath(id);
                if (!File.Exists(path))
                {
                    return GatewayCredentialFailure.NotFound;
                }
                if (!PrivateFolder.IsPrivate(_folder) || !TryReadEnvelope(path, out StoredCredential stored) ||
                    !TryDescriptor(stored, out GatewayCredentialDescriptor descriptor))
                {
                    return GatewayCredentialFailure.ProtectionFailed;
                }
                if (!string.Equals(descriptor.Endpoint, endpoint.Display, StringComparison.OrdinalIgnoreCase))
                {
                    return GatewayCredentialFailure.EndpointMismatch;
                }

                if (!TryReadSecret(stored, out string userName, out char[] password))
                {
                    return GatewayCredentialFailure.ProtectionFailed;
                }
                snapshot = new(descriptor, userName, password);
                return GatewayCredentialFailure.None;
            }
        }

        public GatewayCredentialFailure Remove(Guid id)
        {
            if (id == Guid.Empty)
            {
                return GatewayCredentialFailure.Invalid;
            }

            using StoreMutex processLock = TryAcquire();
            if (processLock == null)
            {
                return GatewayCredentialFailure.StoreUnavailable;
            }
            lock (_gate)
            {
                string path = CredentialPath(id);
                if (!File.Exists(path))
                {
                    return GatewayCredentialFailure.NotFound;
                }
                try
                {
                    if (!PrivateFolder.IsPrivate(_folder) || !TryReadEnvelope(path, out StoredCredential stored) ||
                        !TryDescriptor(stored, out GatewayCredentialDescriptor descriptor) ||
                        descriptor.Id != id)
                    {
                        return GatewayCredentialFailure.ProtectionFailed;
                    }
                    File.Delete(path);
                    return GatewayCredentialFailure.None;
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    return GatewayCredentialFailure.StoreUnavailable;
                }
            }
        }

        private GatewayCredentialFailure EnsureFolder()
        {
            try
            {
                if (!Directory.Exists(_folder))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_folder));
                    PrivateFolder.Create(_folder);
                }
                return PrivateFolder.IsPrivate(_folder)
                    ? GatewayCredentialFailure.None
                    : GatewayCredentialFailure.ProtectionFailed;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                return GatewayCredentialFailure.StoreUnavailable;
            }
        }

        private StoreMutex TryAcquire()
        {
            Mutex mutex = null;
            try
            {
                mutex = new Mutex(false, _mutexName);
                bool acquired;
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(30));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
                if (!acquired)
                {
                    mutex.Dispose();
                    return null;
                }
                return new StoreMutex(mutex);
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                mutex?.Dispose();
                return null;
            }
        }

        internal sealed class StoreMutex : IDisposable
        {
            internal const string ReleaseFailureDiagnostic =
                "The gateway credential store mutex could not be released.";

            private Mutex _mutex;
            private readonly int _ownerThreadId;
            private int _releaseFailureReported;

            internal StoreMutex(Mutex mutex)
            {
                _mutex = mutex ?? throw new ArgumentNullException(nameof(mutex));
                _ownerThreadId = Environment.CurrentManagedThreadId;
            }

            public void Dispose()
            {
                Mutex mutex = Volatile.Read(ref _mutex);
                if (mutex == null)
                {
                    return;
                }
                if (Environment.CurrentManagedThreadId != _ownerThreadId)
                {
                    ReportReleaseFailure();
                    return;
                }
                mutex = Interlocked.Exchange(ref _mutex, null);
                if (mutex == null)
                {
                    return;
                }
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    ReportReleaseFailure();
                }
                finally
                {
                    mutex.Dispose();
                }
            }

            private void ReportReleaseFailure()
            {
                if (Interlocked.Exchange(ref _releaseFailureReported, 1) == 0)
                {
                    PublicUtilities.AppLog(LogLevel.ERROR, ReleaseFailureDiagnostic);
                }
            }
        }

        private bool TryReadEnvelope(string path, out StoredCredential stored)
        {
            stored = null;
            byte[] recordBytes = null;
            try
            {
                if (StorageAdmission.ParseTarget(path, out StorageTarget target) != null)
                {
                    return false;
                }
                if (StorageAdmission.HoldParent(target, out StorageAnchor anchor) != null)
                {
                    return false;
                }
                using (anchor)
                using (SafeFileHandle handle = AnchoredHandles.OpenPrivateInputFile(anchor.Parent, target.Name))
                using (var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false))
                {
                    if (!anchor.IsChainAdmitted() || !StorageAdmission.IsPrivateFile(handle) ||
                        stream.Length is <= 0 or > MaximumProtectedRecordBytes)
                    {
                        return false;
                    }
                    recordBytes = new byte[(int)stream.Length];
                    stream.ReadExactly(recordBytes);
                }
                stored = JsonSerializer.Deserialize<StoredCredential>(recordBytes);
                return stored != null && stored.Version == FormatVersion && stored.Id != Guid.Empty &&
                    string.Equals(path, CredentialPath(stored.Id), StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(stored.ProtectedSecret) &&
                    stored.ProtectedSecret.Length <= MaximumProtectedRecordBytes;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                stored = null;
                return false;
            }
            finally
            {
                if (recordBytes != null)
                {
                    CryptographicOperations.ZeroMemory(recordBytes);
                }
            }
        }

        private static bool TryReadSecret(StoredCredential stored, out string userName, out char[] password)
        {
            userName = null;
            password = null;
            byte[] protectedBytes = null;
            byte[] clear = null;
            byte[] entropy = null;
            try
            {
                protectedBytes = Convert.FromBase64String(stored.ProtectedSecret);
                entropy = Entropy(stored.Id, stored.Alias, stored.Endpoint, stored.Authentication);
                clear = ProtectedData.Unprotect(protectedBytes, entropy, DataProtectionScope.CurrentUser);
                if (clear.Length < 8)
                {
                    return false;
                }
                int userNameBytes = BinaryPrimitives.ReadInt32LittleEndian(clear.AsSpan(0, 4));
                int passwordBytes = BinaryPrimitives.ReadInt32LittleEndian(clear.AsSpan(4, 4));
                if (userNameBytes is <= 0 or > MaximumUserNameLength ||
                    passwordBytes is <= 0 or > MaximumPasswordLength ||
                    clear.Length != 8 + userNameBytes + passwordBytes)
                {
                    return false;
                }
                userName = Encoding.Latin1.GetString(clear, 8, userNameBytes);
                if (userName.Contains(':') || userName.Any(char.IsControl))
                {
                    userName = null;
                    return false;
                }
                password = new char[passwordBytes];
                int written = Encoding.Latin1.GetChars(clear.AsSpan(8 + userNameBytes, passwordBytes), password);
                if (written != password.Length)
                {
                    Array.Clear(password);
                    password = null;
                    userName = null;
                    return false;
                }
                return true;
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                userName = null;
                if (password != null)
                {
                    Array.Clear(password);
                }
                password = null;
                return false;
            }
            finally
            {
                if (protectedBytes != null)
                {
                    CryptographicOperations.ZeroMemory(protectedBytes);
                }
                if (clear != null)
                {
                    CryptographicOperations.ZeroMemory(clear);
                }
                if (entropy != null)
                {
                    CryptographicOperations.ZeroMemory(entropy);
                }
            }
        }

        private static bool TryDescriptor(StoredCredential stored, out GatewayCredentialDescriptor descriptor)
        {
            descriptor = null;
            if (stored == null || stored.Alias == null || stored.Alias.Length == 0 ||
                stored.Alias.Length > MaximumAliasLength ||
                stored.Alias.Any(char.IsControl) ||
                !string.Equals(stored.Authentication, nameof(GatewayAuthenticationKind.Basic), StringComparison.Ordinal) ||
                !GatewayEndpoint.TryCreate(stored.Endpoint, out GatewayEndpoint endpoint) ||
                !endpoint.IsTls)
            {
                return false;
            }
            descriptor = new(stored.Id, stored.Alias, endpoint.Display, GatewayAuthenticationKind.Basic);
            return true;
        }

        private string CredentialPath(Guid id) => Path.Join(_folder, id.ToString("N") + Extension);

        private static byte[] Entropy(Guid id, string alias, string endpoint, string authentication) =>
            Encoding.UTF8.GetBytes(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"XMAT.UpstreamGatewayCredential.v1\0{id:N}\0{alias}\0{endpoint}\0{authentication}"));

        private static byte[] EncodeSecret(ReadOnlySpan<char> userName, ReadOnlySpan<char> password)
        {
            int userNameBytes = Encoding.Latin1.GetByteCount(userName);
            int passwordBytes = Encoding.Latin1.GetByteCount(password);
            byte[] clear = new byte[8 + userNameBytes + passwordBytes];
            BinaryPrimitives.WriteInt32LittleEndian(clear.AsSpan(0, 4), userNameBytes);
            BinaryPrimitives.WriteInt32LittleEndian(clear.AsSpan(4, 4), passwordBytes);
            Encoding.Latin1.GetBytes(userName, clear.AsSpan(8, userNameBytes));
            Encoding.Latin1.GetBytes(password, clear.AsSpan(8 + userNameBytes, passwordBytes));
            return clear;
        }
    }
}
