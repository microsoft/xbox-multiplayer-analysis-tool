// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using XMAT.Operations.Storage;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.AutoResponder
{
    internal enum AutoResponderFarxDisposition { Converted, Approximated, Unsupported }

    internal sealed record AutoResponderFarxEntryReport(
        int OriginalIndex, AutoResponderFarxDisposition Disposition, string ReasonCode,
        string NoteCode = null);

    internal sealed record AutoResponderFarxSourceEntry(
        int OriginalIndex,
        AutoResponderFarxDisposition Disposition,
        string ReasonCode,
        Guid? RuleId,
        string Fingerprint,
        string Match,
        string Action,
        string Comment,
        string Enabled,
        string Latency,
        string Headers,
        string Body,
        string NoteCode = null);

    internal sealed record AutoResponderFarxFileEntryData(
        int OriginalIndex,
        string Disposition,
        string ReasonCode,
        string RuleId,
        string Fingerprint,
        string Match,
        string Action,
        string Comment,
        string Enabled,
        string Latency,
        string Headers,
        string Body,
        string NoteCode = null);

    internal sealed record AutoResponderFarxFileData(
        bool SourceEnabled,
        bool AcceptAllConnects,
        bool Fallthrough,
        bool UseLatency,
        bool Reviewed,
        string FiddlerVersion,
        AutoResponderFarxFileEntryData[] Entries);

    internal sealed class AutoResponderFarxPreservation
    {
        private static readonly HashSet<string> KnownReasonCodes = new(StringComparer.Ordinal)
        {
            "farx.converted.drop",
            "farx.converted.embedded-response",
            "farx.converted.latency-not-applied",
            "farx.converted.reset",
            "farx.approximated.redirect",
            "farx.approximated.status",
            "farx.unsupported.action",
            "farx.unsupported.action-substitution",
            "farx.unsupported.bodyless-response",
            "farx.unsupported.content-encoding",
            "farx.unsupported.embedded-response",
            "farx.unsupported.encoded-rule",
            "farx.unsupported.exact-normalization",
            "farx.unsupported.file-action",
            "farx.unsupported.head-representation-length",
            "farx.unsupported.latency",
            "farx.unsupported.match",
            "farx.unsupported.method-match",
            "farx.unsupported.nonfinal-action",
            "farx.unsupported.redirect",
            "farx.unsupported.regex",
            "farx.unsupported.response-headers",
            "farx.unsupported.response-metadata",
            "farx.unsupported.response-status",
            "farx.unsupported.rule",
            "farx.unsupported.transfer-encoding",
            "farx.unsupported.url-action",
        };
        private static readonly HashSet<string> KnownNoteCodes = new(StringComparer.Ordinal)
        {
            "farx.note.match-trimmed",
        };

        internal AutoResponderFarxPreservation(
            bool sourceEnabled,
            bool acceptAllConnects,
            bool fallthrough,
            bool useLatency,
            string fiddlerVersion,
            IReadOnlyList<AutoResponderFarxSourceEntry> entries,
            bool reviewed = false)
        {
            ArgumentNullException.ThrowIfNull(entries);
            SourceEnabled = sourceEnabled;
            AcceptAllConnects = acceptAllConnects;
            Fallthrough = fallthrough;
            UseLatency = useLatency;
            Reviewed = reviewed;
            FiddlerVersion = fiddlerVersion ?? string.Empty;
            Entries = Array.AsReadOnly(entries.ToArray());
        }

        internal bool SourceEnabled { get; }
        internal bool AcceptAllConnects { get; }
        internal bool Fallthrough { get; }
        internal bool UseLatency { get; }
        internal bool Reviewed { get; }
        internal string FiddlerVersion { get; }
        internal IReadOnlyList<AutoResponderFarxSourceEntry> Entries { get; }
        internal bool HasEnabledUnresolved => !Reviewed && Entries.Any(entry =>
            (entry.Disposition is AutoResponderFarxDisposition.Approximated or AutoResponderFarxDisposition.Unsupported) &&
            EffectiveEnabled(entry.Enabled));

        internal static AutoResponderFarxPreservation FromFileData(
            AutoResponderFarxFileData data, IReadOnlyCollection<AutoResponderRule> rules)
        {
            if (data?.Entries == null || data.Entries.Length > AutoResponderRules.MaximumRules ||
                data.FiddlerVersion?.Length > 256 || !ValidXml(data.FiddlerVersion))
                throw new ArgumentException("The FARX preservation metadata is invalid.");

            var ids = rules.Select(rule => rule.Id).ToHashSet();
            var indexes = new HashSet<int>();
            var sourceRuleIds = new HashSet<Guid>();
            var entries = new List<AutoResponderFarxSourceEntry>(data.Entries.Length);
            foreach (AutoResponderFarxFileEntryData entry in data.Entries)
            {
                if (entry == null || entry.OriginalIndex < 0 || entry.OriginalIndex >= AutoResponderRules.MaximumRules ||
                    !indexes.Add(entry.OriginalIndex) ||
                    !Enum.TryParse(entry.Disposition, ignoreCase: false, out AutoResponderFarxDisposition disposition) ||
                    !Enum.IsDefined(disposition) || !KnownReasonCodes.Contains(entry.ReasonCode) ||
                    !entry.ReasonCode.StartsWith(disposition switch
                    {
                        AutoResponderFarxDisposition.Converted => "farx.converted.",
                        AutoResponderFarxDisposition.Approximated => "farx.approximated.",
                        _ => "farx.unsupported.",
                    }, StringComparison.Ordinal) ||
                    entry.Match == null || entry.Match.Length > 4096 ||
                    entry.Action == null || entry.Action.Length > 4096 ||
                    entry.Comment?.Length > 16384 || entry.Enabled?.Length > 16 ||
                    entry.Latency?.Length > 16 || entry.Headers?.Length > 128 * 1024 ||
                    entry.Body?.Length > 2 * 1024 * 1024 ||
                    entry.NoteCode != null && !KnownNoteCodes.Contains(entry.NoteCode) ||
                    !ValidXml(entry.Match) || !ValidXml(entry.Action) || !ValidXml(entry.Comment) ||
                    !ValidXml(entry.Enabled) || !ValidXml(entry.Latency) ||
                    !ValidXml(entry.Headers) || !ValidXml(entry.Body))
                    throw new ArgumentException("The FARX preservation metadata is invalid.");
                Guid? ruleId = null;
                if (entry.RuleId != null)
                {
                    if (!Guid.TryParseExact(entry.RuleId, "D", out Guid parsedId) || parsedId == Guid.Empty)
                        throw new ArgumentException("The FARX preservation metadata has an invalid rule ID.");
                    ruleId = parsedId;
                }
                if (disposition == AutoResponderFarxDisposition.Unsupported)
                {
                    if (ruleId != null || entry.Fingerprint != null)
                        throw new ArgumentException("Unsupported FARX entries cannot refer to executable rules.");
                }
                else if (ruleId is not Guid id || !ids.Contains(id) || !sourceRuleIds.Add(id) ||
                         entry.Fingerprint?.Length != 64 || !entry.Fingerprint.All(Uri.IsHexDigit))
                {
                    throw new ArgumentException("Converted FARX entries must refer to an imported rule.");
                }
                _ = EffectiveEnabled(entry.Enabled);
                if (entry.Headers != null) ValidateBase64(entry.Headers, 64 * 1024);
                if (entry.Body != null) ValidateBase64(entry.Body, 1024 * 1024);
                entries.Add(new(entry.OriginalIndex, disposition, entry.ReasonCode, ruleId, entry.Fingerprint,
                    entry.Match, entry.Action, entry.Comment, entry.Enabled, entry.Latency, entry.Headers, entry.Body,
                    entry.NoteCode));
            }
            int converted = entries.Count(entry => entry.Disposition != AutoResponderFarxDisposition.Unsupported);
            if (entries.Count + rules.Count - converted > AutoResponderRules.MaximumRules)
                throw new ArgumentException("The FARX preservation metadata has too many total entries.");

            return new(data.SourceEnabled, data.AcceptAllConnects, data.Fallthrough, data.UseLatency,
                data.FiddlerVersion, entries.OrderBy(entry => entry.OriginalIndex).ToArray(), data.Reviewed);
        }

        internal AutoResponderFarxPreservation WithReviewed() => Reviewed
            ? this
            : new(SourceEnabled, AcceptAllConnects, Fallthrough, UseLatency, FiddlerVersion, Entries, reviewed: true);

        internal static bool EffectiveEnabled(string value)
        {
            if (value == null) return true;
            if (bool.TryParse(value.Trim(), out bool enabled)) return enabled;
            throw new ArgumentException("A FARX enabled state is invalid.");
        }

        internal static string Fingerprint(AutoResponderRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Append(hash, rule.Pattern);
            Append(hash, rule.Method);
            Append(hash, rule.Status.ToString(CultureInfo.InvariantCulture));
            Append(hash, rule.HeadersText);
            Append(hash, rule.BodyText);
            Append(hash, rule.DelayMilliseconds.ToString(CultureInfo.InvariantCulture));
            Append(hash, rule.BodyIsBase64 ? "1" : "0");
            Append(hash, rule.MatchMode.ToString());
            Append(hash, rule.MatchComparison.ToString());
            Append(hash, rule.Action.ToString());
            return System.Convert.ToHexString(hash.GetHashAndReset());
        }

        private static void Append(IncrementalHash hash, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }

        private static void ValidateBase64(string text, int maximumBytes)
        {
            int characters = text.Count(character => !char.IsWhiteSpace(character));
            if (characters > ((maximumBytes + 2) / 3) * 4)
                throw new ArgumentException("The FARX preservation metadata exceeds its decoded limit.");
            try
            {
                if (System.Convert.FromBase64String(text).Length > maximumBytes)
                    throw new ArgumentException("The FARX preservation metadata exceeds its decoded limit.");
            }
            catch (FormatException exception)
            {
                throw new ArgumentException("The FARX preservation metadata is not valid Base64.", exception);
            }
        }

        internal static bool ValidXml(string value)
        {
            if (value == null) return true;
            try
            {
                XmlConvert.VerifyXmlChars(value);
                return true;
            }
            catch (XmlException)
            {
                return false;
            }
        }
    }

    internal sealed record AutoResponderFarxImportResult(
        AutoResponderRuleSet Rules,
        IReadOnlyList<AutoResponderFarxEntryReport> Entries)
    {
        internal int Converted => Entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Converted);
        internal int Approximated => Entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Approximated);
        internal int Unsupported => Entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Unsupported);
        internal bool Indeterminate => Rules.HasEnabledUnresolved;
    }

    internal sealed record AutoResponderFarxExportResult(
        byte[] Content,
        IReadOnlyList<AutoResponderFarxEntryReport> Entries,
        bool CanPublish,
        string FailureCode = null)
    {
        internal int Converted => Entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Converted);
        internal int Approximated => Entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Approximated);
        internal int Unsupported => Entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Unsupported);
    }

    internal sealed record AutoResponderFarxSummary(
        int EntryCount,
        int Converted,
        int Approximated,
        int Unsupported,
        bool Indeterminate,
        IReadOnlyDictionary<string, int> Reasons,
        bool Published);

    internal enum AutoResponderFarxDirection { Import, Export }

    internal sealed record AutoResponderFarxRequest(
        AutoResponderFarxDirection Direction,
        string Input,
        string Output,
        bool IncludeSensitive);

    internal static class AutoResponderFarxReader
    {
        internal const int MaximumFileBytes = 4 * 1024 * 1024;
        private const int MaximumHeaderBytes = 64 * 1024;
        private const int MaximumBodyBytes = 1024 * 1024;

        internal static AutoResponderFarxImportResult Read(Stream input, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(input);
            if (input.CanSeek && input.Length > MaximumFileBytes)
                throw new ArgumentException("The FARX file exceeds 4 MiB.");

            var settings = new XmlReaderSettings
            {
                Async = false,
                CloseInput = false,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true,
                MaxCharactersInDocument = MaximumFileBytes,
                MaxCharactersFromEntities = MaximumFileBytes,
            };

            using var bounded = new BoundedReadStream(input, MaximumFileBytes, cancellationToken);
            using XmlReader reader = XmlReader.Create(bounded, settings);
            cancellationToken.ThrowIfCancellationRequested();
            reader.MoveToContent();
            if (reader.NodeType != XmlNodeType.Element || reader.Name != "AutoResponder" || reader.Depth != 0)
                throw new ArgumentException("The FARX root element is invalid.");
            string fiddlerVersion = Attribute(reader, "FiddlerVersion", 256);
            if (reader.IsEmptyElement)
                throw new ArgumentException("The FARX state is missing.");
            reader.ReadStartElement("AutoResponder");
            reader.MoveToContent();
            if (reader.NodeType != XmlNodeType.Element || reader.Name != "State" || reader.Depth != 1)
                throw new ArgumentException("The FARX state is missing.");

            bool sourceEnabled = BooleanAttribute(reader, "Enabled", defaultValue: false);
            bool acceptAllConnects = BooleanAttribute(reader, "AcceptAllConnects", defaultValue: false);
            bool fallthrough = BooleanAttribute(reader, "Fallthrough", defaultValue: true);
            bool useLatency = BooleanAttribute(reader, "UseLatency", defaultValue: true);
            var rules = new List<AutoResponderRule>();
            var sourceEntries = new List<AutoResponderFarxSourceEntry>();
            var reports = new List<AutoResponderFarxEntryReport>();
            if (reader.IsEmptyElement)
            {
                reader.ReadStartElement("State");
            }
            else
            {
                reader.ReadStartElement("State");
                while (reader.MoveToContent() == XmlNodeType.Element)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (reader.Name != "ResponseRule" || reader.Depth != 2 || !reader.IsEmptyElement ||
                        sourceEntries.Count == AutoResponderRules.MaximumRules)
                        throw new ArgumentException("The FARX response rules are invalid.");
                    Source source = ReadSource(reader, sourceEntries.Count);
                    string noteCode = source.Match == source.Match.Trim()
                        ? null
                        : "farx.note.match-trimmed";
                    Converted converted = Convert(source, useLatency);
                    AutoResponderRule rule = converted.Rule;
                    if (rule != null) rules.Add(rule);
                    var sourceEntry = new AutoResponderFarxSourceEntry(
                        source.Index, converted.Disposition, converted.ReasonCode, rule?.Id,
                        rule == null ? null : AutoResponderFarxPreservation.Fingerprint(rule),
                        source.Match, source.Action, source.Comment, source.Enabled, source.Latency,
                        source.Headers, source.Body, noteCode);
                    sourceEntries.Add(sourceEntry);
                    reports.Add(new(source.Index, converted.Disposition, converted.ReasonCode, noteCode));
                    reader.ReadStartElement("ResponseRule");
                }
                if (reader.NodeType != XmlNodeType.EndElement || reader.Name != "State" || reader.Depth != 1)
                    throw new ArgumentException("The FARX state is invalid.");
                reader.ReadEndElement();
            }
            reader.MoveToContent();
            if (reader.NodeType != XmlNodeType.EndElement || reader.Name != "AutoResponder" || reader.Depth != 0)
                throw new ArgumentException("The FARX document has unexpected content.");
            reader.ReadEndElement();
            if (reader.ReadState != ReadState.EndOfFile && reader.MoveToContent() != XmlNodeType.None)
                throw new ArgumentException("The FARX document has trailing content.");

            var preservation = new AutoResponderFarxPreservation(
                sourceEnabled, acceptAllConnects, fallthrough, useLatency, fiddlerVersion, sourceEntries);
            var set = new AutoResponderRuleSet(rules.ToArray(), localNotFound: !fallthrough, farx: preservation);
            return new(set, reports.AsReadOnly());
        }

        private static Source ReadSource(XmlReader reader, int index)
        {
            string match = RequiredAttribute(reader, "Match", 4096);
            string action = RequiredAttribute(reader, "Action", 4096);
            string comment = Attribute(reader, "Comment", 16384);
            string enabled = Attribute(reader, "Enabled", 16);
            string latency = Attribute(reader, "Latency", 16);
            string headers = Attribute(reader, "Headers", 128 * 1024);
            string body = Attribute(reader, "Body", 2 * 1024 * 1024);
            if (enabled != null && !bool.TryParse(enabled.Trim(), out _))
                throw new ArgumentException("A FARX rule has an invalid enabled state.");
            return new(index, match, action, comment, enabled, latency, headers, body);
        }

        private static Converted Convert(Source source, bool useLatency)
        {
            try
            {
                if (source.Headers != null)
                {
                    _ = DecodeBase64(source.Headers, MaximumHeaderBytes);
                    _ = DecodeBase64(source.Body ?? string.Empty, MaximumBodyBytes);
                }
                else if (source.Body != null)
                {
                    _ = DecodeBase64(source.Body, MaximumBodyBytes);
                    return Unsupported("farx.unsupported.response-metadata");
                }
            }
            catch (FormatException)
            {
                throw new ArgumentException("A FARX embedded response is not valid Base64.");
            }
            string matchText = source.Match.Trim();
            if (matchText.Contains('\r') || matchText.Contains('\n'))
                return Unsupported("farx.unsupported.match");
            bool sourceEnabled = AutoResponderFarxPreservation.EffectiveEnabled(source.Enabled);
            int delay = 0;
            bool ignoredLatency = source.Latency != null && !useLatency;
            if (source.Latency != null)
            {
                if (!int.TryParse(source.Latency.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int storedDelay) ||
                    storedDelay is < 0 or > 300000)
                    return Unsupported("farx.unsupported.latency");
                if (useLatency) delay = storedDelay;
            }

            if (!TryMatch(matchText, out Match match, out string matchReason))
                return Unsupported(matchReason);

            if (source.Headers != null)
            {
                if (!TryEmbedded(source, match, delay, sourceEnabled, out AutoResponderRule embedded, out string reason))
                    return Unsupported(reason);
                return AnnotateLatency(new(embedded, AutoResponderFarxDisposition.Converted,
                    "farx.converted.embedded-response"), ignoredLatency);
            }

            string rawAction = source.Action;
            bool actionHasLineBreak = rawAction.Contains('\r') || rawAction.Contains('\n');
            string action = rawAction.Trim();
            if (actionHasLineBreak && action.StartsWith("*redir:", StringComparison.OrdinalIgnoreCase))
                return Unsupported("farx.unsupported.redirect");
            if (action.Contains('$'))
                return Unsupported("farx.unsupported.action-substitution");
            if (action.Equals("*drop", StringComparison.OrdinalIgnoreCase))
                return AnnotateLatency(
                    Rule(match, 0, null, null, delay, false, sourceEnabled, AutoResponderAction.Drop,
                        AutoResponderFarxDisposition.Converted, "farx.converted.drop"), ignoredLatency);
            if (action.Equals("*reset", StringComparison.OrdinalIgnoreCase))
                return AnnotateLatency(
                    Rule(match, 0, null, null, delay, false, sourceEnabled, AutoResponderAction.Reset,
                        AutoResponderFarxDisposition.Converted, "farx.converted.reset"), ignoredLatency);
            if (action.StartsWith("*redir:", StringComparison.OrdinalIgnoreCase) && action.Length > 7)
            {
                string target = action[7..];
                if (target.Contains('\r') || target.Contains('\n'))
                    return Unsupported("farx.unsupported.redirect");
                return Rule(match, 302, "Location: " + target, string.Empty, delay, false, enabled: false,
                    AutoResponderAction.Respond, AutoResponderFarxDisposition.Approximated, "farx.approximated.redirect");
            }
            if (action.Length == 4 && action[0] == '*' &&
                int.TryParse(action.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int status) &&
                status is >= 200 and <= 599)
            {
                return Rule(match, status, string.Empty, string.Empty, delay, false, enabled: false,
                    AutoResponderAction.Respond, AutoResponderFarxDisposition.Approximated, "farx.approximated.status");
            }
            if (action.StartsWith("*bpu", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("*bpafter", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("*delay", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("*header", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("*flag", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("*CORSPreflightAllow", StringComparison.OrdinalIgnoreCase) ||
                action.Equals("*exit", StringComparison.OrdinalIgnoreCase))
                return Unsupported("farx.unsupported.nonfinal-action");
            if (action.StartsWith('*'))
                return Unsupported("farx.unsupported.action");
            if (Uri.TryCreate(action, UriKind.Absolute, out Uri actionUri) &&
                (actionUri.Scheme == Uri.UriSchemeHttp || actionUri.Scheme == Uri.UriSchemeHttps))
                return Unsupported("farx.unsupported.url-action");
            return Unsupported("farx.unsupported.file-action");
        }

        private static bool TryEmbedded(
            Source source, Match match, int delay, bool enabled, out AutoResponderRule rule, out string reason)
        {
            rule = null;
            reason = null;
            byte[] headerBytes;
            byte[] body;
            try
            {
                headerBytes = DecodeBase64(source.Headers, MaximumHeaderBytes);
                body = DecodeBase64(source.Body ?? string.Empty, MaximumBodyBytes);
            }
            catch (FormatException)
            {
                throw new ArgumentException("A FARX embedded response is not valid Base64.");
            }
            if (headerBytes.Any(value => value > 127))
            {
                reason = "farx.unsupported.response-headers";
                return false;
            }
            string block = Encoding.ASCII.GetString(headerBytes);
            string[] lines = block.Replace("\r\n", "\n").Split('\n');
            if (lines.Length == 0 || lines.Length > 260 || lines.Any(line => line.Contains('\r')))
            {
                reason = "farx.unsupported.response-headers";
                return false;
            }
            string[] statusParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (statusParts.Length < 2 || statusParts[0] is not ("HTTP/1.0" or "HTTP/1.1" or "HTTP/2" or "HTTP/2.0") ||
                !int.TryParse(statusParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int status) ||
                status is < 200 or > 599)
            {
                reason = "farx.unsupported.response-status";
                return false;
            }
            if ((status == 204 || status == 205 || status == 304) && body.Length != 0)
            {
                reason = "farx.unsupported.bodyless-response";
                return false;
            }

            var parsed = new List<KeyValuePair<string, string>>();
            var connection = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long? representationLength = null;
            bool sawContentLength = false;
            bool ended = false;
            for (int index = 1; index < lines.Length; index++)
            {
                string line = lines[index];
                if (line.Length == 0)
                {
                    ended = true;
                    continue;
                }
                if (ended || line[0] is ' ' or '\t')
                {
                    reason = "farx.unsupported.response-headers";
                    return false;
                }
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    reason = "farx.unsupported.response-headers";
                    return false;
                }
                string name = line[..colon];
                string value = line[(colon + 1)..].Trim(' ', '\t');
                if (!name.All(RequestReplayDraft.IsTokenCharacter) ||
                    !RequestReplayDraft.IsSendableHeaderValue(value))
                {
                    reason = "farx.unsupported.response-headers";
                    return false;
                }
                if (name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) &&
                    !value.Equals("identity", StringComparison.OrdinalIgnoreCase))
                {
                    reason = "farx.unsupported.content-encoding";
                    return false;
                }
                if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    string[] codings = value.Split(',');
                    if (codings.Length == 0 || codings.Any(coding =>
                    {
                        string token = coding.Trim();
                        return token.Length == 0 || !token.All(RequestReplayDraft.IsTokenCharacter) ||
                            !token.Equals("identity", StringComparison.OrdinalIgnoreCase);
                    }))
                    {
                        reason = "farx.unsupported.transfer-encoding";
                        return false;
                    }
                }
                if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string token in value.Split(',').Select(item => item.Trim())
                        .Where(token => token.Length != 0))
                        connection.Add(token);
                }
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (sawContentLength)
                    {
                        reason = "farx.unsupported.response-headers";
                        return false;
                    }
                    sawContentLength = true;
                    if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long length) &&
                        length >= 0)
                        representationLength = length;
                }
                parsed.Add(new(name, value));
            }
            if (!ended)
            {
                reason = "farx.unsupported.response-headers";
                return false;
            }
            if (representationLength > 0 && body.Length == 0 &&
                (match.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) || status == 304))
            {
                reason = "farx.unsupported.head-representation-length";
                return false;
            }

            var headers = new StringBuilder();
            foreach (var header in parsed.Where(header =>
                !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                !ProxyHeaderUtilities.IsHopByHopHeader(header.Key) &&
                !connection.Contains(header.Key)))
                headers.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
            try
            {
                rule = NewRule(match, status, headers.ToString(), System.Convert.ToBase64String(body), delay,
                    bodyIsBase64: true, enabled: enabled, action: AutoResponderAction.Respond);
                return true;
            }
            catch (ArgumentException)
            {
                reason = "farx.unsupported.embedded-response";
                return false;
            }
        }

        private static byte[] DecodeBase64(string text, int maximumBytes)
        {
            int characters = text.Count(character => !char.IsWhiteSpace(character));
            if (characters > ((maximumBytes + 2) / 3) * 4)
                throw new FormatException();
            byte[] bytes = System.Convert.FromBase64String(text);
            if (bytes.Length > maximumBytes) throw new FormatException();
            return bytes;
        }

        private static bool TryMatch(string text, out Match match, out string reason)
        {
            match = default;
            reason = null;
            string remaining = text;
            string method = "*";
            if (remaining.StartsWith("METHOD:", StringComparison.OrdinalIgnoreCase))
            {
                int separator = remaining.IndexOf(' ');
                if (separator <= 7)
                {
                    reason = "farx.unsupported.method-match";
                    return false;
                }
                method = remaining[7..separator];
                remaining = remaining[(separator + 1)..].TrimStart();
            }
            if (remaining.StartsWith("NOT:", StringComparison.OrdinalIgnoreCase))
            {
                match = new(remaining[4..], method, AutoResponderMatchMode.Not,
                    AutoResponderMatchComparison.OrdinalIgnoreCase);
                return CanCreate(match, out reason);
            }
            remaining = remaining.Trim();
            if (remaining.Length == 0)
            {
                reason = "farx.unsupported.match";
                return false;
            }
            if (LooksEncoded(remaining))
            {
                reason = "farx.unsupported.encoded-rule";
                return false;
            }
            if (remaining == "*")
            {
                match = new("^https?://", method, AutoResponderMatchMode.Regex, AutoResponderMatchComparison.Native);
                return CanCreate(match, out reason);
            }
            if (remaining.StartsWith("EXACT:", StringComparison.OrdinalIgnoreCase))
            {
                string literal = remaining[6..];
                match = new(literal, method, AutoResponderMatchMode.Exact, AutoResponderMatchComparison.Ordinal);
                if (!CanCreate(match, out reason)) return false;
                if (Uri.TryCreate(literal, UriKind.Absolute, out Uri normalized) &&
                    normalized.AbsoluteUri != literal)
                {
                    reason = "farx.unsupported.exact-normalization";
                    return false;
                }
                return true;
            }
            if (remaining.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            {
                match = new(remaining[6..], method, AutoResponderMatchMode.Regex,
                    AutoResponderMatchComparison.Native);
                if (!CanCreate(match, out reason))
                {
                    reason = "farx.unsupported.regex";
                    return false;
                }
                return true;
            }
            match = new(remaining, method, AutoResponderMatchMode.Contains,
                AutoResponderMatchComparison.OrdinalIgnoreCase);
            return CanCreate(match, out reason);
        }

        private static bool CanCreate(Match match, out string reason)
        {
            try
            {
                _ = NewRule(match, 200, string.Empty, string.Empty, 0, false, false,
                    AutoResponderAction.Respond);
                reason = null;
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
            {
                reason = "farx.unsupported.match";
                return false;
            }
        }

        private static bool LooksEncoded(string match)
        {
            string trimmed = match.TrimStart();
            return trimmed.StartsWith('{') || trimmed.StartsWith('[');
        }

        private static Converted Rule(
            Match match, int status, string headers, string body, int delay, bool bodyIsBase64, bool enabled,
            AutoResponderAction action, AutoResponderFarxDisposition disposition, string reason)
        {
            try
            {
                return new(NewRule(match, status, headers, body, delay, bodyIsBase64, enabled, action),
                    disposition, reason);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
            {
                return Unsupported("farx.unsupported.rule");
            }
        }

        private static AutoResponderRule NewRule(
            Match match, int status, string headers, string body, int delay, bool bodyIsBase64, bool enabled,
            AutoResponderAction action) =>
            new(match.Pattern, match.Method, status, headers, body, delay, bodyIsBase64,
                match.Mode, enabled, action: action, matchComparison: match.Comparison);

        private static Converted Unsupported(string reason) =>
            new(null, AutoResponderFarxDisposition.Unsupported, reason);

        private static Converted AnnotateLatency(Converted converted, bool ignoredLatency) =>
            ignoredLatency && converted.Rule != null
                ? converted with { ReasonCode = "farx.converted.latency-not-applied" }
                : converted;

        private static string RequiredAttribute(XmlReader reader, string name, int maximum)
        {
            string value = Attribute(reader, name, maximum);
            return value ?? throw new ArgumentException($"A FARX rule is missing {name}.");
        }

        private static string Attribute(XmlReader reader, string name, int maximum)
        {
            string value = reader.GetAttribute(name);
            if (value?.Length > maximum || value?.Contains('\0') == true)
                throw new ArgumentException($"A FARX {name} value exceeds its limit.");
            return value;
        }

        private static bool BooleanAttribute(XmlReader reader, string name, bool defaultValue)
        {
            string value = Attribute(reader, name, 16);
            if (value == null) return defaultValue;
            if (bool.TryParse(value.Trim(), out bool result)) return result;
            throw new ArgumentException($"The FARX {name} value is invalid.");
        }

        private sealed record Source(
            int Index, string Match, string Action, string Comment, string Enabled, string Latency,
            string Headers, string Body);

        private sealed record Match(
            string Pattern,
            string Method,
            AutoResponderMatchMode Mode,
            AutoResponderMatchComparison Comparison);

        private sealed record Converted(
            AutoResponderRule Rule, AutoResponderFarxDisposition Disposition, string ReasonCode);

        private sealed class BoundedReadStream(
            Stream inner, long maximumBytes, CancellationToken cancellationToken) : Stream
        {
            private long _read;
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _read; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int allowed = checked((int)Math.Min(count, maximumBytes + 1 - _read));
                if (allowed <= 0) throw new ArgumentException("The FARX file exceeds 4 MiB.");
                int read = inner.Read(buffer, offset, allowed);
                _read += read;
                if (_read > maximumBytes) throw new ArgumentException("The FARX file exceeds 4 MiB.");
                return read;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    internal static class AutoResponderFarxWriter
    {
        private const int MaximumFileBytes = 4 * 1024 * 1024;

        internal static AutoResponderFarxExportResult Plan(
            AutoResponderRuleSet rules, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(rules);
            var reports = new List<AutoResponderFarxEntryReport>();
            var emitted = new List<Emission>();
            var tracked = new HashSet<Guid>();
            AutoResponderFarxPreservation preservation = rules.Farx;
            var currentIds = rules.Rules.Select(rule => rule.Id).ToHashSet();
            bool useLatency = rules.Rules.Any(rule => rule.DelayMilliseconds > 0) ||
                preservation is { UseLatency: true } && preservation.Entries.Any(entry =>
                    entry.Latency != null &&
                    (entry.RuleId is not Guid ruleId || currentIds.Contains(ruleId)));
            if (preservation != null)
            {
                AutoResponderFarxSourceEntry[] sourceEntries =
                    preservation.Entries.OrderBy(entry => entry.OriginalIndex).ToArray();
                var sourceById = sourceEntries.Where(entry => entry.RuleId.HasValue)
                    .ToDictionary(entry => entry.RuleId.GetValueOrDefault());
                var orderedRules = new Queue<AutoResponderRule>(
                    rules.Rules.Where(rule => sourceById.ContainsKey(rule.Id)));
                foreach (AutoResponderFarxSourceEntry slot in sourceEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (slot.Disposition == AutoResponderFarxDisposition.Unsupported)
                    {
                        emitted.Add(new(slot, null, opaque: true));
                        string reason = slot.Latency != null && !preservation.UseLatency && useLatency
                            ? "farx.export.inactive-latency-lost"
                            : slot.ReasonCode;
                        reports.Add(new(slot.OriginalIndex, slot.Disposition, reason, slot.NoteCode));
                        continue;
                    }
                    if (slot.RuleId is not Guid slotId || !currentIds.Contains(slotId))
                        continue;
                    AutoResponderRule rule = orderedRules.Dequeue();
                    AutoResponderFarxSourceEntry source = sourceById[rule.Id];
                    Guid id = rule.Id;
                    tracked.Add(id);
                    string matchRefusal = ExecutableMatchRefusal(rule);
                    if (matchRefusal != null)
                    {
                        Generated refused = Unsupported(source.OriginalIndex, matchRefusal, source.NoteCode);
                        emitted.Add(new(refused, rule));
                        reports.Add(refused.Report);
                        continue;
                    }
                    bool unchanged = string.Equals(source.Fingerprint,
                        AutoResponderFarxPreservation.Fingerprint(rule), StringComparison.OrdinalIgnoreCase);
                    bool inactiveLatencyConflict =
                        source.Latency != null && !preservation.UseLatency && useLatency;
                    if (unchanged && !inactiveLatencyConflict)
                    {
                        emitted.Add(new(source, rule, opaque: false));
                        reports.Add(new(source.OriginalIndex, source.Disposition, source.ReasonCode, source.NoteCode));
                    }
                    else
                    {
                        Generated generated = Generate(
                            rule, source.OriginalIndex, source, preservation.UseLatency, useLatency);
                        emitted.Add(new(generated, rule));
                        reports.Add(generated.Report);
                    }
                }
            }

            var usedIndexes = reports.Select(report => report.OriginalIndex).ToHashSet();
            int nextIndex = 0;
            foreach (AutoResponderRule rule in rules.Rules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tracked.Contains(rule.Id)) continue;
                while (usedIndexes.Contains(nextIndex)) nextIndex++;
                Generated generated = Generate(rule, nextIndex++);
                emitted.Add(new(generated, rule));
                reports.Add(generated.Report);
            }

            bool canPublish = emitted.All(item => item.Generated?.CanPublish != false);
            if (!canPublish)
                return new(null, reports.AsReadOnly(), false, "farx.not-equivalent");

            byte[] content;
            try
            {
                using var output = new BoundedWriteStream(MaximumFileBytes);
                var settings = new XmlWriterSettings
                {
                    Encoding = new UTF8Encoding(false),
                    Indent = true,
                    IndentChars = "  ",
                    NewLineChars = "\r\n",
                    OmitXmlDeclaration = false,
                    CloseOutput = false,
                };
                using (XmlWriter writer = XmlWriter.Create(output, settings))
                {
                    writer.WriteStartDocument();
                    writer.WriteStartElement("AutoResponder");
                    writer.WriteAttributeString("LastSave", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    writer.WriteAttributeString("FiddlerVersion",
                        string.IsNullOrEmpty(preservation?.FiddlerVersion) ? "6.0.0.0" : preservation.FiddlerVersion);
                    writer.WriteStartElement("State");
                    writer.WriteAttributeString("Enabled", "false");
                    writer.WriteAttributeString("AcceptAllConnects", "false");
                    writer.WriteAttributeString("Fallthrough", rules.LocalNotFound ? "false" : "true");
                    writer.WriteAttributeString("UseLatency", useLatency ? "true" : "false");
                    foreach (Emission item in emitted)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Write(writer, item, useLatency, preservation?.UseLatency ?? false);
                    }
                    writer.WriteEndElement();
                    writer.WriteEndElement();
                    writer.WriteEndDocument();
                }
                content = output.ToArray();
            }
            catch (OutputLimitException)
            {
                return new(null, reports.AsReadOnly(), false, "farx.output-limit");
            }
            return new(content, reports.AsReadOnly(), true);
        }

        private static void Write(XmlWriter writer, Emission emission, bool useLatency, bool sourceUsedLatency)
        {
            writer.WriteStartElement("ResponseRule");
            if (emission.Source != null)
            {
                AutoResponderFarxSourceEntry source = emission.Source;
                writer.WriteAttributeString("Match", source.Match);
                writer.WriteAttributeString("Action", source.Action);
                if (source.Latency != null && (!useLatency || sourceUsedLatency))
                    writer.WriteAttributeString("Latency", source.Latency);
                if (source.Comment != null) writer.WriteAttributeString("Comment", source.Comment);
                writer.WriteAttributeString("Enabled",
                    emission.Opaque || !emission.Rule.Enabled ? "false" : "true");
                if (source.Headers != null) writer.WriteAttributeString("Headers", source.Headers);
                if (source.Body != null) writer.WriteAttributeString("Body", source.Body);
            }
            else
            {
                Generated generated = emission.Generated;
                writer.WriteAttributeString("Match", generated.Match);
                writer.WriteAttributeString("Action", generated.Action);
                if (generated.Latency != null) writer.WriteAttributeString("Latency", generated.Latency);
                if (generated.Comment != null) writer.WriteAttributeString("Comment", generated.Comment);
                writer.WriteAttributeString("Enabled", emission.Rule.Enabled ? "true" : "false");
                if (generated.Headers != null) writer.WriteAttributeString("Headers", generated.Headers);
                if (generated.Body != null) writer.WriteAttributeString("Body", generated.Body);
            }
            writer.WriteEndElement();
        }

        private static Generated Generate(
            AutoResponderRule rule, int index, AutoResponderFarxSourceEntry source = null,
            bool sourceUsedLatency = false, bool outputUsesLatency = false)
        {
            Generated Refuse(string refusal) => Unsupported(index, refusal, source?.NoteCode);
            string match;
            string reason = "farx.export.converted";
            bool approximated = false;
            string matchRefusal = ExecutableMatchRefusal(rule);
            if (matchRefusal != null) return Refuse(matchRefusal);
            if (SourceWasWildcard(source, rule))
            {
                match = "*";
            }
            else
            {
                switch (rule.MatchMode)
                {
                    case AutoResponderMatchMode.Exact when
                        rule.MatchComparison is AutoResponderMatchComparison.Native or AutoResponderMatchComparison.Ordinal:
                        match = "EXACT:" + rule.Pattern;
                        if (rule.MatchComparison == AutoResponderMatchComparison.Native)
                        {
                            reason = "farx.export.exact-canonicalization";
                            approximated = true;
                        }
                        break;
                    case AutoResponderMatchMode.Contains when
                        rule.MatchComparison == AutoResponderMatchComparison.OrdinalIgnoreCase &&
                        !ReservedMatch(rule.Pattern.Trim()):
                        match = rule.Pattern;
                        break;
                    case AutoResponderMatchMode.Not when
                        rule.MatchComparison == AutoResponderMatchComparison.OrdinalIgnoreCase:
                        match = "NOT:" + rule.Pattern;
                        break;
                    case AutoResponderMatchMode.Regex when rule.MatchComparison == AutoResponderMatchComparison.Native:
                        match = "regex:" + rule.Pattern;
                        break;
                    case AutoResponderMatchMode.LegacyGlob when rule.MatchComparison == AutoResponderMatchComparison.Native:
                        string regex = AutoResponderMatcher.CompileLegacyGlobRegex(rule.Pattern);
                        if (regex.Length > 512)
                            return Refuse("farx.export.glob-not-equivalent");
                        try
                        {
                            _ = new AutoResponderMatcher(
                                regex, rule.Method, AutoResponderMatchMode.Regex,
                                AutoResponderMatchComparison.Native);
                        }
                        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                        {
                            return Refuse("farx.export.glob-not-equivalent");
                        }
                        match = "regex:" + regex;
                        reason = "farx.export.glob-regex";
                        break;
                    default:
                        return Refuse(rule.MatchMode == AutoResponderMatchMode.Not
                            ? "farx.export.case-sensitive-negative"
                            : "farx.export.match-not-equivalent");
                }
            }
            if (rule.Method != "*") match = "METHOD:" + rule.Method + " " + match;
            if (!AutoResponderFarxPreservation.ValidXml(match))
                return Refuse("farx.export.xml-character");

            string action;
            string comment = source?.Comment;
            string latency = rule.DelayMilliseconds > 0
                ? rule.DelayMilliseconds.ToString(CultureInfo.InvariantCulture)
                : null;
            string headers = null;
            string body = null;
            if (rule.Action == AutoResponderAction.Drop)
            {
                action = "*drop";
            }
            else if (rule.Action == AutoResponderAction.Reset)
            {
                action = "*reset";
            }
            else
            {
                action = source?.Headers != null ? source.Action : "XMAT embedded response";
                string responseHeaders = BuildResponseHeaders(rule);
                headers = System.Convert.ToBase64String(Encoding.ASCII.GetBytes(responseHeaders));
                byte[] bodyBytes;
                try
                {
                    bodyBytes = rule.BodyIsBase64
                        ? System.Convert.FromBase64String(rule.BodyText)
                        : new UTF8Encoding(false, true).GetBytes(rule.BodyText);
                }
                catch (Exception exception) when (exception is FormatException or EncoderFallbackException)
                {
                    return Refuse("farx.export.response-invalid");
                }
                if (bodyBytes.Length != 0) body = System.Convert.ToBase64String(bodyBytes);
            }
            if (source?.Latency != null && !sourceUsedLatency && rule.DelayMilliseconds == 0)
            {
                if (outputUsesLatency)
                {
                    approximated = true;
                    reason = "farx.export.inactive-latency-lost";
                }
                else
                {
                    latency = source.Latency;
                }
            }

            AutoResponderFarxDisposition disposition = approximated
                ? AutoResponderFarxDisposition.Approximated
                : AutoResponderFarxDisposition.Converted;
            return new(match, action, comment, latency, headers, body,
                new(index, disposition, reason, source?.NoteCode), true);
        }

        private static string ExecutableMatchRefusal(AutoResponderRule rule)
        {
            if ((rule.MatchMode is AutoResponderMatchMode.Contains or AutoResponderMatchMode.Exact) &&
                rule.Pattern != rule.Pattern.Trim())
                return "farx.export.match-not-equivalent";
            if (rule.MatchMode == AutoResponderMatchMode.Not &&
                rule.MatchComparison == AutoResponderMatchComparison.OrdinalIgnoreCase &&
                rule.Pattern != rule.Pattern.TrimEnd())
                return "farx.export.match-not-equivalent";
            if (rule.MatchMode == AutoResponderMatchMode.Exact &&
                rule.MatchComparison == AutoResponderMatchComparison.Ordinal &&
                (!Uri.TryCreate(rule.Pattern, UriKind.Absolute, out Uri exact) ||
                 !string.Equals(exact.AbsoluteUri, rule.Pattern, StringComparison.Ordinal)))
                return "farx.export.match-not-equivalent";
            return null;
        }

        private static bool SourceWasWildcard(AutoResponderFarxSourceEntry source, AutoResponderRule rule)
        {
            if (source == null || rule.MatchMode != AutoResponderMatchMode.Regex ||
                rule.MatchComparison != AutoResponderMatchComparison.Native || rule.Pattern != "^https?://")
                return false;
            string match = source.Match.Trim();
            string method = "*";
            if (match.StartsWith("METHOD:", StringComparison.OrdinalIgnoreCase))
            {
                int separator = match.IndexOf(' ');
                if (separator <= 7) return false;
                method = match[7..separator];
                match = match[(separator + 1)..].TrimStart();
            }
            return match == "*" && method.Equals(rule.Method, StringComparison.OrdinalIgnoreCase);
        }

        private static string BuildResponseHeaders(AutoResponderRule rule)
        {
            var text = new StringBuilder();
            text.Append("HTTP/1.1 ").Append(rule.Status.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(rule.Status)).Append("\r\n");
            foreach (string line in rule.HeadersText.Replace("\r\n", "\n").Split('\n')
                .Where(line => line.Length != 0))
                text.Append(line).Append("\r\n");
            int length = rule.BodyIsBase64
                ? System.Convert.FromBase64String(rule.BodyText).Length
                : Encoding.UTF8.GetByteCount(rule.BodyText);
            if (rule.Status != 204 && rule.Status != 304)
                text.Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            text.Append("\r\n");
            return text.ToString();
        }

        private static bool ReservedMatch(string pattern)
        {
            string trimmed = pattern.Trim();
            return trimmed == "*" ||
                trimmed.StartsWith("NOT:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("EXACT:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("METHOD:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("regex:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith('{') || trimmed.StartsWith('[');
        }

        private static Generated Unsupported(int index, string reason, string noteCode = null) =>
            new(null, null, null, null, null, null,
                new(index, AutoResponderFarxDisposition.Unsupported, reason, noteCode), false);

        private sealed record Generated(
            string Match,
            string Action,
            string Comment,
            string Latency,
            string Headers,
            string Body,
            AutoResponderFarxEntryReport Report,
            bool CanPublish);

        private sealed class Emission
        {
            internal Emission(AutoResponderFarxSourceEntry source, AutoResponderRule rule, bool opaque)
            {
                Source = source;
                Rule = rule;
                Opaque = opaque;
            }

            internal Emission(Generated generated, AutoResponderRule rule)
            {
                Generated = generated;
                Rule = rule;
            }

            internal AutoResponderFarxSourceEntry Source { get; }
            internal Generated Generated { get; }
            internal AutoResponderRule Rule { get; }
            internal bool Opaque { get; }
        }

        private sealed class OutputLimitException : Exception { }

        private sealed class BoundedWriteStream(int maximumBytes) : Stream
        {
            private readonly MemoryStream _inner = new();
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
            public override void Flush() => _inner.Flush();
            public override void Write(byte[] buffer, int offset, int count)
            {
                if (_inner.Length + count > maximumBytes) throw new OutputLimitException();
                _inner.Write(buffer, offset, count);
            }
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (_inner.Length + buffer.Length > maximumBytes) throw new OutputLimitException();
                _inner.Write(buffer);
            }
            internal byte[] ToArray() => _inner.ToArray();
            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    internal static class AutoResponderFarxFileReader
    {
        internal static OperationResult<AutoResponderFarxImportResult> Read(
            string path, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Failure(OperationOutcome.InvalidInput, "autoresponder.farx.options-invalid",
                    "FARX options are invalid.");
            try
            {
                AutoResponderFarxImportResult result = AutoResponderLocalInput.Read(path,
                    stream => AutoResponderFarxReader.Read(stream, cancellationToken), cancellationToken);
                return OperationResult<AutoResponderFarxImportResult>.Success(result);
            }
            catch (OperationCanceledException)
            {
                return Failure(OperationOutcome.Cancelled, "autoresponder.cancelled",
                    "AutoResponder conversion was cancelled.");
            }
            catch (Exception exception) when (exception is IOException or XmlException or ArgumentException or
                FormatException or UnauthorizedAccessException or NotSupportedException or
                System.Security.SecurityException)
            {
                return Failure(OperationOutcome.InvalidInput, "autoresponder.farx.invalid",
                    "The FARX file is invalid, unreadable or exceeds a conversion limit.");
            }
        }

        internal static AutoResponderFarxImportResult Read(
            Stream stream, CancellationToken cancellationToken) =>
            AutoResponderFarxReader.Read(stream, cancellationToken);

        private static OperationResult<AutoResponderFarxImportResult> Failure(
            OperationOutcome outcome, string code, string message) =>
            OperationResult<AutoResponderFarxImportResult>.Failure(
                outcome, new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
    }

    internal sealed class AutoResponderFarxOperation :
        IOperation<AutoResponderFarxRequest, AutoResponderFarxSummary>
    {
        internal static OperationResult<AutoResponderFarxImportResult> ImportFile(
            string path, CancellationToken cancellationToken) =>
            AutoResponderFarxFileReader.Read(path, cancellationToken);

        internal static AutoResponderFarxImportResult Import(
            Stream stream, CancellationToken cancellationToken) =>
            AutoResponderFarxFileReader.Read(stream, cancellationToken);

        internal static AutoResponderFarxExportResult Export(
            AutoResponderRuleSet rules, CancellationToken cancellationToken = default) =>
            AutoResponderFarxWriter.Plan(rules, cancellationToken);

        public Task<OperationResult<AutoResponderFarxSummary>> ExecuteAsync(
            AutoResponderFarxRequest request, OperationContext context, CancellationToken cancellationToken) =>
            Task.Run(() => Execute(request, cancellationToken), CancellationToken.None);

        private static OperationResult<AutoResponderFarxSummary> Execute(
            AutoResponderFarxRequest request, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (request == null || !Enum.IsDefined(request.Direction) || string.IsNullOrWhiteSpace(request.Input) ||
                    (request.Output != null) != request.IncludeSensitive ||
                    request.Output != null &&
                    !Path.GetExtension(request.Output).Equals(
                        request.Direction == AutoResponderFarxDirection.Import ? ".json" : ".farx",
                        StringComparison.OrdinalIgnoreCase))
                    return Invalid("autoresponder.farx.options-invalid", "FARX options are invalid.");

                IReadOnlyList<AutoResponderFarxEntryReport> reports;
                byte[] output;
                bool indeterminate;
                if (request.Direction == AutoResponderFarxDirection.Import)
                {
                    OperationResult<AutoResponderFarxImportResult> imported =
                        ImportFile(request.Input, token);
                    if (!imported.Succeeded)
                        return new(imported.Outcome, null, imported.Diagnostics);
                    reports = imported.Value.Entries;
                    indeterminate = imported.Value.Indeterminate;
                    string json = AutoResponderRules.Serialize(imported.Value.Rules);
                    if (json == null)
                        return Invalid("autoresponder.farx.output-limit", "The converted native rule file exceeds 4 MiB.");
                    output = Encoding.UTF8.GetBytes(json);
                }
                else
                {
                    OperationResult<AutoResponderRuleSet> loaded = AutoResponderRuleFileReader.Read(request.Input, token);
                    if (!loaded.Succeeded)
                        return new(loaded.Outcome, null, loaded.Diagnostics);
                    AutoResponderFarxExportResult exported = Export(loaded.Value, token);
                    reports = exported.Entries;
                    indeterminate = loaded.Value.HasEnabledUnresolved;
                    if (!exported.CanPublish)
                    {
                        if (request.Output == null && exported.FailureCode == "farx.not-equivalent")
                        {
                            output = null;
                        }
                        else
                        {
                            return exported.FailureCode == "farx.output-limit"
                                ? Invalid("autoresponder.farx.output-limit", "The FARX output would exceed 4 MiB.")
                                : Invalid("autoresponder.farx.not-equivalent",
                                    "At least one native rule cannot be represented in FARX without weakening its match.");
                        }
                    }
                    else
                    {
                        output = exported.Content;
                    }
                }

                token.ThrowIfCancellationRequested();
                bool published = false;
                if (request.Output != null)
                {
                    PrivateFilePublication publication = PrivateFilePublisher.Publish(
                        request.Output, stream => stream.Write(output), token);
                    switch (publication)
                    {
                        case PrivateFilePublication.Published:
                            published = true;
                            break;
                        case PrivateFilePublication.Exists:
                            return Failure(OperationOutcome.Conflict, "autoresponder.output.exists",
                                "The output already exists.");
                        case PrivateFilePublication.Cancelled:
                            return Cancelled();
                        case PrivateFilePublication.CleanupFailed:
                            return Failure(OperationOutcome.CleanupFailed, "autoresponder.output.cleanup",
                                "Private output cleanup failed.");
                        default:
                            return Failure(OperationOutcome.Failed, "autoresponder.output.failed",
                                "The private rule file could not be published.");
                    }
                }

                return OperationResult<AutoResponderFarxSummary>.Success(Summary(reports, indeterminate, published));
            }
            catch (OperationCanceledException)
            {
                return Cancelled();
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or FormatException or
                UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                return Invalid("autoresponder.farx.invalid",
                    "The rule file is invalid, unreadable or exceeds a conversion limit.");
            }
        }

        internal static AutoResponderFarxSummary Summary(
            IReadOnlyList<AutoResponderFarxEntryReport> entries, bool indeterminate, bool published)
        {
            var reasons = entries.Select(entry => entry.ReasonCode)
                .Concat(entries.Where(entry => entry.NoteCode != null).Select(entry => entry.NoteCode))
                .GroupBy(code => code, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            return new(entries.Count,
                entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Converted),
                entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Approximated),
                entries.Count(entry => entry.Disposition == AutoResponderFarxDisposition.Unsupported),
                indeterminate, reasons, published);
        }

        private static OperationResult<AutoResponderFarxSummary> Cancelled() =>
            Failure(OperationOutcome.Cancelled, "autoresponder.cancelled",
                "AutoResponder conversion was cancelled.");

        private static OperationResult<AutoResponderFarxSummary> Invalid(string code, string message) =>
            Failure(OperationOutcome.InvalidInput, code, message);

        private static OperationResult<AutoResponderFarxSummary> Failure(
            OperationOutcome outcome, string code, string message) =>
            OperationResult<AutoResponderFarxSummary>.Failure(
                outcome, new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
    }
}
