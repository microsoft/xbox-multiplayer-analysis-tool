// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    // Which request targets name the proxy's own listener, decided from the host and port alone, with no DNS lookup.
    public sealed class ProxySelfTargetTests
    {
        private const int ProxyPort = 8888;

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("localhost")]
        [InlineData("LOCALHOST.")]
        [InlineData("sub.localhost")]
        [InlineData("::ffff:127.0.0.1")]
        [InlineData("[::ffff:127.0.0.1]")]
        [InlineData(" 127.0.0.1 ")]
        [InlineData("127.0.0.1.")]
        [InlineData("127.1")]
        [InlineData("2130706433")]
        [InlineData("0x7f.0.0.1")]
        [InlineData("0177.0.0.1")]
        public void LoopbackListener_RecognizesEveryFormOfItsAddress(string host)
        {
            Assert.True(ProxySelfTarget.IsOwnListener(host, ProxyPort, IPAddress.Loopback, ProxyPort));
        }

        [Theory]
        [InlineData("0.0.0.0")]
        [InlineData("0")]
        [InlineData("[::]")]
        [InlineData("::")]
        [InlineData("[::1]")]
        [InlineData("::1")]
        [InlineData("127.0.0.2")]
        [InlineData("192.0.2.1")]
        [InlineData("example.invalid")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        [InlineData("[]")]
        [InlineData(".")]
        public void LoopbackListener_IgnoresTargetsItCannotReceive(string host)
        {
            Assert.False(ProxySelfTarget.IsOwnListener(host, ProxyPort, IPAddress.Loopback, ProxyPort));
        }

        [Theory]
        [InlineData(ProxyPort + 1, ProxyPort)]
        [InlineData(ProxyPort, 0)]
        [InlineData(0, 0)]
        [InlineData(-1, -1)]
        public void OtherPortsAndUnboundListeners_AreNeverSelf(int port, int proxyPort)
        {
            Assert.False(ProxySelfTarget.IsOwnListener("127.0.0.1", port, IPAddress.Loopback, proxyPort));
        }

        [Theory]
        [InlineData("0.0.0.0", "127.0.0.1", true)]
        [InlineData("0.0.0.0", "127.0.0.2", true)]
        [InlineData("0.0.0.0", "localhost", true)]
        [InlineData("0.0.0.0", "::1", false)]
        [InlineData("0.0.0.0", "0.0.0.0", false)]
        [InlineData("0.0.0.0", "[::]", false)]
        [InlineData("0.0.0.0", "192.0.2.1", false)]
        [InlineData("::", "127.0.0.1", true)]
        [InlineData("::", "[::1]", true)]
        [InlineData("::", "localhost", true)]
        [InlineData("::", "0.0.0.0", false)]
        [InlineData("::", "[::]", false)]
        [InlineData("::1", "[::1]", true)]
        [InlineData("::1", "localhost", true)]
        [InlineData("::1", "127.0.0.1", false)]
        [InlineData("::1", "[::]", false)]
        [InlineData("::ffff:127.0.0.1", "127.0.0.1", true)]
        public void ListenAddress_DecidesWhichTargetsReachIt(string listen, string host, bool expected)
        {
            Assert.Equal(expected, ProxySelfTarget.IsOwnListener(host, ProxyPort, IPAddress.Parse(listen), ProxyPort));
        }

        [Fact]
        public void MachineName_IsSelfOnlyForWildcardListeners()
        {
            string machine = Environment.MachineName;

            Assert.True(ProxySelfTarget.IsOwnListener(machine, ProxyPort, IPAddress.Any, ProxyPort));
            Assert.True(ProxySelfTarget.IsOwnListener(machine.ToLowerInvariant() + ".", ProxyPort, IPAddress.IPv6Any, ProxyPort));
            Assert.False(ProxySelfTarget.IsOwnListener(machine, ProxyPort, IPAddress.Loopback, ProxyPort));
        }

        [Fact]
        public void MissingListenAddress_MeansEveryIPv4Interface()
        {
            Assert.True(ProxySelfTarget.IsOwnListener("127.0.0.1", ProxyPort, null, ProxyPort));
            Assert.True(ProxySelfTarget.IsOwnListener(Environment.MachineName, ProxyPort, null, ProxyPort));
            Assert.False(ProxySelfTarget.IsOwnListener("::1", ProxyPort, null, ProxyPort));
        }

        [Fact]
        public void WildcardListener_RecognizesThisMachinesInterfaceAddresses()
        {
            IPAddress address = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up
                    && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(unicast => unicast.Address)
                .FirstOrDefault(candidate => candidate.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(candidate));
            if (address == null)
                return;

            Assert.True(ProxySelfTarget.IsOwnListener(address.ToString(), ProxyPort, IPAddress.Any, ProxyPort));
            Assert.False(ProxySelfTarget.IsOwnListener(address.ToString(), ProxyPort, IPAddress.Loopback, ProxyPort));
        }

        [Fact]
        public void Proxy_MatchesOnlyTheListenerItRecordedUntilReset()
        {
            var proxy = new WebServiceProxy(applicationDiagnostics: false);
            Assert.False(proxy.IsOwnListener("localhost", ProxyPort));

            proxy.SetListenEndpoint(IPAddress.Loopback, ProxyPort);
            Assert.True(proxy.IsOwnListener("localhost", ProxyPort));
            Assert.False(proxy.IsOwnListener("localhost", ProxyPort + 1));
            Assert.False(proxy.IsOwnListener(Environment.MachineName, ProxyPort));

            proxy.SetListenEndpoint(null, 0);
            Assert.False(proxy.IsOwnListener("localhost", ProxyPort));

            proxy.SetListenEndpoint(null, ProxyPort);
            Assert.True(proxy.IsOwnListener(Environment.MachineName, ProxyPort));

            proxy.Reset();
            Assert.False(proxy.IsOwnListener(Environment.MachineName, ProxyPort));
        }
    }
}
