using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using P = CSweet.Office.Runtime.Protocol;

namespace CSweet.Office.Runtime.LocalRpc;

public sealed class RuntimeHostRpcServer(
    RuntimeHostEndpointOptions endpointOptions,
    P.RuntimeHostRequestAuthenticator authenticator,
    RuntimeHostRequestDispatcher dispatcher,
    IEnumerable<CSweet.Office.Runtime.Abstractions.IPlatformGuestChannelConnector> guestChannelConnectors,
    RuntimeHostAuthorizationGate authorizationGate,
    ILogger<RuntimeHostRpcServer>? logger = null)
{
    private readonly ConcurrentDictionary<int, Task> _connections = [];
    private int _connectionId;
    private readonly IReadOnlyDictionary<string, CSweet.Office.Runtime.Abstractions.IPlatformGuestChannelConnector>
        _guestChannelConnectors = guestChannelConnectors.ToDictionary(x => x.ProviderId, StringComparer.Ordinal);

    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        endpointOptions.Validate();
        return OperatingSystem.IsWindows()
            ? RunNamedPipeAsync(cancellationToken)
            : RunUnixSocketAsync(cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    private async Task RunNamedPipeAsync(CancellationToken cancellationToken)
    {
        var pipeSecurity = CreateWindowsPipeSecurityForClients(
            endpointOptions.AllowedClientSids.Prepend(endpointOptions.AllowedClientSid)
                .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.Ordinal).ToArray());
        logger?.LogInformation(
            "RuntimeHost RPC server is listening on Windows named pipe {NamedPipeName}.",
            endpointOptions.NamedPipeName);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var pipe = NamedPipeServerStreamAcl.Create(
                    endpointOptions.NamedPipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.WriteThrough,
                    0,
                    0,
                    pipeSecurity,
                    HandleInheritability.None,
                    (PipeAccessRights)0);
                try
                {
                    await pipe.WaitForConnectionAsync(cancellationToken);
                    Track(HandleOwnedStreamAsync(pipe, cancellationToken));
                    pipe = null!;
                }
                finally
                {
                    pipe?.Dispose();
                }
            }
        }
        finally
        {
            await AwaitConnectionsAsync();
            logger?.LogInformation("RuntimeHost RPC server stopped accepting Windows named-pipe requests.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static PipeSecurity CreateWindowsPipeSecurity(string allowedClientSid) =>
        CreateWindowsPipeSecurityForClients([allowedClientSid]);

    [SupportedOSPlatform("windows")]
    private static PipeSecurity CreateWindowsPipeSecurityForClients(IReadOnlyList<string> allowedClientSids)
    {
        if (allowedClientSids.Count == 0)
            throw new InvalidOperationException("The RuntimeHost allowed client SIDs are not configured.");

        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var server = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("The RuntimeHost Windows service identity is unavailable.");
        security.AddAccessRule(new PipeAccessRule(
            server,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        foreach (var allowedClientSid in allowedClientSids)
        {
            SecurityIdentifier client;
            try { client = new SecurityIdentifier(allowedClientSid); }
            catch (ArgumentException exception)
            {
                throw new InvalidOperationException("A RuntimeHost allowed client SID is invalid.", exception);
            }
            security.AddAccessRule(new PipeAccessRule(
                client,
                // Windows maps duplex generic-write opens to FILE_CREATE_PIPE_INSTANCE (bit 0x4).
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize | PipeAccessRights.CreateNewInstance,
                AccessControlType.Allow));
        }
        return security;
    }

    [UnsupportedOSPlatform("windows")]
    private async Task RunUnixSocketAsync(CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(endpointOptions.UnixSocketPath);
        var parent = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("The runtime-host socket directory is invalid.");
        Directory.CreateDirectory(parent);
        if (File.Exists(path)) File.Delete(path);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        listener.Listen(128);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var socket = await listener.AcceptAsync(cancellationToken);
                Track(HandleOwnedStreamAsync(new NetworkStream(socket, ownsSocket: true), cancellationToken));
            }
        }
        finally
        {
            listener.Close();
            await AwaitConnectionsAsync();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private async Task HandleOwnedStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        await using (stream)
        {
            P.RuntimeHostEnvelope? request = null;
            var started = Stopwatch.GetTimestamp();
            try
            {
                request = await LengthDelimitedProtobuf.ReadAsync(
                    stream,
                    P.RuntimeHostEnvelope.Parser,
                    endpointOptions.MaximumFrameBytes,
                    cancellationToken);
                if (request is null)
                {
                    logger?.LogWarning("RuntimeHost client closed a connection before sending a request.");
                    return;
                }
                if (!string.Equals(request.ProtocolVersion, "1.0", StringComparison.Ordinal))
                {
                    logger?.LogWarning(
                        "RuntimeHost rejected request {RuntimeHostRequestId} with protocol version {ProtocolVersion}.",
                        request.RequestId, request.ProtocolVersion);
                    return;
                }
                var authentication = authenticator.Validate(request);
                if (!authentication.Accepted)
                {
                    logger?.LogWarning(
                        "RuntimeHost rejected unauthenticated {Operation} request {RuntimeHostRequestId}: {AuthenticationError}.",
                        request.BodyCase, request.RequestId, authentication.ErrorCode);
                    return;
                }

                logger?.LogInformation(
                    "RuntimeHost accepted {Operation} request {RuntimeHostRequestId}.",
                    request.BodyCase, request.RequestId);
                if (request.BodyCase == P.RuntimeHostEnvelope.BodyOneofCase.OpenGuestChannelRequest)
                {
                    await OpenGuestChannelAsync(stream, request, cancellationToken);
                    return;
                }
                if (request.ComputeExchange is { ArchiveTransport: true, OperationCase: P.ComputeExchange.OperationOneofCase.SignedPacket })
                {
                    await ExchangeComputeArchiveAsync(stream, request, cancellationToken);
                    return;
                }
                await foreach (var response in dispatcher.DispatchAsync(request, cancellationToken))
                {
                    authenticator.Sign(response);
                    await LengthDelimitedProtobuf.WriteAsync(
                        stream,
                        response,
                        endpointOptions.MaximumFrameBytes,
                        cancellationToken);
                }
                logger?.LogInformation(
                    "RuntimeHost completed {Operation} request {RuntimeHostRequestId} in {ElapsedMilliseconds} ms.",
                    request.BodyCase,
                    request.RequestId,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger?.LogInformation(
                    "RuntimeHost canceled {Operation} request {RuntimeHostRequestId} because the service is stopping.",
                    request?.BodyCase, request?.RequestId);
            }
            catch (Exception exception)
            {
                logger?.LogError(
                    exception,
                    "RuntimeHost failed {Operation} request {RuntimeHostRequestId} after {ElapsedMilliseconds} ms and closed the connection.",
                    request?.BodyCase,
                    request?.RequestId,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }
    }

    private async Task ExchangeComputeArchiveAsync(Stream stream, P.RuntimeHostEnvelope request, CancellationToken token)
    {
        async Task<P.ComputeArchivePartReply> Relay(P.ComputeArchivePartRequest part, CancellationToken ct)
        {
            var prompt = new P.RuntimeHostEnvelope
            {
                ProtocolVersion = request.ProtocolVersion, RequestId = request.RequestId,
                ComputeExchangeResult = new() { ArchivePart = part }
            };
            authenticator.Sign(prompt);
            await LengthDelimitedProtobuf.WriteAsync(stream, prompt, RuntimeHostProviderClient.ArchiveFrameBytes, ct);
            var reply = await LengthDelimitedProtobuf.ReadAsync(stream, P.RuntimeHostEnvelope.Parser,
                RuntimeHostProviderClient.ArchiveFrameBytes, ct);
            if (reply is null || reply.ProtocolVersion != request.ProtocolVersion || reply.RequestId != request.RequestId ||
                reply.ComputeExchange is not { OperationCase: P.ComputeExchange.OperationOneofCase.None, ArchivePart: { } response } ||
                response.Offset != part.Offset || !authenticator.Validate(reply).Accepted)
                throw new IOException("RuntimeHost received an invalid archive part response.");
            return response;
        }

        var result = await dispatcher.ExchangeComputeAsync(request, token, Relay);
        authenticator.Sign(result);
        await LengthDelimitedProtobuf.WriteAsync(stream, result, endpointOptions.MaximumFrameBytes, token);
    }

    private async Task OpenGuestChannelAsync(
        Stream client,
        P.RuntimeHostEnvelope request,
        CancellationToken cancellationToken)
    {
        Stream? guest = null;
        P.OpenGuestChannelResponse result;
        try
        {
            var handle = RuntimeHostProtocolMapper.FromProtocol(request.OpenGuestChannelRequest.Workload);
            if (!authorizationGate.IsHandleAuthorized(handle))
                throw new InvalidDataException("The workload handle is not authorized for guest-channel access.");
            if (!_guestChannelConnectors.TryGetValue(handle.ProviderId, out var connector))
                throw new InvalidOperationException("The selected provider does not expose a guest broker channel.");
            guest = await connector.OpenGuestChannelAsync(handle, cancellationToken);
            logger?.LogInformation(
                "RuntimeHost established the authenticated guest channel for workload {WorkloadId} using provider {ProviderId} (request {RuntimeHostRequestId}).",
                handle.WorkloadId, handle.ProviderId, request.RequestId);
            result = new P.OpenGuestChannelResponse { Success = true };
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException or IOException or TimeoutException)
        {
            logger?.LogWarning(exception,
                "RuntimeHost could not open guest channel for request {RuntimeHostRequestId}.", request.RequestId);
            result = new P.OpenGuestChannelResponse
            {
                Success = false,
                ErrorCode = "guest-channel-unavailable",
                SanitizedError = "The provider guest broker channel is unavailable."
            };
        }

        var response = new P.RuntimeHostEnvelope
        {
            ProtocolVersion = request.ProtocolVersion,
            RequestId = request.RequestId,
            OpenGuestChannelResponse = result
        };
        authenticator.Sign(response);
        await LengthDelimitedProtobuf.WriteAsync(
            client, response, endpointOptions.MaximumFrameBytes, cancellationToken);
        if (guest is null) return;

        await using (guest)
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var clientToGuest = client.CopyToAsync(guest, 64 * 1024, lifetime.Token);
            var guestToClient = guest.CopyToAsync(client, 64 * 1024, lifetime.Token);
            await Task.WhenAny(clientToGuest, guestToClient);
            await lifetime.CancelAsync();
            try { await Task.WhenAll(clientToGuest, guestToClient); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private void Track(Task connection)
    {
        var id = Interlocked.Increment(ref _connectionId);
        _connections[id] = connection;
        _ = connection.ContinueWith(
            completed =>
            {
                if (completed.Exception is not null)
                    logger?.LogError(completed.Exception, "RuntimeHost connection {ConnectionId} failed.", id);
                _connections.TryRemove(id, out var _);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private Task AwaitConnectionsAsync() => Task.WhenAll(_connections.Values);
}
