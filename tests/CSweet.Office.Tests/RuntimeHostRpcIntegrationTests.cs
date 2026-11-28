using CSweet.Office.Runtime.Abstractions;
using CSweet.Office.Runtime.Core;
using CSweet.Office.Runtime.LocalRpc;
using CSweet.Office.Runtime.Protocol;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;
using CSweet.Office.Contracts.Security;
using Google.Protobuf;

namespace CSweet.Office.Tests;

public sealed partial class RuntimeHostRpcIntegrationTests
{
    [Fact]
    public async Task ComputeArchiveTransfersBuildAndEvidenceThroughAuthenticatedRuntimeHost()
    {
        var descriptor = Descriptor();
        var endpoint = new RuntimeHostEndpointOptions
        {
            NamedPipeName = $"csweet-runtime-test-{Guid.NewGuid():N}",
            UnixSocketPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sock"),
            ConnectTimeoutSeconds = 5
        };
        if (OperatingSystem.IsWindows())
            endpoint.AllowedClientSid = WindowsIdentity.GetCurrent().User?.Value;
        var key = new RuntimeHostAuthenticationOptions
        {
            KeyId = "test",
            SharedKeyBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        };
        var gate = NewGate();
        var partition = new ArchiveRelayPartition();
        var server = new RuntimeHostRpcServer(endpoint, new RuntimeHostRequestAuthenticator(key, TimeProvider.System),
            new RuntimeHostRequestDispatcher([], [], gate, compute: partition), [], gate);
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = server.RunAsync(stop.Token);
        var client = new RuntimeHostProviderClient(descriptor, endpoint, new RuntimeHostRequestAuthenticator(key, TimeProvider.System));
        var offsets = new List<long>();
        try
        {
            await client.ExchangeComputeArchiveAsync(new() { ArchiveTransport = true,
                SignedPacket = ByteString.CopyFromUtf8("dispatch") }, (part, _) =>
            {
                offsets.Add(part.Offset);
                if (part.Evidence.IsEmpty)
                    return Task.FromResult(new ComputeArchivePartReply { Offset = part.Offset, Accepted = true, Build = partition.Build });
                Assert.Equal(partition.Evidence, part.Evidence);
                return Task.FromResult(new ComputeArchivePartReply { Offset = part.Offset, Accepted = true });
            }, timeout.Token);

            Assert.Equal(new long[] { 0, 1048576 }, offsets);
            Assert.True(partition.Completed);
        }
        finally
        {
            stop.Cancel();
            try { await serverTask; }
            catch (OperationCanceledException) { }
        }
    }

    private sealed class ArchiveRelayPartition : IOfficeComputePartition
    {
        public ByteString Build { get; } = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(64 * 1024));
        public ByteString Evidence { get; } = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(1024 * 1024));
        public bool Completed { get; private set; }

        public async Task<ComputeExchangeResult> ExchangeAsync(ComputeExchange request, CancellationToken token,
            Func<ComputeArchivePartRequest, CancellationToken, Task<ComputeArchivePartReply>>? relayArchivePart = null)
        {
            Assert.Equal("dispatch", request.SignedPacket.ToStringUtf8());
            Assert.NotNull(relayArchivePart);
            var received = await relayArchivePart(new(), token);
            Assert.True(received.Accepted);
            Assert.Equal(Build, received.Build);
            var exported = await relayArchivePart(new() { Offset = 1048576, Evidence = Evidence }, token);
            Assert.True(exported.Accepted);
            Assert.Equal(1048576, exported.Offset);
            Completed = true;
            return new();
        }
    }

    [Fact]
    public async Task ProbeFailsClosedWhenProviderHasNoGuestChannelConnector()
    {
        var descriptor = Descriptor();
        var dispatcher = new RuntimeHostRequestDispatcher(
            [new BackendAdapter(new InMemoryAgentIsolationProvider(descriptor))], [], NewGate());
        var request = new RuntimeHostEnvelope
        {
            ProtocolVersion = "1.0",
            RequestId = Guid.NewGuid().ToString("D"),
            ProbeRequest = new ProbeRequest { ProviderId = descriptor.ProviderId }
        };
        var responses = new List<RuntimeHostEnvelope>();

        await foreach (var response in dispatcher.DispatchAsync(request)) responses.Add(response);

        var probe = Assert.Single(responses).ProbeResponse;
        Assert.False(probe.Available);
        Assert.Contains("guest-channel connector", probe.UnavailableReason, StringComparison.Ordinal);
        Assert.Empty(probe.CertificationJson);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void WindowsPipeSecurity_GrantsExactDuplexClientConnectionRights()
    {
        if (!OperatingSystem.IsWindows()) return;

        var sid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var factory = typeof(RuntimeHostRpcServer).GetMethod(
            "CreateWindowsPipeSecurity",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var security = (PipeSecurity)factory.Invoke(null, [sid.Value])!;
        var clientRule = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .Single(rule => rule.IdentityReference.Equals(sid) &&
                            rule.PipeAccessRights == (PipeAccessRights.ReadWrite |
                                                      PipeAccessRights.Synchronize |
                                                      PipeAccessRights.CreateNewInstance));

        Assert.Equal(AccessControlType.Allow, clientRule.AccessControlType);
    }

    [Fact]
    public async Task ClientAndServer_AuthenticateAndDispatchTypedLifecycle()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var officeId = Guid.NewGuid();
        var trust = Trust(signingKey, officeId);
        var gate = NewGate();
        gate.Pin(trust);
        var descriptor = Descriptor();
        var backend = new InMemoryAgentIsolationProvider(descriptor);
        var endpoint = new RuntimeHostEndpointOptions
        {
            NamedPipeName = $"csweet-runtime-test-{Guid.NewGuid():N}",
            UnixSocketPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sock"),
            ConnectTimeoutSeconds = 5
        };
        if (OperatingSystem.IsWindows())
            endpoint.AllowedClientSid = WindowsIdentity.GetCurrent().User?.Value;
        var authentication = new RuntimeHostAuthenticationOptions
        {
            KeyId = "test",
            SharedKeyBase64 = Convert.ToBase64String(new byte[32])
        };
        var serverAuthenticator = new RuntimeHostRequestAuthenticator(authentication, TimeProvider.System);
        var clientAuthenticator = new RuntimeHostRequestAuthenticator(authentication, TimeProvider.System);
        var server = new RuntimeHostRpcServer(
            endpoint,
            serverAuthenticator,
            new RuntimeHostRequestDispatcher([new BackendAdapter(backend)], [new TestGuestConnector(descriptor.ProviderId)], gate),
            [new TestGuestConnector(descriptor.ProviderId)],
            gate);
        using var stop = new CancellationTokenSource();
        var serverTask = server.RunAsync(stop.Token);
        await Task.Delay(100);
        var client = new RuntimeHostProviderClient(descriptor, endpoint, clientAuthenticator);
        var workload = Runtime();

        await client.PinHeadquartersTrustAsync(trust);
        var handle = await client.CreateAuthorizedAsync(workload,
            Authorization(signingKey, trust, descriptor.ProviderId, workload));
        await client.StartAsync(handle);
        Assert.Equal(IsolationWorkloadState.Running, (await client.InspectAsync(handle))!.State);
        await client.StopAsync(handle, TimeSpan.Zero);
        await client.DestroyAsync(handle);
        Assert.Null(await client.InspectAsync(handle));
        await client.DestroyAsync(handle); // Lost response/reconnect replay remains idempotent.
        await Assert.ThrowsAsync<IsolationUnavailableException>(() => client.StartAsync(handle));

        stop.Cancel();
        try { await serverTask; }
        catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task BackendFailureReturnsCorrelatedTypedErrorInsteadOfClosingPipe()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(signingKey, Guid.NewGuid());
        var gate = NewGate();
        gate.Pin(trust);
        var descriptor = Descriptor();
        var endpoint = new RuntimeHostEndpointOptions
        {
            NamedPipeName = $"csweet-runtime-test-{Guid.NewGuid():N}",
            UnixSocketPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sock"),
            ConnectTimeoutSeconds = 5
        };
        if (OperatingSystem.IsWindows())
            endpoint.AllowedClientSid = WindowsIdentity.GetCurrent().User?.Value;
        var authentication = new RuntimeHostAuthenticationOptions
        {
            KeyId = "test",
            SharedKeyBase64 = Convert.ToBase64String(new byte[32])
        };
        var server = new RuntimeHostRpcServer(
            endpoint,
            new RuntimeHostRequestAuthenticator(authentication, TimeProvider.System),
            new RuntimeHostRequestDispatcher([new FailingBackend(descriptor)], [new TestGuestConnector(descriptor.ProviderId)], gate),
            [new TestGuestConnector(descriptor.ProviderId)],
            gate);
        using var stop = new CancellationTokenSource();
        var serverTask = server.RunAsync(stop.Token);
        await Task.Delay(100);
        var client = new RuntimeHostProviderClient(
            descriptor,
            endpoint,
            new RuntimeHostRequestAuthenticator(authentication, TimeProvider.System));

        var workload = Runtime();
        var exception = await Assert.ThrowsAsync<IsolationUnavailableException>(() =>
            client.CreateAuthorizedAsync(workload, Authorization(signingKey, trust, descriptor.ProviderId, workload)));

        Assert.Contains("provider-create-failed", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Diagnostic request:", exception.Message, StringComparison.Ordinal);
        stop.Cancel();
        try { await serverTask; }
        catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task IsolationFailurePreservesSanitizedProviderDiagnostic()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(signingKey, Guid.NewGuid());
        var gate = NewGate();
        gate.Pin(trust);
        var descriptor = Descriptor();
        var dispatcher = new RuntimeHostRequestDispatcher(
            [new UnavailableBackend(descriptor)],
            [new TestGuestConnector(descriptor.ProviderId)], gate);
        var workload = Runtime();
        var request = new RuntimeHostEnvelope
        {
            ProtocolVersion = "1.0",
            RequestId = Guid.NewGuid().ToString("D"),
            CreateRequest = RuntimeHostProtocolMapper.ToProtocol(descriptor.ProviderId, workload)
        };
        request.CreateRequest.Authorization = ToProtocol(
            Authorization(signingKey, trust, descriptor.ProviderId, workload));
        var responses = new List<RuntimeHostEnvelope>();

        await foreach (var response in dispatcher.DispatchAsync(request)) responses.Add(response);

        var result = Assert.Single(responses).CreateResponse;
        Assert.False(result.Success);
        Assert.Equal("provider-unavailable", result.ErrorCode);
        Assert.Equal(
            "Platform helper rejected the operation (hyperv-command-failed): New-VM permission denied.",
            result.SanitizedError);
    }

    [Fact]
    public async Task DispatcherSurfacesSignedAuthorizationRejectionWithCorrelatedDiagnostic()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(key, Guid.NewGuid());
        var gate = NewGate();
        gate.Pin(trust);
        var descriptor = Descriptor();
        var dispatcher = new RuntimeHostRequestDispatcher(
            [new BackendAdapter(new InMemoryAgentIsolationProvider(descriptor))],
            [new TestGuestConnector(descriptor.ProviderId)], gate);
        var workload = Runtime();
        var request = new RuntimeHostEnvelope
        {
            ProtocolVersion = "1.0",
            RequestId = Guid.NewGuid().ToString("D"),
            CreateRequest = RuntimeHostProtocolMapper.ToProtocol(descriptor.ProviderId, workload)
        };
        var authorization = Authorization(key, trust, descriptor.ProviderId, workload);
        request.CreateRequest.Authorization = ToProtocol(authorization with
        {
            SpecificationJson = authorization.SpecificationJson + " "
        });
        var responses = new List<RuntimeHostEnvelope>();

        await foreach (var response in dispatcher.DispatchAsync(request)) responses.Add(response);

        var result = Assert.Single(responses).CreateResponse;
        Assert.False(result.Success);
        Assert.Equal("authorization-rejected", result.ErrorCode);
        Assert.Contains("Diagnostic request:", result.SanitizedError, StringComparison.Ordinal);
    }

    [Fact]
    public void PrivilegedAuthorizationRejectsReplayAndProviderSubstitution()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(key, Guid.NewGuid());
        var gate = NewGate();
        gate.Pin(trust);
        var workload = Runtime();
        var authorization = Authorization(key, trust, "memory-test", workload);
        var request = RuntimeHostProtocolMapper.ToProtocol("memory-test", workload);
        request.Authorization = ToProtocol(authorization);

        // A valid signature cannot make a nonpositive fencing epoch eligible for creation.
        foreach (var epoch in new long[] { 0, -1 })
        {
            var invalid = request.Clone();
            invalid.Authorization.FencingEpoch = epoch;
            invalid.Authorization.Signature = Google.Protobuf.ByteString.CopyFrom(key.SignData(
                AssignmentEnvelope.Payload(trust.OfficeId, authorization.AssignmentId, workload.WorkloadId,
                    epoch, authorization.ProviderId, authorization.SpecificationSha256,
                    authorization.IssuedAt, authorization.ExpiresAt), HashAlgorithmName.SHA256));
            Assert.Throws<InvalidDataException>(() => gate.ValidateAndCommit(invalid));
        }

        Assert.Equal(workload.WorkloadId, gate.ValidateAndCommit(request).WorkloadId);
        Assert.Throws<InvalidDataException>(() => gate.ValidateAndCommit(request));

        var substituted = RuntimeHostProtocolMapper.ToProtocol("other-provider", workload);
        substituted.Authorization = ToProtocol(Authorization(key, trust, "memory-test", Runtime()));
        Assert.Throws<InvalidDataException>(() => gate.ValidateAndCommit(substituted));

        var mismatchedWorkload = RuntimeHostProtocolMapper.ToProtocol("memory-test", workload);
        mismatchedWorkload.Authorization = ToProtocol(authorization with { WorkloadId = Guid.NewGuid() });
        var mismatch = Assert.Throws<InvalidDataException>(() => gate.ValidateAndCommit(mismatchedWorkload));
        Assert.Contains("identifier does not match", mismatch.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PrivilegedAuthorizationRejectsTamperingExpiryAndTrustReplacement()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(key, Guid.NewGuid());
        var gate = NewGate();
        gate.Pin(trust);
        var workload = Runtime();
        var valid = Authorization(key, trust, "memory-test", workload);

        var tampered = RuntimeHostProtocolMapper.ToProtocol("memory-test", workload);
        tampered.Authorization = ToProtocol(valid with { SpecificationJson = valid.SpecificationJson + " " });
        Assert.Throws<InvalidDataException>(() => gate.ValidateAndCommit(tampered));

        var expired = RuntimeHostProtocolMapper.ToProtocol("memory-test", workload);
        expired.Authorization = ToProtocol(valid with
        {
            AssignmentId = Guid.NewGuid(),
            IssuedAt = DateTimeOffset.UtcNow.AddMinutes(-6),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        Assert.Throws<InvalidDataException>(() => gate.ValidateAndCommit(expired));

        using var replacement = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<InvalidDataException>(() => gate.Pin(Trust(replacement, trust.OfficeId)));
    }

    [Fact]
    public void PrivilegedLifecycleRejectsForgedAndExpiredProviderHandles()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trust = Trust(key, Guid.NewGuid());
        var gate = NewGate();
        gate.Pin(trust);
        var workload = Runtime();
        var request = RuntimeHostProtocolMapper.ToProtocol("memory-test", workload);
        request.Authorization = ToProtocol(Authorization(key, trust, "memory-test", workload));
        gate.ValidateAndCommit(request);
        var handle = new IsolationWorkloadHandle(
            "memory-test", workload.WorkloadId, "provider-instance", workload.Kind);

        gate.RegisterHandle(request, handle);

        Assert.True(gate.IsHandleAuthorized(handle));
        Assert.False(gate.IsHandleAuthorized(handle with { ProviderInstanceId = "forged" }));
        gate.RemoveHandle(handle);
        Assert.False(gate.IsHandleAuthorized(handle, allowTermination: true));
    }

    private static IsolationProviderDescriptor Descriptor() => new(
        "memory-test",
        "Memory test provider",
        "1.0",
        "test",
        "test",
        0,
        new IsolationProviderCapabilities(
            IsolationAssurance.None,
            false,
            true,
            true,
            true,
            true,
            true,
            true,
            true,
            true,
            true,
            false,
            false));

    private static RuntimeWorkloadSpecification Runtime()
    {
        var guest = "sha256:" + new string('a', 64);
        var artifact = "sha256:" + new string('b', 64);
        return new RuntimeWorkloadSpecification(
            Guid.NewGuid(),
            new GuestImageReference("runtime", "1.0", guest, "linux", "x64"),
            new WorkloadResourceLimits(1, 100, 512, 512, 100, 1024, TimeSpan.FromMinutes(1)),
            new BrokerChannelLease(Guid.NewGuid(), "1.0", "a-sufficiently-long-boot-token", guest, artifact, DateTimeOffset.UtcNow.AddMinutes(1)),
            new AgentArtifactReference(artifact, "signature", "1.0", "linux", "x64"),
            new RuntimeAgentIdentity(Guid.NewGuid(), Guid.NewGuid().ToString("D"), Guid.NewGuid()),
            ["/app/agent"]);
    }

    private static RuntimeHostAuthorizationGate NewGate() => new(
        new RuntimeHostAuthorizationOptions
        {
            StateDirectory = Path.Combine(Path.GetTempPath(), $"csweet-authorization-{Guid.NewGuid():N}")
        }, TimeProvider.System);

    private static PinnedHeadquartersTrust Trust(ECDsa key, Guid officeId) =>
        new(officeId, "test-assignment-key", key.ExportSubjectPublicKeyInfo());

    private static CSweet.Office.Runtime.Abstractions.SignedWorkloadAuthorization Authorization(
        ECDsa key,
        PinnedHeadquartersTrust trust,
        string providerId,
        WorkloadSpecification workload)
    {
        var json = JsonSerializer.Serialize(workload, workload.GetType());
        var digest = AssignmentEnvelope.Digest(json);
        var assignmentId = Guid.NewGuid();
        var issued = DateTimeOffset.UtcNow.AddSeconds(-1);
        var expires = issued.AddMinutes(5);
        return new CSweet.Office.Runtime.Abstractions.SignedWorkloadAuthorization(
            AssignmentEnvelope.CurrentAuthorizationVersion,
            trust.OfficeId,
            assignmentId,
            workload.WorkloadId,
            1,
            providerId,
            json,
            digest,
            trust.AssignmentSigningKeyId,
            key.SignData(AssignmentEnvelope.Payload(
                trust.OfficeId, assignmentId, workload.WorkloadId, 1,
                providerId, digest, issued, expires), HashAlgorithmName.SHA256),
            issued,
            expires);
    }

    private static CSweet.Office.Runtime.Protocol.SignedWorkloadAuthorization ToProtocol(
        CSweet.Office.Runtime.Abstractions.SignedWorkloadAuthorization authorization) => new()
    {
        AuthorizationVersion = authorization.AuthorizationVersion,
        OfficeId = authorization.OfficeId.ToString("D"),
        AssignmentId = authorization.AssignmentId.ToString("D"),
        WorkloadId = authorization.WorkloadId.ToString("D"),
        FencingEpoch = authorization.FencingEpoch,
        ProviderId = authorization.ProviderId,
        SpecificationJson = authorization.SpecificationJson,
        SpecificationSha256 = authorization.SpecificationSha256,
        SignatureKeyId = authorization.SignatureKeyId,
        Signature = Google.Protobuf.ByteString.CopyFrom(authorization.Signature),
        IssuedAtUnixSeconds = authorization.IssuedAt.ToUnixTimeSeconds(),
        ExpiresAtUnixSeconds = authorization.ExpiresAt.ToUnixTimeSeconds()
    };

    [Fact]
    public async Task DestroyCannotDiscardAuthorizationUntilBackendConfirmsRemoval()
    {
        var root = Path.Combine(Path.GetTempPath(), $"office-destroy-test-{Guid.NewGuid():N}");
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var options = new RuntimeHostAuthorizationOptions { StateDirectory = root };
            var gate = new RuntimeHostAuthorizationGate(options, TimeProvider.System);
            var trust = Trust(key, Guid.NewGuid());
            gate.Pin(trust);
            var descriptor = Descriptor();
            var backend = new BackendAdapter(new InMemoryAgentIsolationProvider(descriptor)) { PreserveOnDestroy = true };
            var workload = Runtime();
            var request = RuntimeHostProtocolMapper.ToProtocol(descriptor.ProviderId, workload);
            request.Authorization = ToProtocol(Authorization(key, trust, descriptor.ProviderId, workload));
            gate.ValidateAndCommit(request);
            var handle = await backend.CreateAsync(workload);
            gate.RegisterHandle(request, handle);
            await backend.StartAsync(handle);
            var dispatcher = new RuntimeHostRequestDispatcher([backend], [], gate);
            var destroy = new RuntimeHostEnvelope
            {
                ProtocolVersion = "1.0", RequestId = Guid.NewGuid().ToString("D"),
                DestroyRequest = RuntimeHostProtocolMapper.ToProtocol(handle)
            };
            await foreach (var response in dispatcher.DispatchAsync(destroy))
            {
                Assert.False(response.OperationResponse.Success);
                Assert.Equal("workload-destruction-unconfirmed", response.OperationResponse.ErrorCode);
            }
            Assert.True(gate.IsHandleAuthorized(handle));
            backend.PreserveOnDestroy = false;
            backend.DestroyEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            backend.ReleaseDestroy = new(TaskCreationOptions.RunContinuationsAsynchronously);
            static async Task<RuntimeHostEnvelope> Run(RuntimeHostRequestDispatcher target, RuntimeHostEnvelope envelope)
            {
                await foreach (var response in target.DispatchAsync(envelope)) return response;
                throw new InvalidOperationException("Missing operation response.");
            }
            var destroying = Run(dispatcher, destroy);
            await backend.DestroyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var starting = Run(dispatcher, new RuntimeHostEnvelope
            {
                ProtocolVersion = "1.0", RequestId = Guid.NewGuid().ToString("D"),
                StartRequest = RuntimeHostProtocolMapper.ToProtocol(handle)
            });
            Assert.False(starting.IsCompleted);
            backend.ReleaseDestroy.SetResult();
            Assert.True((await destroying.WaitAsync(TimeSpan.FromSeconds(5))).OperationResponse.Success);
            Assert.False((await starting.WaitAsync(TimeSpan.FromSeconds(5))).OperationResponse.Success);
            Assert.False(gate.IsHandleAuthorized(handle, allowTermination: true));
            // Reopen the persisted privileged state; replay succeeds even without a backend.
            var reopened = new RuntimeHostAuthorizationGate(options, TimeProvider.System);
            dispatcher = new RuntimeHostRequestDispatcher([], [], reopened);
            await foreach (var response in dispatcher.DispatchAsync(destroy)) Assert.True(response.OperationResponse.Success);
            destroy.DestroyRequest = RuntimeHostProtocolMapper.ToProtocol(handle with { ProviderInstanceId = "forged" });
            await foreach (var response in dispatcher.DispatchAsync(destroy)) Assert.False(response.OperationResponse.Success);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class BackendAdapter(InMemoryAgentIsolationProvider inner) : IPlatformIsolationBackend
    {
        public bool PreserveOnDestroy { get; set; }
        public TaskCompletionSource? DestroyEntered { get; set; }
        public TaskCompletionSource? ReleaseDestroy { get; set; }
        public IsolationProviderDescriptor Descriptor => inner.Descriptor;
        public Task<IsolationProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default) => inner.ProbeAsync(cancellationToken);
        public Task<IsolationWorkloadHandle> CreateAsync(WorkloadSpecification workload, CancellationToken cancellationToken = default) => inner.CreateAsync(workload, cancellationToken);
        public Task StartAsync(IsolationWorkloadHandle handle, CancellationToken cancellationToken = default) => inner.StartAsync(handle, cancellationToken);
        public Task<IsolationWorkloadStatus?> InspectAsync(IsolationWorkloadHandle handle, CancellationToken cancellationToken = default) => inner.InspectAsync(handle, cancellationToken);
        public Task StopAsync(IsolationWorkloadHandle handle, TimeSpan gracePeriod, CancellationToken cancellationToken = default) => inner.StopAsync(handle, gracePeriod, cancellationToken);
        public async Task DestroyAsync(IsolationWorkloadHandle handle, CancellationToken cancellationToken = default)
        {
            DestroyEntered?.TrySetResult();
            if (ReleaseDestroy is not null) await ReleaseDestroy.Task.WaitAsync(cancellationToken);
            if (!PreserveOnDestroy) await inner.DestroyAsync(handle, cancellationToken);
        }
        public IAsyncEnumerable<IsolationLogChunk> StreamLogsAsync(IsolationWorkloadHandle handle, int maximumBytes, CancellationToken cancellationToken = default) => inner.StreamLogsAsync(handle, maximumBytes, cancellationToken);
    }

    private sealed class TestGuestConnector(string providerId) : IPlatformGuestChannelConnector
    {
        public string ProviderId { get; } = providerId;
        public Task<Stream> OpenGuestChannelAsync(
            IsolationWorkloadHandle handle,
            CancellationToken cancellationToken = default) => Task.FromResult<Stream>(Stream.Null);
    }

    private sealed class FailingBackend(IsolationProviderDescriptor descriptor) : IPlatformIsolationBackend
    {
        public IsolationProviderDescriptor Descriptor { get; } = descriptor;
        public Task<IsolationProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new IsolationProviderProbeResult(Descriptor, true, null, null));
        public Task<IsolationWorkloadHandle> CreateAsync(
            WorkloadSpecification workload,
            CancellationToken cancellationToken = default) =>
            throw new IOException("The test backend could not create a VM.");
        public Task StartAsync(IsolationWorkloadHandle handle, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IsolationWorkloadStatus?> InspectAsync(IsolationWorkloadHandle handle, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task StopAsync(IsolationWorkloadHandle handle, TimeSpan gracePeriod, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task DestroyAsync(IsolationWorkloadHandle handle, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public async IAsyncEnumerable<IsolationLogChunk> StreamLogsAsync(
            IsolationWorkloadHandle handle,
            int maximumBytes,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class UnavailableBackend(IsolationProviderDescriptor descriptor) : IPlatformIsolationBackend
    {
        public IsolationProviderDescriptor Descriptor { get; } = descriptor;
        public Task<IsolationProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new IsolationProviderProbeResult(Descriptor, true, null, null));
        public Task<IsolationWorkloadHandle> CreateAsync(
            WorkloadSpecification workload,
            CancellationToken cancellationToken = default) =>
            throw new IsolationUnavailableException(
                "Platform helper rejected the operation (hyperv-command-failed): New-VM permission denied.");
        public Task StartAsync(IsolationWorkloadHandle handle, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IsolationWorkloadStatus?> InspectAsync(IsolationWorkloadHandle handle, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task StopAsync(IsolationWorkloadHandle handle, TimeSpan gracePeriod, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task DestroyAsync(IsolationWorkloadHandle handle, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public async IAsyncEnumerable<IsolationLogChunk> StreamLogsAsync(
            IsolationWorkloadHandle handle,
            int maximumBytes,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
