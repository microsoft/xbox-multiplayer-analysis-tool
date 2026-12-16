// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Replay
{
    // How one request is sent: how long to wait, how much of the response to keep, how many redirects to follow and which
    // HTTP version to ask for.
    internal sealed record ReplaySendOptions(
        TimeSpan Timeout,
        long MaxResponseBytes,
        int MaxRedirects = 0,
        ReplayHttpVersion HttpVersion = ReplayHttpVersion.Auto)
    {
        internal const long DefaultMaxResponseBytes = 16L * 1024 * 1024;

        internal static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(30);

        internal static ReplaySendOptions Default { get; } = new(DefaultTimeout, DefaultMaxResponseBytes);
    }

    // Setup selects one direct, connect-to, proxy, or managed route. Credentials share one allowed origin and no proxy;
    // Windows authentication is never combined with connect-to. ChainPolicyFactory is a test seam for trust roots.
    internal sealed record ReplaySenderSetup(
        ReplayConnectTo ConnectTo = null,
        ReplayProxy Proxy = null,
        X509Certificate2 ClientCertificate = null,
        ReplayCredentialOrigin CredentialOrigin = null,
        Func<X509ChainPolicy> ChainPolicyFactory = null,
        bool WindowsAuth = false,
        ManagedReplayRouteLease ManagedRoute = null)
    {
        internal static ReplaySenderSetup Direct { get; } = new();

        // windowsAuthOrigin is the origin that the run's Windows authentication was allowed for; a run with both a client
        // certificate and Windows authentication was allowed both for the one origin of its requests.
        internal static ReplaySenderSetup For(
            ReplayTransportOptions transport,
            ReplayClientCredential credential = null,
            Func<X509ChainPolicy> chainPolicyFactory = null,
            ReplayCredentialOrigin windowsAuthOrigin = null)
        {
            ArgumentNullException.ThrowIfNull(transport);
            ReplayCredentialOrigin windows = transport.WindowsAuth ? windowsAuthOrigin : null;
            if (credential != null && windows != null && !credential.Origin.Equals(windows))
            {
                throw new ArgumentException(
                    "A client certificate and Windows authentication are allowed for one origin together.", nameof(windowsAuthOrigin));
            }

            return new(
                transport.ConnectTo,
                transport.Proxy,
                credential?.Certificate,
                credential?.Origin ?? windows,
                chainPolicyFactory,
                transport.WindowsAuth,
                transport.ManagedRoute);
        }
    }

    // The one way XMAT sends a replayed or composed request, for the GUI and xmat.exe alike. A replay goes through a proxy
    // only when its sender was made for one (so Local PC capture does not record it otherwise), never sends or keeps
    // cookies of its own, answers an authentication challenge with the Windows credentials that XMAT runs with only when
    // its sender was made for Windows authentication, and then only the one consented origin's Negotiate and NTLM
    // challenges, never answers a proxy's with any, never decompresses (so inspectors see the bytes the server sent) and
    // validates certificates with ReplayTls. It offers a client certificate only when its sender was made for one,
    // and then only to a server that asks for one and proves, before the certificate is sent, that it is the one origin
    // that may receive it. Replay follows redirects itself, at most MaxRedirects of them, and only within the origin it
    // sent to: a server never chooses where the request's headers and body go next, so a hop to another origin, from HTTPS
    // to HTTP or to anything but HTTP and HTTPS is never followed, nor, with a client certificate or Windows
    // authentication, a hop to any origin but the one that may receive them. A sender made for a connect-to endpoint
    // connects only there, and one made for a proxy sends only through it, for every request and redirect; neither falls
    // back to the URL's host. Each hop is recorded, and a redirect built, from what replay put in the request before the
    // HTTP stack sent it, never from what the stack added while sending. With Windows authentication, the Authorization
    // header that the stack added is removed from the live message after each hop, its scheme label alone kept, and the
    // response challenge schemes are recorded without tokens. Managed verdict precedes response semantics;
    // a managed refusal response is never returned as the origin result.
    internal sealed class ReplaySender : IDisposable
    {
        // Why a redirect was not followed; the redirect response is then the result.
        internal const string RedirectOriginChangeCode = "replay.redirect.origin-change";
        internal const string RedirectInsecureCode = "replay.redirect.insecure";
        internal const string RedirectUnsupportedCode = "replay.redirect.unsupported";
        internal const string RedirectLimitCode = "replay.redirect.limit";

        internal const string SendFailedCode = "replay.send.failed";
        internal const string TimeoutCode = "replay.response.timeout";
        internal const string TooLargeCode = "replay.response.too-large";

        // Why a send through a proxy failed: an HTTP 407 was received (Proxy Authentication Required), which is never
        // answered or retried and never taken for the server's response, wherever it came from; the proxy refused the
        // tunnel to an HTTPS server; or it could not be reached.
        internal const string ProxyAuthRequiredCode = "replay.proxy.auth-required";
        internal const string ProxyTunnelFailedCode = "replay.proxy.tunnel-failed";
        internal const string ProxyUnreachableCode = "replay.proxy.unreachable";

        // Bounded retry allowance for transient managed-route capacity.
        internal static TimeSpan ManagedBusyAllowance { get; } = TimeSpan.FromSeconds(1);

        private readonly HttpMessageInvoker _invoker;
        private readonly bool _ownsInvoker;
        private readonly ReplaySenderSetup _setup;

        internal ReplaySender()
            : this(ReplaySenderSetup.Direct)
        {
        }

        // Run-scoped sender; managed routes create a fresh invoker per hop.
        internal ReplaySender(ReplaySenderSetup setup)
        {
            ArgumentNullException.ThrowIfNull(setup);
            if (setup.ManagedRoute != null)
            {
                if (setup.ConnectTo != null || setup.Proxy != null || setup.ClientCertificate != null ||
                    setup.CredentialOrigin != null || setup.WindowsAuth)
                {
                    throw new ArgumentException("A sender for a managed route has no other setting.", nameof(setup));
                }
            }
            else
            {
                _invoker = new HttpMessageInvoker(CreateHandler(setup), disposeHandler: true);
                _ownsInvoker = true;
            }

            _setup = setup;
        }

        // An injected invoker, such as an HttpClient or one over a test handler, belongs to its caller unless ownsInvoker.
        // setup says what its handler was made for (ReplaySenderSetup.Direct when null), which decides how a proxy's
        // failures are reported.
        internal ReplaySender(HttpMessageInvoker invoker, bool ownsInvoker = false, ReplaySenderSetup setup = null)
        {
            ArgumentNullException.ThrowIfNull(invoker);
            if (setup?.ManagedRoute != null)
            {
                throw new ArgumentException("A sender for a managed route makes its own handlers.", nameof(setup));
            }

            _invoker = invoker;
            _ownsInvoker = ownsInvoker;
            _setup = setup ?? ReplaySenderSetup.Direct;
        }

        // Directly, the handler connects to the URL's host; for a connect-to endpoint, only to that endpoint; for a proxy,
        // only to the proxy (FixedProxy), never with proxy credentials, so a 407 is the result. Never the system's or the
        // environment's proxy. Credentials stay unset, so an NTLM or Negotiate challenge is the result, never answered with
        // the user's Windows credentials, except for Windows authentication: then the credentials answer only the consented
        // origin's Negotiate and NTLM challenges (ReplayWindowsCredentials), never ahead of a challenge (PreAuthenticate
        // false). With a client certificate, nothing is offered up front (ClientCertificates stays unset) and TLS sessions
        // are never resumed, so every connection makes a full handshake in which a server that asks for a certificate shows
        // its own first: the certificate goes only to one that passes ReplayServerCertificateCheck for the consented
        // origin.
        internal static SocketsHttpHandler CreateHandler(ReplaySenderSetup setup = null)
        {
            setup ??= ReplaySenderSetup.Direct;
            if (setup.ManagedRoute != null)
            {
                throw new ArgumentException(
                    "A managed route's handlers are made for each hop as it is sent (ManagedHandler).", nameof(setup));
            }

            if (setup.ConnectTo != null && setup.Proxy != null)
            {
                throw new ArgumentException("A sender connects to another endpoint or sends through a proxy, not both.", nameof(setup));
            }

            if (setup.ClientCertificate != null && (setup.Proxy != null || setup.CredentialOrigin == null))
            {
                throw new ArgumentException(
                    "A client certificate needs the one origin that may receive it, and never goes through a proxy.", nameof(setup));
            }

            if (setup.WindowsAuth && (setup.Proxy != null || setup.ConnectTo != null || setup.CredentialOrigin == null))
            {
                throw new ArgumentException(
                    "Windows authentication needs the one origin that may receive it, directly from the URL's host.", nameof(setup));
            }

            var handler = new SocketsHttpHandler
            {
                UseProxy = setup.Proxy != null,
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
            };
            if (setup.WindowsAuth)
            {
                handler.Credentials = new ReplayWindowsCredentials(setup.CredentialOrigin);
                handler.PreAuthenticate = false;
            }

            if (setup.Proxy != null)
            {
                handler.Proxy = new FixedProxy(setup.Proxy);
                handler.DefaultProxyCredentials = null;
            }

            if (setup.ConnectTo != null)
            {
                handler.ConnectCallback = ConnectOnlyTo(setup.ConnectTo);
            }

            // Every connection validates the server's certificate with the replay policy (ReplayTls), from a policy of the
            // handler's own that each handshake clones.
            handler.SslOptions.CertificateRevocationCheckMode = X509RevocationMode.NoCheck;
            handler.SslOptions.CertificateChainPolicy = ReplayTls.ChainPolicy(setup.ChainPolicyFactory);

            if (setup.ClientCertificate != null)
            {
                // The check builds its chain as the handler's handshakes do, from a new policy of the same rules for each
                // check, never one that the handler or another check uses.
                SslClientAuthenticationOptions ssl = handler.SslOptions;
                Func<X509ChainPolicy> testPolicy = setup.ChainPolicyFactory;
                var check = new ReplayServerCertificateCheck(
                    setup.CredentialOrigin,
                    () => ReplayTls.ChainPolicy(testPolicy));
                X509Certificate2 certificate = setup.ClientCertificate;
                ssl.AllowTlsResume = false;
                ssl.LocalCertificateSelectionCallback =
                    (_, targetHost, _, remoteCertificate, _) => Offer(check, certificate, targetHost, remoteCertificate);
            }

            return handler;
        }

        // The run's certificate when the server passes the check, and only a certificate that has its private key: given
        // one without, SslStream would look for one with the same hash in the certificate stores and use that one's key
        // as the store opens it. Otherwise, and on any failure, none.
        private static X509Certificate Offer(
            ReplayServerCertificateCheck check, X509Certificate2 certificate, string targetHost, X509Certificate remoteCertificate)
        {
            try
            {
                return check.Passes(targetHost, remoteCertificate) && certificate.HasPrivateKey ? certificate : null;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                return null;
            }
        }

        // A response with any status code, a transport failure, a timeout and an oversized response are all results. Only
        // the caller's cancellation throws (OperationCanceledException); an invalid draft throws as CreateRequestToSend does.
        internal async Task<ReplayExchange> SendAsync(
            RequestReplayDraft draft,
            ReplaySendOptions options,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(draft);
            ArgumentNullException.ThrowIfNull(options);
            HttpRequestMessage request = draft.CreateRequestToSend();
            ApplyVersion(request, options.HttpVersion);

            // The origin that the request inherits: the one that it was captured, saved or first sent for, or
            // else the URL that it is sent to, kept whole as the draft keeps its origin, so an IPv6 zone survives.
            Uri provenance = draft.CapturedOrigin ?? request.RequestUri;

            // The same bytes as the request content: a body from SetBodyBytes is shared, not copied.
            byte[] body = draft.GetBodyBytes();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.Timeout);
            DateTime started = DateTime.UtcNow;
            var stopwatch = Stopwatch.StartNew();
            int redirects = 0;
            ReplayMessage sent = null;
            string observed = null;

            // Managed redirects keep one send ID but use a fresh connection/handler per hop.
            ManagedReplayRouteLease route = _setup.ManagedRoute;
            Guid? managedSendId = route != null ? Guid.NewGuid() : null;
            using var hopInvoker = new ManagedHopInvoker();
            ManagedHopConnector connector = null;
            try
            {
                while (true)
                {
                    if (request.Content == null)
                    {
                        body = Array.Empty<byte>();
                    }

                    Hop hop = Hop.Of(request, body);
                    HttpMessageInvoker invoker = _invoker;
                    if (managedSendId is Guid sendId)
                    {
                        if (!ManagedReplayHop.IsManagedScope(hop.Uri))
                        {
                            return Failure(
                                ReplayOutcome.Failed, ReplayOperation.ManagedRouteScopeCode, sent, hop.Uri, started, redirects,
                                stopwatch, error: null, observed, provenance, managedSendId);
                        }

                        connector = new ManagedHopConnector(
                            route, new ManagedReplayHop(hop.Method.Method, hop.Uri, sendId, redirects));
                        invoker = hopInvoker.Replace(route, connector);
                    }

                    sent = DescribeRequest(hop, AttemptedVersion(hop));
                    observed = null;
                    HttpResponseMessage received;
                    try
                    {
                        received = await invoker.SendAsync(request, timeout.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        // What the HTTP stack added to the live message for Windows authentication goes now, whatever the
                        // send did: only its scheme label is kept, for this hop.
                        if (_setup.WindowsAuth)
                        {
                            observed = Scrub(request);
                        }
                    }

                    using HttpResponseMessage response = received;
                    if (_setup.WindowsAuth && response.RequestMessage != null && !ReferenceEquals(response.RequestMessage, request))
                    {
                        Scrub(response.RequestMessage);
                    }

                    sent = DescribeRequest(hop, SentVersion(response.Version));

                    // The capture's verdict comes before anything that the response says: it set the verdict before it wrote
                    // a byte of the response, which is then its refusal, never the server's, whatever its status.
                    if (connector?.Refusal is ManagedReplayRefusal refusal)
                    {
                        return Refused(refusal, sent, hop.Uri, started, redirects, stopwatch, provenance, managedSendId);
                    }

                    // A 407 on a run through a proxy asks for proxy authentication, which XMAT never gives, whichever hop it
                    // answers and whether the proxy or a server inside its tunnel sent it: it is never the server's response.
                    if (_setup.Proxy != null && response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
                    {
                        return Failure(
                            ReplayOutcome.Failed, ProxyAuthRequiredCode, sent, hop.Uri, started, redirects, stopwatch, error: null,
                            observed, provenance);
                    }

                    string stopCode = null;
                    if (options.MaxRedirects > 0 && IsRedirect(response))
                    {
                        Uri location = ResolveLocation(hop.Uri, response.Headers.NonValidated);
                        stopCode = CheckRedirect(hop.Uri, location);
                        if (stopCode == null && !MayReceiveCredentials(location))
                        {
                            stopCode = RedirectOriginChangeCode;
                        }

                        if (stopCode == null && redirects >= options.MaxRedirects)
                        {
                            stopCode = RedirectLimitCode;
                        }

                        if (stopCode == null)
                        {
                            HttpRequestMessage next = CreateRedirect(hop, response.StatusCode, location);
                            request.Dispose();
                            request = next;
                            redirects++;
                            continue;
                        }
                    }

                    // HEAD, 1xx, 204 and 304 responses have no body, whatever their Content-Length says.
                    bool hasBody = hop.Method != HttpMethod.Head && (int)response.StatusCode >= 200 &&
                        response.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.NotModified);
                    (byte[] responseBody, bool tooLarge) = hasBody
                        ? await ReadBoundedAsync(response.Content, options.MaxResponseBytes, timeout.Token).ConfigureAwait(false)
                        : (Array.Empty<byte>(), false);
                    return new ReplayExchange
                    {
                        Outcome = tooLarge ? ReplayOutcome.TooLarge : ReplayOutcome.Completed,
                        Code = tooLarge ? TooLargeCode : stopCode,
                        Request = sent,
                        RequestUri = hop.Uri,
                        Started = started,
                        Response = DescribeResponse(response, responseBody, _setup.WindowsAuth),
                        StatusCode = (int)response.StatusCode,
                        ReasonPhrase = response.ReasonPhrase,
                        Version = response.Version,
                        Duration = stopwatch.Elapsed,
                        Redirects = redirects,
                        AuthHeaderSchemeObserved = observed,
                        ProvenanceOrigin = provenance,
                        ManagedSendId = managedSendId,
                    };
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (connector?.Refusal is ManagedReplayRefusal refusal)
                {
                    return Refused(refusal, sent, request.RequestUri, started, redirects, stopwatch, provenance, managedSendId);
                }

                return Failure(
                    ReplayOutcome.TimedOut, TimeoutCode, sent, request.RequestUri, started, redirects, stopwatch, error: null, observed,
                    provenance, managedSendId);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (connector?.Refusal is ManagedReplayRefusal refusal)
                {
                    return Refused(refusal, sent, request.RequestUri, started, redirects, stopwatch, provenance, managedSendId);
                }

                // A 407 is the proxy's answer, never an error of the send: auth-required keeps no exception, whether the
                // 407 answered the request or the CONNECT of its tunnel. A Windows-authentication send keeps none either.
                string code = FailureCode(ex);
                return Failure(
                    ReplayOutcome.Failed, code, sent, request.RequestUri, started, redirects, stopwatch,
                    code == ProxyAuthRequiredCode || _setup.WindowsAuth ? null : ex, observed, provenance, managedSendId);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex) && ex is not OperationCanceledException)
            {
                if (connector?.Refusal is ManagedReplayRefusal refusal)
                {
                    return Refused(refusal, sent, request.RequestUri, started, redirects, stopwatch, provenance, managedSendId);
                }

                // Anything else a server can provoke, such as a Location the URL parser refuses, ends this send only.
                return Failure(
                    ReplayOutcome.Failed, SendFailedCode, sent, request.RequestUri, started, redirects, stopwatch,
                    _setup.WindowsAuth ? null : ex, observed, provenance, managedSendId);
            }
            finally
            {
                request.Dispose();
            }
        }

        public void Dispose()
        {
            if (_ownsInvoker)
            {
                _invoker.Dispose();
            }
        }

        private static ReplayExchange Failure(
            ReplayOutcome outcome,
            string code,
            ReplayMessage sent,
            Uri requestUri,
            DateTime started,
            int redirects,
            Stopwatch stopwatch,
            Exception error,
            string observed,
            Uri provenance,
            Guid? managedSendId = null,
            string managedRefusal = null) =>
            new()
            {
                Outcome = outcome,
                Code = code,
                Request = sent,
                RequestUri = requestUri,
                Started = started,
                Duration = stopwatch.Elapsed,
                Redirects = redirects,
                Error = error,
                AuthHeaderSchemeObserved = observed,
                ProvenanceOrigin = provenance,
                ManagedSendId = managedSendId,
                ManagedRefusal = managedRefusal,
            };

        // The capture refused the managed hop: the send failed, and the response that the capture wrote is not kept.
        private static ReplayExchange Refused(
            ManagedReplayRefusal refusal,
            ReplayMessage sent,
            Uri requestUri,
            DateTime started,
            int redirects,
            Stopwatch stopwatch,
            Uri provenance,
            Guid? managedSendId) =>
            Failure(
                ReplayOutcome.Failed, ReplayOperation.ManagedRouteRefusedCode, sent, requestUri, started, redirects, stopwatch,
                error: null, observed: null, provenance, managedSendId, ManagedReplayRefusals.ToCode(refusal));

        // Windows authentication: the scheme label of the Authorization header that the HTTP stack put on the live message,
        // "Negotiate" or "NTLM" (null for any other, or for none), then that header removed, whatever reading its label did,
        // so no token stays in the message once its hop is sent. Never throws.
        private static string Scrub(HttpRequestMessage message)
        {
            string label = null;
            try
            {
                if (message.Headers.NonValidated.TryGetValues("Authorization", out HeaderStringValues values))
                {
                    foreach (string value in values)
                    {
                        int space = value.IndexOf(' ', StringComparison.Ordinal);
                        string scheme = space < 0 ? value : value[..space];
                        label = scheme.Equals("Negotiate", StringComparison.OrdinalIgnoreCase) ? "Negotiate"
                            : scheme.Equals("NTLM", StringComparison.OrdinalIgnoreCase) ? "NTLM"
                            : null;
                        break;
                    }
                }
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                label = null;
            }
            finally
            {
                try
                {
                    message.Headers.Remove("Authorization");
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    // HttpRequestHeaders removes a header it knows without failing; the message is disposed when the send ends.
                }
            }

            return label;
        }

        private static bool IsRedirect(HttpResponseMessage response) =>
            response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

        // Through a proxy, every connection goes to the proxy, so a connection or name failure is the proxy's, and the HTTP
        // stack reports the CONNECT of an HTTPS request that the proxy did not answer with 200 as a tunnel error with that
        // status. Managed open failures retain route codes; once the route is noncurrent use ManagedRouteClosedCode.
        // Any other failure, and every failure of a direct or connect-to send, is SendFailedCode.
        private string FailureCode(Exception ex)
        {
            if (_setup.ManagedRoute != null)
            {
                for (Exception inner = ex; inner != null; inner = inner.InnerException)
                {
                    if (inner is ManagedReplayRouteException route)
                    {
                        return route.Code;
                    }
                }

                return _setup.ManagedRoute.IsCurrent ? SendFailedCode : ReplayOperation.ManagedRouteClosedCode;
            }

            if (_setup.Proxy != null && ex is HttpRequestException failure)
            {
                switch (failure.HttpRequestError)
                {
                    case HttpRequestError.ProxyTunnelError:
                        return failure.StatusCode == HttpStatusCode.ProxyAuthenticationRequired
                            ? ProxyAuthRequiredCode
                            : ProxyTunnelFailedCode;
                    case HttpRequestError.ConnectionError:
                    case HttpRequestError.NameResolutionError:
                        return ProxyUnreachableCode;
                }
            }

            return SendFailedCode;
        }

        // An explicit version is asked for exactly: the request fails rather than go out with another. Auto keeps what the
        // request factory chose, HTTP/2 or lower, as replay has always sent. Redirects keep the version of the request.
        private static void ApplyVersion(HttpRequestMessage request, ReplayHttpVersion version)
        {
            if (version == ReplayHttpVersion.Auto)
            {
                return;
            }

            request.Version = version == ReplayHttpVersion.Http2 ? HttpVersion.Version20 : HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }

        // Connects every connection of the handler to target, whatever the URL's host resolves to, and to nothing else: a
        // failure fails the send. The handler then sets up TLS for the URL's host, so the server name sent and the
        // certificate name checked stay the URL's.
        private static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> ConnectOnlyTo(
            ReplayConnectTo target) =>
            async (_, cancellationToken) =>
            {
                IPEndPoint endpoint = target.ToEndPoint();
                var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };

        // Per-hop in-memory handler; FixedProxy formats absolute targets and is never connected to.
        private static SocketsHttpHandler ManagedHandler(ManagedReplayRouteLease route, ManagedHopConnector connector) =>
            new()
            {
                UseProxy = true,
                Proxy = new FixedProxy(route.Proxy),
                DefaultProxyCredentials = null,
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                MaxConnectionsPerServer = 1,
                PooledConnectionLifetime = TimeSpan.Zero,
                ConnectCallback = connector.ConnectAsync,
            };

        // The version of the request line that the HTTP stack sent on the connection that answered, never the version that
        // the server's status line names: the response's on an HTTP/2 connection, the only kind whose responses have a
        // version of 2 or more (an HTTP/1.x connection refuses a status line naming one), and HTTP/1.1 on an HTTP/1.x
        // connection, which the stack writes for every request that XMAT makes (HTTP/1.1, or HTTP/2 or lower), also when
        // the server answers HTTP/1.0.
        private static Version SentVersion(Version responseVersion) =>
            responseVersion.Major >= 2 ? responseVersion : HttpVersion.Version11;

        // The version a request goes out with before any response says otherwise: cleartext HTTP never upgrades to
        // HTTP/2 when a lower version is allowed, so only HTTPS can start with the requested version.
        private static Version AttemptedVersion(Hop hop) =>
            hop.Uri.Scheme == Uri.UriSchemeHttp && hop.VersionPolicy != HttpVersionPolicy.RequestVersionExact
                ? HttpVersion.Version11
                : hop.Version;

        // The absolute target of the Location header, or null when there is none or it cannot be resolved.
        private static Uri ResolveLocation(Uri current, HttpHeadersNonValidated headers)
        {
            if (!headers.TryGetValues("Location", out HeaderStringValues values) || values.Count != 1)
            {
                return null;
            }

            string location = values.First().Trim();
            return Uri.TryCreate(current, location, out Uri target) && target.IsAbsoluteUri ? target : null;
        }

        // Null when the redirect may be followed; otherwise the code that says why not. Redirect admission requires both the
        // legacy authority comparison and equality of scheme, canonical IDN host and effective port
        // (ReplayAuthority.SameOrigin); failed canonicalization never authorizes a redirect.
        private static string CheckRedirect(Uri from, Uri to)
        {
            if (to == null || (to.Scheme != Uri.UriSchemeHttp && to.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(to.UserInfo))
            {
                return RedirectUnsupportedCode;
            }

            if (ReplayDestination.IsScopedIpv6(to))
            {
                return ReplayDestination.ScopedIpv6Code;
            }

            if (from.Scheme == Uri.UriSchemeHttps && to.Scheme == Uri.UriSchemeHttp)
            {
                return RedirectInsecureCode;
            }

            return ReplayAuthority.SameOrigin(from, to) ? null : RedirectOriginChangeCode;
        }

        // Credentialed runs additionally require equality with the frozen consented origin: a sender that may offer
        // credentials follows a redirect only to the one origin that may receive them, compared as the consent compares
        // origins (ReplayCredentialOrigin). CheckRedirect already holds each hop to the one before it, and a run's first
        // hop is to that origin; this holds every hop to the origin itself.
        private bool MayReceiveCredentials(Uri location) =>
            _setup.CredentialOrigin == null || _setup.CredentialOrigin.Equals(ReplayCredentialOrigin.Of(location));

        // As browsers and HttpClient do, 303 makes the next request a GET (a HEAD stays a HEAD) without the body, and 301
        // and 302 turn a POST into a GET without the body; otherwise the method and body go to the same-origin target. The
        // next request is built from the hop as replay made it, never from the message that the HTTP stack sent.
        private static HttpRequestMessage CreateRedirect(Hop hop, HttpStatusCode status, Uri location)
        {
            HttpMethod method = hop.Method;
            bool keepBody = true;
            if (status == HttpStatusCode.SeeOther)
            {
                method = method == HttpMethod.Head ? HttpMethod.Head : HttpMethod.Get;
                keepBody = false;
            }
            else if ((status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found) && method == HttpMethod.Post)
            {
                method = HttpMethod.Get;
                keepBody = false;
            }

            // The resolved target as it is: re-parsing its escaped form can fail, and a fragment is never sent.
            var next = new HttpRequestMessage(method, location)
            {
                Version = hop.Version,
                VersionPolicy = hop.VersionPolicy,
            };
            foreach (KeyValuePair<string, string[]> header in hop.Headers)
            {
                next.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (keepBody && hop.ContentHeaders != null)
            {
                // The first hop's kind of content (ProxyHttpRequestFactory), so the body can still go duplex over HTTP/2:
                // HttpClient waits for a ByteArrayContent's whole upload before it returns the response, and an origin
                // that answers while it reads would stall it.
                next.Content = ProxyHttpRequestFactory.CreateContent(hop.Body);
                foreach (KeyValuePair<string, string[]> header in hop.ContentHeaders)
                {
                    if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        next.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }
            }

            return next;
        }

        // Reads at most maxBytes of the body; a larger body is not kept.
        private static async Task<(byte[] Body, bool TooLarge)> ReadBoundedAsync(
            HttpContent content, long maxBytes, CancellationToken cancellationToken)
        {
            if (content == null)
            {
                return (Array.Empty<byte>(), false);
            }

            if (content.Headers.ContentLength > maxBytes)
            {
                return (Array.Empty<byte>(), true);
            }

            using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return (Array.Empty<byte>(), true);
                }

                buffer.Write(chunk, 0, read);
            }

            return (buffer.ToArray(), false);
        }

        // The request in HTTP/1.1 form, with the Host and Content-Length values the HTTP stack sends: Host is the URL's
        // authority in ASCII (ReplayAuthority). Only the hop as replay made it is described, never what the stack added.
        private static ReplayMessage DescribeRequest(Hop hop, Version version)
        {
            var headers = new List<KeyValuePair<string, string>> { new("Host", ReplayAuthority.Ascii(hop.Uri)) };
            headers.AddRange(Flatten(hop.Headers));
            var contentHeaders = hop.ContentHeaders == null
                ? new List<KeyValuePair<string, string>>()
                : Flatten(hop.ContentHeaders)
                    .Where(header => !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            if (hop.Body.Length > 0)
            {
                contentHeaders.Add(new("Content-Length", hop.Body.Length.ToString(CultureInfo.InvariantCulture)));
            }

            return new ReplayMessage(
                $"{hop.Method.Method} {hop.Uri.PathAndQuery} {ReplayMessage.FormatVersion(version)}",
                headers,
                contentHeaders,
                hop.Body);
        }

        // The HTTP stack removes the chunked framing from the body, so Transfer-Encoding no longer describes it. For Windows
        // authentication, each WWW-Authenticate and Proxy-Authenticate value is recorded without the tokens of its
        // Negotiate, NTLM and Kerberos challenges, and not at all when it is not a challenge list (ReplayAuthChallenges).
        private static ReplayMessage DescribeResponse(HttpResponseMessage response, byte[] body, bool windowsAuth)
        {
            List<KeyValuePair<string, string>> headers = Flatten(response.Headers.NonValidated)
                .Where(header => !header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                .ToList();
            List<KeyValuePair<string, string>> contentHeaders =
                response.Content == null ? null : Flatten(response.Content.Headers.NonValidated);
            return new(
                $"{ReplayMessage.FormatVersion(response.Version)} {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd(),
                windowsAuth ? WithoutTokens(headers) : headers,
                windowsAuth && contentHeaders != null ? WithoutTokens(contentHeaders) : contentHeaders,
                body);
        }

        // Each challenge value as ReplayAuthChallenges records it, left out when it gives none; every other header as it is.
        private static List<KeyValuePair<string, string>> WithoutTokens(List<KeyValuePair<string, string>> headers)
        {
            var kept = new List<KeyValuePair<string, string>>(headers.Count);
            foreach (KeyValuePair<string, string> header in headers)
            {
                if (!ReplayAuthChallenges.IsChallengeHeader(header.Key))
                {
                    kept.Add(header);
                    continue;
                }

                string value = ReplayAuthChallenges.Sanitize(header.Value);
                if (value != null)
                {
                    kept.Add(new(header.Key, value));
                }
            }

            return kept;
        }

        private static List<KeyValuePair<string, string>> Flatten(HttpHeadersNonValidated headers)
        {
            var result = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, HeaderStringValues> header in headers)
            {
                foreach (string value in header.Value)
                {
                    result.Add(new(header.Key, value));
                }
            }

            return result;
        }

        private static List<KeyValuePair<string, string>> Flatten(IReadOnlyList<KeyValuePair<string, string[]>> headers) =>
            headers.SelectMany(header => header.Value.Select(value => new KeyValuePair<string, string>(header.Key, value))).ToList();

        // One hop as replay made it, taken before the HTTP stack sends it: the stack can add to the message while it
        // sends (an authentication header, for one), and none of that is recorded or sent again on a redirect. Headers
        // keep their order and values; ContentHeaders is null without content; Body is the content's own array, or empty.
        private sealed record Hop(
            HttpMethod Method,
            Uri Uri,
            Version Version,
            HttpVersionPolicy VersionPolicy,
            IReadOnlyList<KeyValuePair<string, string[]>> Headers,
            IReadOnlyList<KeyValuePair<string, string[]>> ContentHeaders,
            byte[] Body)
        {
            internal static Hop Of(HttpRequestMessage request, byte[] body) =>
                new(
                    request.Method,
                    request.RequestUri,
                    request.Version,
                    request.VersionPolicy,
                    Snapshot(request.Headers.NonValidated),
                    request.Content == null ? null : Snapshot(request.Content.Headers.NonValidated),
                    request.Content == null ? Array.Empty<byte>() : body);

            private static List<KeyValuePair<string, string[]>> Snapshot(HttpHeadersNonValidated headers) =>
                headers.Select(header => new KeyValuePair<string, string[]>(header.Key, header.Value.ToArray())).ToList();
        }

        // Retry only pre-open busy capacity on the same lease/hop; no request can be sent twice.
        // HTTP timeout/cancellation remains authoritative, avoiding a competing linked-token outcome.
        private sealed class ManagedHopConnector
        {
            private static readonly TimeSpan FirstBusyDelay = TimeSpan.FromMilliseconds(25);
            private static readonly TimeSpan LongestBusyDelay = TimeSpan.FromMilliseconds(200);

            private readonly ManagedReplayRouteLease _route;
            private readonly ManagedReplayHop _hop;
            private ManagedReplayStream _stream;
            private int _connected;

            internal ManagedHopConnector(ManagedReplayRouteLease route, ManagedReplayHop hop)
            {
                _route = route;
                _hop = hop;
            }

            internal ManagedReplayRefusal? Refusal => Volatile.Read(ref _stream)?.Refusal;

            internal async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
            {
                if (Interlocked.Exchange(ref _connected, 1) != 0)
                {
                    throw new InvalidOperationException("A managed replay hop has one connection.");
                }

                ManagedReplayStream stream;
                try
                {
                    stream = await _route.OpenStreamAsync(_hop, client: null, cancellationToken).ConfigureAwait(false);
                }
                catch (ManagedReplayRouteException refused) when (IsBusy(refused))
                {
                    stream = await OpenOnceFreeAsync(cancellationToken).ConfigureAwait(false);
                }

                Volatile.Write(ref _stream, stream);
                return stream;
            }

            private static bool IsBusy(ManagedReplayRouteException refused) =>
                refused.Code == ReplayOperation.ManagedRouteBusyCode;

            // Retry busy until allowance/route end; only caller cancellation throws OperationCanceledException.
            private async Task<ManagedReplayStream> OpenOnceFreeAsync(CancellationToken cancellationToken)
            {
                using var allowance = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _route.CancellationToken);
                allowance.CancelAfter(ManagedBusyAllowance);
                TimeSpan delay = FirstBusyDelay;
                try
                {
                    while (true)
                    {
                        await Task.Delay(delay, allowance.Token).ConfigureAwait(false);
                        try
                        {
                            return await _route.OpenStreamAsync(_hop, client: null, allowance.Token)
                                .ConfigureAwait(false);
                        }
                        catch (ManagedReplayRouteException refused) when (IsBusy(refused))
                        {
                            delay = delay * 2 < LongestBusyDelay ? delay * 2 : LongestBusyDelay;
                        }
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ManagedReplayRouteException(
                        _route.IsCurrent ? ReplayOperation.ManagedRouteBusyCode : ReplayOperation.ManagedRouteClosedCode);
                }
            }
        }

        private sealed class ManagedHopInvoker : IDisposable
        {
            private HttpMessageInvoker _current;

            internal HttpMessageInvoker Replace(ManagedReplayRouteLease route, ManagedHopConnector connector)
            {
                _current?.Dispose();
                _current = new HttpMessageInvoker(ManagedHandler(route, connector), disposeHandler: true);
                return _current;
            }

            public void Dispose() => _current?.Dispose();
        }
    }
}
