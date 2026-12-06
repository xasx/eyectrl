namespace EyeCtrl.App;

using Serilog;

/// <summary>
/// F22: the silent render stream the keep-alive drives. The production implementation is
/// <see cref="CoreAudioInterop.WasapiSilentStream"/>; tests use a fake, so no test ever opens a
/// real endpoint or writes to a device.
/// </summary>
internal interface ISilentStream
{
    /// <summary>Opens and starts the stream. False = unavailable; never throws.</summary>
    bool Open();

    /// <summary>Tops the shared buffer up with silence. False = the stream/endpoint is gone.</summary>
    bool Pump();

    /// <summary>Stops and drops the stream. Idempotent; never throws.</summary>
    void Close();
}

/// <summary>
/// F22's keep-alive state machine, independent of threading and COM so it can be driven
/// deterministically by tests.
/// <para>
/// Lifetime: <see cref="Start"/> on a real keyboard show opens (or reuses) one silent stream;
/// <see cref="StopAfterTail"/> after a real hide closes it once the 10 s tail has passed; a
/// re-show inside the tail cancels the pending close. A pump failure gets ONE reopen per show
/// (review-01 F1) and a default-render-device change gets its own ONE reopen; once a budget is
/// spent the show is marked failed, the existing fail-once line is written, and nothing opens
/// again until the next real show. Nothing here ever throws into the click path.
/// </para>
/// <para>
/// Threading: every public method takes <c>_state</c> only for field reads/writes — no COM, no
/// blocking. <see cref="Tick"/> is called by the keep-alive worker, does its COM outside the lock,
/// and is the only method that touches <c>_stream</c>. The UI thread never waits on a COM call.
/// </para>
/// </summary>
internal sealed class SilentKeepAliveCore
{
    internal const int TickIntervalMs = 100;

    internal const string OpenFailureLine =
        "Keyboard keepalive: silent stream unavailable; key clicks continue on the unchanged winmm path.";

    private readonly Func<ISilentStream> _streamFactory;
    private readonly Func<long> _clock;
    private readonly Action<string>? _lineSink;
    private readonly object _state = new();

    // Worker-only: the open stream handle. All other fields are read/written by the UI thread
    // (Start / StopAfterTail / OnDefaultDeviceChanged / Shutdown / TakeState) and the worker,
    // under _state — and never while a COM call is in flight.
    private ISilentStream? _stream;

    private bool _showActive, _stopScheduled, _deviceChanged, _shutDown, _openPending;
    private bool _failureLogged, _streamOpen, _recoveryUsed;
    private long _stopAt, _openRequestedAt;
    private AudioSessionDiagnostics.KeepAliveStatus _status = AudioSessionDiagnostics.KeepAliveStatus.Off;
    private int _openMs;

    internal SilentKeepAliveCore(
        Func<ISilentStream>? streamFactory = null,
        Func<long>? clock = null,
        Action<string>? lineSink = null)
    {
        _streamFactory = streamFactory ?? (() => new CoreAudioInterop.WasapiSilentStream());
        _clock = clock ?? (() => Environment.TickCount64);
        _lineSink = lineSink ?? (line => Log.Information("{Line}", line));
    }

    /// <summary>A real keyboard show: reuse the stream if the tail is still open, otherwise request
    /// one open. The state is On immediately when the stream is already open (kaopenms=0), Off
    /// while a fresh open is in flight, On once it succeeds, Failed if it does not.</summary>
    public void Start()
    {
        lock (_state)
        {
            if (_shutDown) return;
            _showActive = true;
            _stopScheduled = false;
            _stopAt = 0;
            _recoveryUsed = false; // every real show gets its own one-reopen pump budget (F1)
            _status = _streamOpen ? AudioSessionDiagnostics.KeepAliveStatus.On : AudioSessionDiagnostics.KeepAliveStatus.Off;
            _openMs = 0;
            if (!_streamOpen)
            {
                _openPending = true;
                _openRequestedAt = _clock();
            }
        }
    }

    /// <summary>A real hide: keep the stream open for <see cref="AudioSessionDiagnostics.KeepAliveTailMs"/>
    /// so a quick re-show does not restart it, then close it on the worker.</summary>
    public void StopAfterTail()
    {
        lock (_state)
        {
            if (_shutDown) return;
            _showActive = false;
            _stopScheduled = true;
            _stopAt = _clock() + AudioSessionDiagnostics.KeepAliveTailMs;
        }
    }

    /// <summary>Default-render-device change: the worker tears the old stream down and makes at
    /// most one reopen attempt if the keyboard is still shown. Signal-only on the caller's thread.</summary>
    public void OnDefaultDeviceChanged()
    {
        lock (_state)
        {
            if (_shutDown) return;
            _deviceChanged = true;
        }
    }

    /// <summary>App shutdown: the worker closes the stream and exits; a second call is a no-op.</summary>
    public void Shutdown()
    {
        lock (_state)
        {
            _shutDown = true;
        }
    }

    public AudioSessionDiagnostics.KeepAliveSnapshot TakeState()
    {
        lock (_state)
        {
            return new AudioSessionDiagnostics.KeepAliveSnapshot(_status, _openMs);
        }
    }

    public bool IsShutdown
    {
        get
        {
            lock (_state)
            {
                return _shutDown;
            }
        }
    }

    /// <summary>Test seam (F22 review-01 F4/O1): true only while the calling thread holds this
    /// core's state lock — a fake stream uses it to prove no Open/Pump/Close runs under it.</summary>
    internal bool StateLockHeldForTesting => Monitor.IsEntered(_state);

    /// <summary>The worker's next wait in ms: once there is no stream to pump and no open is
    /// pending, no timer is needed — every state change signals the wake event — so an idle
    /// keep-alive costs zero wakes (review-01 F5). <see cref="Timeout.Infinite"/> is the
    /// no-timeout wait.</summary>
    public int WaitTimeoutMs()
    {
        lock (_state)
        {
            return _stream is null && !_openPending ? Timeout.Infinite : TickIntervalMs;
        }
    }

    /// <summary>One worker turn: reads the requested transition under the state lock, then does
    /// any COM outside it. Never blocks, never throws.</summary>
    public void Tick()
    {
        bool shutDown, showActive, deviceChanged, openPending, stopScheduled;
        long stopAt;
        lock (_state)
        {
            shutDown = _shutDown;
            showActive = _showActive;
            deviceChanged = _deviceChanged;
            _deviceChanged = false;
            openPending = _openPending;
            _openPending = false;
            stopScheduled = _stopScheduled;
            stopAt = _stopAt;
        }

        if (shutDown)
        {
            CloseStream();
            return;
        }

        if (deviceChanged)
        {
            lock (_state)
            {
                // A new default device is a new stream, so it gets its own single recovery
                // budget (review-01 F1); the signal-only callers just set the flag.
                _recoveryUsed = false;
            }
            CloseStream();
            if (ShowIsActiveAfterClose()) TryOpen(isReopen: true);
            else SetOff();
            return;
        }

        if (_stream is null)
        {
            if (openPending && showActive) TryOpen(isReopen: false);
            return;
        }

        if (!showActive && stopScheduled && _clock() >= stopAt)
        {
            CloseStream();
            if (!ShowIsActiveAfterClose()) SetOff();
            return;
        }

        if (!_stream.Pump())
        {
            // AUDCLNT_E_DEVICE_INVALIDATED and friends, or a stream that opens but never pumps:
            // close it, then spend the show's one recovery attempt. The next failure marks the
            // show Failed and opens nothing until the next real show (review-01 F1: no 10 Hz
            // open/close loop, and the hide line must not still claim "on").
            CloseStream();
            if (ShowIsActiveAfterClose()) RecoverOrFail();
            else SetOff();
        }
    }

    /// <summary>Review-02 N1: <see cref="Start"/> runs on the UI thread while the worker is
    /// closing the stream OUTSIDE the state lock (the tail close, a device-change close, a
    /// pump-failure close). Start then still sees <c>_streamOpen == true</c>, requests no open,
    /// and the branch's stale snapshot would take the status to Off with no pending open — the
    /// rest of the show would have no keep-alive. Re-take the lock after the close: if a show is
    /// active, request the reopen and never go to Off; false means the show really is hidden.</summary>
    private bool ShowIsActiveAfterClose()
    {
        lock (_state)
        {
            if (!_showActive) return false;
            _openPending = true;
            _openRequestedAt = _clock();
            return true;
        }
    }

    /// <summary>Review-01 F1's pump budget: the first failure of a show reopens once; the second
    /// closes the show out as Failed, writes the existing fail-once line and leaves no open
    /// pending, so only a new <see cref="Start"/> can try again.</summary>
    private void RecoverOrFail()
    {
        bool recover;
        lock (_state)
        {
            recover = !_recoveryUsed;
            _recoveryUsed = true;
        }
        if (recover)
        {
            TryOpen(isReopen: true);
            return;
        }

        bool logFailure;
        lock (_state)
        {
            _streamOpen = false;
            _status = AudioSessionDiagnostics.KeepAliveStatus.Failed;
            _openPending = false;
            logFailure = !_failureLogged;
            _failureLogged = true;
        }
        if (logFailure) _lineSink?.Invoke(OpenFailureLine);
    }

    private void TryOpen(bool isReopen)
    {
        ISilentStream? stream = null;
        var opened = false;
        try
        {
            stream = _streamFactory();
            opened = stream is not null && stream.Open();
        }
        catch
        {
            opened = false;
        }

        if (!opened)
        {
            try
            {
                stream?.Close();
            }
            catch
            {
                // A failed open still owns whatever the factory returned; best-effort close.
            }
            bool logFailure;
            lock (_state)
            {
                _streamOpen = false;
                _status = AudioSessionDiagnostics.KeepAliveStatus.Failed;
                _openPending = false;
                if (!isReopen) _openMs = 0;
                logFailure = !_failureLogged;
                _failureLogged = true;
            }
            if (logFailure) _lineSink?.Invoke(OpenFailureLine);
            return;
        }

        _stream = stream;
        lock (_state)
        {
            _streamOpen = true;
            _status = AudioSessionDiagnostics.KeepAliveStatus.On;
            _openPending = false;
            if (!isReopen)
            {
                _openMs = (int)Math.Min(int.MaxValue, _clock() - _openRequestedAt);
            }
        }
    }

    private void CloseStream()
    {
        var stream = _stream;
        _stream = null;
        try
        {
            stream?.Close();
        }
        catch
        {
            // Teardown never throws into the worker.
        }
        lock (_state)
        {
            _streamOpen = false;
        }
    }

    private void SetOff()
    {
        lock (_state)
        {
            _status = AudioSessionDiagnostics.KeepAliveStatus.Off;
            _openMs = 0;
        }
    }
}

/// <summary>
/// F22's production keep-alive: owns the worker thread that drives <see cref="SilentKeepAliveCore"/>
/// and exposes the seam the keyboard sound service and the device-change callback use. Thread
/// creation happens lazily on the first show; construction touches no COM and starts no thread.
/// The thread is MTA and background; the open/pump/close all happen there. Shutdown is
/// signal-and-return (the F10 exit rule) — the process exit cleans up whatever is still running.
/// </summary>
internal sealed class WasapiSilentKeepAlive : AudioSessionDiagnostics.IAudioKeepAlive
{
    private readonly SilentKeepAliveCore _core;
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly object _threadGate = new();
    private Thread? _thread;

    internal WasapiSilentKeepAlive()
        : this(new SilentKeepAliveCore())
    {
    }

    internal WasapiSilentKeepAlive(SilentKeepAliveCore core) => _core = core;

    public void Start()
    {
        EnsureThread();
        _core.Start();
        _wake.Set();
    }

    public void StopAfterTail()
    {
        _core.StopAfterTail();
        _wake.Set();
    }

    public void OnDefaultDeviceChanged()
    {
        _core.OnDefaultDeviceChanged();
        _wake.Set();
    }

    public void Shutdown()
    {
        _core.Shutdown();
        _wake.Set();
    }

    public AudioSessionDiagnostics.KeepAliveSnapshot TakeState() => _core.TakeState();

    /// <summary>Test seam (F22 review-01 F2): the worker thread, so a shutdown-race test can
    /// Join it and prove it exited.</summary>
    internal Thread? WorkerThread => _thread;

    private void EnsureThread()
    {
        if (_thread is not null) return;
        lock (_threadGate)
        {
            if (_thread is not null) return;
            var thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "EyeCtrl audio keep-alive",
            };
            thread.SetApartmentState(ApartmentState.MTA);
            _thread = thread;
            thread.Start();
        }
    }

    private void Run()
    {
        while (true)
        {
            TickGuarded();
            if (_core.IsShutdown)
            {
                // Review-01 F2: a shutdown can land while Tick is inside an in-flight open. The
                // stream would then be started with no pump and this worker about to exit; one
                // more tick in the shut-down state closes it (idempotent) before the exit.
                TickGuarded();
                return;
            }
            _wake.Wait(_core.WaitTimeoutMs());
            _wake.Reset();
        }
    }

    private void TickGuarded()
    {
        try
        {
            _core.Tick();
        }
        catch
        {
            // Tick is already guarded internally; this is the last-resort net so a worker
            // thread can never surface an exception into the process.
        }
    }
}
