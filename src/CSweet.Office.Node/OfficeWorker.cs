using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using CSweet.Office.Runtime.Abstractions;
using CSweet.Office.Runtime.Protocol;
using CSweet.Office.Contracts.ControlPlane;
using Grpc.Core;
using Grpc.Net.Client;

namespace CSweet.Office.Node;

public sealed partial class OfficeWorker(
    OfficeOptions options,
    OfficeStateStore stateStore,
    RuntimeHostInventory inventory,
    OfficeArtifactCache artifactCache,
    IEnumerable<IAgentIsolationProvider> isolationProviders,
    IHttpClientFactory httpClientFactory,
    ControlPlaneServerCertificateValidator certificateValidator,
    ILogger<OfficeWorker> logger) : BackgroundService
{
    private readonly IReadOnlyDictionary<string, IAgentIsolationProvider> _providers = isolationProviders
        .ToDictionary(x => x.Descriptor.ProviderId, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, (long Epoch, CancellationTokenSource Cancellation, TaskCompletionSource Finished)> _activeAssignments = [];
    private readonly SemaphoreSlim _workloadSlots = new(Math.Max(1, options.MaximumConcurrentWorkloads));
    private readonly AssignmentStopJournal _stopJournal = new(options);

    /// <summary>
    /// How often a held assignment's lease is renewed. Headquarters grants 60 seconds from assignment and
    /// renewals keep it alive, so renewal must cover the whole time the Office holds the assignment.
    /// </summary>
    internal TimeSpan LeaseRenewalInterval { get; init; } = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        OfficeState? processSession = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var certificate = stateStore.GetOrCreateCertificate();
                try
                {
                    var state = processSession ?? await stateStore.LoadAsync(stoppingToken) ??
                        await EnrollAsync(certificate, stoppingToken);
                    if (processSession is null)
                    {
                        _stopJournal.RestoreMaintenance(state.OfficeId, stateStore);
                        if (state.SessionEpoch == long.MaxValue)
                            throw new InvalidDataException("The office session epoch is exhausted.");
                        var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        var nextEpoch = Math.Max(state.SessionEpoch + 1, nowEpoch);
                        state = state with { SessionEpoch = nextEpoch };
                        await stateStore.SaveAsync(state, stoppingToken);
                        processSession = state;
                    }
                    Desktop.OfficeHealth.Publish(options, state, "Connecting", _activeAssignments.Count);
                    await PinRuntimeHostTrustAsync(state, stoppingToken);
                    var operational = await RefreshOperationalCertificateAsync(state, certificate, stoppingToken);
                    if (!ReferenceEquals(operational, certificate))
                    {
                        certificate.Dispose();
                        certificate = operational;
                    }
                    await RunControlSessionAsync(state, certificate, stoppingToken);
                }
                finally { certificate.Dispose(); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogError(exception, "The office control session ended; reconnecting.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task<OfficeState> EnrollAsync(X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        var token = options.EnrollmentToken;
        string? enrollmentTokenPath = null;
        if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(options.EnrollmentTokenFilePath))
        {
            var tokenPath = Path.GetFullPath(options.EnrollmentTokenFilePath);
            try
            {
                token = (await File.ReadAllTextAsync(tokenPath, cancellationToken)).Trim();
                enrollmentTokenPath = tokenPath;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("The protected enrollment-token input could not be read.", exception);
            }
        }
        if (string.IsNullOrWhiteSpace(token) && !Console.IsInputRedirected)
            throw new InvalidOperationException("An enrollment token must be supplied through protected installer configuration or stdin.");
        if (string.IsNullOrWhiteSpace(token))
            token = (await Console.In.ReadLineAsync(cancellationToken))?.Trim();
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("The enrollment token is missing.");
        var parts = token.StartsWith("office1:", StringComparison.Ordinal) ? token.Split(':') : null;
        if (parts != null)
        {
            if (parts.Length != 4 || !Desktop.OfficeDesktopInstaller.ValidToken(parts[1])) throw new InvalidDataException("Invalid protected Office link.");
            token = parts[1];
        }
        var providers = await inventory.ProbeAsync(cancellationToken);
        var request = new ClaimOfficeRequest(
            token ?? string.Empty, options.OfficeName, Environment.MachineName, RuntimeHostInventory.Platform(),
            RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            typeof(OfficeWorker).Assembly.GetName().Version?.ToString(3) ?? "1.0.0", "1.0",
            certificate.Thumbprint, certificate.SerialNumber,
            new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero),
            OfficeStateStore.CreateCertificateSigningRequestPem(certificate),
            options.AllocatableCpuCount, options.AllocatableMemoryMb, options.AllocatableDiskMb,
            options.MaximumConcurrentWorkloads, providers, options.SecurityPosture(),
            options.AssistedSetupSessionId);
        if (parts != null)
        {
            using var key = RSA.Create();
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(parts[3]), out _);
            request = request with { LinkProof = OfficeLinkClaimProof.Sign(request,
                long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture), key) };
        }
        var client = httpClientFactory.CreateClient("control-plane");
        using var response = await client.PostAsJsonAsync("api/offices/claim", request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        ClaimOfficeResponse? result;
        try
        {
            result = JsonSerializer.Deserialize<ClaimOfficeResponse>(
                responseBody, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException exception)
        {
            var details = responseBody.Trim();
            if (details.Length > 512) details = details[..512];
            throw new InvalidOperationException(
                $"The control plane returned HTTP {(int)response.StatusCode} with an invalid enrollment response" +
                (details.Length == 0 ? "." : $": {details}"), exception);
        }
        if (result is null)
            throw new InvalidDataException("The control plane returned an empty enrollment response.");
        if (!response.IsSuccessStatusCode || !result.Succeeded || result.OfficeId is null ||
            string.IsNullOrWhiteSpace(result.EnrollmentReceipt) || string.IsNullOrWhiteSpace(result.AssignmentSigningKeyId) ||
            string.IsNullOrWhiteSpace(result.AssignmentVerificationPublicKeyBase64))
            throw new InvalidOperationException($"Office enrollment failed ({result.ErrorCode ?? "unknown"}): {result.Message}");
        byte[] assignmentPublicKey;
        try
        {
            assignmentPublicKey = Convert.FromBase64String(result.AssignmentVerificationPublicKeyBase64);
            using var parsedKey = ECDsa.Create();
            parsedKey.ImportSubjectPublicKeyInfo(assignmentPublicKey, out var read);
            if (read != assignmentPublicKey.Length) throw new CryptographicException("The assignment key contains trailing data.");
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            throw new InvalidDataException("The control plane returned an invalid assignment verification identity.", exception);
        }
        options.EnrollmentToken = string.Empty;
        var state = new OfficeState(result.OfficeId.Value, result.EnrollmentReceipt,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), stateStore.GetCertificatePath(),
            result.AssignmentSigningKeyId, Convert.ToBase64String(assignmentPublicKey));
        await stateStore.SaveAsync(state, cancellationToken);
        if (enrollmentTokenPath is not null)
        {
            try { File.Delete(enrollmentTokenPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception,
                    "The consumed enrollment-token file could not be removed from {EnrollmentTokenPath}.",
                    enrollmentTokenPath);
            }
        }
        logger.LogInformation("Office {OfficeId} enrolled and is awaiting administrator approval.", state.OfficeId);
        return state;
    }

    private async Task PinRuntimeHostTrustAsync(OfficeState state, CancellationToken cancellationToken)
    {
        foreach (var client in _providers.Values.OfType<IRuntimeHostClient>())
            await client.PinHeadquartersTrustAsync(new PinnedHeadquartersTrust(
                state.OfficeId,
                state.AssignmentSigningKeyId,
                Convert.FromBase64String(state.AssignmentVerificationPublicKeyBase64)), cancellationToken);
    }

    internal async Task<X509Certificate2> RefreshOperationalCertificateAsync(
        OfficeState state,
        X509Certificate2 current,
        CancellationToken cancellationToken)
    {
        var bootstrapCertificate = string.Equals(current.Subject, current.Issuer, StringComparison.OrdinalIgnoreCase);
        var lifetime = current.NotAfter.ToUniversalTime() - current.NotBefore.ToUniversalTime();
        var renewalLead = TimeSpan.FromTicks(Math.Min(TimeSpan.FromHours(6).Ticks, lifetime.Ticks / 4));
        if (!bootstrapCertificate && current.NotAfter.ToUniversalTime() > DateTime.UtcNow.Add(renewalLead)) return current;
        if (!bootstrapCertificate && current.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
            return await RecoverOperationalCertificateAsync(state, current, cancellationToken);
        using var client = bootstrapCertificate
            ? httpClientFactory.CreateClient("control-plane")
            : CreateMutualTlsClient(current);
        using var response = await client.PostAsJsonAsync(
            $"api/offices/{state.OfficeId:D}/certificate",
            new OfficeCertificateRequest(bootstrapCertificate ? state.EnrollmentReceipt : string.Empty),
            cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            return bootstrapCertificate ? current :
                await RecoverOperationalCertificateAsync(state, current, cancellationToken);
        response.EnsureSuccessStatusCode();
        var issued = await response.Content.ReadFromJsonAsync<OfficeCertificateResponse>(cancellationToken)
            ?? throw new InvalidDataException("The operational certificate response was empty.");
        if (!issued.Succeeded || string.IsNullOrWhiteSpace(issued.CertificateBase64))
            return current;
        if (string.Equals(Normalize(current.Thumbprint), Normalize(issued.CertificateThumbprint ?? string.Empty),
                StringComparison.Ordinal))
            return current;
        var installed = stateStore.InstallOperationalCertificate(current, issued.CertificateBase64, issued.CertificateThumbprint);
        if (!string.Equals(Normalize(installed.Thumbprint), Normalize(issued.CertificateThumbprint ?? string.Empty),
                StringComparison.Ordinal))
        {
            installed.Dispose();
            throw new CryptographicException("The issued operational certificate thumbprint did not match.");
        }
        logger.LogInformation("Installed rotated operational certificate {Thumbprint} expiring at {ExpiresAt}.",
            installed.Thumbprint, installed.NotAfter);
        return installed;
    }

    internal async Task<X509Certificate2> RecoverOperationalCertificateAsync(
        OfficeState state, X509Certificate2 current, CancellationToken cancellationToken)
    {
        // Server authentication (including any configured pin) remains mandatory. No expired
        // client certificate or reusable bootstrap receipt is sent to this endpoint.
        using var client = httpClientFactory.CreateClient("control-plane");
        client.Timeout = TimeSpan.FromSeconds(20);
        using var challengeResponse = await client.PostAsync(
            $"api/offices/{state.OfficeId:D}/certificate/challenge", null, cancellationToken);
        challengeResponse.EnsureSuccessStatusCode();
        var challenge = await challengeResponse.Content.ReadFromJsonAsync<OfficeCertificateChallengeResponse>(cancellationToken)
            ?? throw new InvalidDataException("The identity recovery challenge was empty.");
        if (challenge.Challenge is null || challenge.Challenge.Length != 44 ||
            challenge.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("The identity recovery challenge is invalid or expired.");
        using var key = current.GetECDsaPrivateKey()
            ?? throw new CryptographicException("The enrolled Office private key is unavailable; administrator recovery is required.");
        var signature = key.SignData(OfficeCertificateRecoveryProof.Payload(state.OfficeId, challenge.Challenge),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        using var response = await client.PostAsJsonAsync($"api/offices/{state.OfficeId:D}/certificate/recover",
            new OfficeCertificateRecoveryRequest(challenge.Challenge, Convert.ToBase64String(signature)), cancellationToken);
        response.EnsureSuccessStatusCode();
        var issued = await response.Content.ReadFromJsonAsync<OfficeCertificateResponse>(cancellationToken)
            ?? throw new InvalidDataException("The identity recovery response was empty.");
        if (!issued.Succeeded || string.IsNullOrWhiteSpace(issued.CertificateBase64) ||
            string.IsNullOrWhiteSpace(issued.CertificateThumbprint))
            throw new InvalidDataException("Headquarters rejected Office identity recovery.");
        var installed = stateStore.InstallOperationalCertificate(current, issued.CertificateBase64, issued.CertificateThumbprint);
        logger.LogInformation("Recovered operational certificate for approved Office {OfficeId}; expires at {ExpiresAt}.",
            state.OfficeId, installed.NotAfter);
        return installed;
    }

    private async Task RenewDuringSessionAsync(OfficeState state, OfficeCertificateLease certificates,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var current = certificates.Current;
                var refreshed = await RefreshOperationalCertificateAsync(state, current, timeout.Token);
                if (!ReferenceEquals(current, refreshed)) certificates.Update(refreshed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Office certificate renewal failed; retrying in one minute.");
            }
        }
    }

    private HttpClient CreateMutualTlsClient(X509Certificate2 certificate)
    {
        var handler = certificateValidator.CreateHttpClientHandler(certificate);
        return new HttpClient(handler) { BaseAddress = new Uri(options.ControlPlaneUrl) };
    }

    private async Task RunControlSessionAsync(
        OfficeState state,
        X509Certificate2 certificate,
        CancellationToken cancellationToken)
    {
        var providers = await inventory.ProbeAsync(cancellationToken);
        if (string.Equals(certificate.Subject, certificate.Issuer, StringComparison.OrdinalIgnoreCase))
        {
            var http = httpClientFactory.CreateClient("control-plane");
            using var heartbeat = await http.PostAsJsonAsync($"api/offices/{state.OfficeId:D}/heartbeat",
                new OfficeHeartbeatRequest(state.EnrollmentReceipt, state.SessionEpoch,
                    options.AllocatableCpuCount, options.AllocatableMemoryMb, options.AllocatableDiskMb,
                    options.MaximumConcurrentWorkloads, providers, options.SecurityPosture(), typeof(OfficeWorker).Assembly.GetName().Version!.ToString(3)), cancellationToken);
            heartbeat.EnsureSuccessStatusCode();
        }

        using var certificates = new OfficeCertificateLease(certificate);
        using var renewalLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var handler = certificateValidator.CreateRotatingHttpHandler(() => certificates.Current);
        using var channel = GrpcChannel.ForAddress(options.ControlPlaneUrl, new GrpcChannelOptions { HttpHandler = handler });
        var client = new OfficeGateway.OfficeGatewayClient(channel);
        var renewalTask = RenewDuringSessionAsync(state, certificates, renewalLifetime.Token);
        try
        {
            await RunControlConnectionsAsync(state, client, cancellationToken, certificates);
        }
        finally
        {
            renewalLifetime.Cancel();
            try { await renewalTask; }
            catch (OperationCanceledException) when (renewalLifetime.IsCancellationRequested) { }
        }
    }

    internal async Task RunControlConnectionsAsync(OfficeState state,
        OfficeGateway.OfficeGatewayClient client, CancellationToken cancellationToken, OfficeCertificateLease? certificates = null)
    {
        // Keep the gRPC channel and workload cancellation independent of an individual
        // control call. SEC-INV-06 still binds every message to the same Office epoch.
        var writer = new ReconnectingControlWriter(TimeSpan.FromSeconds(20));
        using var writerLock = new SemaphoreSlim(1, 1);
        using var relayLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref computeInventory, null);
        Volatile.Write(ref lastSentComputeOperation, "");
        var relay = certificates is null ? Task.CompletedTask : RelayComputeAsync(state, certificates, relayLifetime.Token);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var connectionLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var call = client.Connect(cancellationToken: connectionLifetime.Token);
                writer.Attach(call.RequestStream);
                var authenticated = 0;
                var readTask = ReadControlMessagesAsync(call.ResponseStream, writer, writerLock,
                    client, state, connectionLifetime.Token, cancellationToken, () => Interlocked.Exchange(ref authenticated, 1));
                try
                {
                    var sendInventory = true;
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var heartbeat = new OfficeHeartbeat
                        {
                            OfficeVersion = typeof(OfficeWorker).Assembly.GetName().Version!.ToString(3),
                            ComputeOffer = Volatile.Read(ref computeInventory)?.Offer,
                            OccurredAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                            AllocatableCpuCount = options.AllocatableCpuCount,
                            AllocatableMemoryMb = options.AllocatableMemoryMb,
                            AllocatableDiskMb = options.AllocatableDiskMb,
                            MaximumConcurrentWorkloads = options.MaximumConcurrentWorkloads
                        };
                        heartbeat.SecurityPosture = ProviderInventory(options.SecurityPosture());
                        if (sendInventory)
                        {
                            heartbeat.Providers.AddRange((await inventory.ProbeAsync(connectionLifetime.Token)).Select(ProviderInventory));
                            sendInventory = false;
                        }
                        await writer.WriteConnectedAsync(call.RequestStream, new OfficeControlMessage
                        {
                            ProtocolVersion = "1.0",
                            OfficeId = state.OfficeId.ToString("D"),
                            SessionEpoch = state.SessionEpoch,
                            Heartbeat = heartbeat
                        }, cancellationToken);
                        if (Volatile.Read(ref authenticated) != 0)
                            Desktop.OfficeHealth.Publish(options, state, "Connected", _activeAssignments.Count);
                        if (certificates is not null && Volatile.Read(ref computeInventory)?.Result is { } result)
                        {
                            var report = SignComputeResult(state, certificates.Current, result, out var operationId);
                            await writer.WriteConnectedAsync(call.RequestStream, report, connectionLifetime.Token);
                            Volatile.Write(ref lastSentComputeOperation, operationId);
                        }
                        if (certificates is not null && Volatile.Read(ref computeInventory)?.Maintenance is { } maintenance)
                            await writer.WriteConnectedAsync(call.RequestStream, SignComputeMaintenance(state, certificates.Current, maintenance), connectionLifetime.Token);
                        await ReplayStopsAsync(writer, writerLock, state, connectionLifetime.Token);
                        await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken));
                        if (readTask.IsCompleted)
                        {
                            await readTask;
                            throw new IOException("The Office control stream ended.");
                        }
                    }
                }
                catch (Exception exception) when (ReconnectingControlWriter.IsTransient(exception) && !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "The Office control stream ended; reconnecting while active workload tunnels remain open.");
                }
                finally
                {
                    Desktop.OfficeHealth.Publish(options, state, "Reconnecting", _activeAssignments.Count);
                    writer.Detach(call.RequestStream);
                    await connectionLifetime.CancelAsync();
                    try { await readTask; }
                    catch (Exception exception) { logger.LogDebug(exception, "The previous Office control reader ended."); }
                }
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
        finally
        {
            // Explicit shutdown or rejected identity still stops workloads. A transient
            // connection loss stays inside the loop; sends have a bounded reconnect grace.
            var activeAssignments = _activeAssignments.Values.ToArray();
            await relayLifetime.CancelAsync();
            try { await relay; } catch (OperationCanceledException) when (relayLifetime.IsCancellationRequested) { }
            foreach (var active in activeAssignments)
            {
                try { await active.Cancellation.CancelAsync(); }
                catch (ObjectDisposedException) { /* Assignment cleanup won the race. */ }
            }
            try { await Task.WhenAll(activeAssignments.Select(x => x.Finished.Task)).WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException) { logger.LogWarning("Office shutdown cleanup remains pending in the durable stop journal."); }
        }
    }

    private static OfficeProviderInventory ProviderInventory(RegisterOfficeProviderRequest provider) => new()
    {
        ProviderId = provider.ProviderId,
        ProviderVersion = provider.ProviderVersion,
        BrokerProtocolVersion = provider.BrokerProtocolVersion,
        GuestImageDigest = provider.GuestImageDigest,
        CertificationSuiteVersion = provider.CertificationSuiteVersion,
        CertificationEvidenceDigest = provider.CertificationEvidenceDigest,
        CertifiedAtUnixSeconds = provider.CertifiedAt.ToUnixTimeSeconds(),
        CertificationExpiresAtUnixSeconds = provider.CertificationExpiresAt?.ToUnixTimeSeconds() ?? 0,
        SupportsBuilderWorkloads = provider.SupportsBuilderWorkloads,
        SupportsRuntimeWorkloads = provider.SupportsRuntimeWorkloads,
        SupportsToolchainBuildWorkloads = provider.SupportsToolchainBuildWorkloads,
        SupportsPublicInternet = provider.SupportsPublicInternet,
        IsAvailable = provider.IsAvailable,
        UnavailableReason = provider.UnavailableReason ?? string.Empty
    };

    private static OfficeSecurityPosture ProviderInventory(OfficeSecurityPostureReport report)
    {
        var posture = new OfficeSecurityPosture
        {
            Profile = report.Profile,
            MixedUseHost = report.MixedUseHost,
            DevelopmentAssignmentsAllowed = report.DevelopmentAssignmentsAllowed,
            EvaluatedAtUnixSeconds = report.EvaluatedAt.ToUnixTimeSeconds()
        };
        posture.EnabledControls.AddRange(report.EnabledControls);
        posture.MissingControls.AddRange(report.MissingControls);
        return posture;
    }

    private async Task ReadControlMessagesAsync(
        IAsyncStreamReader<HeadquartersControlMessage> stream,
        IClientStreamWriter<OfficeControlMessage> writer,
        SemaphoreSlim writerLock,
        OfficeGateway.OfficeGatewayClient gatewayClient,
        OfficeState state,
        CancellationToken cancellationToken,
        CancellationToken assignmentLifetime,
        Action authenticated)
    {
        using var assignmentVerificationKey = ECDsa.Create();
        var assignmentPublicKey = Convert.FromBase64String(state.AssignmentVerificationPublicKeyBase64);
        assignmentVerificationKey.ImportSubjectPublicKeyInfo(assignmentPublicKey, out var importedBytes);
        if (importedBytes != assignmentPublicKey.Length)
            throw new InvalidDataException("The pinned assignment verification key contains trailing data.");
        var assignmentSigningKeyId = state.AssignmentSigningKeyId;
        try
        {
        await foreach (var message in stream.ReadAllAsync(cancellationToken))
        {
            if (message.OfficeId != state.OfficeId.ToString("D") || message.SessionEpoch != state.SessionEpoch)
                throw new InvalidDataException("The control-plane message was not bound to this node session.");
            if (message.BodyCase == HeadquartersControlMessage.BodyOneofCase.Hello)
            {
                if (message.Hello.AssignmentVerificationPublicKey.Length is < 64 or > 1024 ||
                    string.IsNullOrWhiteSpace(message.Hello.AssignmentSigningKeyId))
                    throw new InvalidDataException("The gateway signing identity is invalid.");
                if (!string.Equals(message.Hello.AssignmentSigningKeyId, assignmentSigningKeyId, StringComparison.Ordinal) ||
                    !CryptographicOperations.FixedTimeEquals(
                        message.Hello.AssignmentVerificationPublicKey.Span, assignmentPublicKey))
                    throw new InvalidDataException("The gateway signing identity does not match the identity pinned during enrollment.");
                authenticated();
            }
            else if (message.BodyCase == HeadquartersControlMessage.BodyOneofCase.Assignment)
            {
                try
                {
                    ValidateAssignment(message.Assignment, state.OfficeId,
                        assignmentVerificationKey, assignmentSigningKeyId);
                }
                catch (InvalidDataException exception)
                {
                    logger.LogError(exception,
                        "Rejected assignment {AssignmentId} epoch {FencingEpoch} before execution.",
                        message.Assignment.AssignmentId,
                        message.Assignment.FencingEpoch);
                    await SendStatusAsync(writer, writerLock, state, message.Assignment,
                        "Failed", "assignment-envelope-invalid",
                        "The Office rejected the signed assignment envelope. " +
                        "Verify that headquarters and Office use compatible contract versions.",
                        null, null, cancellationToken);
                    continue;
                }
                logger.LogInformation("Received fenced workload assignment {AssignmentId} at epoch {Epoch}.",
                    message.Assignment.AssignmentId, message.Assignment.FencingEpoch);
                var assignmentId = Guid.Parse(message.Assignment.AssignmentId);
                var assignmentCancellation = CancellationTokenSource.CreateLinkedTokenSource(assignmentLifetime);
                // Journal every received epoch even when the previous one still owns the slot.
                // A later recovery hint can then durably retire the skipped attempt.
                if (!_stopJournal.TryBegin(state.OfficeId, assignmentId,
                        message.Assignment.FencingEpoch, message.Assignment.ProviderId))
                {
                    assignmentCancellation.Dispose();
                    continue;
                }
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_activeAssignments.TryAdd(assignmentId, (message.Assignment.FencingEpoch, assignmentCancellation, finished)))
                {
                    stateStore.MarkAssignmentActive(assignmentId);
                    _ = ExecuteAssignmentAsync(message.Assignment, writer, writerLock, gatewayClient, state,
                        assignmentCancellation, finished).ContinueWith(task =>
                        {
                            if (task.Exception is not null)
                                logger.LogError(task.Exception, "Execution assignment {AssignmentId} failed.", assignmentId);
                        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
                else
                    assignmentCancellation.Dispose();
            }
            else if (message.BodyCase == HeadquartersControlMessage.BodyOneofCase.ComputeDispatch)
            {
                if (message.ComputeDispatch.PacketJson.Length is > 0 and <= 1024 * 1024)
                    computeInbox.Writer.TryWrite(new() { SignedPacket = message.ComputeDispatch.PacketJson });
            }
            else if (message.BodyCase == HeadquartersControlMessage.BodyOneofCase.ComputeReceipt)
                computeInbox.Writer.TryWrite(new() { SignedReceipt = Google.Protobuf.MessageExtensions.ToByteString(message.ComputeReceipt) });
            else if (message.BodyCase == HeadquartersControlMessage.BodyOneofCase.ComputeMaintenanceReceipt)
                computeInbox.Writer.TryWrite(new() { MaintenanceReceipt = Google.Protobuf.MessageExtensions.ToByteString(message.ComputeMaintenanceReceipt) });
            else if (message.BodyCase == HeadquartersControlMessage.BodyOneofCase.ReconcileAssignmentStop)
            {
                var stop = message.ReconcileAssignmentStop;
                if (!Guid.TryParse(stop.AssignmentId, out var stopId))
                    throw new InvalidDataException("Invalid teardown assignment identity.");
                _stopJournal.RequestStop(state.OfficeId, stopId, stop.FencingEpoch, stop.ProviderId);
                if (_activeAssignments.TryGetValue(stopId, out var active) && active.Epoch == stop.FencingEpoch)
                    active.Cancellation.Cancel();
            }
            else if (message.BodyCase == HeadquartersControlMessage.BodyOneofCase.AssignmentStopReceipt)
            {
                var receipt = message.AssignmentStopReceipt;
                if (receipt.Accepted && Guid.TryParse(receipt.AssignmentId, out var stoppedId))
                    _stopJournal.Acknowledge(state.OfficeId, stoppedId, receipt.FencingEpoch);
            }
            else if (message.BodyCase == HeadquartersControlMessage.BodyOneofCase.Fence)
            {
                if (Guid.TryParse(message.Fence.AssignmentId, out var fencedId) &&
                    _activeAssignments.TryGetValue(fencedId, out var active) && active.Epoch == message.Fence.FencingEpoch) active.Cancellation.Cancel();
                logger.LogWarning("Assignment {AssignmentId} was fenced at epoch {Epoch}: {Reason}",
                    message.Fence.AssignmentId, message.Fence.FencingEpoch, message.Fence.Reason);
            }
            else if (message.BodyCase == HeadquartersControlMessage.BodyOneofCase.Drain)
            {
                stateStore.SetDraining(message.Drain.Drain);
                logger.LogWarning("The node drain state changed to {Drain}: {Reason}",
                    message.Drain.Drain, message.Drain.Reason);
            }
        }
        }
        finally { }
    }

    private async Task ExecuteAssignmentAsync(
        WorkloadAssignment assignment,
        IClientStreamWriter<OfficeControlMessage> writer,
        SemaphoreSlim writerLock,
        OfficeGateway.OfficeGatewayClient gatewayClient,
        OfficeState state,
        CancellationTokenSource assignmentCancellation,
        TaskCompletionSource finished)
    {
        var assignmentId = Guid.Parse(assignment.AssignmentId);
        IsolationWorkloadHandle? handle = null;
        IAgentIsolationProvider? provider = null;
        CancellationTokenSource? tunnelLifetime = null;
        Task? tunnelTask = null;
        var enteredSlot = false;
        // Renew from the moment this Office holds the assignment, not from Running. Waiting for a slot,
        // fetching a new artifact, creating the VM and opening the guest channel can together take longer
        // than the 60-second lease; renewals that started only at Running let such slow boots expire
        // (Super Awesome Games, 2026-11-13: four runtimes that booted in 44-52 s died at exactly 60 s).
        using var renewalLifetime = CancellationTokenSource.CreateLinkedTokenSource(assignmentCancellation.Token);
        var renewalTask = RenewAssignmentLeaseAsync(writer, writerLock, state, assignment, renewalLifetime.Token);
        try
        {
            await _workloadSlots.WaitAsync(assignmentCancellation.Token);
            enteredSlot = true;
            if (!_providers.TryGetValue(assignment.ProviderId, out provider))
                throw new IsolationUnavailableException("The assigned provider is not installed on this node.");
            var specification = DeserializeSpecification(assignment.SpecificationJson);
            var artifactDigest = specification switch
            {
                RuntimeWorkloadSpecification runtime => runtime.Artifact.Digest,
                ToolchainBuildWorkloadSpecification toolchain => toolchain.AdapterArtifact.Digest,
                _ => null
            };
            if (artifactDigest is not null)
            {
                if (assignment.ArtifactReadToken.Length is < 32 or > 256)
                    throw new InvalidDataException("The runtime assignment does not contain a valid artifact read grant.");
                await artifactCache.EnsureAsync(
                    gatewayClient, state, assignment, artifactDigest, assignmentCancellation.Token);
            }
            await SendStatusAsync(writer, writerLock, state, assignment,
                "Starting", null, null, null, null, assignmentCancellation.Token);
            if (provider is not IRuntimeHostClient runtimeHost)
                throw new IsolationUnavailableException("The assigned provider does not enforce signed workload authorization.");
            _stopJournal.BeginCreate(_stopJournal.Read(state.OfficeId, assignmentId, assignment.FencingEpoch));
            handle = await runtimeHost.CreateAuthorizedAsync(specification,
                ToAuthorization(state, assignment), assignmentCancellation.Token);
            _stopJournal.Created(_stopJournal.Read(state.OfficeId, assignmentId, assignment.FencingEpoch), handle);
            await provider.StartAsync(handle, assignmentCancellation.Token);
            if (provider is not IAgentGuestChannelProvider guestChannels)
                throw new IsolationUnavailableException("The RuntimeHost provider does not expose a guest broker channel.");
            logger.LogInformation(
                "Assignment {AssignmentId} epoch {FencingEpoch} started provider {ProviderId}; waiting for the authenticated guest broker channel.",
                assignmentId, assignment.FencingEpoch, assignment.ProviderId);
            var guestStream = await guestChannels.OpenGuestChannelAsync(handle, assignmentCancellation.Token);
            logger.LogInformation(
                "Assignment {AssignmentId} epoch {FencingEpoch} opened the authenticated guest broker channel.",
                assignmentId, assignment.FencingEpoch);
            tunnelLifetime = CancellationTokenSource.CreateLinkedTokenSource(assignmentCancellation.Token);
            tunnelTask = RelayGuestChannelAsync(
                gatewayClient, guestStream, state, assignment, tunnelLifetime.Token);
            await SendStatusAsync(writer, writerLock, state, assignment,
                "Running", null, null, handle, null, assignmentCancellation.Token);

            while (!assignmentCancellation.IsCancellationRequested)
            {
                if (tunnelTask.IsFaulted) await tunnelTask;
                var status = await provider.InspectAsync(handle, assignmentCancellation.Token);
                if (status is null || status.State is IsolationWorkloadState.Destroyed or
                    IsolationWorkloadState.Failed or IsolationWorkloadState.Stopped)
                {
                    var completed = status is not null && status.State != IsolationWorkloadState.Failed &&
                        status.ExitCode.GetValueOrDefault() == 0 &&
                        status.TerminationReason is IsolationTerminationReason.None or IsolationTerminationReason.Completed;
                    var logs = await ReadLogsAsync(provider, handle, CancellationToken.None);
                    await SendStatusAsync(writer, writerLock, state, assignment,
                        completed ? "Completed" : "Failed",
                        completed ? null : status?.ErrorCode ?? "workload-failed",
                        completed ? null : "The isolated workload did not complete successfully.",
                        handle,
                        logs,
                        assignmentCancellation.Token);
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), assignmentCancellation.Token);
            }
        }
        catch (OperationCanceledException) when (assignmentCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Assignment {AssignmentId} epoch {FencingEpoch} failed while executing provider {ProviderId}.",
                assignmentId, assignment.FencingEpoch, assignment.ProviderId);
            // Do not postpone teardown for another reconnect window after a disconnected
            // report already timed out. The durable stop journal will report its outcome.
            if (writer is ReconnectingControlWriter { IsConnected: false }) return;
            try
            {
                using var reportTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var failure = DescribeExecutionFailure(exception);
                await SendStatusAsync(writer, writerLock, state, assignment,
                    "Failed", failure.FailureCode, failure.SanitizedFailure,
                    handle,
                    provider is not null && handle is not null
                        ? await ReadLogsAsync(provider, handle, CancellationToken.None)
                        : null,
                    reportTimeout.Token);
            }
            catch (Exception reportException)
            {
                logger.LogWarning(reportException, "Could not report assignment {AssignmentId} failure.", assignmentId);
            }
        }
        finally
        {
            await renewalLifetime.CancelAsync();
            await renewalTask;
            if (tunnelLifetime is not null)
            {
                await tunnelLifetime.CancelAsync();
                if (tunnelTask is not null)
                {
                    try { await tunnelTask; }
                    catch (OperationCanceledException) when (tunnelLifetime.IsCancellationRequested) { }
                    catch (IOException) when (tunnelLifetime.IsCancellationRequested) { }
                    catch (RpcException) when (tunnelLifetime.IsCancellationRequested) { }
                    catch (Exception exception) { logger.LogWarning(exception, "Guest tunnel ended during cleanup."); }
                }
                tunnelLifetime.Dispose();
            }
            try
            {
                using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var entry = _stopJournal.Read(state.OfficeId, assignmentId, assignment.FencingEpoch);
                if (entry.Phase == "creating" && handle is not null)
                {
                    _stopJournal.Created(entry, handle);
                    entry = _stopJournal.Read(state.OfficeId, assignmentId, assignment.FencingEpoch);
                }
                if (await _stopJournal.CleanupAsync(entry, provider, cleanupTimeout.Token) &&
                    !_stopJournal.HasUnconfirmed(state.OfficeId, assignmentId))
                    stateStore.MarkAssignmentInactive(assignmentId);
            }
            catch (Exception exception) { logger.LogWarning(exception, "Cleanup remains pending for assignment {AssignmentId}.", assignmentId); }
            if (enteredSlot) _workloadSlots.Release();
            _activeAssignments.TryRemove(assignmentId, out _);
            assignmentCancellation.Dispose();
            finished.TrySetResult();
        }
    }

    private async Task RenewAssignmentLeaseAsync(
        IClientStreamWriter<OfficeControlMessage> writer,
        SemaphoreSlim writerLock,
        OfficeState state,
        WorkloadAssignment assignment,
        CancellationToken cancellationToken)
    {
        // Renewal only reports that this Office still holds the assignment; it never extends the signed
        // authorization window. Headquarters re-checks fencing, node health and grants on every renewal
        // and answers a rejected one with a Fence, which cancels the assignment.
        using var timer = new PeriodicTimer(LeaseRenewalInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await SendAsync(writer, writerLock, Envelope(state, new AssignmentLeaseRenewal
                    {
                        AssignmentId = assignment.AssignmentId,
                        FencingEpoch = assignment.FencingEpoch,
                        RequestedExpiryUnixSeconds = DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds()
                    }), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                catch (Exception exception)
                {
                    // A lost renewal lets the lease lapse at Headquarters, which then fences the assignment.
                    // Keep trying: the control stream may reconnect before the lease runs out.
                    logger.LogWarning(exception, "Could not renew the lease for assignment {AssignmentId} epoch {FencingEpoch}.",
                        assignment.AssignmentId, assignment.FencingEpoch);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private static async Task RelayGuestChannelAsync(
        OfficeGateway.OfficeGatewayClient client,
        Stream guest,
        OfficeState state,
        WorkloadAssignment assignment,
        CancellationToken cancellationToken)
    {
        if (DeserializeSpecification(assignment.SpecificationJson) is RuntimeWorkloadSpecification { NetworkPolicy: not null } runtime)
        {
            await using (guest)
                await OfficeInternetTunnel.RunAsync(client, guest, state, assignment, runtime, cancellationToken);
            return;
        }
        await using (guest)
        using (var call = client.OpenWorkloadTunnel(cancellationToken: cancellationToken))
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            // OpenWorkloadTunnel cannot start the Headquarters broker session until it receives
            // the first bound frame. The Linux guest waits for Headquarters to send its boot
            // configuration before it writes anything, so waiting for guest bytes here creates
            // a three-way deadlock. Send an explicit empty opening frame before starting either
            // relay direction; it carries no guest data and is consumed as sequence zero.
            await call.RequestStream.WriteAsync(new WorkloadTunnelFrame
            {
                OfficeId = state.OfficeId.ToString("D"),
                AssignmentId = assignment.AssignmentId,
                FencingEpoch = assignment.FencingEpoch,
                SessionEpoch = state.SessionEpoch,
                Sequence = 0,
                Content = Google.Protobuf.ByteString.Empty,
                Completed = false
            }, cancellationToken);

            var upload = Task.Run(async () =>
            {
                var buffer = new byte[64 * 1024];
                long sequence = 1;
                while (true)
                {
                    var read = await guest.ReadAsync(buffer, lifetime.Token);
                    await call.RequestStream.WriteAsync(new WorkloadTunnelFrame
                    {
                        OfficeId = state.OfficeId.ToString("D"),
                        AssignmentId = assignment.AssignmentId,
                        FencingEpoch = assignment.FencingEpoch,
                        SessionEpoch = state.SessionEpoch,
                        Sequence = sequence++,
                        Content = read == 0
                            ? Google.Protobuf.ByteString.Empty
                            : Google.Protobuf.ByteString.CopyFrom(buffer, 0, read),
                        Completed = read == 0
                    }, lifetime.Token);
                    if (read == 0) break;
                }
                await call.RequestStream.CompleteAsync();
            }, lifetime.Token);
            var download = Task.Run(async () =>
            {
                long expectedSequence = 0;
                await foreach (var frame in call.ResponseStream.ReadAllAsync(lifetime.Token))
                {
                    if (frame.Sequence != expectedSequence++ || frame.FencingEpoch != assignment.FencingEpoch)
                        throw new InvalidDataException("The gateway returned an invalid guest-channel frame sequence.");
                    if (frame.Content.Length > 0)
                        await guest.WriteAsync(frame.Content.Memory, lifetime.Token);
                    if (frame.Completed) break;
                }
            }, lifetime.Token);
            var completed = await Task.WhenAny(upload, download);
            await completed;
            if (upload.IsCompletedSuccessfully) await download;
            await lifetime.CancelAsync();
        }
    }

    private static WorkloadSpecification DeserializeSpecification(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, MaxDepth = 32 };
        if (!document.RootElement.TryGetProperty("kind", out var kind) &&
            !document.RootElement.TryGetProperty("Kind", out kind))
            throw new InvalidDataException("The workload kind is missing.");
        return (WorkloadKind)kind.GetInt32() switch
        {
            WorkloadKind.Builder => JsonSerializer.Deserialize<BuilderWorkloadSpecification>(json, options)
                ?? throw new InvalidDataException("The builder workload specification is empty."),
            WorkloadKind.Runtime => JsonSerializer.Deserialize<RuntimeWorkloadSpecification>(json, options)
                ?? throw new InvalidDataException("The runtime workload specification is empty."),
            WorkloadKind.ToolchainBuild => JsonSerializer.Deserialize<ToolchainBuildWorkloadSpecification>(json, options)
                ?? throw new InvalidDataException("The toolchain workload specification is empty."),
            _ => throw new InvalidDataException("The workload kind is unsupported.")
        };
    }

    internal static (string FailureCode, string SanitizedFailure) DescribeExecutionFailure(
        Exception exception)
    {
        if (exception is IsolationUnavailableException)
            return ("isolation-provider-unavailable", SanitizeFailureDetail(exception.Message));

        if (exception is RpcException rpc)
        {
            return rpc.StatusCode switch
            {
                StatusCode.FailedPrecondition => (
                    "headquarters-broker-rejected",
                    "Headquarters rejected the authenticated guest broker session: " +
                    SanitizeFailureDetail(rpc.Status.Detail)),
                StatusCode.PermissionDenied or StatusCode.Unauthenticated => (
                    "headquarters-authorization-rejected",
                    "Headquarters rejected the Office authorization."),
                StatusCode.Unavailable or StatusCode.DeadlineExceeded => (
                    "headquarters-unavailable",
                    "The secure connection to Headquarters was unavailable while the workload was running."),
                _ => (
                    "headquarters-rpc-error",
                    $"The secure Headquarters connection failed ({rpc.StatusCode}).")
            };
        }

        return ("office-error",
            $"The Office could not execute the workload ({exception.GetType().Name}). " +
            "Review the Office Node service log using the assignment identifier.");
    }

    private static string SanitizeFailureDetail(string value)
    {
        var sanitized = new string(value
            .Where(character => !char.IsControl(character) || character is '\r' or '\n' or '\t')
            .Take(1500)
            .ToArray());
        return string.IsNullOrWhiteSpace(sanitized)
            ? "No additional detail was provided."
            : sanitized;
    }

    private static Task SendStatusAsync(
        IClientStreamWriter<OfficeControlMessage> writer,
        SemaphoreSlim writerLock,
        OfficeState state,
        WorkloadAssignment assignment,
        string status,
        string? failureCode,
        string? sanitizedFailure,
        IsolationWorkloadHandle? handle,
        string? logExcerpt,
        CancellationToken cancellationToken) => SendAsync(writer, writerLock,
            Envelope(state, new AssignmentStatusUpdate
            {
                AssignmentId = assignment.AssignmentId,
                FencingEpoch = assignment.FencingEpoch,
                Status = status,
                FailureCode = failureCode ?? string.Empty,
                SanitizedFailure = sanitizedFailure ?? string.Empty,
                ProviderInstanceId = handle?.ProviderInstanceId ?? string.Empty,
                LogExcerpt = logExcerpt ?? string.Empty
            }), cancellationToken);

    private static async Task<string?> ReadLogsAsync(
        IAgentIsolationProvider provider,
        IsolationWorkloadHandle handle,
        CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        await foreach (var chunk in provider.StreamLogsAsync(handle, 64 * 1024, cancellationToken))
        {
            var remaining = 64 * 1024 - (int)output.Length;
            if (remaining <= 0) break;
            await output.WriteAsync(chunk.Content[..Math.Min(remaining, chunk.Content.Length)], cancellationToken);
        }
        return output.Length == 0 ? null : System.Text.Encoding.UTF8.GetString(output.ToArray());
    }

    private static OfficeControlMessage Envelope(OfficeState state, AssignmentLeaseRenewal renewal) => new()
    {
        ProtocolVersion = "1.0",
        OfficeId = state.OfficeId.ToString("D"),
        SessionEpoch = state.SessionEpoch,
        LeaseRenewal = renewal
    };

    private static OfficeControlMessage Envelope(OfficeState state, AssignmentStatusUpdate status) => new()
    {
        ProtocolVersion = "1.0",
        OfficeId = state.OfficeId.ToString("D"),
        SessionEpoch = state.SessionEpoch,
        AssignmentStatus = status
    };

    private static async Task SendAsync(
        IClientStreamWriter<OfficeControlMessage> writer,
        SemaphoreSlim writerLock,
        OfficeControlMessage message,
        CancellationToken cancellationToken)
    {
        if (writer is ReconnectingControlWriter reconnecting)
        {
            await reconnecting.WriteAsync(message, cancellationToken);
            return;
        }
        await writerLock.WaitAsync(cancellationToken);
        try { await writer.WriteAsync(message, cancellationToken); }
        finally { writerLock.Release(); }
    }

    private static void ValidateAssignment(
        WorkloadAssignment assignment,
        Guid nodeId,
        ECDsa verificationKey,
        string keyId)
    {
        if (assignment.AuthorizationVersion != AssignmentEnvelope.CurrentAuthorizationVersion ||
            !string.Equals(keyId, assignment.SignatureKeyId, StringComparison.Ordinal) ||
            !Guid.TryParse(assignment.AssignmentId, out var assignmentId) ||
            !Guid.TryParse(assignment.WorkloadId, out var workloadId) ||
            assignmentId == Guid.Empty || workloadId == Guid.Empty || assignment.FencingEpoch < 1 ||
            string.IsNullOrWhiteSpace(assignment.ProviderId))
            throw new InvalidDataException("The assignment signing identity is unavailable.");
        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(assignment.IssuedAtUnixSeconds);
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(assignment.LeaseExpiresAtUnixSeconds);
        if (issuedAt > DateTimeOffset.UtcNow.AddMinutes(2) || expiresAt <= DateTimeOffset.UtcNow ||
            expiresAt - issuedAt > TimeSpan.FromMinutes(10))
            throw new InvalidDataException(
                $"Assignment {assignmentId:D} epoch {assignment.FencingEpoch} is outside its authorization lifetime.");
        var expectedDigest = AssignmentEnvelope.Digest(assignment.SpecificationJson);
        if (!string.Equals(expectedDigest, assignment.SpecificationSha256, StringComparison.Ordinal))
            throw new InvalidDataException(
                $"Assignment {assignmentId:D} epoch {assignment.FencingEpoch} has a specification digest mismatch " +
                $"(expected {expectedDigest}, received {assignment.SpecificationSha256}).");
        if (!verificationKey.VerifyData(
                AssignmentEnvelope.Payload(nodeId, assignmentId, workloadId, assignment.FencingEpoch,
                    assignment.ProviderId, assignment.SpecificationSha256, issuedAt, expiresAt),
                assignment.Signature.Span, HashAlgorithmName.SHA256))
            throw new InvalidDataException(
                $"Assignment {assignmentId:D} epoch {assignment.FencingEpoch} has an invalid signature for key {keyId}.");
    }

    private static CSweet.Office.Runtime.Abstractions.SignedWorkloadAuthorization ToAuthorization(
        OfficeState state,
        WorkloadAssignment assignment) => new(
            assignment.AuthorizationVersion,
            state.OfficeId,
            Guid.Parse(assignment.AssignmentId),
            Guid.Parse(assignment.WorkloadId),
            assignment.FencingEpoch,
            assignment.ProviderId,
            assignment.SpecificationJson,
            assignment.SpecificationSha256,
            assignment.SignatureKeyId,
            assignment.Signature.ToByteArray(),
            DateTimeOffset.FromUnixTimeSeconds(assignment.IssuedAtUnixSeconds),
            DateTimeOffset.FromUnixTimeSeconds(assignment.LeaseExpiresAtUnixSeconds));

    private static string Normalize(string value) =>
        new(value.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());
}
