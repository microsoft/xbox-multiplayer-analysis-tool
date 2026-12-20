// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading;

namespace XMAT.Operations.Storage
{
    internal static class LocalInputFile
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        internal static string ReadBoundedUtf8(string path, int maximumBytes, CancellationToken cancellationToken)
        {
            byte[] bytes = ReadBoundedBytes(
                path,
                maximumBytes,
                cancellationToken);
            string text = StrictUtf8.GetString(bytes);
            return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        }

        internal static byte[] ReadBoundedBytes(
            string path,
            int maximumBytes,
            CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, 1);
            cancellationToken.ThrowIfCancellationRequested();
            if (StorageAdmission.ParseTarget(path, out StorageTarget input) != null ||
                StorageAdmission.HoldParent(
                    input,
                    out StorageAnchor parent,
                    cancellationToken: cancellationToken) != null)
            {
                throw new IOException("The local input file could not be opened.");
            }
            using (parent)
            using (var handle = AnchoredHandles.OpenInputFile(parent.Parent, input.Name))
            {
                if (!parent.IsChainAdmitted() || AnchoredHandles.ReparseTag(handle) != null)
                {
                    throw new IOException("The local input file could not be opened.");
                }
                using var stream = new FileStream(handle, FileAccess.Read);
                if (stream.Length > maximumBytes)
                {
                    throw new InvalidDataException("The local input file exceeds its size limit.");
                }
                using var buffer = new MemoryStream(checked((int)stream.Length));
                byte[] chunk = new byte[8192];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (buffer.Length + read > maximumBytes)
                    {
                        throw new InvalidDataException("The local input file exceeds its size limit.");
                    }
                    buffer.Write(chunk, 0, read);
                }
                return buffer.ToArray();
            }
        }
    }
}
