// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.IO;
using System.Threading;

namespace XMAT.Operations.Storage
{
    internal static class RenameRetry
    {
        internal const int Attempts = 6;
        internal const int AccessDenied = 5;
        internal const int SharingViolation = 32;
        private const int DelayMilliseconds = 25;

        internal static bool TryCommit(
            Func<bool> rename,
            Func<int, bool> isRetried,
            Func<bool> exists,
            Action<PrivateFilePublisherCheckpoint> checkpoint,
            CancellationToken cancellationToken)
        {
            for (int attempt = 1; ; attempt++)
            {
                if (exists?.Invoke() == true)
                {
                    return false;
                }

                try
                {
                    return rename();
                }
                catch (IOException) when (exists?.Invoke() == true)
                {
                    return false;
                }
                catch (IOException ex) when (
                    ex.InnerException is Win32Exception refusal && isRetried(refusal.NativeErrorCode))
                {
                    checkpoint?.Invoke(PrivateFilePublisherCheckpoint.RenameRefused);
                    if (attempt == Attempts)
                    {
                        throw;
                    }
                }

                cancellationToken.WaitHandle.WaitOne(DelayMilliseconds * attempt);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }
}
