using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SharedKernel.Configuration;
using SharedKernel.Security;

namespace Installer.Core.Packs;

/// <summary>
/// The key that signs this node's ledger packs, and its password (gap G61).
///
/// The password was read only from an environment variable, and no service on an installed node was ever given it: every
/// export would have failed. The install now proves the key opens, keeps a copy under <c>keys/</c> and the password in the
/// node's encrypted secret store, where the database passwords already are. The environment variable still wins, for a bench.
/// </summary>
public static class SiteKey
{
    public const string SecretName = "site-pfx-password";
    public const string FileName = "site.pfx";

    public static string PathFor(string dataRoot) => Path.Combine(dataRoot, "keys", FileName);

    public static async Task<string?> PasswordAsync(PacksOptions packs, ISecretStore? secrets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(packs);
        var given = Environment.GetEnvironmentVariable(packs.SigningPfxPasswordEnv);
        return !string.IsNullOrEmpty(given) || secrets is null ? given : await secrets.RetrieveAsync(SecretName, ct);
    }

    public static async Task<X509Certificate2> OpenAsync(string path, PacksOptions packs, ISecretStore? secrets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(packs);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Packs:SigningPfxPath names a file that does not exist. A pack that silently went out unsigned would be refused by the state and nobody here would know why.", path);
        }

        var password = await PasswordAsync(packs, secrets, ct);
        // EphemeralKeySet is refused on macOS; the default flags keep the key in memory on Linux
        // and Windows anyway for a certificate that is never added to a store.
        var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
        try
        {
            var cert = X509CertificateLoader.LoadPkcs12(await File.ReadAllBytesAsync(path, ct), password, flags);
            if (cert.HasPrivateKey)
            {
                return cert;
            }

            cert.Dispose();
        }
        catch (CryptographicException ex)
        {
            throw new CryptographicException(
                $"The site key {path} does not open with the password in {packs.SigningPfxPasswordEnv} or the node's secret store" +
                (string.IsNullOrEmpty(password) ? " (no password was given)" : "") + ".", ex);
        }

        throw new CryptographicException($"The site key {path} holds a certificate but no private key, so it cannot sign a pack.");
    }

    /// <summary>At install: prove the key, keep it and its password on the node. Returns the path the sync agent uses and the thumbprint the state must have on record.</summary>
    public static async Task<(string Path, string Thumbprint)> KeepAsync(string dataRoot, PacksOptions packs, ISecretStore secrets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(packs);
        ArgumentNullException.ThrowIfNull(secrets);
        using var cert = await OpenAsync(packs.SigningPfxPath!, packs, secrets, ct);
        var target = PathFor(dataRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (!string.Equals(Path.GetFullPath(packs.SigningPfxPath!), Path.GetFullPath(target), StringComparison.Ordinal))
        {
            File.Copy(packs.SigningPfxPath!, target, overwrite: true);
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var given = Environment.GetEnvironmentVariable(packs.SigningPfxPasswordEnv);
        if (!string.IsNullOrEmpty(given))
        {
            await secrets.StoreAsync(SecretName, given, ct);
        }

        return (target, cert.Thumbprint);
    }
}
