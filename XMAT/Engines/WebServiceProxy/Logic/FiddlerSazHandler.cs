// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.Operations.Processes;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture
{
    internal sealed record FiddlerSazImportResult(
        ProxyConnectionsCollection Records,
        int SkippedIncompleteFrames,
        int SkippedMalformedHeaderLines,
        ImportedCaptureSource Source,
        NetworkShapingMetadata Shaping = null);

    internal sealed class FiddlerSazHeaderLimitException : Exception
    {
        internal FiddlerSazHeaderLimitException(Exception innerException = null)
            : base(
                "The SAZ message headers exceed a supported safety limit.",
                innerException)
        {
        }
    }

    public static class FiddlerSazHandler
    {
        // Per request or response: header lines exclude the start and empty/whitespace separator lines; raw bytes
        // include the start line, every header line and their CRLFs, and the separator line. Malformed lines count.
        // These limits cover tested sanitizer cases, not every possible writer output.
        internal const int MaxHeaderLinesPerMessage = 16_384;
        internal const int MaxRawHeaderBytesPerMessage = 16 * 1024 * 1024;
        private const int EntryReadBufferBytes = 64 * 1024;

        // Fiddler's process flag ("name:pid") and XMAT's flags for the process start time and attribution state.
        internal const string ProcessInfoFlag = "x-ProcessInfo";
        internal const string ProcessStartTimeFlag = "x-xmat-clientprocess-starttime";
        internal const string ProcessStatusFlag = "x-xmat-clientprocess-status";

        // XMAT's exact values, which an import restores when the flag is present and valid. A sanitized archive never
        // carries the client address, the request path (it can hold query secrets) or the process.
        private const string RequestNumberFlag = "x-xmat-request-number";
        private const string ConnectionIdFlag = "x-xmat-connection-id";
        private const string RequestTimestampFlag = "x-xmat-request-timestamp";
        private const string ResponseTimestampFlag = "x-xmat-response-timestamp";
        private const string SchemeFlag = "x-xmat-scheme";
        private const string RequestTargetFormFlag = "x-xmat-request-target-form";
        private const string RequestHostFlag = "x-xmat-request-host";
        private const string RequestPortFlag = "x-xmat-request-port";
        private const string RequestPathFlag = "x-xmat-request-path";
        private const string ClientIpFlag = "x-xmat-clientip";

        // A streamed response's trailer lines and the body bytes its capture kept when it passed the capture limit. A
        // sanitized archive never carries the trailers, whose values can hold secrets.
        private const string ResponseTrailersFlag = "x-xmat-response-trailers";
        private const string ResponseBodyTruncatedAtFlag = "x-xmat-response-body-truncated-at";
        private const string ResponseBodyOmittedFlag = "x-xmat-response-body-omitted";
        private const string ResponseInterventionFlag = "x-xmat-response-intervention";

        // A session's header history (ProxyConnectionModel.HeaderProvenance) as "-1" (unknown), "0" (no known loss) or "1"
        // (uninspectable), which both archives carry so that a later import keeps it. An archive without the flag, such
        // as Fiddler's or an older XMAT's, has an unknown history; any other value, or values that disagree, read as
        // uninspectable, and header lines that the import itself leaves out always make the session uninspectable.
        private const string HeadersUninspectableFlag = "x-xmat-headers-uninspectable";

        // Archives carry only a managed send ID and hop, never a route token.
        // Invalid or conflicting values mean no hop.
        private const string ManagedReplayFlag = "x-xmat-managed-replay";
        private const string EgressFlag = "x-xmat-egress";
        private const string HarRequestVersionUnknownFlag = "x-xmat-har-request-version-unknown";
        private const string HarResponseVersionUnknownFlag = "x-xmat-har-response-version-unknown";

        // "utf-8" when the export wrote that message's start line and headers as UTF-8 because Latin-1 can't hold one of
        // their characters; without the flag they are Latin-1. The flags describe the archive's bytes, which an XMAT import
        // reads back as the same text, not how a device sent the message.
        private const string RequestHeaderEncodingFlag = "x-xmat-request-header-encoding";
        private const string ResponseHeaderEncodingFlag = "x-xmat-response-header-encoding";
        private const string Utf8HeaderEncoding = "utf-8";
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private enum HeaderEncodingHint
        {
            Latin1,
            Utf8,
            Unusable,
        }

        enum EntryType
        {
            Request,
            Response,
            Meta
        }

        private static readonly Dictionary<EntryType, string> EntryTypeMap = new()
        {
            {EntryType.Request,   "_c.txt" },
            {EntryType.Response,  "_s.txt" },
            {EntryType.Meta,      "_m.xml" },
        };

        public static int GetFrameNumber(string filename)
        {
            string number = filename.Substring(0, filename.IndexOf('_'));
            return int.Parse(number);
        }

        public static ProxyConnectionModel FromFiddlerFrame(UInt32 frameId, ZipArchiveEntry cFileStream, ZipArchiveEntry mFileStream, ZipArchiveEntry sFileStream)
        {
            return FromFiddlerFrame(
                frameId,
                cFileStream,
                mFileStream,
                sFileStream,
                out _);
        }

        private static ProxyConnectionModel FromFiddlerFrame(
            UInt32 frameId,
            ZipArchiveEntry cFileStream,
            ZipArchiveEntry mFileStream,
            ZipArchiveEntry sFileStream,
            out int skippedMalformedHeaderLines)
        {
            // Requests and responses are parsed as they decompress, so the header limits stop an entry before the rest
            // of it is read; the small metadata entry is read whole.
            using Stream request = OpenEntryForParsing(cFileStream);
            using var metadata = mFileStream == null
                ? null
                : ZipUtilities.DecompressEntryToMemory(mFileStream);
            using Stream response = OpenEntryForParsing(sFileStream);

            return FromFiddlerFrame(
                frameId,
                request,
                metadata,
                response,
                out skippedMalformedHeaderLines);
        }

        private static Stream OpenEntryForParsing(ZipArchiveEntry entry)
        {
            return entry == null
                ? null
                : new LookaheadReadStream(
                    new BufferedStream(
                        entry.Open(),
                        EntryReadBufferBytes));
        }

        internal static ProxyConnectionModel FromFiddlerFrame(
            UInt32 frameId,
            Stream requestStream,
            Stream metadataStream,
            Stream responseStream)
        {
            return FromFiddlerFrame(
                frameId,
                requestStream,
                metadataStream,
                responseStream,
                out _);
        }

        internal static ProxyConnectionModel FromFiddlerFrame(
            UInt32 frameId,
            Stream requestStream,
            Stream metadataStream,
            Stream responseStream,
            out int skippedMalformedHeaderLines)
        {
            skippedMalformedHeaderLines = 0;
            string status = string.Empty;
            DateTime requestTime = DateTime.MinValue;
            TimeSpan duration = TimeSpan.FromMilliseconds(0);
            string scheme = string.Empty;
            string hostAndPort = string.Empty;
            string targetAuthority = null;
            bool originTargetRestored = false;
            string method = string.Empty;
            string call = string.Empty;
            string requestHeaders = string.Empty;
            byte[] requestBody = null;
            string responseHeaders = string.Empty;
            byte[] responseBody = null;
            string clientIP = @"0.0.0.0";

            // REQUEST NUMBER & ID
            Int64 id = Convert.ToInt64(frameId);

            // The frame metadata (###_m.xml) says how the export wrote each message's start line and headers, so it is read
            // first. Metadata that isn't XML fails the frame below, where it always has; until then the messages are
            // read as Latin-1.
            string metadataText = null;
            XDocument xmldata = null;
            if (metadataStream != null)
            {
                RewindIfSeekable(metadataStream);
                using (var mFile = new StreamReader(
                    metadataStream,
                    Encoding.UTF8,
                    true,
                    1024,
                    true))
                {
                    metadataText = mFile.ReadToEnd();
                }
                xmldata = TryParseXml(metadataText);
            }
            HeaderEncodingHint requestEncoding = ReadHeaderEncoding(xmldata, RequestHeaderEncodingFlag);
            HeaderEncodingHint responseEncoding = ReadHeaderEncoding(xmldata, ResponseHeaderEncodingFlag);
            // An encoding that XMAT doesn't write, or flags that disagree, can't be trusted: that message is read as
            // Latin-1, which keeps its bytes, and the session is uninspectable like one whose header lines were left out.
            bool headersLost = requestEncoding == HeaderEncodingHint.Unusable ||
                responseEncoding == HeaderEncodingHint.Unusable;

            // Read the client part of the frame (###_c.txt)
            if (requestStream != null)
            {
                RewindIfSeekable(requestStream);
                using (var cFile = new BinaryReader(requestStream, Encoding.Latin1, true))
                {
                    var requestHeaderBytes = 0;
                    var firstLine = ReadHeaderLine(
                        cFile,
                        ref requestHeaderBytes);
                    if (!string.IsNullOrEmpty(firstLine) && firstLine.IndexOf(' ') < 0)
                    {
                        return null;
                    }

                    var originalHeaderLines = HasOriginTargetFlag(xmldata) ? new StringBuilder() : null;
                    SazHeaderFields reqHeaders = ReadHeaders(
                        cFile,
                        ref requestHeaderBytes,
                        ref skippedMalformedHeaderLines,
                        originalHeaderLines);
                    string host = reqHeaders["Host"];

                    // REQUEST BODY
                    requestBody = cFile.ReadToEnd();

                    // REQUEST HEADERS, as the export wrote them
                    requestHeaders = $"{firstLine}\r\n{reqHeaders}";
                    string originalHeaders = originalHeaderLines == null ? null : $"{firstLine}\r\n{originalHeaderLines}";
                    if (requestEncoding == HeaderEncodingHint.Utf8)
                    {
                        if (TryDecodeUtf8(requestHeaders, out string decoded))
                        {
                            // The first line and the Host value are whole characters of that text, so they decode too.
                            requestHeaders = decoded;
                            _ = TryDecodeUtf8(firstLine, out firstLine);
                            _ = TryDecodeUtf8(host, out host);
                            if (originalHeaders != null && !TryDecodeUtf8(originalHeaders, out originalHeaders))
                                originalHeaders = null;
                        }
                        else
                        {
                            headersLost = true;
                            originalHeaders = null;
                        }
                    }
                    if (originalHeaders != null &&
                        TryRestoreOriginTarget(originalHeaders, out string restoredHeaders, out string restoredScheme))
                    {
                        requestHeaders = restoredHeaders;
                        firstLine = requestHeaders[..requestHeaders.IndexOf("\r\n", StringComparison.Ordinal)];
                        scheme = restoredScheme;
                        originTargetRestored = true;
                    }
                    hostAndPort = host;

                    if (!string.IsNullOrEmpty(firstLine))
                    {
                        var firstLineSplit = firstLine.Split(' ');

                        // METHOD
                        method = firstLineSplit[0];

                        // CALL & SCHEME: an absolute http, https or ftp URL gives the scheme, the path and query, and the
                        // authority, which takes precedence over the Host header (RFC 9112 3.2.2). Any other target, such as a
                        // path, *, a CONNECT's authority, or what Uri reads as a file or UNC path, is kept as written, with an
                        // unknown scheme rather than a guess.
                        call = firstLineSplit[1];
                        if (TryReadAbsoluteTarget(method, call, out Uri target, out targetAuthority))
                        {
                            call = target.PathAndQuery;
                            scheme = target.Scheme;
                            hostAndPort = targetAuthority ?? host;
                        }
                    }
                }
            }

            // Read the server part of the frame(###_s.txt)
            if (responseStream != null)
            {
                RewindIfSeekable(responseStream);
                using (var sFile = new BinaryReader(responseStream, Encoding.Latin1, true))
                {
                    var responseHeaderBytes = 0;
                    var firstLine = ReadHeaderLine(
                        sFile,
                        ref responseHeaderBytes);

                    if (!string.IsNullOrEmpty(firstLine))
                    {
                        if (firstLine.IndexOf(' ') < 0)
                        {
                            // A skipped frame contributes no malformed-header count.
                            skippedMalformedHeaderLines = 0;
                            return null;
                        }
                        var firstLineSplit = firstLine.Split(' ');

                        // STATUS
                        status = firstLineSplit[1];
                    }

                    SazHeaderFields headers = ReadHeaders(
                        sFile,
                        ref responseHeaderBytes,
                        ref skippedMalformedHeaderLines);

                    // RESPONSE BODY
                    responseBody = sFile.ReadToEnd();

                    // RESPONSE HEADERS, as the export wrote them
                    responseHeaders = $"{firstLine}\r\n{headers}";
                    if (responseEncoding == HeaderEncodingHint.Utf8)
                    {
                        if (TryDecodeUtf8(responseHeaders, out string decoded))
                        {
                            responseHeaders = decoded;
                        }
                        else
                        {
                            headersLost = true;
                        }
                    }
                }
            }

            // Apply the frame metadata (###_m.xml)
            ClientProcessInfo clientProcess = ClientProcessInfo.NotRecorded;
            long requestNumber = id;
            long connectionId = id;
            string responseTrailers = string.Empty;
            long responseBodyTruncatedAt = 0;
            ResponseIntervention responseIntervention = ResponseIntervention.Unknown;
            // Header lines this import left out could hold a secret that the other message echoes.
            headersLost |= skippedMalformedHeaderLines > 0;
            var provenanceFlags = new List<string>();
            var interventionFlags = new List<string>();
            var managedReplayFlags = new List<string>();
            var egressFlags = new List<string>();
            string exactHost = null;
            string exactPort = null;
            var harRequestVersionUnknown = false;
            var harResponseVersionUnknown = false;
            if (metadataText != null)
            {
                // Metadata that couldn't be read as XML above fails the frame here.
                xmldata ??= ParseXml(metadataText);

                XElement sessionTimers = xmldata.Element("Session").Element("SessionTimers");

                // Each timer is an instant: one with Z or an offset is exact, and one without, as XMAT's own export
                // writes for a time of unspecified kind, is this machine's local time. The duration is the time between
                // the two instants, whatever their offsets, and the request time is the first one in local time. A
                // timer that was never set, or that names no instant this machine can show as a local time (ParseTimer),
                // is no time: the request time stays unknown, and the duration zero.
                DateTimeOffset? begin = ParseTimer((string)sessionTimers.Attribute("ClientBeginRequest"));
                DateTimeOffset? done = ParseTimer((string)sessionTimers.Attribute("ClientDoneResponse"));
                if (begin != null)
                {
                    requestTime = begin.Value.LocalDateTime;
                }

                if (begin != null && done != null)
                {
                    duration = done.Value.UtcDateTime - begin.Value.UtcDateTime;
                }

                var sessionFlags = xmldata.Element("Session").Element("SessionFlags");

                var clientIPRead = false;
                string processInfo = null;
                string processStartTime = null;
                string processStatus = null;
                var xmatFlags = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var flag in sessionFlags.Descendants())
                {
                    var flagName = (string)flag.Attribute("N");
                    if (flagName == "x-clientip")
                    {
                        if (!clientIPRead)
                        {
                            // CLIENT IP, as written, except that an IPv4 address written in its IPv6 form
                            // (::ffff:a.b.c.d) is kept as IPv4.
                            clientIP = (string)flag.Attribute("V") ??
                                throw new FormatException("x-clientip has no value");
                            if (IPAddress.TryParse(clientIP, out IPAddress address) && address.IsIPv4MappedToIPv6)
                            {
                                clientIP = address.MapToIPv4().ToString();
                            }
                            clientIPRead = true;
                        }
                    }
                    else if (string.Equals(flagName, ProcessInfoFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        processInfo ??= (string)flag.Attribute("V") ?? string.Empty;
                    }
                    else if (string.Equals(flagName, ProcessStartTimeFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        processStartTime ??= (string)flag.Attribute("V");
                    }
                    else if (string.Equals(flagName, ProcessStatusFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        processStatus ??= (string)flag.Attribute("V");
                    }
                    else if (string.Equals(flagName, HeadersUninspectableFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        provenanceFlags.Add((string)flag.Attribute("V"));
                    }
                    else if (string.Equals(flagName, ResponseInterventionFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        interventionFlags.Add((string)flag.Attribute("V"));
                    }
                    else if (string.Equals(flagName, ManagedReplayFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        managedReplayFlags.Add((string)flag.Attribute("V"));
                    }
                    else if (string.Equals(flagName, EgressFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        egressFlags.Add((string)flag.Attribute("V"));
                    }
                    else if (string.Equals(flagName, ResponseBodyOmittedFlag, StringComparison.OrdinalIgnoreCase))
                    {
                        xmatFlags.TryAdd(ResponseBodyOmittedFlag, "1");
                    }
                    else if (flagName != null)
                    {
                        xmatFlags.TryAdd(flagName, (string)flag.Attribute("V"));
                    }
                }

                // XMAT's flags restore its exact values. The file is untrusted: a missing or invalid flag leaves its
                // field as Fiddler's data gives it, except malformed trailers, which are kept (see TryReadTrailers).
                if (TryReadPositive(xmatFlags.GetValueOrDefault(RequestNumberFlag), out long exactNumber))
                {
                    requestNumber = exactNumber;
                }
                if (TryReadPositive(xmatFlags.GetValueOrDefault(ConnectionIdFlag), out long exactConnection))
                {
                    connectionId = exactConnection;
                }
                // XMAT's flags keep full ticks where Fiddler's timers keep five digits of a second; the duration
                // is the time between the instants that the flags, or the timers without them, name.
                bool exactStartRead = TryReadTimestamp(
                    xmatFlags.GetValueOrDefault(RequestTimestampFlag), out DateTime exactStart);
                bool exactEndRead = TryReadTimestamp(
                    xmatFlags.GetValueOrDefault(ResponseTimestampFlag), out DateTime exactEnd);
                if (exactStartRead)
                {
                    requestTime = exactStart;
                }
                if (exactStartRead || exactEndRead)
                {
                    DateTime? start = exactStartRead ? exactStart.ToUniversalTime() : begin?.UtcDateTime;
                    DateTime? end = exactEndRead ? exactEnd.ToUniversalTime() : done?.UtcDateTime;
                    if (start != null && end != null)
                    {
                        duration = end.Value - start.Value;
                    }
                }
                string exactScheme = xmatFlags.GetValueOrDefault(SchemeFlag);
                scheme = Uri.CheckSchemeName(exactScheme) ? exactScheme : scheme;
                if (originTargetRestored)
                {
                    TryReadRecordedAuthority(xmatFlags, out exactHost, out exactPort);
                }
                string exactPath = xmatFlags.GetValueOrDefault(RequestPathFlag);
                call = string.IsNullOrEmpty(exactPath) ? call : exactPath;
                string exactClientIp = xmatFlags.GetValueOrDefault(ClientIpFlag);
                clientIP = string.IsNullOrEmpty(exactClientIp) ? clientIP : exactClientIp;
                harRequestVersionUnknown =
                    xmatFlags.GetValueOrDefault(HarRequestVersionUnknownFlag) == "1";
                harResponseVersionUnknown =
                    xmatFlags.GetValueOrDefault(HarResponseVersionUnknownFlag) == "1";
                if (TryReadPositive(xmatFlags.GetValueOrDefault(ResponseBodyTruncatedAtFlag), out long truncatedAt))
                {
                    responseBodyTruncatedAt = truncatedAt;
                }
                if (TryReadTrailers(xmatFlags.GetValueOrDefault(ResponseTrailersFlag), out string trailers))
                {
                    responseTrailers = trailers;
                }
                responseIntervention = ReadResponseIntervention(interventionFlags);
                if (xmatFlags.ContainsKey(ResponseBodyOmittedFlag) && !string.IsNullOrEmpty(responseHeaders))
                {
                    responseHeaders = responseHeaders.TrimEnd('\r', '\n') + "\r\n" +
                        RequestReplayDraft.ResponseBodyNotKeptHeader + ": unknown\r\n";
                }

                clientProcess = ReadClientProcess(processInfo, processStartTime, processStatus);
            }

            ProxyConnectionModel model = new(
                requestNumber,
                status,
                requestTime,
                duration,
                scheme,
                hostAndPort,
                method,
                call,
                requestHeaders,
                requestBody,
                responseHeaders,
                responseBody,
                clientIP);
            model.SetImportedIdentity(requestNumber, connectionId);
            if (exactHost != null)
            {
                model.SetImportedAuthority(exactHost, exactPort);
            }
            model.SetClientProcess(clientProcess);
            model.SetResponseCaptureDetails(responseTrailers, responseBodyTruncatedAt, responseIntervention);
            // What the archive carries never clears what this import observed, and an archive that carries nothing leaves
            // the history unknown even when every line read here was valid.
            model.SetHeaderProvenance(WebProxyCaptureSchema.Combine(
                headersLost ? HeaderProvenance.Uninspectable : HeaderProvenance.NoKnownLoss,
                ReadHeaderProvenance(provenanceFlags)));
            model.SetManagedReplay(ReadManagedReplay(managedReplayFlags));
            model.SetEgress(ReadEgress(egressFlags));
            if (harRequestVersionUnknown || harResponseVersionUnknown)
            {
                model.SetHarMetadata(HarCaptureReader.CreateVersionAvailabilityMetadata(
                    harRequestVersionUnknown,
                    harResponseVersionUnknown));
            }

            return model;
        }

        private static bool HasOriginTargetFlag(XDocument metadata)
        {
            bool found = false;
            foreach (XElement flag in (metadata?.Element("Session")?.Element("SessionFlags")?.Descendants() ??
                Enumerable.Empty<XElement>()).Where(flag => (string)flag.Attribute("N") == RequestTargetFormFlag))
            {
                if ((string)flag.Attribute("V") != "origin")
                    return false;
                found = true;
            }
            return found;
        }

        private static bool TryReadRecordedAuthority(
            IReadOnlyDictionary<string, string> flags, out string host, out string port)
        {
            host = null;
            port = null;
            if (!flags.TryGetValue(RequestHostFlag, out string storedHost) || storedHost == null ||
                !flags.TryGetValue(RequestPortFlag, out string storedPort) || storedPort == null ||
                storedHost != storedHost.Trim() ||
                (storedHost.Length != 0 &&
                    !StoredAuthority.TryParse(StoredAuthority.Format(storedHost, null), out _, out _)) ||
                (storedPort.Length != 0 &&
                    (!int.TryParse(storedPort, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                        number is < 1 or > 65535)))
            {
                return false;
            }
            host = storedHost;
            port = storedPort;
            return true;
        }

        // Only insert/remove the authority prefix: Uri's normalized PathAndQuery would change stored escapes and segments.
        private static bool TryMakeAbsoluteTarget(string headers, string scheme, out string rewritten)
        {
            rewritten = headers;
            if (!IsHttpScheme(scheme) ||
                !TryRequestTargetBounds(headers, out int start, out int length) ||
                headers[start] != '/' ||
                !TryRequestHost(headers, out string authority))
            {
                return false;
            }
            string prefix = scheme + "://" + authority;
            string target = headers.Substring(start, length);
            if (!IsValidExportTarget(prefix + target, authority))
                return false;
            rewritten = headers.Insert(start, prefix);
            return true;
        }

        private static bool TryRestoreOriginTarget(string headers, out string restored, out string scheme)
        {
            restored = headers;
            scheme = null;
            if (!TryRequestTargetBounds(headers, out int start, out int length) ||
                !TryRequestHost(headers, out string authority))
            {
                return false;
            }
            string target = headers.Substring(start, length);
            int delimiter = target.IndexOf("://", StringComparison.Ordinal);
            if (delimiter <= 0 || !IsHttpScheme(target[..delimiter]))
                return false;
            string prefix = target[..delimiter] + "://" + authority;
            if (!target.StartsWith(prefix + "/", StringComparison.Ordinal) ||
                !IsValidExportTarget(target, authority))
            {
                return false;
            }
            restored = headers.Remove(start, prefix.Length);
            scheme = target[..delimiter];
            return true;
        }

        private static bool IsHttpScheme(string scheme) =>
            string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase);

        private static bool IsValidExportTarget(string target, string authority) =>
            authority.AsSpan().IndexOfAny("/\\?#@".AsSpan()) < 0 &&
            StoredAuthority.TryParse(authority, out _, out _) &&
            target.AsSpan().IndexOfAny('\\', '#') < 0 &&
            Uri.TryCreate(target, UriKind.Absolute, out Uri uri) && uri.IsWellFormedOriginalString();

        private static bool TryRequestTargetBounds(string headers, out int start, out int length)
        {
            start = length = 0;
            if (string.IsNullOrEmpty(headers))
                return false;
            int end = headers.AsSpan().IndexOfAny('\r', '\n');
            ReadOnlySpan<char> line = end < 0 ? headers.AsSpan() : headers.AsSpan(0, end);
            int first = line.IndexOf(' ');
            int last = line.LastIndexOf(' ');
            if (first <= 0 || last <= first + 1 ||
                !line[(last + 1)..].StartsWith("HTTP/", StringComparison.Ordinal) ||
                line[..first].Equals("CONNECT", StringComparison.OrdinalIgnoreCase) ||
                line[(first + 1)..last].IndexOfAny(' ', '\t') >= 0)
            {
                return false;
            }
            start = first + 1;
            length = last - start;
            return true;
        }

        private static bool TryRequestHost(string headers, out string authority)
        {
            authority = null;
            var lines = headers.AsSpan().EnumerateLines();
            lines.MoveNext();
            bool previousWasHost = false;
            while (lines.MoveNext())
            {
                ReadOnlySpan<char> line = lines.Current;
                if (line.IsEmpty)
                    break;
                if (line[0] is ' ' or '\t')
                {
                    if (previousWasHost)
                        return false;
                    continue;
                }
                int colon = line.IndexOf(':');
                previousWasHost = colon > 0 && line[..colon].Equals("Host", StringComparison.OrdinalIgnoreCase);
                if (!previousWasHost)
                    continue;
                if (authority != null)
                    return false;
                authority = line[(colon + 1)..].Trim(" \t").ToString();
            }
            return !string.IsNullOrEmpty(authority);
        }

        // The x-xmat-headers-uninspectable flags of a frame: none is an unknown history; one value, or repeats of it, is
        // "-1", "0" or "1" exactly; anything else is uninspectable.
        private static HeaderProvenance ReadHeaderProvenance(IReadOnlyList<string> values)
        {
            if (values.Count == 0)
            {
                return HeaderProvenance.Unknown;
            }
            if (values.Any(value => value != values[0]))
            {
                return HeaderProvenance.Uninspectable;
            }
            return values[0] switch
            {
                "-1" => HeaderProvenance.Unknown,
                "0" => HeaderProvenance.NoKnownLoss,
                _ => HeaderProvenance.Uninspectable,
            };
        }

        private static ResponseIntervention ReadResponseIntervention(IReadOnlyList<string> values)
        {
            if (values.Count == 0 || values.Any(value => value != values[0]))
                return ResponseIntervention.Unknown;
            return ResponseIntervention.ParseStoredValue(values[0]);
        }

        // Repeated flags must agree and use XMAT's exact stored form.
        private static ManagedReplayProvenance? ReadManagedReplay(IReadOnlyList<string> values)
        {
            if (values.Count == 0 || values.Any(value => value != values[0]))
                return null;
            return ManagedReplayProvenance.TryParse(values[0], out ManagedReplayProvenance provenance) ? provenance : null;
        }

        private static EgressProvenance ReadEgress(IReadOnlyList<string> values)
        {
            if (values.Count == 0 || values.Any(value => value != values[0]))
            {
                return EgressProvenance.Unknown;
            }
            return EgressProvenanceStorage.ParseStoredValue(values[0]);
        }

        // Fiddler's x-ProcessInfo holds "name:pid". A last ':' starts the id only when a positive number follows it, so a
        // drive path without an id stays a name. The shared codec keeps the name's spelling but only its image name,
        // and anything else leaves the session without process information. A file never shows that a process ran on
        // this PC, so every identity it holds is imported.
        private static ClientProcessInfo ReadClientProcess(string processInfo, string startTime, string status)
        {
            if (string.IsNullOrEmpty(processInfo))
            {
                return status?.Trim() switch
                {
                    "remote" => new ClientProcessInfo(string.Empty, 0, null, ClientProcessStatus.Remote),
                    "unresolved" => new ClientProcessInfo(string.Empty, 0, null, ClientProcessStatus.Unresolved),
                    _ => ClientProcessInfo.NotRecorded,
                };
            }

            string name = processInfo;
            long processId = 0;
            int separator = processInfo.LastIndexOf(':');
            if (separator >= 0 && TryParseProcessId(processInfo.AsSpan(separator + 1), out long suffix))
            {
                name = processInfo.Substring(0, separator);
                processId = suffix;
            }

            // A start time that cannot be read is dropped; the identity stays.
            string start = DateTimeOffset.TryParse(
                startTime,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out DateTimeOffset started)
                ? started.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)
                : string.Empty;
            return ClientProcessRecordCodec.FromValues(
                name,
                processId,
                start,
                ClientProcessRecordCodec.StatusToken(ClientProcessStatus.Imported));
        }

        private static bool TryParseProcessId(ReadOnlySpan<char> text, out long processId)
        {
            processId = 0;
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value <= 0)
            {
                return false;
            }

            processId = value;
            return true;
        }

        private static bool TryReadPositive(string value, out long number) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;

        // Trailer lines as XMAT writes them ("name: value\r\n"). A flag with a malformed line is kept as it is: it may
        // still hold a secret, which a sanitized export can then fail closed on instead of never seeing.
        private static bool TryReadTrailers(string value, out string trailers)
        {
            string[] lines = TrailerLines(value);
            trailers = lines.Length == 0
                ? string.Empty
                : lines.All(IsValidHeaderLine) ? string.Concat(lines.Select(line => line + "\r\n")) : value;
            return trailers.Length != 0;
        }

        private static string[] TrailerLines(string trailers) =>
            (trailers ?? string.Empty)
                .Split('\n')
                .Select(line => line.TrimEnd('\r'))
                .Where(line => line.Length != 0)
                .ToArray();

        // XMAT stores times as round-trip strings (ProxyConnectionModel.ToDateTimeString); like a loaded capture, the
        // model holds them as local time. The unknown time (UnknownTimeText) is no time, and neither is an instant that
        // this machine cannot show as a local time (ParseTimer).
        private static bool TryReadTimestamp(string value, out DateTime timestamp)
        {
            bool valid = DateTime.TryParseExact(
                value, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime exact)
                && !(exact.Kind == DateTimeKind.Unspecified && exact == DateTime.MinValue);
            DateTime utc = exact.Kind == DateTimeKind.Local
                ? exact.ToUniversalTime()
                : DateTime.SpecifyKind(exact, DateTimeKind.Utc);
            DateTime local = utc.ToLocalTime();
            valid = valid && local.ToUniversalTime() == utc;
            timestamp = valid ? local : DateTime.MinValue;
            return valid;
        }

        // A request target in absolute form whose scheme makes a URL (UriUtils.IsUrlScheme), and its authority written as a
        // Host header would be: the host as Uri reads it (a name in lower case, an IDN in punycode, an IPv4 address dotted,
        // an IPv6 address canonical and in brackets, with its zone's lexical spelling kept), and the port only when it is
        // not the scheme's default. User information is no part of it. A CONNECT's target is not one, nor is a target whose
        // host is no host identity, has no IDN form, or whose port is outside 1-65535.
        private static bool TryReadAbsoluteTarget(string method, string target, out Uri uri, out string authority)
        {
            authority = null;
            if (method != "CONNECT" &&
                StoredAuthority.TryParseAbsoluteTarget(target, out _, out _) &&
                Uri.TryCreate(target, UriKind.Absolute, out uri) &&
                UriUtils.IsUrlScheme(uri.Scheme) &&
                TryGetHostText(uri, out string hostText))
            {
                string written;
                if (uri.HostNameType == UriHostNameType.IPv6)
                {
                    written = "[" + hostText + "]";
                }
                else
                {
                    if (!HostAuthority.TryNormalizeHost(hostText, out string normalizedHost))
                    {
                        uri = null;
                        return false;
                    }

                    written = normalizedHost;
                }

                if (!uri.IsDefaultPort)
                {
                    written += ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
                }

                if (StoredAuthority.TryParse(written, out string storedHost, out int? storedPort))
                {
                    authority = StoredAuthority.Format(storedHost, storedPort);
                    return true;
                }
            }

            uri = null;
            return false;
        }

        // The host text that Uri gives a host identity: an IPv4 address dotted, an IPv6 address with its zone, or a name in
        // lower case and punycode. A name that Uri parses but whose IDN conversion fails, such as a label longer than 63
        // characters in punycode, has none: Uri.IdnHost throws UriFormatException for it or, for a name that Uri keeps as a
        // Basic host, gives it unconverted, which the caller's HostAuthority.TryNormalizeHost then refuses, as it refuses
        // any name that is not in ASCII.
        private static bool TryGetHostText(Uri uri, out string host)
        {
            try
            {
                host = uri.HostNameType == UriHostNameType.IPv6 ? uri.DnsSafeHost : uri.IdnHost;
                return true;
            }
            catch (UriFormatException)
            {
                host = null;
                return false;
            }
        }

        private static XDocument TryParseXml(string text)
        {
            try
            {
                return ParseXml(text);
            }
            catch (XmlException)
            {
                return null;
            }
        }

        private static XDocument ParseXml(string text)
        {
            using var reader = new StringReader(text);
            using var xml = XmlReader.Create(reader, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            });
            return XDocument.Load(xml);
        }

        // How the export wrote one message's start line and headers: Latin-1 without the flag, and UTF-8 when every such
        // flag says utf-8 (in any case). Any other value, or flags that disagree, can't be trusted.
        private static HeaderEncodingHint ReadHeaderEncoding(XDocument metadata, string flagName)
        {
            HeaderEncodingHint hint = HeaderEncodingHint.Latin1;
            IEnumerable<XElement> flags = metadata?.Element("Session")?.Element("SessionFlags")?.Descendants() ??
                Enumerable.Empty<XElement>();
            foreach (XElement flag in flags)
            {
                if (!string.Equals((string)flag.Attribute("N"), flagName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                HeaderEncodingHint declared =
                    string.Equals((string)flag.Attribute("V"), Utf8HeaderEncoding, StringComparison.OrdinalIgnoreCase)
                        ? HeaderEncodingHint.Utf8
                        : HeaderEncodingHint.Unusable;
                hint = hint == HeaderEncodingHint.Latin1 || hint == declared ? declared : HeaderEncodingHint.Unusable;
            }
            return hint;
        }

        // Text read one character per byte, so that header syntax was checked on its bytes, decoded as the UTF-8 those
        // bytes are. Bytes that aren't valid UTF-8 are never replaced: the text stays as it was, which loses nothing, and
        // the result is false.
        private static bool TryDecodeUtf8(string latin1, out string text)
        {
            text = latin1;
            if (string.IsNullOrEmpty(latin1))
            {
                return true;
            }
            byte[] bytes = Encoding.Latin1.GetBytes(latin1);
            if (!Utf8.IsValid(bytes))
            {
                return false;
            }
            text = Encoding.UTF8.GetString(bytes);
            return true;
        }

        public static ProxyConnectionsCollection ImportSazFile(
            string filename,
            CancellationToken cancelToken)
        {
            return ImportSazFileWithDiagnostics(
                filename,
                cancelToken).Records;
        }

        public static ProxyConnectionsCollection ImportSazFile(
            string filename, long maximumExpandedBytes, CancellationToken cancellationToken = default) =>
            ImportSazFileWithDiagnostics(filename, maximumExpandedBytes, cancellationToken).Records;

        internal static FiddlerSazImportResult ImportSazFileWithDiagnostics(
            string filename, long maximumBytes, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
            if (maximumBytes == long.MaxValue)
                return ImportSazFileWithDiagnostics(filename, cancellationToken);
            try
            {
                var sourcePath = Path.GetFullPath(filename);
                using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var sourceIdentity = SqLtFileIdentity.FromHandle(input.SafeFileHandle);
                var records = (int)Math.Clamp(maximumBytes / 256, 1, 250000);
                var result = BoundedSazReader.Read(input, new BoundedSazLimits(
                    maximumBytes, maximumBytes, maximumBytes, records,
                    Math.Min(Math.Max(1, maximumBytes / 256), BoundedSazReader.MaxArchiveEntriesCeiling),
                    Math.Min(maximumBytes, BoundedSazReader.DefaultMaxCentralDirectoryBytes)), cancellationToken);
                var connections = new ProxyConnectionsCollection();
                foreach (var record in result.Records)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    connections.Add(record);
                }
                return new(connections, result.SkippedIncompleteFrames, result.SkippedMalformedHeaderLines,
                    new ImportedCaptureSource(sourcePath, sourceIdentity), result.Shaping);
            }
            catch (BoundedSazException exception) when (exception.Failure != BoundedSazFailure.Malformed)
            { throw new QueryException(QueryError.ResultLimit, "The SAZ input exceeds an approved safety limit."); }
            catch (BoundedSazException exception)
            { throw new InvalidDataException("The SAZ input is malformed.", exception); }
        }

        internal static FiddlerSazImportResult ImportSazFileWithDiagnostics(
            string filename,
            CancellationToken cancelToken)
        {
            string sourcePath = Path.GetFullPath(filename);
            var list = new ProxyConnectionsCollection();
            var skippedIncompleteFrames = 0;
            var skippedMalformedHeaderLines = 0;
            SqLtFileIdentity sourceIdentity;
            NetworkShapingMetadata shaping;

            // Open the SAZ, checking its directory before ZipArchive reads it
            using (var input = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read))
            {
                sourceIdentity = SqLtFileIdentity.FromHandle(input.SafeFileHandle);
                SazArchivePreflight.Validate(
                    input,
                    cancelToken);
                input.Seek(0, SeekOrigin.Begin);
                using var archive = new ZipArchive(
                    input,
                    ZipArchiveMode.Read,
                    true);
                shaping = NetworkShapingMetadata.ReadArchive(archive);

                // Group the archive entries by frame number
                var result = from e in archive.Entries
                             where e.Name.Contains("_c.txt") || e.Name.Contains("_s.txt") || e.Name.Contains("_m.xml")
                             group e by GetFrameNumber(e.Name) into g
                             select new { Frame = g.Key, Files = g };
                var totalCalls = result.Count();

                // Process data per frame
                foreach (var group in result)
                {
                    // abort if a cancellation was requested by the caller
                    cancelToken.ThrowIfCancellationRequested();

                    ZipArchiveEntry requestFileArchive = null;
                    ZipArchiveEntry responseFileArchive = null;
                    ZipArchiveEntry metaFileArchive = null;

                    // Grab the individual files
                    foreach (ZipArchiveEntry file in group.Files)
                    {
                        if (file.Name.EndsWith(EntryTypeMap[EntryType.Request]))
                        {
                            requestFileArchive = file;
                        }
                        else if (file.Name.EndsWith(EntryTypeMap[EntryType.Response]))
                        {
                            responseFileArchive = file;
                        }
                        else if (file.Name.EndsWith(EntryTypeMap[EntryType.Meta]))
                        {
                            metaFileArchive = file;
                        }
                    }

                    var proxyConnectionModel = FromFiddlerFrame(
                        (UInt32)group.Frame,
                        requestFileArchive,
                        metaFileArchive,
                        responseFileArchive,
                        out var skippedInFrame);
                    skippedMalformedHeaderLines += skippedInFrame;

                    // skip if the frame could not be converted
                    if (proxyConnectionModel == null)
                    {
                        skippedIncompleteFrames++;
                        continue;
                    }

                    list.Add(proxyConnectionModel);
                }
            }

            return new FiddlerSazImportResult(
                list,
                skippedIncompleteFrames,
                skippedMalformedHeaderLines,
                new ImportedCaptureSource(sourcePath, sourceIdentity),
                shaping);
        }

        private static SazHeaderFields ReadHeaders(
            BinaryReader reader,
            ref int rawHeaderBytes,
            ref int skippedMalformedHeaderLines,
            StringBuilder originalLines = null)
        {
            var headers = new SazHeaderFields();
            var headerLines = 0;
            while (true)
            {
                if (headerLines == MaxHeaderLinesPerMessage)
                {
                    ConsumeHeaderSeparator(
                        reader,
                        ref rawHeaderBytes);
                    originalLines?.Append("\r\n");
                    return headers;
                }

                int beforeBytes = rawHeaderBytes;
                string line = ReadHeaderLine(
                    reader,
                    ref rawHeaderBytes);
                originalLines?.Append(line);
                // ReadLine retains a terminal CRLF at EOF but strips one when more bytes follow it.
                if (rawHeaderBytes - beforeBytes > line.Length)
                    originalLines?.Append("\r\n");
                if (IsBlankHeadLine(line))
                {
                    return headers;
                }

                headerLines++;
                AddHeaderOrSkip(
                    headers,
                    line,
                    ref skippedMalformedHeaderLines);
            }
        }

        // Head lines are decoded as Latin-1, which keeps every byte: a byte from 0x80 to 0xFF is that character, never '?'.
        private static string ReadHeaderLine(
            BinaryReader reader,
            ref int rawHeaderBytes)
        {
            try
            {
                string line = reader.ReadLine(
                    MaxRawHeaderBytesPerMessage - rawHeaderBytes,
                    Encoding.Latin1,
                    out int bytesRead);
                rawHeaderBytes += bytesRead;
                return line;
            }
            catch (BinaryReadLimitException ex)
            {
                throw new FiddlerSazHeaderLimitException(ex);
            }
        }

        // Once the line count is full, consume only an ASCII-whitespace separator without retaining a 16,385th line.
        private static void ConsumeHeaderSeparator(
            BinaryReader reader,
            ref int rawHeaderBytes)
        {
            var previousWasCarriageReturn = false;
            while (true)
            {
                if (rawHeaderBytes == MaxRawHeaderBytesPerMessage &&
                    reader.BaseStream.HasMoreBytes())
                {
                    throw new FiddlerSazHeaderLimitException();
                }

                int value = reader.BaseStream.ReadByte();
                if (value < 0)
                {
                    return;
                }

                rawHeaderBytes++;
                byte current = (byte)value;
                if (!IsAsciiWhitespace(current))
                {
                    throw new FiddlerSazHeaderLimitException();
                }
                if (current == '\n' &&
                    previousWasCarriageReturn &&
                    reader.BaseStream.HasMoreBytes())
                {
                    return;
                }

                previousWasCarriageReturn = current == '\r';
            }
        }

        private static void RewindIfSeekable(Stream stream)
        {
            if (stream.CanSeek)
            {
                stream.Seek(0, SeekOrigin.Begin);
            }
        }

        private static bool IsAsciiWhitespace(byte value) =>
            value == (byte)'\t' ||
            value == (byte)'\n' ||
            value == (byte)'\v' ||
            value == (byte)'\f' ||
            value == (byte)'\r' ||
            value == (byte)' ';

        // The blank line that ends a head: empty, or only the ASCII whitespace that string.IsNullOrWhiteSpace saw when heads
        // were read as ASCII. That method would also end a head at a line of 0x85 or 0xA0, which Latin-1 reads as U+0085 and
        // U+00A0, and make the headers after that line part of the body.
        private static bool IsBlankHeadLine(string line)
        {
            foreach (char value in line)
            {
                if (value is not ('\t' or '\n' or '\v' or '\f' or '\r' or ' '))
                {
                    return false;
                }
            }

            return true;
        }

        private static void AddHeaderOrSkip(
            SazHeaderFields headers,
            string line,
            ref int skippedMalformedHeaderLines)
        {
            if (!IsValidHeaderLine(line))
            {
                skippedMalformedHeaderLines++;
                return;
            }

            headers.Add(line);
        }

        // WebHeaderCollection.Add(string)'s rules, checked without exceptions, with one difference: a name may have an
        // apostrophe, which HTTP allows (RFC 9110 tokens) and replay sends, so a request that XMAT sent reads back whole.
        internal static bool IsValidHeaderLine(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return false;
            }

            int colon = line.IndexOf(':');
            if (colon < 0)
            {
                return false;
            }

            for (var index = 0; index < colon; index++)
            {
                if (!IsValidHeaderNameCharacter(line[index]))
                {
                    return false;
                }
            }

            int valueStart = colon + 1;
            int valueEnd = line.Length - 1;
            while (valueStart <= valueEnd &&
                IsHeaderValueTrimCharacter(line[valueStart]))
            {
                valueStart++;
            }
            while (valueEnd >= valueStart &&
                IsHeaderValueTrimCharacter(line[valueEnd]))
            {
                valueEnd--;
            }

            var state = 0;
            for (int index = valueStart; index <= valueEnd; index++)
            {
                char value = (char)(line[index] & 0xff);
                switch (state)
                {
                    case 0:
                        if (value == '\r')
                        {
                            state = 1;
                        }
                        else if (value == '\n')
                        {
                            state = 2;
                        }
                        else if (value == 127 ||
                            (value < ' ' && value != '\t'))
                        {
                            return false;
                        }
                        break;

                    case 1:
                        if (value != '\n')
                        {
                            return false;
                        }
                        state = 2;
                        break;

                    case 2:
                        if (value != ' ' &&
                            value != '\t')
                        {
                            return false;
                        }
                        state = 0;
                        break;
                }
            }

            return state == 0;
        }

        private static bool IsValidHeaderNameCharacter(char value)
        {
            return value > ' ' &&
                value < 127 &&
                value is not (
                    '(' or ')' or '<' or '>' or '@' or ',' or ';' or
                    ':' or '\\' or '"' or '/' or '[' or ']' or
                    '?' or '=' or '{' or '}');
        }

        // A timer as an instant, or null for one that names no time this machine can keep. A time without an offset that reads
        // as DateTime.MinValue is the unknown time: Fiddler writes it for a timer that was never set, and XMAT's export for a
        // time it does not know, so it reads back as unknown in any time zone. A time that names no instant is no time either:
        // one whose UTC falls outside years 1 to 9999. DateTime reads such a time only in the time zones whose offset brings it
        // back within those years, so it is found from its clock and its offset alone, and every zone reads it alike. So is an
        // instant that this machine cannot show as a local time: the model keeps local times, and DateTime would move such a
        // time to its first or last value, as it does the first hours of the year 1 west of UTC, so the request time and the
        // end would no longer name the instants. Anything else that is not a time throws, as DateTime.Parse did.
        private static DateTimeOffset? ParseTimer(string value)
        {
            bool isTime = DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime clock);
            if (isTime && clock.Kind == DateTimeKind.Unspecified && clock == DateTime.MinValue)
            {
                return null;
            }

            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTimeOffset instant))
            {
                return instant.LocalDateTime.ToUniversalTime() == instant.UtcDateTime ? instant : null;
            }

            if (isTime || NamesNoInstant(value))
            {
                return null;
            }

            // Throws the exception that the value is not a time, or ArgumentNullException without one.
            return DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);
        }

        // Whether the value is a clock and an offset whose UTC falls outside years 1 to 9999. The offset is the hours, and the
        // minutes if any, after the value's last sign, at most 14 hours as DateTimeOffset allows; the clock is the time before
        // it, which must have no offset of its own. Text that is no time in any zone is neither, so it still throws.
        private static bool NamesNoInstant(string value)
        {
            ReadOnlySpan<char> text = value.AsSpan().Trim();
            int sign = text.LastIndexOfAny('+', '-');
            if (sign <= 0 ||
                !TryReadOffset(text[(sign + 1)..], out TimeSpan offset) ||
                !DateTime.TryParse(text[..sign], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime clock) ||
                clock.Kind != DateTimeKind.Unspecified)
            {
                return false;
            }

            long utc = text[sign] == '-' ? clock.Ticks + offset.Ticks : clock.Ticks - offset.Ticks;
            return utc < DateTime.MinValue.Ticks || utc > DateTime.MaxValue.Ticks;
        }

        // An offset's hours as hh, with minutes as hhmm or hh:mm.
        private static bool TryReadOffset(ReadOnlySpan<char> text, out TimeSpan offset)
        {
            offset = TimeSpan.Zero;
            if (text.Length is not (2 or 4 or 5) || (text.Length == 5 && text[2] != ':'))
            {
                return false;
            }

            ReadOnlySpan<char> minutesText = text.Length == 2 ? "00" : text[^2..];
            if (!int.TryParse(text[..2], NumberStyles.None, CultureInfo.InvariantCulture, out int hours) ||
                !int.TryParse(minutesText, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
                minutes > 59)
            {
                return false;
            }

            offset = new TimeSpan(hours, minutes, 0);
            return offset <= TimeSpan.FromHours(14);
        }

        private static bool IsHeaderValueTrimCharacter(char value) =>
            value is '\t' or '\n' or '\v' or '\f' or '\r' or ' ';

        public static void CreateSazFile(
            string filename,
            IEnumerable<ProxyConnectionModel> records,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filename);
            ArgumentNullException.ThrowIfNull(records);
            cancellationToken.ThrowIfCancellationRequested();

            using var archive = new ZipArchive(File.Create(filename), ZipArchiveMode.Create);
            long ordinal = 0;
            foreach (ProxyConnectionModel record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string frame = (++ordinal).ToString(CultureInfo.InvariantCulture);
                byte[] requestHeaderBytes = HeaderBytes(record.RequestLineAndHeaders, out bool requestUtf8);
                byte[] responseHeaderBytes = null;
                bool responseUtf8 = false;
                if (!string.IsNullOrEmpty(record.ResponseLineAndHeaders))
                {
                    responseHeaderBytes = HeaderBytes(record.ResponseLineAndHeaders, out responseUtf8);
                }

                AddEntry(
                    archive,
                    EntryType.Request,
                    frame,
                    requestHeaderBytes,
                    record.RequestBody,
                    cancellationToken);

                var metadata = new FiddlerMetaData(record.RecordRowId)
                {
                    ClientBeginRequest = record.RequestTime,
                    ClientDoneResponse = record.RequestTime + record.Duration,
                };
                metadata.SetClientIP(record.ClientIP);
                metadata.SetPositive(RequestNumberFlag, record.RequestNumber);
                metadata.SetPositive(ConnectionIdFlag, record.Id);
                if (requestUtf8)
                {
                    metadata.SessionFlags[RequestHeaderEncodingFlag] = Utf8HeaderEncoding;
                }
                if (responseUtf8)
                {
                    metadata.SessionFlags[ResponseHeaderEncodingFlag] = Utf8HeaderEncoding;
                }
                AddMetaEntry(archive, frame, metadata, cancellationToken);

                if (responseHeaderBytes != null)
                {
                    AddEntry(
                        archive,
                        EntryType.Response,
                        frame,
                        responseHeaderBytes,
                        record.ResponseBody,
                        cancellationToken);
                }
            }
        }

        // The SAZ writer of the shared export operation, sanitizing when asked. Frames are numbered in export order and
        // zero-padded to the digits of expectedRows, so repeated request numbers never collide; SID stays the row id.
        internal static ICaptureExportWriter CreateExportWriter(
            string stagedPath, bool sanitized, long expectedRows, Func<RawExportRow, NetworkShapingMetadata> shaping = null) =>
            new SazExportWriter(stagedPath, sanitized, expectedRows, shaping);

        private sealed class SazExportWriter : ICaptureExportWriter
        {
            private readonly ZipArchive _archive;
            private readonly bool _sanitized;
            private readonly string _frameFormat;
            private SazSanitizer _sanitizer;
            private long _rows;
            private int _syntheticHttpVersionSessions;
            private readonly Func<RawExportRow, NetworkShapingMetadata> _shaping;
            private readonly HashSet<NetworkShapingMetadata> _recordedShaping = new();

            internal SazExportWriter(
                string path, bool sanitized, long expectedRows, Func<RawExportRow, NetworkShapingMetadata> shaping)
            {
                _shaping = shaping;
                FileStream stream = null;
                Writing(() => stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
                _archive = new ZipArchive(stream, ZipArchiveMode.Create);
                _sanitized = sanitized;
                _frameFormat = "D" + Math.Max(expectedRows, 1).ToString(CultureInfo.InvariantCulture).Length
                    .ToString(CultureInfo.InvariantCulture);
            }

            public void Write(RawExportRow row, CancellationToken cancellationToken)
            {
                ArgumentNullException.ThrowIfNull(row);
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyDictionary<string, object> values = row.Values;
                string method = Text(values, WebServiceCaptureMethod.FieldKey_RequestMethod);
                string requestHeaders = Text(values, WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders);
                string responseHeaders = Text(values, WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders);
                byte[] requestBody = Body(values, WebServiceCaptureMethod.FieldKey_RequestBody);
                byte[] responseBody = Body(values, WebServiceCaptureMethod.FieldKey_ResponseBody);
                string clientIp = Text(values, WebServiceCaptureMethod.FieldKey_ClientIP);
                ClientProcessInfo process = ClientProcessRecordCodec.FromValues(
                    Text(values, WebProxyCaptureSchema.ClientProcessName),
                    Number(values, WebProxyCaptureSchema.ClientProcessId),
                    Text(values, WebProxyCaptureSchema.ClientProcessStartTime),
                    Text(values, WebProxyCaptureSchema.ClientProcessStatus));
                string requested = Text(values, WebServiceCaptureMethod.FieldKey_RequestTimestamp);
                string responded = Text(values, WebServiceCaptureMethod.FieldKey_ResponseTimestamp);
                bool started = TryReadTimestamp(requested, out DateTime start);
                bool ended = TryReadTimestamp(responded, out DateTime end);
                string scheme = Text(values, WebServiceCaptureMethod.FieldKey_RequestScheme);
                HarCaptureReader.MetadataFacts harFacts = row.HarMetadata?.GetFacts() ??
                    HarCaptureReader.ReadMetadataFacts(Text(values, WebProxyCaptureSchema.HarMetadata));

                var metadata = new FiddlerMetaData(row.RowId)
                {
                    ClientBeginRequest = start,
                    ClientDoneResponse = ended ? end : start,
                };
                metadata.SetClientIP(_sanitized ? "0.0.0.0" : clientIp);
                metadata.SetPositive(RequestNumberFlag, Number(values, WebServiceCaptureMethod.FieldKey_RequestNumber));
                metadata.SetPositive(ConnectionIdFlag, Number(values, WebServiceCaptureMethod.FieldKey_ConnectionId));
                metadata.SetExact(RequestTimestampFlag, started ? requested : null);
                metadata.SetExact(ResponseTimestampFlag, ended ? responded : null);
                metadata.SetExact(SchemeFlag, Uri.CheckSchemeName(scheme) ? scheme : null);
                metadata.SetPositive(
                    ResponseBodyTruncatedAtFlag,
                    Number(values, WebProxyCaptureSchema.ResponseBodyTruncatedAt));
                string responseTrailers = Text(values, WebProxyCaptureSchema.ResponseTrailers);
                string responseIntervention = ResponseIntervention.ParseStoredValue(
                    Text(values, WebProxyCaptureSchema.ResponseInterventionField)).ToStoredValue();
                metadata.SetExact(
                    ResponseInterventionFlag,
                    string.IsNullOrEmpty(responseIntervention) ? null : responseIntervention);
                HeaderProvenance headerProvenance = WebProxyCaptureSchema.HeaderProvenanceOf(values);
                // Either archive carries the session's header history, so an import keeps it.
                metadata.SessionFlags[HeadersUninspectableFlag] =
                    ((long)headerProvenance).ToString(CultureInfo.InvariantCulture);
                // Managed replay provenance contains no route secret.
                metadata.SetExact(ManagedReplayFlag, WebProxyCaptureSchema.ManagedReplayOf(values)?.ToStoredValue());
                metadata.SetExact(EgressFlag, WebProxyCaptureSchema.EgressOf(values).ToStoredValue());
                if (harFacts.HasUnknownRequestVersion)
                {
                    metadata.SessionFlags[HarRequestVersionUnknownFlag] = "1";
                }
                if (harFacts.HasUnknownResponseVersion)
                {
                    metadata.SessionFlags[HarResponseVersionUnknownFlag] = "1";
                }
                if (harFacts.HasUnknownRequestVersion || harFacts.HasUnknownResponseVersion)
                {
                    _syntheticHttpVersionSessions++;
                }
                NetworkShapingMetadata shaping = _shaping?.Invoke(row);
                if (shaping != null)
                {
                    // One archive holds every written device's history, so refuse before writing a session that
                    // would make the combination exceed what Complete can store.
                    if (_recordedShaping.Add(shaping) &&
                        !NetworkShapingMetadata.FitsLimits(NetworkShapingMetadata.Combine(_recordedShaping)))
                    {
                        throw new CaptureExportException(CaptureExportErrorCodes.InputLimit, OperationOutcome.InvalidInput);
                    }
                    metadata.SessionFlags["x-xmat-network-shaping"] = NetworkShapingMetadata.ArchiveEntry;
                }

                SanitizedHttpMessage request;
                SanitizedHttpMessage? response;
                if (_sanitized)
                {
                    _sanitizer ??= new SazSanitizer(cancellationToken);
                    try
                    {
                        (request, response) = _sanitizer.SanitizeSession(
                            requestHeaders, requestBody, responseHeaders, responseBody, method, responseTrailers,
                            headerProvenance);
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new CaptureExportException(CaptureExportErrorCodes.InvalidHttp, OperationOutcome.InvalidInput, ex);
                    }

                    // The client address and the process metadata are never written; each omission counts once per session.
                    if (!string.IsNullOrEmpty(clientIp) && clientIp != "0.0.0.0")
                    {
                        _sanitizer.Summary.RedactedValues++;
                    }
                    if (FiddlerMetaData.HasProcessMetadata(process))
                    {
                        _sanitizer.Summary.RedactedValues++;
                    }
                    if (request.BodyOmitted)
                    {
                        metadata.SessionFlags["x-xmat-request-body-omitted"] = "uninspectable";
                    }
                    if (response?.BodyOmitted == true)
                    {
                        metadata.SessionFlags[ResponseBodyOmittedFlag] = "uninspectable";
                    }
                }
                else
                {
                    request = new SanitizedHttpMessage(requestHeaders, requestBody, false);
                    response = string.IsNullOrEmpty(responseHeaders)
                        ? null
                        : new SanitizedHttpMessage(responseHeaders, responseBody, false);
                    metadata.SetExact(ClientIpFlag, clientIp);
                    metadata.SetExact(RequestPathFlag, Text(values, WebServiceCaptureMethod.FieldKey_RequestPath));
                    metadata.SetClientProcess(process);
                    metadata.SetExact(ResponseTrailersFlag, responseTrailers);
                }

                string exportedRequestHeaders = request.Headers;
                if (!string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase) &&
                    TryMakeAbsoluteTarget(request.Headers, scheme, out exportedRequestHeaders))
                {
                    metadata.SessionFlags[RequestTargetFormFlag] = "origin";
                    if (!_sanitized)
                    {
                        metadata.SessionFlags[RequestHostFlag] = Text(values, WebServiceCaptureMethod.FieldKey_RequestHost);
                        metadata.SessionFlags[RequestPortFlag] = Text(values, WebServiceCaptureMethod.FieldKey_RequestPort);
                    }
                }
                byte[] requestHeaderBytes = HeaderBytes(exportedRequestHeaders, out bool requestUtf8);
                byte[] responseHeaderBytes = null;
                var responseUtf8 = false;
                if (response is { } answered)
                {
                    responseHeaderBytes = HeaderBytes(answered.Headers, out responseUtf8);
                }
                if (requestUtf8)
                {
                    metadata.SessionFlags[RequestHeaderEncodingFlag] = Utf8HeaderEncoding;
                }
                if (responseUtf8)
                {
                    metadata.SessionFlags[ResponseHeaderEncodingFlag] = Utf8HeaderEncoding;
                }
                string frame = (++_rows).ToString(_frameFormat, CultureInfo.InvariantCulture);
                Writing(() =>
                {
                    AddEntry(_archive, EntryType.Request, frame, requestHeaderBytes, request.Body, cancellationToken);
                    AddMetaEntry(_archive, frame, metadata, cancellationToken);
                    if (response is { } written)
                    {
                        AddEntry(_archive, EntryType.Response, frame, responseHeaderBytes, written.Body, cancellationToken);
                    }
                });
                if (_sanitized)
                {
                    _sanitizer.Summary.Sessions++;
                    if (headerProvenance == HeaderProvenance.Unknown)
                    {
                        _sanitizer.Summary.UnknownHeaderProvenanceSessions++;
                    }
                }
            }

            public ExportWriteSummary Complete(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string shaping = NetworkShapingMetadata.Serialize(NetworkShapingMetadata.Combine(_recordedShaping));
                if (shaping != null)
                {
                    Writing(() =>
                    {
                        using Stream stream = _archive.CreateEntry(NetworkShapingMetadata.ArchiveEntry).Open();
                        byte[] bytes = Encoding.UTF8.GetBytes(shaping);
                        stream.Write(bytes);
                    });
                }
                Writing(_archive.Dispose);
                return new ExportWriteSummary(
                    _rows,
                    _sanitized ? _sanitizer?.Summary ?? new SanitizedExportSummary() : null,
                    SyntheticHttpVersionSessions: _syntheticHttpVersionSessions);
            }

            public void Dispose() => _archive.Dispose();

            // A write that fails is coded; cancellation and anything unexpected keep their own classification.
            private static void Writing(Action write)
            {
                try
                {
                    write();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new CaptureExportException(CaptureExportErrorCodes.WriteFailed, OperationOutcome.Failed, ex);
                }
            }

            private static string Text(IReadOnlyDictionary<string, object> values, string name) =>
                values.TryGetValue(name, out object value)
                    ? value switch
                    {
                        null => string.Empty,
                        string text => text,
                        byte[] bytes => Encoding.UTF8.GetString(bytes),
                        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
                    }
                    : string.Empty;

            private static long Number(IReadOnlyDictionary<string, object> values, string name) =>
                long.TryParse(Text(values, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out long number)
                    ? number
                    : 0;

            // Bodies are stored as base64 text (a raw BLOB is written as it is); anything else is invalid input.
            private static byte[] Body(IReadOnlyDictionary<string, object> values, string name)
            {
                if (values.TryGetValue(name, out object value) && value is byte[] bytes)
                {
                    return bytes;
                }
                try
                {
                    return Convert.FromBase64String(Text(values, name));
                }
                catch (FormatException ex)
                {
                    throw new CaptureExportException(CaptureExportErrorCodes.InvalidBody, OperationOutcome.InvalidInput, ex);
                }
            }
        }

        private static void AddMetaEntry(ZipArchive archive, string frame, FiddlerMetaData metaDataToSerialize,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ZipArchiveEntry entry = archive.CreateEntry($"raw/{frame}{EntryTypeMap[EntryType.Meta]}");
            using Stream s = entry.Open();
            string xmlText = metaDataToSerialize.ToXmlString();
            var xmlTextBytes = Encoding.UTF8.GetBytes(xmlText);
            s.Write(xmlTextBytes);
        }

        // A message's start line and headers as the archive stores them: Latin-1, one byte per character, when every
        // character has such a byte, and otherwise UTF-8 without a byte order mark, which the caller records in the
        // message's encoding flag so that an import reads back the same text. Nothing is replaced: text that UTF-8 can't
        // encode either, such as an unpaired surrogate, fails the export with a coded input error that names no captured
        // value.
        private static byte[] HeaderBytes(string headers, out bool utf8)
        {
            string text = headers ?? string.Empty;
            utf8 = text.AsSpan().ContainsAnyExceptInRange('\u0000', '\u00FF');
            if (!utf8)
            {
                return Encoding.Latin1.GetBytes(text);
            }
            try
            {
                return StrictUtf8.GetBytes(text);
            }
            catch (EncoderFallbackException)
            {
                throw new CaptureExportException(CaptureExportErrorCodes.InvalidHttp, OperationOutcome.InvalidInput);
            }
        }

        private static void AddEntry(ZipArchive archive, EntryType entryType, string frame, byte[] headerBytes, byte[] body,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ZipArchiveEntry entry = archive.CreateEntry($"raw/{frame}{EntryTypeMap[entryType]}");
            using Stream s = entry.Open();
            s.Write(headerBytes);
            ReadOnlySpan<byte> bodySpan = body;
            for (var offset = 0; offset < bodySpan.Length; offset += 8192)
            {
                cancellationToken.ThrowIfCancellationRequested();
                s.Write(bodySpan.Slice(offset, Math.Min(8192, bodySpan.Length - offset)));
            }
        }

        private class FiddlerMetaData
        {
            public const long DefaultFiddlerBitFlags = 2100;

            public long SID { get; }
            public long BitFlags { get; }
            public DateTime ClientBeginRequest { private get; set; }
            public DateTime ClientDoneResponse { private get; set; }
            public Dictionary<string, string> SessionFlags { get; }

            public string DateTimeFormat(DateTime dateTime)
            {
                // NOTE: this is very *close* to ISO8601, which would require
                // to just call .ToString("o") but ... Fiddler only uses 5 decimal
                // places after the seconds rather than 7.
                return dateTime.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss.fffffK", CultureInfo.InvariantCulture);
            }

            public FiddlerMetaData(Int64 sid, Int64 bitflags = DefaultFiddlerBitFlags)
            {
                SessionFlags = new();
                SID = sid;
                BitFlags = bitflags;
            }

            public void SetClientIP(string clientIP)
            {
                SessionFlags["x-clientip"] = clientIP;
            }

            // An exact value is written only when XML can hold it unchanged; the import otherwise keeps Fiddler's data.
            public void SetExact(string name, string value)
            {
                if (!string.IsNullOrEmpty(value) && XmlText(value) == value)
                {
                    SessionFlags[name] = value;
                }
            }

            public void SetPositive(string name, long value)
            {
                if (value > 0)
                {
                    SessionFlags[name] = value.ToString(CultureInfo.InvariantCulture);
                }
            }

            // Whether SetClientProcess writes any process flag: the identity, with its start time, or the attribution
            // state.
            internal static bool HasProcessMetadata(ClientProcessInfo process) =>
                !ProcessFilter.IsUnknown(process) ||
                ClientProcessRecordCodec.StatusToken(process?.Status ?? ClientProcessStatus.NotRecorded).Length != 0;

            // Writes Fiddler's "name:pid", the start time and the attribution state. A session without process
            // information gets no flag, and a pending lookup is never written.
            public void SetClientProcess(ClientProcessInfo process)
            {
                if (!ProcessFilter.IsUnknown(process))
                {
                    SessionFlags[ProcessInfoFlag] = process.ProcessId > 0
                        ? process.Name + ":" + process.ProcessId.ToString(CultureInfo.InvariantCulture)
                        : process.Name;
                    if (process.StartTimeUtc is DateTimeOffset started)
                    {
                        SessionFlags[ProcessStartTimeFlag] =
                            started.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
                    }
                }

                string status = ClientProcessRecordCodec.StatusToken(
                    process?.Status ?? ClientProcessStatus.NotRecorded);
                if (status.Length != 0)
                {
                    SessionFlags[ProcessStatusFlag] = status;
                }
            }

            // Built with the XML APIs, so every value stays data whatever characters it holds.
            public string ToXmlString()
            {
                string requested = DateTimeFormat(ClientBeginRequest);
                string responded = DateTimeFormat(ClientDoneResponse);
                var session = new XElement(
                    "Session",
                    new XAttribute("SID", SID),
                    new XAttribute("BitFlags", BitFlags),
                    new XElement(
                        "SessionTimers",
                        new XAttribute("ClientConnected", requested),
                        new XAttribute("ClientBeginRequest", requested),
                        new XAttribute("GotRequestHeaders", requested),
                        new XAttribute("ClientDoneRequest", requested),
                        new XAttribute("GatewayTime", "0"),
                        new XAttribute("DNSTime", "0"),
                        new XAttribute("TCPConnectTime", "0"),
                        new XAttribute("HTTPSHandshakeTime", "0"),
                        new XAttribute("ServerConnected", responded),
                        new XAttribute("FiddlerBeginRequest", responded),
                        new XAttribute("ServerGotRequest", responded),
                        new XAttribute("ServerBeginResponse", responded),
                        new XAttribute("GotResponseHeaders", responded),
                        new XAttribute("ServerDoneResponse", responded),
                        new XAttribute("ClientBeginResponse", responded),
                        new XAttribute("ClientDoneResponse", responded)),
                    new XElement(
                        "SessionFlags",
                        SessionFlags.Select(sessionFlag => new XElement(
                            "SessionFlag",
                            new XAttribute("N", XmlText(sessionFlag.Key)),
                            new XAttribute("V", XmlText(sessionFlag.Value))))));
                return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + Environment.NewLine + session;
            }

            // XML 1.0 cannot hold some control characters even escaped; they are dropped rather than failing the export.
            private static string XmlText(string value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return string.Empty;
                }

                StringBuilder text = null;
                for (int index = 0; index < value.Length; index++)
                {
                    char current = value[index];
                    if (XmlConvert.IsXmlChar(current))
                    {
                        text?.Append(current);
                    }
                    else if (index + 1 < value.Length && XmlConvert.IsXmlSurrogatePair(value[index + 1], current))
                    {
                        text?.Append(current).Append(value[index + 1]);
                        index++;
                    }
                    else
                    {
                        text ??= new StringBuilder(value, 0, index, value.Length);
                    }
                }

                return text?.ToString() ?? value;
            }
        }
    }
}
