// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Specialized;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.WebServiceCapture.Models
{
    public enum AutoResponderScenario { Throttled, Unauthorized, Unavailable, Delayed }
    public enum AutoResponderMatchMode { LegacyGlob, Exact, Contains, Not, Regex }
    public enum AutoResponderAction { Respond, Drop, Reset }

    internal readonly record struct AutoResponderDecision(AutoResponderRule Rule, bool LocalMiss, int? MatchedRuleIndex = null)
    {
        internal bool Matched => Rule != null || LocalMiss;
        internal bool Respond => Rule?.Action == AutoResponderAction.Respond || LocalMiss;
        internal AutoResponderAction? Action => Rule?.Action;
        internal int? Status => Rule?.Action == AutoResponderAction.Respond ? Rule.Status : (LocalMiss ? 404 : null);
        internal ServerResponse CreateResponse(ClientRequest request)
        {
            if (Rule?.Action == AutoResponderAction.Respond) return Rule.CreateResponse(request);
            if (!LocalMiss) throw new InvalidOperationException("Passthrough has no local response.");
            var response = new ServerResponse
            {
                RequestNumber = request.RequestNumber, StreamId = request.StreamId, Version = request.Version,
                Status = "404", StatusDescription = "Not Found", BodyBytes = Array.Empty<byte>(),
                Intervention = ResponseIntervention.AutoResponderMiss,
            };
            response.ContentHeaders["Content-Length"] = "0";
            return response;
        }
    }

    internal sealed class AutoResponderMatcher
    {
        private readonly Regex _pattern;
        private readonly AutoResponderMatchMode _mode;

        internal string Pattern { get; }
        internal string Method { get; }

        internal AutoResponderMatcher(string pattern, string method, AutoResponderMatchMode mode = AutoResponderMatchMode.LegacyGlob)
        {
            ValidateArguments(pattern, method, mode);
            Pattern = pattern.Trim();
            Method = method;
            _mode = mode;
            if (mode == AutoResponderMatchMode.Contains || mode == AutoResponderMatchMode.Not) return;
            if (mode == AutoResponderMatchMode.Exact)
            {
                if (!Uri.TryCreate(Pattern, UriKind.Absolute, out Uri exactUrl) ||
                    (exactUrl.Scheme != Uri.UriSchemeHttp && exactUrl.Scheme != Uri.UriSchemeHttps) ||
                    string.IsNullOrEmpty(exactUrl.Host) || !string.IsNullOrEmpty(exactUrl.UserInfo) ||
                    !string.IsNullOrEmpty(exactUrl.Fragment))
                    throw new ArgumentException("Enter an absolute HTTP or HTTPS URL without user information or a fragment.", nameof(pattern));
                Pattern = exactUrl.AbsoluteUri;
                return;
            }
            if (mode == AutoResponderMatchMode.Regex)
            {
                try
                {
                    _pattern = new Regex(Pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    throw new ArgumentException("The regular expression is invalid or uses unsupported constructs.", nameof(pattern), ex);
                }
                return;
            }

            int authorityEnd = Pattern.IndexOfAny(new[] { '/', '?', '#' }, Pattern.IndexOf("://", StringComparison.Ordinal) + 3);
            string authority = authorityEnd < 0 ? Pattern : Pattern[..authorityEnd];
            string path = authorityEnd < 0 ? string.Empty : Pattern[authorityEnd..];
            if (path.StartsWith('?') || path.StartsWith('#')) path = "/" + path;
            if (!authority.Contains('*'))
            {
                if (!Uri.TryCreate(authority, UriKind.Absolute, out Uri origin) ||
                    string.IsNullOrEmpty(origin.Host) || !string.IsNullOrEmpty(origin.UserInfo) ||
                    !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment))
                    throw new ArgumentException("The URL pattern has an invalid authority.", nameof(pattern));
                authority = origin.GetLeftPart(UriPartial.Authority);
            }
            else
            {
                int portSeparator = authority.LastIndexOf(':');
                int schemeEnd = authority.IndexOf("://", StringComparison.Ordinal);
                if (portSeparator > schemeEnd + 2 &&
                    int.TryParse(authority.AsSpan(portSeparator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int port) &&
                    (port == 80 && authority.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     port == 443 && authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    authority = authority[..portSeparator];
            }
            if (path.Length == 0) path = "/";
            _pattern = new Regex("^(?i:" + Regex.Escape(authority).Replace("\\*", "[^/?#]*") + ")" +
                Regex.Escape(path).Replace("\\*", ".*") + "$",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }

        internal static void ValidateArguments(string pattern, string method, AutoResponderMatchMode mode = AutoResponderMatchMode.LegacyGlob)
        {
            int maximumPatternLength = mode == AutoResponderMatchMode.Regex ? 512 : 2048;
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > maximumPatternLength ||
                pattern.Contains('\r') || pattern.Contains('\n') ||
                mode == AutoResponderMatchMode.LegacyGlob &&
                (!pattern.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                 !pattern.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Enter a non-empty supported URL pattern within the length limit.", nameof(pattern));
            if (!Enum.IsDefined(mode))
                throw new ArgumentException("The match mode is not supported.", nameof(mode));
            if (string.IsNullOrWhiteSpace(method))
                throw new ArgumentException("Enter an HTTP method or *.", nameof(method));
            if (method != "*")
            {
                try { _ = new HttpMethod(method); }
                catch (FormatException ex) { throw new ArgumentException("Invalid HTTP method.", nameof(method), ex); }
            }
        }

        internal bool MatchesMethod(string method) =>
            Method == "*" || string.Equals(Method, method, StringComparison.OrdinalIgnoreCase);

        internal bool Matches(string method, Uri url, bool effectiveHttpTarget = false)
        {
            if (!MatchesMethod(method) ||
                !url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
                return false;
            string absoluteUrl = effectiveHttpTarget
                ? url.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped)
                : url.AbsoluteUri;
            return _mode switch
            {
                AutoResponderMatchMode.Exact => string.Equals(Pattern, absoluteUrl, StringComparison.Ordinal),
                AutoResponderMatchMode.Contains => absoluteUrl.Contains(Pattern, StringComparison.Ordinal),
                AutoResponderMatchMode.Not => !absoluteUrl.Contains(Pattern, StringComparison.Ordinal),
                _ => _pattern.IsMatch(absoluteUrl),
            };
        }
    }

    public sealed class AutoResponderRule
    {
        private readonly AutoResponderMatcher _matcher;
        private readonly byte[] _body;
        private readonly List<KeyValuePair<string, string>> _headers = new();

        public string Pattern { get; }
        public string Method { get; }
        public Guid Id { get; }
        public bool Enabled { get; }
        public AutoResponderMatchMode MatchMode { get; }
        public int Status { get; }
        public string HeadersText { get; }
        public string BodyText { get; }
        public bool BodyIsBase64 { get; }
        public int DelayMilliseconds { get; }
        public AutoResponderAction Action { get; }

        public AutoResponderRule(
            string pattern,
            string method,
            int status,
            string headers,
            string body,
            int delayMilliseconds,
            bool bodyIsBase64 = false,
            AutoResponderMatchMode matchMode = AutoResponderMatchMode.LegacyGlob,
            bool enabled = true,
            Guid? id = null,
            AutoResponderAction action = AutoResponderAction.Respond)
        {
            // Legacy validation order is observable.
            AutoResponderMatcher.ValidateArguments(pattern, method, matchMode);
            if (!Enum.IsDefined(action))
                throw new ArgumentException("The response action is not supported.", nameof(action));
            if (action == AutoResponderAction.Respond)
            {
                if (status < 200 || status > 599)
                    throw new ArgumentException("Status must be between 200 and 599.", nameof(status));
            }
            else if (status != 0 || !string.IsNullOrEmpty(headers) || !string.IsNullOrEmpty(body) || bodyIsBase64)
            {
                throw new ArgumentException("Drop and reset actions cannot include a response.", nameof(action));
            }
            if (delayMilliseconds < 0 || delayMilliseconds > 300000)
                throw new ArgumentException("Delay must be between 0 and 300000 milliseconds.", nameof(delayMilliseconds));
            Id = id ?? Guid.NewGuid();
            if (Id == Guid.Empty) throw new ArgumentException("Rule ID cannot be empty.", nameof(id));

            try
            {
                _body = bodyIsBase64 ? Convert.FromBase64String(body ?? string.Empty) : new UTF8Encoding(false, true).GetBytes(body ?? string.Empty);
            }
            catch (FormatException ex)
            {
                throw new ArgumentException("The response body is not valid Base64.", nameof(body), ex);
            }
            catch (EncoderFallbackException ex)
            {
                throw new ArgumentException("The response body contains invalid text.", nameof(body), ex);
            }
            if (_body.Length > 1024 * 1024)
                throw new ArgumentException("The response body must not exceed 1 MiB.", nameof(body));
            if (action == AutoResponderAction.Respond &&
                (status == 204 || status == 205 || status == 304) && _body.Length != 0)
                throw new ArgumentException("This status cannot have a response body.", nameof(body));

            if (action == AutoResponderAction.Respond)
            {
                using var validator = new HttpResponseMessage();
                validator.Content = new ByteArrayContent(Array.Empty<byte>());
                foreach (string line in (headers ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
                {
                    if (line.Length == 0) continue;
                    int colon = line.IndexOf(':');
                    if (colon <= 0 || line.Contains('\r'))
                        throw new ArgumentException("Each header must be a name and value on one line.", nameof(headers));
                    string name = line[..colon];
                    string value = line[(colon + 1)..].Trim();
                    foreach (char character in value)
                        if ((character < 32 && character != '\t') || character > 126)
                            throw new ArgumentException("Header values must contain only ASCII text and tabs.", nameof(headers));
                    if (ProxyHeaderUtilities.IsHopByHopHeader(name) ||
                        name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                        (!validator.Headers.TryAddWithoutValidation(name, value) &&
                         !validator.Content.Headers.TryAddWithoutValidation(name, value)))
                        throw new ArgumentException($"Header '{name}' is invalid or managed by the proxy.", nameof(headers));
                    _headers.Add(new(name, value));
                }
            }

            _matcher = new AutoResponderMatcher(pattern, method, matchMode);
            Pattern = _matcher.Pattern;
            Method = _matcher.Method;
            Enabled = enabled;
            MatchMode = matchMode;
            Status = status;
            HeadersText = headers ?? string.Empty;
            BodyText = body ?? string.Empty;
            BodyIsBase64 = bodyIsBase64;
            DelayMilliseconds = delayMilliseconds;
            Action = action;
        }

        internal bool Matches(string method, Uri url) => Enabled && _matcher.Matches(method, url);
        internal bool CouldMatchMethod(string method) => Enabled && (method == null || _matcher.MatchesMethod(method));

        internal static bool TryCreateFromCapturedResponse(
            ProxyConnectionModel capture, out AutoResponderRule rule, out bool hasTransferEncoding)
        {
            rule = null;
            hasTransferEncoding = false;
            if (capture == null || string.IsNullOrEmpty(capture.ResponseLineAndHeaders) ||
                capture.ResponseLineAndHeaders.Length > 64 * 1024 ||
                capture.Path is not { Length: > 0 and <= 2048 } ||
                capture.Method is not { Length: > 0 and <= 128 } || capture.Method == "*" ||
                !RequestReplayDraft.IsValidMethod(capture.Method) ||
                capture.CaptureTextSource?.Semantics != CaptureTextSemantics.Literal ||
                !capture.HasRecordedResponseTimestamp || capture.IsResponseStreaming ||
                capture.HeaderProvenance == HeaderProvenance.Uninspectable ||
                capture.ResponseBodyTruncatedAt != 0 || capture.ResponseBody == null ||
                capture.ResponseBody.Length > 1024 * 1024 ||
                !string.IsNullOrEmpty(capture.ResponseTrailers))
                return false;

            string[] lines = capture.ResponseLineAndHeaders.Replace("\r\n", "\n").Split('\n');
            if (lines.Length > 260 || lines.Any(line => line.Contains('\r'))) return false;
            string[] statusParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (statusParts.Length < 2 || statusParts[0] is not ("HTTP/1.0" or "HTTP/1.1" or "HTTP/2" or "HTTP/2.0" or "HTTP/3" or "HTTP/3.0") ||
                statusParts[1].Length != 3 ||
                !int.TryParse(statusParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int status) ||
                status < 200 || status > 599 ||
                !int.TryParse(capture.Status, NumberStyles.None, CultureInfo.InvariantCulture, out int recordedStatus) ||
                status != recordedStatus)
                return false;

            var connectionFields = new HeaderCollection();
            var headers = new StringBuilder();
            bool sawHeaderTerminator = false;
            bool sawLength = false;
            bool isHead = capture.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
            if (isHead && capture.ResponseBody.Length != 0) return false;
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0)
                {
                    sawHeaderTerminator = true;
                    continue;
                }
                if (sawHeaderTerminator || line.Contains('\r') || line[0] is ' ' or '\t')
                    return false;

                int colon = line.IndexOf(':');
                if (colon <= 0)
                    return false;
                string name = line[..colon];
                string value = line[(colon + 1)..].Trim(' ', '\t');
                if (!name.All(RequestReplayDraft.IsTokenCharacter) || !RequestReplayDraft.IsSendableHeaderValue(value) ||
                    name.Equals(RequestReplayDraft.ResponseBodyNotKeptHeader, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    // Never repair incomplete capture length or rewrite HEAD/304 representation length to zero.
                    if (sawLength || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long length) ||
                        length != capture.ResponseBody.Length) return false;
                    sawLength = true;
                }
                if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    hasTransferEncoding = true;
                    return false;
                }
                if (name.Equals("Trailer", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) connectionFields.Add(name, value);
            }

            ISet<string> connectionHeaders = ProxyHeaderUtilities.GetConnectionHeaderNames(connectionFields);
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0)
                    break;
                int colon = line.IndexOf(':');
                string name = line[..colon];
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                    ProxyHeaderUtilities.IsHopByHopHeader(name, connectionHeaders))
                    continue;
                headers.AppendLine(line);
            }

            try
            {
                string url = RequestReplayDraft.CaptureUrl(capture);
                if (url.Contains('#') || ReplayDestination.IsScopedIpv6(url) || !RequestReplayDraft.IsValidRequestFileUrl(url))
                    return false;
                rule = new AutoResponderRule(
                    url,
                    capture.Method,
                    status,
                    headers.ToString(),
                    Convert.ToBase64String(capture.ResponseBody),
                    delayMilliseconds: 0,
                    bodyIsBase64: true,
                    matchMode: AutoResponderMatchMode.Exact,
                    enabled: false);
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException or NotSupportedException)
            {
                return false;
            }
        }

        internal ServerResponse CreateResponse(ClientRequest request)
        {
            if (Action != AutoResponderAction.Respond)
                throw new InvalidOperationException("This rule does not produce an HTTP response.");
            var response = new ServerResponse
            {
                RequestNumber = request.RequestNumber,
                StreamId = request.StreamId,
                Version = request.Version,
                Status = Status.ToString(CultureInfo.InvariantCulture),
                StatusDescription = ReasonPhrases.GetReasonPhrase(Status),
                BodyBytes = (byte[])_body.Clone(),
                Intervention = ResponseIntervention.ForAutoResponder(Id),
            };
            foreach (var header in _headers)
            {
                var target = ProxyHeaderUtilities.IsContentHeader(header.Key) ? response.ContentHeaders : response.Headers;
                target.Add(header.Key, header.Value);
            }
            if (Status != 204 && Status != 304)
                response.ContentHeaders["Content-Length"] = _body.Length.ToString(CultureInfo.InvariantCulture);
            return response;
        }

        public static AutoResponderRule FromScenario(AutoResponderScenario scenario, string pattern) => scenario switch
        {
            AutoResponderScenario.Throttled => new(pattern, "*", 429, "Retry-After: 30\r\nContent-Type: application/json", "{\"error\":\"throttled\"}", 0),
            AutoResponderScenario.Unauthorized => new(pattern, "*", 401, "WWW-Authenticate: Basic realm=\"XMAT\"\r\nContent-Type: application/json", "{\"error\":\"unauthorized\"}", 0),
            AutoResponderScenario.Unavailable => new(pattern, "*", 503, "Retry-After: 30\r\nContent-Type: application/json", "{\"error\":\"service unavailable\"}", 0),
            AutoResponderScenario.Delayed => new(pattern, "*", 200, "Content-Type: application/json", "{}", 5000),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        public override string ToString() => $"{Method} {Pattern} -> " +
            (Action == AutoResponderAction.Respond ? Status.ToString(CultureInfo.InvariantCulture) : $"*{Action.ToString().ToLowerInvariant()}") +
            $" ({DelayMilliseconds} ms)";
    }

    public sealed class AutoResponderRuleSet
    {
        public IReadOnlyList<AutoResponderRule> Rules { get; }
        internal bool LocalNotFound { get; }
        internal AutoResponderRuleSet(AutoResponderRule[] rules, bool localNotFound = false)
        {
            Rules = Array.AsReadOnly(rules);
            LocalNotFound = localNotFound;
        }
    }

    public sealed class AutoResponderRules
    {
        private sealed class RuleCollection : ObservableCollection<AutoResponderRule>
        {
            private bool _suppressNotifications;

            protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
            {
                if (!_suppressNotifications) base.OnCollectionChanged(e);
            }

            protected override void OnPropertyChanged(PropertyChangedEventArgs e)
            {
                if (!_suppressNotifications) base.OnPropertyChanged(e);
            }

            internal void ReplaceAll(IReadOnlyList<AutoResponderRule> rules)
            {
                CheckReentrancy();
                _suppressNotifications = true;
                try
                {
                    Items.Clear();
                    foreach (AutoResponderRule rule in rules) Items.Add(rule);
                }
                finally { _suppressNotifications = false; }

                OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
                OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
                OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            }
        }

        private sealed record RuleData(
            string Pattern,
            string Method,
            int Status,
            string Headers,
            string Body,
            int DelayMilliseconds,
            bool BodyIsBase64,
            string Id = null,
            string MatchMode = null,
            bool? Enabled = null,
            string RedirectPath = null,
            string Action = null);
        private sealed record RuleFile(int Version, RuleData[] Rules, string Unmatched = null);
        private const int MaximumFileBytes = 4 * 1024 * 1024;
        private static readonly JsonSerializerOptions FileOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        private readonly object _gate = new();
        private readonly RuleCollection _items = new();
        // Collection notifications can reenter Match or throw; an invalidated snapshot is rebuilt under _gate.
        private sealed record Snapshot(AutoResponderRule[] Rules, bool LocalNotFound);
        private volatile Snapshot _matchSnapshot = new(Array.Empty<AutoResponderRule>(), false);
        private bool _localNotFound;
        private volatile bool _enabled = true;
        public ReadOnlyObservableCollection<AutoResponderRule> Items { get; }
        public bool Enabled
        {
            get { lock (_gate) return _enabled; }
            set { lock (_gate) _enabled = value; }
        }

        public AutoResponderRules() => Items = new(_items);

        public void Add(AutoResponderRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);
            lock (_gate)
            {
                if (_items.Count >= 128) throw new ArgumentException("At most 128 rules are supported.", nameof(rule));
                for (int i = 0; i < _items.Count; i++)
                    if (_items[i].Id == rule.Id)
                        throw new ArgumentException("A rule with this ID already exists.", nameof(rule));
                try { _items.Add(rule); }
                finally { PublishMatchSnapshot(); }
            }
        }

        public void Remove(AutoResponderRule rule)
        {
            lock (_gate)
            {
                int index = _items.IndexOf(rule);
                if (index < 0) return;
                try { _items.RemoveAt(index); }
                finally { PublishMatchSnapshot(); }
            }
        }

        public void Replace(AutoResponderRule oldRule, AutoResponderRule newRule)
        {
            ArgumentNullException.ThrowIfNull(newRule);
            lock (_gate)
            {
                int index = _items.IndexOf(oldRule);
                if (index < 0) throw new ArgumentException("The selected rule no longer exists.", nameof(oldRule));
                if (oldRule.Id != newRule.Id)
                    throw new ArgumentException("A replacement rule must preserve the existing rule ID.", nameof(newRule));
                for (int i = 0; i < _items.Count; i++)
                    if (i != index && _items[i].Id == newRule.Id)
                        throw new ArgumentException("A rule with this ID already exists.", nameof(newRule));
                try { _items[index] = newRule; }
                finally { PublishMatchSnapshot(); }
            }
        }

        public string Export()
        {
            RuleData[] rules;
            bool localNotFound;
            lock (_gate)
            {
                localNotFound = _localNotFound;
                rules = new RuleData[_items.Count];
                for (int i = 0; i < rules.Length; i++)
                {
                    AutoResponderRule rule = _items[i];
                    rules[i] = new(rule.Pattern, rule.Method, rule.Status, rule.HeadersText, rule.BodyText, rule.DelayMilliseconds, rule.BodyIsBase64,
                        rule.Id.ToString("D"), rule.MatchMode.ToString(), rule.Enabled, Action: rule.Action.ToString());
                }
            }
            var json = new StringBuilder();
            void Append(string value)
            {
                // JsonSerializer's default encoder emits ASCII, so character and UTF-8 byte counts agree.
                if (value.Length > MaximumFileBytes - json.Length)
                    throw new ArgumentException("The rule file exceeds 4 MiB.");
                json.Append(value);
            }
            void AppendString(string value)
            {
                Append("\"");
                for (int offset = 0; offset < value.Length;)
                {
                    int length = Math.Min(4096, value.Length - offset);
                    if (offset + length < value.Length && char.IsHighSurrogate(value[offset + length - 1]) &&
                        char.IsLowSurrogate(value[offset + length]))
                        length--;
                    string encoded = JsonSerializer.Serialize(value.Substring(offset, length));
                    Append(encoded[1..^1]);
                    offset += length;
                }
                Append("\"");
            }
            Append(localNotFound
                ? "{\n  \"version\": 3,\n  \"unmatched\": \"local404\",\n  \"rules\": ["
                : "{\n  \"version\": 3,\n  \"rules\": [");
            for (int i = 0; i < rules.Length; i++)
            {
                RuleData rule = rules[i];
                Append(i == 0 ? "\n    {\n      \"pattern\": " : ",\n    {\n      \"pattern\": ");
                AppendString(rule.Pattern);
                Append(",\n      \"method\": "); AppendString(rule.Method);
                Append(",\n      \"status\": "); Append(rule.Status.ToString(CultureInfo.InvariantCulture));
                Append(",\n      \"headers\": "); AppendString(rule.Headers);
                Append(",\n      \"body\": "); AppendString(rule.Body);
                Append(",\n      \"delayMilliseconds\": "); Append(rule.DelayMilliseconds.ToString(CultureInfo.InvariantCulture));
                Append(",\n      \"bodyIsBase64\": "); Append(rule.BodyIsBase64 ? "true" : "false");
                Append(",\n      \"id\": "); AppendString(rule.Id);
                Append(",\n      \"matchMode\": "); AppendString(rule.MatchMode);
                Append(",\n      \"enabled\": "); Append(rule.Enabled == true ? "true" : "false");
                Append(",\n      \"action\": "); AppendString(rule.Action);
                Append("\n    }");
            }
            Append(rules.Length == 0 ? "]\n}" : "\n  ]\n}");
            return json.ToString();
        }

        public AutoResponderRuleSet StageImport(string json)
        {
            if (json == null || Encoding.UTF8.GetByteCount(json) > MaximumFileBytes)
                throw new ArgumentException("The rule file is missing or larger than 4 MiB.", nameof(json));
            RuleFile file;
            try { file = JsonSerializer.Deserialize<RuleFile>(json, FileOptions); }
            catch (JsonException ex) { throw new ArgumentException("The rule file is not valid JSON.", nameof(json), ex); }
            if (file?.Version is not (1 or 2 or 3) || file.Rules == null || file.Rules.Length > 128)
                throw new ArgumentException("The rule file has an unsupported version or too many rules.", nameof(json));
            if ((file.Version == 1 && file.Unmatched != null) || file.Unmatched is not (null or "passthrough" or "local404"))
                throw new ArgumentException("Unsupported unmatched request policy.", nameof(json));
            var rules = new List<AutoResponderRule>(file.Rules.Length);
            var ids = new HashSet<Guid>();
            foreach (RuleData entry in file.Rules)
            {
                if (entry == null) throw new ArgumentException("The rule file contains an empty rule.", nameof(json));
                Guid id = Guid.NewGuid();
                AutoResponderMatchMode mode = AutoResponderMatchMode.LegacyGlob;
                bool enabled = true;
                if (file.Version >= 2 &&
                    (!Guid.TryParseExact(entry.Id, "D", out id) || id == Guid.Empty ||
                     !Enum.TryParse(entry.MatchMode, ignoreCase: false, out mode) || !Enum.IsDefined(mode) ||
                     !entry.Enabled.HasValue))
                    throw new ArgumentException("The rule file contains an invalid rule identity, match mode or enabled state.", nameof(json));
                if (file.Version >= 2) enabled = entry.Enabled.Value;
                if (!ids.Add(id))
                    throw new ArgumentException("The rule file contains duplicate rule IDs.", nameof(json));
                AutoResponderAction action = AutoResponderAction.Respond;
                if ((file.Version < 3 && entry.Action != null) ||
                    (file.Version == 3 &&
                     (!Enum.TryParse(entry.Action, ignoreCase: false, out action) || !Enum.IsDefined(action))))
                    throw new ArgumentException("The rule file contains an invalid response action.", nameof(json));
                int status = entry.Status;
                string headers = entry.Headers;
                if (entry.RedirectPath is string path)
                {
                    // This shorthand is client-side only: no proxy fetch, no substitution, no other origin.
                    if (file.Version is not (2 or 3) || action != AutoResponderAction.Respond ||
                        status != 0 || !string.IsNullOrEmpty(headers) ||
                        !string.IsNullOrEmpty(entry.Body) || entry.BodyIsBase64 ||
                        path.Length is 0 or > 2048 || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal) ||
                        path.Contains('\\') || path.Contains('#') || path.Any(c => c <= ' ' || c > '~') ||
                        !Uri.IsWellFormedUriString(path, UriKind.Relative))
                        throw new ArgumentException("A redirect needs one same-origin path and no inline response.", nameof(json));
                    status = 302;
                    headers = "Location: " + path;
                }
                rules.Add(new AutoResponderRule(entry.Pattern, entry.Method, status, headers, entry.Body,
                    entry.DelayMilliseconds, entry.BodyIsBase64, mode, enabled, id, action));
            }
            return new AutoResponderRuleSet(rules.ToArray(), file.Unmatched == "local404");
        }

        public void ApplyImport(AutoResponderRuleSet staged)
        {
            ArgumentNullException.ThrowIfNull(staged);
            if (staged.Rules.Count > 128) throw new ArgumentException("At most 128 rules are supported.", nameof(staged));
            lock (_gate)
            {
                try
                {
                    _localNotFound = staged.LocalNotFound;
                    _items.ReplaceAll(staged.Rules);
                }
                finally { PublishMatchSnapshot(); }
            }
        }

        public void Import(string json) => ApplyImport(StageImport(json));

        public AutoResponderRule Match(string method, Uri url) => Evaluate(method, url).Rule;

        internal AutoResponderDecision Evaluate(string method, Uri url)
        {
            ArgumentNullException.ThrowIfNull(url);
            if (!_enabled || !url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
                return default;

            Snapshot snapshot = _matchSnapshot;
            for (int index = 0; index < snapshot.Rules.Length; index++)
                if (snapshot.Rules[index].Matches(method, url)) return new(snapshot.Rules[index], false, index + 1);
            return new(null, snapshot.LocalNotFound);
        }

        private void PublishMatchSnapshot()
        {
            var snapshot = new AutoResponderRule[_items.Count];
            _items.CopyTo(snapshot, 0);
            _matchSnapshot = new(snapshot, _localNotFound);
        }
    }
}
