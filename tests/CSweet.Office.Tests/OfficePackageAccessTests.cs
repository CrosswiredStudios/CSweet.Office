using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CSweet.Compute.Contracts;
using CSweet.Office.RuntimeHost;

namespace CSweet.Office.Tests;

public sealed class OfficePackageAccessTests
{
    [Theory]
    [InlineData("ok")]
    [InlineData("revoked")]
    [InlineData("tampered")]
    [InlineData("large")]
    [InlineData("redirect")]
    public async Task RestoreUsesOnlySignedGatewayRequestAndChecksReturnedContent(string scenario)
    {
        var gateway = new Uri("https://gateway.example/api/offices/compute/dispatch-access");
        var dispatch = new SignedComputeDispatch("test", "{}", "test");
        byte[] payload = [1,2,3];
        var pin = new ComputeNodePackage("https://registry.npmjs.org/a/-/a-1.tgz", "sha512-" +
            Convert.ToBase64String(SHA512.HashData(payload)));
        var calls = 0;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(new Uri(gateway, "packages/" + ComputeNodeDependencies.FileName(pin)[..^4]), request.RequestUri);
            Assert.Equal(dispatch, JsonSerializer.Deserialize<SignedComputeDispatch>(
                await request.Content!.ReadAsStringAsync(token), ComputeProtocol.Json));
            var result = new HttpResponseMessage(scenario switch
            {
                "revoked" => HttpStatusCode.Forbidden,
                "redirect" => HttpStatusCode.Redirect,
                _ => HttpStatusCode.OK
            }) { Content = new ByteArrayContent(scenario == "tampered" ? [4,5,6] : payload) };
            if (scenario == "large") result.Content.Headers.ContentLength = ComputeNodeDependencies.MaximumPackageBytes + 1;
            return result;
        }));
        Task<byte[]> Read() => OfficeComputeAccess.ReadPackageAsync(http, gateway, dispatch, pin, default);
        if (scenario == "ok") Assert.Equal(payload, await Read());
        else if (scenario == "revoked") await Assert.ThrowsAsync<UnauthorizedAccessException>(Read);
        else await Assert.ThrowsAsync<InvalidDataException>(Read);
        Assert.Equal(1, calls);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }
}
