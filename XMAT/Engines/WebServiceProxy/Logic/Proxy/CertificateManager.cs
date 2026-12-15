// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Windows;

namespace XMAT.WebServiceCapture.Proxy
{
    internal class CertificateManager : IDisposable, ICertificateManager
    {
        private const string AuthorityName = "Xbox Multiplayer Analysis Tool Root Cert Authority";
        private const string IssuerName = "Microsoft";
        private const string RootSubject = "CN=" + AuthorityName + ", O=" + IssuerName;

        private readonly string CertFileName = "XMATRoot.cer";
        private readonly string CertFileNameFiddler = "FiddlerRoot.cer";
        private readonly string CertFileNamePem = "XMATRoot.pem";
        private readonly string CertFileNameFiddlerPem = "FiddlerRoot.pem";
        private readonly string CertPassword = string.Empty;

        private const int RootCertValidityYears = 4;
        private const int HostCertValidityYears = 3;
        private const string RsaKeyAlgorithm = "1.2.840.113549.1.1.1";
        private const string EcdsaKeyAlgorithm = "1.2.840.10045.2.1";

        private readonly X509Store _rootStore;
        private readonly X509Store _myStore;

        private X509Certificate2 _rootCert;

        private readonly ConcurrentDictionary<string, X509Certificate2> _certCache = new();
        private readonly ConcurrentDictionary<string, Lazy<X509Certificate2>> _pendingCerts = new();
        private readonly bool _storeCerts;
        private readonly object _rootLock = new();

        public CertificateManager(bool storeCerts)
        {
            _storeCerts = storeCerts;

            _rootStore = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            _rootStore.Open(OpenFlags.ReadWrite);

            if (_storeCerts)
            {
                _myStore = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                _myStore.Open(OpenFlags.ReadWrite);
            }
        }

        internal CertificateManager(X509Certificate2 rootCertificate)
        {
            ArgumentNullException.ThrowIfNull(rootCertificate);
            if (!rootCertificate.HasPrivateKey ||
                rootCertificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow ||
                rootCertificate.NotBefore.ToUniversalTime() > DateTime.UtcNow ||
                rootCertificate.Extensions.OfType<X509BasicConstraintsExtension>()
                    .All(extension => !extension.CertificateAuthority) ||
                rootCertificate.Extensions.OfType<X509KeyUsageExtension>()
                    .Any(extension => !extension.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign)) ||
                rootCertificate.GetKeyAlgorithm() is not (RsaKeyAlgorithm or EcdsaKeyAlgorithm))
            {
                throw new ArgumentException(
                    "A currently valid RSA or ECDSA CA certificate that may sign certificates, with its private key, is required.");
            }
            _rootCert = rootCertificate; // The caller retains ownership of the supplied CA.
        }

        public void Dispose()
        {
            _rootStore?.Close();
            _myStore?.Close();
            if (_rootStore == null)
            {
                foreach (X509Certificate2 certificate in _certCache.Values)
                {
                    certificate.Dispose();
                }
                _certCache.Clear();
            }
        }

        public bool Initialize() => Initialize(allowCreate: true);

        internal bool Initialize(bool allowCreate)
        {
            if (_rootStore == null)
            {
                return _rootCert != null;
            }
            bool success = CreateRootCertificate(allowCreate);

            if (success)
            {
                RebuildCertificateCache();
            }

            return success;
        }

        private void RebuildCertificateCache()
        {
            _certCache.Clear();

            if (_myStore != null)
            {
                var certs = _myStore.Certificates.Find(X509FindType.FindByIssuerName, IssuerName, false);
                foreach (var cert in certs)
                    _certCache.TryAdd(cert.GetNameInfo(X509NameType.SimpleName, false), cert);
            }
        }

        public X509Certificate2 GetCertificateForHost(string hostname)
        {
            hostname = GetHostname(hostname);

            if (_certCache.TryGetValue(hostname, out X509Certificate2 cached))
            {
                return cached;
            }

            // One creation per host, so no duplicate is leaked; different hosts still generate keys in parallel.
            Lazy<X509Certificate2> pending = _pendingCerts.GetOrAdd(
                hostname,
                host => new Lazy<X509Certificate2>(
                    () => CreateAndCacheHostCertificate(host), LazyThreadSafetyMode.ExecutionAndPublication));
            try
            {
                return pending.Value;
            }
            finally
            {
                _pendingCerts.TryRemove(KeyValuePair.Create(hostname, pending));
            }
        }

        private X509Certificate2 CreateAndCacheHostCertificate(string hostname)
        {
            if (_certCache.TryGetValue(hostname, out X509Certificate2 cached))
            {
                return cached;
            }
            X509Certificate2 cert = CreateHostCertificate(hostname);
            try
            {
                _myStore?.Add(cert);
                _certCache[hostname] = cert;
                return cert;
            }
            catch
            {
                cert.Dispose();
                throw;
            }
        }

        internal static bool HasUsableRoot()
        {
            try
            {
                using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadOnly);
                var certificates = store.Certificates.Find(X509FindType.FindBySubjectDistinguishedName, RootSubject, false);
                try
                {
                    return certificates.Cast<X509Certificate2>().Any(certificate =>
                        certificate.HasPrivateKey &&
                        certificate.NotAfter > DateTimeOffset.UtcNow.AddYears(HostCertValidityYears));
                }
                finally
                {
                    foreach (var certificate in certificates)
                        certificate.Dispose();
                }
            }
            catch (Exception exception) when (exception is CryptographicException or UnauthorizedAccessException)
            { return false; }
        }

        public bool CreateRootCertificate() => CreateRootCertificate(allowCreate: true);

        internal bool CreateRootCertificate(bool allowCreate)
        {
            lock (_rootLock)
            {
                if (_rootStore == null)
                {
                    return _rootCert != null && _rootCert.NotAfter > DateTime.UtcNow;
                }
                if (_rootCert != null && _rootCert.HasPrivateKey &&
                    _rootCert.NotAfter >= DateTimeOffset.UtcNow.AddYears(HostCertValidityYears))
                    return true;

                var certs = _rootStore.Certificates.Find(
                    X509FindType.FindBySubjectDistinguishedName,
                    RootSubject, false);
                var usable = certs.Cast<X509Certificate2>().Where(certificate =>
                    certificate.HasPrivateKey &&
                    certificate.NotAfter > DateTimeOffset.UtcNow.AddYears(HostCertValidityYears))
                    .OrderByDescending(certificate => certificate.NotAfter).FirstOrDefault();
                if (usable != null)
                {
                    _rootCert = usable;
                    return true;
                }
                if (!allowCreate)
                    return false;

                try
                {
                    MessageWindow.Show(
                        Localization.GetLocalizedString("PROXY_ROOT_CERT_WARNING_MESSAGE"),
                        Localization.GetLocalizedString("PROXY_ROOT_CERT_WARNING_TITLE"),
                        MessageBoxButton.OK, MessageBoxImage.Information);

                    _rootStore.RemoveRange(certs);
                    RSA rsa = RSA.Create(4096);

                    CertificateRequest req = new CertificateRequest(
                        $"CN={AuthorityName}, O={IssuerName}",
                        rsa,
                        HashAlgorithmName.SHA256,
                        RSASignaturePadding.Pkcs1);

                    req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                    req.CertificateExtensions.Add(new X509KeyUsageExtension(
                        X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
                    req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                        new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
                    req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

                    var cert = req.CreateSelfSigned(
                        DateTimeOffset.UtcNow.AddYears(-1),
                        DateTimeOffset.UtcNow.AddYears(RootCertValidityYears));
                    cert.FriendlyName = AuthorityName;

                    _rootCert = X509CertificateLoader.LoadPkcs12(
                        cert.Export(X509ContentType.Pfx, CertPassword),
                        CertPassword,
                        X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
                    _rootStore.Add(_rootCert);

                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public X509Certificate2 CreateHostCertificate(string hostname)
        {
            using RSA rsa = RSA.Create(2048);

            CertificateRequest req = new CertificateRequest(
                $"CN={hostname}, O={IssuerName}",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);

            SubjectAlternativeNameBuilder sanBuilder = new SubjectAlternativeNameBuilder();
            if (IPAddress.TryParse(hostname, out IPAddress address))
            {
                // Clients verify IP-literal hosts against IP address names; an IPv6 literal is
                // not a valid DNS name. IPv4 keeps its existing DNS-style name as well.
                sanBuilder.AddIpAddress(address);
                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    sanBuilder.AddDnsName(hostname);
                }
            }
            else
            {
                sanBuilder.AddDnsName(hostname);
            }
            req.CertificateExtensions.Add(sanBuilder.Build());
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DataEncipherment, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

            byte[] serial = RandomNumberGenerator.GetBytes(20);

            // Safety net: clamp notAfter to never exceed the issuer cert's NotAfter in case
            // the root cert expires before host certs.
            X509Certificate2 issuer = Volatile.Read(ref _rootCert);
            DateTimeOffset notAfter = DateTimeOffset.UtcNow.AddYears(HostCertValidityYears);
            DateTimeOffset issuerNotAfter = issuer.NotAfter;

            if (issuerNotAfter <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Root certificate has expired and cannot be used to issue host certificates.");

            if (notAfter > issuerNotAfter)
            {
                notAfter = issuerNotAfter;
            }
            DateTimeOffset notBefore = DateTimeOffset.UtcNow.AddYears(-1);
            DateTimeOffset issuerNotBefore = issuer.NotBefore;
            if (notBefore < issuerNotBefore)
            {
                notBefore = issuerNotBefore;
            }

            // An explicit signer lets an ECDSA authority issue the RSA host certificate.
            using RSA issuerRsa = issuer.GetRSAPrivateKey();
            using ECDsa issuerEcdsa = issuerRsa == null ? issuer.GetECDsaPrivateKey() : null;
            X509SignatureGenerator signer = issuerRsa != null
                ? X509SignatureGenerator.CreateForRSA(issuerRsa, RSASignaturePadding.Pkcs1)
                : issuerEcdsa != null
                    ? X509SignatureGenerator.CreateForECDsa(issuerEcdsa)
                    : throw new InvalidOperationException("The root certificate has no RSA or ECDSA private key.");
            using X509Certificate2 cert = req.Create(
                issuer.SubjectName,
                signer,
                notBefore,
                notAfter,
                serial);

            using X509Certificate2 certWithKey = cert.CopyWithPrivateKey(rsa);
            certWithKey.FriendlyName = hostname;

            // Schannel needs a key container. Without PersistKeySet the loaded certificate owns its deletion.
            X509Certificate2 certWithExportableKey = X509CertificateLoader.LoadPkcs12(
                certWithKey.Export(X509ContentType.Pfx, CertPassword),
                CertPassword,
                X509KeyStorageFlags.Exportable |
                    (_rootStore == null ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.PersistKeySet));
            return certWithExportableKey;
        }

        private static string GetHostname(string path)
        {
            // An IP literal (including a bracketed IPv6 authority) is never split at its colons.
            if ((HostAuthority.TryNormalizeHost(path, out string host) ||
                 HostAuthority.TryParse(path, out host, out _)) &&
                IPAddress.TryParse(host, out _))
            {
                return host;
            }

            host = path;
            if (path.Contains(':'))
                host = path.Split(':')[0];
            return host;
        }

        public void ExportRootCertificate(string path)
        {
            if (_rootCert == null)
                CreateRootCertificate();

            byte[] buff = _rootCert.Export(X509ContentType.Cert);
            File.WriteAllBytes(Path.Combine(path, CertFileName), buff);
            File.WriteAllBytes(Path.Combine(path, CertFileNameFiddler), buff);

            string pem = "-----BEGIN CERTIFICATE-----\n" + Convert.ToBase64String(buff) + "\n-----END CERTIFICATE-----\n";
            File.WriteAllText(Path.Combine(path, CertFileNamePem), pem);
            File.WriteAllText(Path.Combine(path, CertFileNameFiddlerPem), pem);
        }

        internal byte[] ReadPublicRootCertificate()
        {
            lock (_rootLock)
            { return _rootCert?.Export(X509ContentType.Cert); }
        }

        public void RemoveRootCertificate()
        {
            if (_rootStore == null)
                return;

            lock (_rootLock)
            {
                X509Certificate2Collection certs = _rootStore.Certificates.Find(
                    X509FindType.FindBySubjectName, AuthorityName, false);
                _rootStore.RemoveRange(certs);
                _rootCert = null;
            }
        }

        public void RemoveHostCertificates()
        {
            if (_myStore == null)
                return;

            X509Certificate2Collection certs = _myStore.Certificates.Find(
                X509FindType.FindByIssuerName, IssuerName, false);
            _myStore.RemoveRange(certs);
        }
    }
}
