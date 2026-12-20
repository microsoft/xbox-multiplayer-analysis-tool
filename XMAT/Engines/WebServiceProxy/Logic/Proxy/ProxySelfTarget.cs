// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace XMAT.WebServiceCapture.Proxy
{
    // Detects literal self-targets without DNS, preventing proxy forwarding loops.
    internal static class ProxySelfTarget
    {
        internal static bool IsOwnListener(string host, int port, IPAddress listenAddress, int proxyPort)
        {
            if (proxyPort <= 0 || port != proxyPort || string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            string name = Normalize(host);
            if (name.Length == 0)
            {
                return false;
            }

            IPAddress listen = Unmap(listenAddress ?? IPAddress.Any);
            if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            {
                return Accepts(listen, IPAddress.Loopback) || Accepts(listen, IPAddress.IPv6Loopback);
            }

            if (IPAddress.TryParse(name, out IPAddress literal))
            {
                // Windows cannot connect to an unspecified address, so it cannot reach this listener.
                IPAddress target = Unmap(literal);
                return !IsWildcard(target) && Accepts(listen, target);
            }

            // Only a wildcard listener is guaranteed to cover the machine's own name.
            return IsWildcard(listen) && IsMachineName(name);
        }

        internal static bool IsLoopbackAlias(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return false;
            }
            string name = Normalize(host);
            if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return IPAddress.TryParse(name, out IPAddress literal) &&
                IPAddress.IsLoopback(Unmap(literal));
        }

        private static bool IsWildcard(IPAddress address) =>
            SameAddress(address, IPAddress.Any) || SameAddress(address, IPAddress.IPv6Any);

        private static string Normalize(string host)
        {
            string name = host.Trim();
            if (name.Length >= 2 && name[0] == '[' && name[^1] == ']')
            {
                name = name[1..^1];
            }
            return name.TrimEnd('.');
        }

        private static IPAddress Unmap(IPAddress address) =>
            address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        private static bool Accepts(IPAddress listen, IPAddress target)
        {
            if (SameAddress(listen, IPAddress.Any))
            {
                return target.AddressFamily == AddressFamily.InterNetwork && IsLocal(target);
            }
            if (SameAddress(listen, IPAddress.IPv6Any))
            {
                // XMAT opens IPv6 wildcard listeners in dual mode, so they accept IPv4 as well.
                return IsLocal(target);
            }
            return SameAddress(listen, target);
        }

        private static bool IsLocal(IPAddress address)
        {
            if (IPAddress.IsLoopback(address))
            {
                return true;
            }

            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
                    {
                        if (SameAddress(Unmap(unicast.Address), address))
                        {
                            return true;
                        }
                    }
                }
            }
            catch (NetworkInformationException)
            {
                return false;
            }
            catch (PlatformNotSupportedException)
            {
                return false;
            }
            return false;
        }

        private static bool IsMachineName(string name)
        {
            if (name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            try
            {
                return name.Equals(Dns.GetHostName(), StringComparison.OrdinalIgnoreCase);
            }
            catch (SocketException)
            {
                return false;
            }
        }

        private static bool SameAddress(IPAddress left, IPAddress right) =>
            left.AddressFamily == right.AddressFamily
            && left.GetAddressBytes().AsSpan().SequenceEqual(right.GetAddressBytes());
    }
}
