using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using CSweet.Compute.Contracts;

namespace CSweet.Office.RuntimeHost;

internal sealed class OfficeComputeAccess : IDisposable
{
    private readonly HttpClient client;
    private readonly Uri endpoint;
    private sealed record Settings(Uri Origin, string? CertificateSha256);

    public OfficeComputeAccess(string path)
    {
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? throw new InvalidDataException("Missing Office gateway.");
        if (!settings.Origin.IsAbsoluteUri || settings.Origin.Scheme != "https" || settings.Origin.UserInfo.Length != 0)
            throw new InvalidDataException("Invalid Office gateway.");
        endpoint = new(settings.Origin, "/api/offices/compute/dispatch-access");
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false };
        if (!string.IsNullOrWhiteSpace(settings.CertificateSha256))
        {
            var pin = Convert.FromHexString(settings.CertificateSha256.Replace(":", "").Replace("-", "").Trim());
            if (pin.Length != 32) throw new InvalidDataException("Invalid Office gateway certificate pin.");
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                cert != null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                DateTime.UtcNow >= cert.NotBefore.ToUniversalTime() && DateTime.UtcNow <= cert.NotAfter.ToUniversalTime() &&
                CryptographicOperations.FixedTimeEquals(pin, SHA256.HashData(cert.RawData));
        }
        client = new(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    public async Task<bool> CheckAsync(SignedComputeDispatch dispatch, CancellationToken token)
    {
        try
        {
            using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(dispatch, ComputeProtocol.Json));
            content.Headers.ContentType = new("application/json");
            using var response = await client.PostAsync(endpoint, content, token);
            return response.StatusCode == HttpStatusCode.NoContent;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    public void Dispose() => client.Dispose();
}
