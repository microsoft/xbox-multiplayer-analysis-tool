// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Text.Unicode;
using System.Threading;

namespace XMAT.Operations.Replay
{
    // A token of an include template: its number from 1, where its bytes start and how many there are, the path that it
    // names, and whether it stands for the file's Base64 rather than its bytes.
    internal sealed record IncludeToken(int Ordinal, int Offset, int Length, string Path, bool Base64);

    // A template, or why the text is not one (an IncludeCodes code) and the number of the token that says so, 0 when no
    // token does.
    internal sealed record IncludeTemplateParse(IncludeTemplate Template, string Code, int TokenOrdinal)
    {
        internal bool Succeeded => Template != null;
    }

    // A body that names files to include, as Fiddler's composer writes them: <@INCLUDE *PATH*@> stands for the bytes of
    // the file at PATH, and <@INCLUDE base64 *PATH*@> for their Base64, with exactly that spelling and spacing. Every
    // other byte is literal. A template is strict UTF-8 of at most MaxTemplateBytes, and every use of the marker
    // <@INCLUDE, in any case, must start a whole token, so nothing that looks like one is ever sent as typed by
    // mistake. PATH is the full path of a local file (IsValidPath). Parsing reads no file: RequestIncludeOperation
    // reads the files that grants allow.
    internal sealed class IncludeTemplate
    {
        internal const int MaxTokens = 128;
        internal const int MaxFiles = 16;
        internal const int MaxPathChars = 260;

        // The template itself, apart from what its files add, which its resolution bounds on its own.
        internal const long MaxTemplateBytes = ReplayBodyFile.MaxBytes;

        // As WindowsExportFolder takes a folder and a file name.
        private const int MaxFolderChars = 240;
        private const int MaxFileNameChars = 160;

        // A path of MaxPathChars UTF-16 code units takes at most 3 bytes of UTF-8 for each.
        private const int MaxPathBytes = MaxPathChars * 3;

        // How much of a text's UTF-8 is counted at a time, on the stack.
        private const int CountedBytes = 4096;

        private static readonly SearchValues<char> InvalidPathChars = SearchValues.Create("\"*/:<>?\\|");

        private readonly byte[] _utf8;

        private IncludeTemplate(
            byte[] utf8, ImmutableArray<IncludeToken> tokens, ImmutableArray<string> files, long literalBytes)
        {
            _utf8 = utf8;
            Tokens = tokens;
            Files = files;
            LiteralBytes = literalBytes;
        }

        // In the order of the template.
        internal ImmutableArray<IncludeToken> Tokens { get; }

        // Each file once, whatever the case of its tokens, as its first token spells it, in the order of first use.
        internal ImmutableArray<string> Files { get; }

        // The bytes that are not tokens.
        internal long LiteralBytes { get; }

        // The template as it was parsed: the array that Parse took over or encoded, which nothing else holds.
        internal ReadOnlySpan<byte> Bytes => _utf8;

        private static ReadOnlySpan<byte> MarkerStart => "<@"u8;
        private static ReadOnlySpan<byte> MarkerName => "INCLUDE"u8;
        private static ReadOnlySpan<byte> PlainStart => "<@INCLUDE *"u8;
        private static ReadOnlySpan<byte> Base64Start => "<@INCLUDE base64 *"u8;
        private static ReadOnlySpan<byte> TokenEnd => "*@>"u8;

        // The template that TEXT is as UTF-8. Its length is counted first, without allocating anything for it, so text
        // with a lone surrogate or longer than MaxTemplateBytes is refused before anything is encoded; then it is
        // encoded once, into the array that the template keeps.
        internal static IncludeTemplateParse Parse(string text, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(text);
            long length = Utf8Length(text, cancellationToken);
            if (length < 0)
            {
                return Refused(IncludeCodes.InvalidText, 0);
            }

            if (length > MaxTemplateBytes)
            {
                return Refused(IncludeCodes.TooLarge, 0);
            }

            var utf8 = new byte[length];
            OperationStatus encoded =
                Utf8.FromUtf16(text, utf8, out _, out int written, replaceInvalidSequences: false);
            if (encoded != OperationStatus.Done || written != utf8.Length)
            {
                return Refused(IncludeCodes.InvalidText, 0);
            }

            return Parse(ref utf8, cancellationToken);
        }

        // The template that UTF8 holds, which it takes over, uncopied: the caller's reference is cleared, and the
        // caller keeps no other. Its length is checked first, then strict UTF-8, then each token in order; the first
        // problem found is the one reported.
        internal static IncludeTemplateParse Parse(ref byte[] utf8, CancellationToken cancellationToken)
        {
            byte[] owned = utf8 ?? throw new ArgumentNullException(nameof(utf8));
            utf8 = null;
            cancellationToken.ThrowIfCancellationRequested();
            if (owned.LongLength > MaxTemplateBytes)
            {
                return Refused(IncludeCodes.TooLarge, 0);
            }

            if (!Utf8.IsValid(owned))
            {
                return Refused(IncludeCodes.InvalidText, 0);
            }

            var tokens = ImmutableArray.CreateBuilder<IncludeToken>();
            var files = ImmutableArray.CreateBuilder<string>();
            var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long tokenBytes = 0;
            int start = NextMarker(owned, 0);
            while (start >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int ordinal = tokens.Count + 1;
                if (ordinal > MaxTokens)
                {
                    return Refused(IncludeCodes.TooMany, ordinal);
                }

                if (!TryReadToken(owned.AsSpan(start), out int length, out string path, out bool base64))
                {
                    return Refused(IncludeCodes.Malformed, ordinal);
                }

                if (named.Add(path))
                {
                    if (files.Count == MaxFiles)
                    {
                        return Refused(IncludeCodes.TooMany, ordinal);
                    }

                    files.Add(path);
                }

                tokens.Add(new IncludeToken(ordinal, start, length, path, base64));
                tokenBytes += length;
                start = NextMarker(owned, start + length);
            }

            if (tokens.Count == 0)
            {
                return Refused(IncludeCodes.NoTokens, 0);
            }

            var template = new IncludeTemplate(
                owned, tokens.ToImmutable(), files.ToImmutable(), owned.LongLength - tokenBytes);
            return new IncludeTemplateParse(template, null, 0);
        }

        // The full path of a local file, as a token names it and a grant allows it, checked as text only: no drive,
        // folder or file is looked up. X:\ and then folder and file names, each separated by one backslash: at most
        // MaxPathChars UTF-16 code units in all, the folder at most 240 and the file name at most 160. No name is
        // empty, . or .., or ends with a dot or a space; none holds a control character, C0 or C1, a lone surrogate or
        // any of "*/:<>?\|; and none is a reserved device name, such as CON or nul.txt, which Windows opens as a
        // device. Shared and device paths (\\server\share, \\?\, \\.\) and relative ones are not paths that a token can
        // name.
        internal static bool IsValidPath(string path)
        {
            if (path == null || path.Length < 4 || path.Length > MaxPathChars || !char.IsAsciiLetter(path[0]) ||
                path[1] != ':' || path[2] != '\\')
            {
                return false;
            }

            int fileName = path.LastIndexOf('\\') + 1;
            if (fileName - 1 > MaxFolderChars || path.Length - fileName > MaxFileNameChars)
            {
                return false;
            }

            int start = 3;
            while (start <= path.Length)
            {
                int end = path.IndexOf('\\', start);
                if (end < 0)
                {
                    end = path.Length;
                }

                if (!IsValidName(path.AsSpan(start, end - start)))
                {
                    return false;
                }

                start = end + 1;
            }

            return true;
        }

        private static bool IsValidName(ReadOnlySpan<char> name)
        {
            if (name.IsEmpty || name[^1] is '.' or ' ' || name.ContainsAny(InvalidPathChars) ||
                name.ContainsAnyInRange('\0', '\u001f') || name.ContainsAnyInRange('\u007f', '\u009f') ||
                HasLoneSurrogate(name))
            {
                return false;
            }

            int dot = name.IndexOf('.');
            ReadOnlySpan<char> stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
            return !IsDeviceName(stem);
        }

        private static bool IsDeviceName(ReadOnlySpan<char> stem) =>
            stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 &&
                (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                "123456789\u00b9\u00b2\u00b3".Contains(stem[3]));

        private static bool HasLoneSurrogate(ReadOnlySpan<char> name)
        {
            for (int index = 0; index < name.Length; index++)
            {
                if (char.IsHighSurrogate(name[index]) && index + 1 < name.Length &&
                    char.IsLowSurrogate(name[index + 1]))
                {
                    index++;
                }
                else if (char.IsSurrogate(name[index]))
                {
                    return true;
                }
            }

            return false;
        }

        // The length of TEXT as strict UTF-8, counted a little at a time on the stack, cancellably: -1 for text with a
        // lone surrogate, and MaxTemplateBytes + 1 as soon as it is longer than MaxTemplateBytes.
        private static long Utf8Length(ReadOnlySpan<char> text, CancellationToken cancellationToken)
        {
            Span<byte> counted = stackalloc byte[CountedBytes];
            long length = 0;
            while (!text.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                OperationStatus status =
                    Utf8.FromUtf16(text, counted, out int read, out int written, replaceInvalidSequences: false);
                length += written;
                if (length > MaxTemplateBytes)
                {
                    return MaxTemplateBytes + 1;
                }

                if (status == OperationStatus.InvalidData)
                {
                    return -1;
                }

                text = text[read..];
            }

            return length;
        }

        // Where the next use of the marker starts, from offset on: <@ and INCLUDE in any case; -1 when there is none.
        private static int NextMarker(ReadOnlySpan<byte> utf8, int offset)
        {
            while (offset < utf8.Length)
            {
                int found = utf8[offset..].IndexOf(MarkerStart);
                if (found < 0)
                {
                    return -1;
                }

                int start = offset + found;
                ReadOnlySpan<byte> name = utf8[(start + MarkerStart.Length)..];
                if (name.Length >= MarkerName.Length && Ascii.EqualsIgnoreCase(name[..MarkerName.Length], MarkerName))
                {
                    return start;
                }

                offset = start + 1;
            }

            return -1;
        }

        // The whole token at the start of text: its length, path and kind, or false when it is not one.
        private static bool TryReadToken(ReadOnlySpan<byte> text, out int length, out string path, out bool base64)
        {
            length = 0;
            path = null;
            base64 = text.StartsWith(Base64Start);
            int pathStart = base64 ? Base64Start.Length : PlainStart.Length;
            if (!base64 && !text.StartsWith(PlainStart))
            {
                return false;
            }

            ReadOnlySpan<byte> rest = text[pathStart..];
            int end = rest[..Math.Min(rest.Length, MaxPathBytes + 1)].IndexOf((byte)'*');
            if (end < 0 || !rest[end..].StartsWith(TokenEnd))
            {
                return false;
            }

            path = Encoding.UTF8.GetString(rest[..end]);
            if (!IsValidPath(path))
            {
                return false;
            }

            length = pathStart + end + TokenEnd.Length;
            return true;
        }

        private static IncludeTemplateParse Refused(string code, int ordinal) => new(null, code, ordinal);
    }
}
