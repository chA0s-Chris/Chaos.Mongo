// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Integrity;

using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

/// <summary>
/// The checks of an RFC 3161 timestamp token that hold both when it is received and when it is verified later, so
/// receipt and verification cannot diverge.
/// </summary>
/// <remarks>
/// Imprint, signature and ESSCertID are validated by the <c>System.Security.Cryptography.Pkcs</c> types, the
/// certificate chain by <see cref="X509Chain"/>. These checks add what the Pkcs types leave open: the signing
/// certificate must be reserved for timestamping and permit signatures, a <c>tsa</c> name in the token must correspond
/// to one of its subject names, and the token must carry no signature besides the authority's, be signed with a
/// collision-resistant digest and a key of adequate size, and be issued under the required policy.
/// </remarks>
internal static class TimestampTokenValidation
{
    /// <summary>
    /// The object identifier of the <c>id-kp-timeStamping</c> extended key usage.
    /// </summary>
    public const String TimeStampingPurposeOid = "1.3.6.1.5.5.7.3.8";

    private const String CounterSignatureOid = "1.2.840.113549.1.9.6";
    private const String EcPublicKeyOid = "1.2.840.10045.2.1";

    /// <summary>
    /// The most candidate paths Check A's per-position search examines before it fails closed, far beyond real
    /// tokens; the specification states the same bound.
    /// </summary>
    private const Int32 MaximumCandidatePaths = 64;

    /// <summary>
    /// The deepest DER nesting a token may have, far beyond real tokens; the specification states the same bound.
    /// </summary>
    private const Int32 MaximumDerDepth = 64;

    /// <summary>
    /// The most direct issuer adjacency tests Check A's per-position path walk makes before it fails closed, far beyond
    /// real tokens; the specification states the same bound.
    /// </summary>
    private const Int32 MaximumSearchSteps = 4096;

    private const Int32 MinimumEcKeySize = 256;
    private const Int32 MinimumRsaKeySize = 2048;
    private const String RsaPssPublicKeyOid = "1.2.840.113549.1.1.10";
    private const String RsaPublicKeyOid = "1.2.840.113549.1.1.1";
    private static readonly Encoding StrictAscii = Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    private static readonly Encoding StrictBigEndianUnicode = new UnicodeEncoding(true, false, true);
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    /// <summary>
    /// MD2, MD4, MD5 and SHA-1, which are not collision resistant.
    /// </summary>
    private static readonly HashSet<String> WeakDigestAlgorithmOids =
    [
        "1.2.840.113549.2.2",
        "1.2.840.113549.2.4",
        "1.2.840.113549.2.5",
        "1.3.14.3.2.26"
    ];

    /// <summary>
    /// Signature algorithms that name one of <see cref="WeakDigestAlgorithmOids"/>: RSA with MD2, MD4, MD5 and SHA-1,
    /// ECDSA with SHA-1 and DSA with SHA-1.
    /// </summary>
    private static readonly HashSet<String> WeakSignatureAlgorithmOids =
    [
        "1.2.840.113549.1.1.2",
        "1.2.840.113549.1.1.3",
        "1.2.840.113549.1.1.4",
        "1.2.840.113549.1.1.5",
        "1.3.14.3.2.29",
        "1.2.840.10045.4.1",
        "1.2.840.10040.4.3"
    ];

    /// <summary>
    /// Builds the token's certificate chain at the token's time and gets the CRLs the distribution points of its
    /// non-root certificates name.
    /// </summary>
    /// <remarks>
    /// Chain building decides the path, its validity at the token's time and its constraints. Which signature
    /// algorithms and key sizes it accepts along the path depends on the platform, so the built path must also
    /// follow the link policy (<see cref="FollowsLinkPolicy"/>), which this method checks itself. Every trust
    /// decision goes through this method, so the policy holds for a token received at anchoring as well as for a
    /// stored one.
    /// </remarks>
    /// <param name="token">The token.</param>
    /// <param name="signer">The signing certificate.</param>
    /// <param name="settings">The trust settings.</param>
    /// <returns>The DER-encoded certificates from the signing certificate to the root, and their CRL sources.</returns>
    /// <exception cref="TimestampTokenValidationException">
    /// Thrown when the chain is not trusted or malformed, or when one of its certificates is not issued under an
    /// accepted signature algorithm and key.
    /// </exception>
    public static ValidatedChain BuildChain(Rfc3161TimestampToken token, X509Certificate2 signer, ChainSettings settings)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(settings);

        using var chain = new X509Chain();
        ConfigureChainPolicy(chain.ChainPolicy, token.TokenInfo.Timestamp, settings.RevocationMode, settings.RevocationCheckTimeout);
        var tokenCertificates = token.AsSignedCms().Certificates;
        chain.ChainPolicy.ExtraStore.AddRange(tokenCertificates);
        chain.ChainPolicy.ExtraStore.AddRange(settings.ExtraCertificates);
        if (settings.TrustedRoots.Count > 0)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(settings.TrustedRoots);
        }

        var elements = new List<X509Certificate2>();
        try
        {
            if (!chain.Build(signer))
            {
                var statuses = String.Join(", ", chain.ChainStatus.Select(status => status.Status));
                throw new TimestampTokenValidationException($"the token's certificate chain is not trusted ({statuses}).");
            }

            // Everything needed later is copied out, so the certificates can be disposed here.
            elements.AddRange(chain.ChainElements.Select(element => element.Certificate));
            if (FindLinkOutsidePolicy(elements) is { } outsidePolicy)
            {
                throw new TimestampTokenValidationException(
                    $"the certificate '{outsidePolicy.Subject}' of the token's chain is not issued by the next certificate under an " +
                    "accepted signature algorithm and key: RSA or ECDSA with SHA-256, SHA-384 or SHA-512, with an issuer key of at " +
                    "least 2048 bits for RSA or 256 bits for ECDSA.");
            }

            var crlSources = GetCrlSources(elements.Take(elements.Count - 1));
            return new ValidatedChain(elements.Select(certificate => certificate.RawData).ToList(), crlSources);
        }
        catch (AsnContentException ex)
        {
            throw new TimestampTokenValidationException("a certificate of the token's chain has a malformed CRL distribution point.", ex);
        }
        finally
        {
            foreach (var certificate in elements.Concat(tokenCertificates))
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// Builds a chain from a signer to a trusted root using exactly the given candidates, with no other certificate
    /// available: unlike <see cref="BuildChain"/>, this takes no token, so there is nothing for it to implicitly add
    /// to <see cref="X509ChainPolicy.ExtraStore"/>, and <paramref name="trustedRoot"/> is the chain's only trusted
    /// root, never a wider trust store. Used in isolation, for one candidate path at a time, so the engine cannot
    /// resolve through an unrelated, still-embedded certificate and pass or fail for the wrong candidate.
    /// </summary>
    /// <param name="signer">The certificate the chain is built from.</param>
    /// <param name="verificationTime">The time the chain is validated at.</param>
    /// <param name="candidates">The only certificates, besides the root, available to build the chain from.</param>
    /// <param name="trustedRoot">The chain's only trusted root.</param>
    /// <param name="revocationMode">How the chain's revocation status is checked.</param>
    /// <param name="revocationCheckTimeout">The time an online revocation check may take.</param>
    /// <returns>
    /// The DER-encoded certificates from the signer to the root, in the order the engine built them, or <c>null</c>
    /// when no such chain validates.
    /// </returns>
    public static IReadOnlyList<Byte[]>? BuildIsolatedChain(X509Certificate2 signer,
                                                            DateTimeOffset verificationTime,
                                                            IReadOnlyList<X509Certificate2> candidates,
                                                            X509Certificate2 trustedRoot,
                                                            X509RevocationMode revocationMode,
                                                            TimeSpan revocationCheckTimeout)
    {
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(trustedRoot);

        using var chain = new X509Chain();
        ConfigureChainPolicy(chain.ChainPolicy, verificationTime, revocationMode, revocationCheckTimeout);
        chain.ChainPolicy.ExtraStore.AddRange(candidates.ToArray());
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(trustedRoot);
        if (!chain.Build(signer))
        {
            return null;
        }

        var elements = chain.ChainElements.Select(element => element.Certificate).ToList();
        try
        {
            return elements.Select(certificate => certificate.RawData).ToList();
        }
        finally
        {
            foreach (var certificate in elements)
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether a path follows the policy for chain certificates: every certificate but the
    /// last is directly issued by the next one (<see cref="DirectSignatureVerification.IsDirectIssuer"/>), which
    /// requires a signature of RSA with PKCS #1 v1.5 or PSS padding or of ECDSA, each with SHA-256, SHA-384 or
    /// SHA-512, under an issuer key of at least 2048 bits for RSA or 256 bits for ECDSA.
    /// </summary>
    /// <remarks>
    /// This is checked here, not left to chain building, whose accepted algorithms and key sizes depend on the
    /// platform. The last certificate's own signature is not part of the policy: for a built path it is a
    /// configured trusted root, accepted as configured, and for a stored chain <see cref="IsGenuineRoot"/> decides.
    /// Its key is covered, because it issues the certificate before it. Validity, constraints and path building
    /// stay with chain building.
    /// </remarks>
    /// <param name="path">The certificates from the signing certificate to the root.</param>
    /// <returns><c>true</c> when every link follows the policy.</returns>
    public static Boolean FollowsLinkPolicy(IReadOnlyList<X509Certificate2> path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return FindLinkOutsidePolicy(path) is null;
    }

    /// <summary>
    /// Gets the distinct CRLs the distribution points of certificates name, together with whether every certificate, or
    /// only some, named at least one. A chain where some certificates name a source and others do not can never reach
    /// full confirmation, because the silent ones are never checked (see <see cref="CrlSourceCoverage"/>).
    /// </summary>
    /// <param name="certificates">The certificates, usually the non-root certificates of a chain.</param>
    /// <returns>The coverage.</returns>
    /// <exception cref="TimestampTokenValidationException">
    /// Thrown when a certificate names distribution points, but none with an HTTP location covers all reasons.
    /// </exception>
    /// <exception cref="AsnContentException">Thrown when a distribution point extension is malformed.</exception>
    public static CrlSourceCoverage GetCrlSourceCoverage(IEnumerable<X509Certificate2> certificates)
    {
        var perCertificate = certificates.Select(GetCrlSources).ToList();
        var sources = perCertificate.SelectMany(list => list)
                                    .GroupBy(source => (String.Join(" ", source.Locations.Select(uri => CrlLocation.Normalize(uri.OriginalString) ?? uri.AbsoluteUri)),
                                                        Convert.ToHexString(source.Issuer ?? [])))
                                    .Select(group => group.First() with
                                    {
                                        FromCaCertificate = group.Any(source => source.FromCaCertificate),
                                        FromEndEntityCertificate = group.Any(source => source.FromEndEntityCertificate)
                                    })
                                    .ToList();
        return new CrlSourceCoverage(sources,
                                     perCertificate.Any(list => list.Count > 0),
                                     perCertificate.Count > 0 && perCertificate.All(list => list.Count > 0));
    }

    /// <summary>
    /// Gets the coverage (<see cref="CrlSourceCoverage"/>) of a stored chain's non-root certificates.
    /// </summary>
    /// <param name="certificateChain">The DER-encoded certificates from the signing certificate to the root.</param>
    /// <returns>The coverage.</returns>
    /// <exception cref="TimestampTokenValidationException">Thrown when a certificate or its distribution points are malformed.</exception>
    public static CrlSourceCoverage GetCrlSourceCoverage(IReadOnlyList<Byte[]> certificateChain)
        => WithLoadedNonRootCertificates(certificateChain, GetCrlSourceCoverage);

    /// <summary>
    /// Gets the distinct CRLs the distribution points of certificates name, in the order they are captured. Sources with
    /// the same normalized locations and issuer are listed once, and count as named by a CA certificate when any of
    /// their certificates is one.
    /// </summary>
    /// <param name="certificates">The certificates, usually the non-root certificates of a chain.</param>
    /// <returns>The CRL sources.</returns>
    /// <exception cref="TimestampTokenValidationException">
    /// Thrown when a certificate names distribution points, but none with an HTTP location covers all reasons.
    /// </exception>
    /// <exception cref="AsnContentException">Thrown when a distribution point extension is malformed.</exception>
    public static IReadOnlyList<CrlSource> GetCrlSources(IEnumerable<X509Certificate2> certificates)
        => GetCrlSourceCoverage(certificates).Sources;

    /// <summary>
    /// Gets the distinct CRLs the distribution points of a stored chain's non-root certificates name, in the order they
    /// are captured.
    /// </summary>
    /// <param name="certificateChain">The DER-encoded certificates from the signing certificate to the root.</param>
    /// <returns>The CRL sources.</returns>
    /// <exception cref="TimestampTokenValidationException">Thrown when a certificate or its distribution points are malformed.</exception>
    public static IReadOnlyList<CrlSource> GetCrlSources(IReadOnlyList<Byte[]> certificateChain)
        => WithLoadedNonRootCertificates(certificateChain, GetCrlSources);

    /// <summary>
    /// Gets the size of an RSA or ECDSA key and the minimum required for it; other key types are not size-checked. The
    /// size is <c>null</c> when the platform cannot read the key, as for RSASSA-PSS keys today.
    /// </summary>
    /// <param name="certificate">The certificate holding the key.</param>
    /// <returns>The key size and the required minimum.</returns>
    public static (Int32? KeySize, Int32 Minimum) GetKeySize(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        switch (certificate.PublicKey.Oid.Value)
        {
            case RsaPublicKeyOid:
            case RsaPssPublicKeyOid:
                using (var key = certificate.GetRSAPublicKey())
                {
                    return (key?.KeySize, MinimumRsaKeySize);
                }
            case EcPublicKeyOid:
                using (var key = certificate.GetECDsaPublicKey())
                {
                    return (key?.KeySize, MinimumEcKeySize);
                }
            default:
                return (null, 0);
        }
    }

    /// <summary>
    /// Gets a value indicating whether a signature algorithm names a digest that is not collision resistant.
    /// </summary>
    /// <param name="signatureAlgorithmOid">The object identifier of the signature algorithm.</param>
    /// <returns><c>true</c> for RSA with MD2, MD4, MD5 or SHA-1, ECDSA with SHA-1 and DSA with SHA-1.</returns>
    public static Boolean IsWeakSignatureAlgorithm(String signatureAlgorithmOid)
        => WeakSignatureAlgorithmOids.Contains(signatureAlgorithmOid);

    /// <summary>
    /// Requires a chain the caller already built with <see cref="BuildChain"/> to prove the stored or received
    /// chain's signer and intermediates remain genuinely trusted today (Check A), each uniquely so, and that the
    /// stored or received chain's own recorded root is independently genuine, not merely configured (Check B).
    /// Replaces a plain full-chain equality comparison, which would reject a genuine token whose chain now takes
    /// another path to trust, for example through a cross-signed root, while the signer and every intermediate stay
    /// the same.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     <b>Check A.</b> <paramref name="built"/> must begin, in order, with exactly <paramref name="storedOrReceived"/>'s
    ///     signer and every intermediate; what the chain reaches after that prefix is free to vary, including in
    ///     length. A passing prefix comparison alone does not prove the recorded prefix was the only candidate
    ///     <see cref="BuildChain"/> could have selected at each position, since two certificates that genuinely share
    ///     both subject name and key pair validate identically; for each recorded intermediate position, a search
    ///     over every other simple path from the signer to a trusted root (built in isolation with
    ///     <see cref="BuildIsolatedChain"/>, so an unrelated embedded certificate cannot be substituted) must find no
    ///     alternate, or the excluded position was not unique and the token is rejected even though <paramref name="built"/>
    ///     succeeded.
    ///     </para>
    ///     <para>
    ///     <b>Check B.</b> Independently of Check A, <paramref name="storedOrReceived"/>'s own final certificate must
    ///     itself be proven, in isolation, to be genuinely self-issued and the genuine cryptographic issuer of the
    ///     certificate before it, recursively to the signer. Chain building never verifies its trust anchor's own
    ///     signature, so the final certificate must also be byte-identical to a configured trusted root or carry a
    ///     self-signature that verifies under its own key; otherwise a root whose signature alone was corrupted, keeping
    ///     its subject and key, would pass. This catches a corrupted or substituted stored root that
    ///     Check A's path search alone would not: when two roots are configured and the signer is genuinely issued by
    ///     one, but the stored chain records the other as its final certificate, Check A's search simply finds the
    ///     real path through the first, while Check B fails to reproduce <paramref name="storedOrReceived"/> from its
    ///     own certificates alone.
    ///     </para>
    ///     <para>
    ///     <b>Link policy.</b> Both paths follow the policy for chain certificates (<see cref="FollowsLinkPolicy"/>):
    ///     <paramref name="built"/> because <see cref="BuildChain"/> requires it, and
    ///     <paramref name="storedOrReceived"/> because this method does.
    ///     </para>
    /// </remarks>
    /// <param name="token">The token, whose own embedded certificates can carry a bridging or cross-signing certificate.</param>
    /// <param name="signer">The signing certificate.</param>
    /// <param name="built">
    /// The chain <see cref="BuildChain"/> built from <paramref name="signer"/> with
    /// <paramref name="settings"/>.
    /// </param>
    /// <param name="storedOrReceived">The stored or received chain, from the signer to its own recorded root.</param>
    /// <param name="settings">The trust settings <paramref name="built"/> was built with.</param>
    /// <param name="maximumCandidatePaths">
    /// The most candidate paths Check A's search examines per recorded position before it fails closed; only tests
    /// lower it, to reach the bound with a handful of genuine alternates.
    /// </param>
    /// <returns><c>true</c> when both checks succeed.</returns>
    public static Boolean MatchesTrustedChain(Rfc3161TimestampToken token,
                                              X509Certificate2 signer,
                                              IReadOnlyList<Byte[]> built,
                                              X509Certificate2Collection storedOrReceived,
                                              ChainSettings settings,
                                              Int32 maximumCandidatePaths = MaximumCandidatePaths)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(built);
        ArgumentNullException.ThrowIfNull(storedOrReceived);
        ArgumentNullException.ThrowIfNull(settings);

        var stored = storedOrReceived.ToList();
        var prefixLength = stored.Count - 1;
        if (prefixLength < 1 ||
            built.Count < prefixLength ||
            !SequenceEqualBytes(built.Take(prefixLength).ToList(), stored.Take(prefixLength).Select(certificate => certificate.RawData).ToList()))
        {
            return false;
        }

        var verificationTime = token.TokenInfo.Timestamp;
        var embedded = token.AsSignedCms().Certificates.ToList();
        try
        {
            for (var position = 1; position <= stored.Count - 2; position++)
            {
                if (HasAlternatePath(signer, stored, position, embedded, settings, verificationTime, maximumCandidatePaths))
                {
                    return false;
                }
            }

            // Check B validates the stored chain as a path of its own, so the link policy applies to it as well.
            if (!IsGenuineRoot(stored[^1], settings.TrustedRoots) || !FollowsLinkPolicy(stored))
            {
                return false;
            }

            var ownPath = BuildIsolatedChain(signer, verificationTime, stored.Take(stored.Count - 1).ToList(), stored[^1], settings.RevocationMode,
                                             settings.RevocationCheckTimeout);
            return ownPath is not null && SequenceEqualBytes(ownPath, stored.Select(certificate => certificate.RawData).ToList());
        }
        finally
        {
            foreach (var certificate in embedded)
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether two names are equal after decoding: the same relative distinguished names in
    /// order, each with the same attribute types in order, and equal values. A value of type <c>PrintableString</c>,
    /// <c>UTF8String</c>, <c>IA5String</c>, <c>TeletexString</c> (read as ISO 8859-1) or <c>BMPString</c> is compared
    /// as text, ignoring the case of ASCII letters, any other value by its encoding. An issuer name that a certificate
    /// encodes with another string type or case than the issuer's subject is thereby still linked. Chain building may
    /// link more names, for example by normalizing whitespace, so names are linked at least as strictly as chain
    /// building links them, never less; the specification states the same rule.
    /// </summary>
    /// <param name="first">The first name.</param>
    /// <param name="second">The second name.</param>
    /// <returns><c>true</c> when the names are equal; <c>false</c> otherwise, also when either cannot be decoded.</returns>
    public static Boolean NamesMatch(X500DistinguishedName first, X500DistinguishedName second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        try
        {
            var firstNames = ReadName(first.RawData);
            var secondNames = ReadName(second.RawData);
            return firstNames.Count == secondNames.Count && firstNames.Zip(secondNames).All(pair => pair.First.SequenceEqual(pair.Second));
        }
        catch (Exception ex) when (ex is AsnContentException or DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    /// Requires a token to be exactly one DER value: definite, minimal lengths throughout, no constructed encoding of a
    /// string type and no constructed value nested 64 or more levels deep, also inside the signed <c>TSTInfo</c>. The
    /// CMS decoder accepts BER, which an independent verification of the stored bytes may not.
    /// </summary>
    /// <param name="token">The encoded token.</param>
    /// <exception cref="TimestampTokenValidationException">Thrown when the token is not DER.</exception>
    public static void RequireDer(ReadOnlyMemory<Byte> token)
    {
        try
        {
            var reader = new AsnReader(token, AsnEncodingRules.DER);
            RequireDerValue(reader.ReadEncodedValue());
            reader.ThrowIfNotEmpty();

            // The TSTInfo is the content of an OCTET STRING, which the walk does not descend into.
            if (Rfc3161TimestampToken.TryDecode(token, out var decoded, out _))
            {
                var content = decoded.AsSignedCms().ContentInfo.Content;
                var contentReader = new AsnReader(content, AsnEncodingRules.DER);
                RequireDerValue(contentReader.ReadEncodedValue());
                contentReader.ThrowIfNotEmpty();
            }
        }
        catch (AsnContentException ex)
        {
            throw new TimestampTokenValidationException("the token is not DER-encoded.", ex);
        }
    }

    /// <summary>
    /// Requires the token to be signed with a collision-resistant digest and the signing key to have at least 2048 bits
    /// for RSA or 256 bits for ECDSA, so a token is not weak evidence from the day it is issued (ETSI TS 119 312).
    /// The Pkcs types accept any algorithm. The signing-certificate identifier may still use SHA-1 (ESSCertID), which
    /// only names the certificate.
    /// </summary>
    /// <param name="token">The token.</param>
    /// <param name="signer">The signing certificate.</param>
    /// <exception cref="TimestampTokenValidationException">Thrown when the check fails.</exception>
    public static void ValidateAlgorithms(Rfc3161TimestampToken token, X509Certificate2 signer)
    {
        var signerInfo = token.AsSignedCms().SignerInfos[0];
        if (WeakDigestAlgorithmOids.Contains(signerInfo.DigestAlgorithm.Value!) ||
            WeakSignatureAlgorithmOids.Contains(signerInfo.SignatureAlgorithm.Value!))
        {
            throw new TimestampTokenValidationException(
                $"the token is signed with a weak algorithm (digest {signerInfo.DigestAlgorithm.Value}, signature " +
                $"{signerInfo.SignatureAlgorithm.Value}); MD5 and SHA-1 are not accepted.");
        }

        var (keySize, minimum) = GetKeySize(signer);
        if (keySize is null && minimum > 0)
        {
            throw new TimestampTokenValidationException("the signing key's size could not be determined.");
        }

        if (keySize < minimum)
        {
            throw new TimestampTokenValidationException($"the signing key has {keySize} bits, fewer than the required {minimum}.");
        }
    }

    /// <summary>
    /// Requires a <c>tsa</c> name in the token to correspond to a subject name of the signing certificate
    /// (RFC 3161, section 2.4.2); a token without one is accepted.
    /// </summary>
    /// <param name="token">The token.</param>
    /// <param name="signer">The signing certificate.</param>
    /// <exception cref="TimestampTokenValidationException">Thrown when the check fails.</exception>
    public static void ValidateAuthorityName(Rfc3161TimestampToken token, X509Certificate2 signer)
    {
        if (token.TokenInfo.GetTimestampAuthorityName() is not { } authorityName)
        {
            return;
        }

        try
        {
            if (!TimestampAuthorityName.Matches(authorityName, signer))
            {
                throw new TimestampTokenValidationException("the token's TSA name does not correspond to a subject name of the signing certificate.");
            }
        }
        catch (AsnContentException ex)
        {
            throw new TimestampTokenValidationException("the token's TSA name is malformed.", ex);
        }
    }

    /// <summary>
    /// Requires the signed content to be exactly one DER <c>TSTInfo</c> whose message imprint names its hash algorithm
    /// without parameters or with <c>NULL</c> ones, and the token to carry no signature besides the authority's (RFC
    /// 3161, section 2.4.2). The Pkcs decoder does not reject data that follows the <c>TSTInfo</c>, although the
    /// signature covers that data, its imprint check compares only the algorithm's identifier, and it requires one
    /// signer but ignores countersignatures.
    /// </summary>
    /// <param name="token">The token.</param>
    /// <exception cref="TimestampTokenValidationException">Thrown when the check fails.</exception>
    public static void ValidateContent(Rfc3161TimestampToken token)
    {
        var signedCms = token.AsSignedCms();
        var content = signedCms.ContentInfo.Content;
        if (!Rfc3161TimestampTokenInfo.TryDecode(content, out _, out var bytesConsumed) || bytesConsumed != content.Length)
        {
            throw new TimestampTokenValidationException("the token's signed content is not exactly one TSTInfo.");
        }

        if (!HasImprintAlgorithmWithoutParameters(content))
        {
            throw new TimestampTokenValidationException("the token's message imprint names its hash algorithm with parameters other than NULL.");
        }

        // A countersignature attribute counts whatever values it holds, as an independent verifier sees it.
        if (signedCms.SignerInfos[0].UnsignedAttributes.Cast<CryptographicAttributeObject>().Any(attribute => attribute.Oid.Value == CounterSignatureOid))
        {
            throw new TimestampTokenValidationException("the token carries a countersignature besides the authority's signature.");
        }
    }

    /// <summary>
    /// Requires the token to be issued under the required policy (RFC 3161, section 2.2). The Pkcs types do not
    /// compare the token's policy with the requested one.
    /// </summary>
    /// <param name="token">The token.</param>
    /// <param name="policyId">The policy the token must be issued under, or <c>null</c> to accept any.</param>
    /// <exception cref="TimestampTokenValidationException">Thrown when the check fails.</exception>
    public static void ValidatePolicy(Rfc3161TimestampToken token, Oid? policyId)
    {
        if (policyId is not null && token.TokenInfo.PolicyId.Value != policyId.Value)
        {
            throw new TimestampTokenValidationException(
                $"the token is issued under policy {token.TokenInfo.PolicyId.Value}, not the required policy {policyId.Value}.");
        }
    }

    /// <summary>
    /// Runs the checks that need no trust settings on a token an authority returned, before anchoring stores it, so a
    /// custom authority cannot complete an anchor with a malformed token or chain: it is one DER-encoded RFC 3161 token
    /// whose imprint is the SHA-256 digest and whose signature verifies with the returned chain; the chain starts with
    /// the signing certificate, names each next certificate's subject as its issuer and ends with a self-issued root,
    /// comparing names as <see cref="NamesMatch"/> does;
    /// its time is the returned time to the millisecond, as stored; and its content, signer and algorithms pass the
    /// checks verification applies. When the authority's trust settings for verification are known, the chain must
    /// also be the one built to a trusted root with them and the token issued under their policy, so a token that
    /// verification would reject never completes an anchor; otherwise trust and policy are checked at verification.
    /// </summary>
    /// <param name="received">The token as the authority returned it.</param>
    /// <param name="digest">The SHA-256 digest the token must cover.</param>
    /// <param name="trust">The authority's trust settings for verification, or <c>null</c> when none are configured.</param>
    /// <exception cref="TimestampTokenValidationException">Thrown when the token fails a check.</exception>
    public static void ValidateReceived(TimestampToken received, ReadOnlySpan<Byte> digest, TimestampAuthorityTrust? trust = null)
    {
        ArgumentNullException.ThrowIfNull(received);
        if (!Rfc3161TimestampToken.TryDecode(received.Token, out var token, out var bytesConsumed) || bytesConsumed != received.Token.Length)
        {
            throw new TimestampTokenValidationException("the token is not a single RFC 3161 token.");
        }

        var chain = new X509Certificate2Collection();
        try
        {
            foreach (var certificate in received.CertificateChain)
            {
                chain.Add(X509CertificateLoader.LoadCertificate(certificate));
            }

            if (chain.Count == 0)
            {
                throw new TimestampTokenValidationException("the token comes without its certificate chain.");
            }

            if (!token.VerifySignatureForHash(digest, HashAlgorithmName.SHA256, out var signer, chain))
            {
                throw new TimestampTokenValidationException(
                    "the token's imprint does not match the digest, or its signature or signing-certificate attribute is invalid.");
            }

            using (signer)
            {
                if (!signer.RawData.AsSpan().SequenceEqual(received.CertificateChain[0]))
                {
                    throw new TimestampTokenValidationException("the token's certificate chain does not start with its signing certificate.");
                }

                for (var index = 0; index < chain.Count; index++)
                {
                    var issuer = index + 1 < chain.Count ? chain[index + 1] : chain[index];
                    if (!NamesMatch(chain[index].IssuerName, issuer.SubjectName))
                    {
                        throw new TimestampTokenValidationException(
                            "the token's certificate chain does not name each next certificate as issuer and end with a self-issued root.");
                    }
                }

                // BSON dates keep milliseconds, so verification compares the times to the millisecond as well.
                if (TruncateToMilliseconds(token.TokenInfo.Timestamp) != TruncateToMilliseconds(received.TimestampUtc))
                {
                    throw new TimestampTokenValidationException("the token's time differs from the time returned with it.");
                }

                ValidateContent(token);
                RequireDer(received.Token);
                ValidateSigner(signer);
                ValidateAlgorithms(token, signer);
                ValidateAuthorityName(token, signer);
                if (trust is not null)
                {
                    ValidatePolicy(token, trust.PolicyId is { } policyId ? new Oid(policyId) : null);
                    var settings = new ChainSettings(trust.TrustedRoots, X509RevocationMode.NoCheck, TimeSpan.Zero, chain);
                    var built = BuildChain(token, signer, settings);
                    if (!MatchesTrustedChain(token, signer, built.Certificates, chain, settings))
                    {
                        throw new TimestampTokenValidationException("the token's certificate chain differs from the chain built to a trusted root.");
                    }
                }
            }
        }
        catch (CryptographicException ex)
        {
            throw new TimestampTokenValidationException("a certificate of the token's chain is malformed.", ex);
        }
        finally
        {
            foreach (var certificate in chain)
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// Requires the signing certificate to be reserved for timestamping by a critical extended key usage extension
    /// (RFC 3161, section 2.3) and, when it carries a key usage extension, to permit digitalSignature or
    /// nonRepudiation and nothing else, the rule OpenSSL applies, so an independent verification agrees. Both extensions
    /// are decoded on first access, so an undecodable one fails the check here. A certificate must not carry an
    /// extension more than once (RFC 5280, section 4.2); the extension accessors would read only one instance.
    /// </summary>
    /// <param name="signer">The signing certificate.</param>
    /// <exception cref="TimestampTokenValidationException">Thrown when the check fails.</exception>
    public static void ValidateSigner(X509Certificate2 signer)
    {
        var duplicate = signer.Extensions.GroupBy(extension => extension.Oid?.Value)
                              .FirstOrDefault(extensions => extensions.Count() > 1);
        if (duplicate is not null)
        {
            throw new TimestampTokenValidationException($"the signing certificate carries the extension {duplicate.Key} more than once.");
        }

        List<String?> purposes;
        X509KeyUsageFlags? keyUsages;
        var purposeExtension = signer.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        try
        {
            purposes = purposeExtension?.EnhancedKeyUsages.Cast<Oid>().Select(purpose => purpose.Value).ToList() ?? [];
            keyUsages = signer.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault()?.KeyUsages;
        }
        catch (CryptographicException ex)
        {
            throw new TimestampTokenValidationException("the signing certificate's usage extensions are malformed.", ex);
        }

        if (purposes.Count == 0 || purposes.Any(purpose => purpose != TimeStampingPurposeOid))
        {
            throw new TimestampTokenValidationException("the signing certificate's extended key usage must contain only id-kp-timeStamping.");
        }

        if (purposeExtension is { Critical: false })
        {
            throw new TimestampTokenValidationException("the signing certificate's extended key usage extension must be critical.");
        }

        const X509KeyUsageFlags signatureUsages = X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation;
        if (keyUsages is { } usages && (usages & signatureUsages) == 0)
        {
            throw new TimestampTokenValidationException("the signing certificate's key usage permits neither digitalSignature nor nonRepudiation.");
        }

        if (keyUsages is { } allUsages && (allUsages & ~signatureUsages) != 0)
        {
            throw new TimestampTokenValidationException("the signing certificate's key usage permits more than digitalSignature and nonRepudiation.");
        }
    }

    /// <summary>
    /// Runs every check of a decoded token whose signature, imprint and signing-certificate attribute were verified:
    /// its content, policy, signing certificate, algorithms and TSA name.
    /// </summary>
    /// <param name="token">The token.</param>
    /// <param name="signer">The signing certificate.</param>
    /// <param name="policyId">The policy the token must be issued under, or <c>null</c> to accept any.</param>
    /// <exception cref="TimestampTokenValidationException">Thrown when a check fails.</exception>
    public static void ValidateToken(Rfc3161TimestampToken token, X509Certificate2 signer, Oid? policyId)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(signer);
        ValidateContent(token);
        ValidatePolicy(token, policyId);
        ValidateSigner(signer);
        ValidateAlgorithms(token, signer);
        ValidateAuthorityName(token, signer);
    }

    /// <summary>
    /// Sets the chain policy fields <see cref="BuildChain"/> and <see cref="BuildIsolatedChain"/> share, so the two
    /// cannot drift apart: no certificate download, the required revocation settings, the timestamping application
    /// policy and the verification time.
    /// </summary>
    private static void ConfigureChainPolicy(X509ChainPolicy policy, DateTimeOffset verificationTime, X509RevocationMode revocationMode, TimeSpan revocationCheckTimeout)
    {
        // Every call site supplies the full certificate set a legitimate chain needs through ExtraStore, so a chain
        // never needs a download; an incomplete chain must fail instead of letting stored or received data make the
        // process fetch a certificate from an AIA location it names.
        policy.DisableCertificateDownloads = true;
        policy.RevocationMode = revocationMode;
        policy.UrlRetrievalTimeout = revocationCheckTimeout;
        policy.ApplicationPolicy.Add(new Oid(TimeStampingPurposeOid));
        policy.VerificationTime = verificationTime.UtcDateTime;
    }

    /// <summary>
    /// Enumerates every simple (non-repeating) path from <paramref name="start"/> to a member of
    /// <paramref name="trustedRoots"/>, following only edges of direct cryptographic issuer adjacency
    /// (<see cref="DirectSignatureVerification.IsDirectIssuer"/>) through <paramref name="pool"/>. A trusted root is
    /// never recursed into further, so it is always a path's terminus.
    /// </summary>
    /// <remarks>
    /// The token's embedded certificates are not covered by its signature, so <paramref name="pool"/> can carry any
    /// number of counterfeit certificates, for example a group of same-name, same-key certificates that all issue one
    /// another, whose simple paths grow factorially. Only certificates that can reach a trusted root at all are
    /// therefore searched: a backward search from the trusted roots finds them, and the counterfeits never join it,
    /// since issuing into a genuine chain takes a key their author does not hold. Each adjacency test is computed once,
    /// and the search stops, marking <paramref name="budget"/> exhausted, after <see cref="MaximumSearchSteps"/> tests.
    /// </remarks>
    private static IEnumerable<List<X509Certificate2>> EnumerateSimplePaths(X509Certificate2 start,
                                                                            IReadOnlyList<X509Certificate2> pool,
                                                                            X509Certificate2Collection trustedRoots,
                                                                            PathSearchBudget budget)
    {
        var trusted = trustedRoots.Select(root => Convert.ToHexString(root.RawData)).ToHashSet();
        List<X509Certificate2> nodes = [start, .. pool.Where(candidate => !candidate.RawData.AsSpan().SequenceEqual(start.RawData))];
        var isTrusted = nodes.Select(node => trusted.Contains(Convert.ToHexString(node.RawData))).ToArray();
        isTrusted[0] = false;
        var adjacency = new Dictionary<(Int32 Certificate, Int32 Issuer), Boolean>();

        var reachesTrust = (Boolean[])isTrusted.Clone();
        var pending = new Queue<Int32>(Enumerable.Range(1, nodes.Count - 1).Where(index => isTrusted[index]));
        while (pending.TryDequeue(out var issuer))
        {
            for (var index = 1; index < nodes.Count; index++)
            {
                if (!reachesTrust[index] && IsIssuer(index, issuer))
                {
                    reachesTrust[index] = true;
                    pending.Enqueue(index);
                }
            }
        }

        var path = new List<X509Certificate2>
        {
            start
        };
        var visited = new Boolean[nodes.Count];
        visited[0] = true;
        foreach (var result in Walk(0))
        {
            yield return result;
        }

        yield break;

        Boolean IsIssuer(Int32 certificate, Int32 issuer)
        {
            if (!adjacency.TryGetValue((certificate, issuer), out var isIssuer))
            {
                isIssuer = DirectSignatureVerification.IsDirectIssuer(nodes[certificate], nodes[issuer]);
                adjacency[(certificate, issuer)] = isIssuer;
            }

            return isIssuer;
        }

        IEnumerable<List<X509Certificate2>> Walk(Int32 current)
        {
            for (var candidate = 1; candidate < nodes.Count; candidate++)
            {
                if (budget.IsExhausted)
                {
                    yield break;
                }

                if (visited[candidate] || !reachesTrust[candidate])
                {
                    continue;
                }

                if (++budget.Steps > MaximumSearchSteps)
                {
                    budget.IsExhausted = true;
                    yield break;
                }

                if (!IsIssuer(current, candidate))
                {
                    continue;
                }

                path.Add(nodes[candidate]);
                if (isTrusted[candidate])
                {
                    yield return [.. path];
                }
                else
                {
                    visited[candidate] = true;
                    foreach (var result in Walk(candidate))
                    {
                        yield return result;
                    }

                    visited[candidate] = false;
                }

                path.RemoveAt(path.Count - 1);
            }
        }
    }

    /// <summary>
    /// Finds the first certificate of a path that the next one does not directly issue under the link policy
    /// (<see cref="FollowsLinkPolicy"/>), or <c>null</c> when every link follows it.
    /// </summary>
    private static X509Certificate2? FindLinkOutsidePolicy(IReadOnlyList<X509Certificate2> path)
    {
        for (var index = 0; index + 1 < path.Count; index++)
        {
            if (!DirectSignatureVerification.IsDirectIssuer(path[index], path[index + 1]))
            {
                return path[index];
            }
        }

        return null;
    }

    /// <summary>
    /// Gets the CRLs a certificate's distribution points name, with their HTTP locations and, unless a point names
    /// another CRL issuer, the issuer they must come from. Points without an HTTP location are skipped, but a
    /// certificate that names distribution points must yield at least one CRL that covers all revocation reasons
    /// (RFC 5280, section 4.2.1.13); points limited to some reasons are captured beside it.
    /// </summary>
    private static IReadOnlyList<CrlSource> GetCrlSources(X509Certificate2 certificate)
    {
        var points = CrlDistributionPoints.GetHttpDistributionPoints(certificate);
        if (!points.Any(point => point.CoversAllReasons) && CrlDistributionPoints.NamesDistributionPoints(certificate))
        {
            throw new TimestampTokenValidationException(
                $"the certificate '{certificate.Subject}' names CRL distribution points, but none with an HTTP or HTTPS location " +
                "covers all revocation reasons.");
        }

        var fromCaCertificate = certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault() is { CertificateAuthority: true };
        return points.Select(point => new CrlSource(point.Locations,
                                                    point.NamesCrlIssuer ? null : certificate.IssuerName.RawData,
                                                    fromCaCertificate,
                                                    !fromCaCertificate))
                     .ToList();
    }

    /// <summary>
    /// Searches for a simple path from the signer to a trusted root that excludes the recorded certificate at a
    /// position, proving by direct cryptographic issuer adjacency alone (never a chain-validation call, so no
    /// constraint propagated along a complete path is missed) that the position was not the only way the chain could
    /// reach trust. The search fails closed: once it has examined more than <paramref name="maximumCandidatePaths"/>
    /// candidate paths, or <see cref="EnumerateSimplePaths"/> exhausted its budget, the position counts as not unique.
    /// </summary>
    /// <returns>
    /// <c>true</c> when an alternate path exists and fully validates in isolation, or when the search exceeded its
    /// bounds.
    /// </returns>
    private static Boolean HasAlternatePath(X509Certificate2 signer,
                                            IReadOnlyList<X509Certificate2> stored,
                                            Int32 excludedPosition,
                                            IReadOnlyList<X509Certificate2> embedded,
                                            ChainSettings settings,
                                            DateTimeOffset verificationTime,
                                            Int32 maximumCandidatePaths)
    {
        var excluded = stored[excludedPosition].RawData;
        var pool = embedded.Concat(settings.ExtraCertificates)
                           .Concat(settings.TrustedRoots)
                           .Where(candidate => !candidate.RawData.AsSpan().SequenceEqual(excluded))
                           .DistinctBy(candidate => Convert.ToHexString(candidate.RawData))
                           .ToList();

        var budget = new PathSearchBudget();
        var examined = 0;
        foreach (var path in EnumerateSimplePaths(signer, pool, settings.TrustedRoots, budget))
        {
            if (++examined > maximumCandidatePaths)
            {
                return true;
            }

            var candidates = path.Take(path.Count - 1).ToList();
            var built = BuildIsolatedChain(signer, verificationTime, candidates, path[^1], settings.RevocationMode, settings.RevocationCheckTimeout);
            if (built is not null && SequenceEqualBytes(built, path.Select(certificate => certificate.RawData).ToList()))
            {
                return true;
            }
        }

        return budget.IsExhausted;
    }

    /// <summary>
    /// Gets a value indicating whether the hash algorithm of a <c>TSTInfo</c>'s message imprint has no parameters or
    /// <c>NULL</c> ones: <c>TSTInfo ::= SEQUENCE { version, policy, messageImprint SEQUENCE { hashAlgorithm, ... }, ... }</c>.
    /// </summary>
    private static Boolean HasImprintAlgorithmWithoutParameters(ReadOnlyMemory<Byte> tstInfo)
    {
        try
        {
            var info = new AsnReader(tstInfo, AsnEncodingRules.DER).ReadSequence();
            info.ReadEncodedValue();
            info.ReadEncodedValue();
            var algorithm = info.ReadSequence().ReadSequence();
            algorithm.ReadObjectIdentifier();
            if (!algorithm.HasData)
            {
                return true;
            }

            algorithm.ReadNull();
            return !algorithm.HasData;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Gets a value indicating whether a stored chain's final certificate is a genuine root in its own right:
    /// byte-identical to a configured trusted root, or carrying a self-signature that verifies under its own key.
    /// Chain building never verifies its trust anchor's own signature, so without this a root whose signature alone was
    /// corrupted, keeping its subject and key, would still anchor Check B. A configured root is accepted as configured,
    /// so a trusted root whose self-signature uses a digest <see cref="DirectSignatureVerification"/> rejects, such as
    /// SHA-1, keeps working.
    /// </summary>
    private static Boolean IsGenuineRoot(X509Certificate2 root, X509Certificate2Collection trustedRoots)
        => trustedRoots.Any(trusted => trusted.RawData.AsSpan().SequenceEqual(root.RawData)) ||
           DirectSignatureVerification.IsDirectIssuer(root, root);

    /// <summary>
    /// Gets the encoding a name's attribute value of a string type is decoded with, or <c>null</c> for other types.
    /// </summary>
    private static Encoding? NameStringEncoding(UniversalTagNumber type)
        => type switch
        {
            UniversalTagNumber.UTF8String => StrictUtf8,
            UniversalTagNumber.PrintableString or UniversalTagNumber.IA5String => StrictAscii,
            UniversalTagNumber.TeletexString => Encoding.Latin1,
            UniversalTagNumber.BMPString => StrictBigEndianUnicode,
            _ => null
        };

    /// <summary>
    /// Reads a name's relative distinguished names, each as its attribute types with their comparable values: text
    /// with lower-cased ASCII letters, prefixed with <c>T</c>, or the hexadecimal encoding, prefixed with <c>E</c>.
    /// </summary>
    private static List<List<(String Type, String Value)>> ReadName(Byte[] encoded)
    {
        var reader = new AsnReader(encoded, AsnEncodingRules.DER);
        var name = reader.ReadSequence();
        reader.ThrowIfNotEmpty();
        var relativeNames = new List<List<(String Type, String Value)>>();
        while (name.HasData)
        {
            var set = name.ReadSetOf(true);
            var attributes = new List<(String Type, String Value)>();
            while (set.HasData)
            {
                var attribute = set.ReadSequence();
                var type = attribute.ReadObjectIdentifier();
                var tag = attribute.PeekTag();
                var encoding = tag.TagClass == TagClass.Universal && !tag.IsConstructed ? NameStringEncoding((UniversalTagNumber)tag.TagValue) : null;
                String value;
                if (encoding is not null && attribute.TryReadPrimitiveCharacterStringBytes(tag, out var contents))
                {
                    var text = String.Concat(encoding.GetString(contents.Span)
                                                     .Select(character => Char.IsAsciiLetterUpper(character) ? Char.ToLowerInvariant(character) : character));
                    value = $"T{text}";
                }
                else
                {
                    value = $"E{Convert.ToHexString(attribute.ReadEncodedValue().Span)}";
                }

                attribute.ThrowIfNotEmpty();
                attributes.Add((type, value));
            }

            relativeNames.Add(attributes);
        }

        return relativeNames;
    }

    /// <summary>
    /// Checks one encoded DER value and, for a constructed one, each of its children. Universal string and bit string
    /// types must be primitive in DER.
    /// </summary>
    private static void RequireDerValue(ReadOnlyMemory<Byte> encoded, Int32 depth = 0)
    {
        var tag = Asn1Tag.Decode(encoded.Span, out _);
        if (!tag.IsConstructed)
        {
            return;
        }

        // Unsigned attributes are not covered by the signature, so deep nesting there must not cost the verifiers.
        if (depth >= MaximumDerDepth)
        {
            throw new AsnContentException($"DER values are nested deeper than {MaximumDerDepth} levels.");
        }

        if (tag.TagClass == TagClass.Universal && tag.TagValue is not ((Int32)UniversalTagNumber.Sequence or (Int32)UniversalTagNumber.Set))
        {
            throw new AsnContentException("A universal primitive type is encoded as constructed.");
        }

        AsnDecoder.ReadEncodedValue(encoded.Span, AsnEncodingRules.DER, out var contentOffset, out var contentLength, out _);
        var children = new AsnReader(encoded.Slice(contentOffset, contentLength), AsnEncodingRules.DER);
        while (children.HasData)
        {
            RequireDerValue(children.ReadEncodedValue(), depth + 1);
        }
    }

    /// <summary>
    /// Compares two lists of byte arrays for sequence equality by value, since
    /// <see cref="Enumerable.SequenceEqual{T}(IEnumerable{T},IEnumerable{T})"/>
    /// on <see cref="Byte"/> arrays compares references.
    /// </summary>
    private static Boolean SequenceEqualBytes(IReadOnlyList<Byte[]> first, IReadOnlyList<Byte[]> second)
        => first.Count == second.Count && first.Zip(second).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second));

    private static DateTimeOffset TruncateToMilliseconds(DateTimeOffset time)
        => new(time.UtcTicks - (time.UtcTicks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);

    /// <summary>
    /// Loads a stored chain's non-root certificates and computes a result from them, wrapping loading and extension
    /// decoding failures the same way for every caller.
    /// </summary>
    private static T WithLoadedNonRootCertificates<T>(IReadOnlyList<Byte[]> certificateChain, Func<IReadOnlyList<X509Certificate2>, T> compute)
    {
        ArgumentNullException.ThrowIfNull(certificateChain);
        var certificates = new List<X509Certificate2>();
        try
        {
            foreach (var certificate in certificateChain.Take(certificateChain.Count - 1))
            {
                certificates.Add(X509CertificateLoader.LoadCertificate(certificate));
            }

            return compute.Invoke(certificates);
        }
        catch (CryptographicException ex)
        {
            throw new TimestampTokenValidationException("a certificate of the stored chain is malformed.", ex);
        }
        catch (AsnContentException ex)
        {
            throw new TimestampTokenValidationException("a certificate of the stored chain has a malformed CRL distribution point.", ex);
        }
        finally
        {
            foreach (var certificate in certificates)
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// The shared step count of one <see cref="EnumerateSimplePaths"/> search, and whether it ran out.
    /// </summary>
    private sealed class PathSearchBudget
    {
        public Boolean IsExhausted { get; set; }

        public Int32 Steps { get; set; }
    }
}
