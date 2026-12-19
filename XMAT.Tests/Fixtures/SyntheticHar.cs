// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XMAT.Tests.Fixtures
{
    internal static class SyntheticHar
    {
        internal const string Schema = "xmat-har/1";
        internal const string Started = "2026-12-18T12:00:00.000Z";
        internal const string Secret = "har-secret-canary-731924";
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        internal static JsonObject Document(params JsonObject[] entries)
        {
            var array = new JsonArray();
            foreach (JsonObject entry in entries)
            {
                array.Add(entry);
            }

            return new JsonObject
            {
                ["log"] = new JsonObject
                {
                    ["version"] = "1.2",
                    ["creator"] = new JsonObject
                    {
                        ["name"] = "XMAT synthetic HAR tests",
                        ["version"] = "1",
                    },
                    ["entries"] = array,
                },
            };
        }

        internal static JsonObject Entry()
        {
            return new JsonObject
            {
                ["startedDateTime"] = Started,
                ["time"] = 6.0,
                ["request"] = new JsonObject
                {
                    ["method"] = "GET",
                    ["url"] = "https://example.test/path?first=1&first=2",
                    ["httpVersion"] = "HTTP/1.1",
                    ["cookies"] = new JsonArray(),
                    ["headers"] = Headers(("Host", "example.test"), ("Accept", "application/json")),
                    ["queryString"] = NameValues(("first", "1"), ("first", "2")),
                    ["headersSize"] = -1,
                    ["bodySize"] = 0,
                },
                ["response"] = new JsonObject
                {
                    ["status"] = 200,
                    ["statusText"] = "OK",
                    ["httpVersion"] = "HTTP/1.1",
                    ["cookies"] = new JsonArray(),
                    ["headers"] = Headers(("Content-Type", "text/plain; charset=utf-8")),
                    ["content"] = new JsonObject
                    {
                        ["size"] = 2,
                        ["mimeType"] = "text/plain; charset=utf-8",
                        ["text"] = "ok",
                    },
                    ["redirectURL"] = string.Empty,
                    ["headersSize"] = -1,
                    ["bodySize"] = 2,
                },
                ["cache"] = new JsonObject(),
                ["timings"] = Timings(),
            };
        }

        internal static JsonObject Timings(
            double send = 1,
            double wait = 2,
            double receive = 3,
            double? blocked = null,
            double? dns = null,
            double? connect = null,
            double? ssl = null)
        {
            var timings = new JsonObject
            {
                ["send"] = send,
                ["wait"] = wait,
                ["receive"] = receive,
            };
            Add(timings, "blocked", blocked);
            Add(timings, "dns", dns);
            Add(timings, "connect", connect);
            Add(timings, "ssl", ssl);
            return timings;
        }

        internal static JsonArray Headers(params (string Name, string Value)[] headers) =>
            NameValues(headers);

        internal static JsonArray NameValues(params (string Name, string Value)[] values)
        {
            var result = new JsonArray();
            foreach ((string name, string value) in values)
            {
                result.Add(new JsonObject
                {
                    ["name"] = name,
                    ["value"] = value,
                });
            }
            return result;
        }

        internal static string Write(string directory, string fileName, JsonObject document)
        {
            Directory.CreateDirectory(directory);
            string path = Path.Join(directory, fileName);
            File.WriteAllText(path, document.ToJsonString(), StrictUtf8);
            return path;
        }

        internal static string WriteBytes(string directory, string fileName, byte[] bytes)
        {
            Directory.CreateDirectory(directory);
            string path = Path.Join(directory, fileName);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        internal static string WriteLargeTextBody(
            string directory,
            string fileName,
            int characters,
            char value,
            bool emptyVersion = false)
        {
            const string Slot = "LARGE_BODY_SLOT";
            JsonObject entry = Entry();
            JsonObject request = entry["request"].AsObject();
            request["method"] = "POST";
            request["headers"] = Headers(("Host", "example.test"), ("Content-Type", "text/plain"));
            request["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = Slot,
            };
            request["bodySize"] = characters;
            if (emptyVersion)
            {
                request["httpVersion"] = string.Empty;
                entry["response"].AsObject()["httpVersion"] = string.Empty;
            }
            string document = Document(entry).ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            int slot = document.IndexOf(quotedSlot, StringComparison.Ordinal);
            Assert.True(slot >= 0);
            Directory.CreateDirectory(directory);
            string path = Path.Join(directory, fileName);
            using var writer = new StreamWriter(path, append: false, StrictUtf8);
            writer.Write(document.AsSpan(0, slot));
            writer.Write('"');
            string chunk = new string(value, Math.Min(characters, 64 * 1024));
            int remaining = characters;
            while (remaining != 0)
            {
                int count = Math.Min(remaining, chunk.Length);
                writer.Write(chunk.AsSpan(0, count));
                remaining -= count;
            }
            writer.Write('"');
            writer.Write(document.AsSpan(slot + quotedSlot.Length));
            return path;
        }

        internal static string WriteLargeTextBodies(
            string directory,
            string fileName,
            int characters,
            char value,
            bool emptyVersion = false)
        {
            const string RequestSlot = "LARGE_REQUEST_BODY_SLOT";
            const string ResponseSlot = "LARGE_RESPONSE_BODY_SLOT";
            JsonObject entry = Entry();
            JsonObject request = entry["request"].AsObject();
            request["method"] = "POST";
            request["headers"] = Headers(("Host", "example.test"), ("Content-Type", "text/plain"));
            request["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = RequestSlot,
            };
            request["bodySize"] = characters;
            JsonObject response = entry["response"].AsObject();
            response["headers"] = Headers(("Content-Type", "text/plain"));
            response["content"] = new JsonObject
            {
                ["size"] = characters,
                ["mimeType"] = "text/plain",
                ["text"] = ResponseSlot,
            };
            response["bodySize"] = characters;
            if (emptyVersion)
            {
                request["httpVersion"] = string.Empty;
                response["httpVersion"] = string.Empty;
            }
            string document = Document(entry).ToJsonString();
            string quotedRequest = $"\"{RequestSlot}\"";
            string quotedResponse = $"\"{ResponseSlot}\"";
            int requestSlot = document.IndexOf(quotedRequest, StringComparison.Ordinal);
            int responseSlot = document.IndexOf(quotedResponse, StringComparison.Ordinal);
            Assert.True(requestSlot >= 0 && responseSlot > requestSlot);
            Directory.CreateDirectory(directory);
            string path = Path.Join(directory, fileName);
            using var writer = new StreamWriter(path, append: false, StrictUtf8);
            string chunk = new string(value, Math.Min(characters, 64 * 1024));
            writer.Write(document.AsSpan(0, requestSlot));
            WriteRepeated(writer, chunk, characters);
            int middle = requestSlot + quotedRequest.Length;
            writer.Write(document.AsSpan(middle, responseSlot - middle));
            WriteRepeated(writer, chunk, characters);
            writer.Write(document.AsSpan(responseSlot + quotedResponse.Length));
            return path;
        }

        internal static string WriteNumberArrayExtension(
            string directory,
            string fileName,
            int values,
            string value = "0",
            bool skipped = false)
        {
            const string Slot = "NUMBER_ARRAY_SLOT";
            JsonObject entry = Entry();
            JsonObject document = Document(entry);
            if (skipped)
            {
                document["log"].AsObject()["pages"] = Slot;
            }
            else
            {
                entry["_x"] = Slot;
            }
            string json = document.ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            int slot = json.IndexOf(quotedSlot, StringComparison.Ordinal);
            Assert.True(slot >= 0);
            Directory.CreateDirectory(directory);
            string path = Path.Join(directory, fileName);
            using var writer = new StreamWriter(path, append: false, StrictUtf8);
            writer.Write(json.AsSpan(0, slot));
            writer.Write('[');
            for (var index = 0; index < values; index++)
            {
                if (index != 0)
                {
                    writer.Write(',');
                }
                writer.Write(value);
            }
            writer.Write(']');
            writer.Write(json.AsSpan(slot + quotedSlot.Length));
            return path;
        }

        internal static string WriteEscapedTextBody(
            string directory,
            string fileName,
            int characters)
        {
            const string Slot = "ESCAPED_BODY_SLOT";
            JsonObject entry = Entry();
            JsonObject request = entry["request"].AsObject();
            request["method"] = "POST";
            request["headers"] = Headers(("Host", "example.test"), ("Content-Type", "text/plain"));
            request["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = Slot,
            };
            request["bodySize"] = characters;
            string document = Document(entry).ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            int slot = document.IndexOf(quotedSlot, StringComparison.Ordinal);
            Assert.True(slot >= 0);
            Directory.CreateDirectory(directory);
            string path = Path.Join(directory, fileName);
            using var writer = new StreamWriter(path, append: false, StrictUtf8);
            writer.Write(document.AsSpan(0, slot));
            writer.Write('"');
            const string Escape = "\\u003C";
            const int ChunkCharacters = 4096;
            string chunk = string.Concat(Enumerable.Repeat(Escape, ChunkCharacters));
            int remaining = characters;
            while (remaining != 0)
            {
                int count = Math.Min(remaining, ChunkCharacters);
                writer.Write(count == ChunkCharacters
                    ? chunk
                    : string.Concat(Enumerable.Repeat(Escape, count)));
                remaining -= count;
            }
            writer.Write('"');
            writer.Write(document.AsSpan(slot + quotedSlot.Length));
            return path;
        }

        internal static string WriteEscapedPrefixLargeTextBody(
            string directory,
            string fileName,
            int characters)
        {
            const string Slot = "ESCAPED_PREFIX_BODY_SLOT";
            JsonObject entry = Entry();
            JsonObject request = entry["request"].AsObject();
            request["method"] = "POST";
            request["headers"] = Headers(("Host", "example.test"), ("Content-Type", "text/plain"));
            request["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = Slot,
            };
            request["bodySize"] = characters + 1;
            string document = Document(entry).ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            int slot = document.IndexOf(quotedSlot, StringComparison.Ordinal);
            Assert.True(slot >= 0);
            Directory.CreateDirectory(directory);
            string path = Path.Join(directory, fileName);
            using var writer = new StreamWriter(path, append: false, StrictUtf8);
            writer.Write(document.AsSpan(0, slot));
            writer.Write("\"\\n");
            string chunk = new string('a', Math.Min(characters, 64 * 1024));
            int remaining = characters;
            while (remaining != 0)
            {
                int count = Math.Min(remaining, chunk.Length);
                writer.Write(chunk.AsSpan(0, count));
                remaining -= count;
            }
            writer.Write('"');
            writer.Write(document.AsSpan(slot + quotedSlot.Length));
            return path;
        }

        internal static string WritePropertyNameAtFirstBufferBoundary(
            string directory,
            string fileName,
            int propertyLength = 256)
        {
            const string Slot = "PROPERTY_NAME_SLOT";
            const int BufferEnd = (64 * 1024) - 1;
            JsonObject entry = Entry();
            entry[Slot] = 0;
            string document = Document(entry).ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            int slot = document.IndexOf(quotedSlot, StringComparison.Ordinal);
            Assert.True(slot >= 0);
            string propertyName = new string('p', propertyLength);
            int padding = BufferEnd - slot - propertyName.Length - 1;
            Assert.True(padding >= 0);
            Directory.CreateDirectory(directory);
            string path = Path.Join(directory, fileName);
            using var writer = new StreamWriter(path, append: false, StrictUtf8);
            writer.Write(document.AsSpan(0, slot));
            writer.Write(new string(' ', padding));
            writer.Write('"');
            writer.Write(propertyName);
            writer.Write('"');
            writer.Write(document.AsSpan(slot + quotedSlot.Length));
            return path;
        }

        internal static string WriteInterTokenWhitespaceHar(
            string directory,
            string fileName,
            int whitespace,
            char whitespaceCharacter = ' ')
        {
            JsonObject entry = Entry();
            entry["gap-before-colon"] = "one";
            entry["gap-after-comma"] = "two";
            string document = Document(entry).ToJsonString();
            const string Source =
                "\"gap-before-colon\":\"one\",\"gap-after-comma\":\"two\"";
            string gap = new string(whitespaceCharacter, whitespace);
            string replacement =
                $"\"gap-before-colon\"{gap}:{gap}\"one\"{gap},{gap}\"gap-after-comma\"{gap}:{gap}\"two\"";
            string hostile = document.Replace(Source, replacement, StringComparison.Ordinal);
            Assert.NotEqual(document, hostile);
            return WriteBytes(directory, fileName, Encoding.UTF8.GetBytes(hostile));
        }

        internal static string WriteRawNumberExtension(
            string directory,
            string fileName,
            string number,
            int numberStart = -1)
        {
            const string Slot = "RAW_NUMBER_SLOT";
            JsonObject entry = Entry();
            entry["_number"] = Slot;
            string document = Document(entry).ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            int slot = document.IndexOf(quotedSlot, StringComparison.Ordinal);
            Assert.True(slot >= 0);
            int padding = numberStart < 0 ? 0 : numberStart - slot;
            Assert.True(padding >= 0);
            string raw = document[..slot] + new string(' ', padding) + number +
                document[(slot + quotedSlot.Length)..];
            return WriteBytes(directory, fileName, Encoding.UTF8.GetBytes(raw));
        }

        internal static string WriteEscapedPatternBody(
            string directory,
            string fileName,
            int repetitions)
        {
            const string Slot = "ESCAPED_PATTERN_SLOT";
            const string RawPattern = "\\\"   \\\\";
            JsonObject entry = Entry();
            JsonObject request = entry["request"].AsObject();
            request["method"] = "POST";
            request["headers"] = Headers(("Host", "example.test"), ("Content-Type", "text/plain"));
            request["postData"] = new JsonObject
            {
                ["mimeType"] = "text/plain",
                ["text"] = Slot,
            };
            request["bodySize"] = repetitions * 5;
            string document = Document(entry).ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            int slot = document.IndexOf(quotedSlot, StringComparison.Ordinal);
            Assert.True(slot >= 0);
            var raw = new StringBuilder(document.Length + (repetitions * RawPattern.Length));
            raw.Append(document.AsSpan(0, slot)).Append('"');
            for (var index = 0; index < repetitions; index++)
            {
                raw.Append(RawPattern);
            }
            raw.Append('"').Append(document.AsSpan(slot + quotedSlot.Length));
            return WriteBytes(directory, fileName, Encoding.UTF8.GetBytes(raw.ToString()));
        }

        internal static string WriteEscapedPropertyNameGap(
            string directory,
            string fileName,
            int whitespace)
        {
            const string Slot = "GAP_NAME_SLOT";
            JsonObject entry = Entry();
            entry[Slot] = 0;
            string document = Document(entry).ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            int slot = document.IndexOf(quotedSlot, StringComparison.Ordinal);
            Assert.True(slot >= 0);
            string replacement = "\"gap\\u002Dbefore-colon\"" + new string(' ', whitespace);
            string raw = document[..slot] + replacement + document[(slot + quotedSlot.Length)..];
            return WriteBytes(directory, fileName, Encoding.UTF8.GetBytes(raw));
        }

        internal static string WriteNumberArrayGapAtBoundary(
            string directory,
            string fileName)
        {
            const string Slot = "NUMBER_GAP_SLOT";
            const int NumberStart = (64 * 1024) - 2;
            JsonObject entry = Entry();
            entry["_gap"] = Slot;
            string document = Document(entry).ToJsonString();
            string quotedSlot = $"\"{Slot}\"";
            int slot = document.IndexOf(quotedSlot, StringComparison.Ordinal);
            Assert.True(slot >= 0);
            int gap = NumberStart - slot - "[1,".Length;
            Assert.True(gap > 64 * 1024 - document.Length);
            string replacement = "[1," + new string(' ', gap) + "23456]";
            string raw = document[..slot] + replacement + document[(slot + quotedSlot.Length)..];
            return WriteBytes(directory, fileName, Encoding.UTF8.GetBytes(raw));
        }

        internal static int NumberArrayEntryBaseTokens()
        {
            JsonObject entry = Entry();
            entry["_x"] = new JsonArray();
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(entry.ToJsonString()));
            int count = 0;
            while (reader.Read())
            {
                if (reader.TokenType is not JsonTokenType.EndObject and not JsonTokenType.EndArray)
                {
                    count++;
                }
            }
            return count;
        }

        internal static string WriteRawNumberExtensions(
            string directory,
            string fileName,
            string hugeInteger,
            string preciseDecimal)
        {
            const string HugeSlot = "HUGE_NUMBER_SLOT";
            const string PreciseSlot = "PRECISE_NUMBER_SLOT";
            JsonObject entry = Entry();
            entry["_huge"] = HugeSlot;
            entry["_precise"] = PreciseSlot;
            string document = Document(entry).ToJsonString()
                .Replace($"\"{HugeSlot}\"", hugeInteger, StringComparison.Ordinal)
                .Replace($"\"{PreciseSlot}\"", preciseDecimal, StringComparison.Ordinal);
            return WriteBytes(directory, fileName, Encoding.UTF8.GetBytes(document));
        }

        internal static string WriteRawTime(
            string directory,
            string fileName,
            string value)
        {
            const string Slot = "RAW_TIME_SLOT";
            JsonObject entry = Entry();
            entry["time"] = Slot;
            string document = Document(entry).ToJsonString()
                .Replace($"\"{Slot}\"", value, StringComparison.Ordinal);
            return WriteBytes(directory, fileName, Encoding.UTF8.GetBytes(document));
        }

        internal static string WriteRawTiming(
            string directory,
            string fileName,
            string send,
            string wait = "2",
            string total = "20")
        {
            const string SendSlot = "RAW_SEND_SLOT";
            const string WaitSlot = "RAW_WAIT_SLOT";
            const string TotalSlot = "RAW_TOTAL_SLOT";
            JsonObject entry = Entry();
            entry["time"] = TotalSlot;
            entry["timings"].AsObject()["send"] = SendSlot;
            entry["timings"].AsObject()["wait"] = WaitSlot;
            string document = Document(entry).ToJsonString()
                .Replace($"\"{SendSlot}\"", send, StringComparison.Ordinal)
                .Replace($"\"{WaitSlot}\"", wait, StringComparison.Ordinal)
                .Replace($"\"{TotalSlot}\"", total, StringComparison.Ordinal);
            return WriteBytes(directory, fileName, Encoding.UTF8.GetBytes(document));
        }

        internal static byte[] Compress(string coding, byte[] bytes)
        {
            using var output = new MemoryStream();
            using (Stream encoder = coding switch
            {
                "gzip" => new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true),
                "deflate" => new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true),
                "br" => new BrotliStream(output, CompressionLevel.SmallestSize, leaveOpen: true),
                _ => throw new ArgumentOutOfRangeException(nameof(coding)),
            })
            {
                encoder.Write(bytes);
            }
            return output.ToArray();
        }

        private static void Add(JsonObject target, string name, double? value)
        {
            if (value.HasValue)
            {
                target[name] = value.Value;
            }
        }

        private static void WriteRepeated(StreamWriter writer, string chunk, int characters)
        {
            writer.Write('"');
            int remaining = characters;
            while (remaining != 0)
            {
                int count = Math.Min(remaining, chunk.Length);
                writer.Write(chunk.AsSpan(0, count));
                remaining -= count;
            }
            writer.Write('"');
        }
    }
}
