using System;
using System.Buffers;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Sussudio.Models;
using Sussudio.Services.Runtime;
using Sussudio.Tools;

namespace Sussudio.Services.Automation;

public sealed class NamedPipeAutomationServer : IDisposable, IAsyncDisposable
{
    public const string DefaultPipeName = AutomationPipeProtocol.DefaultPipeName;
    private const int MaxRequestCharacters = 1024 * 1024;
    private const int MaxConcurrentConnections = 4;
    private const int StopWaitTimeoutMs = 5000;

    private readonly IAutomationCommandDispatcher _commandDispatcher;
    private readonly string _pipeName;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly int _requestTimeoutMs;
    private byte[]? _pipeSecurityDescriptor;
    private string _pipeSecurityMode;
    private bool _pipeSecurityInitialized;
    private readonly bool _authTokenRequired;
    private readonly Func<byte[], NamedPipeServerStream> _secureServerStreamFactory;
    private readonly Func<NamedPipeServerStream> _defaultServerStreamFactory;
    private CancellationTokenSource? _cts;
    private Task? _serverTask;
    private bool _disposed;
    private bool _explicitSecurityFailed;

    public NamedPipeAutomationServer(
        IAutomationCommandDispatcher commandDispatcher,
        string? pipeName = null,
        bool authTokenRequired = false)
    {
        _commandDispatcher = commandDispatcher ?? throw new ArgumentNullException(nameof(commandDispatcher));
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
        _authTokenRequired = authTokenRequired;
        _pipeSecurityMode = string.Empty;
        _pipeSecurityInitialized = false;
        _secureServerStreamFactory = CreateServerStreamWithSecurityDescriptor;
        _defaultServerStreamFactory = CreateDefaultServerStream;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };
        _jsonOptions.Converters.Add(new JsonStringEnumConverter());
        _requestTimeoutMs = EnvironmentHelpers.GetIntFromEnv(
            "SUSSUDIO_AUTOMATION_REQUEST_TIMEOUT_MS",
            defaultValue: 300000,
            minValue: 1000,
            maxValue: 300000);
    }

    internal NamedPipeAutomationServer(
        IAutomationCommandDispatcher commandDispatcher,
        string? pipeName,
        bool authTokenRequired,
        (byte[]? SecurityDescriptor, string Mode) pipeSecurity,
        Func<byte[], NamedPipeServerStream>? secureServerStreamFactory,
        Func<NamedPipeServerStream>? defaultServerStreamFactory)
    {
        _commandDispatcher = commandDispatcher ?? throw new ArgumentNullException(nameof(commandDispatcher));
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
        _authTokenRequired = authTokenRequired;
        _pipeSecurityDescriptor = pipeSecurity.SecurityDescriptor;
        _pipeSecurityMode = pipeSecurity.Mode;
        _pipeSecurityInitialized = true;
        _secureServerStreamFactory = secureServerStreamFactory ?? CreateServerStreamWithSecurityDescriptor;
        _defaultServerStreamFactory = defaultServerStreamFactory ?? CreateDefaultServerStream;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };
        _jsonOptions.Converters.Add(new JsonStringEnumConverter());
        _requestTimeoutMs = EnvironmentHelpers.GetIntFromEnv(
            "SUSSUDIO_AUTOMATION_REQUEST_TIMEOUT_MS",
            defaultValue: 300000,
            minValue: 1000,
            maxValue: 300000);
    }

    private void EnsurePipeSecurityInitialized()
    {
        if (_pipeSecurityInitialized)
        {
            return;
        }

        var pipeSecurity = CreatePipeSecurityDescriptor();
        _pipeSecurityDescriptor = pipeSecurity.SecurityDescriptor;
        _pipeSecurityMode = pipeSecurity.Mode;
        _pipeSecurityInitialized = true;
    }

    public bool Start()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(NamedPipeAutomationServer));
        }

        if (_serverTask != null)
        {
            return true;
        }

        EnsurePipeSecurityInitialized();

        if (IsDefaultSecurityDisallowed())
        {
            Logger.Log(
                "Automation pipe server disabled because explicit Windows pipe security is unavailable " +
                $"and {AutomationPipeProtocol.AutomationKeyEnvVar} is not configured ({_pipeSecurityMode}).");
            return false;
        }

        NamedPipeServerStream initialServer;
        try
        {
            initialServer = CreateServerStream();
        }
        catch (AutomationPipeSecurityException ex)
        {
            Logger.Log($"Automation pipe server disabled: {ex}");
            return false;
        }
        catch (Exception ex)
        {
            Logger.Log($"Automation pipe server startup failed: {ex}");
            return false;
        }

        _cts = new CancellationTokenSource();
        var serverToken = _cts.Token;
        var workers = new Task[MaxConcurrentConnections];
        for (var i = 0; i < workers.Length; i++)
        {
            var workerInitialServer = i == 0 ? initialServer : null;
            workers[i] = Task.Run(() => RunServerLoopAsync(workerInitialServer, serverToken));
        }
        // Long exports and file verification must leave a pipe available for
        // diagnostics. Each worker owns one connection and joins the same shutdown.
        _serverTask = Task.WhenAll(workers);
        Logger.Log($"Automation pipe server started on '{_pipeName}' ({_pipeSecurityMode}).");
        return true;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var serverTask = _serverTask;
        if (serverTask == null)
        {
            return;
        }

        _cts?.Cancel();
        _serverTask = null;

        try
        {
            await serverTask.WaitAsync(TimeSpan.FromMilliseconds(StopWaitTimeoutMs), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Logger.Log(
                $"AUTOMATION_PIPE_STOP_TIMEOUT timeoutMs={StopWaitTimeoutMs} - server loop is still running; proceeding with cleanup.");
        }
        catch (OperationCanceledException)
        {
            // Workers cancel through _cts during shutdown, so the wait observes a
            // canceled task; a caller token can also abandon a still-draining loop.
        }

        _cts?.Dispose();
        _cts = null;

        // Each worker owns its own exit, so report what the server loop actually did
        // rather than assuming the bounded wait succeeded.
        Logger.Log(serverTask.IsCompleted
            ? "Automation pipe server stopped."
            : "AUTOMATION_PIPE_STOP_INCOMPLETE - cleanup finished while the server loop was still running.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopAsync().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private async Task RunServerLoopAsync(NamedPipeServerStream? initialServer, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var server = initialServer ?? CreateServerStream();
                initialServer = null;

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                await HandleConnectionSafelyAsync(server, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                /* Expected during shutdown - exit the accept loop */
                break;
            }
            catch (AutomationPipeSecurityException ex)
            {
                Logger.Log($"Automation pipe server disabled: {ex}");
                break;
            }
            catch (Exception ex)
            {
                Logger.Log($"Automation pipe server loop error: {ex}");
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleConnectionSafelyAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        try
        {
            await HandleConnectionAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            /* Expected during shutdown - connection cancelled while handling client */
        }
        catch (IOException ioEx)
        {
            Logger.Log($"Automation pipe connection I/O error: {ioEx}");
        }
        catch (Exception ex)
        {
            Logger.Log($"Automation pipe connection error: {ex}");
        }
        finally
        {
            try
            {
                server.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Log($"Suppressed exception in NamedPipeAutomationServer pipe dispose: {ex.Message}");
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        var session = new ConnectionSession(this, server, cancellationToken);
        await session.RunAsync().ConfigureAwait(false);
    }

    private static AutomationCommandResponse CreateErrorResponse(string message, string errorCode) => new()
    {
        Success = false,
        CorrelationId = Guid.NewGuid().ToString("N"),
        Status = AutomationResponseStatus.Error,
        CommandLifecycle = AutomationCommandLifecycle.Failed,
        Message = message,
        ErrorCode = errorCode
    };

    private AutomationCommandResponse CreateRequestTimeoutResponse()
        => CreateErrorResponse($"Request timed out after {_requestTimeoutMs} ms.", AutomationErrorCodes.RequestTimeout);

    public string PipeName => _pipeName;

    private sealed class ConnectionSession
    {
        private readonly NamedPipeAutomationServer _owner;
        private readonly NamedPipeServerStream _server;
        private readonly CancellationToken _serverCancellation;

        public ConnectionSession(
            NamedPipeAutomationServer owner,
            NamedPipeServerStream server,
            CancellationToken serverCancellation)
        {
            _owner = owner;
            _server = server;
            _serverCancellation = serverCancellation;
        }

        public async Task RunAsync()
        {
            AutomationCommandResponse response;
            var requestTimeout = new CancellationTokenSource(_owner._requestTimeoutMs);
            var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(requestTimeout.Token, _serverCancellation);

            using var reader = new StreamReader(_server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            using var writer = new StreamWriter(_server, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true)
            {
                AutoFlush = true
            };

            try
            {
                var requestLine = await ReadRequestLineAsync(reader, requestCancellation.Token).ConfigureAwait(false);
                var request = string.IsNullOrWhiteSpace(requestLine)
                    ? null
                    : JsonSerializer.Deserialize<AutomationCommandRequest>(requestLine, _owner._jsonOptions);

                if (request == null)
                {
                    response = CreateErrorResponse("Request payload was empty.", AutomationErrorCodes.InvalidRequest);
                }
                else
                {
                    LogReceivedRequest(request);

                    response = await ExecuteCommandWithTimeoutAsync(
                            request,
                            requestTimeout,
                            requestCancellation)
                        .ConfigureAwait(false);
                }
            }
            catch (JsonException ex)
            {
                response = CreateErrorResponse($"Invalid JSON request: {ex.Message}", AutomationErrorCodes.InvalidJson);
            }
            catch (AutomationRequestTooLargeException ex)
            {
                response = CreateErrorResponse(ex.Message, AutomationErrorCodes.RequestTooLarge);
            }
            catch (OperationCanceledException)
            {
                var timedOut = requestTimeout.IsCancellationRequested;
                response = CreateErrorResponse(
                    timedOut ? $"Request timed out after {_owner._requestTimeoutMs} ms." : "Request canceled.",
                    timedOut ? AutomationErrorCodes.RequestTimeout : AutomationErrorCodes.Canceled);
            }
            catch (Exception ex)
            {
                response = CreateErrorResponse($"Request execution failed: {ex.Message}", AutomationErrorCodes.ExecutionFailed);
            }
            finally
            {
                requestCancellation.Dispose();
                requestTimeout.Dispose();
            }

            var responseLine = JsonSerializer.Serialize(response, _owner._jsonOptions);
            await writer.WriteLineAsync(responseLine).ConfigureAwait(false);
        }

        private static async Task<string?> ReadRequestLineAsync(
            StreamReader reader,
            CancellationToken cancellationToken)
        {
            var buffer = ArrayPool<char>.Shared.Rent(4096);
            try
            {
                var request = new StringBuilder();
                while (true)
                {
                    var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        if (request.Length > MaxRequestCharacters)
                        {
                            throw new AutomationRequestTooLargeException(MaxRequestCharacters);
                        }

                        return request.Length == 0 ? null : request.ToString();
                    }

                    var newlineIndex = buffer.AsSpan(0, read).IndexOf('\n');
                    var appendCount = newlineIndex >= 0 ? newlineIndex : read;
                    request.Append(buffer, 0, appendCount);
                    if (newlineIndex >= 0)
                    {
                        if (request.Length > 0 && request[^1] == '\r')
                        {
                            request.Length--;
                        }

                        if (request.Length > MaxRequestCharacters)
                        {
                            throw new AutomationRequestTooLargeException(MaxRequestCharacters);
                        }

                        return request.ToString();
                    }

                    if (request.Length > MaxRequestCharacters + 1 ||
                        (request.Length == MaxRequestCharacters + 1 && request[^1] != '\r'))
                    {
                        throw new AutomationRequestTooLargeException(MaxRequestCharacters);
                    }
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }
        }

        private void LogReceivedRequest(AutomationCommandRequest request)
        {
            var clientPid = TryGetClientProcessId();
            Logger.Log(
                $"AUTOMATION_PIPE_RECV command={request.Command} correlationId={request.CorrelationId} clientPid={(clientPid == 0 ? "?" : clientPid.ToString())}");
        }

        private uint TryGetClientProcessId()
        {
            try
            {
                var handle = _server.SafePipeHandle.DangerousGetHandle();
                if (handle != IntPtr.Zero && GetNamedPipeClientProcessId(handle, out var clientPid))
                {
                    return clientPid;
                }
            }
            catch (ObjectDisposedException)
            {
                // Client disconnected and the pipe was disposed mid-lookup; the caller logs "?".
            }
            catch (InvalidOperationException)
            {
                // Pipe is not in a connected state, same outcome.
            }

            return 0;
        }

        private async Task<AutomationCommandResponse> ExecuteCommandWithTimeoutAsync(
            AutomationCommandRequest request,
            CancellationTokenSource requestTimeout,
            CancellationTokenSource requestCancellation)
        {
            var dispatchTask = _owner._commandDispatcher.ExecuteAsync(request, requestCancellation.Token);
            if (await WaitForDispatchCompletionAsync(dispatchTask, requestCancellation.Token).ConfigureAwait(false))
            {
                var response = await dispatchTask.ConfigureAwait(false);
                if (requestTimeout.IsCancellationRequested &&
                    string.Equals(response.ErrorCode, "canceled", StringComparison.OrdinalIgnoreCase))
                {
                    response = _owner.CreateRequestTimeoutResponse();
                }

                return response;
            }

            if (_serverCancellation.IsCancellationRequested && !requestTimeout.IsCancellationRequested)
            {
                throw new OperationCanceledException(_serverCancellation);
            }

            if (!requestTimeout.IsCancellationRequested)
            {
                requestTimeout.Cancel();
            }

            requestCancellation.Cancel();
            Logger.Log($"Automation command exceeded request timeout; waiting for dispatch to stop: command={request.Command}");
            var responseAfterCancellation = await dispatchTask.ConfigureAwait(false);
            if (string.Equals(responseAfterCancellation.ErrorCode, "canceled", StringComparison.OrdinalIgnoreCase))
            {
                responseAfterCancellation = _owner.CreateRequestTimeoutResponse();
            }

            return responseAfterCancellation;
        }

        private static async Task<bool> WaitForDispatchCompletionAsync(
            Task<AutomationCommandResponse> dispatchTask,
            CancellationToken cancellationToken)
        {
            if (dispatchTask.IsCompleted)
            {
                return true;
            }

            var cancellationCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                cancellationCompletion);
            var completedTask = await Task.WhenAny(dispatchTask, cancellationCompletion.Task).ConfigureAwait(false);
            return ReferenceEquals(completedTask, dispatchTask);
        }

        private AutomationCommandResponse CreateErrorResponse(string message, string errorCode)
            => NamedPipeAutomationServer.CreateErrorResponse(message, errorCode);
    }

    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint PipeTypeByte = 0x00000000;
    private const uint PipeReadModeByte = 0x00000000;
    private const uint PipeWait = 0x00000000;
    private const uint PipeUnlimitedInstances = 255;

    private NamedPipeServerStream CreateServerStream()
    {
        if (_pipeSecurityDescriptor != null && OperatingSystem.IsWindows() && !_explicitSecurityFailed)
        {
            try
            {
                return _secureServerStreamFactory(_pipeSecurityDescriptor);
            }
            catch (Exception ex)
            {
                _explicitSecurityFailed = true;
                if (!_authTokenRequired)
                {
                    throw new AutomationPipeSecurityException(
                        "Explicit Windows pipe security failed and no automation token is configured.",
                        ex);
                }

                Logger.Log($"Automation pipe explicit security fallback to token-required default security: {ex.Message}");
            }
        }

        if (IsDefaultSecurityDisallowed())
        {
            throw new AutomationPipeSecurityException(
                "Default Windows pipe security is disabled unless automation token auth is required.");
        }

        return _defaultServerStreamFactory();
    }

    private NamedPipeServerStream CreateDefaultServerStream()
    {
        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
    }

    private bool IsDefaultSecurityDisallowed()
        => AutomationPipeSecurityPolicy.ShouldDisableDefaultSecurityFallback(
            OperatingSystem.IsWindows(),
            _pipeSecurityDescriptor != null,
            _explicitSecurityFailed,
            _authTokenRequired);

    private NamedPipeServerStream CreateServerStreamWithSecurityDescriptor(byte[] securityDescriptor)
    {
        IntPtr securityDescriptorPtr = IntPtr.Zero;
        try
        {
            securityDescriptorPtr = Marshal.AllocHGlobal(securityDescriptor.Length);
            Marshal.Copy(securityDescriptor, 0, securityDescriptorPtr, securityDescriptor.Length);

            var securityAttributes = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = securityDescriptorPtr,
                bInheritHandle = 0
            };

            var fullPipeName = $@"\\.\pipe\{_pipeName}";
            var pipeHandle = CreateNamedPipe(
                fullPipeName,
                PipeAccessDuplex | FileFlagOverlapped,
                PipeTypeByte | PipeReadModeByte | PipeWait,
                PipeUnlimitedInstances,
                0,
                0,
                0,
                ref securityAttributes);

            if (pipeHandle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                pipeHandle.Dispose();
                throw new IOException($"CreateNamedPipe failed with Win32 error {error}.");
            }

            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, pipeHandle);
        }
        finally
        {
            if (securityDescriptorPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(securityDescriptorPtr);
            }
        }
    }

    private static (byte[]? SecurityDescriptor, string Mode) CreatePipeSecurityDescriptor()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (null, "default-nonwindows");
        }

        try
        {
            using var currentIdentity = WindowsIdentity.GetCurrent();
            var currentUserSid = currentIdentity.User;
            if (currentUserSid == null)
            {
                return (null, "default-security-no-user-sid");
            }

            var security = new PipeSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            // Restrict access to this user plus trusted local administrators/system.
            security.AddAccessRule(new PipeAccessRule(
                currentUserSid,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

            // Keep the automation pipe on explicit Windows security, but avoid adding a
            // mandatory integrity SACL. Creating named objects with a SACL requires
            // SeSecurityPrivilege on some systems; without it CreateNamedPipe fails
            // with ERROR_PRIVILEGE_NOT_HELD and disables MCP/ssctl entirely.
            return (security.GetSecurityDescriptorBinaryForm(), $"explicit-security-user+admins+system ({currentUserSid.Value})");
        }
        catch (Exception ex)
        {
            Logger.Log($"Automation pipe security setup fallback: {ex.Message}");
            return (null, $"default-security-fallback ({ex.GetType().Name})");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr hPipe, out uint ClientProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    private sealed class AutomationPipeSecurityException : Exception
    {
        public AutomationPipeSecurityException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }

    private sealed class AutomationRequestTooLargeException : Exception
    {
        public AutomationRequestTooLargeException(int maxCharacters)
            : base($"Request payload exceeds the {maxCharacters}-character limit.")
        {
        }
    }
}
