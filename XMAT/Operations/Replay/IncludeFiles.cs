// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.IO;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using XMAT.ApplicationServices;
using XMAT.SharedInterfaces;

namespace XMAT.Operations.Replay
{
    // Reads a file that an <@INCLUDE@> grant allows, as the composer and xmat do: only a regular file on a local NTFS
    // or ReFS drive, reached without a junction, symbolic link or other reparse point anywhere on its path, each folder
    // of which stays pinned while it is read (WindowsExportFolder); the file is opened without following a reparse
    // point and shared for reading only, so nothing can write it meanwhile. Every folder and the file must be what the
    // path names them, so a short 8.3 alias of any of them is refused too. A file longer than maxBytes is refused
    // before it is read, and the read is refused as soon as it passes maxBytes (ReplayBodyFile). Failures are
    // IncludeCodes codes, and cancellation throws OperationCanceledException.
    internal static class IncludeFiles
    {
        // Win32 errors for a file or folder that does not exist.
        private const int FileNotFound = 2;
        private const int PathNotFound = 3;

        internal static async Task<ReplayBodyRead> ReadAsync(
            string path, long maxBytes, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IncludeTemplate.IsValidPath(path))
            {
                return ReplayBodyRead.Failed(IncludeCodes.UnsupportedFile);
            }

            try
            {
                string named = Path.GetDirectoryName(path);
                using var folder = new WindowsExportFolder(named);
                if (!string.Equals(folder.Path, named, StringComparison.OrdinalIgnoreCase))
                {
                    return ReplayBodyRead.Failed(IncludeCodes.UnsupportedFile);
                }

                await using FileStream file = folder.OpenInput(Path.GetFileName(path), out _);
                ReplayBodyRead read =
                    await ReplayBodyFile.ReadAsync(file, maxBytes, cancellationToken).ConfigureAwait(false);
                return read.Succeeded ? read : ReplayBodyRead.Failed(IncludeCodes.TooLarge);
            }
            catch (CaptureFileException exception)
            {
                return ReplayBodyRead.Failed(exception.Failure == CaptureFileFailure.InvalidPath
                    ? IncludeCodes.UnsupportedFile
                    : exception.NativeErrorCode is FileNotFound or PathNotFound
                        ? IncludeCodes.NotFound
                        : IncludeCodes.Unreadable);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or SecurityException or Win32Exception or
                    ArgumentException or NotSupportedException)
            {
                return ReplayBodyRead.Failed(IncludeCodes.Unreadable);
            }
        }
    }
}
