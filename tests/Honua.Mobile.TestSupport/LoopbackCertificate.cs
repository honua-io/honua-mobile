using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Honua.Mobile.TestSupport;

/// <summary>A certificate for loopback servers that is valid for a day and that the system does not trust.</summary>
public sealed class LoopbackCertificate : IDisposable
{
    private bool _isTrusted;

    public X509Certificate2 Certificate { get; } = Create();

    /// <summary>
    /// Lets this user account trust the certificate until it is disposed. Only Linux does this without a question. The
    /// private key exists only in this process, so a certificate that a stopped run leaves behind is of no use to anyone.
    /// </summary>
    public void Trust()
    {
        ChangeTrust((store, certificate) => store.Add(certificate));
        _isTrusted = true;
    }

    public void Dispose()
    {
        if (_isTrusted)
        {
            ChangeTrust((store, certificate) => store.Remove(certificate));
        }

        Certificate.Dispose();
    }

    private void ChangeTrust(Action<X509Store, X509Certificate2> change)
    {
        using var publicCertificate = X509CertificateLoader.LoadCertificate(Certificate.RawData);
        using var roots = new X509Store(StoreName.Root, StoreLocation.CurrentUser, OpenFlags.ReadWrite);
        change(roots, publicCertificate);
    }

    private static X509Certificate2 Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    }
}
