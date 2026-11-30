using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using CSweet.Compute.Contracts;
using CSweet.Compute.Runtime;
using CSweet.Office.Contracts.ControlPlane;
using CSweet.Office.Runtime.LocalRpc;
using CSweet.Office.Runtime.Protocol;
using Google.Protobuf;

namespace CSweet.Office.Node;

public sealed partial class OfficeWorker
{
    private readonly Channel<ComputeExchange> computeInbox = Channel.CreateBounded<ComputeExchange>(
        new BoundedChannelOptions(8) { SingleReader = true });
    private sealed record ComputeInventory(OfficeComputeOffer? Offer, ByteString? Result, ComputeMaintenanceOutboxEntry? Maintenance);
    private ComputeInventory? computeInventory;
    private string lastSentComputeOperation = "";

    private async Task RelayComputeAsync(OfficeState state, OfficeCertificateLease certificates, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        var client = _providers.Values.OfType<RuntimeHostProviderClient>().SingleOrDefault(x =>
            x.Descriptor.ProviderId == (OperatingSystem.IsMacOS() ? "apple-virtualization" : "hyperv-gen2"));
        if (client is null) return;
        while (!token.IsCancellationRequested)
        {
            try
            {
                while (computeInbox.Reader.TryRead(out var request))
                {
                    if (request.OperationCase == ComputeExchange.OperationOneofCase.SignedPacket &&
                        JsonSerializer.Deserialize<ComputeDispatchPacket>(request.SignedPacket.Span, ComputeProtocol.Json) is { } packet &&
                        packet.Workload is { } workload && (workload.BuildArchive is not null || workload.EvidenceArchive is not null || workload.NodeDependencies is not null))
                        await ExchangeComputeArchiveAsync(client, request, packet, state, certificates.Current, token);
                    else
                        await client.ExchangeComputeAsync(request, token);
                }
                var inventory = await client.ExchangeComputeAsync(new() { Inventory = true, ArchiveTransport = true,
                    AfterOperationId = Volatile.Read(ref lastSentComputeOperation) }, token);
                Volatile.Write(ref computeInventory, new(inventory.CapacityOffer.IsEmpty ? null :
                    OfficeComputeOffer.Parser.ParseFrom(inventory.CapacityOffer), inventory.ResultPayloads.FirstOrDefault(),
                    inventory.MaintenanceEntry.IsEmpty ? null : JsonSerializer.Deserialize<ComputeMaintenanceOutboxEntry>(
                        inventory.MaintenanceEntry.Span, ComputeProtocol.Json)));
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Volatile.Write(ref computeInventory, null);
                logger.LogWarning(e, "The installed Office compute partition is unavailable.");
            }
            using var interval = CancellationTokenSource.CreateLinkedTokenSource(token);
            interval.CancelAfter(TimeSpan.FromSeconds(10));
            try { await computeInbox.Reader.WaitToReadAsync(interval.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
    }

    private async Task ExchangeComputeArchiveAsync(RuntimeHostProviderClient client, ComputeExchange exchange,
        ComputeDispatchPacket packet, OfficeState state, X509Certificate2 certificate, CancellationToken token)
    {
        var claim = JsonSerializer.Deserialize<ComputeDispatchAuthorization>(packet.Authorization.PayloadJson, ComputeProtocol.Json)
            ?? throw new InvalidDataException("The archive dispatch has no authorization.");
        var provider = OperatingSystem.IsMacOS() ? "office-apple-virtualization" : "office-hyperv";
        if (claim.NodeId != state.OfficeId || claim.ProviderId != provider)
            throw new UnauthorizedAccessException("The archive dispatch belongs to another Office.");
        using var key = certificate.GetECDsaPublicKey() ?? throw new CryptographicException("Unavailable Office identity.");
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var keyId = "office-" + Convert.ToHexStringLower(SHA256.HashData(publicKey))[..40];
        var enrollment = new ComputeProviderEnrollment(claim.OrganizationId, state.OfficeId, provider,
            new(keyId, Convert.ToBase64String(publicKey)));
        var proof = new ComputeProviderWorkSigner(enrollment, certificate, keyId, TimeProvider.System);
        var handler = certificateValidator.CreateHttpClientHandler(certificate);
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        using var transport = new ComputeWorkHttpClient(new(options.ControlPlaneUrl), proof, null, handler);
        exchange.ArchiveTransport = true;
        await client.ExchangeComputeArchiveAsync(exchange, async (part, ct) =>
        {
            // The authenticated RuntimeHost requests parts only after verifying the signed dispatch.
            // Headquarters separately requires its live lease and current grants for every part.
            if (packet.Workload?.NodeDependencies is not null && part.Evidence.IsEmpty && part.Offset > 0 &&
                part.Offset <= ComputeNodeDependencies.MaximumTotalBytes)
                return new() { Offset = part.Offset, Accepted = await transport.ReportDependencyProgressAsync(
                    claim.OperationId, claim.DispatchId, part.Offset, ct) };
            if (packet.Workload?.BuildArchive is { } build && part.Evidence.IsEmpty && part.Offset >= 0 &&
                part.Offset < build.Length && part.Offset % ComputeBuildArchive.PartBytes == 0)
                return new() { Offset = part.Offset, Accepted = true, Build = ByteString.CopyFrom(
                    await transport.ReadBuildInputAsync(claim.OperationId, claim.DispatchId, part.Offset, build, ct)) };
            if (packet.Workload?.EvidenceArchive is { } evidence && part.Offset >= 0 && part.Offset < evidence.Length &&
                part.Offset % ComputeEvidenceArchive.PartBytes == 0 &&
                part.Evidence.Length == Math.Min(ComputeEvidenceArchive.PartBytes, evidence.Length - part.Offset))
                return new() { Offset = part.Offset, Accepted = await transport.UploadEvidencePartAsync(
                    claim.OperationId, claim.DispatchId, part.Offset, part.Evidence.ToByteArray(), ct) };
            throw new IOException("RuntimeHost requested an archive part outside the signed workload.");
        }, token);
    }

    private static OfficeControlMessage SignComputeMaintenance(OfficeState state, X509Certificate2 cert, ComputeMaintenanceOutboxEntry entry)
    {
        using var key = cert.GetECDsaPublicKey() ?? throw new CryptographicException("Unavailable Office identity.");
        var id = "office-" + Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))[..40];
        var signed = new ComputeMaintenanceSigner(cert, id, TimeProvider.System).Sign(entry);
        return new() { ProtocolVersion = "1.0", OfficeId = state.OfficeId.ToString("D"), SessionEpoch = state.SessionEpoch,
            ComputeMaintenance = new() { SignedDeliveryJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(signed, ComputeProtocol.Json)) } };
    }

    private static OfficeControlMessage SignComputeResult(OfficeState state, X509Certificate2 certificate, ByteString payload, out string operationId)
    {
        var result = JsonSerializer.Deserialize<ComputeProviderResult>(payload.Span, ComputeProtocol.Json);
        if (result?.NodeId != state.OfficeId || result.ProviderId != (OperatingSystem.IsMacOS() ? "office-apple-virtualization" : "office-hyperv"))
            throw new InvalidDataException("The compute result belongs to another Office.");
        operationId = result.OperationId.ToString("D");
        using var key = certificate.GetECDsaPrivateKey() ?? throw new CryptographicException("Unavailable Office identity.");
        var id = "office-" + Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))[..40];
        var json = payload.ToStringUtf8();
        var signed = new SignedComputeProviderResult(id, json,
            Convert.ToBase64String(key.SignData(ComputeProtocol.ResultPayload(json), HashAlgorithmName.SHA256)));
        return new() { ProtocolVersion = "1.0", OfficeId = state.OfficeId.ToString("D"), SessionEpoch = state.SessionEpoch,
            ComputeResult = new() { SignedResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(signed, ComputeProtocol.Json)) } };
    }
}
