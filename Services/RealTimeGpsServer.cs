#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using GpsTrackerProtocol.Domain;
using GpsTrackerProtocol.Domain.Models;
using GpsTrackerProtocol.Services;
using GpsTrackerProtocol;
using GpsTrackerProtocol.Configuration;

/// <summary>
/// Real-time TCP/UDP GPS server that listens for incoming tracker connections,
/// parses frames, and stores location data in real-time.
/// </summary>
public class RealTimeGpsServer : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(5);

    private readonly ServiceProvider _provider;
    private readonly ILogger<RealTimeGpsServer> _logger;
    private readonly IDeviceService _deviceService;
    private readonly ILocationDataService _locationService;
    private readonly IProtocolParserService _parserService;
    private readonly GpsListenerOptions _options;
    private readonly SemaphoreSlim _connectionSlots;
    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<Task, byte> _sessions = new();
    private TcpListener? _tcpListener;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _cancellationTokenSource;
    private Task _listenerTasks = Task.CompletedTask;
    private bool _started;
    private bool _disposed;

    /// <summary>
    /// Creates a server with default <see cref="GpsListenerOptions"/>.
    /// </summary>
    public RealTimeGpsServer()
        : this(new GpsListenerOptions())
    {
    }

    /// <summary>
    /// Creates a server with the given listener options.
    /// </summary>
    /// <param name="options">Listener settings; validated before anything is bound.</param>
    /// <exception cref="OptionsValidationException">
    /// Thrown when one or more listener options are out of range. The exception lists every violation.
    /// </exception>
    public RealTimeGpsServer(GpsListenerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var validation = new GpsListenerOptionsValidator().Validate(null, options);
        if (validation.Failed)
        {
            throw new OptionsValidationException(
                nameof(GpsListenerOptions), typeof(GpsListenerOptions), validation.Failures);
        }

        _options = options;
        _connectionSlots = new SemaphoreSlim(options.MaxConnections, options.MaxConnections);

        var services = new ServiceCollection();
        services.AddGpsTrackerServices();
        services.AddLogging(builder => builder.AddConsole());
        _provider = services.BuildServiceProvider();

        _logger = _provider.GetRequiredService<ILogger<RealTimeGpsServer>>();
        _deviceService = _provider.GetRequiredService<IDeviceService>();
        _locationService = _provider.GetRequiredService<ILocationDataService>();
        _parserService = _provider.GetRequiredService<IProtocolParserService>();
    }

    /// <summary>Starts listening on the ports from the constructor's <see cref="GpsListenerOptions"/></summary>
    public Task StartAsync() => StartAsync(_options.TcpPort, _options.UdpPort);

    /// <summary>Starts listening for GPS data on TCP and UDP ports</summary>
    /// <remarks>
    /// Ports are bound before the returned task is awaited, so a bind failure is thrown from this method.
    /// The task completes after <see cref="StopAsync"/> runs, or faults if a listener fails while running.
    /// A server can be started only once.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The server has already been started.</exception>
    /// <exception cref="ObjectDisposedException">The server has been disposed.</exception>
    /// <exception cref="SocketException">
    /// A port could not be bound (for example, it is already in use). The server stays unstarted.
    /// </exception>
    public async Task StartAsync(int tcpPort = 5000, int udpPort = 5001)
    {
        _logger.LogInformation("Starting GPS Tracker Server on TCP:{0} UDP:{1}", tcpPort, udpPort);

        CancellationTokenSource cts;
        Task tcpTask;
        Task udpTask;
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                throw new InvalidOperationException("The GPS Tracker Server has already been started.");
            }

            var tcpListener = new TcpListener(IPAddress.Any, tcpPort);
            UdpClient udpClient;
            try
            {
                tcpListener.Start();
                udpClient = new UdpClient(udpPort);
            }
            catch
            {
                tcpListener.Stop();
                throw;
            }

            cts = new CancellationTokenSource();
            _cancellationTokenSource = cts;
            _tcpListener = tcpListener;
            _udpClient = udpClient;
            tcpTask = ListenTcpAsync(tcpListener, cts.Token);
            udpTask = ListenUdpAsync(udpClient, cts.Token);
            _listenerTasks = Task.WhenAll(tcpTask, udpTask);
            _started = true;
        }

        // A failing listener stops the other one and the server, then its fault is rethrown.
        var first = await Task.WhenAny(tcpTask, udpTask).ConfigureAwait(false);
        if (first.IsFaulted)
        {
            await StopAsync().ConfigureAwait(false);
        }

        await Task.WhenAll(tcpTask, udpTask).ConfigureAwait(false);
    }

    /// <summary>Listens for TCP connections and processes GPS frames</summary>
    private async Task ListenTcpAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                if (!_connectionSlots.Wait(0))
                {
                    _logger.LogWarning("Connection limit of {0} reached; rejecting client", _options.MaxConnections);
                    client.Dispose();
                    continue;
                }

                TrackSession(client, cancellationToken);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("TCP listener stopped");
        }
    }

    /// <summary>Runs a client session in the background and keeps it in the tracked set until it ends</summary>
    private void TrackSession(TcpClient client, CancellationToken cancellationToken)
    {
        var session = ProcessTcpClientAsync(client, cancellationToken);
        _sessions.TryAdd(session, 0);
        _ = session.ContinueWith(t =>
        {
            _sessions.TryRemove(t, out _);
            if (t.IsFaulted)
            {
                _logger.LogError(t.Exception, "TCP client session failed");
            }
        }, TaskScheduler.Default);
    }

    /// <summary>Processes a single TCP client connection</summary>
    private async Task ProcessTcpClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var remoteEndpoint = client.Client.RemoteEndPoint as IPEndPoint;
                _logger.LogInformation("Client connected from {0}:{1}", remoteEndpoint?.Address, remoteEndpoint?.Port);

                try
                {
                    var buffer = new byte[_options.ReceiveBufferSize];
                    var reassembler = new FrameReassembler();
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        idleCts.CancelAfter(_options.IdleTimeout);

                        int bytesRead;
                        try
                        {
                            bytesRead = await stream.ReadAsync(buffer.AsMemory(), idleCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogInformation("Closing idle client after {0}", _options.IdleTimeout);
                            break;
                        }

                        if (bytesRead == 0) break;

                        var sourceAddress = remoteEndpoint?.Address?.ToString() ?? "Unknown";
                        foreach (var frame in reassembler.ExtractFrames(buffer.AsSpan(0, bytesRead)))
                        {
                            await ProcessFrameAsync(frame.ToArray(), sourceAddress).ConfigureAwait(false);
                        }
                    }
                }
                catch (IOException ex)
                {
                    _logger.LogError(ex, "Error processing TCP client");
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogError(ex, "Error processing TCP client");
                }

                _logger.LogInformation("Client disconnected");
            }
        }
        finally
        {
            _connectionSlots.Release();
        }
    }

    /// <summary>Listens for UDP packets with GPS frames</summary>
    private async Task ListenUdpAsync(UdpClient udpClient, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await udpClient.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                await ProcessFrameAsync(result.Buffer, result.RemoteEndPoint.Address.ToString()).ConfigureAwait(false);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("UDP listener stopped");
        }
    }

    /// <summary>Parses GPS frame and stores location data</summary>
    private async Task ProcessFrameAsync(byte[] data, string sourceAddress)
    {
        try
        {
            var detection = await _parserService.DetectProtocolAsync(data).ConfigureAwait(false);
            if (detection.Result != ProtocolDetectionResult.Detected)
            {
                _logger.LogWarning("Unknown protocol from {0}", sourceAddress);
                return;
            }

            var frame = new GpsFrame
            {
                RawData = data,
                Protocol = detection.DetectedProtocol,
                ReceivedAt = DateTime.UtcNow,
                SourceAddress = sourceAddress
            };

            bool isValid = await _parserService.ValidateFrameAsync(frame).ConfigureAwait(false);
            if (!isValid)
            {
                _logger.LogWarning("Invalid frame from {0}", sourceAddress);
                return;
            }

            var location = await _parserService.ParseFrameAsync(frame).ConfigureAwait(false);
            if (location is null) return;

            var stored = await _locationService.StoreLocationAsync(location).ConfigureAwait(false);
            _logger.LogInformation("Location stored: Device={0} Lat={1:F4} Lng={2:F4} Speed={3:F1}",
                stored.DeviceId, stored.Latitude, stored.Longitude, stored.Speed);
        }
        catch (GpsTrackerProtocol.Domain.ParseException ex)
        {
            _logger.LogError(ex, "Error processing frame from {0}", sourceAddress);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "Error processing frame from {0}", sourceAddress);
        }
    }

    /// <summary>
    /// Stops the server and blocks until shutdown finishes, for at most 5 seconds.
    /// Prefer <see cref="StopAsync"/> outside synchronous code. Does nothing if the server was never started.
    /// </summary>
    public void Stop() => StopAsync().GetAwaiter().GetResult();

    /// <summary>
    /// Stops accepting connections, cancels open client sessions (closing their sockets), and waits for
    /// the listeners and sessions to finish. Then releases the TCP and UDP ports.
    /// </summary>
    /// <param name="timeout">
    /// Longest time to wait for listeners and sessions. Must be greater than zero. Defaults to 5 seconds.
    /// Sessions still running at the timeout are abandoned and a warning is logged.
    /// </param>
    /// <returns>A task that completes when shutdown finishes or the timeout elapses. Does nothing after disposal.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is zero or negative.</exception>
    public async Task StopAsync(TimeSpan? timeout = null)
    {
        var waitFor = timeout ?? DefaultStopTimeout;
        if (waitFor <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), waitFor, "Stop timeout must be greater than zero.");
        }

        lock (_lifecycleLock)
        {
            if (_disposed) return;
        }

        await StopCoreAsync(waitFor).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the server (see <see cref="StopAsync"/>) and releases its resources, including the internal
    /// service provider. Safe to call more than once.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        await StopCoreAsync(DefaultStopTimeout).ConfigureAwait(false);
        _cancellationTokenSource?.Dispose();
        _connectionSlots.Dispose();
        await _provider.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Synchronous form of <see cref="DisposeAsync"/>. Blocks until shutdown finishes or times out.
    /// </summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private async Task StopCoreAsync(TimeSpan timeout)
    {
        CancellationTokenSource? cts;
        Task listeners;
        lock (_lifecycleLock)
        {
            cts = _cancellationTokenSource;
            listeners = _listenerTasks;
        }

        if (cts is null) return;
        cts.Cancel();

        var timeoutTask = Task.Delay(timeout);
        var listenersDone = await WaitForAsync(new[] { listeners }, timeoutTask).ConfigureAwait(false);

        // Sessions are snapshotted only after the listeners stop accepting, so none can be missed.
        var sessionsDone = await WaitForAsync(_sessions.Keys.ToArray(), timeoutTask).ConfigureAwait(false);
        if (!listenersDone || !sessionsDone)
        {
            _logger.LogWarning("Shutdown timed out after {0}; {1} client session(s) still running",
                timeout, _sessions.Count);
        }

        TcpListener? tcpListener;
        UdpClient? udpClient;
        lock (_lifecycleLock)
        {
            tcpListener = _tcpListener;
            udpClient = _udpClient;
            _tcpListener = null;
            _udpClient = null;
        }

        tcpListener?.Stop();
        udpClient?.Dispose();
        _logger.LogInformation("GPS Tracker Server stopped");
    }

    /// <summary>Waits for all tasks or the timeout, whichever comes first. Returns true if all tasks finished.</summary>
    private static async Task<bool> WaitForAsync(Task[] tasks, Task timeoutTask)
    {
        if (tasks.Length == 0) return true;

        var all = Task.WhenAll(tasks);
        // Observe faults so that a task failing after the timeout is not reported as unobserved.
        _ = all.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

        var finished = await Task.WhenAny(all, timeoutTask).ConfigureAwait(false);
        return ReferenceEquals(finished, all);
    }

    public static async Task Main(string[] args)
    {
        var tcpPort = args.Length > 0 && int.TryParse(args[0], out var tcp) ? tcp : 5000;
        var udpPort = args.Length > 1 && int.TryParse(args[1], out var udp) ? udp : 5001;

        // Throws OptionsValidationException listing every bad value before any port is bound.
        await using var server = new RealTimeGpsServer(new GpsListenerOptions { TcpPort = tcpPort, UdpPort = udpPort });

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (s, e) => { e.Cancel = true; cts.Cancel(); };

        var serverTask = server.StartAsync();
        var shutdown = Task.Delay(Timeout.Infinite, cts.Token);

        // Returns early if the server faults (for example, the port is already in use); awaiting serverTask rethrows.
        var finished = await Task.WhenAny(serverTask, shutdown).ConfigureAwait(false);
        if (finished == shutdown)
        {
            await server.StopAsync().ConfigureAwait(false);
        }

        await serverTask.ConfigureAwait(false);
    }
}
