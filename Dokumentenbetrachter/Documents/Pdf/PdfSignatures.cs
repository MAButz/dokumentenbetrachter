using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Dokumentenbetrachter.Documents.Pdf;

/// <summary>A signature as PDFium hands it out, before anything is checked.</summary>
internal sealed record RawSignature(byte[] Contents, int[] ByteRange, string SubFilter, string? Reason, string? Time);

/// <summary>
/// Validates the digital signatures of a PDF with the cryptography of .NET: the signature
/// container (CMS / PKCS#7 or an RFC 3161 timestamp) is checked against the signed bytes of
/// the file, the signer's certificate against the certificate store of the operating system.
/// </summary>
internal static class PdfSignatures
{
    private const string SigningTimeOid = "1.2.840.113549.1.9.5";
    private const string SignatureTimestampOid = "1.2.840.113549.1.9.16.2.14";

    public static SignatureInfo Validate(RawSignature raw, byte[] file, bool encrypted)
    {
        var info = new SignatureInfo
        {
            Reason = NullIfEmpty(raw.Reason),
            SignedAt = PdfDocument.ParsePdfDate(raw.Time),
        };
        try
        {
            // The signature covers the file except for a gap, and the gap must hold nothing but
            // the signature itself (the hex string "<…>") – otherwise content could hide in it.
            var range = raw.ByteRange;
            if (range.Length != 4 || range[0] != 0 || range[1] <= 0 || range[2] <= range[1] || range[3] < 0
                || (long)range[2] + range[3] > file.Length
                || file[range[1]] != (byte)'<' || file[range[2] - 1] != (byte)'>')
                return info with { IsIntact = false };

            var signed = new byte[range[1] + range[3]];
            file.AsSpan(0, range[1]).CopyTo(signed);
            file.AsSpan(range[2], range[3]).CopyTo(signed.AsSpan(range[1]));
            info = info with { CoversWholeDocument = (long)range[2] + range[3] == file.Length };
            if (!encrypted) info = info with { Location = FindLocation(file, range[1], range[2]) };

            return raw.SubFilter switch
            {
                "ETSI.RFC3161" => ValidateTimestamp(info, raw.Contents, signed),
                "adbe.x509.rsa_sha1" => info with { Error = "Dieses ältere Signaturformat (adbe.x509.rsa_sha1) wird nicht unterstützt." },
                _ => ValidateCms(info, raw.Contents, signed, digestInside: raw.SubFilter == "adbe.pkcs7.sha1"),
            };
        }
        catch (Exception ex)
        {
            // Unknown signature format, damaged signature data …
            return info with { IsIntact = null, Error = ex.Message };
        }
    }

    private static SignatureInfo ValidateCms(SignatureInfo info, byte[] contents, byte[] signed, bool digestInside)
    {
        // Detached: the container signs the file bytes. The old "sha1" flavour instead carries
        // a SHA-1 digest of them as its own content.
        var cms = digestInside ? new SignedCms() : new SignedCms(new ContentInfo(signed), detached: true);
        cms.Decode(TrimPadding(contents));
        if (cms.SignerInfos.Count != 1)
            return info with { Error = "Die Signatur enthält nicht genau einen Unterzeichner." };
        var signer = cms.SignerInfos[0];

        bool intact;
        try
        {
            signer.CheckSignature(verifySignatureOnly: true);
            intact = !digestInside || SHA1.HashData(signed).AsSpan().SequenceEqual(cms.ContentInfo.Content);
        }
        catch (CryptographicException)
        {
            intact = false;
        }

        // When: a timestamp from a timestamp authority if there is a valid one, else what the signer claims.
        var signedAt = info.SignedAt;
        foreach (var attribute in signer.SignedAttributes)
            if (attribute.Oid.Value == SigningTimeOid && attribute.Values.Count > 0)
                signedAt = new DateTimeOffset(new Pkcs9SigningTime(attribute.Values[0].RawData).SigningTime.ToUniversalTime(), TimeSpan.Zero);
        var trustedTime = false;
        foreach (var attribute in signer.UnsignedAttributes)
        {
            if (attribute.Oid.Value != SignatureTimestampOid || attribute.Values.Count == 0) continue;
            if (Rfc3161TimestampToken.TryDecode(attribute.Values[0].RawData, out var token, out _)
                && token.VerifySignatureForSignerInfo(signer, out _, cms.Certificates))
            {
                signedAt = token.TokenInfo.Timestamp;
                trustedTime = true;
            }
        }

        info = info with
        {
            IsIntact = intact,
            SignedAt = signedAt,
            HasTrustedTime = trustedTime,
            Algorithm = Describe(signer.DigestAlgorithm, signer.Certificate),
        };
        return signer.Certificate is { } certificate
            ? WithCertificate(info, certificate, cms.Certificates)
            : info with { CertificateProblem = "Die Signatur enthält kein Zertifikat." };
    }

    /// <summary>A document timestamp: a timestamp authority vouches that the file existed at that time.</summary>
    private static SignatureInfo ValidateTimestamp(SignatureInfo info, byte[] contents, byte[] signed)
    {
        if (!Rfc3161TimestampToken.TryDecode(contents, out var token, out _))
            return info with { IsDocumentTimestamp = true, Error = "Der Zeitstempel ist nicht lesbar." };

        var intact = token.VerifySignatureForData(signed, out var certificate);
        info = info with
        {
            IsDocumentTimestamp = true,
            IsIntact = intact,
            SignedAt = token.TokenInfo.Timestamp,
            HasTrustedTime = intact,
            Algorithm = Describe(token.TokenInfo.HashAlgorithmId, certificate),
        };
        return certificate is not null
            ? WithCertificate(info, certificate, token.AsSignedCms().Certificates)
            : info with { CertificateProblem = "Der Zeitstempel enthält kein Zertifikat." };
    }

    private static SignatureInfo WithCertificate(SignatureInfo info, X509Certificate2 certificate, X509Certificate2Collection others)
    {
        var (trusted, problem) = CheckTrust(certificate, others, info.SignedAt);
        return info with
        {
            SignerName = NullIfEmpty(certificate.GetNameInfo(X509NameType.SimpleName, false)),
            Issuer = NullIfEmpty(certificate.GetNameInfo(X509NameType.SimpleName, true)),
            CertificateValidFrom = certificate.NotBefore,
            CertificateValidTo = certificate.NotAfter,
            IsCertificateTrusted = trusted,
            CertificateProblem = problem,
        };
    }

    /// <summary>
    /// Builds the certificate chain up to a root the operating system trusts, as of the signing
    /// time. Nothing is fetched from the network: no missing certificates, no revocation lists.
    /// </summary>
    private static (bool Trusted, string? Problem) CheckTrust(X509Certificate2 certificate, X509Certificate2Collection embedded, DateTimeOffset? signedAt)
    {
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            if (signedAt is { } time) chain.ChainPolicy.VerificationTime = time.LocalDateTime;
            chain.ChainPolicy.ExtraStore.AddRange(embedded);

            if (chain.Build(certificate)) return (true, null);

            var flags = X509ChainStatusFlags.NoError;
            foreach (var status in chain.ChainStatus) flags |= status.Status;

            if (flags.HasFlag(X509ChainStatusFlags.Revoked))
                return (false, "Das Zertifikat wurde gesperrt.");
            if (flags.HasFlag(X509ChainStatusFlags.NotTimeValid))
                return (false, signedAt is null
                    ? "Das Zertifikat ist abgelaufen oder noch nicht gültig."
                    : "Das Zertifikat war zum Zeitpunkt der Signatur nicht gültig.");
            // Platforms report an unknown self-signed certificate differently (untrusted root or incomplete chain).
            if ((flags & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0
                && certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData))
                return (false, "Selbst signiertes Zertifikat – niemand bestätigt, wer unterzeichnet hat.");
            if (flags.HasFlag(X509ChainStatusFlags.UntrustedRoot))
                return (false, "Der Aussteller des Zertifikats ist diesem Gerät nicht als vertrauenswürdig bekannt.");
            if (flags.HasFlag(X509ChainStatusFlags.PartialChain))
                return (false, "Der Aussteller des Zertifikats ist diesem Gerät nicht bekannt.");
            return (false, $"Das Zertifikat wurde nicht anerkannt ({flags}).");
        }
        catch (Exception ex)
        {
            return (false, $"Das Zertifikat konnte nicht geprüft werden: {ex.Message}");
        }
    }

    /// <summary>
    /// The signature sits in a placeholder that is larger than needed and filled up with
    /// zeros; this cuts it down to the one encoded value at its start.
    /// </summary>
    private static byte[] TrimPadding(byte[] contents)
    {
        AsnDecoder.ReadEncodedValue(contents, AsnEncodingRules.BER, out _, out _, out var consumed);
        return consumed == contents.Length ? contents : contents[..consumed];
    }

    private static string? Describe(Oid digest, X509Certificate2? certificate)
    {
        var hash = (digest.FriendlyName ?? digest.Value)?.ToUpperInvariant();
        var key = certificate?.PublicKey.Oid.FriendlyName;
        return hash is null ? key : key is null ? hash : $"{hash} mit {key}";
    }

    /// <summary>
    /// PDFium does not hand out where a document was signed, so the entry is read from the
    /// signature dictionary directly: it is the text around the gap of the byte range.
    /// </summary>
    private static string? FindLocation(byte[] file, int gapStart, int gapEnd)
    {
        const int Window = 4096;
        var before = file.AsSpan(Math.Max(0, gapStart - Window), gapStart - Math.Max(0, gapStart - Window));
        var objectStart = before.LastIndexOf(" obj"u8);
        if (objectStart >= 0) before = before[objectStart..];
        var after = file.AsSpan(gapEnd, Math.Min(Window, file.Length - gapEnd));
        var objectEnd = after.IndexOf("endobj"u8);
        if (objectEnd >= 0) after = after[..objectEnd];

        return ReadString(before, "/Location"u8) ?? ReadString(after, "/Location"u8);
    }

    private static string? ReadString(ReadOnlySpan<byte> dictionary, ReadOnlySpan<byte> key)
    {
        var at = dictionary.IndexOf(key);
        if (at < 0) return null;
        var rest = dictionary[(at + key.Length)..].TrimStart(" \r\n\t"u8);
        if (rest.IsEmpty) return null;

        var bytes = new List<byte>();
        if (rest[0] == (byte)'(')
        {
            var depth = 0;
            for (var i = 1; i < rest.Length; i++)
            {
                var c = rest[i];
                if (c == (byte)'\\' && i + 1 < rest.Length)
                {
                    c = rest[++i];
                    if (c is >= (byte)'0' and <= (byte)'7')
                    {
                        var value = c - '0';
                        for (var digits = 1; digits < 3 && i + 1 < rest.Length && rest[i + 1] is >= (byte)'0' and <= (byte)'7'; digits++)
                            value = value * 8 + (rest[++i] - '0');
                        bytes.Add((byte)value);
                        continue;
                    }
                    if (c is (byte)'\r' or (byte)'\n') continue; // line continuation
                    c = c switch { (byte)'n' => (byte)'\n', (byte)'r' => (byte)'\r', (byte)'t' => (byte)'\t', _ => c };
                }
                else if (c == (byte)'(') depth++;
                else if (c == (byte)')' && depth-- == 0) break;
                bytes.Add(c);
            }
        }
        else if (rest[0] == (byte)'<' && rest.Length > 1 && rest[1] != (byte)'<')
        {
            var end = rest.IndexOf((byte)'>');
            if (end < 0) return null;
            try
            {
                bytes.AddRange(Convert.FromHexString(Encoding.ASCII.GetString(rest[1..end]).Replace(" ", "")));
            }
            catch (FormatException)
            {
                return null;
            }
        }
        else return null;

        var data = bytes.ToArray();
        var text = data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF
            ? Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2)
            : Encoding.Latin1.GetString(data);
        return NullIfEmpty(text);
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
