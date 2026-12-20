// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using XMAT.WebServiceCapture;

namespace XMAT.Operations.Replay
{
    internal enum CodeLanguage
    {
        PowerShell,
        CSharp,
        Python,
    }

    internal static class CodeExportCodes
    {
        internal const string ConsentRequired = "replay.code.consent-required";
        internal const string Unsupported = "replay.code.unsupported";
        internal const string HeadBody = "replay.code.head-body";
        internal const string BodyTooLarge = "replay.code.body-too-large";
    }

    internal enum CodeUnsupported
    {
        Http2Exact,
        Http2Negotiated,
        ConnectTo,
        Redirects,
        NumberedUrl,
        Proxy,
        ManagedRoute,
        ClientCertificate,
        WindowsAuth,
        Raw,
    }

    internal sealed record CodeExportRequest(
        RequestReplayDraft Draft,
        ReplayTransportOptions Transport,
        int FollowRedirects,
        CodeLanguage Language,
        bool Inline = true);

    internal sealed record CodeHeader(string Name, string Value);

    internal sealed class CodeBodyFile
    {
        internal const int MaxOrdinal = 99_999;

        internal CodeBodyFile(int ordinal)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(ordinal, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(ordinal, MaxOrdinal);
            Ordinal = ordinal;
        }

        internal int Ordinal { get; }

        internal string RelativePath => "../bodies/" + Ordinal.ToString("D5", CultureInfo.InvariantCulture) + ".bin";
    }

    internal sealed class CodeExportTestHooks(string trustedRootPem)
    {
        internal string TrustedRootPem { get; } = trustedRootPem;
    }

    internal sealed record CodeLanguageFeatures(
        CodeLanguage Language,
        string Name,
        string Extension,
        string Runtime,
        string MinimumVersion,
        IReadOnlyList<ReplayHttpVersion> HttpVersions,
        bool NegotiatesHttp2);

    internal sealed class CodeExport
    {
        internal CodeExport(
            CodeLanguage language,
            string method,
            string url,
            bool secure,
            string host,
            int port,
            string target,
            string authority,
            ReplayHttpVersion httpVersion,
            ImmutableArray<CodeHeader> requestHeaders,
            ImmutableArray<CodeHeader> contentHeaders,
            ReadOnlyMemory<byte> body,
            string bodySha256)
        {
            Language = language;
            Method = method;
            Url = url;
            Secure = secure;
            Host = host;
            Port = port;
            Target = target;
            Authority = authority;
            HttpVersion = httpVersion;
            RequestHeaders = requestHeaders;
            ContentHeaders = contentHeaders;
            Body = body;
            BodySha256 = bodySha256;
        }

        internal CodeLanguage Language { get; }

        internal string Method { get; }

        internal string Url { get; }

        internal bool Secure { get; }

        internal string Host { get; }

        internal int Port { get; }

        internal string Target { get; }

        internal string Authority { get; }

        internal ReplayHttpVersion HttpVersion { get; }

        internal ImmutableArray<CodeHeader> RequestHeaders { get; }

        internal ImmutableArray<CodeHeader> ContentHeaders { get; }

        internal ReadOnlyMemory<byte> Body { get; }

        internal string BodySha256 { get; }
    }

    internal sealed class RequestCodeExportOperation : IOperation<CodeExportRequest, CodeExport>
    {
        internal const int MaxInlineBodyBytes = 64 * 1024;
        internal const long MaxBodyFileBytes = ReplayBodyFile.MaxBytes;

        private static readonly CodeLanguageFeatures[] AllFeatures =
        [
            new(CodeLanguage.PowerShell, "powershell", ".ps1", "PowerShell", "7.4",
                [ReplayHttpVersion.Auto, ReplayHttpVersion.Http11, ReplayHttpVersion.Http2], true),
            new(CodeLanguage.CSharp, "csharp", ".cs", ".NET SDK", "10.0",
                [ReplayHttpVersion.Auto, ReplayHttpVersion.Http11, ReplayHttpVersion.Http2], true),
            new(CodeLanguage.Python, "python", ".py", "Python", "3.10",
                [ReplayHttpVersion.Auto, ReplayHttpVersion.Http11], false),
        ];

        internal static IReadOnlyList<CodeLanguage> Languages { get; } =
            [CodeLanguage.PowerShell, CodeLanguage.CSharp, CodeLanguage.Python];

        internal static CodeLanguageFeatures Features(CodeLanguage language) =>
            Array.Find(AllFeatures, features => features.Language == language) ??
                throw new ArgumentOutOfRangeException(nameof(language));

        internal static bool TryParse(string name, out CodeLanguage language)
        {
            CodeLanguageFeatures features =
                Array.Find(AllFeatures, candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
            language = features?.Language ?? default;
            return features != null;
        }

        internal static CodeUnsupported? Unsupported(CodeExportRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            ReplayTransportOptions transport = request.Transport ?? new ReplayTransportOptions();
            string url = request.Draft?.Url ?? string.Empty;
            if (request.Language == CodeLanguage.Python && transport.HttpVersion == ReplayHttpVersion.Http2)
            {
                return CodeUnsupported.Http2Exact;
            }

            if (request.Language == CodeLanguage.Python && transport.HttpVersion == ReplayHttpVersion.Auto &&
                Uri.TryCreate(url, UriKind.Absolute, out Uri uri) && uri.Scheme == Uri.UriSchemeHttps)
            {
                return CodeUnsupported.Http2Negotiated;
            }

            if (transport.ConnectTo != null)
            {
                return CodeUnsupported.ConnectTo;
            }

            if (transport.ManagedRoute != null)
            {
                return CodeUnsupported.ManagedRoute;
            }

            if (transport.Proxy != null)
            {
                return CodeUnsupported.Proxy;
            }

            if (transport.ClientCertificate != null)
            {
                return CodeUnsupported.ClientCertificate;
            }

            if (transport.WindowsAuth)
            {
                return CodeUnsupported.WindowsAuth;
            }

            if (request.FollowRedirects > 0)
            {
                return CodeUnsupported.Redirects;
            }

            return url.Contains(ReplaySequence.Placeholder, StringComparison.Ordinal)
                ? CodeUnsupported.NumberedUrl
                : null;
        }

        internal static string DestinationRefusal(RequestReplayDraft draft)
        {
            ArgumentNullException.ThrowIfNull(draft);
            if (draft.Omissions.Any)
            {
                return RequestFileCodes.RequestIncomplete;
            }

            return ReplayDestination.IsScopedIpv6(draft.Url) ? ReplayDestination.ScopedIpv6Code : null;
        }

        public Task<OperationResult<CodeExport>> ExecuteAsync(
            CodeExportRequest request, OperationContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            try
            {
                return Task.FromResult(Prepare(request, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(OperationResult<CodeExport>.Failure(OperationOutcome.Cancelled));
            }
        }

        private static OperationResult<CodeExport> Prepare(
            CodeExportRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestReplayDraft draft =
                request.Draft ?? throw new ArgumentException("The request has no draft.", nameof(request));
            ReplayTransportOptions transport = request.Transport ?? new ReplayTransportOptions();
            string destination = DestinationRefusal(draft);
            if (destination == RequestFileCodes.RequestIncomplete)
            {
                return Refused(
                    destination,
                    "A request still has parts that its request file left out (its method, URL, headers or body); " +
                        "supply them before exporting it as code.");
            }

            if (destination != null)
            {
                return Refused(destination, ReplayDestination.ScopedIpv6Message);
            }

            long length;
            try
            {
                length = draft.GetBodyLength();
            }
            catch (FormatException exception)
            {
                return Refused(ReplayOperation.RequestInvalidCode, exception.Message);
            }

            if (length > (request.Inline ? MaxInlineBodyBytes : MaxBodyFileBytes))
            {
                return Refused(
                    CodeExportCodes.BodyTooLarge,
                    request.Inline
                        ? "Code holds a body of at most 64 KiB; a body file beside the code holds a larger one."
                        : "A body file holds a body of at most 64 MiB.");
            }

            try
            {
                draft.ValidateStructure();
            }
            catch (FormatException exception)
            {
                return Refused(ReplayOperation.RequestInvalidCode, exception.Message);
            }

            if (ReplayControlHeaders.Has(draft))
            {
                return Refused(
                    ReplayControlHeaders.Code,
                    "The request has a Fiddler control header (Fiddler-Host, X-OverrideHost, X-IgnoreCertCNMismatch " +
                        "or X-OverrideGateway), which XMAT does not act on; remove it to export the request.");
            }

            if (transport.HttpVersion == ReplayHttpVersion.Http2 &&
                Uri.TryCreate(draft.Url, UriKind.Absolute, out Uri cleartext) && cleartext.Scheme == Uri.UriSchemeHttp)
            {
                return Refused(
                    ReplayOperation.Http2HttpsCode,
                    "HTTP/2 only needs an HTTPS URL; choose Automatic or HTTP/1.1 only for an http:// URL.");
            }

            if (Unsupported(request) is CodeUnsupported unsupported)
            {
                string language = request.Language switch
                {
                    CodeLanguage.PowerShell => "PowerShell",
                    CodeLanguage.CSharp => "C#",
                    _ => "Python",
                };
                return Refused(
                    CodeExportCodes.Unsupported,
                    $"{language} code is not available with {Described(unsupported)}: it is not known to send the " +
                        "request as XMAT does.");
            }

            if (length > 0 && string.Equals(HttpMethod.Parse(draft.Method).Method, "HEAD", StringComparison.Ordinal))
            {
                return Refused(
                    CodeExportCodes.HeadBody,
                    "A HEAD request with a body cannot be exported as code: an HTTP client sends HEAD without one.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            HttpRequestMessage message;
            try
            {
                message = draft.CreateRequest(Array.Empty<byte>());
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                return Refused(ReplayOperation.RequestInvalidCode, exception.Message);
            }

            using (message)
            {
                if (!message.Headers.NonValidated.Concat(message.Content.Headers.NonValidated)
                        .All(header => header.Value.All(RequestReplayDraft.IsSendableHeaderValue)))
                {
                    return Refused(
                        ReplayOperation.RequestInvalidCode, "Header values can only be sent as ASCII characters.");
                }

                Uri uri = message.RequestUri;
                ImmutableArray<CodeHeader> requestHeaders = Headers(message.Headers);
                ImmutableArray<CodeHeader> contentHeaders = Headers(message.Content.Headers);
                cancellationToken.ThrowIfCancellationRequested();
                byte[] body = length == 0 ? Array.Empty<byte>() : draft.GetBodyBytes().AsSpan().ToArray();
                cancellationToken.ThrowIfCancellationRequested();
                return OperationResult<CodeExport>.Success(new CodeExport(
                    request.Language,
                    HttpMethod.Parse(message.Method.Method).Method,
                    uri.AbsoluteUri,
                    uri.Scheme == Uri.UriSchemeHttps,
                    uri.IdnHost,
                    uri.Port,
                    uri.PathAndQuery,
                    Authority(uri),
                    transport.HttpVersion,
                    requestHeaders,
                    contentHeaders,
                    body,
                    Convert.ToHexString(SHA256.HashData(body))));
            }
        }

        private static ImmutableArray<CodeHeader> Headers(HttpHeaders headers) =>
            headers.NonValidated
                .Where(header => !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                .Select(header => new CodeHeader(header.Key, header.Value.ToString()))
                .ToImmutableArray();

        private static string Authority(Uri uri)
        {
            string host = uri.HostNameType == UriHostNameType.IPv6 ? "[" + uri.IdnHost + "]" : uri.IdnHost;
            return uri.IsDefaultPort ? host : host + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        }

        private static string Described(CodeUnsupported unsupported) => unsupported switch
        {
            CodeUnsupported.Http2Exact => "HTTP/2 only",
            CodeUnsupported.Http2Negotiated => "Automatic over HTTPS, which XMAT can send as HTTP/2",
            CodeUnsupported.ConnectTo => "a connection to another endpoint",
            CodeUnsupported.ManagedRoute => "an active XMAT-managed proxy route",
            CodeUnsupported.Proxy => "a proxy",
            CodeUnsupported.ClientCertificate => "a client certificate",
            CodeUnsupported.WindowsAuth => "Windows authentication",
            CodeUnsupported.Redirects => "following redirects",
            CodeUnsupported.NumberedUrl => "a numbered URL",
            _ => "a raw request",
        };

        private static OperationResult<CodeExport> Refused(string code, string message) =>
            OperationResult<CodeExport>.Failure(
                OperationOutcome.InvalidInput,
                new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
    }
}