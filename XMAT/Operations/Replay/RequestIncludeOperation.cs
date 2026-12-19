// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace XMAT.Operations.Replay
{
    // A template to resolve, the files that its tokens may name (Grants: each a path that IncludeTemplate.IsValidPath
    // takes, distinct in any case), how each granted file is read, by default IncludeFiles.ReadAsync, and the most
    // bytes that the resolved body may have, at most ReplayBodyFile.MaxBytes.
    internal sealed record RequestIncludeRequest(
        IncludeTemplate Template,
        IReadOnlyList<string> Grants,
        Func<string, long, CancellationToken, Task<ReplayBodyRead>> ReadFile = null,
        long MaxBodyBytes = ReplayBodyFile.MaxBytes);

    // A file that a resolved body includes: its name, never its folder, and its length.
    internal sealed record IncludedFile(string FileName, long Length);

    // The resolved body: an array that only this snapshot holds, shown read-only until it is handed over once
    // (TakeBody), after which the snapshot holds no bytes but still describes them.
    internal sealed class ResolvedIncludeBody
    {
        private byte[] _body;

        internal ResolvedIncludeBody(byte[] body, int tokens, ImmutableArray<IncludedFile> files)
        {
            _body = body;
            Length = body.LongLength;
            Tokens = tokens;
            Files = files;
        }

        internal ReadOnlyMemory<byte> Body => Volatile.Read(ref _body) ?? throw Taken();

        internal long Length { get; }

        internal int Tokens { get; }

        internal ImmutableArray<IncludedFile> Files { get; }

        internal byte[] TakeBody() => Interlocked.Exchange(ref _body, null) ?? throw Taken();

        private static InvalidOperationException Taken() => new("The resolved body was already handed over.");
    }

    // Resolves an include template (IncludeTemplate) into the bytes that a send, a save and an export then use as they
    // are, so nothing reads a path again. Every token must name a granted file, matched in any case, before anything is
    // read, and each granted file is read once, in the order of first use, by the grant's own spelling, never a
    // token's. Each read is offered the most bytes that still fit in the budget once the literal bytes, the files
    // before it and every use of it are counted (a base64 use as 4 bytes for every 3, or part of 3), so a file that
    // cannot fit is refused before it is read, and a read that brings more is refused. A file's bytes are data: tokens
    // in them are never resolved. The first refusal ends the resolution, and no later file is read.
    internal sealed class RequestIncludeOperation : IOperation<RequestIncludeRequest, ResolvedIncludeBody>
    {
        public async Task<OperationResult<ResolvedIncludeBody>> ExecuteAsync(
            RequestIncludeRequest request, OperationContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.Template);
            ArgumentOutOfRangeException.ThrowIfNegative(request.MaxBodyBytes);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(request.MaxBodyBytes, ReplayBodyFile.MaxBytes);
            Dictionary<string, string> grants = GrantsByPath(request.Grants);
            if (cancellationToken.IsCancellationRequested)
            {
                return Cancelled();
            }

            IncludeTemplate template = request.Template;
            var granted = new string[template.Files.Length];
            for (int index = 0; index < granted.Length; index++)
            {
                if (!grants.TryGetValue(template.Files[index], out granted[index]))
                {
                    return Refused(IncludeCodes.Unauthorized, "An include token names a file that was not allowed.");
                }
            }

            if (template.LiteralBytes > request.MaxBodyBytes)
            {
                return TooLarge();
            }

            var fileOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < template.Files.Length; index++)
            {
                fileOf.Add(template.Files[index], index);
            }

            var plainUses = new int[granted.Length];
            var base64Uses = new int[granted.Length];
            foreach (IncludeToken token in template.Tokens)
            {
                if (token.Base64)
                {
                    base64Uses[fileOf[token.Path]]++;
                }
                else
                {
                    plainUses[fileOf[token.Path]]++;
                }
            }

            Func<string, long, CancellationToken, Task<ReplayBodyRead>> read =
                request.ReadFile ?? IncludeFiles.ReadAsync;
            var contents = new byte[granted.Length][];
            long room = request.MaxBodyBytes - template.LiteralBytes;
            for (int index = 0; index < granted.Length; index++)
            {
                long offer = LongestFitting(room, plainUses[index], base64Uses[index]);
                ReplayBodyRead file;
                try
                {
                    file = await read(granted[index], offer, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return Cancelled();
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return Cancelled();
                }

                if (file?.Succeeded != true)
                {
                    return ReadRefused(file?.Code);
                }

                if (file.Body.LongLength > offer)
                {
                    return TooLarge();
                }

                contents[index] = file.Body;
                room -= Uses(file.Body.LongLength, plainUses[index], base64Uses[index]);
            }

            byte[] body = Assemble(template, contents, fileOf, request.MaxBodyBytes - room);
            var files = ImmutableArray.CreateBuilder<IncludedFile>(granted.Length);
            for (int index = 0; index < granted.Length; index++)
            {
                files.Add(new IncludedFile(Path.GetFileName(granted[index]), contents[index].LongLength));
            }

            return OperationResult<ResolvedIncludeBody>.Success(
                new ResolvedIncludeBody(body, template.Tokens.Length, files.MoveToImmutable()));
        }

        // The grants by path, in any case: a grant that a token cannot name, or one given twice, in any case, is the
        // caller's mistake.
        private static Dictionary<string, string> GrantsByPath(IReadOnlyList<string> grants)
        {
            ArgumentNullException.ThrowIfNull(grants);
            if (grants.Count > IncludeTemplate.MaxFiles)
            {
                throw new ArgumentException("A template names at most 16 files.", nameof(grants));
            }

            var byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string grant in grants)
            {
                if (!IncludeTemplate.IsValidPath(grant) || !byPath.TryAdd(grant, grant))
                {
                    throw new ArgumentException("Each grant is a distinct path that a token can name.", nameof(grants));
                }
            }

            return byPath;
        }

        // The most bytes that a file can have when its plain uses take its length each and its base64 uses 4 bytes for
        // every 3, or part of 3, each, all within room.
        private static long LongestFitting(long room, int plainUses, int base64Uses)
        {
            long low = 0;
            long high = room;
            while (low < high)
            {
                long middle = low + ((high - low + 1) / 2);
                if (Uses(middle, plainUses, base64Uses) <= room)
                {
                    low = middle;
                }
                else
                {
                    high = middle - 1;
                }
            }

            return low;
        }

        private static long Uses(long length, int plainUses, int base64Uses) =>
            (plainUses * length) + (base64Uses * ((length + 2) / 3 * 4));

        // The template with each token replaced by its file's bytes or their Base64, in a new array of exactly length
        // bytes.
        private static byte[] Assemble(
            IncludeTemplate template, byte[][] contents, Dictionary<string, int> fileOf, long length)
        {
            var body = new byte[length];
            Span<byte> output = body;
            ReadOnlySpan<byte> source = template.Bytes;
            int read = 0;
            int written = 0;
            foreach (IncludeToken token in template.Tokens)
            {
                source[read..token.Offset].CopyTo(output[written..]);
                written += token.Offset - read;
                byte[] content = contents[fileOf[token.Path]];
                if (token.Base64)
                {
                    Base64.EncodeToUtf8(content, output[written..], out _, out int encoded);
                    written += encoded;
                }
                else
                {
                    content.CopyTo(output[written..]);
                    written += content.Length;
                }

                read = token.Offset + token.Length;
            }

            source[read..].CopyTo(output[written..]);
            return body;
        }

        private static OperationResult<ResolvedIncludeBody> ReadRefused(string code) => code switch
        {
            ReplayBodyFile.NotFoundCode or IncludeCodes.NotFound =>
                Refused(IncludeCodes.NotFound, "An included file was not found."),
            ReplayBodyFile.TooLargeCode or IncludeCodes.TooLarge => TooLarge(),
            IncludeCodes.UnsupportedFile => Refused(
                IncludeCodes.UnsupportedFile,
                "An included file is not a regular file on a local NTFS or ReFS drive, or its path has a junction, a " +
                    "link or a short 8.3 name."),
            _ => Refused(IncludeCodes.Unreadable, "An included file could not be read."),
        };

        private static OperationResult<ResolvedIncludeBody> TooLarge() =>
            Refused(IncludeCodes.TooLarge, "The body with its included files would be larger than allowed.");

        private static OperationResult<ResolvedIncludeBody> Refused(string code, string message) =>
            OperationResult<ResolvedIncludeBody>.Failure(
                OperationOutcome.InvalidInput,
                new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));

        private static OperationResult<ResolvedIncludeBody> Cancelled() =>
            OperationResult<ResolvedIncludeBody>.Failure(OperationOutcome.Cancelled);
    }
}
