using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MyRDP;

// Diagnostic only. Do not use the result to authenticate another connection.
internal sealed record RdpCertificate(string Name, string Sha256, DateTime From, DateTime Until,
    bool WrongName, X509ChainStatusFlags Chain, bool CredSsp)
{
    public IEnumerable<string> Problems()
    {
        if (WrongName) yield return "The certificate name does not match the server address.";
        if (Chain.HasFlag(X509ChainStatusFlags.UntrustedRoot)) yield return "Windows does not trust the certificate issuer.";
        if (DateTime.Now < From || DateTime.Now > Until) yield return "The certificate is outside its validity period.";
        var other = Chain & ~(X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.NotTimeValid);
        if (other != 0) yield return $"Certificate chain status · {other}";
        if (!CredSsp) yield return "The server did not select CredSSP for this check.";
    }

    public static async Task<RdpCertificate> Inspect(Server server, CancellationToken token)
    {
        if (server.Protocol != Protocol.RDP || server.Gateway.Length != 0)
            throw new InvalidOperationException("Certificate checks require a direct RDP connection.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        using var client = new TcpClient();
        await client.ConnectAsync(server.Host, server.Port, limit.Token);
        using var stream = client.GetStream();
        // MS-RDPBCGR X.224 request with RDP_NEG_REQ (TLS | HYBRID), no username or cookie.
        byte[] request = [3,0,0,19,14,0xe0,0,0,0,0,0,1,0,8,0,3,0,0,0];
        await stream.WriteAsync(request, limit.Token);
        byte[] reply = new byte[19];
        await stream.ReadExactlyAsync(reply, limit.Token);
        if (reply is not [3,0,0,19,14,0xd0,_,_,_,_,0,2,_,8,0,1 or 2,0,0,0])
            throw new InvalidDataException("The server did not negotiate RDP over TLS.");

        RdpCertificate? result = null;
        using var tls = new SslStream(stream, false, (_, cert, chain, errors) =>
        {
            if (cert is X509Certificate2 leaf && chain != null)
            {
                string name = leaf.GetNameInfo(X509NameType.DnsName, false);
                var flags = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (all, s) => all | s.Status);
                result = new(Uri.CheckHostName(name) == UriHostNameType.Dns ? name : "(no DNS name)",
                    leaf.GetCertHashString(HashAlgorithmName.SHA256), leaf.NotBefore, leaf.NotAfter,
                    errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch), flags, reply[15] == 2);
            }
            return false; // Always stop here, even for trusted certificates. Never begin a logon.
        });
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                TargetHost = server.Host,
                CertificateChainPolicy = new() { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.Offline }
            }, limit.Token);
        }
        catch (AuthenticationException) when (result != null) { return result; }
        throw new InvalidDataException("The server did not present a certificate.");
    }
}
