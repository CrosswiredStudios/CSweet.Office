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
        client = new(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task<bool> CheckAsync(SignedComputeDispatch dispatch, CancellationToken token)
    {
        try
        {
            using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(dispatch, ComputeProtocol.Json));
            content.Headers.ContentType = new("application/json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await client.PostAsync(endpoint, content, timeout.Token);
            return response.StatusCode == HttpStatusCode.NoContent;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    internal Task<byte[]> FetchAsync(SignedComputeDispatch dispatch, ComputeNodeDependencies pins,
        Uri uri, CancellationToken token) =>
        ReadPackageAsync(client, endpoint, dispatch, pins.Packages.Single(p => p.Url == uri.AbsoluteUri), token);

    internal static async Task<byte[]> ReadPackageAsync(HttpClient http, Uri gateway, SignedComputeDispatch dispatch,
        ComputeNodePackage pin, CancellationToken token)
    {
        const int maximum = ComputeNodeDependencies.MaximumPackageBytes;
        var key = ComputeNodeDependencies.FileName(pin)[..^4];
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(gateway, "/api/offices/compute/packages/" + key));
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(dispatch, ComputeProtocol.Json));
        request.Content.Headers.ContentType = new("application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is not (> 0 and <= maximum))
            throw new InvalidDataException("dependency-response-invalid");
        await response.Content.LoadIntoBufferAsync(maximum, token);
        var bytes = await response.Content.ReadAsByteArrayAsync(token);
        if (bytes.Length != response.Content.Headers.ContentLength ||
            !CryptographicOperations.FixedTimeEquals(SHA512.HashData(bytes), Convert.FromBase64String(pin.Integrity[7..])))
            throw new InvalidDataException("dependency-integrity-failed");
        return bytes;
    }

    public void Dispose() => client.Dispose();
}
