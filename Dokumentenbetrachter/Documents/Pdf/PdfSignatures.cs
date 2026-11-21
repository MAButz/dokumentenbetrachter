using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using iText.Kernel.Pdf;
using iText.Signatures;
using ITextDocument = iText.Kernel.Pdf.PdfDocument;

namespace Dokumentenbetrachter.Documents.Pdf;

/// <summary>
/// Validates the digital signatures of a PDF. iText reads the signatures and checks that
/// the signed bytes are unchanged; whether the signer's certificate is to be trusted is
/// decided against the certificate store of the operating system.
/// </summary>
internal static class PdfSignatures
{
    public static IReadOnlyList<SignatureInfo> Validate(byte[] file, string? password)
    {
        var properties = new ReaderProperties();
        if (!string.IsNullOrEmpty(password)) properties.SetPassword(Encoding.UTF8.GetBytes(password));

        using var reader = new PdfReader(new MemoryStream(file, writable: false), properties);
        using var document = new ITextDocument(reader);
        var util = new SignatureUtil(document);
        var totalRevisions = util.GetTotalRevisions();

        var result = new List<SignatureInfo>();
        foreach (var name in util.GetSignatureNames())
            result.Add(ValidateOne(util, name, totalRevisions));
        return result;
    }

    private static SignatureInfo ValidateOne(SignatureUtil util, string fieldName, int totalRevisions)
    {
        var info = new SignatureInfo(fieldName) { TotalRevisions = totalRevisions };
        try
        {
            info = info with
            {
                CoversWholeDocument = util.SignatureCoversWholeDocument(fieldName),
                Revision = util.GetRevision(fieldName),
            };

            var pkcs7 = util.ReadSignatureData(fieldName);
            var hasTimestamp = pkcs7.GetTimeStampTokenInfo() is not null;
            var timestampOk = hasTimestamp && pkcs7.VerifyTimestampImprint();
            var signedAt = timestampOk ? ToOffset(pkcs7.GetTimeStampDate()) : ToOffset(pkcs7.GetSignDate());

            info = info with
            {
                IsIntact = pkcs7.VerifySignatureIntegrityAndAuthenticity(),
                IsDocumentTimestamp = pkcs7.IsTsp(),
                SignerName = NullIfEmpty(pkcs7.GetSignName()),
                Reason = NullIfEmpty(pkcs7.GetReason()),
                Location = NullIfEmpty(pkcs7.GetLocation()),
                SignedAt = signedAt,
                HasTrustedTime = timestampOk,
                Algorithm = NullIfEmpty($"{pkcs7.GetDigestAlgorithmName()} mit {pkcs7.GetSignatureAlgorithmName()}"),
            };

            if (pkcs7.GetSigningCertificate() is { } signing)
            {
                using var certificate = X509CertificateLoader.LoadCertificate(signing.GetEncoded());
                var others = pkcs7.GetCertificates().Select(c => c.GetEncoded()).ToList();
                var (trusted, problem) = CheckTrust(certificate, others, signedAt);
                info = info with
                {
                    SignerName = NullIfEmpty(certificate.GetNameInfo(X509NameType.SimpleName, false)) ?? info.SignerName,
                    Issuer = NullIfEmpty(certificate.GetNameInfo(X509NameType.SimpleName, true)),
                    CertificateValidFrom = certificate.NotBefore,
                    CertificateValidTo = certificate.NotAfter,
                    IsCertificateTrusted = trusted,
                    CertificateProblem = problem,
                };
            }
            else
            {
                info = info with { CertificateProblem = "Die Signatur enthält kein Zertifikat." };
            }
        }
        catch (Exception ex)
        {
            // Unknown signature format, damaged signature data …
            info = info with { IsIntact = null, Error = ex.Message };
        }
        return info;
    }

    /// <summary>
    /// Builds the certificate chain up to a root the operating system trusts, as of the signing
    /// time. Nothing is fetched from the network: no missing certificates, no revocation lists.
    /// </summary>
    private static (bool Trusted, string? Problem) CheckTrust(X509Certificate2 certificate, List<byte[]> embedded, DateTimeOffset? signedAt)
    {
        var extra = new List<X509Certificate2>();
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            if (signedAt is { } time) chain.ChainPolicy.VerificationTime = time.LocalDateTime;
            foreach (var bytes in embedded)
            {
                var item = X509CertificateLoader.LoadCertificate(bytes);
                extra.Add(item);
                chain.ChainPolicy.ExtraStore.Add(item);
            }

            if (chain.Build(certificate)) return (true, null);

            var flags = X509ChainStatusFlags.NoError;
            foreach (var status in chain.ChainStatus) flags |= status.Status;
            foreach (var element in chain.ChainElements) element.Certificate.Dispose();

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
        finally
        {
            foreach (var item in extra) item.Dispose();
        }
    }

    private static DateTimeOffset? ToOffset(DateTime time)
    {
        // iText reports "no date" as the smallest or largest possible value.
        if (time.Year <= 1 || time.Year >= 9999) return null;
        return time.Kind == DateTimeKind.Unspecified ? new DateTimeOffset(time, TimeSpan.Zero) : new DateTimeOffset(time);
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
