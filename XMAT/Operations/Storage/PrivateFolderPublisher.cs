// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace XMAT.Operations.Storage
{
    internal sealed record PrivateFolderFile(string Folder, string Name, Action<Stream> Write);

    internal sealed record PrivateFolderPublisherTestHooks(
        Func<int, string> StagingName = null,
        Action<PrivateFilePublisherCheckpoint> Checkpoint = null,
        Func<SafeFileHandle, bool> RemoveStaging = null);

    internal static class PrivateFolderPublisher
    {
        internal const int MaxPathChars = 240;

        internal const int RenameAttempts = 6;

        private const int StagingAttempts = 4;
        private const int StreamBufferBytes = 64 * 1024;
        private const int CleanupAttempts = 6;
        private const int CleanupDelayMilliseconds = 25;
        private const int RenameDelayMilliseconds = 25;
        private const int ErrorAccessDenied = 5;
        private const int ErrorSharingViolation = 32;

        internal static PrivateFilePublication Publish(
            string path, IReadOnlyList<PrivateFolderFile> files, CancellationToken cancellationToken) =>
            Publish(path, files, null, cancellationToken);

        internal static PrivateFilePublication Publish(
            string path,
            IReadOnlyList<PrivateFolderFile> files,
            PrivateFolderPublisherTestHooks hooks,
            CancellationToken cancellationToken)
        {
            CheckFiles(files);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsTargetPath(path))
                {
                    return PrivateFilePublication.Unsupported;
                }

                StorageAdmissionFailure? parsed = StorageAdmission.ParseTarget(path, out StorageTarget target);
                if (parsed != null)
                {
                    return AdmissionResult(parsed.Value);
                }

                cancellationToken.ThrowIfCancellationRequested();
                StorageAdmissionFailure? held =
                    StorageAdmission.HoldParent(target, out StorageAnchor anchor, null, cancellationToken);
                if (held != null)
                {
                    return AdmissionResult(held.Value);
                }

                using (anchor)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return AnchoredHandles.Exists(anchor.Parent, target.Name)
                        ? PrivateFilePublication.Exists
                        : PublishHeld(anchor, target.Name, files, hooks, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                return PrivateFilePublication.Cancelled;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                return PrivateFilePublication.Failed;
            }
        }

        private static PrivateFilePublication PublishHeld(
            StorageAnchor anchor,
            string targetName,
            IReadOnlyList<PrivateFolderFile> files,
            PrivateFolderPublisherTestHooks hooks,
            CancellationToken cancellationToken)
        {
            SafeFileHandle staging = null;
            bool committed = false;
            PrivateFilePublication result = PrivateFilePublication.Failed;
            try
            {
                DirectorySecurity security = StorageAdmission.CurrentUserDirectorySecurity();
                for (int attempt = 1; attempt <= StagingAttempts && staging == null; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string name = hooks?.StagingName?.Invoke(attempt) ?? PrivateFilePublisher.NewStagingName();
                    if (!PrivateFilePublisher.IsStagingName(name))
                    {
                        break;
                    }

                    hooks?.Checkpoint?.Invoke(PrivateFilePublisherCheckpoint.BeforeCreate);
                    cancellationToken.ThrowIfCancellationRequested();
                    staging = TryCreateFolder(anchor.Parent, name, security);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (staging == null)
                {
                    result = PrivateFilePublication.Failed;
                }
                else if (!anchor.IsChainAdmitted() || !IsPrivateFolder(staging))
                {
                    result = PrivateFilePublication.Unsupported;
                }
                else
                {
                    hooks?.Checkpoint?.Invoke(PrivateFilePublisherCheckpoint.BeforeWrite);
                    cancellationToken.ThrowIfCancellationRequested();
                    WriteFiles(staging, files, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (AnchoredHandles.Exists(anchor.Parent, targetName))
                    {
                        result = PrivateFilePublication.Exists;
                    }
                    else
                    {
                        hooks?.Checkpoint?.Invoke(PrivateFilePublisherCheckpoint.BeforeRename);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!TryRename(staging, anchor.Parent, targetName, hooks, cancellationToken))
                        {
                            result = PrivateFilePublication.Exists;
                        }
                        else
                        {
                            committed = true;
                            result = PrivateFilePublication.Published;
                            hooks?.Checkpoint?.Invoke(PrivateFilePublisherCheckpoint.AfterCommit);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                result = committed ? PrivateFilePublication.Published : PrivateFilePublication.Cancelled;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                result = committed ? PrivateFilePublication.Published : PrivateFilePublication.Failed;
            }
            finally
            {
                if (staging != null && !committed && !Remove(staging, hooks))
                {
                    result = PrivateFilePublication.CleanupFailed;
                }

                staging?.Dispose();
            }

            return result;
        }

        private static void WriteFiles(
            SafeFileHandle staging, IReadOnlyList<PrivateFolderFile> files, CancellationToken cancellationToken)
        {
            var folders = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
            try
            {
                DirectorySecurity folderSecurity = StorageAdmission.CurrentUserDirectorySecurity();
                FileSecurity fileSecurity = StorageAdmission.CurrentUserFileSecurity();
                foreach (PrivateFolderFile file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SafeFileHandle parent = staging;
                    if (file.Folder != null && !folders.TryGetValue(file.Folder, out parent))
                    {
                        parent = AnchoredHandles.CreateNew(staging, file.Folder, folderSecurity);
                        folders.Add(file.Folder, parent);
                    }

                    SafeFileHandle handle = AnchoredHandles.CreateNewFile(parent, file.Name, fileSecurity) ??
                        throw new IOException("A file of the staged folder is already there.");
                    FileStream stream;
                    try
                    {
                        stream = new FileStream(handle, FileAccess.Write, StreamBufferBytes, isAsync: false);
                    }
                    catch
                    {
                        handle.Dispose();
                        throw;
                    }

                    using (stream)
                    {
                        using (var view = new PrivateFilePublisher.PublisherWriteStream(stream))
                        {
                            try
                            {
                                file.Write(view);
                            }
                            finally
                            {
                                view.Stop();
                            }
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        stream.Flush();
                        AnchoredHandles.FlushFileBuffers(handle);
                    }
                }
            }
            finally
            {
                foreach (SafeFileHandle folder in folders.Values)
                {
                    folder.Dispose();
                }
            }
        }

        private static bool Remove(SafeFileHandle staging, PrivateFolderPublisherTestHooks hooks)
        {
            try
            {
                if (hooks?.RemoveStaging != null)
                {
                    return hooks.RemoveStaging(staging);
                }

                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        DeleteContents(AnchoredHandles.FinalPath(staging));
                        AnchoredHandles.MarkForDeletion(staging);
                        return true;
                    }
                    catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) &&
                        attempt < CleanupAttempts)
                    {
                        Thread.Sleep(CleanupDelayMilliseconds * attempt);
                    }
                }
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                return false;
            }
        }

        private static void DeleteContents(string folder)
        {
            foreach (string entry in Directory.GetFileSystemEntries(folder))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    File.Delete(entry);
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) == 0)
                {
                    DeleteContents(entry);
                }

                Directory.Delete(entry);
            }
        }

        private static SafeFileHandle TryCreateFolder(SafeFileHandle parent, string name, DirectorySecurity security)
        {
            try
            {
                return AnchoredHandles.CreateNew(parent, name, security);
            }
            catch (IOException) when (AnchoredHandles.Exists(parent, name))
            {
                return null;
            }
        }

        private static bool TryRename(
            SafeFileHandle staging,
            SafeFileHandle parent,
            string name,
            PrivateFolderPublisherTestHooks hooks,
            CancellationToken cancellationToken)
        {
            for (int attempt = 1; ; attempt++)
            {
                if (AnchoredHandles.Exists(parent, name))
                {
                    return false;
                }

                try
                {
                    AnchoredHandles.Rename(staging, parent, name);
                    return true;
                }
                catch (IOException) when (AnchoredHandles.Exists(parent, name))
                {
                    return false;
                }
                catch (IOException ex) when (IsRefusedWhileInUse(ex))
                {
                    hooks?.Checkpoint?.Invoke(PrivateFilePublisherCheckpoint.RenameRefused);
                    if (attempt == RenameAttempts)
                    {
                        throw;
                    }
                }

                cancellationToken.WaitHandle.WaitOne(RenameDelayMilliseconds * attempt);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        private static bool IsRefusedWhileInUse(IOException exception) =>
            exception.InnerException is Win32Exception { NativeErrorCode: ErrorAccessDenied or ErrorSharingViolation };

        private static bool IsPrivateFolder(SafeFileHandle folder)
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                return StorageAdmission.IsSupportedStorage(
                        AnchoredHandles.FileSystemName(folder), AnchoredHandles.DevicePath(folder)) &&
                    StorageAdmission.IsPrivateDescriptor(AnchoredHandles.Security(folder), identity.User);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                return false;
            }
        }

        internal static bool IsTargetPath(string path) => path is { Length: <= MaxPathChars } && IsPlainPath(path);

        internal static bool IsPlainPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
                path[2] != '\\' || Path.EndsInDirectorySeparator(path) || path.Any(char.IsControl))
            {
                return false;
            }

            try
            {
                return string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        private static void CheckFiles(IReadOnlyList<PrivateFolderFile> files)
        {
            ArgumentNullException.ThrowIfNull(files);
            if (files.Count == 0)
            {
                throw new ArgumentException("A published folder holds at least one file.", nameof(files));
            }

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PrivateFolderFile file in files)
            {
                if (file?.Write == null || !IsName(file.Name) || (file.Folder != null && !IsName(file.Folder)))
                {
                    throw new ArgumentException(
                        "Each file is a plain name, in the folder or in a plain-named folder of it.", nameof(files));
                }

                if (!paths.Add(file.Folder == null ? file.Name : file.Folder + "\\" + file.Name))
                {
                    throw new ArgumentException("Each file is published once.", nameof(files));
                }

                if (file.Folder != null)
                {
                    folders.Add(file.Folder);
                }
            }

            if (files.Any(file => file.Folder == null && folders.Contains(file.Name)))
            {
                throw new ArgumentException("A file and a folder of the published folder share a name.", nameof(files));
            }
        }

        private static bool IsName(string name) =>
            name is { Length: <= 255 } && name is not ("." or "..") && WindowsLeafName.IsValid(name);

        private static PrivateFilePublication AdmissionResult(StorageAdmissionFailure failure) => failure switch
        {
            StorageAdmissionFailure.ParentMissing => PrivateFilePublication.Failed,
            _ => PrivateFilePublication.Unsupported,
        };
    }
}