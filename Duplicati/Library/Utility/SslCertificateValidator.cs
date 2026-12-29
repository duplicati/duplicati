// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
// 
// Permission is hereby granted, free of charge, to any person obtaining a 
// copy of this software and associated documentation files (the "Software"), 
// to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, 
// and/or sell copies of the Software, and to permit persons to whom the 
// Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in 
// all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS 
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, 
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER 
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING 
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.


using System;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Duplicati.Library.Utility;

public class SslCertificateValidator(bool acceptAll, string[]? validHashes, bool ignoreRevocationFailure = false)
{
    [Serializable]
    public class InvalidCertificateException(string certificate, SslPolicyErrors error)
        : Exception(Strings.SslCertificateValidator.VerifyCertificateException(error, certificate))
    {
        private readonly string _mCertificate = certificate;
        private readonly SslPolicyErrors _mErrors = error;

        public string Certificate => _mCertificate;
        public SslPolicyErrors SslError => _mErrors;
    }

    /// <summary>
    /// The chain status flags that are treated as revocation check failures
    /// and ignored when <see cref="ignoreRevocationFailure"/> is set.
    /// </summary>
    private static readonly X509ChainStatusFlags RevocationFailureFlags =
        X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;

    public bool ValidateServerCertificate(object sender, X509Certificate? cert, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        if (acceptAll)
            return true;

        try
        {
            DateTime now = DateTime.Now;

            // Only a certificate made here is disposed; the caller may still use its own
            using var created = cert is X509Certificate2 ? null : new X509Certificate2(cert ?? throw new ArgumentNullException(nameof(cert)));
            var certificate = cert as X509Certificate2 ?? created!;

            // Validate date range before anything else, reject expired certs.
            // NotBefore/NotAfter are returned by .NET as DateTime with Kind=Local (the UTC
            // instant expressed in local time), so DateTime.Now (also Kind=Local) is the
            // correct comparison; using UtcNow here would skew the window by the timezone offset.
            if (!IsDateValid(certificate, now))
                return false;

            // Check if the certificate is directly approved by comparing the hash
            if (validHashes != null)
            {
                // Check main certificate hash
                if (IsTrustedHash(Utility.ByteArrayAsHexString(certificate.GetCertHash())))
                    return true;

                // Check the issuing certificates for the hash (this allows custom CA certificate hashes to be added).
                // Unlike the direct match above, this only replaces the trust in the root: the certificate
                // must still be for the requested host and the chain up to the trusted certificate must be valid.
                if (IsTrustedThroughChain(certificate, chain, sslPolicyErrors, now))
                    return true;
            }


            // If requested, ignore revocation check failures (e.g. OCSP server offline or status unknown).
            // This strips revocation-only flags from the sslPolicyErrors that the TLS stack reported using
            // its own chain object. The explicit chain built below operates on a separate X509Chain and
            // applies the same soft-fail logic independently, so both the reported-policy path and the
            // verify path honor ignoreRevocationFailure consistently.
            if (ignoreRevocationFailure)
                sslPolicyErrors = FilterRevocationErrors(sslPolicyErrors, chain);

            if (sslPolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) || sslPolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
                throw new InvalidCertificateException(certificate.GetCertHashString(), sslPolicyErrors);

            // If no hash is found, perform the standard validations
            if (sslPolicyErrors != SslPolicyErrors.None)
                return false;

            // certificate.Verify() builds its own X509Chain with a default policy that
            // hard-fails when a revocation check cannot be completed (OCSP/CRL endpoint
            // unreachable). The OS-native TLS stacks instead soft-fail in that situation:
            // the certificate is accepted when the revocation status is merely unknown
            // (not confirmed revoked). Build the chain explicitly so we can replicate that
            // behavior and honor the ignoreRevocationFailure setting.
            //
            // The chain is built from the policy of the chain the TLS stack built, which
            // holds the intermediate certificates the server sent and the trust mode in use
            // (the OS trust store, unless the caller set another one). The certificates of
            // that chain are added too. Built from the leaf alone, a chain that only reaches
            // a trusted root through a cross-signed intermediate sent by the server ends at
            // an untrusted root instead, and a valid certificate is rejected.
            using var verifyChain = new X509Chain();
            if (chain != null)
            {
                verifyChain.ChainPolicy = chain.ChainPolicy.Clone();
                foreach (var element in chain.ChainElements)
                    verifyChain.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
            // The primary mechanism for honoring ignoreRevocationFailure: skip the online
            // revocation fetch entirely so an unreachable OCSP/CRL endpoint cannot fail the
            // chain. The post-build soft-fail below is a safety net for platforms that
            // still surface revocation status flags even under NoCheck, not the main path.
            verifyChain.ChainPolicy.RevocationMode =
                ignoreRevocationFailure ? X509RevocationMode.NoCheck : X509RevocationMode.Online;
            bool chainValid = verifyChain.Build(certificate);

            // Soft-fail on unreachable revocation checks, but only when the caller has
            // explicitly requested it via ignoreRevocationFailure. This replicates the
            // OS-native TLS behavior of accepting a certificate whose revocation status is
            // merely unknown (OCSP/CRL endpoint unreachable) rather than confirmed revoked.
            //
            // This block is a safety net for the NoCheck mode above: on some platforms
            // Build() can still report revocation-related flags despite RevocationMode being
            // NoCheck, so strip those flags here rather than relying on NoCheck alone.
            //
            // The guard requires a non-empty ChainStatus: if Build() returned false with no
            // status flags (rare platform edge case), we must not silently accept the
            // certificate, as that would widen trust beyond what any status indicates.
            // A confirmed Revoked flag, PartialChain, or any other non-revocation status
            // still fails the chain because the All() predicate would be false. The using
            // scope ensures verifyChain is disposed even if Build() throws and the outer
            // catch wraps the exception.
            if (!chainValid && ignoreRevocationFailure && verifyChain.ChainStatus.Length > 0 &&
                verifyChain.ChainStatus.All(s => (s.Status & ~RevocationFailureFlags) == 0))
                chainValid = true;

            if (!chainValid)
            {
                var chainStatus = string.Join("; ", verifyChain.ChainStatus.Select(s => $"{s.Status}={s.StatusInformation?.Trim()}"));
                var elementDetails = verifyChain.ChainElements.Count == 0
                    ? "(no chain elements)"
                    : string.Join(" | ", verifyChain.ChainElements.Select(e =>
                    {
                        var elemStatus = e.ChainElementStatus.Length == 0
                            ? "(none)"
                            : string.Join(", ", e.ChainElementStatus.Select(s => $"{s.Status}={s.StatusInformation?.Trim()}"));
                        return $"{e.Certificate.Subject} [{elemStatus}]";
                    }));

                Duplicati.Library.Logging.Log.WriteWarningMessage(
                    "SslCertificateValidator",
                    "VerifyChainFailed",
                    null,
                    $"Certificate chain validation failed for {certificate.Subject} (issuer={certificate.Issuer}, " +
                    $"thumbprint={certificate.Thumbprint}). Chain status: {chainStatus}. Per-element: {elementDetails}");
            }
            return chainValid;
        }
        catch (InvalidCertificateException)
        {
            // Propagate the typed certificate exception directly so that backend call-sites
            // can detect it without relying on unwrapping exceptions
            throw;
        }
        catch (Exception ex)
        {
            throw new Exception(Strings.SslCertificateValidator.VerifyCertificateHashError(ex, sslPolicyErrors), ex);
        }
    }

    /// <summary>
    /// Removes the revocation-related chain errors from the reported SSL policy errors
    /// when the caller has requested that revocation failures be ignored.
    /// </summary>
    /// <param name="sslPolicyErrors">The original SSL policy errors</param>
    /// <param name="chain">The certificate chain, if any</param>
    /// <returns>The filtered SSL policy errors</returns>
    private static SslPolicyErrors FilterRevocationErrors(SslPolicyErrors sslPolicyErrors, X509Chain? chain)
    {
        if (chain?.ChainStatus == null || chain.ChainStatus.Length == 0)
            return sslPolicyErrors;

        // Strip the revocation flags from each chain status entry. If no entry retains any
        // non-revocation status afterwards, the RemoteCertificateChainErrors flag was set
        // solely due to revocation check failures and can be cleared. Entries that carry an
        // unrelated status (e.g. UntrustedRoot, PartialChain) keep it, so genuine chain
        // errors are still reported and the connection is rejected.
        if (chain.ChainStatus.All(s => (s.Status & ~RevocationFailureFlags) == 0))
            return sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors;

        return sslPolicyErrors;
    }

    /// <summary>
    /// The chain status flags that are accepted on a chain that is trusted because one of
    /// its issuing certificates has a trusted hash. The trusted hash replaces the missing
    /// trust in the root, and the revocation status of a privately issued certificate
    /// can usually not be checked. A confirmed revocation is not accepted.
    /// </summary>
    private static readonly X509ChainStatusFlags TrustedIssuerChainFlags =
        X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain | RevocationFailureFlags;

    /// <summary>
    /// Checks if the certificate is issued through a certificate with a trusted hash.
    /// The chain is the one the TLS stack built from the certificates the server sent,
    /// and its elements are linked by name, so finding the trusted certificate in the chain
    /// does not show that it issued the certificate. The chain is only accepted if the TLS
    /// stack found no error in it other than the root not being trusted.
    /// </summary>
    /// <param name="certificate">The server certificate</param>
    /// <param name="chain">The chain the TLS stack built</param>
    /// <param name="sslPolicyErrors">The errors the TLS stack reported</param>
    /// <param name="now">The time to validate the certificates for</param>
    /// <returns><c>true</c> if the certificate is trusted through the chain, <c>false</c> otherwise</returns>
    private bool IsTrustedThroughChain(X509Certificate2 certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors, DateTime now)
    {
        if (chain?.ChainElements == null)
            return false;

        // The first element is the server certificate, which is compared directly by the caller
        var trustedIndex = -1;
        for (var i = 1; i < chain.ChainElements.Count; i++)
            if (IsTrustedHash(Utility.ByteArrayAsHexString(chain.ChainElements[i].Certificate.GetCertHash())))
            {
                trustedIndex = i;
                break;
            }

        if (trustedIndex < 0)
            return false;

        var reason = GetTrustedChainRejection(chain, trustedIndex, sslPolicyErrors, now);
        if (reason == null)
            return true;

        Duplicati.Library.Logging.Log.WriteWarningMessage(
            "SslCertificateValidator",
            "TrustedIssuerRejected",
            null,
            $"The certificate {certificate.Subject} (thumbprint={certificate.Thumbprint}) names the trusted certificate " +
            $"{chain.ChainElements[trustedIndex].Certificate.Subject} as an issuer, but is not accepted through it: {reason}");

        return false;
    }

    /// <summary>
    /// Finds the reason a chain with a trusted issuing certificate cannot be accepted
    /// </summary>
    /// <param name="chain">The chain the TLS stack built</param>
    /// <param name="trustedIndex">The index of the chain element with the trusted hash</param>
    /// <param name="sslPolicyErrors">The errors the TLS stack reported</param>
    /// <param name="now">The time to validate the certificates for</param>
    /// <returns>The reason the chain is rejected, or <c>null</c> if it is accepted</returns>
    private string? GetTrustedChainRejection(X509Chain chain, int trustedIndex, SslPolicyErrors sslPolicyErrors, DateTime now)
    {
        if (sslPolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            return "the certificate is not issued for the requested host";
        if (sslPolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
            return "the server did not provide a certificate";

        var trusted = chain.ChainElements[trustedIndex].Certificate;

        // Only a certificate authority can issue certificates. Without this, any certificate
        // with a trusted hash could be named as the issuer of another certificate.
        var basicConstraints = trusted.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
        if (basicConstraints == null || !basicConstraints.CertificateAuthority)
            return "the trusted certificate is not a certificate authority";

        for (var i = 0; i <= trustedIndex; i++)
            if (!IsDateValid(chain.ChainElements[i].Certificate, now))
                return $"the certificate {chain.ChainElements[i].Certificate.Subject} is expired or not yet valid";

        // The certificates below the trusted one must be without errors, which includes
        // that their signatures are made by the certificate above them
        for (var i = 0; i < trustedIndex; i++)
        {
            var elementErrors = chain.ChainElements[i].ChainElementStatus
                .Aggregate(X509ChainStatusFlags.NoError, (flags, s) => flags | s.Status) & ~RevocationFailureFlags;
            if (elementErrors != X509ChainStatusFlags.NoError)
                return $"the certificate {chain.ChainElements[i].Certificate.Subject} has the error {elementErrors}";
        }

        // Not all platforms report every error on the element it belongs to,
        // so the chain as a whole must also be without other errors
        var chainErrors = chain.ChainStatus
            .Aggregate(X509ChainStatusFlags.NoError, (flags, s) => flags | s.Status) & ~TrustedIssuerChainFlags;
        if (chainErrors != X509ChainStatusFlags.NoError)
            return $"the chain has the error {chainErrors}";

        // If the TLS stack reports a chain error that is not described by the chain status,
        // there is nothing to show that the error is only the missing trust in the root
        if (sslPolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) && chain.ChainStatus.Length == 0)
            return "the TLS stack reported a chain error without a chain status";

        return null;
    }

    private bool IsTrustedHash(string hash) =>
        !string.IsNullOrWhiteSpace(hash) &&
        validHashes != null &&
        validHashes.Any(validHash => !string.IsNullOrEmpty(validHash) &&
                                     hash.Equals(validHash.Trim(), StringComparison.OrdinalIgnoreCase));
    private bool IsDateValid(X509Certificate2 cert, DateTime now) => now <= cert.NotAfter && now >= cert.NotBefore;

}