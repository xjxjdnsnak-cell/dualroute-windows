using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace DualRoute
{
    // The portable .NET Framework app always uses Windows trust, the URL
    // hostname (also for pinned IPs), OS protocol defaults and revocation checks.
    internal static class PlatformTls
    {
        internal static void Authenticate(SslStream stream, string host)
        {
            stream.AuthenticateAsClient(host, new X509CertificateCollection(), SslProtocols.None, true);
        }
    }
}
