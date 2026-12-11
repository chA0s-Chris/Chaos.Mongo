// Copyright (c) 2025 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace Chaos.Mongo.EventStore.Integrity;

using Chaos.Mongo.EventStore.Errors;
using System.Security.Cryptography;

/// <summary>
/// Obtains RFC 3161 timestamp tokens for digests.
/// </summary>
/// <remarks>
/// Implementations for APIs other than RFC 3161 over HTTP still return an RFC 3161 token, so every token can be
/// verified the same way.
/// </remarks>
public interface ITimestampAuthority
{
    /// <summary>
    /// Gets the name that identifies the authority in stored anchors.
    /// </summary>
    String Name { get; }

    /// <summary>
    /// Obtains the CRLs of every distribution point a stored certificate chain's non-root certificates name, each
    /// issued no earlier than a given time, to confirm the chain's revocation status after a token's time.
    /// </summary>
    /// <param name="certificateChain">The DER-encoded certificates from the signing certificate to the root.</param>
    /// <param name="issuedNotBeforeUtc">
    /// The time the CRLs must be issued at or after. Its <see cref="DateTime.Kind"/> must be
    /// <see cref="DateTimeKind.Utc"/>.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <remarks>
    /// Return one CRL for each distribution point with an HTTP or HTTPS location that the chain's non-root certificates
    /// name, in any order. A CRL confirms a point only when it comes from the point's issuer, is complete for the point
    /// (no delta CRL, no partition by reason or by another point) and its signature verifies against the issuer's
    /// certificate in the chain; otherwise confirmation fails and is retried.
    /// </remarks>
    /// <returns>
    /// The CRLs, an empty list when the chain names no distribution points, or the information that a point's CRL
    /// was issued too early.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown by a built-in implementation when <paramref name="issuedNotBeforeUtc"/>'s
    /// <see cref="DateTime.Kind"/> is not <see cref="DateTimeKind.Utc"/>.
    /// </exception>
    /// <exception cref="TimestampAuthorityException">Thrown when a CRL could not be obtained.</exception>
    Task<RevocationLists> GetRevocationListsAsync(IReadOnlyList<Byte[]> certificateChain,
                                                  DateTime issuedNotBeforeUtc,
                                                  CancellationToken cancellationToken);

    /// <summary>
    /// Obtains and validates a timestamp token for a digest.
    /// </summary>
    /// <param name="digest">The digest to timestamp.</param>
    /// <param name="algorithm">The hash algorithm of the digest; only SHA-256 is accepted.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The validated token with the evidence captured at stamping time.</returns>
    /// <remarks>
    /// Anchoring checks every returned token before storing it: it must be one DER-encoded RFC 3161 token over the
    /// digest whose signature verifies with the returned chain, which starts with the signing certificate, names each
    /// next certificate's subject as its issuer and ends with a self-issued root; its time must equal
    /// <see cref="TimestampToken.TimestampUtc"/> to the millisecond, and its signer and algorithms must meet the
    /// verification rules. Names are compared after decoding, so an issuer name in another string type or ASCII case
    /// than the issuer's subject still links. A token
    /// that fails counts as a failed request. When trust settings for the authority's name are configured for
    /// verification, the returned chain must also satisfy the chain-validation rules described on
    /// <see cref="TimestampAuthorityTrust.TrustedRoots"/> (recorded signer/intermediate prefix, per-position
    /// intermediate uniqueness, and isolated validation of the recorded chain and root) against those roots, and the
    /// token must be issued under their policy; otherwise trust and policy are checked at verification only.
    /// </remarks>
    /// <exception cref="ArgumentException">Thrown when the algorithm is not SHA-256 or the digest has the wrong length.</exception>
    /// <exception cref="TimestampAuthorityException">Thrown when no valid token could be obtained.</exception>
    Task<TimestampToken> TimestampAsync(ReadOnlyMemory<Byte> digest, HashAlgorithmName algorithm, CancellationToken cancellationToken);
}
