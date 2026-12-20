// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.AgentAccess
{
    // Policy-only, side-effect-free replay checks. Routes are observed, never acquired.
    // Replies expose no request, target, or hash of either.
    internal sealed partial class AgentDataApplication
    {
        internal const int MaximumPreviewBodyBytes = 256 * 1024;
        internal const int MaximumPreviewRequestBytes = 256 * 1024;

        private const string PreviewedState = "previewed";
        private const string InsufficientState = "insufficientProjectedData";
        private const string InvalidState = "invalid";
        private const string PreviewNotApplicable = "notApplicable";
        private const string PreviewUnknown = "unknown";
        private const string PreviewDeferred = "deferred";
        private const string OptionsInvalidCode = "replay.options.invalid";
        private const string PlanTooLargeCode = "replay.plan.too-large";
        private const string IncludeTemplateEncoding = "includeTemplate";

        private static readonly string[] ProjectedUndetermined = ["requestValidity", "unsafeMethod", "originChange", "transport"];

        private static readonly (ReplayPreviewConsents Consent, string Name)[] ConsentCategories =
        [
            (ReplayPreviewConsents.UnsafeMethod, "unsafeMethod"),
            (ReplayPreviewConsents.Raw, "raw"),
            (ReplayPreviewConsents.ConnectTo, "connectTo"),
            (ReplayPreviewConsents.Proxy, "proxy"),
            (ReplayPreviewConsents.ManagedProxy, "managedProxy"),
            (ReplayPreviewConsents.ClientCertificate, "clientCertificate"),
            (ReplayPreviewConsents.WindowsAuth, "windowsAuth"),
        ];

        // Replies expose allow-listed refusal codes, never diagnostic messages.
        private static readonly HashSet<string> PreviewRefusals = new(StringComparer.Ordinal)
        {
            OptionsInvalidCode, PlanTooLargeCode, ReplayOperation.SequenceInvalidCode, ReplayOperation.RequestInvalidCode,
            ReplayOperation.ControlHeaderCode, ReplayDestination.ScopedIpv6Code, ReplayOperation.PreviewBaselineRequiredCode,
            ReplayOperation.ManagedRouteInvalidCode, ReplayOperation.ManagedRouteUnsupportedCode,
            ReplayOperation.ManagedRouteScopeCode, ReplayOperation.ProxyConnectToCode, ReplayOperation.ClientCertificateProxyCode,
            ReplayOperation.WindowsAuthProxyCode, ReplayOperation.WindowsAuthConnectToCode, ReplayOperation.Http2HttpsCode,
            ReplayOperation.ConnectToDeniedCode, ReplayOperation.ConnectToHttpsCode, ReplayOperation.ConnectToOriginCountCode,
            ReplayOperation.ClientCertificateHttpsCode, ReplayOperation.WindowsAuthHttpsCode,
            ReplayOperation.ClientCertificateOriginInvalidCode, ReplayOperation.WindowsAuthOriginInvalidCode,
            ReplayOperation.ClientCertificateOriginCountCode, ReplayOperation.WindowsAuthOriginCountCode,
            ReplayOperation.WindowsAuthHttp2Code, ReplayOperation.WindowsAuthAuthorizationCode,
            RawCodes.InputTooLarge, RawCodes.Invalid, RawCodes.Method, RawCodes.Target, RawCodes.Version, RawCodes.DuplicateField,
            RawCodes.Host, RawCodes.Connection, RawCodes.Expect, RawCodes.Upgrade, RawCodes.Trailer, RawCodes.Framing,
            RawCodes.BodyNotAllowed, RawCodes.FixContentLength, RawCodes.Changed, RawCodes.TargetDenied, RawCodes.Proxy,
            RawCodes.ClientCert, RawCodes.WindowsAuth, RawCodes.HttpVersion, RawCodes.Redirects, RawCodes.UnsupportedOption,
            IncludeCodes.Malformed, IncludeCodes.NoTokens, IncludeCodes.TooMany, IncludeCodes.Unauthorized,
        };

        // Recheck required source permissions around awaits; caller cancellation wins within the bounded deadline.
        internal async Task<JsonElement> PreviewReplayAsync(
            AgentSession session, JsonElement request, CancellationToken cancellationToken)
        {
            DemandAccepting();
            if (Runtime.Policy == null)
                throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
            var application = new AgentPermission(AgentCapability.SummaryRead, AgentScope.Application);
            Runtime.Demand(session, application);
            using var deadline = new CancellationTokenSource(ReplaySummaryDeadline(session), Clock);
            using var previewing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            {
                previewing.Token.ThrowIfCancellationRequested();
                var admitted = new PreviewReader(previewing.Token).Read(request);
                admitted = await ResolveIncludesAsync(admitted, previewing.Token);
                return await PreviewAsync(session, admitted, application, previewing.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AgentAccessException(
                    deadline.IsCancellationRequested ? AgentAccessError.QueryTimeout : AgentAccessError.OperationUnavailable);
            }
        }

        private async Task<JsonElement> PreviewAsync(
            AgentSession session, PreviewRequest request, AgentPermission application, CancellationToken cancellationToken)
        {
            var managed = request.Route.Managed;
            var permissions = new List<AgentPermission> { application };
            if (request.Projected != null)
                permissions.Add(Summary(request.Projected.SourceId));
            if (managed != null)
                permissions.Add(Summary(managed.SourceId));
            var required = permissions.ToArray();
            Runtime.Demand(session, required);
            if (request.Projected != null)
                CheckProjectedRecord(session, request.Projected);
            ManagedReplayRouteObservation observed = null;
            if (managed != null)
            {
                observed = await ObserveRouteAsync(managed, cancellationToken);
                RevalidatePreview(session, required, request.Projected);
            }
            var reply = EvaluatePreview(request, observed, cancellationToken);
            // Reobserve before publication so stale route state is never described as current.
            if (managed != null && await ObserveRouteAsync(managed, cancellationToken) != observed)
                throw new AgentAccessException(AgentAccessError.SourceChanged);
            // Give cancellation one final check before publication.
            cancellationToken.ThrowIfCancellationRequested();
            RevalidatePreview(session, required, request.Projected);
            return reply;
        }

        // An includeTemplate body is resolved as the composer and xmat resolve one (RequestIncludeOperation), from its
        // supplied entries only: each token takes the entry that its path names, in any case, and nothing is read from
        // a disk. A template that cannot be resolved is invalid with its code, and one or a resolved body over the
        // bound is refused.
        private static async Task<PreviewRequest> ResolveIncludesAsync(
            PreviewRequest request, CancellationToken cancellationToken)
        {
            if (request.Parsed?.Template is not PreviewIncludeTemplate template)
                return request;
            if (!template.Parse.Succeeded)
                return Unresolved(request, template.Parse.Code);
            var contents = template.Contents;
            var resolved = await new RequestIncludeOperation().ExecuteAsync(
                new RequestIncludeRequest(
                    template.Parse.Template,
                    template.Paths,
                    (path, maxBytes, _) => Task.FromResult(contents[path].LongLength > maxBytes
                        ? ReplayBodyRead.Failed(IncludeCodes.TooLarge)
                        : new ReplayBodyRead(contents[path], null)),
                    MaximumPreviewBodyBytes),
                OperationContext.None,
                cancellationToken);
            if (resolved.Outcome == OperationOutcome.Cancelled)
                throw new OperationCanceledException(cancellationToken);
            if (!resolved.Succeeded)
                return Unresolved(request, resolved.Diagnostics[0].Code);
            var body = resolved.Value;
            var parsed = request.Parsed;
            parsed.Draft.SetBodyBytes(body.TakeBody());
            var includes = new PreviewIncludes(body.Tokens, body.Files.Length);
            return request with { Parsed = parsed with { BodyBytes = body.Length, Includes = includes } };
        }

        // A template that is too large is over the request's bounds; any other is invalid with its code.
        private static PreviewRequest Unresolved(PreviewRequest request, string code) => code == IncludeCodes.TooLarge
            ? throw new AgentAccessException(AgentAccessError.LimitExceeded)
            : request with { Parsed = request.Parsed with { Code = code } };

        private void RevalidatePreview(AgentSession session, AgentPermission[] permissions, PreviewProjected projected)
        {
            DemandAccepting();
            Runtime.Demand(session, permissions);
            if (projected != null)
                CheckProjectedRecord(session, projected);
        }

        // Projected records must match owned result/source/snapshot/epoch exactly; raw details are never read.
        private void CheckProjectedRecord(AgentSession session, PreviewProjected projected)
        {
            var entry = GetEntry(session, projected.ResultId);
            using var lease = Use(entry, false);
            var result = entry.Result;
            if (result.Kind != CaptureDataKind.WebProxy)
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            if (entry.SourceId != projected.SourceId || result.SnapshotId != projected.SnapshotId ||
                (projected.CaptureEpoch is long epoch && result.CaptureEpoch != epoch))
                throw new AgentAccessException(AgentAccessError.SourceChanged);
            if (projected.RowOffset < 0 || projected.RowOffset >= result.Records.Count)
                throw new AgentAccessException(AgentAccessError.OperationNotFound);
        }

        private async Task<ManagedReplayRouteObservation> ObserveRouteAsync(
            ManagedReplayRouteQuery query, CancellationToken cancellationToken)
        {
            var observer = RouteObserver ?? throw new AgentAccessException(AgentAccessError.OperationUnavailable);
            ManagedReplayRouteObservation observation;
            try
            {
                observation = await observer.ObserveAsync(query, cancellationToken);
            }
            catch (CaptureDataException exception)
            {
                throw DetailFailure(exception);
            }
            // Only the capture that was asked about, at the revision that was expected, is described.
            if (observation == null || observation.CaptureId != query.CaptureId || !Enum.IsDefined(observation.Availability) ||
                (query.ExpectedCaptureRevision is long revision && observation.CaptureRevision != revision))
                throw new AgentAccessException(AgentAccessError.SourceChanged);
            return observation;
        }

        private JsonElement EvaluatePreview(
            PreviewRequest request, ManagedReplayRouteObservation observed, CancellationToken cancellationToken)
        {
            var options = request.Options;
            var route = request.Route;
            var transport = new ReplayPreviewTransportIntent(
                request.HttpVersion, route.ConnectTo, route.Proxy, route.Managed != null, route.ClientCertificate,
                route.WindowsAuth);
            var projected = request.Projected;
            var bodyEncoding = PreviewUnknown;
            long? bodyBytes = null;
            ReplayPreviewSummary summary = null;
            string code = null;
            if (projected != null)
            {
                if (!options.IsValid)
                    code = OptionsInvalidCode;
            }
            else if (request.Raw is { } raw)
            {
                bodyEncoding = "raw";
                var admitted = RawRequest.FromBytes(raw.Target, raw.Request, raw.FixContentLength, cancellationToken);
                if (admitted.Image is { } image)
                {
                    // The bound is the request's as it would be sent, also once Fix Content-Length wrote a longer length.
                    if (image.Length > MaximumPreviewRequestBytes)
                        throw new AgentAccessException(AgentAccessError.LimitExceeded);
                    bodyBytes = image.EntityLength;
                    (summary, code) = Outcome(ReplayPreview.PreviewIntent(
                        ReplaySource.FromRaw(image, global::XMAT.DataAbstractionLayer.CaptureTextSource.Literal),
                        options, request.Unconditional, transport, cancellationToken));
                }
                else
                {
                    code = admitted.Code;
                }
            }
            else if (request.Parsed.Code is { } refused)
            {
                // An include template that could not be resolved has no body to check.
                bodyEncoding = request.Parsed.Encoding;
                code = refused;
            }
            else
            {
                var parsed = request.Parsed;
                bodyEncoding = parsed.Encoding;
                bodyBytes = parsed.BodyBytes;
                (summary, code) = Outcome(ReplayPreview.PreviewIntent(
                    parsed.Sequence == null
                        ? ReplaySource.FromDraft(parsed.Draft)
                        : ReplaySource.FromTemplate(parsed.Draft, parsed.Sequence),
                    options, request.Unconditional, transport, cancellationToken));
            }

            if (code != null && !PreviewRefusals.Contains(code))
                code = ReplayOperation.RequestInvalidCode;
            var state = summary != null ? PreviewedState : code != null ? InvalidState : InsufficientState;
            var described = code == null;
            var version = summary?.HttpVersion ?? transport.Effective.HttpVersion;
            var consents = summary?.Consents ?? (described ? transport.Effective.Consents : ReplayPreviewConsents.None);
            return AgentJson.Encode(new PreviewReply(
                State: state,
                Code: code,
                Sends: summary?.Sends,
                Sequence: summary != null && request.Parsed?.Sequence is { } sequence
                    ? new PreviewSequence(sequence.Start, sequence.End, sequence.Width, sequence.Count)
                    : null,
                UnsafeMethod: summary?.UsesUnsafeMethod,
                OriginChange: projected != null ? PreviewUnknown : PreviewNotApplicable,
                RequiredConsents: ConsentNames(consents),
                UndeterminedChecks: state == InsufficientState ? ProjectedUndetermined : [],
                HttpVersion: described ? ReplayTransportOptions.VersionName(version) : null,
                MaxRedirects: described ? options.MaxRedirects : null,
                TimeoutSeconds: described ? (int)options.EffectiveTimeout.TotalSeconds : null,
                ResponseLimitBytes: described ? options.MaxResponseBytes : null,
                Verification: new PreviewVerification(options.Verify, projected != null ? PreviewUnknown : PreviewNotApplicable),
                Body: new PreviewBody(bodyEncoding, bodyBytes, projected == null, request.Parsed?.Includes),
                Route: new PreviewRouteReply(route.Kind, observed == null ? null : new PreviewObservation(
                    observed.CaptureId, observed.CaptureRevision, observed.CaptureEpoch, observed.ObservedRunId,
                    AvailabilityName(observed.Availability))),
                Binding: projected != null
                    ? new PreviewBinding("projectedRecord", null, projected.ResultId, projected.RowOffset,
                        projected.SourceId, projected.SnapshotId, projected.CaptureEpoch)
                    : new PreviewBinding("candidate", request.Raw != null ? "raw" : "parsed", null, null, null, null, null),
                ExecutionChecks: ExecutionChecks(route, observed)));
        }

        private static (ReplayPreviewSummary Summary, string Code) Outcome(OperationResult<ReplayPreviewSummary> result) =>
            result.Succeeded
                ? (result.Value, (string)null)
                : ((ReplayPreviewSummary)null,
                    result.Diagnostics.Count > 0 ? result.Diagnostics[0].Code : ReplayOperation.RequestInvalidCode);

        private static string[] ConsentNames(ReplayPreviewConsents consents)
        {
            var names = new List<string>();
            foreach (var (consent, name) in ConsentCategories)
            {
                if ((consents & consent) != 0)
                    names.Add(name);
            }
            return names.ToArray();
        }

        // Preview never claims execution-only lease, listener, credential, TLS, or network checks passed.
        private static PreviewCheck[] ExecutionChecks(PreviewRoute route, ManagedReplayRouteObservation observed)
        {
            var managed = route.Managed == null ? PreviewNotApplicable :
                observed?.Availability == ManagedReplayObservedAvailability.Unobservable ? "unobservable" : PreviewDeferred;
            return
            [
                new PreviewCheck("routeBinding", managed),
                new PreviewCheck("selfLoop", managed),
                new PreviewCheck("credentials", route.ClientCertificate || route.WindowsAuth ? PreviewDeferred : PreviewNotApplicable),
                new PreviewCheck("tlsNetworkReachability", PreviewDeferred),
            ];
        }

        private static string AvailabilityName(ManagedReplayObservedAvailability availability) => availability switch
        {
            ManagedReplayObservedAvailability.Available => "available",
            ManagedReplayObservedAvailability.Unavailable => "unavailable",
            ManagedReplayObservedAvailability.StaleRun => "staleRun",
            ManagedReplayObservedAvailability.IneligibleListener => "ineligibleListener",
            ManagedReplayObservedAvailability.Unobservable => "unobservable",
            _ => throw new AgentAccessException(AgentAccessError.SourceChanged),
        };

        // Strict closed JSON shapes: exact names/types, no duplicates/coercion,
        // canonical nonempty GUIDs, and pre-allocation bounds.
        private sealed partial class PreviewReader(CancellationToken cancellationToken)
        {
            // What would end a header's line, or its name: such a header is refused, never joined into header text.
            private static readonly SearchValues<char> NameBreaks = SearchValues.Create("\r\n\0:");
            private static readonly SearchValues<char> ValueBreaks = SearchValues.Create("\r\n\0");

            internal PreviewRequest Read(JsonElement value)
            {
                try
                {
                    return ReadRequest(value);
                }
                catch (InvalidOperationException exception) when (exception is not AgentAccessException)
                {
                    // Text that JSON escapes as invalid UTF-16.
                    throw Invalid();
                }
            }

            private PreviewRequest ReadRequest(JsonElement value)
            {
                var request = Members(value, "candidate", "projectedRecord", "options", "route");
                var candidate = Optional(request, "candidate");
                var reference = Optional(request, "projectedRecord");
                if (candidate.HasValue == reference.HasValue)
                    throw Invalid();
                PreviewParsed parsed = null;
                PreviewRaw raw = null;
                if (candidate is JsonElement supplied)
                {
                    var kinds = Members(supplied, "parsed", "raw");
                    var composed = Optional(kinds, "parsed");
                    var prepared = Optional(kinds, "raw");
                    if (composed.HasValue == prepared.HasValue)
                        throw Invalid();
                    if (composed is JsonElement composedValue)
                        parsed = Parsed(composedValue);
                    if (prepared is JsonElement preparedValue)
                        raw = Raw(preparedValue);
                }

                var projected = reference is JsonElement record ? Projected(record) : null;
                var (options, unconditional, version) = Options(Optional(request, "options"), raw != null);
                return new PreviewRequest(parsed, raw, projected, options, unconditional, version, Route(Required(request, "route")));
            }

            private PreviewParsed Parsed(JsonElement value)
            {
                var members = Members(value, "method", "url", "headers", "body", "sequence");
                var method = ReadText(Required(members, "method"));
                var url = ReadText(Required(members, "url"));
                var headers = Required(members, "headers");
                var body = Members(Required(members, "body"), "encoding", "value", "includes");
                var encoding = ReadText(Required(body, "encoding"));
                var content = Required(body, "value");
                var includes = Optional(body, "includes");
                ReplaySequence sequence = null;
                if (Optional(members, "sequence") is JsonElement numbers && !ReplaySequence.TryParse(ReadText(numbers), out sequence))
                    throw Invalid();
                if (headers.ValueKind != JsonValueKind.Array ||
                    encoding is not ("utf8" or "base64" or IncludeTemplateEncoding) ||
                    content.ValueKind != JsonValueKind.String ||
                    includes.HasValue != (encoding == IncludeTemplateEncoding))
                    throw Invalid();
                if (method.Length > RequestFileLimits.MaxMethodChars || url.Length > RequestFileLimits.MaxUrlChars ||
                    headers.GetArrayLength() > RequestFileLimits.MaxHeaders)
                    throw Limit();
                var draft = new RequestReplayDraft { Method = method, Url = url, HeadersText = HeaderText(headers) };
                long bytes;
                PreviewIncludeTemplate template = null;
                if (encoding == "base64")
                {
                    var decoded = Base64(ReadText(content), MaximumPreviewBodyBytes);
                    bytes = decoded.Length;
                    draft.SetBodyBytes(decoded);
                }
                else
                {
                    // Count decoded UTF-8 from the token before materializing text.
                    bytes = RequestFileReader.DecodedUtf8Length(JsonMarshal.GetRawUtf8Value(content)[1..^1]);
                    if (bytes > MaximumPreviewBodyBytes)
                        throw Limit();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (includes is JsonElement entries)
                        template = Template(ReadText(content), entries);
                    else
                        draft.BodyText = ReadText(content);
                }
                return new PreviewParsed(draft, sequence, encoding, bytes, template);
            }

            // An includeTemplate body: its text, parsed as the composer and xmat parse a template, and its entries,
            // every one of which counts against the bound, used or not. An entry's path is a key that tokens are
            // matched to, in any case, never opened or looked up, whatever it names.
            private PreviewIncludeTemplate Template(string text, JsonElement value)
            {
                if (value.ValueKind != JsonValueKind.Array)
                    throw Invalid();
                if (value.GetArrayLength() > IncludeTemplate.MaxFiles)
                    throw Limit();
                var contents = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                var paths = new List<string>();
                long remaining = MaximumPreviewBodyBytes;
                foreach (var entry in value.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fields = Members(entry, "path", "contentBase64");
                    var path = ReadText(Required(fields, "path"));
                    var encoded = ReadText(Required(fields, "contentBase64"));
                    if (!IncludeTemplate.IsValidPath(path))
                        throw Invalid();
                    var decoded = Base64(encoded, (int)remaining);
                    if (!contents.TryAdd(path, decoded))
                        throw Invalid();
                    remaining -= decoded.Length;
                    paths.Add(path);
                }
                var parse = IncludeTemplate.Parse(text, cancellationToken);
                return new PreviewIncludeTemplate(parse, paths, contents);
            }

            // Bound ordered repeated headers as decoded UTF-8 before joining them.
            private string HeaderText(JsonElement headers)
            {
                var text = new StringBuilder();
                long bytes = 0;
                var first = true;
                foreach (var header in headers.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fields = Members(header, "name", "value");
                    var name = ReadText(Required(fields, "name"));
                    var value = ReadText(Required(fields, "value"));
                    if (name.AsSpan().ContainsAny(NameBreaks) || value.AsSpan().ContainsAny(ValueBreaks))
                        throw Invalid();
                    bytes += (first ? 0 : 2) + Encoding.UTF8.GetByteCount(name) + 2 + Encoding.UTF8.GetByteCount(value);
                    if (bytes > RequestFileLimits.MaxHeaderBytes)
                        throw Limit();
                    if (!first)
                        text.Append("\r\n");
                    text.Append(name).Append(": ").Append(value);
                    first = false;
                }
                return text.ToString();
            }

            private PreviewRaw Raw(JsonElement value)
            {
                var members = Members(value, "targetOrigin", "requestBase64", "fixContentLength");
                var origin = ReadText(Required(members, "targetOrigin"));
                var encoded = ReadText(Required(members, "requestBase64"));
                var fix = Optional(members, "fixContentLength") is JsonElement flag && ReadFlag(flag);
                if (!ReplayRawTarget.TryParse(origin, out var target))
                    throw Invalid();
                return new PreviewRaw(target, Base64(encoded, MaximumPreviewRequestBytes), fix);
            }

            private PreviewProjected Projected(JsonElement value)
            {
                var members = Members(
                    value, "resultId", "rowOffset", "expectedSourceId", "expectedSnapshotId", "expectedCaptureEpoch");
                return new PreviewProjected(
                    ReadGuid(Required(members, "resultId")),
                    ReadInt(Required(members, "rowOffset")),
                    ReadGuid(Required(members, "expectedSourceId")),
                    ReadGuid(Required(members, "expectedSnapshotId")),
                    Optional(members, "expectedCaptureEpoch") is JsonElement epoch ? ReadLong(epoch) : null);
            }

            // Use ReplayOptions defaults; verifyDiff implies verify and conflicts with explicit false.
            private (ReplayOptions Options, bool Unconditional, ReplayHttpVersion Version) Options(
                JsonElement? value, bool raw)
            {
                var members = value is JsonElement given
                    ? Members(given, "repeat", "parallelism", "timeoutSeconds", "maxResponseBytes", "maxRedirects", "verify",
                        "verifyDiff", "unconditional", "httpVersion")
                    : new Dictionary<string, JsonElement>();
                var defaults = ReplayOptions.Default;
                var verifyDiff = Optional(members, "verifyDiff") is JsonElement diff && ReadFlag(diff);
                var version = raw ? ReplayHttpVersion.Http11 : ReplayHttpVersion.Auto;
                if (Optional(members, "httpVersion") is JsonElement asked &&
                    !ReplayTransportOptions.TryParseVersion(ReadText(asked), out version))
                    throw Invalid();
                var options = defaults with
                {
                    Repeat = Optional(members, "repeat") is JsonElement repeat ? ReadInt(repeat) : defaults.Repeat,
                    Parallelism = Optional(members, "parallelism") is JsonElement parallelism
                        ? ReadInt(parallelism) : defaults.Parallelism,
                    Timeout = Optional(members, "timeoutSeconds") is JsonElement seconds
                        ? TimeSpan.FromSeconds(ReadInt(seconds)) : defaults.Timeout,
                    MaxResponseBytes = Optional(members, "maxResponseBytes") is JsonElement limit
                        ? ReadLong(limit) : defaults.MaxResponseBytes,
                    MaxRedirects = Optional(members, "maxRedirects") is JsonElement redirects
                        ? ReadInt(redirects) : defaults.MaxRedirects,
                    Verify = Optional(members, "verify") is JsonElement verify ? ReadFlag(verify) : verifyDiff,
                    VerifyDiff = verifyDiff,
                };
                var unconditional = Optional(members, "unconditional") is JsonElement edit && ReadFlag(edit);
                return (options, unconditional, version);
            }

            private PreviewRoute Route(JsonElement value)
            {
                var members = Members(value, "kind", "connectTo", "proxy", "managedCapture", "clientCertificateConfigured",
                    "windowsAuthConfigured");
                var kind = ReadText(Required(members, "kind"));
                var connectTo = Optional(members, "connectTo");
                var proxy = Optional(members, "proxy");
                var managed = Optional(members, "managedCapture");
                if (kind is not ("direct" or "connectTo" or "explicitProxy" or "managed") ||
                    connectTo.HasValue != (kind == "connectTo") || proxy.HasValue != (kind == "explicitProxy") ||
                    managed.HasValue != (kind == "managed"))
                    throw Invalid();
                ReplayConnectTo endpoint = null;
                if (connectTo is JsonElement address && !ReplayConnectTo.TryParse(ReadText(address), out endpoint))
                    throw Invalid();
                ReplayProxy upstream = null;
                if (proxy is JsonElement url && !ReplayProxy.TryParse(ReadText(url), out upstream))
                    throw Invalid();
                ManagedReplayRouteQuery capture = null;
                if (managed is JsonElement target)
                {
                    var fields = Members(target, "sourceId", "captureId", "expectedCaptureRevision", "expectedRunId");
                    capture = new ManagedReplayRouteQuery(
                        ReadGuid(Required(fields, "sourceId")),
                        ReadGuid(Required(fields, "captureId")),
                        Optional(fields, "expectedCaptureRevision") is JsonElement revision ? ReadLong(revision) : null,
                        Optional(fields, "expectedRunId") is JsonElement run ? ReadGuid(run) : null);
                }
                return new PreviewRoute(
                    kind,
                    endpoint,
                    upstream,
                    capture,
                    Optional(members, "clientCertificateConfigured") is JsonElement certificate && ReadFlag(certificate),
                    Optional(members, "windowsAuthConfigured") is JsonElement windows && ReadFlag(windows));
            }

            // Require canonical padded Base64 without whitespace and bound decoded length before decoding.
            private byte[] Base64(string text, int maximum)
            {
                if (text.Length % 4 != 0)
                    throw Invalid();
                var padding = text.EndsWith("==", StringComparison.Ordinal) ? 2 : text.EndsWith('=') ? 1 : 0;
                var length = (long)text.Length / 4 * 3 - padding;
                if (length > maximum)
                    throw Limit();
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = new byte[length];
                if (!Convert.TryFromBase64String(text, bytes, out var written) || written != length)
                    throw Invalid();
                return bytes;
            }

            private Dictionary<string, JsonElement> Members(JsonElement value, params string[] names)
            {
                if (value.ValueKind != JsonValueKind.Object)
                    throw Invalid();
                var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var member in value.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // A member given twice is refused here, before either of its values is read.
                    if (Array.IndexOf(names, member.Name) < 0 || !members.TryAdd(member.Name, member.Value))
                        throw Invalid();
                }
                return members;
            }

            private static JsonElement Required(Dictionary<string, JsonElement> members, string name) =>
                Optional(members, name) ?? throw Invalid();

            private static JsonElement? Optional(Dictionary<string, JsonElement> members, string name) =>
                members.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

            private static string ReadText(JsonElement value) =>
                value.ValueKind == JsonValueKind.String ? value.GetString() : throw Invalid();

            private static bool ReadFlag(JsonElement value) => value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw Invalid(),
            };

            private static int ReadInt(JsonElement value) =>
                value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : throw Invalid();

            private static long ReadLong(JsonElement value) =>
                value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : throw Invalid();

            private static Guid ReadGuid(JsonElement value) =>
                Guid.TryParseExact(ReadText(value), "D", out var id) && id != Guid.Empty ? id : throw Invalid();

            private static AgentAccessException Invalid() => new(AgentAccessError.InvalidRequest);

            private static AgentAccessException Limit() => new(AgentAccessError.LimitExceeded);
        }

        private sealed record PreviewRequest(
            PreviewParsed Parsed, PreviewRaw Raw, PreviewProjected Projected, ReplayOptions Options, bool Unconditional,
            ReplayHttpVersion HttpVersion, PreviewRoute Route);

        private sealed record PreviewParsed(
            RequestReplayDraft Draft, ReplaySequence Sequence, string Encoding, long BodyBytes,
            PreviewIncludeTemplate Template = null, PreviewIncludes Includes = null, string Code = null);

        // An includeTemplate body as read: the template, or why it is not one, and its entries' paths, in the order
        // given, with their contents by path, in any case.
        private sealed record PreviewIncludeTemplate(
            IncludeTemplateParse Parse, IReadOnlyList<string> Paths, IReadOnlyDictionary<string, byte[]> Contents);

        private sealed record PreviewRaw(ReplayRawTarget Target, byte[] Request, bool FixContentLength);

        private sealed record PreviewProjected(Guid ResultId, int RowOffset, Guid SourceId, Guid SnapshotId, long? CaptureEpoch);

        private sealed record PreviewRoute(
            string Kind, ReplayConnectTo ConnectTo, ReplayProxy Proxy, ManagedReplayRouteQuery Managed,
            bool ClientCertificate, bool WindowsAuth);

        private sealed record PreviewReply(
            string State, string Code, int? Sends, PreviewSequence Sequence, bool? UnsafeMethod, string OriginChange,
            IReadOnlyList<string> RequiredConsents, IReadOnlyList<string> UndeterminedChecks, string HttpVersion,
            int? MaxRedirects, int? TimeoutSeconds, long? ResponseLimitBytes, PreviewVerification Verification,
            PreviewBody Body, PreviewRouteReply Route, PreviewBinding Binding, IReadOnlyList<PreviewCheck> ExecutionChecks);

        private sealed record PreviewSequence(long Start, long End, int Width, int Count);

        private sealed record PreviewVerification(bool Requested, string Baseline);

        // Includes only for an includeTemplate body that was resolved: how many tokens and files resolved it.
        private sealed record PreviewBody(
            string Encoding,
            long? Bytes,
            bool Complete,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PreviewIncludes Includes = null);

        // Uses counts the tokens: the reply's projection zeroes a number whose field name suggests a secret, as tokens
        // does.
        private sealed record PreviewIncludes(int Uses, int Files);

        private sealed record PreviewRouteReply(string Kind, PreviewObservation Observation);

        private sealed record PreviewObservation(
            Guid CaptureId, long CaptureRevision, long CaptureEpoch, Guid? ObservedRunId, string Availability);

        private sealed record PreviewBinding(
            string Kind, string Candidate, Guid? ResultId, int? RowOffset, Guid? SourceId, Guid? SnapshotId,
            long? CaptureEpoch);

        private sealed record PreviewCheck(string Kind, string State);
    }
}
