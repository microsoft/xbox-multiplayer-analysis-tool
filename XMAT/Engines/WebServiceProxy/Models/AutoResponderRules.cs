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
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.AspNetCore.WebUtilities;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.AutoResponder;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.WebServiceCapture.Models
{
    public enum AutoResponderScenario { Throttled, Unauthorized, Unavailable, Delayed }
    public enum AutoResponderMatchMode { LegacyGlob, Exact, Contains, Not, Regex }
    public enum AutoResponderMatchComparison { Native, Ordinal, OrdinalIgnoreCase }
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
        private readonly AutoResponderMatchComparison _comparison;

        internal string Pattern { get; }
        internal string Method { get; }

        internal AutoResponderMatcher(
            string pattern,
            string method,
            AutoResponderMatchMode mode = AutoResponderMatchMode.LegacyGlob,
            AutoResponderMatchComparison comparison = AutoResponderMatchComparison.Native)
        {
            ValidateArguments(pattern, method, mode, comparison);
            Pattern = comparison == AutoResponderMatchComparison.Native ? pattern.Trim() : pattern;
            Method = method;
            _mode = mode;
            _comparison = comparison;
            if (mode == AutoResponderMatchMode.Contains || mode == AutoResponderMatchMode.Not) return;
            if (mode == AutoResponderMatchMode.Exact)
            {
                if (!Uri.TryCreate(Pattern, UriKind.Absolute, out Uri exactUrl) ||
                    (exactUrl.Scheme != Uri.UriSchemeHttp && exactUrl.Scheme != Uri.UriSchemeHttps) ||
                    string.IsNullOrEmpty(exactUrl.Host) || !string.IsNullOrEmpty(exactUrl.UserInfo) ||
                    !string.IsNullOrEmpty(exactUrl.Fragment))
                    throw new ArgumentException("Enter an absolute HTTP or HTTPS URL without user information or a fragment.", nameof(pattern));
                if (comparison == AutoResponderMatchComparison.Native) Pattern = exactUrl.AbsoluteUri;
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

            _pattern = new Regex(CompileLegacyGlobRegex(Pattern),
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }

        internal static string CompileLegacyGlobRegex(string pattern)
        {
            int authorityEnd = pattern.IndexOfAny(new[] { '/', '?', '#' },
                pattern.IndexOf("://", StringComparison.Ordinal) + 3);
            string authority = authorityEnd < 0 ? pattern : pattern[..authorityEnd];
            string path = authorityEnd < 0 ? string.Empty : pattern[authorityEnd..];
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
            return "^(?i:" + Regex.Escape(authority).Replace("\\*", "[^/?#]*") + ")" +
                Regex.Escape(path).Replace("\\*", ".*") + "$";
        }

        internal static void ValidateArguments(
            string pattern,
            string method,
            AutoResponderMatchMode mode = AutoResponderMatchMode.LegacyGlob,
            AutoResponderMatchComparison comparison = AutoResponderMatchComparison.Native)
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
            if (!Enum.IsDefined(comparison) ||
                (mode is AutoResponderMatchMode.LegacyGlob or AutoResponderMatchMode.Regex) &&
                comparison != AutoResponderMatchComparison.Native ||
                mode == AutoResponderMatchMode.Exact &&
                comparison == AutoResponderMatchComparison.OrdinalIgnoreCase)
                throw new ArgumentException("The match comparison is not supported.", nameof(comparison));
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
                AutoResponderMatchMode.Contains => absoluteUrl.Contains(Pattern,
                    _comparison == AutoResponderMatchComparison.OrdinalIgnoreCase
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal),
                AutoResponderMatchMode.Not => !absoluteUrl.Contains(Pattern,
                    _comparison == AutoResponderMatchComparison.OrdinalIgnoreCase
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal),
                _ => _pattern.IsMatch(absoluteUrl),
            };
        }
    }

    public sealed class AutoResponderRule
    {
        private readonly AutoResponderMatcher _matcher;
        private readonly byte[] _body;
        private readonly KeyValuePair<string, string>[] _headers;

        public string Pattern { get; }
        public string Method { get; }
        public Guid Id { get; }
        public bool Enabled { get; }
        public AutoResponderMatchMode MatchMode { get; }
        public AutoResponderMatchComparison MatchComparison { get; }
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
            AutoResponderAction action = AutoResponderAction.Respond,
            AutoResponderMatchComparison matchComparison = AutoResponderMatchComparison.Native)
        {
            // Legacy validation order is observable.
            AutoResponderMatcher.ValidateArguments(pattern, method, matchMode, matchComparison);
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

            var parsedHeaders = new List<KeyValuePair<string, string>>();
            if (action == AutoResponderAction.Respond)
            {
                using var validator = new HttpResponseMessage();
                validator.Content = new ByteArrayContent(Array.Empty<byte>());
                foreach (string line in (headers ?? string.Empty).Replace("\r\n", "\n").Split('\n').Where(line => line.Length != 0))
                {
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
                    parsedHeaders.Add(new(name, value));
                }
            }

            _headers = parsedHeaders.ToArray();
            _matcher = new AutoResponderMatcher(pattern, method, matchMode, matchComparison);
            Pattern = _matcher.Pattern;
            Method = _matcher.Method;
            Enabled = enabled;
            MatchMode = matchMode;
            MatchComparison = matchComparison;
            Status = status;
            HeadersText = headers ?? string.Empty;
            BodyText = body ?? string.Empty;
            BodyIsBase64 = bodyIsBase64;
            DelayMilliseconds = delayMilliseconds;
            Action = action;
        }

        // Toggling shares the already-validated immutable matcher and response.
        private AutoResponderRule(AutoResponderRule rule, bool enabled)
        {
            _matcher = rule._matcher;
            _body = rule._body;
            _headers = rule._headers;
            Pattern = rule.Pattern;
            Method = rule.Method;
            Id = rule.Id;
            Enabled = enabled;
            MatchMode = rule.MatchMode;
            MatchComparison = rule.MatchComparison;
            Status = rule.Status;
            HeadersText = rule.HeadersText;
            BodyText = rule.BodyText;
            BodyIsBase64 = rule.BodyIsBase64;
            DelayMilliseconds = rule.DelayMilliseconds;
            Action = rule.Action;
        }

        internal bool Matches(string method, Uri url) => Enabled && _matcher.Matches(method, url);
        internal bool CouldMatchMethod(string method) => Enabled && (method == null || _matcher.MatchesMethod(method));

        internal AutoResponderRule WithEnabled(bool enabled) => enabled == Enabled ? this : new AutoResponderRule(this, enabled);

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
            if (string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
                response.BodyBytes = Array.Empty<byte>();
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
        // Published sets share this immutable array.
        private readonly AutoResponderRule[] _rules;
        public IReadOnlyList<AutoResponderRule> Rules { get; }
        internal bool LocalNotFound { get; }
        internal AutoResponderFarxPreservation Farx { get; }
        internal bool HasEnabledUnresolved => Farx?.HasEnabledUnresolved == true;
        internal AutoResponderRuleSet(
            AutoResponderRule[] rules,
            bool localNotFound = false,
            AutoResponderFarxPreservation farx = null)
        {
            _rules = rules;
            Rules = Array.AsReadOnly(rules);
            LocalNotFound = localNotFound;
            Farx = farx;
        }

        internal bool Shares(AutoResponderRule[] rules) => ReferenceEquals(_rules, rules);

        internal AutoResponderRuleSet WithFarxReviewed() =>
            Farx == null || Farx.Reviewed
                ? this
                : new AutoResponderRuleSet(_rules, LocalNotFound, Farx.WithReviewed());
    }

    // Changes publish an immutable snapshot under _gate; Items and listeners update later on the owning context.
    public sealed class AutoResponderRules : INotifyPropertyChanged
    {
        internal const int MaximumRules = 128;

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

                try
                {
                    OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
                    OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
                }
                finally
                {
                    OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
                }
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
            string Action = null,
            string MatchComparison = null);
        private sealed record RuleFile(
            int Version,
            RuleData[] Rules,
            string Unmatched = null,
            AutoResponderFarxFileData Farx = null);
        private const int MaximumFileBytes = 4 * 1024 * 1024;
        private static readonly JsonSerializerOptions FileOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };

        // Matching reads one consistent published snapshot.
        private sealed record Snapshot(
            AutoResponderRule[] Rules,
            bool LocalNotFound,
            bool Enabled,
            AutoResponderFarxPreservation Farx = null);

        private readonly object _gate = new();
        private readonly RuleCollection _items = new();
        // Items and listeners belong to the creation synchronization context.
        private readonly SynchronizationContext _owner;
        private readonly int _ownerThread;
        private volatile Snapshot _matchSnapshot = new(Array.Empty<AutoResponderRule>(), false, true);
        // Guarded by _gate, as is everything below except _notifying.
        private AutoResponderRule[] _rules = Array.Empty<AutoResponderRule>();
        private AutoResponderFarxPreservation _farx;
        private bool _localNotFound;
        private bool _enabled = true;
        // Imports advance _resetVersion so Items uses one Reset rather than intermediate edits.
        private long _version;
        private long _itemsVersion;
        private long _resetVersion;
        // Inactive imports hold the master switch off until Items and all listeners observe them.
        private readonly List<long> _guardedImports = new();
        private bool _changePending;
        // Serializes notification outside _gate.
        private int _notifying;

        public ReadOnlyObservableCollection<AutoResponderRule> Items { get; }

        // Raised outside _gate even when a collection handler throws.
        public event PropertyChangedEventHandler PropertyChanged;

        // With no synchronization context, changes are shown immediately on the calling thread.
        public AutoResponderRules()
        {
            Items = new(_items);
            _owner = SynchronizationContext.Current;
            _ownerThread = Environment.CurrentManagedThreadId;
        }

        // Inactive-import notification prevents the master switch from enabling rules early.
        public bool Enabled
        {
            get { lock (_gate) return _enabled; }
            set
            {
                lock (_gate)
                {
                    if (_enabled == value || (value && _guardedImports.Count > 0)) return;
                    _enabled = value;
                    PublishMatchSnapshot();
                }
                ShowChange();
            }
        }

        public bool LocalNotFound
        {
            get { lock (_gate) return _localNotFound; }
            set
            {
                lock (_gate)
                {
                    if (_localNotFound == value) return;
                    _localNotFound = value;
                    PublishMatchSnapshot();
                }
                ShowChange();
            }
        }

        public int ActiveRuleCount => _matchSnapshot.Rules.Count(rule => rule.Enabled);

        // Consistent lock-free snapshot for matching.
        internal AutoResponderRuleSet Published(out bool enabled)
        {
            Snapshot snapshot = _matchSnapshot;
            enabled = snapshot.Enabled;
            return new AutoResponderRuleSet(snapshot.Rules, snapshot.LocalNotFound, snapshot.Farx);
        }

        internal bool IsCurrent(AutoResponderRuleSet set)
        {
            Snapshot snapshot = _matchSnapshot;
            return set != null && set.Shares(snapshot.Rules) && set.LocalNotFound == snapshot.LocalNotFound &&
                ReferenceEquals(set.Farx, snapshot.Farx);
        }

        public void Add(AutoResponderRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);
            AddRange(new[] { rule });
        }

        public void AddRange(IReadOnlyList<AutoResponderRule> rules)
        {
            AutoResponderRule[] added = Copy(rules, nameof(rules));
            var ids = new HashSet<Guid>();
            foreach (AutoResponderRule rule in added)
            {
                if (rule == null) throw new ArgumentException("A rule is missing.", nameof(rules));
                if (!ids.Add(rule.Id)) throw new ArgumentException("A rule with this ID already exists.", nameof(rules));
            }
            if (added.Length == 0) return;
            lock (_gate)
            {
                int opaque = _farx?.Entries.Count(entry =>
                    entry.Disposition == AutoResponderFarxDisposition.Unsupported) ?? 0;
                if (added.Length > MaximumRules - _rules.Length - opaque)
                    throw new ArgumentException("At most 128 rules are supported.", nameof(rules));
                foreach (AutoResponderRule rule in _rules)
                    if (ids.Contains(rule.Id))
                        throw new ArgumentException("A rule with this ID already exists.", nameof(rules));
                var next = new AutoResponderRule[_rules.Length + added.Length];
                _rules.CopyTo(next, 0);
                added.CopyTo(next, _rules.Length);
                SetRules(next);
            }
            ShowChange();
        }

        public void Remove(AutoResponderRule rule)
        {
            if (rule != null) RemoveRange(new[] { rule });
        }

        public void RemoveRange(IReadOnlyCollection<AutoResponderRule> rules)
        {
            var removed = new HashSet<AutoResponderRule>(Copy(rules, nameof(rules)));
            lock (_gate)
            {
                AutoResponderRule[] kept = Array.FindAll(_rules, rule => !removed.Contains(rule));
                if (kept.Length == _rules.Length) return;
                SetRules(kept);
            }
            ShowChange();
        }

        public void Replace(AutoResponderRule oldRule, AutoResponderRule newRule)
        {
            ArgumentNullException.ThrowIfNull(newRule);
            lock (_gate)
            {
                if (oldRule is null) throw new ArgumentException("The selected rule no longer exists.", nameof(oldRule));
                int index = Array.IndexOf(_rules, oldRule);
                if (index < 0) throw new ArgumentException("The selected rule no longer exists.", nameof(oldRule));
                if (oldRule.Id != newRule.Id)
                    throw new ArgumentException("A replacement rule must preserve the existing rule ID.", nameof(newRule));
                if (ReferenceEquals(oldRule, newRule)) return;
                var next = (AutoResponderRule[])_rules.Clone();
                next[index] = newRule;
                SetRules(next);
            }
            ShowChange();
        }

        public IReadOnlyList<AutoResponderRule> SetEnabled(IReadOnlyList<AutoResponderRule> rules, bool enabled)
        {
            AutoResponderRule[] given = Copy(rules, nameof(rules));
            var result = new AutoResponderRule[given.Length];
            lock (_gate)
            {
                var replacements = new Dictionary<AutoResponderRule, AutoResponderRule>();
                for (int i = 0; i < given.Length; i++)
                {
                    AutoResponderRule rule = given[i];
                    if (rule == null || Array.IndexOf(_rules, rule) < 0)
                        throw new ArgumentException("A selected rule no longer exists.", nameof(rules));
                    if (!replacements.TryGetValue(rule, out result[i]))
                        replacements.Add(rule, result[i] = rule.WithEnabled(enabled));
                }
                AutoResponderRule[] next = null;
                for (int index = 0; index < _rules.Length; index++)
                {
                    if (replacements.TryGetValue(_rules[index], out AutoResponderRule replacement) &&
                        !ReferenceEquals(replacement, _rules[index]))
                    {
                        next ??= (AutoResponderRule[])_rules.Clone();
                        next[index] = replacement;
                    }
                }
                if (next == null) return result;
                SetRules(next);
            }
            ShowChange();
            return result;
        }

        // A nonmoving boundary rule also blocks selected rules behind it.
        public bool Move(IReadOnlyCollection<AutoResponderRule> rules, int direction)
        {
            AutoResponderRule[] given = Copy(rules, nameof(rules));
            if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
            lock (_gate)
            {
                var indexes = new SortedSet<int>();
                foreach (int index in given.Select(rule => rule == null ? -1 : Array.IndexOf(_rules, rule)))
                {
                    if (index < 0) throw new ArgumentException("A selected rule no longer exists.", nameof(rules));
                    indexes.Add(index);
                }
                AutoResponderRule[] next = null;
                int limit = direction < 0 ? 0 : _rules.Length - 1;
                foreach (int index in direction < 0 ? indexes : indexes.Reverse())
                {
                    if (direction < 0 ? index > limit : index < limit)
                    {
                        next ??= (AutoResponderRule[])_rules.Clone();
                        (next[index], next[index + direction]) = (next[index + direction], next[index]);
                        limit = index;
                    }
                    else
                    {
                        limit = index - direction;
                    }
                }
                if (next == null) return false;
                SetRules(next);
            }
            ShowChange();
            return true;
        }

        public string Export()
        {
            AutoResponderRuleSet rules;
            lock (_gate) rules = new AutoResponderRuleSet(_rules, _localNotFound, _farx);
            return Serialize(rules) ?? throw new ArgumentException("The rule file exceeds 4 MiB.");
        }

        // Version 4 output is bounded by the shared 4 MiB read limit.
        internal static string Serialize(AutoResponderRuleSet rules)
        {
            ArgumentNullException.ThrowIfNull(rules);
            var json = new StringBuilder();
            bool fits = true;
            void Append(string value)
            {
                // JsonSerializer's default encoder emits ASCII, so character and UTF-8 byte counts agree.
                if (!fits || value.Length > MaximumFileBytes - json.Length) fits = false;
                else json.Append(value);
            }
            void AppendString(string value)
            {
                Append("\"");
                for (int offset = 0; fits && offset < value.Length;)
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
            Append(rules.LocalNotFound
                ? "{\n  \"version\": 4,\n  \"unmatched\": \"local404\",\n  \"rules\": ["
                : "{\n  \"version\": 4,\n  \"rules\": [");
            for (int i = 0; fits && i < rules.Rules.Count; i++)
            {
                AutoResponderRule rule = rules.Rules[i];
                Append(i == 0 ? "\n    {\n      \"pattern\": " : ",\n    {\n      \"pattern\": ");
                AppendString(rule.Pattern);
                Append(",\n      \"method\": "); AppendString(rule.Method);
                Append(",\n      \"status\": "); Append(rule.Status.ToString(CultureInfo.InvariantCulture));
                Append(",\n      \"headers\": "); AppendString(rule.HeadersText);
                Append(",\n      \"body\": "); AppendString(rule.BodyText);
                Append(",\n      \"delayMilliseconds\": "); Append(rule.DelayMilliseconds.ToString(CultureInfo.InvariantCulture));
                Append(",\n      \"bodyIsBase64\": "); Append(rule.BodyIsBase64 ? "true" : "false");
                Append(",\n      \"id\": "); AppendString(rule.Id.ToString("D"));
                Append(",\n      \"matchMode\": "); AppendString(rule.MatchMode.ToString());
                Append(",\n      \"matchComparison\": "); AppendString(rule.MatchComparison.ToString());
                Append(",\n      \"enabled\": "); Append(rule.Enabled ? "true" : "false");
                Append(",\n      \"action\": "); AppendString(rule.Action.ToString());
                Append("\n    }");
            }
            Append(rules.Rules.Count == 0 ? "]" : "\n  ]");
            if (rules.Farx is AutoResponderFarxPreservation farx)
            {
                var ruleIds = rules.Rules.Select(rule => rule.Id).ToHashSet();
                AutoResponderFarxSourceEntry[] farxEntries = farx.Entries.Where(entry =>
                    entry.Disposition == AutoResponderFarxDisposition.Unsupported ||
                    entry.RuleId is Guid ruleId && ruleIds.Contains(ruleId)).ToArray();
                Append(",\n  \"farx\": {\n");
                Append("    \"sourceEnabled\": "); Append(farx.SourceEnabled ? "true" : "false");
                Append(",\n    \"acceptAllConnects\": "); Append(farx.AcceptAllConnects ? "true" : "false");
                Append(",\n    \"fallthrough\": "); Append(farx.Fallthrough ? "true" : "false");
                Append(",\n    \"useLatency\": "); Append(farx.UseLatency ? "true" : "false");
                Append(",\n    \"reviewed\": "); Append(farx.Reviewed ? "true" : "false");
                Append(",\n    \"fiddlerVersion\": "); AppendString(farx.FiddlerVersion);
                Append(",\n    \"entries\": [");
                for (int index = 0; fits && index < farxEntries.Length; index++)
                {
                    AutoResponderFarxSourceEntry entry = farxEntries[index];
                    Append(index == 0 ? "\n      {\n" : ",\n      {\n");
                    Append("        \"originalIndex\": ");
                    Append(entry.OriginalIndex.ToString(CultureInfo.InvariantCulture));
                    Append(",\n        \"disposition\": "); AppendString(entry.Disposition.ToString());
                    Append(",\n        \"reasonCode\": "); AppendString(entry.ReasonCode);
                    Append(",\n        \"ruleId\": ");
                    if (entry.RuleId is Guid ruleId) AppendString(ruleId.ToString("D"));
                    else Append("null");
                    Append(",\n        \"fingerprint\": ");
                    if (entry.Fingerprint != null) AppendString(entry.Fingerprint); else Append("null");
                    Append(",\n        \"match\": "); AppendString(entry.Match);
                    Append(",\n        \"action\": "); AppendString(entry.Action);
                    Append(",\n        \"comment\": ");
                    if (entry.Comment != null) AppendString(entry.Comment); else Append("null");
                    Append(",\n        \"enabled\": ");
                    if (entry.Enabled != null) AppendString(entry.Enabled); else Append("null");
                    Append(",\n        \"latency\": ");
                    if (entry.Latency != null) AppendString(entry.Latency); else Append("null");
                    Append(",\n        \"headers\": ");
                    if (entry.Headers != null) AppendString(entry.Headers); else Append("null");
                    Append(",\n        \"body\": ");
                    if (entry.Body != null) AppendString(entry.Body); else Append("null");
                    Append(",\n        \"noteCode\": ");
                    if (entry.NoteCode != null) AppendString(entry.NoteCode); else Append("null");
                    Append("\n      }");
                }
                Append(farxEntries.Length == 0 ? "]\n  }" : "\n    ]\n  }");
            }
            Append("\n}");
            return fits ? json.ToString() : null;
        }

        public AutoResponderRuleSet StageImport(string json)
        {
            if (json == null || Encoding.UTF8.GetByteCount(json) > MaximumFileBytes)
                throw new ArgumentException("The rule file is missing or larger than 4 MiB.", nameof(json));
            RuleFile file;
            try { file = JsonSerializer.Deserialize<RuleFile>(json, FileOptions); }
            catch (JsonException ex) { throw new ArgumentException("The rule file is not valid JSON.", nameof(json), ex); }
            if (file?.Version is not (1 or 2 or 3 or 4) || file.Rules == null || file.Rules.Length > MaximumRules)
                throw new ArgumentException("The rule file has an unsupported version or too many rules.", nameof(json));
            if ((file.Version < 4 && file.Farx != null) || (file.Version < 4 && file.Rules.Any(rule => rule?.MatchComparison != null)))
                throw new ArgumentException("The rule file has fields from a newer version.", nameof(json));
            if ((file.Version == 1 && file.Unmatched != null) || file.Unmatched is not (null or "passthrough" or "local404"))
                throw new ArgumentException("Unsupported unmatched request policy.", nameof(json));
            var rules = new List<AutoResponderRule>(file.Rules.Length);
            var ids = new HashSet<Guid>();
            foreach (RuleData entry in file.Rules)
            {
                if (entry == null) throw new ArgumentException("The rule file contains an empty rule.", nameof(json));
                Guid id = Guid.NewGuid();
                AutoResponderMatchMode mode = AutoResponderMatchMode.LegacyGlob;
                AutoResponderMatchComparison comparison = AutoResponderMatchComparison.Native;
                bool enabled = true;
                if (file.Version >= 2 &&
                    (!Guid.TryParseExact(entry.Id, "D", out id) || id == Guid.Empty ||
                     !Enum.TryParse(entry.MatchMode, ignoreCase: false, out mode) || !Enum.IsDefined(mode) ||
                     !entry.Enabled.HasValue))
                    throw new ArgumentException("The rule file contains an invalid rule identity, match mode or enabled state.", nameof(json));
                if (file.Version >= 2 && entry.Enabled is bool recordedEnabled) enabled = recordedEnabled;
                if (file.Version >= 4 &&
                    (!Enum.TryParse(entry.MatchComparison, ignoreCase: false, out comparison) ||
                     !Enum.IsDefined(comparison)))
                    throw new ArgumentException("The rule file contains an invalid match comparison.", nameof(json));
                if (!ids.Add(id))
                    throw new ArgumentException("The rule file contains duplicate rule IDs.", nameof(json));
                AutoResponderAction action = AutoResponderAction.Respond;
                if ((file.Version < 3 && entry.Action != null) ||
                    (file.Version >= 3 &&
                     (!Enum.TryParse(entry.Action, ignoreCase: false, out action) || !Enum.IsDefined(action))))
                    throw new ArgumentException("The rule file contains an invalid response action.", nameof(json));
                int status = entry.Status;
                string headers = entry.Headers;
                if (entry.RedirectPath is string path)
                {
                    // This shorthand is client-side only: no proxy fetch, no substitution, no other origin.
                    if (file.Version is not (2 or 3 or 4) || action != AutoResponderAction.Respond ||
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
                    entry.DelayMilliseconds, entry.BodyIsBase64, mode, enabled, id, action, comparison));
            }
            AutoResponderFarxPreservation farx = file.Version == 4 && file.Farx != null
                ? AutoResponderFarxPreservation.FromFileData(file.Farx, rules)
                : null;
            return new AutoResponderRuleSet(rules.ToArray(), file.Unmatched == "local404", farx);
        }

        public void ApplyImport(AutoResponderRuleSet staged) => ApplyImport(staged, turnOff: false);

        // Import publishes rules disabled atomically while retaining each rule's later enabled state.
        public void ApplyImportInactive(AutoResponderRuleSet staged) => ApplyImport(staged, turnOff: true);

        private void ApplyImport(AutoResponderRuleSet staged, bool turnOff)
        {
            ArgumentNullException.ThrowIfNull(staged);
            AutoResponderRule[] rules = Copy(staged.Rules, nameof(staged));
            var ids = new HashSet<Guid>();
            foreach (AutoResponderRule rule in rules)
                if (rule == null || !ids.Add(rule.Id))
                    throw new ArgumentException("The rules are missing a rule or repeat a rule ID.", nameof(staged));
            long guarded = 0;
            lock (_gate)
            {
                if (turnOff) _enabled = false;
                _localNotFound = staged.LocalNotFound;
                _farx = staged.Farx;
                SetRules(rules, reset: true);
                if (turnOff) _guardedImports.Add(guarded = _version);
            }
            ShowChange(guarded);
        }

        public void Import(string json) => ApplyImport(StageImport(json));

        public AutoResponderRule Match(string method, Uri url) => Evaluate(method, url).Rule;

        internal AutoResponderDecision Evaluate(string method, Uri url)
        {
            ArgumentNullException.ThrowIfNull(url);
            Snapshot snapshot = _matchSnapshot;
            if (!snapshot.Enabled || !url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
                return default;

            for (int index = 0; index < snapshot.Rules.Length; index++)
                if (snapshot.Rules[index].Matches(method, url)) return new(snapshot.Rules[index], false, index + 1);
            return new(null, snapshot.LocalNotFound);
        }

        // Enumerate bounded caller data before taking _gate.
        private static AutoResponderRule[] Copy(IReadOnlyCollection<AutoResponderRule> rules, string parameter)
        {
            ArgumentNullException.ThrowIfNull(rules, parameter);
            if (rules.Count > MaximumRules) throw new ArgumentException("At most 128 rules are supported.", parameter);
            var copy = new List<AutoResponderRule>(rules.Count);
            foreach (AutoResponderRule rule in rules)
            {
                if (copy.Count == MaximumRules) throw new ArgumentException("At most 128 rules are supported.", parameter);
                copy.Add(rule);
            }
            return copy.ToArray();
        }

        // Under _gate, publish an immutable next revision; reset revisions notify once.
        private void SetRules(AutoResponderRule[] rules, bool reset = false)
        {
            _rules = rules;
            _version++;
            if (reset) _resetVersion = _version;
            PublishMatchSnapshot();
        }

        private void PublishMatchSnapshot()
        {
            _matchSnapshot = new(_rules, _localNotFound, _enabled, _farx);
            _changePending = true;
        }

        // Post to Items' context; only successfully posted inactive imports hold the master switch off.
        private void ShowChange(long guarded = 0)
        {
            if (_owner == null || Environment.CurrentManagedThreadId == _ownerThread || SynchronizationContext.Current == _owner)
            {
                ShowChangeHere();
                return;
            }
            try
            {
                _owner.Post(_ => ShowChangeHere(), null);
            }
            catch
            {
                if (guarded != 0)
                {
                    lock (_gate) _guardedImports.Remove(guarded);
                }
                throw;
            }
        }

        // One notifier drains changes published reentrantly and releases import holds only after every listener runs.
        private void ShowChangeHere()
        {
            ExceptionDispatchInfo failure = null;
            bool itemsFailed = false;
            while (Interlocked.CompareExchange(ref _notifying, 1, 0) == 0)
            {
                try
                {
                    bool shown = false;
                    while (!shown)
                    {
                        UpdateItems(ref failure, ref itemsFailed);
                        try { RaisePendingChange(); }
                        catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex)) { failure ??= ExceptionDispatchInfo.Capture(ex); }
                        lock (_gate)
                        {
                            shown = _itemsVersion == _version && !_changePending;
                            if (shown)
                            {
                                long version = _itemsVersion;
                                _guardedImports.RemoveAll(guarded => guarded <= version);
                            }
                        }
                    }
                }
                finally { Volatile.Write(ref _notifying, 0); }

                lock (_gate)
                {
                    if (_itemsVersion == _version && !_changePending) break;
                }
            }
            failure?.Throw();
        }

        // Reset after import or listener failure; otherwise replay edits while preserving the first exception.
        private void UpdateItems(ref ExceptionDispatchInfo failure, ref bool itemsFailed)
        {
            while (true)
            {
                AutoResponderRule[] target;
                long version;
                bool replace;
                lock (_gate)
                {
                    if (_itemsVersion == _version) return;
                    target = _rules;
                    version = _version;
                    replace = _resetVersion > _itemsVersion || itemsFailed;
                }
                try
                {
                    if (replace) _items.ReplaceAll(target);
                    else ShowRules(target);
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    itemsFailed = true;
                    failure ??= ExceptionDispatchInfo.Capture(ex);
                    AutoResponderRule[] latest;
                    lock (_gate)
                    {
                        latest = _rules;
                        version = _version;
                    }
                    // Do not repeat a failed Reset for the same revision.
                    if (!replace || !ReferenceEquals(latest, target))
                    {
                        try { _items.ReplaceAll(latest); }
                        catch (Exception resetFailure) when (!ExceptionUtilities.IsFatal(resetFailure)) { /* The first failure is the one thrown. */ }
                    }
                }
                lock (_gate) _itemsVersion = version;
            }
        }

        // Reconcile unique IDs with remove/move/replace/insert notifications matching the published edits.
        private void ShowRules(AutoResponderRule[] target)
        {
            var kept = new HashSet<Guid>(target.Length);
            foreach (AutoResponderRule rule in target) kept.Add(rule.Id);
            for (int index = _items.Count - 1; index >= 0; index--)
                if (!kept.Contains(_items[index].Id)) _items.RemoveAt(index);
            for (int index = 0; index < target.Length; index++)
            {
                AutoResponderRule rule = target[index];
                if (index < _items.Count && ReferenceEquals(_items[index], rule)) continue;
                int from = index;
                while (from < _items.Count && _items[from].Id != rule.Id) from++;
                if (from == _items.Count)
                {
                    _items.Insert(index, rule);
                    continue;
                }
                if (from != index) _items.Move(from, index);
                if (!ReferenceEquals(_items[index], rule)) _items[index] = rule;
            }
        }

        private void RaisePendingChange()
        {
            lock (_gate)
            {
                if (!_changePending) return;
                _changePending = false;
            }
            Raise(nameof(Enabled));
            Raise(nameof(LocalNotFound));
            Raise(nameof(ActiveRuleCount));
        }

        private void Raise(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}
