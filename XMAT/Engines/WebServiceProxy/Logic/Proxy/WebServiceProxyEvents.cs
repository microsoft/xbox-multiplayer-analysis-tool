// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using XMAT.DataAbstractionLayer;

namespace XMAT.WebServiceCapture.Proxy
{
    public class InitialConnectionEventArgs : EventArgs
    {
        public DateTime Timestamp { get; set; }
        public int ConnectionID { get; set; }
        public string RemoteEndPoint { get; set; }
        public bool AcceptConnection { get; set; }
        internal ClientProcessContext ProcessContext { get; set; }
    }

    public class SslConnectionRequestEventArgs : EventArgs
    {
        public DateTime Timestamp { get; set; }
        public int ConnectionID { get; set; }
        public string ClientIP { get; set; }
        public ClientRequest Request { get; set; }
        public bool AcceptConnection { get; set; }
        internal ClientProcessContext ProcessContext { get; set; }
    }

    public class SslConnectionCompletionEventArgs : EventArgs
    {
        public DateTime Timestamp { get; set; }
        public int ConnectionID { get; set; }
        public ClientRequest Request { get; set; }
        internal ClientProcessContext ProcessContext { get; set; }
    }

    internal sealed class CleartextConnectEstablishedEventArgs : EventArgs
    {
        internal int ConnectionID { get; init; }
        internal ClientRequest Request { get; init; }
        internal ClientProcessContext ProcessContext { get; init; }
    }

    public class ConnectionFailureEventArgs : EventArgs
    {
        public DateTime Timestamp { get; set; }
        public int ConnectionID { get; set; }
        public Exception Exception { get; set; }
        internal ClientProcessContext ProcessContext { get; set; }
    }

    public class HttpRequestEventArgs : EventArgs
    {
        public DateTime Timestamp { get; set; }
        public int ConnectionID { get; set; }
        public ClientRequest Request { get; set; }
        public bool AcceptRequest { get; set; }
        internal ClientProcessContext ProcessContext { get; set; }

        internal ManagedReplayHop ManagedReplay { get; set; }
    }

    public class HttpResponseEventArgs : EventArgs
    {
        public DateTime Timestamp { get; set; }
        public int ConnectionID { get; set; }
        public ClientRequest Request { get; set; }
        public ServerResponse Response { get; set; }
        public bool SendResponse { get; set; }
        internal ClientProcessContext ProcessContext { get; set; }

        // The response was committed before this event; handlers can neither change nor block what the client received.
        internal bool ResponseForwarded { get; set; }

        // XMAT generated and already committed this response; capture it without response scripting.
        internal bool ProxyGenerated { get; set; }

        // Policy can still veto or edit this buffered origin reply. Capture it only on the separate write notice.
        internal bool DeferCaptureUntilWrite { get; init; }

        internal ResponseIntervention CaptureIntervention
        {
            get
            {
                if (Response != null && Response.Intervention.Kind != ResponseInterventionKind.Unknown)
                    return Response.Intervention;
                return ProxyGenerated
                    ? ResponseIntervention.ProxyGenerated
                    : ResponseIntervention.None;
            }
        }
    }

    // Records why XMAT ended a request without a response.
    internal sealed class RequestInterventionEventArgs : EventArgs
    {
        internal int ConnectionID { get; init; }
        internal DateTime Timestamp { get; init; }
        internal ClientRequest Request { get; init; }
        internal ResponseIntervention Intervention { get; init; }
        internal ClientProcessContext ProcessContext { get; init; }
        internal bool CaptureSucceeded { get; set; } = true;
    }

    internal sealed class RequestEgressEventArgs : EventArgs
    {
        internal int ConnectionID { get; init; }
        internal ClientRequest Request { get; init; }
        internal ClientProcessContext ProcessContext { get; init; }
        internal EgressProvenance Egress { get; init; }
        internal bool CaptureSucceeded { get; set; } = true;
        internal bool FailureReported { get; set; }
    }

    internal enum RequestEgressCorrectionResult
    {
        NotNeeded,
        Corrected,
        Failed,
    }

    public class ConnectionClosedEventArgs : EventArgs
    {
        public DateTime Timestamp { get; set; }
        public int ConnectionID { get; set; }
        internal ClientProcessContext ProcessContext { get; set; }
    }
}
