using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Npgsql;

namespace MuseSpace.Infrastructure.Drafting;

// Only the protected first-draft meter writer and two operator DSNs use this binding.
internal sealed class ProtectedOriginalDraftPostgres
{
    private readonly string connectionString;
    private readonly byte[]? rootDer;

    private ProtectedOriginalDraftPostgres(string connectionString, byte[]? rootDer)
        => (this.connectionString, this.rootDer) = (connectionString, rootDer);

    internal static ProtectedOriginalDraftPostgres? Read(NpgsqlConnectionStringBuilder dsn,
        string? tlsHost, string? tlsPort, string? caFile, string? caSha256)
    {
        try
        {
            var host = dsn.Host;
            if (string.IsNullOrWhiteSpace(host) || host.Contains(',') || string.IsNullOrWhiteSpace(dsn.Username)
                || string.IsNullOrWhiteSpace(dsn.Database)) return null;

            // This is a separate pre-existing, explicitly addressed local socket profile, never a fallback.
            if (!OperatingSystem.IsWindows() && Path.IsPathFullyQualified(host))
                return tlsHost is null && tlsPort is null && caFile is null && caSha256 is null &&
                    dsn.RootCertificate is null && Path.GetFullPath(host) == host
                    ? new(dsn.ConnectionString, null) : null;

            if (!DnsLabel(tlsHost) || !string.Equals(host, tlsHost, StringComparison.Ordinal) ||
                !int.TryParse(tlsPort, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                port is < 1 or > 65535 || dsn.Port != port || dsn.SslMode != SslMode.VerifyFull ||
                caFile is null || !Path.IsPathFullyQualified(caFile) || Path.GetFullPath(caFile) != caFile ||
                (dsn.RootCertificate is not null && dsn.RootCertificate != caFile) ||
                caSha256 is not { Length: 64 } || !caSha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return null;

            var file = new FileInfo(caFile);
            if (!file.Exists || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                || file.Length is < 1 or > 16_384) return null;
            byte[] raw;
            using (var stream = file.OpenRead())
            {
                if (!stream.CanSeek || stream.Length is < 1 or > 16_384) return null;
                raw = new byte[(int)stream.Length];
                stream.ReadExactly(raw);
                if (stream.ReadByte() != -1) return null;
            }
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(raw), Convert.FromHexString(caSha256)))
                return null;

            // Accept exactly one pinned public CA. Do not keep reading a file on later TLS handshakes.
            if (Array.Exists(raw, b => b > 127)) return null;
            ReadOnlySpan<char> pem = Encoding.ASCII.GetString(raw);
            if (!PemEncoding.TryFind(pem, out var fields) || !pem[fields.Label].SequenceEqual("CERTIFICATE"))
                return null;
            var (start, length) = fields.Location.GetOffsetAndLength(pem.Length);
            if (!pem[..start].Trim().IsEmpty || !pem[(start + length)..].Trim().IsEmpty) return null;
            var der = Convert.FromBase64String(pem[fields.Base64Data].ToString());

            using var cert = X509CertificateLoader.LoadCertificate(der);
            var now = DateTime.UtcNow;
            if (cert.Extensions.OfType<X509BasicConstraintsExtension>().Count(x => x.CertificateAuthority) != 1
                || cert.NotBefore.ToUniversalTime() > now || cert.NotAfter.ToUniversalTime() <= now) return null;
            // Prevent an independently configured CA path from being re-opened or substituted by Npgsql.
            var scoped = new NpgsqlConnectionStringBuilder(dsn.ConnectionString) { RootCertificate = null };
            return new(scoped.ConnectionString, der);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
            or CryptographicException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static bool DnsLabel(string? value)
        => value is { Length: >= 1 and <= 63 } && value[0] is >= 'a' and <= 'z' && value[^1] != '-' &&
           value is not ("localhost" or "ip6-localhost" or "ip6-loopback") && !IPAddress.TryParse(value, out _) &&
           value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    internal Lease CreateDataSource()
    {
        if (rootDer is null) return new(NpgsqlDataSource.Create(connectionString), null);
        var ca = X509CertificateLoader.LoadCertificate(rootDer);
        try
        {
            var builder = new NpgsqlDataSourceBuilder(connectionString);
            // Have Npgsql's own v9 fallback and SslStream validate the same in-memory CA. Preserve
            // VerifyFull, its validation callback and the original TargetHost/SNI.
            builder.UseRootCertificate(ca);
            builder.UseSslClientAuthenticationOptionsCallback(options =>
            {
                var policy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    VerificationFlags = X509VerificationFlags.NoFlag,
                    RevocationMode = options.CertificateRevocationCheckMode,
                    DisableCertificateDownloads = true,
                };
                policy.CustomTrustStore.Add(ca);
                policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // TLS server authentication
                options.CertificateChainPolicy = policy;
            });
            return new(builder.Build(), ca);
        }
        catch
        {
            ca.Dispose();
            throw;
        }
    }

    internal sealed class Lease(NpgsqlDataSource source, X509Certificate2? ca) : IAsyncDisposable
    {
        internal NpgsqlDataSource Source { get; } = source;

        public async ValueTask DisposeAsync()
        {
            try { await Source.DisposeAsync(); }
            finally { ca?.Dispose(); }
        }
    }
}
