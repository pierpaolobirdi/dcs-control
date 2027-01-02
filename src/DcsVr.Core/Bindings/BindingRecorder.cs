namespace DcsVr.Core.Bindings;

/// <summary>What the window shows while a combination is made.</summary>
/// <param name="State">"idle", "recording", "showing", "done", "cancelled" or "timeout".</param>
/// <param name="Inputs">What the recording holds so far; while showing, what is held or was last, in the order it went down.</param>
public sealed record RecorderView(string? Problem, IReadOnlyList<InputDevice> Devices, string State, IReadOnlyList<BindingInput> Inputs);

/// <summary>What a recording takes.</summary>
public enum RecordMode
{
    /// <summary>Everything held together, until the first of it is let go.</summary>
    Together,
    /// <summary>The same, but only what went down last: a controller with a modifier of its own sends that button as well
    /// as the one the modifier makes of the next.</summary>
    Last,
    /// <summary>Nothing: what is pressed is only shown, until it is stopped.</summary>
    Show,
}

/// <summary>Records combinations for DCS Control's window, and tells which of the page's keys are held. One class for
/// both: Windows gives Raw Input to one window per process, so there is one <see cref="InputReader"/>. It reads the devices only while the window asks
/// (<see cref="Poll"/>, <see cref="Pressed"/>): a page that went away does not leave them read.</summary>
public sealed class BindingRecorder : IDisposable
{
    private const int TimeoutMilliseconds = 15000, AbandonedMilliseconds = 10000;

    private readonly Lock _reading = new(), _state = new();
    private readonly IReadOnlyList<InputDevice>? _fixture;
    private readonly Func<long> _clock;
    private readonly Timer _watch;
    private InputReader? _reader;
    private IReadOnlyList<InputDevice> _devices = [];
    private BindingCapture? _capture;
    private RecordMode _mode;
    // While showing: what is held now, and all that went down since nothing was.
    private readonly List<BindingInput> _heldNow = [], _shown = [];
    private string _result = "idle";
    private long _lastInput, _lastAsked;
    // The page's keys: the combinations (the longest one held counts) and the ordinary keys (each on its own, as DCS's
    // modules read them). _lit: held now; _seen: completed since the page last asked, so that a tap is not missed.
    private IReadOnlyList<KeyBinding> _combinations = [], _keys = [];
    private readonly HashSet<string> _lit = [], _seen = [];
    /// <summary>As in flight: a key of the page that shares its button with another lights up once it is known which was pressed.</summary>
    private readonly PressDetector _presses = new();
    private readonly List<BindingInput> _heldFixture = [];

    /// <param name="fixture">Devices to show instead of this PC's; the inputs then come from <see cref="Feed"/> (the
    /// offline verification of the interface, the tests).</param>
    public BindingRecorder(IReadOnlyList<InputDevice>? fixture = null) : this(fixture, () => Environment.TickCount64) { }
    internal BindingRecorder(IReadOnlyList<InputDevice>? fixture, Func<long> clock)
    {
        _fixture = fixture; _clock = clock;
        _watch = new Timer(_ => { if (Abandoned) Close(); }, null, Timeout.Infinite, Timeout.Infinite);
    }

    private bool Abandoned { get { lock (_state) return _clock() - _lastAsked >= AbandonedMilliseconds; } }

    /// <summary>Starts reading; nothing when it already does.</summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The keyboard cannot be read.</exception>
    public void Open()
    {
        lock (_state) _lastAsked = _clock();
        if (_fixture is not null) { lock (_state) _devices = _fixture; return; }
        lock (_reading)
        {
            if (_reader is not null) return;
            var reader = new InputReader();
            reader.Changed += change => { Track(change, bindings => reader.Completed(bindings, change), () => reader.Apply(_presses, _combinations, change)); Capture(change); };
            reader.Looked += () => { lock (_state) Light(reader.Look(_presses)); };
            // A device that went away never says that its buttons were let go.
            reader.DevicesListed += devices => { lock (_state) { _devices = devices; _lit.Clear(); _presses.Clear(); } };
            try { reader.Start(); } catch { reader.Dispose(); throw; }
            _reader = reader;
            _watch.Change(AbandonedMilliseconds / 2, AbandonedMilliseconds / 2);
        }
    }

    public void Record(RecordMode mode)
    {
        Open();
        lock (_state) { _capture = mode == RecordMode.Last ? new(int.MaxValue) : new(); _mode = mode; _heldNow.Clear(); _shown.Clear(); _result = mode == RecordMode.Show ? "showing" : "recording"; _lastInput = _clock(); }
    }

    public void Stop() { lock (_state) { _capture = null; _result = "idle"; } }

    public RecorderView Poll()
    {
        lock (_state)
        {
            _lastAsked = _clock();
            if (_result == "recording" && _clock() - _lastInput >= TimeoutMilliseconds) _result = "timeout";
            return new(_reader?.ControllerProblem, _devices, _result, _capture is not { } capture ? []
                : _mode == RecordMode.Show ? [.. _shown] : _mode == RecordMode.Last && _result == "done" ? [capture.Inputs[^1]] : [.. capture.Inputs]);
        }
    }

    /// <summary>The keys of the page to look at, by their action.</summary>
    /// <exception cref="InvalidOperationException">One of them is not a combination.</exception>
    public void Watch(IReadOnlyList<KeyBinding> combinations, IReadOnlyList<KeyBinding> keys, PressTimes? times = null)
    {
        if (combinations.Concat(keys).Any(b => string.IsNullOrEmpty(b.Action) || b.Inputs is not { Count: > 0 and <= KeyBinding.MaxInputs } || b.Inputs.Any(i => i is not { Valid: true })))
            throw new InvalidOperationException("Not a combination.");
        lock (_state) { _combinations = combinations; _keys = keys; _lit.Clear(); _seen.Clear(); _presses.Use(combinations, times ?? PressTimes.Default); }
    }

    /// <summary>The actions of <see cref="Watch"/> whose key is held, or was since the last call.</summary>
    public IReadOnlyList<string> Pressed()
    {
        Open();
        lock (_state)
        {
            if (_fixture is not null) Light(_presses.Look(_clock(), b => BindingMatcher.Held(b, FixtureKey, _heldFixture, _devices)));
            string[] pressed = [.. _lit.Union(_seen)]; _seen.Clear(); return pressed;
        }
    }

    private void Track(InputChange change, Func<IEnumerable<KeyBinding>, IReadOnlyList<KeyBinding>> completed, Func<IReadOnlyList<FiredBinding>> fired)
    {
        lock (_state)
        {
            if (change.Down)
                foreach (var binding in _keys.SelectMany(k => completed([k]))) { _lit.Add(binding.Action); _seen.Add(binding.Action); }
            else
                foreach (var binding in _combinations.Where(b => b.Press != KeyPress.Hold).Concat(_keys)) // While Held says when it is off
                    if (binding.Inputs.Any(i => BindingMatcher.Is(i, change.Input, _devices))) _lit.Remove(binding.Action);
            Light(fired());
        }
    }
    private void Light(IReadOnlyList<FiredBinding> fired) { foreach (var (binding, held) in fired) if (held || binding.Press != KeyPress.Hold) { _seen.Add(binding.Action); if (held) _lit.Add(binding.Action); } else _lit.Remove(binding.Action); }
    private bool FixtureKey(int key) => _heldFixture.Any(h => h.Key == key);

    /// <summary>An input of the fixture.</summary>
    public void Feed(InputChange change)
    {
        lock (_state)
        {
            _heldFixture.RemoveAll(change.Input.Same); if (change.Down) _heldFixture.Add(change.Input);
            IReadOnlyList<KeyBinding> Completed(IEnumerable<KeyBinding> bindings) => BindingMatcher.Completed(bindings, change, FixtureKey, _heldFixture, _devices);
            Track(change, Completed, () => _presses.Apply(change, Completed(_combinations), _clock(), _devices));
        }
        Capture(change);
    }

    private void Capture(InputChange change)
    {
        lock (_state)
        {
            if (_result == "showing") { Show(change); return; }
            if (_result != "recording" || _capture is not { } capture || !capture.Apply(change)) return;
            _lastInput = _clock();
            if (capture.Cancelled) _result = "cancelled";
            else if (capture.Done) _result = "done";
        }
    }

    private void Show(InputChange change)
    {
        _heldNow.RemoveAll(change.Input.Same);
        if (!change.Down) return;
        if (_heldNow.Count == 0)
        {
            if (change.Input.Key == 0x1B) { _capture = null; _result = "cancelled"; return; }
            _shown.Clear();
        }
        _heldNow.Add(change.Input); _shown.RemoveAll(change.Input.Same); _shown.Add(change.Input);
    }

    /// <summary>Stops reading. The reader's thread is waited for outside the lock its events take.</summary>
    public void Close()
    {
        lock (_reading)
        {
            _watch.Change(Timeout.Infinite, Timeout.Infinite);
            _reader?.Dispose(); _reader = null;
        }
        lock (_state) { _lit.Clear(); _seen.Clear(); _presses.Clear(); }
        Stop();
    }

    public void Dispose() { Close(); _watch.Dispose(); }
}
