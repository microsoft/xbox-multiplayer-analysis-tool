// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Linq;
using System.Net;

namespace XMAT.WebServiceCapture
{
    internal enum CaptureGatewayMode
    {
        Direct,
        Upstream,
    }

    internal enum GatewayAuthenticationKind
    {
        None,
        Basic,
    }

    internal enum GatewayConfigurationFailure
    {
        None,
        InvalidMode,
        InvalidEndpoint,
        InvalidAuthentication,
        MissingCredential,
        UnexpectedCredential,
        BasicRequiresHttps,
        InvalidTimeout,
    }

    internal abstract record CaptureGatewayConfiguration(CaptureGatewayMode Mode)
    {
        internal static DirectGatewayConfiguration Direct { get; } = new();
    }

    internal sealed record DirectGatewayConfiguration()
        : CaptureGatewayConfiguration(CaptureGatewayMode.Direct);

    internal sealed record UpstreamGatewayConfiguration
        : CaptureGatewayConfiguration
    {
        internal const int DefaultConnectTimeoutSeconds = 15;
        internal const int MinimumConnectTimeoutSeconds = 1;
        internal const int MaximumConnectTimeoutSeconds = 60;

        private UpstreamGatewayConfiguration(
            GatewayEndpoint endpoint,
            GatewayAuthenticationKind authentication,
            Guid? credentialId,
            int connectTimeoutSeconds)
            : base(CaptureGatewayMode.Upstream)
        {
            Endpoint = endpoint;
            Authentication = authentication;
            CredentialId = credentialId;
            ConnectTimeoutSeconds = connectTimeoutSeconds;
        }

        internal GatewayEndpoint Endpoint { get; }
        internal GatewayAuthenticationKind Authentication { get; }
        internal Guid? CredentialId { get; }
        internal int ConnectTimeoutSeconds { get; }

        internal static bool TryCreate(
            string endpoint,
            GatewayAuthenticationKind authentication,
            Guid? credentialId,
            int connectTimeoutSeconds,
            out UpstreamGatewayConfiguration configuration,
            out GatewayConfigurationFailure failure)
        {
            configuration = null;
            if (!GatewayEndpoint.TryCreate(endpoint, out GatewayEndpoint parsedEndpoint))
            {
                failure = GatewayConfigurationFailure.InvalidEndpoint;
                return false;
            }
            if (connectTimeoutSeconds is < MinimumConnectTimeoutSeconds or > MaximumConnectTimeoutSeconds)
            {
                failure = GatewayConfigurationFailure.InvalidTimeout;
                return false;
            }

            if (authentication == GatewayAuthenticationKind.None)
            {
                if (credentialId.HasValue)
                {
                    failure = GatewayConfigurationFailure.UnexpectedCredential;
                    return false;
                }
            }
            else if (authentication == GatewayAuthenticationKind.Basic)
            {
                if (!credentialId.HasValue || credentialId.Value == Guid.Empty)
                {
                    failure = GatewayConfigurationFailure.MissingCredential;
                    return false;
                }
                if (!parsedEndpoint.IsTls)
                {
                    failure = GatewayConfigurationFailure.BasicRequiresHttps;
                    return false;
                }
            }
            else
            {
                failure = GatewayConfigurationFailure.InvalidAuthentication;
                return false;
            }

            configuration = new(parsedEndpoint, authentication, credentialId, connectTimeoutSeconds);
            failure = GatewayConfigurationFailure.None;
            return true;
        }
    }

    internal sealed record GatewayEndpoint
    {
        private GatewayEndpoint(Uri uri, string host, int port)
        {
            Uri = uri;
            Host = host;
            Port = port;
        }

        internal Uri Uri { get; }
        internal string Host { get; }
        internal int Port { get; }
        internal bool IsTls => Uri.Scheme == Uri.UriSchemeHttps;
        internal string Display =>
            string.Create(CultureInfo.InvariantCulture, $"{Uri.Scheme}://{HostForDisplay}:{Port}");
        private string HostForDisplay => Uri.HostNameType == UriHostNameType.IPv6 ? $"[{Host}]" : Host;

        internal bool Matches(string host, int port) =>
            port == Port && string.Equals(
                NormalizeComparisonHost(host),
                NormalizeComparisonHost(Host),
                StringComparison.OrdinalIgnoreCase);

        internal static bool TryCreate(string text, out GatewayEndpoint endpoint)
        {
            endpoint = null;
            if (string.IsNullOrWhiteSpace(text) || !string.Equals(text, text.Trim(), StringComparison.Ordinal) ||
                text.Any(char.IsControl) ||
                text.Contains('?') ||
                text.Contains('#') ||
                text.Contains('@') ||
                text.Contains('\\') ||
                !Uri.TryCreate(text, UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrEmpty(uri.Host) ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment) ||
                uri.AbsolutePath != "/" ||
                uri.Port is <= 0 or > IPEndPoint.MaxPort ||
                !TryReadRawPort(text, out int rawPort) ||
                rawPort != uri.Port ||
                !HasOnlyOptionalTerminalSlash(text) ||
                uri.Host.Contains('%'))
            {
                return false;
            }

            if (!TryReadRawHost(text, out string rawHost) || rawHost.Contains('%') ||
                GatewayHostSafety.IsAmbiguousNumericName(rawHost))
            {
                return false;
            }

            string host = uri.HostNameType switch
            {
                UriHostNameType.Dns =>
                    HostAuthority.TryNormalizeHost(uri.IdnHost, out string normalizedHost)
                            && GatewayHostSafety.IsCanonicalDnsName(normalizedHost)
                            ? normalizedHost
                            : null,
                UriHostNameType.IPv4 or UriHostNameType.IPv6 =>
                    IPAddress.TryParse(uri.Host, out IPAddress address) ? address.ToString() : null,
                _ => null,
            };
            if (host == null)
            {
                return false;
            }

            string authority = uri.HostNameType == UriHostNameType.IPv6
                ? $"[{host}]:{uri.Port.ToString(CultureInfo.InvariantCulture)}"
                : $"{host}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";
            var canonical = new Uri($"{uri.Scheme}://{authority}/", UriKind.Absolute);
            endpoint = new(canonical, host, uri.Port);
            return true;
        }

        private static bool TryReadRawPort(string text, out int port)
        {
            port = 0;
            int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
            string authority = text[(schemeEnd + 3)..];
            int end = authority.IndexOf('/');
            if (end >= 0)
            {
                authority = authority[..end];
            }
            if (authority.StartsWith('['))
            {
                int close = authority.IndexOf(']');
                if (close < 0 || close + 1 >= authority.Length || authority[close + 1] != ':')
                {
                    return false;
                }
                authority = authority[(close + 2)..];
            }
            else
            {
                int colon = authority.LastIndexOf(':');
                if (colon <= 0)
                {
                    return false;
                }
                authority = authority[(colon + 1)..];
            }
            return authority.Length != 0 && authority.All(char.IsAsciiDigit) &&
                (authority.Length == 1 || authority[0] != '0') &&
                int.TryParse(authority, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
                port is > 0 and <= IPEndPoint.MaxPort;
        }

        private static bool HasOnlyOptionalTerminalSlash(string text)
        {
            int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
            string remainder = text[(schemeEnd + 3)..];
            int slash = remainder.IndexOf('/');
            return slash < 0 || remainder[slash..] == "/";
        }

        private static bool TryReadRawHost(string text, out string host)
        {
            host = null;
            int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
            string authority = text[(schemeEnd + 3)..];
            int end = authority.IndexOf('/');
            if (end >= 0)
            {
                authority = authority[..end];
            }
            if (authority.StartsWith('['))
            {
                int close = authority.IndexOf(']');
                if (close < 0)
                {
                    return false;
                }
                host = authority[1..close];
                return true;
            }
            int colon = authority.LastIndexOf(':');
            if (colon <= 0)
            {
                return false;
            }
            host = authority[..colon];
            return true;
        }

        private static string NormalizeComparisonHost(string host)
        {
            if (IPAddress.TryParse(host, out IPAddress address))
            {
                return address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
            }
            return host.TrimEnd('.');
        }
    }

    internal sealed record OriginAuthority
    {
        private OriginAuthority(string host, int port)
        {
            Host = host;
            Port = port;
        }

        internal string Host { get; }
        internal int Port { get; }
        internal string Authority =>
            IPAddress.TryParse(Host, out IPAddress address) &&
            address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? $"[{Host}]:{Port.ToString(CultureInfo.InvariantCulture)}"
                : $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";

        internal static bool TryCreate(string host, int port, out OriginAuthority authority)
        {
            authority = null;
            if (port is <= 0 or > IPEndPoint.MaxPort || GatewayHostSafety.IsAmbiguousNumericName(host) ||
                !HostAuthority.TryNormalizeHost(host, out string normalized) ||
                GatewayHostSafety.IsAmbiguousNumericName(normalized))
            {
                return false;
            }
            authority = new(normalized, port);
            return true;
        }
    }

    internal static class GatewayHostSafety
    {
        internal static bool IsCanonicalDnsName(string host)
        {
            string name = host.EndsWith('.') ? host[..^1] : host;
            return name.Length != 0 &&
                name.Split('.').All(label =>
                    label.Length != 0 && char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1]) &&
                    label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'));
        }

        internal static bool IsAmbiguousNumericName(string host)
        {
            if (string.IsNullOrEmpty(host))
            {
                return false;
            }
            bool finalDot = host.EndsWith('.');
            if (finalDot)
            {
                host = host[..^1];
            }
            string[] parts = host.Split('.');
            if (!parts.All(IsNumericPart))
            {
                return false;
            }
            return finalDot || parts.Length != 4 ||
                parts.Any(part =>
                    part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || part.Length > 3 ||
                    (part.Length > 1 && part[0] == '0') ||
                    !byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _));
        }

        private static bool IsNumericPart(string part) =>
            part.Length != 0 &&
            (part.All(char.IsAsciiDigit) ||
                (part.Length > 2 && part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    part[2..].All(Uri.IsHexDigit)));
    }
}
