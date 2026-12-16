// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using XMAT.Operations.Storage;
using XMAT.WebServiceCapture;

namespace XMAT.Operations.AutoResponder
{
    internal static class AutoResponderLocalInput
    {
        private static readonly BoundedSazLimits ArchiveLimits = new(8 << 20, 2 << 20, 8 << 20, 128, 448, 1 << 20);

        internal static BoundedSazReadResult ReadArchive(string path, CancellationToken token)
        {
            var result = Read(path, stream => BoundedSazReader.Read(stream, ArchiveLimits, token), token);
            if (result.Records.Count == 0 || result.SkippedIncompleteFrames != 0 || result.SkippedMalformedHeaderLines != 0)
                throw new InvalidDataException("A complete local archive is required.");
            return result;
        }

        internal static T Read<T>(string path, Func<FileStream, T> read, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (StorageAdmission.ParseTarget(path, out var input) != null ||
                StorageAdmission.HoldParent(input, out var parent, cancellationToken: token) != null)
                throw new IOException("The local input file could not be opened.");
            using (parent)
            using (var handle = AnchoredHandles.OpenInputFile(parent.Parent, input.Name))
            {
                if (!parent.IsChainAdmitted() || AnchoredHandles.ReparseTag(handle) != null)
                    throw new IOException("The local input file could not be opened.");
                using var stream = new FileStream(handle, FileAccess.Read);
                return read(stream);
            }
        }
    }
}
