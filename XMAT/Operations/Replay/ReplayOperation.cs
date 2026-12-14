// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Analysis;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Replay
{
    // Reissues captured requests, or sends a composed one, for the GUI and xmat.exe. Everything is checked before anything
    // is sent: the selection, the edits, every request's validity, how the requests may reach the server and the safety
    // policy, under which a method that can change server state, captured headers going to another origin, a connection
    // to another endpoint than the URL's host, sending through a proxy, or a client certificate, which only the one origin
    // that the caller names may receive, needs the caller's permission. One failed check fails the run with InvalidInput
    // and nothing is sent. Only then is a client certificate looked up and its key checked (ReplayCertificateResolver),
    // which can refuse the run too. Then every selected request is sent once per iteration, in order, or up to
    // Parallelism at a time. Each send is a result whether it got a response or not, so a run that was not cancelled
    // succeeds once every send is done.
    internal sealed class ReplayOperation : IOperation<ReplayRequest, ReplayResult>
    {
        internal const string SkippedCode = "replay.request.skipped";
        internal const string RequestInvalidCode = "replay.request.invalid";
        internal const string RequestMalformedCode = "replay.request.malformed";
        internal const string RequestMalformedMessage = "A selected request in the capture is malformed.";
        internal const string VerifySkippedCode = "replay.verify.skipped";
        internal const string SequenceInvalidCode = "replay.sequence.invalid";
        internal const string ControlHeaderCode = ReplayControlHeaders.Code;
        internal const string Http2HttpsCode = "replay.http-version.https-required";
        internal const string ConnectToDeniedCode = "replay.connect-to.target-denied";
        internal const string ConnectToHttpsCode = "replay.connect-to.https-required";
        internal const string ConnectToOriginCountCode = "replay.connect-to.origin-count";
        internal const string ConnectToPolicyCode = "replay.policy.connect-to";
        internal const string ProxyConnectToCode = "replay.proxy.connect-to";
        internal const string ProxyPolicyCode = "replay.policy.proxy";
        internal const string ManagedRouteInvalidCode = "replay.managed-route.invalid";
        internal const string ManagedRouteLoopCode = "replay.managed-route.loop";

        // Managed route ended or reached connection capacity.
        internal const string ManagedRouteClosedCode = "replay.managed-route.closed";
        internal const string ManagedRouteBusyCode = "replay.managed-route.busy";

        // Managed-route policy, scope, incompatible setting, and consent refusals.
        internal const string ManagedRouteRefusedCode = "replay.managed-route.refused";
        internal const string ManagedRouteScopeCode = "replay.managed-route.scope";
        internal const string ManagedRouteUnsupportedCode = "replay.managed-route.unsupported";
        internal const string ManagedRoutePolicyCode = "replay.policy.managed-route";
        internal const string ManagedRoutePolicyMessage =
            "Sending through a running XMAT capture records the whole of every request and its response in that " +
            "capture, headers and bodies included, and the capture's scripts, rules and breakpoints apply to " +
            "them. Sending through the capture was not allowed; nothing was sent.";
        internal const string ClientCertificateProxyCode = "replay.client-cert.proxy";
        internal const string ClientCertificateHttpsCode = "replay.client-cert.https-required";
        internal const string ClientCertificateOriginInvalidCode = "replay.client-cert.origin-invalid";
        internal const string ClientCertificateOriginCountCode = "replay.client-cert.origin-count";
        internal const string ClientCertificatePolicyCode = "replay.policy.client-cert";
        internal const string WindowsAuthProxyCode = "replay.windows-auth.proxy";
        internal const string WindowsAuthConnectToCode = "replay.windows-auth.connect-to";
        internal const string WindowsAuthHttpsCode = "replay.windows-auth.https-required";
        internal const string WindowsAuthOriginInvalidCode = "replay.windows-auth.origin-invalid";
        internal const string WindowsAuthOriginCountCode = "replay.windows-auth.origin-count";
        internal const string WindowsAuthHttp2Code = "replay.windows-auth.http2";
        internal const string WindowsAuthAuthorizationCode = "replay.windows-auth.authorization-header";
        internal const string WindowsAuthPolicyCode = "replay.policy.windows-auth";

        // An XMAT capture without the text-format marker holds text that an older XMAT may have changed (Q): it is sent or
        // exported only as stored, once the caller accepts that for the run's capture file (ReplayOptions.AcceptStoredText),
        // and refused before any draft exists otherwise. Captures and drafts that the caller holds are refused whatever
        // the run accepts, until the GUI asks for a decision bound to their own source.
        internal const string StoredTextAmbiguousCode = "replay.capture-text.ambiguous";
        internal const string StoredTextAmbiguousExportCode = "capture.text.ambiguous-export";

        // The policy that a summary reports once AcceptStoredText let an unmarked capture's text be used as stored.
        internal const string AcceptedAsStoredPolicy = "acceptedAsStored";

        // Composed requests have no captured baseline for verification.
        internal const string PreviewBaselineRequiredCode = "replay.preview.baseline-required";

        private const string StoredTextAmbiguousMessage =
            "This unmarked XMAT capture requires --accept-stored-text before replay, or xmat mark-capture-text to create a " +
                "marked copy.";

        private const string StoredTextAmbiguousExportMessage =
            "This unmarked XMAT capture requires --accept-stored-text to export its stored text unchanged, or xmat " +
                "mark-capture-text to create a marked copy.";

        // The header that a request of a Windows-authentication run may not carry of its own.
        private static readonly string[] AuthorizationHeader = { "Authorization" };

        private static readonly ReplayEdits UnconditionalEdit = new(Unconditional: true);

        // The sender of a run that connects to the URL's host; the GUI's composer passes one over its pooled connections.
        internal Func<ReplaySender> SenderFactory { get; set; } = static () => new ReplaySender();

        // Handler-scoped transports use a private run sender, preventing pooled connection reuse across runs.
        internal Func<ReplaySenderSetup, ReplaySender> OwnSenderFactory { get; set; } =
            static setup => new ReplaySender(setup);

        // The native calls that resolve a run's client certificate; tests record or fail them.
        internal IReplayCertificateNative CertificateNative { get; set; } = ReplayCertificateNative.Instance;

        // Null except in tests: the trust of a run's own sender and of its client-certificate check, a new policy each time
        // (ReplaySenderSetup.ChainPolicyFactory).
        internal Func<X509ChainPolicy> ServerChainPolicyFactory { get; set; }

        internal Func<AnalyzeCaptureOperation> CaptureReaderFactory { get; set; } =
            static () => new AnalyzeCaptureOperation();

        // Verify decodes each body up to this size, or MaxResponseBytes if smaller; beyond it, bodies compare as stored.
        internal long MaxVerifyDecodedBytes { get; set; } = ReplayOptions.MaxVerifyDecodedBytes;

        // The ceilings of the verification differences (ReplayOptions.VerifyDiff); null for the defaults.
        internal VerifyDiffLimits VerifyDiffLimits { get; set; }

        // The expanded URLs of a sequence are kept until the run ends, so their total length is bounded.
        internal long MaxSequenceUrlCharacters { get; set; } = ReplayOptions.MaxSequenceUrlCharacters;

        // The sender of a raw run's requests: one per run, made from its connect-to endpoint and, in tests, the
        // server trust (ServerChainPolicyFactory). Every raw send has a connection of its own.
        internal Func<RawSenderSetup, RawSender> RawSenderFactory { get; set; } = static setup => new RawSender(setup);

        // Null except in tests: the SHA-256 that a raw run recomputes over its image before any other check
        // (replay.raw.changed), so a test can stand for an image that changed after it was checked.
        internal Func<RawRequestImage, CancellationToken, string> RawDigest { get; set; }

        // Null except in tests: awaited with the send's id after a raw send ends and before its result goes to the sink, so
        // a test can order a cancellation between them.
        internal Func<int, Task> RawSendEnded { get; set; }

        public async Task<OperationResult<ReplayResult>> ExecuteAsync(
            ReplayRequest request,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            PreparedRun prepared = await PrepareRunAsync(request, cancellationToken).ConfigureAwait(false);
            return prepared.Failure ??
                await ExecuteAsync(prepared, request.Sink, context, cancellationToken).ConfigureAwait(false);
        }

        // Freezes and checks one run without resolving a credential or making a sender. The command line can do this before
        // it reserves output, then execute this same prepared run after it has configured isolated storage.
        internal async Task<PreparedRun> PrepareRunAsync(ReplayRequest request, CancellationToken cancellationToken)
        {
            ReplayTransportOptions transport = request?.Options?.EffectiveTransport;
            CancellationToken runToken = cancellationToken;
            var diagnostics = new List<OperationDiagnostic>();
            try
            {
                using CancellationTokenSource routeCancellation = LinkManagedRoute(transport, cancellationToken);
                runToken = routeCancellation?.Token ?? cancellationToken;
                if (request?.Source == null)
                {
                    throw new ReplayInputException("replay.request.missing", "A replay source is required.");
                }

                ReplayOptions options = request.Options ?? ReplayOptions.Default;
                if (!options.IsValid)
                {
                    throw new ReplayInputException("replay.options.invalid", "The replay options are out of range.");
                }

                Prepared prepared = await Task.Run(
                    () => Prepare(request, options, diagnostics, runToken),
                    CancellationToken.None).ConfigureAwait(false);
                if (prepared.Failure != null)
                {
                    return PreparedRun.Failed(prepared.Failure);
                }

                return PreparedRun.Succeeded(prepared, options, diagnostics.ToArray());
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested)
            {
                return PreparedRun.Failed(Cancelled(transport, cancellationToken));
            }
            catch (ReplayInputException ex)
            {
                return PreparedRun.Failed(Failure(
                    OperationOutcome.InvalidInput, ex.Code, OperationDiagnosticSeverity.Error, ex.DiagnosticMessage));
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                return PreparedRun.Failed(Failure(
                    OperationOutcome.InternalError, "replay.internal", OperationDiagnosticSeverity.Error,
                    "Replay could not be completed because of an internal failure."));
            }
        }

        // Reissue's pre-confirmation admission, by each row's destination decision (ReplayDestination.ReadCaptureDestination),
        // which the run makes its URL from. Rows that CanReplay rejects are ignored because the run skips them. A malformed
        // destination among the rest, the decision's limit included, refuses the whole plan as the run's gathering would
        // (replay.request.malformed), before a scoped one, which the run's checks find only later; otherwise a scoped
        // destination refuses it (replay.destination.scoped-ipv6). Null when neither does. Only each row's destination
        // head and stored fields are read: no body, no URL and no sender is made.
        internal static OperationDiagnostic CheckCaptureDestinations(IEnumerable<ProxyConnectionModel> captures)
        {
            ArgumentNullException.ThrowIfNull(captures);
            bool scoped = false;
            foreach (ProxyConnectionModel capture in captures)
            {
                ArgumentNullException.ThrowIfNull(capture);
                if (!RequestReplayDraft.CanReplay(capture))
                {
                    continue;
                }

                CaptureDestination destination = ReplayDestination.ReadCaptureDestination(capture);
                if (destination.IsMalformed)
                {
                    return new OperationDiagnostic(
                        RequestMalformedCode, OperationDiagnosticSeverity.Error, RequestMalformedMessage);
                }

                scoped |= ReplayDestination.IsScopedIpv6(destination.Authority);
            }

            return scoped
                ? new OperationDiagnostic(
                    ReplayDestination.ScopedIpv6Code, OperationDiagnosticSeverity.Error, ReplayDestination.ScopedIpv6Message)
                : null;
        }

        // Executes one successful prepared run without gathering or reading its source again.
        internal async Task<OperationResult<ReplayResult>> ExecuteAsync(
            PreparedRun prepared,
            IReplayExchangeSink sink,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(prepared);
            if (prepared.Failure != null)
            {
                return prepared.Failure;
            }

            CancellationToken runToken = cancellationToken;
            context ??= OperationContext.None;
            try
            {
                using CancellationTokenSource routeCancellation =
                    LinkManagedRoute(prepared.Options?.EffectiveTransport, cancellationToken);
                runToken = routeCancellation?.Token ?? cancellationToken;
                runToken.ThrowIfCancellationRequested();
                ReplayOptions options = prepared.Options;
                // Only after every check and consent: the client certificate, looked up and its key checked, before any
                // sender exists. The run owns it until it ends, after its sender was disposed.
                ReplayClientCertificate certificate = options.EffectiveTransport.ClientCertificate;
                using ReplayClientCredential credential = certificate == null
                    ? null
                    : await Task.Run(
                        () => Resolve(certificate, options.AllowClientCertificate, runToken),
                        CancellationToken.None).ConfigureAwait(false);

                Prepared plan = prepared.Plan;
                IReadOnlyList<ReplayItemResult> items = await RunAsync(
                    plan.Items, options, credential, sink, context, runToken).ConfigureAwait(false);
                return OperationResult<ReplayResult>.Success(
                    new ReplayResult(plan.InputKind, plan.InputSha256, items, plan.StoredText),
                    prepared.Diagnostics);
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested)
            {
                return Cancelled(prepared.Options?.EffectiveTransport, cancellationToken);
            }
            catch (ReplayInputException ex)
            {
                return Failure(OperationOutcome.InvalidInput, ex.Code, OperationDiagnosticSeverity.Error, ex.DiagnosticMessage);
            }
            catch (ReplaySinkException ex)
            {
                // The sink belongs to the caller, which decides what its failure means.
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                return Failure(
                    OperationOutcome.InternalError,
                    "replay.internal",
                    OperationDiagnosticSeverity.Error,
                    "Replay could not be completed because of an internal failure.");
            }
        }

        // Stage 4 of the checks: the run's client certificate, resolved from the store after every consent was given, or
        // the reason that it cannot be used.
        private ReplayClientCredential Resolve(
            ReplayClientCertificate certificate, ReplayCredentialOrigin origin, CancellationToken cancellationToken)
        {
            IReplayCertificateNative native = CertificateNative ??
                throw new InvalidOperationException("The replay operation has no certificate access.");
            try
            {
                return ReplayCertificateResolver.Resolve(native, certificate, origin, cancellationToken);
            }
            catch (ReplayClientCertificateException ex)
            {
                throw new ReplayInputException(ex.Code, ex.Message);
            }
        }

        // A composed request, or one per number of a sequence, checked as ExecuteAsync checks it before it sends, but
        // without sending anything or expanding the sequence: the options, the plan size, the template and its URL budget,
        // that the request can be built (the widest number's URL for a sequence) and how it may reach the server. The
        // result says how many sends it makes and which consent they need, so the GUI can ask once before it sends, and
        // carries the transport that was checked. An invalid plan fails with the code that ExecuteAsync would report. A raw
        // request is checked through its frozen values, and its plan carries the image that the
        // raw consent must cover (ReplayRawConsent.For); cancellationToken stops recomputing its SHA-256, and throws.
        internal OperationResult<ReplayPlanPreview> Preview(
            ReplaySource source, ReplayOptions options = null, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (source.Draft == null && source.Raw == null)
            {
                throw new ArgumentException(
                    "Only a composed request, a sequence or a raw request can be previewed.", nameof(source));
            }

            options ??= ReplayOptions.Default;
            try
            {
                if (!options.IsValid)
                {
                    throw new ReplayInputException("replay.options.invalid", "The replay options are out of range.");
                }

                if (source.Raw != null)
                {
                    CheckRawStoredText(source);
                    CheckRawValues(source.Raw, null, options, cancellationToken);
                    return OperationResult<ReplayPlanPreview>.Success(new ReplayPlanPreview(
                        null,
                        null,
                        options.Repeat,
                        source.Raw.UsesUnsafeMethod,
                        RawChangesOrigin(source),
                        options.EffectiveTransport,
                        Raw: source.Raw,
                        ProvenanceOrigin: source.ProvenanceOrigin,
                        RawTextSource: source.RawTextSource));
                }

                ReplayTransportOptions transport = options.EffectiveTransport;
                (RequestReplayDraft template, RequestReplayDraft widest, int requests) =
                    CheckComposed(source, options, unconditional: false, cancellationToken);
                CheckTransport(new[] { widest }, transport);
                return OperationResult<ReplayPlanPreview>.Success(new ReplayPlanPreview(
                    template,
                    source.Sequence,
                    requests * options.Repeat,
                    widest.UsesUnsafeMethod,
                    widest.ChangesOrigin,
                    transport,
                    transport.ClientCertificate == null && !transport.WindowsAuth ? null : CredentialOriginOf(widest)));
            }
            catch (ReplayInputException ex)
            {
                return OperationResult<ReplayPlanPreview>.Failure(
                    OperationOutcome.InvalidInput,
                    new OperationDiagnostic(ex.Code, OperationDiagnosticSeverity.Error, ex.DiagnosticMessage));
            }
        }

        // Authority-free preview runs pure checks in execution order and returns only data/required consents.
        // Lease, listener, credential, DNS, sender, and network checks remain deferred;
        // cancellation wins before publication.
        internal OperationResult<ReplayPreviewSummary> PreviewIntent(
            ReplaySource source,
            ReplayOptions options,
            bool unconditional,
            ReplayPreviewTransportIntent transport,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(transport);
            if (source.Draft == null && source.Raw == null)
            {
                throw new ArgumentException(
                    "Only a composed request, a sequence or a raw request can be previewed.", nameof(source));
            }

            if (options.Transport != null || options.AllowClientCertificate != null || options.AllowWindowsAuth != null ||
                options.AllowRaw != null)
            {
                throw new ArgumentException("A preview's options carry no transport or consent.", nameof(options));
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!options.IsValid)
                {
                    throw new ReplayInputException("replay.options.invalid", "The replay options are out of range.");
                }

                ReplayPreviewTransportIntent effective = transport.Effective;
                if (source.Raw != null)
                {
                    CheckRawStoredText(source);
                    CheckRawValues(source.Raw, unconditional ? UnconditionalEdit : null, options, effective, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    return Previewed(options.Repeat, source.Raw.UsesUnsafeMethod, effective, raw: true);
                }

                (_, RequestReplayDraft widest, int requests) = CheckComposed(source, options, unconditional, cancellationToken);
                CheckPreviewTransport(new[] { widest }, effective);
                if (options.Verify)
                {
                    throw new ReplayInputException(
                        PreviewBaselineRequiredCode,
                        "Verification compares a send with its captured response, and a composed request has none.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                return Previewed(requests * options.Repeat, widest.UsesUnsafeMethod, effective, raw: false);
            }
            catch (ReplayInputException ex)
            {
                return OperationResult<ReplayPreviewSummary>.Failure(
                    OperationOutcome.InvalidInput,
                    new OperationDiagnostic(ex.Code, OperationDiagnosticSeverity.Error, ex.DiagnosticMessage));
            }
        }

        // Validate template and widest sequence request before expansion/repeats.
        private (RequestReplayDraft Template, RequestReplayDraft Widest, int Requests) CheckComposed(
            ReplaySource source, ReplayOptions options, bool unconditional, CancellationToken cancellationToken)
        {
            RequestReplayDraft template = source.Draft.WithUrl(source.Draft.Url);
            CheckStoredText(template, StoredTextAmbiguousCode);
            int requests = source.Sequence?.Count ?? 1;
            CheckPlanSize(requests, options);
            if (unconditional)
            {
                ApplyEdits(new[] { new ReplayItem(null, null, null, template) }, UnconditionalEdit, cancellationToken);
            }

            RequestReplayDraft widest = template;
            if (source.Sequence != null)
            {
                CheckSequence(template.Url, source.Sequence, MaxSequenceUrlCharacters);
                widest = template.WithUrl(source.Sequence.Expand(template.Url, source.Sequence.End));
            }

            Validate(widest);
            return (template, widest, requests);
        }

        private static OperationResult<ReplayPreviewSummary> Previewed(
            int sends, bool unsafeMethod, ReplayPreviewTransportIntent transport, bool raw)
        {
            ReplayPreviewConsents consents = transport.Consents |
                (unsafeMethod ? ReplayPreviewConsents.UnsafeMethod : ReplayPreviewConsents.None) |
                (raw ? ReplayPreviewConsents.Raw : ReplayPreviewConsents.None);
            return OperationResult<ReplayPreviewSummary>.Success(
                new ReplayPreviewSummary(sends, unsafeMethod, transport.HttpVersion, consents));
        }

        // The requests of a run, prepared to be saved or exported, never sent: loaded, selected, built and edited as
        // ExecuteAsync does, at most MaxSends of them, counted before any draft is built, then checked as data
        // (RequestReplayDraft.ValidateStructure). None of the checks that only sending needs apply, consent included, and
        // nothing on this path makes a sender; but an unmarked capture's stored text needs the acceptance that sending needs
        // (request.Options.AcceptStoredText, the only option read here), refused with StoredTextAmbiguousExportCode. A
        // pending omission is kept, for the caller to save or refuse.
        internal OperationResult<ReplayExport> PrepareForExport(ReplayRequest request, CancellationToken cancellationToken)
        {
            if (request?.Source?.Raw != null)
            {
                // A request file or a cURL script holds a parsed request, never a raw request's prepared bytes.
                throw new ArgumentException("A raw request cannot be prepared for export.", nameof(request));
            }

            var diagnostics = new List<OperationDiagnostic>();
            try
            {
                if (request?.Source == null)
                {
                    throw new ReplayInputException("replay.request.missing", "A replay source is required.");
                }

                Prepared gathered = Gather(
                    request,
                    ReplayOptions.Default with { AcceptStoredText = request.Options?.AcceptStoredText == true },
                    diagnostics,
                    StoredTextAmbiguousExportCode,
                    cancellationToken);
                if (gathered.Failure != null)
                {
                    return OperationResult<ReplayExport>.Failure(
                        gathered.Failure.Outcome, gathered.Failure.Diagnostics.ToArray());
                }

                var items = new List<ReplayExportItem>(gathered.Items.Count);
                foreach (ReplayItem item in gathered.Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        item.Draft.ValidateStructure();
                    }
                    catch (FormatException ex)
                    {
                        throw Invalid(ex);
                    }

                    items.Add(new ReplayExportItem(item.DeviceId, item.RequestNumber, item.Draft));
                }

                return OperationResult<ReplayExport>.Success(
                    new ReplayExport(gathered.InputKind, gathered.InputSha256, items.AsReadOnly(), gathered.StoredText),
                    diagnostics);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return OperationResult<ReplayExport>.Failure(
                    OperationOutcome.Cancelled,
                    new OperationDiagnostic("replay.cancelled", OperationDiagnosticSeverity.Info, "Replay was cancelled."));
            }
            catch (ReplayInputException ex)
            {
                return OperationResult<ReplayExport>.Failure(
                    OperationOutcome.InvalidInput,
                    new OperationDiagnostic(ex.Code, OperationDiagnosticSeverity.Error, ex.DiagnosticMessage));
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                return OperationResult<ReplayExport>.Failure(
                    OperationOutcome.InternalError,
                    new OperationDiagnostic(
                        "replay.internal",
                        OperationDiagnosticSeverity.Error,
                        "The requests could not be prepared because of an internal failure."));
            }
        }

        // storedTextCode is the code that refuses unmarked text without a decision: StoredTextAmbiguousCode to send it,
        // StoredTextAmbiguousExportCode to export it.
        private Prepared Gather(
            ReplayRequest request,
            ReplayOptions options,
            List<OperationDiagnostic> diagnostics,
            string storedTextCode,
            CancellationToken cancellationToken)
        {
            ReplaySource source = request.Source;
            string inputKind = null;
            string inputSha256 = null;
            StoredTextSummary storedText = null;
            List<ReplayItem> items;
            bool edited = false;
            if (source.Path != null)
            {
                AnalyzeCaptureOperation reader = CaptureReaderFactory() ??
                    throw new InvalidOperationException("The capture reader factory returned no reader.");
                OperationResult<CaptureRecordSet> read = reader.ReadCapture(source.Path, source.Limits, cancellationToken);
                if (!read.Succeeded)
                {
                    return new Prepared(
                        null, null, null, OperationResult<ReplayResult>.Failure(read.Outcome, read.Diagnostics.ToArray()));
                }

                diagnostics.AddRange(read.Diagnostics);
                inputKind = read.Value.InputKind;
                inputSha256 = read.Value.InputSha256;

                // Before anything is selected or any draft exists: an unmarked capture's text is used only as stored, once
                // the run accepted that for this file, its one input. An edit, such as a new URL, leaves that text in the
                // request, so it never stands in for the decision.
                bool ambiguous = !IsLiteral(read.Value.TextSource);
                if (ambiguous && !options.AcceptStoredText)
                {
                    throw StoredTextAmbiguous(storedTextCode);
                }

                storedText = ambiguous
                    ? read.Value.StoredText with { Policy = AcceptedAsStoredPolicy }
                    : read.Value.StoredText;
                List<(string DeviceId, long Number, IDataRecord Record)> selected =
                    SelectRecords(read.Value, source, cancellationToken);

                // Checked before any draft exists, so a selection that is too large costs nothing to refuse.
                CheckPlanSize(selected.Count, options);
                items = CreateItems(selected, source.Selection, diagnostics, cancellationToken);
            }
            else if (source.Captures != null)
            {
                // Rows that the caller holds carry their own source, which the run's acceptance of a capture file never
                // covers: a row of an unmarked capture is refused until the GUI asks for a decision bound to its source.
                // Like a capture file's, the refusal comes before the plan size, whatever the plan's size.
                if (source.Captures.Any(capture => !IsLiteral(capture.CaptureTextSource)))
                {
                    throw StoredTextAmbiguous(storedTextCode);
                }

                CheckPlanSize(source.Captures.Count, options);
                items = SelectCaptures(source.Captures, source.CapturedOrigins, diagnostics, cancellationToken);
            }
            else if (source.Sequence != null)
            {
                // The template's source first, as Preview checks it, so both report the same refusal. Then the plan size,
                // before the template is expanded, so a sequence that is too large costs nothing to refuse. The edits
                // apply once, to a copy of the template, so every expanded request shares its header text and body.
                CheckStoredText(source.Draft, storedTextCode);
                CheckPlanSize(source.Sequence.Count, options);
                RequestReplayDraft template = source.Draft.WithUrl(source.Draft.Url);
                ApplyEdits(
                    new[] { new ReplayItem(null, null, null, template) },
                    request.Edits ?? ReplayEdits.None,
                    cancellationToken);
                items = ExpandSequence(template, source.Sequence, MaxSequenceUrlCharacters, cancellationToken);
                edited = true;
            }
            else
            {
                CheckStoredText(source.Draft, storedTextCode);

                // Preparation owns this copy, so later editor or adapter changes cannot alter a checked run.
                items = new List<ReplayItem>
                {
                    new(null, null, null, source.Draft.WithUrl(source.Draft.Url)),
                };
            }

            if (items.Count == 0)
            {
                throw new ReplayInputException(
                    "replay.request.none", "The selection contains no request that can be replayed.");
            }

            CheckPlanSize(items.Count, options);
            if (!edited)
            {
                ApplyEdits(items, request.Edits ?? ReplayEdits.None, cancellationToken);
            }

            return new Prepared(items, inputKind, inputSha256, null, storedText);
        }

        private static bool IsLiteral(CaptureTextSource source) => source?.Semantics == CaptureTextSemantics.Literal;

        // A draft that the caller holds keeps the source of the capture that it was made from: one of an unmarked capture
        // is refused, as its capture's rows are.
        private static void CheckStoredText(RequestReplayDraft draft, string storedTextCode)
        {
            if (!IsLiteral(draft.CaptureTextSource))
            {
                throw StoredTextAmbiguous(storedTextCode);
            }
        }

        // A raw request keeps the source of the text that it was made from (ReplaySource.RawTextSource): one that is not
        // Literal is refused before any raw check, consent or sender. The run's acceptance of a capture file
        // (ReplayOptions.AcceptStoredText) never covers it, as it never covers a held draft.
        private static void CheckRawStoredText(ReplaySource source)
        {
            if (!IsLiteral(source.RawTextSource))
            {
                throw StoredTextAmbiguous(StoredTextAmbiguousCode);
            }
        }

        private static ReplayInputException StoredTextAmbiguous(string code) =>
            new(code, code == StoredTextAmbiguousExportCode ? StoredTextAmbiguousExportMessage : StoredTextAmbiguousMessage);

        // The requests of a run, gathered (Gather), then checked as sending needs them checked: valid, complete, allowed
        // and reachable as the options say. A raw request is checked on its own: its frozen values, then
        // each consent, and it is the run's only request.
        private Prepared Prepare(
            ReplayRequest request,
            ReplayOptions options,
            List<OperationDiagnostic> diagnostics,
            CancellationToken cancellationToken)
        {
            ReplaySource source = request.Source;
            if (source.Raw != null)
            {
                CheckRawStoredText(source);
                CheckRawValues(source.Raw, request.Edits, options, cancellationToken);
                CheckRawConsents(source, options);
                return new Prepared(
                    new[] { new ReplayItem(null, null, null, null, Raw: source.Raw, Provenance: source.ProvenanceOrigin) },
                    null,
                    null,
                    null);
            }

            Prepared prepared = Gather(request, options, diagnostics, StoredTextAmbiguousCode, cancellationToken);
            if (prepared.Failure != null)
            {
                return prepared;
            }

            IReadOnlyList<ReplayItem> items = prepared.Items;
            Check(items, options, cancellationToken);
            if (options.Verify)
            {
                // Every captured response's headers are read here, before any parallel send reads them.
                int notVerifiable = 0;
                foreach (ReplayItem item in items)
                {
                    notVerifiable += item.Original != null && !item.Verifiable ? 1 : 0;
                }

                if (notVerifiable > 0)
                {
                    diagnostics.Add(new OperationDiagnostic(
                        VerifySkippedCode,
                        OperationDiagnosticSeverity.Warning,
                        "Some requests are not verified: no response was captured for them, or it was recorded without its body."));
                }
            }

            return prepared;
        }

        private static void CheckPlanSize(int requests, ReplayOptions options)
        {
            if ((long)requests * options.Repeat > ReplayOptions.MaxSends)
            {
                throw new ReplayInputException(
                    "replay.plan.too-large", "The selected requests, repeated, would exceed 10,000 sends.");
            }
        }

        // The records that the selection names, checked against the capture: every number named on its own exists, and
        // unless everything is replayed, no selected number belongs to two records, whether on one device or on several.
        private static List<(string DeviceId, long Number, IDataRecord Record)> SelectRecords(
            CaptureRecordSet capture,
            ReplaySource source,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<CaptureDeviceRecords> devices = capture.Devices;
            if (source.DeviceId != null)
            {
                CaptureDeviceRecords device = capture.Devices.FirstOrDefault(
                    item => string.Equals(item.Id, source.DeviceId, StringComparison.Ordinal)) ??
                    throw new ReplayInputException("replay.device.not-found", "The requested device was not found.");
                devices = new[] { device };
            }

            ReplaySelection selection = source.Selection;
            var selected = new List<(string DeviceId, long Number, IDataRecord Record)>();
            foreach (CaptureDeviceRecords device in devices)
            {
                foreach (IDataRecord record in device.Records)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long number = record.Int(WebServiceCaptureMethod.FieldKey_RequestNumber);
                    if (selection.Contains(number))
                    {
                        selected.Add((device.Id, number, record));
                    }
                }
            }

            var selectedNumbers = new HashSet<long>(selected.Select(item => item.Number));
            if (selected.Count == 0 || selection.Numbers.Any(number => !selectedNumbers.Contains(number)))
            {
                throw new ReplayInputException("replay.request.not-found", "A selected request is not in the capture.");
            }

            // On different devices or on one, two requests with a selected number leave unclear which one to send.
            if (!selection.IsAll && selectedNumbers.Count != selected.Count)
            {
                throw new ReplayInputException(
                    "replay.request.ambiguous", "A selected request number belongs to more than one request in the capture.");
            }

            return selected;
        }

        private static List<ReplayItem> CreateItems(
            List<(string DeviceId, long Number, IDataRecord Record)> selected,
            ReplaySelection selection,
            List<OperationDiagnostic> diagnostics,
            CancellationToken cancellationToken)
        {
            var items = new List<ReplayItem>();
            bool skipped = false;
            foreach ((string deviceId, long number, IDataRecord record) in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProxyConnectionModel model = ToModel(record);
                if (!RequestReplayDraft.CanReplay(model))
                {
                    if (selection.Names(number))
                    {
                        throw new ReplayInputException(
                            "replay.request.unsupported",
                            "A selected request cannot be replayed: only HTTP and HTTPS requests without a protocol " +
                                "upgrade, recorded with their request body, can.");
                    }

                    skipped = true;
                    continue;
                }

                items.Add(new ReplayItem(deviceId, number, model, CreateDraft(model)));
            }

            if (skipped)
            {
                diagnostics.Add(Skipped());
            }

            return items;
        }

        // One request per number of the sequence, in ascending order: the template with every '#' in its URL replaced. The
        // numbers may change only the path and query, so the template has its '#' there, and every expanded URL must keep the
        // origin of the first (ReplayAuthority.TryOriginKey). A URL without one, such as one whose international host name Uri
        // does not convert, is refused as invalid, as Validate refuses it, never as an internal failure; a scoped IPv6 URL has
        // an origin, and Check refuses it as Validate does. The header text and body are shared, not copied; the expanded URLs,
        // which are kept until the run ends, are checked to fit maxUrlCharacters together before any is made.
        private static List<ReplayItem> ExpandSequence(
            RequestReplayDraft template,
            ReplaySequence sequence,
            long maxUrlCharacters,
            CancellationToken cancellationToken)
        {
            CheckSequence(template.Url, sequence, maxUrlCharacters);
            var items = new List<ReplayItem>(sequence.Count);
            string origin = null;
            foreach (long value in sequence.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string url = sequence.Expand(template.Url, value);
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ||
                    !ReplayAuthority.TryOriginKey(uri, out string current))
                {
                    throw Invalid(null);
                }

                origin ??= current;
                if (!string.Equals(current, origin, StringComparison.Ordinal))
                {
                    throw new ReplayInputException(
                        SequenceInvalidCode, "Every number of a sequence must keep the scheme, host and port of the URL.");
                }

                items.Add(new ReplayItem(null, null, null, template.WithUrl(url), Sequence: value));
            }

            return items;
        }

        // A template has its every '#' in the path or query, and its expanded URLs fit maxUrlCharacters together.
        private static void CheckSequence(string template, ReplaySequence sequence, long maxUrlCharacters)
        {
            if (!ReplaySequence.IsPathAndQueryTemplate(template))
            {
                throw new ReplayInputException(
                    SequenceInvalidCode,
                    "A sequence needs a '#' in the path or query of the URL, and none in its scheme, host or port.");
            }

            if ((long)sequence.Count * sequence.MaxExpandedLength(template) > maxUrlCharacters)
            {
                throw new ReplayInputException(
                    "replay.plan.too-large",
                    "The URLs of the sequence would be too long together; use fewer numbers or a shorter URL.");
            }
        }

        // The GUI selects rows itself; rows that cannot be replayed are skipped with a warning. A row's captured origin, when
        // the caller gives one (ReplaySource.CapturedOrigins), replaces the capture's own before any check.
        private static List<ReplayItem> SelectCaptures(
            IReadOnlyList<ProxyConnectionModel> captures,
            IReadOnlyList<Uri> capturedOrigins,
            List<OperationDiagnostic> diagnostics,
            CancellationToken cancellationToken)
        {
            var items = new List<ReplayItem>();
            for (int index = 0; index < captures.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProxyConnectionModel capture = captures[index];
                if (RequestReplayDraft.CanReplay(capture))
                {
                    RequestReplayDraft draft = CreateDraft(capture);
                    Uri origin = capturedOrigins?[index];
                    items.Add(new ReplayItem(
                        null, capture.RequestNumber, capture, origin == null ? draft : draft.WithCapturedOrigin(origin), index));
                }
            }

            if (items.Count < captures.Count)
            {
                diagnostics.Add(Skipped());
            }

            return items;
        }

        private static OperationDiagnostic Skipped() =>
            new(
                SkippedCode,
                OperationDiagnosticSeverity.Warning,
                "Selected requests that cannot be replayed (CONNECT tunnels, protocol upgrades and traffic other than " +
                    "HTTP and HTTPS) were skipped.");

        private static ProxyConnectionModel ToModel(IDataRecord record)
        {
            try
            {
                return new ProxyConnectionModel(record);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
            {
                throw new ReplayInputException(RequestMalformedCode, RequestMalformedMessage, ex);
            }
        }

        private static RequestReplayDraft CreateDraft(ProxyConnectionModel capture)
        {
            try
            {
                return RequestReplayDraft.FromCapture(capture);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
            {
                throw new ReplayInputException(RequestMalformedCode, RequestMalformedMessage, ex);
            }
        }

        private static void ApplyEdits(IReadOnlyList<ReplayItem> items, ReplayEdits edits, CancellationToken cancellationToken)
        {
            // The CLI refuses these together before anything runs; a form brings its own body and Content-Type.
            if (edits.Form != null &&
                (edits.Body != null ||
                    (edits.SetHeaders ?? Array.Empty<KeyValuePair<string, string>>()).Any(header => IsContentType(header.Key)) ||
                    (edits.RemoveHeaders ?? Array.Empty<string>()).Any(IsContentType)))
            {
                throw new InvalidOperationException("A form cannot be applied with a body or a Content-Type edit.");
            }

            if (edits.Url != null && edits.Origin != null)
            {
                throw new ReplayInputException(
                    "replay.edit.conflict", "A new URL and a new origin cannot be set together.");
            }

            if (edits.Url != null && items.Count != 1)
            {
                throw new ReplayInputException(
                    "replay.edit.url-needs-one-request", "A new URL can be set only when one request is selected.");
            }

            string origin = null;
            if (edits.Origin != null)
            {
                if (!TryParseOrigin(edits.Origin, out origin))
                {
                    throw new ReplayInputException(
                        "replay.edit.invalid-origin",
                        "The new origin must be an absolute HTTP or HTTPS URL without a path, query, fragment or credentials.");
                }
            }

            foreach (ReplayItem item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequestReplayDraft draft = item.Draft;
                try
                {
                    // An edit that supplies a part completes it, as a request file left it out or not; adding or removing a
                    // header never completes a header block that a file left out: only clearing the block does.
                    if (edits.Method != null)
                    {
                        draft.CompleteMethod(edits.Method);
                    }

                    if (edits.Url != null)
                    {
                        draft.CompleteUrl(edits.Url);
                    }

                    if (origin != null)
                    {
                        draft.Url = origin + new Uri(draft.Url, UriKind.Absolute).PathAndQuery;
                    }

                    if (edits.ClearHeaders)
                    {
                        draft.ReplaceHeaders("");
                    }

                    foreach (string name in edits.RemoveHeaders ?? Array.Empty<string>())
                    {
                        draft.RemoveHeader(name);
                    }

                    foreach (KeyValuePair<string, string> header in
                        edits.SetHeaders ?? Array.Empty<KeyValuePair<string, string>>())
                    {
                        draft.SetHeader(header.Key, header.Value);
                    }

                    if (edits.Unconditional)
                    {
                        draft.RemoveConditionalHeaders();
                    }

                    if (edits.Form != null)
                    {
                        MultipartForm.ApplyTo(draft, edits.Form);
                    }
                    else if (edits.Body != null)
                    {
                        draft.CompleteBody(edits.Body);
                    }
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException)
                {
                    throw Invalid(ex);
                }
                catch (MultipartFormException ex)
                {
                    throw new ReplayInputException(ex.Code, ex.Message);
                }
            }
        }

        private static bool IsContentType(string name) => string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase);

        private static CancellationTokenSource LinkManagedRoute(
            ReplayTransportOptions transport, CancellationToken cancellationToken)
        {
            ManagedReplayRouteLease route = transport?.ManagedRoute;
            if (route == null)
            {
                return null;
            }

            if (!route.IsCurrent)
            {
                throw new ReplayInputException(
                    ManagedRouteInvalidCode,
                    "The selected XMAT proxy capture is no longer active; nothing was sent.");
            }

            return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, route.CancellationToken);
        }

        // An origin is an absolute HTTP or HTTPS URL with nothing after its authority but an optional "/", whose host Uri gives
        // in ASCII (ReplayAuthority.HasIdnHost). Its canonical authority keeps an IPv6 zone, so data export can retain it and
        // send admission can refuse it later.
        internal static bool TryParseOrigin(string text, out string origin)
        {
            origin = null;
            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(uri.UserInfo) || uri.PathAndQuery != "/" || !string.IsNullOrEmpty(uri.Fragment) ||
                !ReplayAuthority.HasIdnHost(uri))
            {
                return false;
            }

            origin = ReplayDestination.AuthorityKeepingZone(uri);
            return true;
        }

        private static void Check(IReadOnlyList<ReplayItem> items, ReplayOptions options, CancellationToken cancellationToken)
        {
            foreach (ReplayItem item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Validate(item.Draft);
            }

            ReplayTransportOptions transport = options.EffectiveTransport;
            CheckTransport(items.Select(item => item.Draft), transport);
            if (!options.AllowUnsafeMethods && items.Any(item => item.Draft.UsesUnsafeMethod))
            {
                throw new ReplayInputException(
                    "replay.policy.unsafe-method",
                    "A selected request uses a method that can change server state (anything but GET, HEAD and " +
                        "OPTIONS), and unsafe methods are not allowed; nothing was sent.");
            }

            if (!options.AllowOriginChange && items.Any(item => item.Draft.ChangesOrigin))
            {
                throw OriginChangeRefused();
            }

            if (transport.ConnectTo != null && !options.AllowConnectTo)
            {
                throw ConnectToRefused();
            }

            if (transport.Proxy != null && !options.AllowProxy)
            {
                throw new ReplayInputException(
                    ProxyPolicyCode,
                    "Sending through a proxy gives the proxy the whole of every http:// request, its headers and body " +
                        "included. For HTTPS, the unencrypted CONNECT request exposes the destination host and port and, " +
                        "when supplied, User-Agent information that may identify the application/title, SDK or device. " +
                        "Sending through the proxy was not allowed; nothing was sent.");
            }

            if (transport.ManagedRoute != null && !options.AllowManagedProxy)
            {
                throw new ReplayInputException(
                    ManagedRoutePolicyCode,
                    ManagedRoutePolicyMessage);
            }

            // The consents name the one origin that may receive the certificate or Windows authentication's answers, and it
            // must be this run's: CheckTransport made the run's requests share one, which is never null, and no consent is
            // ever a null origin's.
            ReplayCredentialOrigin runOrigin =
                transport.ClientCertificate == null && !transport.WindowsAuth ? null : CredentialOriginOf(items[0].Draft);
            if (transport.ClientCertificate != null &&
                (options.AllowClientCertificate == null || runOrigin == null ||
                    !options.AllowClientCertificate.Equals(runOrigin)))
            {
                throw new ReplayInputException(
                    ClientCertificatePolicyCode,
                    "A client certificate identifies you to the server that receives it, and XMAT sends it only to a " +
                        "server whose certificate this PC accepts for the origin. Sending it to this run's origin was not " +
                        "allowed; nothing was sent.");
            }

            if (transport.WindowsAuth &&
                (options.AllowWindowsAuth == null || runOrigin == null || !options.AllowWindowsAuth.Equals(runOrigin)))
            {
                throw new ReplayInputException(
                    WindowsAuthPolicyCode,
                    "Windows authentication answers the server's challenge with the Windows credentials that XMAT runs with. " +
                        "Answering this run's origin was not allowed; nothing was sent.");
            }
        }

        // Ordered checks: managed exclusivity/current route, compatibility/scope,
        // self-target, then other transport rules.
        // Wildcard-listener self-target checks include local addresses and the machine name.
        // Credentials require HTTPS and one origin per run. Windows auth also requires HTTP/1.1 and no caller
        // Authorization header, including one that Connection would drop. Preview skips lease-dependent checks only.
        private static void CheckTransport(IEnumerable<RequestReplayDraft> drafts, ReplayTransportOptions transport)
        {
            ReplayPreviewTransportIntent intent = ReplayPreviewTransportIntent.Of(transport);
            CheckManagedProxy(intent);
            if (transport.ManagedRoute != null && !transport.ManagedRoute.IsCurrent)
            {
                throw new ReplayInputException(
                    ManagedRouteInvalidCode,
                    "The selected XMAT proxy capture is no longer active; nothing was sent.");
            }

            CheckManagedRoute(drafts, intent);
            if (transport.ManagedRoute is { } route &&
                drafts.Any(draft => Uri.TryCreate(draft.Url, UriKind.Absolute, out Uri uri) &&
                    ProxySelfTarget.IsOwnListener(uri.Host, uri.Port, route.ListenAddress, route.Proxy.Port)))
            {
                throw new ReplayInputException(
                    ManagedRouteLoopCode,
                    "A selected request targets the XMAT proxy that the managed route sends through, which would " +
                        "send it back to itself; nothing was sent.");
            }

            CheckTransportData(drafts, intent);
        }

        private static void CheckPreviewTransport(IEnumerable<RequestReplayDraft> drafts, ReplayPreviewTransportIntent transport)
        {
            CheckManagedProxy(transport);
            CheckManagedRoute(drafts, transport);
            CheckTransportData(drafts, transport);
        }

        private static void CheckManagedProxy(ReplayPreviewTransportIntent transport)
        {
            if (transport.ManagedRoute && transport.Proxy != null)
            {
                throw new ReplayInputException(
                    ManagedRouteInvalidCode,
                    "An XMAT-managed proxy route cannot be combined with a separately selected proxy; nothing was sent.");
            }
        }

        private static void CheckManagedRoute(IEnumerable<RequestReplayDraft> drafts, ReplayPreviewTransportIntent transport)
        {
            if (transport.ManagedRoute &&
                (transport.ConnectTo != null || transport.ClientCertificate || transport.WindowsAuth ||
                    transport.HttpVersion == ReplayHttpVersion.Http2))
            {
                throw ManagedRouteUnsupported();
            }

            if (transport.ManagedRoute &&
                !drafts.All(draft => Uri.TryCreate(draft.Url, UriKind.Absolute, out Uri uri) && ManagedReplayHop.IsManagedScope(uri)))
            {
                throw new ReplayInputException(
                    ManagedRouteScopeCode,
                    "Sending through a running XMAT capture reaches only http:// URLs whose host is a loopback IP address " +
                        "(such as 127.0.0.1 or [::1]); nothing was sent.");
            }
        }

        private static void CheckTransportData(IEnumerable<RequestReplayDraft> drafts, ReplayPreviewTransportIntent transport)
        {
            bool certificate = transport.ClientCertificate;
            bool windows = transport.WindowsAuth;
            bool proxy = transport.Proxy != null;
            if (proxy && transport.ConnectTo != null)
            {
                throw new ReplayInputException(
                    ProxyConnectToCode,
                    "A proxy and a connect-to endpoint cannot be used together: the proxy chooses where it connects; " +
                        "nothing was sent.");
            }

            if (proxy && certificate)
            {
                throw new ReplayInputException(
                    ClientCertificateProxyCode, "A client certificate cannot be sent through a proxy; nothing was sent.");
            }

            if (proxy && windows)
            {
                throw new ReplayInputException(
                    WindowsAuthProxyCode, "Windows authentication cannot be used through a proxy; nothing was sent.");
            }

            if (transport.ConnectTo != null && windows)
            {
                throw new ReplayInputException(
                    WindowsAuthConnectToCode,
                    "Windows authentication cannot be used with another endpoint than the URL's host; nothing was sent.");
            }

            if (transport.HttpVersion == ReplayHttpVersion.Http2 && !drafts.All(IsHttps))
            {
                throw new ReplayInputException(
                    Http2HttpsCode, "HTTP/2 only is supported for HTTPS URLs only; nothing was sent.");
            }

            if (transport.ConnectTo != null)
            {
                CheckConnectTo(drafts, transport.ConnectTo);
            }

            if (!certificate && !windows)
            {
                return;
            }

            bool https = drafts.All(IsHttps);
            if (certificate && !https)
            {
                throw new ReplayInputException(
                    ClientCertificateHttpsCode,
                    "A client certificate is sent only to HTTPS URLs, so the server must prove that it is the URL's host; " +
                        "nothing was sent.");
            }

            if (windows && !https)
            {
                throw new ReplayInputException(
                    WindowsAuthHttpsCode,
                    "Windows authentication answers only HTTPS URLs, so the server must prove that it is the URL's host; " +
                        "nothing was sent.");
            }

            bool invalid = drafts.Any(draft => CredentialOriginOf(draft) == null);
            if (certificate && invalid)
            {
                throw new ReplayInputException(
                    ClientCertificateOriginInvalidCode,
                    "Client-certificate authentication requires a supported HTTPS origin; nothing was sent.");
            }

            if (windows && invalid)
            {
                throw new ReplayInputException(
                    WindowsAuthOriginInvalidCode, "Windows authentication requires a supported HTTPS origin; nothing was sent.");
            }

            bool several = drafts.Select(CredentialOriginOf).Distinct().Skip(1).Any();
            if (certificate && several)
            {
                throw new ReplayInputException(
                    ClientCertificateOriginCountCode,
                    "A client certificate is sent to one origin per run, and the requests of this run do not share one; " +
                        "nothing was sent.");
            }

            if (windows && several)
            {
                throw new ReplayInputException(
                    WindowsAuthOriginCountCode,
                    "Windows authentication answers one origin per run, and the requests of this run do not share one; " +
                        "nothing was sent.");
            }

            if (windows && transport.HttpVersion == ReplayHttpVersion.Http2)
            {
                throw new ReplayInputException(
                    WindowsAuthHttp2Code,
                    "Windows authentication needs HTTP/1.1, so it cannot be used with HTTP/2 only; nothing was sent.");
            }

            if (windows && drafts.Any(draft => draft.HasAnyHeader(AuthorizationHeader)))
            {
                throw new ReplayInputException(
                    WindowsAuthAuthorizationCode,
                    "A request that includes its own Authorization header cannot also use Windows authentication; nothing " +
                        "was sent.");
            }
        }

        private static void CheckConnectTo(IEnumerable<RequestReplayDraft> drafts, ReplayConnectTo connectTo)
        {
            if (connectTo.IsDenied)
            {
                throw ConnectToDenied();
            }

            if (!drafts.All(IsHttps))
            {
                throw ConnectToHttpsRequired();
            }

            // One origin (ReplayAuthority.SameOrigin): every request's is the first's. A request whose host has no canonical
            // form is no origin, not even its own, so a run with one is refused rather than counted with another.
            var first = new Uri(drafts.First().Url);
            if (drafts.Any(draft => !ReplayAuthority.SameOrigin(first, new Uri(draft.Url))))
            {
                throw new ReplayInputException(
                    ConnectToOriginCountCode,
                    "Connecting to another endpoint needs the requests of a run to share one origin; nothing was sent.");
            }
        }

        private static bool IsHttps(RequestReplayDraft draft) =>
            Uri.TryCreate(draft.Url, UriKind.Absolute, out Uri uri) && uri.Scheme == Uri.UriSchemeHttps;

        // A raw request's frozen-value checks: the image's SHA-256 recomputed (defense in
        // depth: admission is the image's type), the options that Raw mode never takes, connect-to's own rules, and a target
        // that no request may go to. Nothing is resolved, connected or written before every stage has passed.
        private void CheckRawValues(
            RawRequestImage image, ReplayEdits edits, ReplayOptions options, CancellationToken cancellationToken) =>
            CheckRawValues(
                image, edits, options, ReplayPreviewTransportIntent.Of(options.EffectiveTransport), cancellationToken);

        private void CheckRawValues(
            RawRequestImage image,
            ReplayEdits edits,
            ReplayOptions options,
            ReplayPreviewTransportIntent transport,
            CancellationToken cancellationToken)
        {
            string digest = RawDigest != null ? RawDigest(image, cancellationToken) : image.ComputeSha256(cancellationToken);
            if (!string.Equals(digest, image.Sha256, StringComparison.Ordinal))
            {
                throw RawRefusal(RawCodes.Changed);
            }

            if (transport.ManagedRoute)
            {
                throw ManagedRouteUnsupported();
            }

            string refused =
                transport.Proxy != null ? RawCodes.Proxy :
                transport.ClientCertificate ? RawCodes.ClientCert :
                transport.WindowsAuth ? RawCodes.WindowsAuth :
                transport.HttpVersion != ReplayHttpVersion.Http11 ? RawCodes.HttpVersion :
                options.MaxRedirects != 0 ? RawCodes.Redirects :
                options.Verify || options.VerifyDiff || !(edits ?? ReplayEdits.None).Equals(ReplayEdits.None)
                    ? RawCodes.UnsupportedOption
                    : null;
            if (refused != null)
            {
                throw RawRefusal(refused);
            }

            if (transport.ConnectTo != null && transport.ConnectTo.IsDenied)
            {
                throw ConnectToDenied();
            }

            if (transport.ConnectTo != null && !image.Target.IsHttps)
            {
                throw ConnectToHttpsRequired();
            }

            if (image.Target.IsDenied)
            {
                throw RawRefusal(RawCodes.TargetDenied);
            }
        }

        // A raw request's consent checks: each consent on its own, in this order. The raw consent covers
        // this image and target only (ReplayRawConsent.Covers).
        private static void CheckRawConsents(ReplaySource source, ReplayOptions options)
        {
            RawRequestImage image = source.Raw;
            if (options.AllowRaw?.Covers(image) != true)
            {
                throw RawRefusal(RawCodes.PolicyRaw);
            }

            if (image.UsesUnsafeMethod && !options.AllowUnsafeMethods)
            {
                throw RawRefusal(RawCodes.PolicyRawUnsafe);
            }

            if (RawChangesOrigin(source) && !options.AllowOriginChange)
            {
                throw OriginChangeRefused();
            }

            if (options.EffectiveTransport.ConnectTo != null && !options.AllowConnectTo)
            {
                throw ConnectToRefused();
            }
        }

        // A raw request inherits its provenance origin, and a send to a target of another origin needs consent.
        private static bool RawChangesOrigin(ReplaySource source) =>
            source.ProvenanceOrigin != null &&
            !ReplayAuthority.SameOrigin(source.ProvenanceOrigin, source.Raw.Target.Origin);

        private static ReplayInputException RawRefusal(string code) => new(code, RawRequest.Message(code));

        private static ReplayInputException ManagedRouteUnsupported() =>
            new(
                ManagedRouteUnsupportedCode,
                "Sending through a running XMAT capture carries no raw request, connect-to endpoint, client certificate, " +
                    "Windows authentication or HTTP/2 only; nothing was sent.");

        // One wording for every mode: the three baselines that a request inherits its origin from.
        private static ReplayInputException OriginChangeRefused() =>
            new(
                "replay.policy.origin-change",
                "A selected request would go to another origin than the one it was captured or saved for, or first sent " +
                    "to, with its headers, and origin changes are not allowed; nothing was sent.");

        private static ReplayInputException ConnectToRefused() =>
            new(
                ConnectToPolicyCode,
                "Connecting to another endpoint than the URL's host sends the requests, with their headers and body, to " +
                    "that endpoint, and that was not allowed; nothing was sent.");

        private static ReplayInputException ConnectToDenied() =>
            new(
                ConnectToDeniedCode,
                "The connect-to endpoint is an unspecified, multicast or broadcast address; nothing was sent.");

        private static ReplayInputException ConnectToHttpsRequired() =>
            new(
                ConnectToHttpsCode,
                "Connecting to another endpoint needs HTTPS URLs, so the endpoint must prove that it is the URL's host; " +
                    "nothing was sent.");

        // The origin that a request's credentials would go to, compared as the consent is (ReplayCredentialOrigin); null
        // when the URL cannot have one.
        private static ReplayCredentialOrigin CredentialOriginOf(RequestReplayDraft draft) =>
            Uri.TryCreate(draft.Url, UriKind.Absolute, out Uri uri) ? ReplayCredentialOrigin.Of(uri) : null;

        // Building the request validates the method, URL, headers and body. A Fiddler control header is refused wherever it
        // is in the headers, also when Connection nominates it, which building the request drops without sending it.
        private static void Validate(RequestReplayDraft draft)
        {
            if (draft.Omissions.Any)
            {
                throw new ReplayInputException(
                    RequestFileCodes.RequestIncomplete,
                    "A request loaded from a request file still has parts that the file left out (its method, URL, headers " +
                        "or body); supply them before sending. Nothing was sent.");
            }

            if (ReplayDestination.IsScopedIpv6(draft.Url))
            {
                throw ScopedIpv6();
            }

            try
            {
                using (draft.CreateRequestToSend())
                {
                    // Built only to be validated.
                }
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException)
            {
                throw Invalid(ex);
            }

            if (ReplayControlHeaders.Has(draft))
            {
                throw new ReplayInputException(
                    ControlHeaderCode,
                    "A selected request has a Fiddler control header (Fiddler-Host, X-OverrideHost, " +
                        "X-IgnoreCertCNMismatch or X-OverrideGateway), which XMAT does not act on; remove it to send " +
                        "the request. Nothing was sent.");
            }
        }

        private static ReplayInputException ScopedIpv6() =>
            new(ReplayDestination.ScopedIpv6Code, ReplayDestination.ScopedIpv6Message);

        private static ReplayInputException Invalid(Exception inner) =>
            new(
                RequestInvalidCode,
                "A selected request is not valid with the edits, such as an invalid URL, method, header or body.",
                inner);

        private async Task<IReadOnlyList<ReplayItemResult>> RunAsync(
            IReadOnlyList<ReplayItem> items,
            ReplayOptions options,
            ReplayClientCredential credential,
            IReplayExchangeSink sink,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            var plan = new List<(int Id, ReplayItem Item, int Iteration)>(items.Count * options.Repeat);
            for (int iteration = 1; iteration <= options.Repeat; iteration++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (ReplayItem item in items)
                {
                    plan.Add((plan.Count + 1, item, iteration));
                }
            }

            var results = new ReplayItemResult[plan.Count];
            var gate = new object();
            int done = 0;

            // The sink's first failure that is not a cancellation, kept apart from the loop's outcome: Parallel.ForEachAsync
            // reports a loop whose token was cancelled as cancelled, whatever its bodies threw (ForEachAsyncState.Complete),
            // so a sink that failed while the run was being cancelled would go unreported, and the caller would take the
            // sends that its sink holds for every send that began. Once the sink threw anything, a cancellation included, it
            // takes no later send.
            Exception sinkFailure = null;
            bool sinkStopped = false;
            ReplaySendOptions sendOptions = options.ToSendOptions();
            ReplayTransportOptions transport = options.EffectiveTransport;
            Func<int, Task> rawSendEnded = RawSendEnded;
            cancellationToken.ThrowIfCancellationRequested();

            // A raw run, whose one request is raw, sends through a raw sender with the normalized request made once for the
            // run; any other run through a ReplaySender.
            RawRequestImage raw = items[0].Raw;
            RawSender rawSender = null;
            RawSendOptions rawOptions = null;
            if (raw != null)
            {
                rawSender = RawSenderFactory(new RawSenderSetup(transport.ConnectTo, ServerChainPolicyFactory)) ??
                    throw new InvalidOperationException("The raw sender factory returned no sender.");
                rawOptions = new RawSendOptions(
                    options.EffectiveTimeout, options.MaxResponseBytes, raw.ToMessage(), items[0].Provenance);
            }

            using ReplaySender sender = raw != null
                ? null
                : (transport.NeedsOwnSender
                    ? OwnSenderFactory(ReplaySenderSetup.For(transport, credential, ServerChainPolicyFactory, options.AllowWindowsAuth))
                    : SenderFactory()) ??
                    throw new InvalidOperationException("The replay sender factory returned no sender.");
            ReportProgress(context, 0, plan.Count);
            Task loop = Parallel.ForEachAsync(
                plan,
                new ParallelOptions { MaxDegreeOfParallelism = options.Parallelism, CancellationToken = cancellationToken },
                async (step, token) =>
                {
                    ReplayExchange exchange;
                    if (step.Item.Raw != null)
                    {
                        // Only a cancellation before the send began throws; a send that began returns its exchange.
                        exchange = await rawSender.SendAsync(step.Item.Raw, rawOptions, token).ConfigureAwait(false);
                        if (rawSendEnded != null)
                        {
                            await rawSendEnded(step.Id).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        exchange = await sender.SendAsync(step.Item.Draft, sendOptions, token).ConfigureAwait(false);
                    }

                    ReplayVerification verification = null;
                    if (options.Verify && step.Item.Verifiable && exchange.Outcome == ReplayOutcome.Completed)
                    {
                        long maxDecodedBytes = Math.Min(options.MaxResponseBytes, MaxVerifyDecodedBytes);
                        if (options.VerifyDiff)
                        {
                            // One comparison gives the verdict and its detail, which only the sink receives.
                            VerifyDiff diff = await VerifyDiffOperation.CompareAsync(
                                new VerifyDiffRequest(step.Item.Original, exchange, maxDecodedBytes, VerifyDiffLimits),
                                token).ConfigureAwait(false);
                            exchange.SetVerifyDiff(diff);
                            verification = diff.Verification;
                        }
                        else
                        {
                            verification = ReplayVerifier.Compare(step.Item.Original, exchange, maxDecodedBytes, token);
                        }
                    }

                    var result = new ReplayItemResult(
                        step.Id,
                        step.Item.DeviceId,
                        step.Item.RequestNumber,
                        step.Iteration,
                        exchange.Outcome,
                        exchange.StatusCode,
                        exchange.Duration,
                        exchange.Response?.Body.LongLength ?? 0,
                        exchange.Redirects,
                        exchange.Code,
                        verification,
                        step.Item.SourceIndex,
                        step.Item.Sequence,
                        transport.TransportName,
                        transport.HttpVersionName,
                        ReplayTransportOptions.ResponseVersionName(exchange.Version),
                        transport.ClientCertificate != null,
                        transport.WindowsAuth,
                        exchange.AuthHeaderSchemeObserved,
                        exchange.Raw,
                        exchange.RequestBytesWritten,
                        exchange.RequestWrite,
                        exchange.ResponseFraming,
                        exchange.ManagedSendId,
                        exchange.ManagedRefusal,
                        Disposition(options, step.Item, exchange.Outcome, verification),
                        options.VerifyDiff);
                    lock (gate)
                    {
                        // A raw send that began is always recorded, even when the run is being cancelled: it
                        // goes to the sink without the token check that other sends pass, and the cancellation propagates
                        // when the loop ends. A sink that failed ends the run with its failure, cancelled or not.
                        if (!exchange.Raw)
                        {
                            token.ThrowIfCancellationRequested();
                        }

                        if (sink != null && !sinkStopped)
                        {
                            try
                            {
                                sink.Add(result, exchange);
                            }
                            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                            {
                                sinkStopped = true;
                                if (ex is OperationCanceledException)
                                {
                                    throw;
                                }

                                sinkFailure = ex;
                                throw new ReplaySinkException(ex);
                            }
                        }

                        results[step.Id - 1] = result;
                        done++;
                        ReportProgress(context, done, plan.Count);
                    }
                });
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (sinkFailure != null)
            {
                throw new ReplaySinkException(sinkFailure);
            }

            return results;
        }

        private static void ReportProgress(OperationContext context, int done, int total)
        {
            try
            {
                context.Progress.Report(new OperationProgress("replay.send", total == 0 ? null : (double)done / total));
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                // Progress is best effort and cannot fail the operation.
            }
        }

        // Verification disposition follows first provable state and never invents a match.
        internal static ReplayVerificationDisposition Disposition(
            ReplayOptions options, ReplayItem item, ReplayOutcome outcome, ReplayVerification verification)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(item);
            if (!options.Verify)
            {
                return ReplayVerificationDisposition.NotRequested;
            }

            if (outcome != ReplayOutcome.Completed)
            {
                return ReplayVerificationDisposition.NotVerified(ReplayVerificationReason.SendIncomplete);
            }

            if (item.Original == null)
            {
                return ReplayVerificationDisposition.NotVerified(ReplayVerificationReason.NoBaseline);
            }

            if (item.UnverifiableReason is ReplayVerificationReason reason)
            {
                return ReplayVerificationDisposition.NotVerified(reason);
            }

            return verification == null
                ? ReplayVerificationDisposition.NotVerified(ReplayVerificationReason.Unknown)
                : verification.Matches ? ReplayVerificationDisposition.Matched : ReplayVerificationDisposition.Mismatched;
        }

        private static OperationResult<ReplayResult> Failure(
            OperationOutcome outcome, string code, OperationDiagnosticSeverity severity, string message) =>
            OperationResult<ReplayResult>.Failure(outcome, new OperationDiagnostic(code, severity, message));

        // Caller cancellation wins a tie with managed-route closure.
        private static OperationResult<ReplayResult> Cancelled(
            ReplayTransportOptions transport, CancellationToken cancellationToken) =>
            !cancellationToken.IsCancellationRequested &&
                transport?.ManagedRoute?.CancellationToken.IsCancellationRequested == true
                ? Failure(
                    OperationOutcome.Cancelled,
                    ManagedRouteClosedCode,
                    OperationDiagnosticSeverity.Info,
                    "The managed replay route ended, so the replay was cancelled.")
                : Failure(
                    OperationOutcome.Cancelled, "replay.cancelled", OperationDiagnosticSeverity.Info, "Replay was cancelled.");

        // Raw is a raw request's admitted image and Provenance the origin that it inherits; a raw item has no
        // Draft, and is the run's only request.
        internal sealed record ReplayItem(
            string DeviceId,
            long? RequestNumber,
            ProxyConnectionModel Original,
            RequestReplayDraft Draft,
            int? SourceIndex = null,
            long? Sequence = null,
            RawRequestImage Raw = null,
            Uri Provenance = null)
        {
            // Whether verify can compare a replay with the captured response: there is one, with a status, and its body was
            // kept. The GUI records a response without its body with a marker (RequestReplayDraft.ResponseBodyNotKeptHeader),
            // which counts only on an empty body: a stored head can come from a peer, and a forged marker never hides a body
            // from verify. A response that was not captured is not verified, never taken for a status that differs.
            internal bool Verifiable =>
                Original != null &&
                int.TryParse(Original.Status, NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
                !(Original.ResponseHeaders.ContainsKey(RequestReplayDraft.ResponseBodyNotKeptHeader) &&
                    (Original.ResponseBody?.Length ?? 0) == 0);

            // Baseline is unavailable when status is missing or GUI omitted the captured body.
            internal ReplayVerificationReason? UnverifiableReason =>
                Original == null || Verifiable
                    ? null
                    : int.TryParse(Original.Status, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                        ? ReplayVerificationReason.CapturedBodyNotKept
                        : ReplayVerificationReason.CapturedResponseMissing;
        }

        // StoredText is how a capture file's stored text was used (ReplayResult.StoredText); null for other sources.
        internal sealed record Prepared(
            IReadOnlyList<ReplayItem> Items,
            string InputKind,
            string InputSha256,
            OperationResult<ReplayResult> Failure,
            StoredTextSummary StoredText = null);

        internal sealed class PreparedRun
        {
            private PreparedRun(
                Prepared plan,
                ReplayOptions options,
                IReadOnlyList<OperationDiagnostic> diagnostics,
                OperationResult<ReplayResult> failure)
            {
                Plan = plan;
                Options = options;
                Diagnostics = diagnostics;
                Failure = failure;
            }

            internal Prepared Plan { get; }

            internal ReplayOptions Options { get; }

            internal IReadOnlyList<OperationDiagnostic> Diagnostics { get; }

            internal OperationResult<ReplayResult> Failure { get; }

            internal static PreparedRun Succeeded(
                Prepared plan,
                ReplayOptions options,
                IReadOnlyList<OperationDiagnostic> diagnostics) =>
                new(plan, options, diagnostics, null);

            internal static PreparedRun Failed(OperationResult<ReplayResult> failure) =>
                new(null, null, Array.Empty<OperationDiagnostic>(), failure);
        }

        private sealed class ReplayInputException : Exception
        {
            internal ReplayInputException(string code, string diagnosticMessage, Exception innerException = null)
                : base("The replay input is invalid.", innerException)
            {
                Code = code;
                DiagnosticMessage = diagnosticMessage;
            }

            internal string Code { get; }

            internal string DiagnosticMessage { get; }
        }

        private sealed class ReplaySinkException : Exception
        {
            internal ReplaySinkException(Exception innerException)
                : base("The replay sink failed.", innerException)
            {
            }
        }
    }
}
