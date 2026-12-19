// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace XMAT.Operations.Matching
{
    internal enum HttpRequestMatchMode { Glob, Exact, Contains, Not, Regex }
    internal enum HttpRequestMatchComparison { Native, Ordinal, OrdinalIgnoreCase }

    internal sealed record HttpRequestMatcherSpec(
        string Pattern,
        string Method,
        HttpRequestMatchMode Mode,
        HttpRequestMatchComparison Comparison);

    internal sealed class HttpRequestMatcher
    {
        private readonly Regex _pattern;
        private readonly HttpRequestMatchMode _mode;
        private readonly HttpRequestMatchComparison _comparison;

        private HttpRequestMatcher(HttpRequestMatcherSpec spec)
        {
            ValidateArguments(spec.Pattern, spec.Method, spec.Mode, spec.Comparison);
            Pattern = spec.Comparison == HttpRequestMatchComparison.Native ? spec.Pattern.Trim() : spec.Pattern;
            Method = spec.Method;
            _mode = spec.Mode;
            _comparison = spec.Comparison;
            if (_mode is HttpRequestMatchMode.Contains or HttpRequestMatchMode.Not)
            {
                return;
            }
            if (_mode == HttpRequestMatchMode.Exact)
            {
                if (!Uri.TryCreate(Pattern, UriKind.Absolute, out Uri exactUrl) ||
                    (exactUrl.Scheme != Uri.UriSchemeHttp && exactUrl.Scheme != Uri.UriSchemeHttps) ||
                    string.IsNullOrEmpty(exactUrl.Host) ||
                    !string.IsNullOrEmpty(exactUrl.UserInfo) ||
                    !string.IsNullOrEmpty(exactUrl.Fragment))
                {
                    throw new ArgumentException(
                        "Enter an absolute HTTP or HTTPS URL without user information or a fragment.",
                        nameof(spec));
                }
                if (_comparison == HttpRequestMatchComparison.Native)
                {
                    Pattern = exactUrl.AbsoluteUri;
                }
                return;
            }
            if (_mode == HttpRequestMatchMode.Regex)
            {
                try
                {
                    _pattern = new Regex(
                        Pattern,
                        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
                {
                    throw new ArgumentException(
                        "The regular expression is invalid or uses unsupported constructs.",
                        nameof(spec),
                        exception);
                }
                return;
            }
            _pattern = new Regex(
                CompileGlobRegex(Pattern),
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }

        internal string Pattern { get; private set; }
        internal string Method { get; }
        internal HttpRequestMatchMode Mode => _mode;
        internal HttpRequestMatchComparison Comparison => _comparison;

        internal static HttpRequestMatcher Compile(HttpRequestMatcherSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            return new(spec);
        }

        internal bool MatchesMethod(string method) =>
            Method == "*" ||
            string.Equals(Method, method, StringComparison.OrdinalIgnoreCase);

        internal bool Matches(string method, Uri url, bool effectiveHttpTarget = false)
        {
            if (!MatchesMethod(method) ||
                !url.IsAbsoluteUri ||
                (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }
            string absoluteUrl = effectiveHttpTarget
                ? url.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped)
                : url.AbsoluteUri;
            return _mode switch
            {
                HttpRequestMatchMode.Exact =>
                    string.Equals(Pattern, absoluteUrl, StringComparison.Ordinal),
                HttpRequestMatchMode.Contains =>
                    absoluteUrl.Contains(Pattern, ContainsComparison()),
                HttpRequestMatchMode.Not =>
                    !absoluteUrl.Contains(Pattern, ContainsComparison()),
                _ =>
                    _pattern.IsMatch(absoluteUrl),
            };
        }

        internal static string CompileGlobRegex(string pattern)
        {
            int schemeEnd = pattern.IndexOf("://", StringComparison.Ordinal);
            int authorityEnd = pattern.IndexOfAny(new[] { '/', '?', '#' }, schemeEnd + 3);
            string authority = authorityEnd < 0 ? pattern : pattern[..authorityEnd];
            string path = authorityEnd < 0 ? string.Empty : pattern[authorityEnd..];
            if (path.StartsWith('?') || path.StartsWith('#'))
            {
                path = "/" + path;
            }
            if (!authority.Contains('*'))
            {
                if (!Uri.TryCreate(authority, UriKind.Absolute, out Uri origin) ||
                    string.IsNullOrEmpty(origin.Host) ||
                    !string.IsNullOrEmpty(origin.UserInfo) ||
                    !string.IsNullOrEmpty(origin.Query) ||
                    !string.IsNullOrEmpty(origin.Fragment))
                {
                    throw new ArgumentException("The URL pattern has an invalid authority.", nameof(pattern));
                }
                authority = origin.GetLeftPart(UriPartial.Authority);
            }
            else
            {
                int portSeparator = authority.LastIndexOf(':');
                if (portSeparator > schemeEnd + 2 &&
                    int.TryParse(
                        authority.AsSpan(portSeparator + 1),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out int port) &&
                    (port == 80 && authority.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     port == 443 && authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    authority = authority[..portSeparator];
                }
            }
            if (path.Length == 0)
            {
                path = "/";
            }
            return "^(?i:" +
                Regex.Escape(authority).Replace("\\*", "[^/?#]*", StringComparison.Ordinal) +
                ")" +
                Regex.Escape(path).Replace("\\*", ".*", StringComparison.Ordinal) +
                "$";
        }

        internal static void ValidateArguments(
            string pattern,
            string method,
            HttpRequestMatchMode mode,
            HttpRequestMatchComparison comparison)
        {
            int maximumPatternLength = mode == HttpRequestMatchMode.Regex ? 512 : 2048;
            if (string.IsNullOrWhiteSpace(pattern) ||
                pattern.Length > maximumPatternLength ||
                pattern.Contains('\r') ||
                pattern.Contains('\n') ||
                mode == HttpRequestMatchMode.Glob &&
                !pattern.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !pattern.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "Enter a non-empty supported URL pattern within the length limit.",
                    nameof(pattern));
            }
            if (!Enum.IsDefined(mode))
            {
                throw new ArgumentException("The match mode is not supported.", nameof(mode));
            }
            if (!Enum.IsDefined(comparison) ||
                mode is HttpRequestMatchMode.Glob or HttpRequestMatchMode.Regex &&
                comparison != HttpRequestMatchComparison.Native ||
                mode == HttpRequestMatchMode.Exact &&
                comparison == HttpRequestMatchComparison.OrdinalIgnoreCase)
            {
                throw new ArgumentException("The match comparison is not supported.", nameof(comparison));
            }
            if (string.IsNullOrWhiteSpace(method))
            {
                throw new ArgumentException("Enter an HTTP method or *.", nameof(method));
            }
            if (method != "*")
            {
                try
                {
                    _ = new HttpMethod(method);
                }
                catch (FormatException exception)
                {
                    throw new ArgumentException("Invalid HTTP method.", nameof(method), exception);
                }
            }
        }

        private StringComparison ContainsComparison() =>
            _comparison == HttpRequestMatchComparison.OrdinalIgnoreCase
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
    }
}
