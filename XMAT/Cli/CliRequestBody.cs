// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations;
using XMAT.Operations.Replay;

namespace XMAT.Cli
{
    // The body that replay, compose, save-request and curl make from their command line, before any output is checked
    // or reserved: the bytes of --body-file, the bytes that its <@INCLUDE@> tokens resolve to with --expand-includes,
    // or the multipart form of --form, --form-string and --form-type. Paths and contents never reach the output; a
    // failure is exit code 3 with a fixed message, and cancellation throws OperationCanceledException, which each
    // command reports as it always has.
    internal sealed class CliRequestBody
    {
        private CliRequestBody(byte[] body, MultipartFormBody form)
        {
            Body = body;
            Form = form;
        }

        internal static CliRequestBody None { get; } = new(null, null);

        // The --body-file bytes, or their resolution, or null.
        internal byte[] Body { get; }

        // The built form, or null.
        internal MultipartFormBody Form { get; }

        internal static Task<(CliRequestBody Body, CliFailure Failure)> PrepareAsync(
            CliReplay replay, CancellationToken cancellationToken) =>
            PrepareAsync(replay, ReplayBodyFile.ReadAsync, IncludeFiles.ReadAsync, cancellationToken);

        // readFile reads one file within a budget: ReplayBodyFile.ReadAsync, but in tests. Each file is read once.
        internal static Task<(CliRequestBody Body, CliFailure Failure)> PrepareAsync(
            CliReplay replay,
            Func<string, long, CancellationToken, Task<ReplayBodyRead>> readFile,
            CancellationToken cancellationToken) =>
            PrepareAsync(replay, readFile, IncludeFiles.ReadAsync, cancellationToken);

        // readInclude reads a file that --allow-include allows: IncludeFiles.ReadAsync, but in tests. The --body-file
        // is read first, with all of 64 MiB, as it always is; with --expand-includes, every token of it is then checked
        // against --allow-include before any included file is read (RequestIncludeOperation).
        internal static async Task<(CliRequestBody Body, CliFailure Failure)> PrepareAsync(
            CliReplay replay,
            Func<string, long, CancellationToken, Task<ReplayBodyRead>> readFile,
            Func<string, long, CancellationToken, Task<ReplayBodyRead>> readInclude,
            CancellationToken cancellationToken)
        {
            if (replay.Form != null)
            {
                return await PrepareFormAsync(replay.Form, readFile, cancellationToken).ConfigureAwait(false);
            }

            if (replay.BodyFile == null)
            {
                return (None, null);
            }

            ReplayBodyRead read = await readFile(replay.BodyFile, ReplayBodyFile.MaxBytes, cancellationToken).ConfigureAwait(false);
            if (!read.Succeeded)
            {
                return (null, new CliFailure(
                    CliExitCodes.InvalidInput, read.Code, CliReplayCommand.BodyFileMessage(read.Code)));
            }

            if (!replay.ExpandIncludes)
            {
                return (new CliRequestBody(read.Body, null), null);
            }

            return await ExpandAsync(read.Body, replay.AllowIncludes, readInclude, cancellationToken)
                .ConfigureAwait(false);
        }

        // What --expand-includes failures say: never a path, a token or content.
        internal static string IncludeMessage(string code) =>
            code switch
            {
                IncludeCodes.InvalidText =>
                    "--expand-includes needs a --body-file of UTF-8 text; no included file was read.",
                IncludeCodes.Malformed =>
                    "The --body-file has an <@INCLUDE@> token that is not <@INCLUDE *PATH*@> or " +
                        "<@INCLUDE base64 *PATH*@> with the full path of a local file; no included file was read.",
                IncludeCodes.NoTokens =>
                    "--expand-includes needs a --body-file with an <@INCLUDE@> token; no included file was read.",
                IncludeCodes.TooMany =>
                    "The --body-file has more than 128 <@INCLUDE@> tokens or names more than 16 files; no " +
                        "included file was read.",
                IncludeCodes.Unauthorized =>
                    "An <@INCLUDE@> token of the --body-file names a file that no --allow-include allows; no " +
                        "included file was read.",
                IncludeCodes.TooLarge => "The --body-file with its included files would be larger than 64 MiB.",
                IncludeCodes.NotFound => "A file that an <@INCLUDE@> token names was not found.",
                IncludeCodes.UnsupportedFile =>
                    "A file that an <@INCLUDE@> token names is not a regular file on a local NTFS or ReFS drive, " +
                        "or its path has a junction, a symbolic link or a short 8.3 name.",
                _ => "A file that an <@INCLUDE@> token names could not be read, or another program can still write it.",
            };

        // The template's tokens, checked before any included file is read, then resolved with the allowed files.
        private static async Task<(CliRequestBody Body, CliFailure Failure)> ExpandAsync(
            byte[] template,
            IReadOnlyList<string> allowed,
            Func<string, long, CancellationToken, Task<ReplayBodyRead>> readInclude,
            CancellationToken cancellationToken)
        {
            IncludeTemplateParse parse = IncludeTemplate.Parse(ref template, cancellationToken);
            if (!parse.Succeeded)
            {
                return (null, IncludeFailure(parse.Code));
            }

            OperationResult<ResolvedIncludeBody> resolved = await new RequestIncludeOperation().ExecuteAsync(
                new RequestIncludeRequest(parse.Template, allowed, readInclude),
                OperationContext.None,
                cancellationToken).ConfigureAwait(false);
            if (resolved.Outcome == OperationOutcome.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return resolved.Succeeded
                ? (new CliRequestBody(resolved.Value.TakeBody(), null), null)
                : (null, IncludeFailure(resolved.Diagnostics[0].Code));
        }

        private static CliFailure IncludeFailure(string code) =>
            new(CliExitCodes.InvalidInput, code, IncludeMessage(code));

        // What --form failures say: never a name, value, path or type.
        internal static string FormMessage(string code) =>
            code switch
            {
                MultipartCodes.FileNotFound => "A --form file was not found.",
                MultipartCodes.FileUnreadable => "A --form file could not be read.",
                MultipartCodes.InvalidText => "A --form or --form-string value is not well-formed Unicode text.",
                MultipartCodes.TooLarge => "The form of --form and --form-string would be larger than 64 MiB.",
                _ => MultipartFormException.MessageFor(code),
            };

        // The text parts are made first. Then everything but the files' contents is reserved, framing of every part
        // included, before any file is opened; each file, in command-line order, is read with what is left of the 64 MiB,
        // so a file that does not fit is refused before anything of its size is allocated. Then the form is built.
        private static async Task<(CliRequestBody Body, CliFailure Failure)> PrepareFormAsync(
            IReadOnlyList<CliFormPart> form,
            Func<string, long, CancellationToken, Task<ReplayBodyRead>> readFile,
            CancellationToken cancellationToken)
        {
            var parts = new MultipartPart[form.Count];
            try
            {
                long reserved = MultipartForm.ClosingLength;
                for (int index = 0; index < form.Count; index++)
                {
                    CliFormPart part = form[index];
                    reserved += MultipartForm.PartFramingLength(part.IsFile, part.Name, part.FileName, part.MediaType);
                    if (!part.IsFile)
                    {
                        parts[index] = MultipartPart.Text(part.Name, part.Value, part.MediaType, cancellationToken);
                        reserved += parts[index].ContentLength;
                    }
                }

                if (reserved > MultipartForm.MaxBodyBytes)
                {
                    return (null, Failure(MultipartCodes.TooLarge));
                }

                long read = 0;
                for (int index = 0; index < form.Count; index++)
                {
                    CliFormPart part = form[index];
                    if (!part.IsFile)
                    {
                        continue;
                    }

                    ReplayBodyRead file = await readFile(
                        part.Path, MultipartForm.MaxBodyBytes - reserved - read, cancellationToken).ConfigureAwait(false);
                    if (!file.Succeeded)
                    {
                        return (null, Failure(file.Code switch
                        {
                            ReplayBodyFile.TooLargeCode => MultipartCodes.TooLarge,
                            ReplayBodyFile.NotFoundCode => MultipartCodes.FileNotFound,
                            _ => MultipartCodes.FileUnreadable,
                        }));
                    }

                    read += file.Body.LongLength;
                    parts[index] = MultipartPart.File(part.Name, part.FileName, file.Body, part.MediaType);
                }

                return (new CliRequestBody(null, MultipartForm.Build(parts, cancellationToken)), null);
            }
            catch (MultipartFormException ex)
            {
                return (null, Failure(ex.Code));
            }
        }

        private static CliFailure Failure(string code) => new(CliExitCodes.InvalidInput, code, FormMessage(code));
    }
}
