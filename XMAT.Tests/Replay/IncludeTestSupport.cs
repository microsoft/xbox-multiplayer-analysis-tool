// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace XMAT.Tests.Replay
{
    // <@INCLUDE@> tokens as the include tests write them, and the arithmetic of the budget that their files share.
    internal static class IncludeTestSupport
    {
        internal static string Token(string path, bool base64 = false) =>
            base64 ? $"<@INCLUDE base64 *{path}*@>" : $"<@INCLUDE *{path}*@>";

        // The bytes that Base64 makes of length bytes: four for every three, or part of three.
        internal static long Base64Length(long length) => (length + 2) / 3 * 4;

        // The largest length whose plain and base64 uses together take at most room bytes.
        internal static long Largest(long room, int plain, int base64)
        {
            long low = 0;
            long high = Math.Max(0, room);
            while (low < high)
            {
                long middle = low + ((high - low + 1) / 2);
                if ((plain * middle) + (base64 * Base64Length(middle)) <= room)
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

        internal static byte[] Concat(params byte[][] pieces) => pieces.SelectMany(piece => piece).ToArray();

        // A file of this length whose bytes are never written, so a large one costs neither time nor memory.
        internal static void Sized(string path, long length)
        {
            using var stream = new FileStream(path, FileMode.CreateNew);
            stream.SetLength(length);
        }

        // A template of exactly LENGTH bytes that ends with the ASCII TOKEN, in one array: x up to the token.
        internal static byte[] Utf8Bytes(long length, string token)
        {
            var bytes = new byte[length];
            int literal = (int)(length - token.Length);
            bytes.AsSpan(0, literal).Fill((byte)'x');
            Encoding.ASCII.GetBytes(token, bytes.AsSpan(literal));
            return bytes;
        }

        // Text whose UTF-8 is exactly LENGTH bytes and that ends with the ASCII TOKEN, in one string of as few
        // characters as can make it: three-byte characters, then one or two x to make up the length.
        internal static string Utf8Text(long length, string token)
        {
            long literal = length - token.Length;
            int wide = (int)(literal / 3);
            int narrow = (int)(literal % 3);
            return string.Create(wide + narrow + token.Length, (wide, narrow, token), static (chars, state) =>
            {
                chars[..state.wide].Fill('\u4e00');
                chars.Slice(state.wide, state.narrow).Fill('x');
                state.token.AsSpan().CopyTo(chars[(state.wide + state.narrow)..]);
            });
        }
    }

    // Folders whose names Windows tells apart by case, as the Windows Subsystem for Linux makes them: fsutil marks one
    // without an administrator wherever that subsystem is installed. fsutil can print an error, access denied among
    // them, and still exit 0, so a folder counts as one only when two names that differ only in case make two entries.
    internal static class CaseSensitiveFolders
    {
        private static readonly Lazy<bool> Allowed = new(Probe);

        internal static bool CanCreate => Allowed.Value;

        // Marks the empty folder, which must then tell names apart by case.
        internal static void Enable(string folder)
        {
            string output = Mark(folder);
            Assert.True(TellsCaseApart(folder), "The folder doesn't tell names apart by case. fsutil: " + output);
        }

        private static string Mark(string folder)
        {
            var start = new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "fsutil.exe"))
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string argument in new[] { "file", "setCaseSensitiveInfo", folder, "enable" })
            {
                start.ArgumentList.Add(argument);
            }

            using Process process = Process.Start(start);
            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            return output;
        }

        // Whether a and A are two entries in FOLDER: each is made new, and both are removed again.
        private static bool TellsCaseApart(string folder)
        {
            string lower = Path.Join(folder, "a");
            string upper = Path.Join(folder, "A");
            try
            {
                File.WriteAllBytes(lower, []);
                using (new FileStream(upper, FileMode.CreateNew))
                {
                }

                return Directory.GetFiles(folder).Select(Path.GetFileName).Count(name => name is "a" or "A") == 2;
            }
            catch (IOException)
            {
                return false;
            }
            finally
            {
                File.Delete(lower);
                File.Delete(upper);
            }
        }

        private static bool Probe()
        {
            string probe = Path.Join(
                AppContext.BaseDirectory, "HeadlessTestArtifacts", "case-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(probe);
            try
            {
                Mark(probe);
                return TellsCaseApart(probe);
            }
            catch (Exception exception) when (exception is Win32Exception or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                Directory.Delete(probe);
            }
        }
    }

    // A test that needs a folder that tells names apart by case: skipped where none can be made.
    public sealed class CaseSensitiveFolderFactAttribute : FactAttribute
    {
        public CaseSensitiveFolderFactAttribute()
        {
            if (!CaseSensitiveFolders.CanCreate)
            {
                Skip = "Folders that tell names apart by case need the Windows Subsystem for Linux.";
            }
        }
    }

    // Short 8.3 aliases of names, as Windows makes them on a volume that creates them. Whether this one does shows only
    // by asking for one: a test that needs an alias is skipped where none is made.
    internal static class ShortNames
    {
        private static readonly Lazy<bool> Made = new(Probe);

        internal static bool AreMade => Made.Value;

        // The path with every name that has a short alias written as that alias.
        internal static string Of(string path)
        {
            Assert.True(TryOf(path, out string alias), $"GetShortPathName failed: {Marshal.GetLastWin32Error()}");
            return alias;
        }

        private static bool TryOf(string path, out string alias)
        {
            var buffer = new StringBuilder(1024);
            uint length = NativeMethods.GetShortPathNameW(path, buffer, (uint)buffer.Capacity);
            alias = length > 0 && length < buffer.Capacity ? buffer.ToString() : null;
            return alias != null;
        }

        private static bool Probe()
        {
            string probe = Path.Join(
                AppContext.BaseDirectory, "HeadlessTestArtifacts", "short-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(probe);
            try
            {
                string file = Path.Join(probe, "a-name-longer-than-eight.bin");
                File.WriteAllBytes(file, []);
                return TryOf(file, out string alias) &&
                    !string.Equals(Path.GetFileName(alias), Path.GetFileName(file), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Directory.Delete(probe, recursive: true);
            }
        }

        private static class NativeMethods
        {
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
            internal static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, uint length);
        }
    }

    // A test that needs short 8.3 aliases: skipped where the volume of the test output makes none.
    public sealed class ShortNameFactAttribute : FactAttribute
    {
        public ShortNameFactAttribute()
        {
            if (!ShortNames.AreMade)
            {
                Skip = "The volume of the test output makes no short 8.3 names.";
            }
        }
    }
}
