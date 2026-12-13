using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace MyRDP;

// The host displays this capability only during an explicit, time-limited pairing.
// The viewer pins the host before sending the random secret. The host grants
// access only to the client certificate proven on that same TLS connection.
internal sealed class ConsolePairing
{
    private const string Prefix = "MyRDP1-";
    private const int SecretLength = 16;
    private readonly byte[] data;
    internal IPAddress Address { get; }
    internal string HostPin { get; }
    internal string Code => Prefix + Convert.ToBase64String(data);
    internal byte[] Proof => BitConverter.GetBytes(ShareMessage.PairConsole).Concat(data.Skip(36)).ToArray();

    private ConsolePairing(byte[] bytes)
    {
        data = bytes;
        Address = new IPAddress(new byte[] { bytes[0], bytes[1], bytes[2], bytes[3] });
        HostPin = BitConverter.ToString(bytes, 4, 32).Replace("-", "");
    }

    internal static ConsolePairing Create(IPAddress address, X509Certificate2 host)
    {
        if (!ShareTrust.Private(address)) throw new ArgumentException("Choose a private LAN address.");
        var bytes = new byte[36 + SecretLength];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        address.GetAddressBytes().CopyTo(bytes, 0);
        using var sha = SHA256.Create();
        sha.ComputeHash(host.RawData).CopyTo(bytes, 4);
        return new ConsolePairing(bytes);
    }

    internal static ConsolePairing Parse(string value)
    {
        const string error = "Paste the current pairing code from Companion → Pair console.";
        value = value.Trim();
        if (value.Length != Prefix.Length + 72 || !value.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException(error);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(value.Substring(Prefix.Length)); }
        catch (FormatException) { throw new FormatException(error); }
        if (bytes.Length != 36 + SecretLength) throw new FormatException(error);
        var pairing = new ConsolePairing(bytes);
        if (!ShareTrust.Private(pairing.Address) || pairing.Code != value) throw new FormatException(error);
        return pairing;
    }

    // One successful exchange ends this listener. It never streams a frame.
    internal void Serve(TcpListener listener, X509Certificate2 host, ShareAccess access,
        Action<string> grant, CancellationToken token)
    {
        if (access is not (ShareAccess.Control or ShareAccess.View) || !ShareTrust.Matches(host, HostPin))
            throw new ArgumentException();
        bool localTest = ((IPEndPoint)listener.LocalEndpoint).Address.Equals(IPAddress.Loopback);
        using var stop = token.Register(listener.Stop);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var client = listener.AcceptTcpClient();
            using var cancel = token.Register(client.Close);
            var peer = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            if (!(localTest ? IPAddress.IsLoopback(peer) : ShareTrust.Private(peer))) continue;
            // The identity is still untrusted here. Only the pairing proof can authorize its pin.
            using var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) =>
                cert != null && ShareTrust.Current(cert));
            tls.ReadTimeout = tls.WriteTimeout = 5000;
            try
            {
                tls.AuthenticateAsServer(host, true, SslProtocols.Tls12, false);
                if (!tls.IsMutuallyAuthenticated || tls.RemoteCertificate == null) continue;
                using var reader = new BinaryReader(tls, System.Text.Encoding.ASCII, leaveOpen: true);
                if (reader.ReadInt32() != ShareMessage.PairConsole) continue;
                var proof = reader.ReadBytes(SecretLength);
                if (proof.Length != SecretLength) continue;
                int mismatch = 0;
                for (int i = 0; i < proof.Length; i++) mismatch |= proof[i] ^ data[36 + i];
                if (mismatch != 0) continue;
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException) { continue; }
            token.ThrowIfCancellationRequested();
            grant(ShareTrust.Pin(tls.RemoteCertificate));
            tls.WriteByte((byte)access);
            return;
        }
    }
}
