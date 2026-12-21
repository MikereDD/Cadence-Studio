using System.Security.Cryptography;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Independent verification of staged installer bytes against an authenticated schema-4 manifest:
/// exact name, exact size, SHA-256, signature-file SHA-256 and the detached ECDSA signature by the
/// pinned release identity. Neither HTTPS nor a checksum alone authenticates a Setup.
/// </summary>
public static class InstallerMaterials
{
    /// <summary>
    /// Returns the installer opened read-only with FileShare.Read, so it cannot be rewritten, renamed or
    /// deleted while the caller holds it (through Setup execution).
    /// </summary>
    public static FileStream OpenVerified(string installerPath, string signaturePath, InstallerPackage package)
    {
        UpdateTransactionPaths.Canonical(installerPath);
        UpdateTransactionPaths.Canonical(signaturePath);
        if (Path.GetFileName(installerPath) != package.FileName ||
            Path.GetFileName(signaturePath) != package.Signature.FileName)
            throw new InvalidDataException("Staged installer names do not match the authenticated manifest.");

        var installer = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (installer.Length != package.Size)
                throw new InvalidDataException("Installer size does not match the authenticated manifest.");
            byte[] signature;
            using (var signatureStream = new FileStream(signaturePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (signatureStream.Length != package.Signature.Size)
                    throw new InvalidDataException("Installer signature size does not match the manifest.");
                signature = new byte[checked((int)signatureStream.Length)];
                signatureStream.ReadExactly(signature);
            }
            if (!string.Equals(Sha256(signature), package.Signature.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Installer signature-file SHA-256 mismatch.");
            installer.Position = 0;
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(installer)).ToLowerInvariant(), package.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Installer SHA-256 mismatch.");

            var trusted = ReleaseTrustPolicy.RequireAuthorizingReleaseKey(package.Signature.KeyId, package.Signature.Algorithm);
            if (!string.Equals(trusted.PublicKeySha256, package.Signature.PublicKeySha256, StringComparison.Ordinal))
                throw new InvalidDataException("Unapproved installer signing identity.");
            var profile = ReleaseTrustPolicy.GetEcdsaProfile(trusted.Algorithm);
            using var key = ECDsa.Create();
            key.ImportFromPem(trusted.PublicKeyPem);
            installer.Position = 0;
            bool valid;
            try { valid = key.VerifyData(installer, signature, profile.HashAlgorithm, DSASignatureFormat.Rfc3279DerSequence); }
            catch (CryptographicException) { valid = false; }
            if (!valid) throw new InvalidDataException("Installer detached signature is invalid.");
            installer.Position = 0;
            return installer;
        }
        catch
        {
            installer.Dispose();
            throw;
        }
    }

    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
