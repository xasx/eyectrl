namespace EyeCtrl.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.Core;
using EyeCtrl.Core.Adaptation;
using EyeCtrl.Core.Interfaces;
using EyeCtrl.Core.Keyboard;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Prediction;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels.Messages;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Globalization;

public partial class KeyboardViewModel : MessengerViewModelBase,
    IRecipient<ShowKeyboardMessage>,
    IRecipient<HideKeyboardMessage>,
    IRecipient<NoteEditingChangedMessage>
{
    private readonly EyeCtrlSettings _settings;

    // Gaze tracking state
    private long _nearestKeyEnteredTimestamp;
    // The timestamp of the last sample the candidate key was CREDITED for: entering it counts, and
    // every same-key sample that adds dwell moves it on. The sample that ENDS a dwell is never one:
    // on NearestChanged it already sits on the neighbour and on GazeLeft outside the window. E1's
    // abandonment pct is measured to here, or it would read one sample ahead of the fill the key
    // really reached.
    private long _lastOnKeyTimestampUs;
    // O3t: the state a candidate had when the gaze left it, keyed by key id (one per key visited
    // inside KeyDwellPauseUs: A -> B -> C -> A can leave more than one live). It is resumable until
    // the excursion outlasts the window, and independently expires otherwise. The E1 sums and the
    // dwell-start point ride along, so a resumed dwell keeps its fill and a late abandon still
    // reports where the gaze rested.
    private readonly record struct PausedDwell(
        string KeyId, long EnteredTimestampUs, long LeftTimestampUs, long LastOnKeyTimestampUs,
        double SumDxPx, double SumDyPx, int Samples, PhysicalPoint DwellStartPoint,
        int PausedExcursions, AbandonReason Reason);
    private readonly Dictionary<string, PausedDwell> _pausedDwells = new(StringComparer.Ordinal);
    // O3t/E1: how many short excursions the CURRENT dwell has forgiven (resumed). Logged as
    // `paused=<n>` on the key's own line — a count, with no key id or character in it — and reset
    // when a new dwell starts, when the sample-gap clamp restarts this one, and on a fire.
    private int _e1PausedExcursions;
    private long _keyCooldownEndTimestamp;
    private long _lastSampleTimestampUs;
    private int _keyDwellMs;
    private int _baselineKeyDwellMs;
    private int _cooldownMs;

    // D13 spatial swap suppression: while the gaze stays within ~half a key width of its
    // pre-swap position, no key dwells — a sub-layout swap (manual or auto-return) happened
    // under a resting gaze and whatever materialized there must not fire. The radius is
    // computed at swap time from the OLD grid's still-valid centres; post-swap centres are
    // unarranged at the first samples and are never consulted (plan review B1).
    private Dictionary<string, PhysicalPoint>? _lastKeyScreenPositions;
    private PhysicalPoint? _lastGazeInsideWindowPoint;
    private PhysicalPoint? _swapSuppressedAnchor;
    private double _swapSuppressedClearRadiusSquared;
    // Review 01 F1b / fixup 02: a gaze-off un-yield moved the window while the gaze was away, so
    // there is no pre-move in-key point to anchor at. The FIRST sample that lands on the moved
    // grid becomes the anchor instead; true between the arm and that sample (one-shot).
    private bool _landingSuppressionPending;
    private long _landingSuppressionDeadlineUs;
    // A SHOW has no gaze sample to date its landing window from (the keyboard appears between
    // samples), so its guard starts the window on the first sample after the show. True between
    // ArmLandingSuppressionAfterShow and that sample; one-shot. See ArmLandingSuppressionAfterShow.
    private bool _landingSuppressionStartsOnNextSample;
    // True when the pending arm came from a SHOW (not the un-yield): only that landing is released
    // by a look off the key area, and only it uses the short reaction window.
    private bool _landingSuppressionFromShow;
    // The live suppression anchor was armed by a show's landing, so it also releases on a
    // contiguous off-key-area look (see ProcessKeyGaze). Swap/move/un-yield anchors never do.
    private bool _landingAnchorFromShow;
    private long? _showAnchorOffKeyStartedUs;

    // "One look, one key": the key that last fired, while it still owes a leave. Until the gaze
    // has been continuously off the keyboard KEY AREA for RearmLeaveUs, that key cannot start
    // another NORMAL dwell — the resting-gaze re-fire (Enter 3 times in 2.5 s, the second 1028 ms
    // after the first with no restart) that the old cooldown-only rule allowed. A gaze on another
    // key is still on the keyboard: a fire there replaces the latch, and that replacement is the
    // "another key fires" re-arm. Every repeatable key on the latch may still fire a deliberate
    // double by dwelling a second time (see KeyboardLongLook.RepeatDwellUs); only the page
    // switches and the close/move buttons keep the plain leave-only rule (F8).
    private string? _rearmLatchedKeyId;
    private long? _rearmLeaveStartedUs;
    // Whether the latched key can second-dwell: every key except the page switches and the
    // close/move actions (KeyboardLongLook.IsRepeatableAction).
    private bool _rearmLatchedKeyIsRepeatable;

    // The latched repeatable key's second-dwell clock: credited ON-KEY time after the post-activation
    // cooldown. An off-key excursion of at most KeyboardLongLook.RepeatExcursionToleranceUs pauses
    // the clock; a longer one resets it. Reset with the latch on every path that clears it.
    private long _repeatDwellUs;
    private long _repeatLastOnKeyUs;
    private bool _repeatOnKey;
    private long? _repeatExcursionStartedUs;
    // True while NearestKeyId is the second-dwell candidate. Its abandoned attempt is SILENT:
    // main never made the just-fired key a candidate, so F4 must not invent an E1 abandon line,
    // a restart count or a struggle-sink abandonment for it (review 01 F1).
    private bool _nearestKeyIsRepeatDwell;

    /// <summary>
    /// How long a pending landing anchor stays good after the un-yield's move (owner decision,
    /// fixup 02). A return saccade planned before the moved keyboard was visible happens within a
    /// few hundred ms; a deliberate return later has SEEN the moved grid and must type normally.
    /// One second is the coordinator's pick: comfortably past the planned-saccade window, short
    /// enough that a fixation paused elsewhere is not silently swallowed. Deliberately not a
    /// setting (the on/off switch is <see cref="KeyboardSettings.LandingGuardAfterUnYield"/>).
    /// </summary>
    internal const long LandingGuardWindowUs = 1000 * MathConstants.MicrosecondsPerMillisecond;

    /// <summary>
    /// How soon after the first sample following a SHOW a landing can still be the gaze that was
    /// ALREADY resting where the keyboard appeared. The ticket's defect is exactly that gaze
    /// (owner log: first keys at −18 ms and 3 ms after the show); a look that travels to the
    /// keyboard later is a deliberate reaction to it and must type. Visually guided saccade
    /// latency is well above 150 ms, so a first key-area sample within this window cannot be a
    /// response to the keyboard appearing. This is the show's window only — the un-yield keeps
    /// <see cref="LandingGuardWindowUs"/>.
    /// </summary>
    internal const long ShowLandingReactionWindowUs = 150 * MathConstants.MicrosecondsPerMillisecond;

    /// <summary>
    /// Longest interval between two DELIVERED gaze samples that may still count as continuous
    /// dwell. The tracker measures elapsed time from timestamps, so a pause longer than this must
    /// restart the dwell rather than be credited — otherwise the first sample after a blink, a
    /// tracker dropout or a hidden interval receives the whole pause as held time and fires the
    /// key with no progress ever shown (F3). Withholding gap-held samples upstream cannot bound
    /// this: a pause is a timestamp fact, not a delivery fact.
    ///
    /// <para>
    /// 150 ms is 4.5x the 33 ms interval of the slowest supported tracker rate (30 Hz), so live
    /// scheduler jitter cannot trip it, while every real interruption exceeds it (a blink is
    /// typically 100–400 ms; the measured incident was 3 s). Deliberately NOT
    /// <c>CursorSettings.MaxGapInterpolationMs</c>: that is a user-tunable knob whose range
    /// (0–500) reaches past the keyboard dwell, so it cannot be the keyboard's safety bound.
    /// </para>
    ///
    /// <para>
    /// 300 ms is the keyboard family's floor (<c>AdaptationDwellRanges.KeyboardMinDwellMs</c>), so
    /// this bound is now below the minimum dwell a key can have: a SINGLE credited silence (at most
    /// this bound — exactly 150 ms is still credited here, unlike the shared detector's
    /// <c>&gt;=</c>) supplies at most half of a completed key, and the user must contribute at
    /// least as much real gaze as that silence could fake. The clamp is per gap, so N silences
    /// still contribute up to 150·N; the multi-stall qualifier and why it is accepted are recorded
    /// on <c>DwellDetector.MaxCreditedSampleGapUs</c>. The floor is enforced on every path — the
    /// <c>DwellSettings</c> guards and the Dwell sliders stop a lower baseline being written or
    /// configured, and <see cref="ApplyEffectiveKeyDwell"/> re-clamps the ADAPTIVE value, which the
    /// forgiving knob would otherwise shorten to 0.6×baseline (180 ms at a 300 ms baseline). The
    /// residual this paragraph used to record — a 100–150 ms stall crediting at a 100 ms minimum —
    /// is closed by that floor; do not re-derive the old 100 ms minimum from this constant.
    /// </para>
    /// </summary>
    private const long MaxContinuousSampleGapUs = 150 * MathConstants.MicrosecondsPerMillisecond;

    /// <summary>
    /// How long the gaze must be CONTINUOUSLY off the keyboard KEY AREA before a just-fired key
    /// may start another normal dwell ("one look, one key"). Same rule and value as the prediction
    /// bar's <c>PredictionBarRearmLatch.LeaveUs</c>: about four tracker frames at the Tobii cadence
    /// (~33 ms), long enough to reject a single outlier sample, short enough that a deliberate
    /// look away re-arms within a glance. A sample gap longer than
    /// <see cref="MaxContinuousSampleGapUs"/> neither counts toward a leave nor completes one.
    /// </summary>
    internal const long RearmLeaveUs = 120 * MathConstants.MicrosecondsPerMillisecond;

    /// <summary>
    /// O3t ("pause instead of reset", owner decision 22.11 after the F14 study): how long the gaze may
    /// leave the current key and come back before its dwell starts over. While the gaze is elsewhere
    /// the key's dwell is PAUSED — its elapsed time freezes — and a return within this window resumes
    /// it with the frozen fill. A longer excursion is a real switch: the paused key is abandoned
    /// (one NearestChanged abandon, with the fill it had reached) and the key the gaze moved to keeps
    /// its own time since arrival (inheritance — without it the F14 replay loses 5–36 intended
    /// letters per sitting). App-escaping keys are excluded (see <see cref="SuspendCandidate"/>):
    /// they keep today's immediate reset, and a paused text key's time never completes one.
    /// <para>
    /// 300 ms is the parked value from the study: at 300 ms with app-escaping keys excluded the
    /// owner's recorded gaze loses no intended letter, adds no neighbour fire, and halves the
    /// NearestChanged abandons; 400 ms removes more abandons but is not faster on the test days and
    /// lets a longer glance at a neighbour count for the key left behind.
    /// </para>
    /// </summary>
    internal const long KeyDwellPauseUs = 300 * MathConstants.MicrosecondsPerMillisecond;

    private readonly IStruggleTelemetrySink? _sink;
    private readonly EffectiveSettingsProvider? _effectiveSettings;
    private readonly IKeyboardContextProbe? _contextProbe;
    private readonly ISensitiveContextDetector? _sensitiveContext;
    private readonly KeyboardSensitiveCheck _sensitiveCheck;
    private readonly KeyboardPollVerdict _pollVerdict = new();
    private readonly ISensitiveContextDetector _combinedSensitive;
    private readonly Action _onEffectiveSettingsChanged;

    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private bool _isEmojiMode;

    private readonly HashSet<ModifierKey> _activeModifiers = new();

    public IReadOnlySet<ModifierKey> ActiveModifiers => new HashSet<ModifierKey>(_activeModifiers);

    public bool IsShifted => _activeModifiers.Contains(ModifierKey.Shift)
                          || _activeModifiers.Contains(ModifierKey.CapsLock);
    [ObservableProperty] private string? _nearestKeyId;
    [ObservableProperty] private double _nearestKeyProgress;
    [ObservableProperty] private string _currentInput = "";
    [ObservableProperty] private string _activeSubLayoutId = "letters";

    private PredictionOrchestrator? _orchestrator;
    private KeyboardLayout? _layout;
    private string? _previousWord;
    private string _recentText = ""; // Track recent text for smart capitalization
    // The text mirror (_recentText + CurrentInput) describes what the keyboard itself typed at the
    // app's caret, within one editing session. It is the only thing a prediction pick trusts: the
    // pick deletes CurrentInput's length from whatever has focus, so CurrentInput may only ever hold
    // characters the keyboard placed. The session ends on Enter, on hide, and on every key that moves
    // the caret or edits the text behind the mirror's back (EndEditingSession).
    //
    // True while CurrentInput is a word that Backspace re-opened from committed text and that has not
    // been touched since: re-committing it as it was is not new evidence, so it learns nothing.
    private bool _reopenedUnmodified;

    // F16: true while a letter/digit has been typed since the last word boundary, so a word ended
    // by Space, Enter, punctuation or a pick can report its bar hit. _wordText is that word as it
    // sits at the end of CurrentInput (in memory only, never logged): a letter/digit appends, and a
    // hyphen or apostrophe inside an open word continues it ("E-Mail", "geht's"). Every deletion
    // re-reads it from CurrentInput, so a Backspace re-open or a deleted boundary cannot leave a
    // parallel buffer behind what the bar predicts from. The words the bar showed live in the
    // recorder (in memory only too); this flag says whether a word is being typed at all.
    private bool _wordOpen;
    private string _wordText = "";

    // D3: the open word was (partly) typed while the fail-closed predicate held - sensitive or unknown. The
    // word is then never learned, even when a later poll clears the verdict before the commit.
    private bool _wordTainted;

    // D3: the same, captured at the commit (FinishWordE1) so the learn calls that follow it still see it.
    private bool _commitTainted;

    // D3: the poll the latest TEXT key started. A commit whose last key's poll has not landed yet cannot say
    // which field the word went into, so it learns nothing.
    private Task _lastKeyPoll = Task.CompletedTask;

    // D3: whether the latest key handler was a text key, and what it typed. Lets the first key after a
    // poll-driven verdict change put the key the poll was started for back into the fresh mirror.
    private bool _lastHandlerWasTextKey;
    private string _lastTextKeyOutput = "";

    // D3: the generation the latest TEXT key's own poll was given. A verdict change re-seeds that key only when
    // the poll that changed it is THIS one, never a show/hide/commit poll.
    private int _lastKeyPollGeneration;
    private bool _wasDetector;

    private const int RecentTextLimit = 100;

    /// <summary>The committed half of the text mirror: what precedes <see cref="CurrentInput"/>.</summary>
    internal string RecentText => _recentText;

    /// <summary>The word before <see cref="CurrentInput"/> — the prediction's bigram context.</summary>
    internal string? PreviousWord => _previousWord;

    public event Action<string>? KeyDwellCompleted;

    // E1 (content-free per-key logging). Everything below is bookkeeping for the per-EVENT lines
    // KeyboardE1Recorder writes: running sums while one key is the dwell candidate, a restart
    // count, the saccade into the key, and the post-fire hold-on watch. Nothing here logs per
    // gaze sample and nothing here changes what the keyboard does.
    private PhysicalPoint _e1LastFirePoint;
    private bool _e1HasLastFire;
    private bool _e1PreviousFireWasText;
    private PhysicalPoint _e1DwellStartPoint;
    private int _e1LayoutToken;
    private int _e1LayoutLoggedToken = -1;
    private double _e1SumDxPx;
    private double _e1SumDyPx;
    private int _e1Samples;
    private int _e1Restarts;
    private bool _e1Resetting;
    private bool _inAutoReturn;
    private KeyboardMirrorChecker _mirrorChecker;

    // E1 slip tracking: a letter/digit, then an in-word Backspace, then the replacement. Only the
    // slipped key's centre, box and row band are kept, and only until the replacement arrives.
    private readonly record struct SlipCandidate(
        PhysicalPoint Centre, PhysicalRect? Box, string Band, long AtMs, CorrE1 Corr);
    private SlipCandidate? _slipCandidate;
    private bool _slipArmed;
    private long _slipBackspaceAtMs;

    private bool _holdOnActive;
    private long _holdOnSeq;
    private string _holdOnKeyId = "";
    private long _holdOnFireTimestampUs;
    private long _holdOnLastInsideUs;

    /// <summary>
    /// The longest hold-on E1 reports: 3 s, so a letter rest's tail is visible to the
    /// double-letters decision; read across and past the cooldown.
    /// </summary>
    private const int HoldOnCapMs = 3000;

    /// <summary>
    /// The longest sample silence a hold-on survives. No sample arrives during a blink or a short
    /// tracker dropout, so the next sample is the only evidence of where the gaze was meanwhile.
    /// Like the T1 leave latch, a silence this short is NOT a leave: the next sample decides by
    /// position. A longer gap (a dropout, the hidden interval) ends the rest at the last sample
    /// that was inside the box.
    /// </summary>
    private const int HoldOnMaxGapMs = 1000;

    /// <summary>The E1 recorder: the keyboard's content-free event log.</summary>
    public KeyboardE1Recorder E1 { get; private set; }

    /// <summary>
    /// Supplied by the window: dock edge, physical rect and time since the last window move, for
    /// the key lines. Null leaves those fields at their "unknown" values.
    /// </summary>
    public Func<KeyboardE1Geometry>? E1Geometry { get; set; }

    /// <summary>
    /// Supplied by the window: the standard letter box in physical pixels. It is logged ONCE per
    /// shown/layout line instead of on every key (at fractional display scales the box size differs
    /// by a pixel between odd and even columns, so a per-key size would be a column fingerprint).
    /// </summary>
    public Func<(int Width, int Height)>? E1LetterBox { get; set; }

    /// <summary>The standard letter box, or (0, 0) when unknown; never throws.</summary>
    public (int Width, int Height) LetterBoxPx()
    {
        try { return E1LetterBox?.Invoke() ?? (0, 0); }
        catch (Exception) { return (0, 0); }
    }

    /// <summary>The sequence number of the most recent logged key line (0 before the first, or while muted).</summary>
    public long LastKeySeq { get; private set; }

    public KeyboardViewModel(EyeCtrlSettings settings, IMessenger messenger,
        IStruggleTelemetrySink? sink = null, EffectiveSettingsProvider? effectiveSettings = null,
        ILogger<KeyboardViewModel>? logger = null, IKeyboardContextProbe? contextProbe = null,
        ISensitiveContextDetector? sensitiveContext = null, IFocusedPasswordPoll? sensitivePoll = null)
        : base(messenger)
    {
        _settings = settings;
        _sink = sink;
        _effectiveSettings = effectiveSettings;
        _contextProbe = contextProbe;
        _sensitiveContext = sensitiveContext;
        _combinedSensitive = new CombinedSensitiveContext(this);
        E1 = new KeyboardE1Recorder(logger) { IsSensitive = SensitiveNow };
        _mirrorChecker = new KeyboardMirrorChecker(E1, contextProbe, _combinedSensitive);
        // D3: the direct IsPassword poll (show/hide, and the start and commit of every typed word) DECIDES
        // the poll half of the sensitive state; the UIA event path can only raise it (SensitiveNow ORs them).
        // A timeout, busy slot or error is UNKNOWN and fails closed for learning, the bar and the LM prompt.
        _sensitiveCheck = new KeyboardSensitiveCheck(logger, sensitivePoll, verdict: _pollVerdict);
        if (_effectiveSettings is not null)
        {
            _onEffectiveSettingsChanged = ApplyEffectiveKeyDwell;
            _effectiveSettings.Changed += _onEffectiveSettingsChanged;
        }
        else
        {
            _onEffectiveSettingsChanged = () => { };
        }
    }

    /// <summary>Replaces the E1 recorder (tests inject a clock; the mirror checker follows it).</summary>
    internal void UseE1Recorder(KeyboardE1Recorder recorder)
    {
        E1 = recorder;
        E1.IsSensitive ??= SensitiveNow;
        _mirrorChecker = new KeyboardMirrorChecker(recorder, _contextProbe, _combinedSensitive);
    }

    // Whether a password-like field has focus: E1 then logs nothing per key (see KeyboardE1Recorder).
    // D3: the event path may RAISE it, the poll's "sensitive" verdict raises it too and only a NEWER poll
    // clears that half — so a late or wrong focus event can never clear what the poll found.
    private bool SensitiveNow() =>
        _sensitiveContext?.IsSensitiveActive == true || _pollVerdict.IsSensitive;

    /// <summary>
    /// D3: the fail-closed predicate — a password field (either path) OR a poll that could not answer
    /// (timeout, busy, error). Learning, the suggestion bar and the LM prompt use THIS; every other consumer
    /// of the sensitive state (E1's per-key mute, the re-open guard, the session end) keeps
    /// <see cref="SensitiveNow"/>. It never touches what is typed or sent.
    /// </summary>
    private bool LearningBlocked() => SensitiveNow() || _pollVerdict.IsUnknown;

    /// <summary>Whether a password-like field has focus right now.</summary>
    internal bool IsSensitiveContext => SensitiveNow();

    /// <summary>
    /// D3: whether the bar must stay empty and show the lock sign — a password field OR an unknown poll.
    /// Steady, never pickable.
    /// </summary>
    internal bool IsSuggestionsLocked => LearningBlocked();

    /// <summary>The detector's verdict OR'd with the poll's, for consumers that take an <see cref="ISensitiveContextDetector"/>.</summary>
    private sealed class CombinedSensitiveContext(KeyboardViewModel owner) : ISensitiveContextDetector
    {
        public bool IsSensitiveActive => owner.SensitiveNow();
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    /// <summary>Test seam: the task of the poll the typing path started last (completes after its outcome is applied).</summary>
    internal Task LastSensitivePoll { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// D3: starts one poll at a typing moment (<c>word</c>: a word was opened, <c>key</c>: any later text key,
    /// <c>commit</c>: a word was finished). A gaze click into another field reaches no keyboard handler, so the
    /// only way to notice a switch while a word is open is to ask again at every text key. Returns at once; the
    /// UIA read runs on the thread pool under the 300 ms box and its outcome reaches
    /// <see cref="SensitiveNow"/> / <see cref="LearningBlocked"/> only when it lands — typing never waits for
    /// it, and an overlapping read is turned into <c>busy</c> by the check's own slot. No process lookup and
    /// no counters here: this is on the typing path.
    /// </summary>
    private Task PollSensitiveAt(string at)
    {
        try
        {
            LastSensitivePoll = _sensitiveCheck.Begin(at, _sensitiveContext?.IsSensitiveActive == true, "-",
                FocusEventCounts.Unknown);
            return LastSensitivePoll;
        }
        catch (Exception)
        {
            // A poll that cannot start must never break typing.
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// D3: whether a word may be learned right now. All of: the fail-closed predicate does not hold, the word
    /// was never typed under it (<see cref="_wordTainted"/> / <see cref="_commitTainted"/>), and the poll the last
    /// text key started has landed (a commit that cannot yet say which field the word went into learns
    /// nothing).
    /// </summary>
    private bool LearningAllowed() =>
        !LearningBlocked() && !_wordTainted && !_commitTainted && _lastKeyPoll.IsCompleted;

    /// <summary>
    /// F16: characters typed for the open word (0 at a word boundary). The bar renders are stamped
    /// with this prefix, so a wordend line can say from which typed character a word was on offer.
    /// Includes an inner hyphen/apostrophe, as the final word's length does ("E-M" = 3).
    /// </summary>
    internal int TypedLettersInOpenWord => _wordOpen ? _wordText.Length : 0;

    /// <summary>
    /// F16: the window rendered this list of bar words (index = slot). The recorder keeps them in
    /// memory only for the open word, so the next wordend line can say whether the finished word
    /// was already on offer. A logging fault must never break the render.
    /// </summary>
    internal void NoteBarRendered(IReadOnlyList<string?> words)
    {
        try { E1.NoteBarRender(words, TypedLettersInOpenWord); }
        catch (Exception)
        {
            // Logging must never break the bar render.
        }
    }

    /// <summary>F16: a late next-word fill of slot 0 counts as a render of that slot.</summary>
    internal void NoteNextWordFilled(string word)
    {
        try { E1.NoteNextWordFilled(word); }
        catch (Exception)
        {
            // Logging must never break the bar render.
        }
    }

    // What SensitiveNow() returned the last time an input reached the view-model. The detector has no
    // change event, so a change of sensitivity is only ever SEEN at the next input.
    private bool _wasSensitive;

    /// <summary>
    /// Runs first in every handler that can learn from or build on <see cref="CurrentInput"/> — and,
    /// because E1 reads the mirror BEFORE a key's handler runs, at the top of
    /// <see cref="EmitActivation"/> and before the window's pick log as well. A password is typed with a
    /// sensitive field focused and the user then leaves it by GAZE (a dwell-click on "Log in"): no Tab,
    /// Enter or named key reaches the keyboard, so the editing session never ended and the next Space
    /// would learn the password into the persisted user dictionary. ENTERING a password field is the
    /// mirror image: the text typed in the previous field must not be there to be re-opened. So the
    /// session ends on ANY change of sensitivity, before the new input is handled.
    /// </summary>
    internal void EndSessionOnSensitivityChange(bool isHandler = true)
    {
        var detector = _sensitiveContext?.IsSensitiveActive == true;
        var sensitive = detector || _pollVerdict.IsSensitive;
        // D3: which key, if any, the poll that is about to change the verdict was started for. Taken before this
        // call counts as a handler of its own (the window's per-sample render call is not a handler).
        var lastKey = _lastHandlerWasTextKey ? _lastTextKeyOutput : null;
        if (isHandler)
            _lastHandlerWasTextKey = false;
        if (isHandler)
            _commitTainted = false;

        if (_wasSensitive != sensitive)
        {
            // The detector half did not move, so the POLL did: it describes the field the last text key went
            // into. That key belongs to the new field - the session before it does not.
            var pollCaused = detector == _wasDetector;
            EndEditingSession();   // also forgets the last text key, so a later change can never re-seed it
            if (ShouldReseed(pollCaused, lastKey, _pollVerdict.Generation, _lastKeyPollGeneration))
                ReseedFromLastTextKey(lastKey!);
        }
        _wasSensitive = sensitive;
        _wasDetector = detector;
    }

    /// <summary>
    /// D3: whether the key typed last goes back into the fresh mirror after a verdict change. All of: the POLL half
    /// moved (not the detector), a text key was the last handler, and the verdict that changed it is the one
    /// <b>that key's own poll</b> decided (equal generations) - a show/hide/commit poll, or an older key's, describes
    /// some other moment and must never put a character from another field into this mirror.
    /// </summary>
    internal static bool ShouldReseed(bool pollCaused, string? lastKey, int verdictGeneration, int keyPollGeneration) =>
        pollCaused && !string.IsNullOrEmpty(lastKey) && verdictGeneration == keyPollGeneration;

    /// <summary>
    /// D3: after a poll-driven change of verdict the session was cut, but the key the poll was started for was
    /// typed into the NEW field (the poll lands one key later by design). Put it back as the first character of a
    /// fresh mirror, so the first letter is not dropped and a pick does not delete one character too few.
    /// </summary>
    private void ReseedFromLastTextKey(string key)
    {
        CurrentInput = key;
        if (char.IsLetterOrDigit(key[0]))
        {
            _wordText = key;
            _wordOpen = true;
        }
        _wordTainted = LearningBlocked();
    }

    /// <summary>
    /// The foreground PROCESS name (never a title) for the "keyboard shown" line, or <c>unknown</c>.
    /// </summary>
    public string ForegroundProcessName()
    {
        try { return _contextProbe?.GetForegroundProcessName() ?? "unknown"; }
        catch (Exception) { return "unknown"; }
    }

    /// <summary>
    /// Starts E1's mirror check (<c>hide</c> or <c>enter</c>) and returns at once: the keyboard's
    /// record is snapshotted here on the calling thread, the UI Automation read and the comparison
    /// run off-thread under a hard time box, and only a verdict and lengths are logged. The
    /// caller must invoke it BEFORE the Enter keystroke is sent or the keyboard is hidden.
    /// </summary>
    public void BeginMirrorCheck(string at)
    {
        if (!E1.Enabled) return;
        _ = _mirrorChecker.Begin(at, _recentText + CurrentInput);
    }

    /// <summary>
    /// D4: one read-only <c>IsPassword</c> poll at the keyboard's show/hide moment, logged beside the
    /// event-driven verdict and the detector's LIVE focus-event counters
    /// (<c>Sensitive check at show|hide: event=… poll=… proc=… events=… password=… failures=… own=…</c>).
    /// The counters make "no events" and "every read throws" readable while EyeCtrl is still running.
    /// Returns at once; the poll runs off the UI thread under a 300 ms box. Since D3 the poll's outcome DECIDES
    /// the poll half of <see cref="SensitiveNow"/> (a password field raises it, a timeout / busy / error is
    /// unknown and fails closed for learning, the bar and the LM prompt); the <c>event=</c> field of the line
    /// stays the detector alone.
    /// </summary>
    public Task BeginSensitiveCheck(string at)
    {
        // D3: a show/hide poll describes another moment than the last text key. Forget that key, so a verdict
        // change this poll causes can never re-seed it into a new field's mirror.
        _lastHandlerWasTextKey = false;
        _lastTextKeyOutput = "";
        FocusEventCounts counts = _sensitiveContext is IFocusEventDiagnostics diagnostics
            ? diagnostics.GetFocusEventCounts()
            : FocusEventCounts.Unknown;
        // event= is the DETECTOR alone (as the typing polls pass it): the sitting reads "event=false poll=true" as
        // "the event path missed it", which a combined value would hide.
        return _sensitiveCheck.Begin(at, _sensitiveContext?.IsSensitiveActive == true, ForegroundProcessName(),
            counts);
    }

    public void Configure(int keyDwellMs, int cooldownMs)
    {
        _baselineKeyDwellMs = keyDwellMs;
        _cooldownMs = cooldownMs;
        ApplyEffectiveKeyDwell();
    }

    // The key tracker is not a DwellDetector, so it composes its own effective dwell (design §15:
    // KeyboardViewModel effective key dwell). The _nearestKeyEnteredTimestamp pattern means a mid-dwell
    // change re-evaluates on the next sample without any reset — the same semantics the detector's
    // SetEffectiveDwellTime pins. NB: no early-return on a null provider — Configure MUST assign
    // _keyDwellMs even without one, or ProcessKeyGaze's `<= 0` guard silently kills the keyboard
    // (review round 1, blocker 2). The clamp also covers the no-provider path; it is identity there
    // because KeyboardKeyDwellMs's own guard is exactly [300, 1500].
    private void ApplyEffectiveKeyDwell()
    {
        if (_baselineKeyDwellMs <= 0)
            return; // not configured yet — Configure drives the initial apply
        double effective = _effectiveSettings?.Effective(
            AdaptationKnob.DwellTime, DwellContext.Other, _baselineKeyDwellMs) ?? _baselineKeyDwellMs;
        _keyDwellMs = (int)Math.Clamp(Math.Round(effective),
            AdaptationDwellRanges.KeyboardMinDwellMs, AdaptationDwellRanges.KeyboardMaxDwellMs);
    }

    // The dwell the LATCHED key must be held for. App-escaping keys (enter, tab, Escape, Delete,
    // Insert, shortcut:*, F1–F12) are exempt from the DwellTime knob's forgiving direction. That
    // direction is SHORTER and is driven automatically by the user's own abandonment, so without the
    // exemption it shortens the most consequential keys first, for whoever is struggling most.
    //
    // The floor is max(configured baseline, AppEscapingPolicyFloorMs), and the policy value is 600:
    // an absolute floor that also survives a lowered baseline (see its doc for the decision). The
    // max() keeps a user's larger setting intact, and a tightening fill still raises these keys above
    // the floor — Math.Max is monotone in the composed value.
    private int KeyDwellMsFor(string? keyId)
    {
        if (!KeyboardSpecialActions.IsAppEscaping(keyId))
            return _keyDwellMs;
        int floor = Math.Max(_baselineKeyDwellMs, KeyboardSpecialActions.AppEscapingPolicyFloorMs);
        return Math.Max(_keyDwellMs, floor);
    }

    // E1: emoji enter/exit as mode changes (a hide's own reset is excluded by _e1Resetting).
    // A rebuild replaces the key grid, so the fired key's leave latch cannot survive it — and neither
    // can a paused dwell: the same id may name a DIFFERENT key on the new grid, so resuming it would
    // credit the old key's fill to the new one (O3t).
    partial void OnActiveSubLayoutIdChanged(string value)
    {
        _e1LayoutToken++;
        ClearRearmLatch();
        E1.ClearWordTracking();   // F16: a page reset drops the open word's in-memory bar words
        ClearPausedDwells();
    }

    partial void OnIsEmojiModeChanged(bool value)
    {
        _e1LayoutToken++;
        // The emoji surface replaces the key grid: same rebuild rule as a sub-layout swap.
        ClearRearmLatch();
        E1.ClearWordTracking();   // F16: a mode reset drops the open word's in-memory bar words
        ClearPausedDwells();
        if (_e1Resetting) return;
        E1.RecordMode("emoji", value ? "text" : "emoji", value ? "emoji" : "text");
    }

    public void Receive(ShowKeyboardMessage message) => IsVisible = true;
    public void Receive(HideKeyboardMessage message) => IsVisible = false;

    /// <summary>P1 D6: whether the keyboard's output is targeting a note's editor. Set by the
    /// note manager's <see cref="NoteEditingChangedMessage"/>; drives the "→ Note" indicator while
    /// the keyboard is visible. Deliberately NOT reset when the keyboard hides (a hide mid-Edit is
    /// an edge-bar Close, not the end of editing — the ⌨ control re-summons and the indicator
    /// returns with it, P1 D8).</summary>
    [ObservableProperty] private bool _isTargetingNote;

    /// <summary>
    /// P1 D6: the note editor's hand-over. The one <c>NoteEditingChangedMessage(true)</c> a switch
    /// between editors sends runs this, so the old app's (or the previous note's) half-typed
    /// <see cref="CurrentInput"/> cannot decide how much the next prediction deletes — predictions
    /// are deliberately not seeded from the note in v1.
    /// </summary>
    public void ResetInputContext()
    {
        CurrentInput = "";
        _previousWord = null;
        _recentText = "";
        _wordOpen = false;
        _wordText = "";
        E1.ClearWordTracking();
    }

    public void Receive(NoteEditingChangedMessage message)
    {
        if (!message.Editing)
        {
            IsTargetingNote = false;
            return;
        }

        ResetInputContext();
        // Fixup m5 (execution deviations): a locked or one-shot Ctrl/Alt/Win survives the context
        // reset and silently swallows every note key (P1 D2) — an owner who left Ctrl latched
        // would type into an empty note. Entering Edit clears the SYSTEM modifiers, one-shot and
        // locked alike; Shift and CapsLock are text modifiers and stay.
        ClearSystemModifiers();
        IsTargetingNote = true;
    }

    // Hiding ends the keyboard's interaction context. Every other dwell-owning surface resets its
    // detector state on that transition; the keyboard was the only one that did not, so a stale
    // tracker credited the whole hidden interval on the first sample after reopen (F3's reopen
    // trigger) and a non-default sub-layout/emoji mode reopened as a trap. Reset on the property
    // rather than inside Receive(HideKeyboardMessage): a direct IsVisible write takes the same
    // path, and the state cannot disagree with the flag.
    partial void OnIsVisibleChanged(bool value)
    {
        if (!value)
            ResetInteractionState();
    }

    /// <summary>
    /// Clears the state that describes the CURRENT interaction. Called when the keyboard hides:
    /// accumulated dwell must not survive into the next open (the hidden interval is not held
    /// gaze) and neither must <see cref="NearestKeyId"/>, which would otherwise latch a key from
    /// a layout the next sample's positions may not even contain.
    ///
    /// <para>
    /// Mode state resets too. <see cref="ActiveSubLayoutId"/> and <see cref="IsEmojiMode"/> used
    /// to survive hide/show, so a user who hid the keyboard while inside the numbers, symbols or
    /// function layout — or emoji mode — reopened into the same layout and had to find their way
    /// back with the keys in front of them. Reopening should be the recovery a confused
    /// gaze-only user reaches for first, not a second trap. The trade is one extra dwell to get
    /// back to a non-default layout, against a session-long trap.
    /// </para>
    /// </summary>
    private void ResetInteractionState()
    {
        NearestKeyId = null;
        _nearestKeyIsRepeatDwell = false;
        NearestKeyProgress = 0;
        _nearestKeyEnteredTimestamp = 0;
        _lastOnKeyTimestampUs = 0;
        _lastSampleTimestampUs = 0;
        _lastGazeInsideWindowPoint = null;
        _landingSuppressionPending = false;
        _landingSuppressionStartsOnNextSample = false;
        _landingSuppressionFromShow = false;
        ClearSuppressionAnchor();
        ClearRearmLatch();
        ClearPausedDwells();
        FinishHoldOn(capped: false);
        _slipCandidate = null;
        _slipArmed = false;
        _e1HasLastFire = false;
        _e1PreviousFireWasText = false;
        _e1LayoutToken++;
        _e1Restarts = 0;
        _e1Samples = 0;

        // D3: a hide ends the interaction; the key typed before it is stale (and a verdict change by the
        // show poll must never re-seed it into the next field's mirror).
        _lastHandlerWasTextKey = false;   // D3: a hide ends the interaction; the key typed before it is stale
        _lastTextKeyOutput = "";

        // The focus may have moved while the keyboard was away, and the singleton VM outlives the
        // hidden window: a mirror kept across the hide would let the next pick delete the wrong
        // text. The owner's rule says exiting ends the editing session.
        EndEditingSession();

        // A hide's own mode resets are not the user's mode changes: they must not read as an
        // emoji exit (or an undo of the entry) in the E1 log.
        _e1Resetting = true;
        try { IsEmojiMode = false; }
        finally { _e1Resetting = false; }
        ActiveSubLayoutId = _layout?.DefaultSubLayout ?? "letters";

        // M7 (impl review M2; symptom corrected r2 N4): raised AFTER the assignment above —
        // the window rebuilds the keys synchronously on it, and raising earlier (e.g. an
        // OnActiveSubLayoutIdChanged hook, which fires before PropertyChanged) would repaint
        // the OLD grid. Without this raise, a hide from a non-letters layout with Caps armed
        // reopens with the Caps key unlit and the SHIFT-BEARING labels stale (QWERTZ ß,
        // AZERTY é è ç à) while the keys type capitals — plain letter labels are already
        // capitals and never go stale.
        OnPropertyChanged(nameof(ActiveModifiers));
    }

    /// <summary>
    /// Key dwell tracking: picks the targeted key and tracks dwell time directly. The pick is
    /// <see cref="KeyTargeting.PickKey"/> — the key whose BOX contains the gaze, else the nearest
    /// centre among the keys whose box is within 8 physical px — so a gaze inside a key selects
    /// that key, the gutters between keys still resolve to the nearer one, and empty space (a ragged
    /// row's indent, beside the keyboard) picks nothing. <see cref="NearestKeyId"/> keeps its name:
    /// in the gutters it is still the nearest key.
    /// </summary>
    /// <param name="keyScreenPositions">Key centres in physical pixels. Telemetry reports these.</param>
    /// <param name="keyScreenBoxes">Key boxes in physical pixels, from the same transform as the
    /// centres. Null is plain nearest-centre; production always passes them.</param>
    public void ProcessKeyGaze(Dictionary<string, PhysicalPoint> keyScreenPositions,
        PhysicalPoint gazePoint, bool isGazeInsideWindow, long timestampUs,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes = null)
    {
        if (keyScreenPositions.Count == 0 || _keyDwellMs <= 0) return;

        _lastKeyScreenPositions = keyScreenPositions;
        if (isGazeInsideWindow)
            _lastGazeInsideWindowPoint = gazePoint;

        // How long the stream was silent since the last DELIVERED sample, measured before this
        // sample replaces the mark. See MaxContinuousSampleGapUs.
        long sinceLastSampleUs = timestampUs - _lastSampleTimestampUs;
        _lastSampleTimestampUs = timestampUs;

        // E1: the post-fire hold-on watch (one rect test while it is open; nothing is logged per sample).
        if (_holdOnActive)
            UpdateHoldOn(keyScreenPositions, keyScreenBoxes, gazePoint, isGazeInsideWindow,
                timestampUs, sinceLastSampleUs);

        // O3t: a paused candidate whose excursion has outlasted KeyDwellPauseUs is a real switch and
        // is abandoned NOW, before this sample can start anything else. It runs before every branch
        // below (the cooldown and the second-dwell returns included), so a pause can never leak past
        // its window or be resumed by the sample that should end it.
        ExpirePausedDwells(keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs);

        // A SHOW's landing arm has no gaze timestamp to date its window from (the keyboard appears
        // between samples), so its reaction window starts at the FIRST sample after the show. Only
        // a gaze already on the keys — or arriving within ShowLandingReactionWindowUs, below
        // reaction latency — is the defect the show guard exists for; a later landing is a
        // deliberate look at the keyboard and types normally.
        if (_landingSuppressionPending && _landingSuppressionStartsOnNextSample)
        {
            _landingSuppressionStartsOnNextSample = false;
            _landingSuppressionDeadlineUs = timestampUs + ShowLandingReactionWindowUs;
        }

        // "One look, one key": advance the fired key's leave clock on EVERY delivered sample —
        // including those during the cooldown, which return below before any dwell decision. The
        // leave is a look OFF the keyboard, not off the key: a gaze on another key is still on
        // the keyboard, and only that key's own fire (which replaces the latch) re-arms the fired
        // key. "Off" means outside the key area grown by ONE key pitch: the margin closes the
        // edge-key hole (64–86 px past the top row is on the prediction bar, outside KeyRows, and
        // used to clear the latch) while a real look 1.5 pitches out still re-arms. The geometry
        // is the boxes/centres the VM already receives; no window rect is needed.
        AdvanceRearmLatch(
            IsGazeInsideKeyboardReach(gazePoint, keyScreenPositions, keyScreenBoxes, isGazeInsideWindow),
            timestampUs, sinceLastSampleUs);

        // A SHOW's landing anchor is released when the gaze has been continuously OFF the key area
        // for RearmLeaveUs (the latch's rule): a look at the prediction bar or anywhere else proves
        // the gaze has seen the shown keyboard, so a return is a deliberate look and must type. A
        // single stray off sample does not release it. Swap/move/un-yield anchors keep their
        // in-grid-only release — do not extend this to them (requirement: D13 unchanged).
        if (_landingAnchorFromShow)
        {
            if (isGazeInsideWindow)
            {
                _showAnchorOffKeyStartedUs = null;
            }
            else if (sinceLastSampleUs > MaxContinuousSampleGapUs)
            {
                // A pause is not evidence the gaze moved: the run starts at this sample, and the
                // silence neither counts toward nor completes a leave.
                _showAnchorOffKeyStartedUs = timestampUs;
            }
            else if (_showAnchorOffKeyStartedUs is not { } offSince)
            {
                _showAnchorOffKeyStartedUs = timestampUs;
            }
            else if (timestampUs - offSince >= RearmLeaveUs)
            {
                ClearSuppressionAnchor();
            }
        }

        if (!isGazeInsideWindow)
        {
            // A look off the keyboard is an off-key excursion for the latched repeatable key's second
            // dwell: pause it (the latch's own 120 ms leave ends it shortly). This must run before
            // NearestKeyId is cleared, or a return would credit the off-keyboard interval as
            // on-key time.
            AdvanceRepeatDwell(null, timestampUs, sinceLastSampleUs);
            // O3t: the window edge is treated like any other excursion (see SuspendCandidate): a
            // quick slip out and back resumes the key, and a stay outside past KeyDwellPauseUs
            // abandons it with the GazeLeft reason, exactly as before — just at the window's end.
            SuspendCandidate(keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs,
                AbandonReason.GazeLeft);
            _lastGazeInsideWindowPoint = null;
            return;
        }

        // Review 01 F1b / fixup 02 R1: the first in-key-area sample after a gaze-off un-yield is
        // the LANDING — but only while the guard window is open. A later first sample means the
        // gaze has seen the moved grid; the flag is discarded and typing proceeds normally. When
        // it is in time, the anchor goes on THIS sample, against the CURRENT (post-move) centres.
        // This runs before the cooldown check below: a landing during the post-activation
        // cooldown still sets the anchor, which then guards the samples after.
        if (_landingSuppressionPending)
        {
            _landingSuppressionPending = false;
            if (timestampUs <= _landingSuppressionDeadlineUs)
            {
                ArmSuppressionAt(gazePoint, keyScreenPositions);
                _landingAnchorFromShow = _landingSuppressionFromShow && _swapSuppressedAnchor == gazePoint;
            }
            _landingSuppressionFromShow = false;
        }

        // Post-activation cooldown (deliberately no emission — not a struggle signal).
        if (timestampUs < _keyCooldownEndTimestamp)
        {
            if (NearestKeyId != null)
            {
                NearestKeyProgress = 0;
                NearestKeyId = null;
                _nearestKeyIsRepeatDwell = false;
            }
            return;
        }

        if (_swapSuppressedAnchor is { } suppressionAnchor)
        {
            if (gazePoint.DistanceSquaredTo(suppressionAnchor) > _swapSuppressedClearRadiusSquared)
            {
                ClearSuppressionAnchor();   // gaze moved meaningfully away — normal dwell resumes
            }
            else
            {
                // D13: still resting on the landing spot — nothing dwells. A move re-placed the
                // grid under the gaze; the second-dwell clock must not credit that interval.
                ResetRepeatDwell();
                if (NearestKeyId != null)
                {
                    NearestKeyProgress = 0;
                    NearestKeyId = null;
                    _nearestKeyIsRepeatDwell = false;
                }
                return;
            }
        }

        // Box-first, then nearest centre within the 8 px band. Only WHICH key changes; everything
        // below is the same.
        string? pickedKeyId = KeyTargeting.PickKey(gazePoint, keyScreenPositions, keyScreenBoxes);

        // The latched repeatable key's second dwell: while the gaze is on it, the outline fills over
        // KeyboardLongLook.RepeatDwellUs; on completion the key fires again and re-latches, so a
        // triple needs another full second dwell. A short excursion pauses the fill
        // (AdvanceRepeatDwell); a latch whose action is excluded (page switch, close, move) has no
        // second dwell and keeps the old "cannot start another normal dwell" nulling below.
        if (_rearmLatchedKeyId is not null && _rearmLatchedKeyIsRepeatable)
        {
            if (AdvanceRepeatDwell(pickedKeyId, timestampUs, sinceLastSampleUs))
            {
                var firedKeyId = _rearmLatchedKeyId;
                // Latch BEFORE the activation event: an auto-return swap in a KeyDwellCompleted
                // handler rebuilds the grid and clears the latch together with it.
                LatchFiredKey(firedKeyId);
                ActivateDwelledKey(keyScreenPositions, keyScreenBoxes, gazePoint, firedKeyId, timestampUs);
                return;
            }
            if (pickedKeyId is not null
                && string.Equals(pickedKeyId, _rearmLatchedKeyId, StringComparison.Ordinal))
            {
                ShowRepeatDwell(keyScreenPositions, keyScreenBoxes, gazePoint, pickedKeyId, timestampUs);
                return;
            }
        }
        else if (_rearmLatchedKeyId is not null)
        {
            ResetRepeatDwell();
        }

        string? nearestId = pickedKeyId;

        // "One look, one key": a non-repeatable latched key may not start another dwell while
        // the gaze is still on it. Nulling the candidate (rather than skipping the dwell code)
        // routes it through the ordinary NearestKeyId change: no progress is shown and no
        // telemetry is invented. Other keys never match the latch, so they dwell normally.
        if (RearmNeedsLeave(nearestId))
            nearestId = null;

        if (nearestId != NearestKeyId)
        {
            // O3t: the gaze left the candidate. Everything except an app-escaping key (and a
            // repeat-dwell candidate, which owns its own clock) is paused, not reset, so a glance
            // back within KeyDwellPauseUs continues the fill.
            SuspendCandidate(keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs,
                AbandonReason.NearestChanged);

            if (nearestId != null && _pausedDwells.Remove(nearestId, out var paused))
            {
                // Back within KeyDwellPauseUs: continue from the frozen elapsed. The pause is not
                // credited, and — like the entering sample — this one adds no time.
                NearestKeyId = nearestId;
                _nearestKeyEnteredTimestamp =
                    timestampUs - (paused.LastOnKeyTimestampUs - paused.EnteredTimestampUs);
                _lastOnKeyTimestampUs = timestampUs;
                _e1DwellStartPoint = paused.DwellStartPoint;
                _e1Samples = paused.Samples;
                _e1SumDxPx = paused.SumDxPx;
                _e1SumDyPx = paused.SumDyPx;
                _e1PausedExcursions = paused.PausedExcursions + 1;
                AddDwellOffset(keyScreenPositions, gazePoint, nearestId);
                NearestKeyProgress = Math.Min(1.0,
                    (double)(_lastOnKeyTimestampUs - _nearestKeyEnteredTimestamp)
                    / (KeyDwellMsFor(nearestId) * MathConstants.MicrosecondsPerMillisecond));
            }
            else
            {
                // A new dwell — or none. The key the gaze moved to starts its OWN clock here, so a
                // real switch inherits only the time spent on it since arrival, never the paused key's.
                _nearestKeyIsRepeatDwell = false;
                NearestKeyProgress = 0;
                NearestKeyId = nearestId;
                _nearestKeyEnteredTimestamp = timestampUs;
                _lastOnKeyTimestampUs = timestampUs;
                // Where this candidate's dwell BEGAN: the saccade is measured from the previous fire
                // point to here, so it does not depend on how soon after the fire the dwell was
                // allowed to start.
                _e1DwellStartPoint = gazePoint;
                _e1PausedExcursions = 0;
                if (nearestId != null)
                    StartDwellOffsets(keyScreenPositions, gazePoint, nearestId);
            }
        }
        else if (nearestId != null)
        {
            if (sinceLastSampleUs > MaxContinuousSampleGapUs)
            {
                // The stream paused (blink, tracker dropout, hidden interval). Crediting the pause
                // here is the F3 defect — a timestamp-based clock counts the silence as held gaze.
                // Restart instead, so only continuous gaze completes the dwell.
                NearestKeyProgress = 0;
                _nearestKeyEnteredTimestamp = timestampUs;
                _lastOnKeyTimestampUs = timestampUs;
                _e1Restarts++;
                _e1PausedExcursions = 0;   // the restarted attempt starts over, forgiven pauses included
                StartDwellOffsets(keyScreenPositions, gazePoint, nearestId);
            }
            else
            {
                AddDwellOffset(keyScreenPositions, gazePoint, nearestId);
                _lastOnKeyTimestampUs = timestampUs;
                long elapsed = timestampUs - _nearestKeyEnteredTimestamp;
                int dwellMs = KeyDwellMsFor(nearestId);
                NearestKeyProgress = Math.Min(1.0, (double)elapsed / (dwellMs * MathConstants.MicrosecondsPerMillisecond));

                if (elapsed >= dwellMs * MathConstants.MicrosecondsPerMillisecond)
                {
                    // Latch BEFORE the activation event: an auto-return swap in a KeyDwellCompleted
                    // handler rebuilds the grid and clears the latch together with it.
                    LatchFiredKey(nearestId);
                    ActivateDwelledKey(keyScreenPositions, keyScreenBoxes, gazePoint, nearestId, timestampUs);
                }
            }
        }
    }

    /// <summary>
    /// The shared tail of a normal or second-dwell fire: E1 first (it reads the mirror and the
    /// layout before the action changes either), then clear the candidate, start the post-activation
    /// cooldown and raise the event. The caller has already latched the fired key.
    /// </summary>
    private void ActivateDwelledKey(Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes, PhysicalPoint gazePoint,
        string keyId, long timestampUs)
    {
        // O3t: a fire ends the look. A pause still open belongs to a look that is over, and with a
        // cooldown shorter than KeyDwellPauseUs it could otherwise be resumed after the cooldown and
        // type a second key from one A->B->A->B wobble ("one look, one key"). Fixup 02: each one ends
        // with the line expiry would have written, not silently — the keys this look crossed still
        // count as abandons. It runs BEFORE EmitActivation, exactly as an expiry on this sample
        // would, so the fired key's line carries the same restarts count and the lines keep expiry's
        // order (the abandons, then the key).
        EndPausedDwellsAtFire(keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs);
        EmitActivation(keyScreenPositions, gazePoint, keyId, timestampUs, keyScreenBoxes);
        NearestKeyProgress = 0;
        NearestKeyId = null;
        _nearestKeyIsRepeatDwell = false;
        _e1PausedExcursions = 0;   // the dwell that fired is over; the count belongs to it
        _keyCooldownEndTimestamp = timestampUs + (_cooldownMs * MathConstants.MicrosecondsPerMillisecond);
        KeyDwellCompleted?.Invoke(keyId);
    }

    /// <summary>
    /// O3t: clears the current candidate as the gaze leaves it. An app-escaping key keeps today's
    /// immediate reset (its deliberate-press floor must not be shortened by a glance back, and rule 4
    /// requires its abandon at the leave); a repeat-dwell candidate is silent and owns its own
    /// excursion clock (<see cref="AdvanceRepeatDwell"/>, F4/F8 unchanged); every other key's dwell
    /// is stored frozen and resumable for <see cref="KeyDwellPauseUs"/>.
    /// </summary>
    private void SuspendCandidate(Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes, PhysicalPoint gazePoint,
        long timestampUs, AbandonReason reason)
    {
        if (NearestKeyId is null) return;

        if (!_nearestKeyIsRepeatDwell)
        {
            if (KeyboardSpecialActions.IsAppEscaping(NearestKeyId))
            {
                _e1Restarts++;
                EmitAbandonIfNeeded(keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs, reason);
            }
            else
            {
                _pausedDwells[NearestKeyId] = new PausedDwell(
                    NearestKeyId, _nearestKeyEnteredTimestamp, timestampUs, _lastOnKeyTimestampUs,
                    _e1SumDxPx, _e1SumDyPx, _e1Samples, _e1DwellStartPoint, _e1PausedExcursions, reason);
            }
        }

        NearestKeyProgress = 0;
        NearestKeyId = null;
        _nearestKeyIsRepeatDwell = false;
    }

    /// <summary>
    /// O3t: every paused candidate whose excursion has outlasted <see cref="KeyDwellPauseUs"/> is a
    /// real switch now and is abandoned once. The line reports the fill at the key's last ON-KEY
    /// sample and the same endms the old immediate switch would have reported (the excursion is not
    /// a sample-stream hole); the gate and the sink keep the switch sample's progress, so the counts
    /// stay comparable with the ones the detector produces everywhere else.
    /// </summary>
    private void ExpirePausedDwells(Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes, PhysicalPoint gazePoint, long timestampUs)
    {
        if (_pausedDwells.Count == 0) return;

        List<PausedDwell>? expired = null;
        foreach (var paused in _pausedDwells.Values)
        {
            if (timestampUs - paused.LeftTimestampUs > KeyDwellPauseUs)
                (expired ??= new()).Add(paused);
        }
        if (expired is null) return;

        AbandonPausedDwells(expired, keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs);
    }

    /// <summary>
    /// Fixup 02 (review 02, finding 1): a fire ends the look, so every pause still open on another
    /// key ends with it — one abandon line each, with exactly the fields an expiry on this sample
    /// writes (the fill at the key's last ON-KEY sample, its own reason and endms). Dropping them
    /// silently, as the plain clear did, loses the crossings of the very look that typed: on the
    /// owner's 20.11 / 21.11 typing that is 7 / 2 lines (4 / 1 above the gate), so post-ship E1
    /// would count fewer abandons than really happened for a reason that is not the pause rule. The
    /// fired key has no record to end — a resume removes it, and a repeat-dwell candidate never gets
    /// one — so its own state and line are untouched.
    /// </summary>
    private void EndPausedDwellsAtFire(Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes, PhysicalPoint gazePoint, long timestampUs)
    {
        if (_pausedDwells.Count == 0) return;

        AbandonPausedDwells(new List<PausedDwell>(_pausedDwells.Values),
            keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs);
    }

    /// <summary>
    /// The shared tail of an expired or fire-ended pause: remove each candidate and write the ONE
    /// abandon line its switch would have written, oldest leave first so a sample that ends several
    /// reads the same either way.
    /// </summary>
    private void AbandonPausedDwells(List<PausedDwell> ended,
        Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes, PhysicalPoint gazePoint, long timestampUs)
    {
        if (ended.Count > 1)
            ended.Sort((a, b) => a.LeftTimestampUs != b.LeftTimestampUs
                ? a.LeftTimestampUs.CompareTo(b.LeftTimestampUs)
                : string.CompareOrdinal(a.KeyId, b.KeyId));

        foreach (var paused in ended)
        {
            _pausedDwells.Remove(paused.KeyId);
            _e1Restarts++;
            EmitAbandonCore(paused.KeyId, paused.EnteredTimestampUs, paused.LeftTimestampUs,
                paused.LastOnKeyTimestampUs, paused.Samples, paused.SumDxPx, paused.SumDyPx,
                keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs, paused.Reason);
        }
    }

    /// <summary>Drops every paused dwell without a line: a grid rebuild may reuse an id for a different key.</summary>
    private void ClearPausedDwells()
    {
        _pausedDwells.Clear();
        _e1PausedExcursions = 0;
    }

    // Reports an abandonment of the CURRENT NearestKeyId (still set at the call point) if it had
    // accumulated at least the threshold. No-op when there is no sink or no in-progress key.
    // The gazePoint fallback for the center is unreachable in practice — key ids are stable within
    // a layout, so keyScreenPositions always contains NearestKeyId here — but keeps this total.
    private void EmitAbandonIfNeeded(Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes,
        PhysicalPoint gazePoint, long timestampUs, AbandonReason reason)
    {
        if (NearestKeyId is null) return;
        EmitAbandonCore(NearestKeyId, _nearestKeyEnteredTimestamp, timestampUs, _lastOnKeyTimestampUs,
            _e1Samples, _e1SumDxPx, _e1SumDyPx, keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs,
            reason);
    }

    // The abandon itself, from explicit candidate facts: the active path passes its live fields, and
    // a paused (O3t) candidate passes the state frozen when the gaze left it, so a late abandon
    // reports the same pct and endms the switch itself would have.
    private void EmitAbandonCore(string keyId, long enteredTimestampUs, long switchTimestampUs,
        long lastOnKeyTimestampUs, int samples, double sumDxPx, double sumDyPx,
        Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes,
        PhysicalPoint gazePoint, long timestampUs, AbandonReason reason)
    {
        if (_sink is null && !E1.Enabled) return;
        // Progress against the abandoned KEY's own dwell (the escaping floor included), so an
        // escaping key's abandonment is not over-reported relative to the letters around it.
        int dwellMs = KeyDwellMsFor(keyId);
        double progress = Math.Min(1.0,
            (double)(switchTimestampUs - enteredTimestampUs) / (dwellMs * MathConstants.MicrosecondsPerMillisecond));
        // Shared with DwellDetector: cross-context comparability in Phase-1b scoring depends on every
        // surface using the same cut-off.
        if (progress < TelemetryThresholds.AbandonProgress) return;
        var center = keyScreenPositions.TryGetValue(keyId, out var c) ? c : gazePoint;
        // E1 alone reports the fill at the LAST sample CREDITED to the key. `switchTimestampUs`
        // belongs to the sample that ENDED the dwell, which already sits on the neighbour
        // (NearestChanged) or outside the window (GazeLeft), so measuring to it logs one step more
        // than the key reached. `progress` above deliberately keeps that sample: the gate must stay
        // the cut-off DwellDetector applies in every context, and the abandon COUNTS must stay
        // comparable with the E1 data already collected. The E1 pct may therefore sit below the gate
        // value (e.g. 27).
        double onKeyProgress = Math.Min(1.0,
            (double)(lastOnKeyTimestampUs - enteredTimestampUs)
            / (dwellMs * MathConstants.MicrosecondsPerMillisecond));
        // How long the stream was silent — or the gaze elsewhere — between that last credited sample
        // and the one that ended the dwell: a large value marks a blink or tracker pause before the
        // switch. For a paused candidate the switch is the sample that LEFT the key, so the 300 ms
        // excursion itself is not reported as a hole.
        int endMs = (int)((switchTimestampUs - lastOnKeyTimestampUs) / MathConstants.MicrosecondsPerMillisecond);
        RecordAbandonE1(keyId, keyScreenBoxes, gazePoint, center, samples, sumDxPx, sumDyPx,
            timestampUs, onKeyProgress, endMs, reason);
        if (_sink is null) return;
        _sink.Report(new DwellOutcome(
            timestampUs, DwellContext.Keyboard, keyId,
            OutcomeKind.Abandoned, reason, progress, gazePoint, center, 0, null));
    }

    private void EmitActivation(Dictionary<string, PhysicalPoint> keyScreenPositions,
        PhysicalPoint gazePoint, string keyId, long timestampUs,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes)
    {
        // E1 first: it reads CurrentInput and the layout BEFORE the key's action (which the
        // KeyDwellCompleted raise below triggers) changes either — so the sensitivity guard must run
        // before it too, or the first key line after leaving a password field describes the password.
        EndSessionOnSensitivityChange();
        RecordKeyE1(keyScreenPositions, keyScreenBoxes, gazePoint, keyId, timestampUs);
        if (_sink is null) return;
        // gazePoint fallback is unreachable in practice (keyId just matched a dictionary entry).
        var center = keyScreenPositions.TryGetValue(keyId, out var c) ? c : gazePoint;
        _sink.Report(new DwellOutcome(
            timestampUs, DwellContext.Keyboard, keyId,
            OutcomeKind.Activated, AbandonReason.None, 1.0, gazePoint, center, 0, null));
    }

    // ---- E1 ------------------------------------------------------------------------------

    private void StartDwellOffsets(Dictionary<string, PhysicalPoint> keyScreenPositions,
        PhysicalPoint gazePoint, string keyId)
    {
        _e1SumDxPx = 0;
        _e1SumDyPx = 0;
        _e1Samples = 0;
        AddDwellOffset(keyScreenPositions, gazePoint, keyId);
    }

    private void AddDwellOffset(Dictionary<string, PhysicalPoint> keyScreenPositions,
        PhysicalPoint gazePoint, string keyId)
    {
        if (!keyScreenPositions.TryGetValue(keyId, out var center)) return;
        _e1SumDxPx += gazePoint.X - center.X;
        _e1SumDyPx += gazePoint.Y - center.Y;
        _e1Samples++;
    }

    // The key's row/column and definition, found by the same id rule the window mints ids with.
    // Not resolvable (emoji surface, a key from another sub-layout): -1/-1 and no definition, so
    // an emoji's id (which can BE the glyph) is never read, let alone logged.
    private bool TryResolveKey(string keyId, out KeyDefinition? definition, out int row, out int col)
    {
        definition = null;
        row = col = -1;
        if (_layout is null || IsEmojiMode
            || !_layout.SubLayouts.TryGetValue(ActiveSubLayoutId, out var sub))
            return false;

        for (var r = 0; r < sub.Rows.Count; r++)
        {
            for (var c = 0; c < sub.Rows[r].Count; c++)
            {
                var key = sub.Rows[r][c];
                var id = !string.IsNullOrEmpty(key.SpecialAction) ? key.SpecialAction : $"key_{r}_{c}";
                if (id != keyId) continue;
                definition = key;
                row = r;
                col = c;
                return true;
            }
        }
        return false;
    }

    // A line for a text key (letter, digit, symbol, emoji) never names the key and never carries a
    // pixel offset. One closed class says which outer quarter of the box the gaze rested in.
    private static bool IsTextKey(string cls) => KeyboardE1Recorder.IsIdentityFree(cls);

    // The row's position among the rows that HOLD TEXT KEYS (a row needs at least three plain keys),
    // as a top/mid/bot third. The Space/function row holds none and is not counted.
    private string TextRowBand(int row)
    {
        if (_layout is null || !_layout.SubLayouts.TryGetValue(ActiveSubLayoutId, out var sub) || row < 0)
            return KeyboardE1Slip.None;
        int ordinal = -1, count = 0;
        for (var r = 0; r < sub.Rows.Count; r++)
        {
            var plain = sub.Rows[r].Count(k => string.IsNullOrEmpty(k.SpecialAction));
            if (plain < KeyboardE1Slip.MinTextKeysPerTextRow) continue;
            if (r == row) ordinal = count;
            count++;
        }
        return KeyboardE1Slip.RowBand(ordinal, count);
    }

    // The letter box goes on a `layout` line once per (re)layout, ahead of the first key line after it.
    private void EnsureLayoutLineE1()
    {
        if (_e1LayoutLoggedToken == _e1LayoutToken) return;
        _e1LayoutLoggedToken = _e1LayoutToken;
        var (w, h) = LetterBoxPx();
        E1.RecordLayout(ActiveSubLayoutId, w, h);
    }

    // Forget everything pending that describes typed text.
    private void DropTextStateE1()
    {
        _slipCandidate = null;
        _slipArmed = false;
        _holdOnActive = false;
        _e1Restarts = 0;
        _e1PausedExcursions = 0;
        // The next non-text key's saccade would be measured from the last key typed INSIDE the muted
        // field: forget that fire point, and withhold the next line's saccade as after a text key.
        _e1HasLastFire = false;
        _e1PreviousFireWasText = true;
        LastKeySeq = 0;
    }

    private void RecordAbandonE1(string keyId, IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes,
        PhysicalPoint gazePoint, PhysicalPoint center, int samples, double sumDxPx, double sumDyPx,
        long timestampUs, double onKeyProgress, int endMs, AbandonReason reason)
    {
        try
        {
            if (!E1.Enabled) return;
            if (E1.Muted()) { DropTextStateE1(); return; }

            TryResolveKey(keyId, out var definition, out var row, out var col);
            var (cls, action) = KeyboardE1Classifier.Classify(definition, IsEmojiMode);
            var geometry = E1Geometry?.Invoke() ?? KeyboardE1Geometry.Unknown;
            // The offset is the MEAN over the abandoned dwell (where the gaze rested on the key), not the
            // sample that ended it: on NearestChanged that sample already sits on the NEXT key, and its
            // offset would hand over the direction from one key to the next.
            var meanDx = samples > 0 ? sumDxPx / samples : gazePoint.X - center.X;
            var meanDy = samples > 0 ? sumDyPx / samples : gazePoint.Y - center.Y;
            var edgeQuarter = KeyboardE1Slip.None;
            if (IsTextKey(cls) && keyScreenBoxes is not null && keyScreenBoxes.TryGetValue(keyId, out var box))
                edgeQuarter = KeyboardE1Slip.EdgeQuarter(meanDx, meanDy, box.Width, box.Height);
            EnsureLayoutLineE1();
            E1.RecordAbandon(new AbandonE1(
                timestampUs, row, col, cls, action,
                (int)Math.Round(onKeyProgress * 100), reason.ToString(), endMs,
                (int)Math.Round(meanDx), (int)Math.Round(meanDy), edgeQuarter,
                ActiveSubLayoutId, geometry.Edge));
        }
        catch (Exception)
        {
            // Logging must never swallow the gaze path.
        }
    }

    private void RecordKeyE1(Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes,
        PhysicalPoint gazePoint, string keyId, long timestampUs)
    {
        // The fire point is where the NEXT dwell's saccade is measured from, whether or not this
        // activation is logged.
        var previousFirePoint = _e1LastFirePoint;
        var hadPreviousFire = _e1HasLastFire;
        _e1LastFirePoint = gazePoint;
        _e1HasLastFire = true;

        // F10: E1 runs BEFORE the key's action; a fault in it (a callback, the dictionary scan, a
        // logger) must never swallow the user's key press.
        try
        {
            if (!E1.Enabled) return;
            if (E1.Muted()) { DropTextStateE1(); return; }
            FinishHoldOn(capped: false);

            TryResolveKey(keyId, out var definition, out var row, out var col);
            var (cls, action) = KeyboardE1Classifier.Classify(definition, IsEmojiMode);
            var textKey = IsTextKey(cls);
            var center = keyScreenPositions.TryGetValue(keyId, out var c) ? c : gazePoint;
            var dx = gazePoint.X - center.X;
            var dy = gazePoint.Y - center.Y;
            var meanDx = _e1Samples > 0 ? _e1SumDxPx / _e1Samples : dx;
            var meanDy = _e1Samples > 0 ? _e1SumDyPx / _e1Samples : dy;
            int boxW = 0, boxH = 0;
            PhysicalRect? boxRect = null;
            if (keyScreenBoxes is not null && keyScreenBoxes.TryGetValue(keyId, out var box))
            {
                boxW = (int)Math.Round(box.Width);
                boxH = (int)Math.Round(box.Height);
                boxRect = box;
            }
            var geometry = E1Geometry?.Invoke() ?? KeyboardE1Geometry.Unknown;

            // The saccade into this key as one of three classes in key pitches: the displacement from
            // the PREVIOUS fire point to where this dwell began (independent of the cooldown). Logged on
            // a non-text key's line, and for a text key only if it is later corrected.
            var pitch = KeyboardE1Slip.Pitch(keyScreenPositions.Values);
            var saccadeClass = hadPreviousFire
                ? KeyboardE1Slip.SaccadeClass(
                    Math.Sqrt(_e1DwellStartPoint.DistanceSquaredTo(previousFirePoint)), pitch)
                : KeyboardE1Slip.None;

            // Backspace class: inside the word being typed (a correction) vs into committed text.
            var backspaceClass = KeyboardE1Classifier.None;
            if (cls is KeyE1.Backspace or KeyE1.DeleteWord)
                backspaceClass = CurrentInput.Length > 0 ? "word" : _recentText.Length > 0 ? "committed" : "none";

            // Shadow likely-bit: was the activated letter among the 5 letters that most often continue
            // the prefix? Evaluated once per letter keystroke, on the prefix as it stands before the
            // key's action, KEPT in memory, and logged only if the letter is corrected. SHADOW ONLY.
            bool likely = false, wordStart = false, noContinuation = false;
            if (cls == KeyE1.Letter && definition is not null)
            {
                var output = IsShifted && !string.IsNullOrEmpty(definition.ShiftOutput)
                    ? definition.ShiftOutput : definition.Output;
                var letters = _orchestrator?.WordPredictor.LikelyNextLetters(CurrentInput, 5);
                wordStart = CurrentInput.Length == 0;
                noContinuation = letters is null || (!wordStart && letters.Count == 0);
                likely = letters is not null && output.Length > 0
                    && letters.Contains(char.ToLowerInvariant(output[0]));
            }

            var edgeQuarter = textKey ? KeyboardE1Slip.EdgeQuarter(meanDx, meanDy, boxW, boxH) : KeyboardE1Slip.None;

            // A NON-text key's saccade and restart count describe the path from the PREVIOUS fire. When
            // that was a text key they would carry its position (the distance letter -> Space, the keys
            // crossed on the way), so they are withheld (saccade "-", restarts -1) in that case and logged
            // only after another non-text key.
            var lineSaccade = _e1PreviousFireWasText ? KeyboardE1Slip.None : saccadeClass;
            var lineRestarts = _e1PreviousFireWasText ? -1 : _e1Restarts;
            EnsureLayoutLineE1();
            LastKeySeq = E1.RecordKey(new KeyE1(
                timestampUs, row, col, cls, action,
                boxW, boxH, ActiveSubLayoutId, geometry.Edge,
                geometry.X, geometry.Y, geometry.Width, geometry.Height, geometry.SinceMoveMs,
                (int)Math.Round(dx), (int)Math.Round(dy), (int)Math.Round(meanDx), (int)Math.Round(meanDy),
                edgeQuarter, lineRestarts, lineSaccade,
                KeyDwellMsFor(keyId), PenaltyApplied: false,
                CurrentInput.Length > 0, backspaceClass, Paused: _e1PausedExcursions));
            _e1PreviousFireWasText = textKey;

            var corr = new CorrE1(saccadeClass, _e1Restarts, likely, wordStart, noContinuation);
            _e1Restarts = 0;

            TrackSlipE1(cls, backspaceClass, center, boxRect, TextRowBand(row), pitch, corr, LastKeySeq);

            // Hold-on: from the fire, how long does the gaze stay in this key's box (capped)?
            if (LastKeySeq > 0)
            {
                _holdOnActive = true;
                _holdOnSeq = LastKeySeq;
                _holdOnKeyId = keyId;
                _holdOnFireTimestampUs = timestampUs;
                _holdOnLastInsideUs = timestampUs;
            }
        }
        catch (Exception)
        {
            // Logging must never swallow a key press.
            _holdOnActive = false;
        }
    }

    /// <summary>
    /// The slip state machine: letter/digit → in-word Backspace within 3 s → replacement letter/digit
    /// logs ONE relation line (adjacent?, compass point, distance in pitches, ms to the Backspace,
    /// row band of the slipped key among the text rows, and the slipped key's own saccade class,
    /// restarts and likelihood bits). The Backspace that takes the letter back also logs a keyed
    /// <c>corr</c> line with the same arrival facts. An in-word Wort löschen does the same <c>corr</c>
    /// but reports a <c>wordcorr</c> line instead of expecting a replacement: it has no replacement
    /// key, so it logs the gap and how many letters it removed, and arms nothing. Anything else in
    /// between (Space, Shift, a second Backspace, a mode key) drops the candidate. The slipped key is
    /// kept as geometry only.
    /// </summary>
    private void TrackSlipE1(string cls, string backspaceClass, PhysicalPoint centre, PhysicalRect? box,
        string band, double pitch, CorrE1 corr, long seq)
    {
        var now = E1.NowMs;
        if (cls is KeyE1.Letter or KeyE1.Digit)
        {
            if (_slipArmed && _slipCandidate is { } slipped)
            {
                var adjacent = pitch > 0 && slipped.Box is { } slippedBox && box is { } replacementBox
                    && KeyboardE1Slip.Adjacent(slippedBox, replacementBox, pitch);
                E1.RecordSlip(adjacent,
                    adjacent ? KeyboardE1Slip.Direction(slipped.Centre, centre) : KeyboardE1Slip.None,
                    KeyboardE1Slip.DistancePitches(slipped.Centre, centre, pitch),
                    (int)(_slipBackspaceAtMs - slipped.AtMs), slipped.Band, slipped.Corr);
            }

            _slipCandidate = new SlipCandidate(centre, box, band, now, corr);
            _slipArmed = false;
            return;
        }

        if ((cls is KeyE1.Backspace or KeyE1.DeleteWord) && backspaceClass == "word" && !_slipArmed
            && _slipCandidate is { } candidate && now - candidate.AtMs <= KeyboardE1Recorder.SlipWindowMs)
        {
            E1.RecordCorrection(seq, candidate.Corr);
            if (cls == KeyE1.DeleteWord)
            {
                // Wort löschen takes the whole open word back, so there is no replacement key to
                // relate to: report the gap and the size of the deletion (a length, like prefixlen)
                // and clear the candidate. HandleDeleteWord runs after this, so CurrentInput still
                // holds the word and TrimLastWord is exactly its trailing letter/digit run.
                E1.RecordWordCorrection(seq, (int)(now - candidate.AtMs),
                    CurrentInput.Length - TrimLastWord(CurrentInput).Length);
                _slipCandidate = null;
                _slipArmed = false;
                return;
            }
            _slipArmed = true;
            _slipBackspaceAtMs = now;
            return;
        }

        _slipCandidate = null;
        _slipArmed = false;
    }

    private void UpdateHoldOn(Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes, PhysicalPoint gazePoint,
        bool isGazeInsideWindow, long timestampUs, long sinceLastSampleUs)
    {
        bool inside;
        // A silence is not a leave while it is short: a blink must not end a long rest, exactly as
        // the T1 leave latch treats the same silence as no leave. The first sample after a short
        // gap decides by position. A gap longer than HoldOnMaxGapMs ends the rest at the last
        // sample that was inside the box.
        if (!isGazeInsideWindow || sinceLastSampleUs > HoldOnMaxGapMs * MathConstants.MicrosecondsPerMillisecond)
            inside = false;
        else if (keyScreenBoxes is not null && keyScreenBoxes.TryGetValue(_holdOnKeyId, out var box))
            inside = box.Contains(gazePoint);
        else if (keyScreenBoxes is null)
            inside = KeyTargeting.PickKey(gazePoint, keyScreenPositions, null) == _holdOnKeyId;
        else
            inside = false; // the key's box is gone (a rebuild): the hold ended

        if (!inside)
        {
            FinishHoldOn(capped: false);
            return;
        }

        _holdOnLastInsideUs = timestampUs;
        if (timestampUs - _holdOnFireTimestampUs >= HoldOnCapMs * MathConstants.MicrosecondsPerMillisecond)
            FinishHoldOn(capped: true);
    }

    private void FinishHoldOn(bool capped)
    {
        if (!_holdOnActive) return;
        _holdOnActive = false;
        var ms = (int)Math.Min(HoldOnCapMs,
            (_holdOnLastInsideUs - _holdOnFireTimestampUs) / MathConstants.MicrosecondsPerMillisecond);
        E1.RecordHoldOn(_holdOnSeq, ms, capped);
    }

    public void SetLayout(KeyboardLayout layout)
    {
        _layout = layout;
        ActiveSubLayoutId = layout.DefaultSubLayout;

        // M3: a layout switch is an unsupervised swap — clear the D13 fields like
        // ResetInteractionState does. The anchor only ever blocks, but a stale one measured
        // against the OLD layout's grid is meaningless on the new one.
        _lastGazeInsideWindowPoint = null;
        _landingSuppressionPending = false;
        _landingSuppressionStartsOnNextSample = false;
        _landingSuppressionFromShow = false;
        ClearSuppressionAnchor();
        // A rebuild replaces the grid: a fired key id may now name a DIFFERENT key, so the
        // leave-before-re-arm latch cannot survive it (the swap's D13 anchor guards the landing),
        // and neither can a paused dwell (O3t) measured against the old key.
        ClearRearmLatch();
        E1.ClearWordTracking();   // F16: a layout reload drops the open word's in-memory bar words
        ClearPausedDwells();

        // M7 (impl review M2), corrected r2 N1/N4: raised AFTER the assignment above, so a
        // raise landing before it would repaint the OLD grid. On the production reload path
        // this raise alone does NOT hold — KeyboardWindow.LoadLayout follows SetLayout with
        // RebuildKeys(), whose own end-of-rebuild repaint (r2 N1) is what makes a reload
        // with Caps armed land lit; the raise repaints a grid the rebuild then discards. It
        // remains for paths that set a layout WITHOUT a window rebuild. Without either, the
        // stale grid shows the Caps key unlit and the SHIFT-BEARING labels unshifted (QWERTZ
        // ß, AZERTY é è ç à) while the keys type capitals — plain letter labels are already
        // capitals and never go stale.
        OnPropertyChanged(nameof(ActiveModifiers));
    }

    /// <summary>Whether a prediction stack is bound — false while the first build is still in
    /// flight (the window's prediction loading hint condition) and whenever prediction is off.
    /// Deliberately not observable: every caller that moves it (SetOrchestrator via the
    /// coordinator, the swap's bar refresh) re-renders the bar itself.</summary>
    public bool HasOrchestrator => _orchestrator is not null;

    public void SetOrchestrator(PredictionOrchestrator? orchestrator)
    {
        if (ReferenceEquals(_orchestrator, orchestrator))
            return;

        _orchestrator?.Dispose();
        _orchestrator = orchestrator;
    }

    public void ToggleModifier(ModifierKey modifier)
    {
        var wasOn = _activeModifiers.Remove(modifier);
        if (!wasOn)
            _activeModifiers.Add(modifier);
        E1.RecordMode(KeyboardE1Classifier.ModifierKind(modifier), wasOn ? "on" : "off", wasOn ? "off" : "on");
        OnPropertyChanged(nameof(ActiveModifiers));
        OnPropertyChanged(nameof(IsShifted));
    }

    private void ClearOneShotModifiers()
    {
        _activeModifiers.Remove(ModifierKey.Shift);
        _activeModifiers.Remove(ModifierKey.Ctrl);
        _activeModifiers.Remove(ModifierKey.Alt);
        _activeModifiers.Remove(ModifierKey.Win);
        OnPropertyChanged(nameof(ActiveModifiers));
        OnPropertyChanged(nameof(IsShifted));
    }

    /// <summary>D15: entering an auto-return sub-layout clears armed one-shot SYSTEM modifiers.
    /// Accents carries no modifier keys, so an armed modifier would be invisible there — and a
    /// stray Win plus an accent is a system shortcut on the OS layout (Win+é = Win+2 on French
    /// Windows). Shift and Caps Lock survive: accents carry their own capitals (D11).
    /// <para>
    /// Every caller (T6 fixup-09): this file's sub-layout switch (<see cref="SwitchSubLayout"/>,
    /// D15), and the note hand-over's <c>Receive(NoteEditingChangedMessage)</c> (P1 D6, fixup m5 —
    /// it clears one-shot AND latched modifiers so a stuck Ctrl/Alt/Win cannot swallow note keys).
    /// Keep this list in step when a caller appears.
    /// </para></summary>
    private void ClearSystemModifiers()
    {
        _activeModifiers.Remove(ModifierKey.Ctrl);
        _activeModifiers.Remove(ModifierKey.Alt);
        _activeModifiers.Remove(ModifierKey.Win);
        OnPropertyChanged(nameof(ActiveModifiers));
    }

    private bool HasSystemModifiers =>
        _activeModifiers.Contains(ModifierKey.Ctrl)
        || _activeModifiers.Contains(ModifierKey.Alt)
        || _activeModifiers.Contains(ModifierKey.Win);

    private IReadOnlySet<ModifierKey>? ModifiersSnapshot =>
        _activeModifiers.Count > 0 ? new HashSet<ModifierKey>(_activeModifiers) : null;

    public void ActivateKey(string output, string? shiftOutput)
    {
        EndSessionOnSensitivityChange();
        var actualOutput = IsShifted && !string.IsNullOrEmpty(shiftOutput)
            ? shiftOutput
            : output;

        // System modifier combos (Ctrl+C, Alt+F4, etc.) are shortcuts, not text input
        if (!HasSystemModifiers)
        {
            // F16: a letter/digit continues the open word; a hyphen or apostrophe continues one
            // already open ("E-Mail", "geht's"); anything else (other punctuation, a symbol, an
            // emoji) ends the word being typed before it is appended. The word text mirrors what
            // the bar predicts from, so no parallel buffer can say a different word.
            var continuesWord = actualOutput.Length > 0
                && (char.IsLetterOrDigit(actualOutput[0])
                    || (_wordOpen && IsWordInterior(actualOutput[0])));
            // D3: sample the fail-closed predicate BEFORE polling (the busy path applies its verdict inline), then
            // re-ask the field at EVERY text key (off-thread, never waits). A word typed while the predicate held
            // is tainted for good.
            var blockedAtTheKey = LearningBlocked();
            _lastKeyPoll = PollSensitiveAt(continuesWord && !_wordOpen ? "word" : "key");
            _lastKeyPollGeneration = _sensitiveCheck.LastGeneration;
            if (continuesWord && !_wordOpen)
                _wordTainted = blockedAtTheKey;
            else if (blockedAtTheKey)
                _wordTainted = true;
            if (continuesWord)
                _wordText = _wordOpen ? _wordText + actualOutput : actualOutput;
            else
                FinishWordE1();
            CurrentInput += actualOutput;
            _reopenedUnmodified = false;
            _wordOpen = continuesWord;
        }
        else if (!IsCopyChord(_activeModifiers, actualOutput))
        {
            // An armed Ctrl+V pastes, Ctrl+Z undoes, Win+<key> does anything: the mirror no longer
            // describes the text under the caret.
            EndEditingSession();
        }
        if (!HasSystemModifiers)
        {
            _lastHandlerWasTextKey = true;
            _lastTextKeyOutput = actualOutput;
        }
        Messenger.Send(new KeyActivatedMessage(actualOutput, ModifiersSnapshot));
        ClearOneShotModifiers();
        AutoReturnIfNeeded();
    }

    /// <summary>
    /// Backspace deletes exactly one visible character in the app, always, so the mirror trims one
    /// grapheme to match. When the word under the caret is gone (CurrentInput empty) the press eats
    /// the committed text before it, and once that leaves a letter or digit at the end, the whole
    /// trailing run moves back into <see cref="CurrentInput"/>: the previous word is open for editing
    /// again, the bar follows it, and a pick replaces it in place. The keystroke is always sent PLAIN
    /// — an armed Ctrl would turn it into a word deletion and an armed Alt into Undo, neither of which
    /// the mirror could follow.
    ///
    /// <para>
    /// A press into a word that is already OPEN edits it in place and never re-splits the mirror:
    /// the open word is whatever the user typed since the last separator ("don'r", "E-Maik"), and
    /// re-splitting at the trailing letter/digit run would commit "don'" and learn "t" on Space.
    /// Only the re-open — the press that finds nothing open — moves a run of committed text back.
    /// </para>
    /// </summary>
    public void HandleBackspace()
    {
        EndSessionOnSensitivityChange();
        if (CurrentInput.Length > 0)
        {
            CurrentInput = TrimLastGrapheme(CurrentInput);
            _reopenedUnmodified = false;
            // F16: the word that remains is whatever CurrentInput now ends with — a press that
            // takes away a boundary comma re-opens the word before it, as the bar sees it.
            SyncOpenWordFromCurrentInput();
        }
        else
        {
            ApplyDeletion(TrimLastGrapheme);
        }
        Messenger.Send(new KeyActivatedMessage("\b"));
        ClearOneShotModifiers();
    }

    /// <summary>
    /// Ctrl+Backspace word deletion, mirroring <see cref="HandleBackspace"/>: the keystroke goes
    /// to the focused app while the mirror loses the same word, so the prediction context keeps
    /// tracking what the target app now shows. The word is gone (the gesture stays destructive:
    /// Backspace re-opens, this deletes). Sent as exactly Ctrl+Backspace whatever else is armed.
    ///
    /// <para>
    /// Like Backspace, an already OPEN word that still holds a letter or digit is edited in place:
    /// the committed text always ends in a separator, so the app's Ctrl+Backspace stops inside the
    /// open token ("E-Maik" loses "Maik", "don'r" loses "r") and the token stays open — re-splitting
    /// would commit "E-" and learn "Mail" alone. Only an open token with NO letter or digit (",", "?")
    /// lets the deletion reach the committed text, so only that case needs the whole mirror.
    /// </para>
    /// </summary>
    public void HandleDeleteWord()
    {
        EndSessionOnSensitivityChange();
        if (CurrentInput.Any(char.IsLetterOrDigit))
        {
            CurrentInput = TrimLastWord(CurrentInput);
            _reopenedUnmodified = false;
            // F16: Wort löschen takes the trailing letter/digit run; a fragment before it ("E-")
            // stays the open token, so the word is re-read from the mirror like any deletion.
            SyncOpenWordFromCurrentInput();
        }
        else
        {
            ApplyDeletion(TrimLastWord);
        }
        Messenger.Send(new KeyActivatedMessage("\b", new HashSet<ModifierKey> { ModifierKey.Ctrl }));
        ClearOneShotModifiers();
    }

    /// <summary>
    /// Applies one deletion to the WHOLE mirror and restores its invariants: <see cref="CurrentInput"/>
    /// is the trailing letter/digit run of the mirror, <c>_recentText</c> is everything before it, and
    /// <c>_previousWord</c> is the last word before that (or null). Used by the re-open (Backspace with
    /// nothing open) and by Word-Backspace, which deletes across the word boundary whatever is open.
    /// </summary>
    private void ApplyDeletion(Func<string, string> trim)
    {
        // Never re-open committed text in a password field: a password-to-password move shows no
        // change of sensitivity, so what the previous password left in the mirror must not come back.
        if (SensitiveNow())
        {
            EndEditingSession();
            return;
        }

        var hadOpenWord = CurrentInput.Length > 0;
        var mirror = trim(_recentText + CurrentInput);

        var split = TrailingWordStart(mirror);
        _recentText = mirror[..split];
        CurrentInput = mirror[split..];
        _previousWord = ComputePreviousWord(_recentText);

        // A word that was re-opened (nothing was open before this press) is untouched until the user
        // edits it; any press that reaches into an already open word is an edit.
        _reopenedUnmodified = !hadOpenWord && CurrentInput.Length > 0;

        // F16: the re-opened run is the open word, so the bar's renders are stamped with its length
        // and a later Space/pick reports the whole word, not just what was typed after the re-open.
        SyncOpenWordFromCurrentInput();
    }

    /// <summary>
    /// F16: finishes the open word for E1 and drops its bar words. A typed word ends with Space,
    /// Enter or punctuation (<paramref name="pick"/> false); a pick ends it with the picked
    /// suggestion. The final word is <see cref="CurrentInput"/>'s open token with leading and
    /// trailing non-letters trimmed ("Hallo," → "Hallo", "E-" → "E"), because that token is what
    /// the bar predicts from; it is compared against the bar's rendered words in memory and never
    /// logged. A word that was REMOVED before it ended never reaches here — the ⌫/Wort löschen
    /// paths re-read the word from the mirror instead, so a fully removed one writes no line.
    /// </summary>
    private void FinishWordE1(bool pick = false, string? pickedWord = null, int typedPrefix = 0)
    {
        if (!pick && !_wordOpen)
        {
            E1.ClearWordTracking();
            return;
        }
        // D3: the learn calls that follow see the taint of the word that just ended; the commit poll below is for
        // the NEXT word and can never vouch for this one.
        _commitTainted = _wordTainted;
        _wordTainted = false;
        // A key poll still in flight already describes the field, and a second read would only turn into busy.
        if (_lastKeyPoll.IsCompleted)
            _ = PollSensitiveAt("commit");
        var finalWord = pick ? pickedWord : TrimWordBoundaries(_wordText);
        _wordOpen = false;
        _wordText = "";
        if (finalWord is null)
        {
            E1.ClearWordTracking();
            return;
        }
        // A pick has no key of its own: its wordend line is joined to the adjacent pick line.
        E1.RecordWordEnd(pick ? 0 : LastKeySeq, pick, finalWord, typedPrefix);
    }

    /// <summary>
    /// F16: re-reads the open word from <see cref="CurrentInput"/> after a deletion rewrote it —
    /// the Backspace re-open, an in-place Backspace (which may take a boundary comma away), and
    /// Wort löschen. The word is the trailing token of the mirror: letters, digits and word-inner
    /// hyphens/apostrophes after the last other character ("E-Mail", "geht's", "don'r"), with a
    /// leading non-letter dropped. It is open only while a letter or digit remains; a word that is
    /// gone keeps nothing and writes nothing.
    /// </summary>
    private void SyncOpenWordFromCurrentInput()
    {
        var start = CurrentInput.Length;
        while (start > 0 && IsWordTextChar(CurrentInput[start - 1])) start--;
        while (start < CurrentInput.Length && !char.IsLetterOrDigit(CurrentInput[start])) start++;

        _wordText = CurrentInput[start..];
        _wordOpen = _wordText.Length > 0;
        if (!_wordOpen) E1.ClearWordTracking();
    }

    /// <summary>
    /// F16: a character that belongs to a word beside the letters and digits. A hyphen or
    /// apostrophe typed while a word is open stays inside it ("E-Mail", "geht's"); typed at a
    /// boundary it starts nothing.
    /// </summary>
    private static bool IsWordInterior(char ch) => ch is '-' or '\'' or '’';

    /// <summary>The F16 word-character test: letters, digits and a word-inner hyphen/apostrophe.</summary>
    private static bool IsWordTextChar(char ch) => char.IsLetterOrDigit(ch) || IsWordInterior(ch);

    /// <summary>
    /// The mirror stops being believed: Enter, hide, and every key that moves the caret, changes the
    /// focus or edits the text without the mirror seeing it. Nothing is learned from the cleared text.
    /// </summary>
    private void EndEditingSession()
    {
        CurrentInput = "";
        _previousWord = null;
        _recentText = "";
        _reopenedUnmodified = false;
        _wordOpen = false;
        _wordText = "";
        _wordTainted = false;
        _lastHandlerWasTextKey = false;   // D3: the key typed before a session end belongs to the old session
        _lastTextKeyOutput = "";
        E1.ClearWordTracking();   // F16: the open word is abandoned, never finished
        E1.ClearTaint();   // E1 only: the mirror no longer holds anything a password could have left
    }

    private static bool IsCopyChord(IReadOnlySet<ModifierKey> modifiers, string key) =>
        key.Equals("c", StringComparison.OrdinalIgnoreCase)
        && modifiers.Contains(ModifierKey.Ctrl)
        && !modifiers.Contains(ModifierKey.Alt)
        && !modifiers.Contains(ModifierKey.Win)
        && !modifiers.Contains(ModifierKey.Shift);

    /// <summary>
    /// The "Add Word" layout key (Fn clipboard row): teaches the predictor the word currently
    /// being typed, on demand. Space-commit learning stays the silent default; this is the
    /// explicit path for a word the user WANTS predicted before it has ever been committed —
    /// the newly learned word surfaces in the bar on the caller's refresh. A local teach action,
    /// not a typing action: no keystroke to the OS, the input keeps its word, and the next-word
    /// context does not advance (committing is Space's job). Empty input is a no-op.
    /// </summary>
    public void HandleAddWord()
    {
        EndSessionOnSensitivityChange();
        if (CurrentInput.Length == 0) return;
        // Add Word learns the same form Space would: the owner vetoed a deliberate period.
        LearnCommittedWord(CurrentInput);
    }

    /// <summary>
    /// Cuts the final word and the separators after it ("thank you " → "thank "). A word is a
    /// run of letters or digits, because mainstream apps' Ctrl+Backspace stops at hyphens and
    /// other punctuation ("well-known " loses "known", keeps "well-") — the bookkeeping must
    /// agree with the keystroke the target app just received.
    /// </summary>
    private static string TrimLastWord(string text)
    {
        var end = text.Length;
        while (end > 0 && !char.IsLetterOrDigit(text[end - 1])) end--;
        var start = end;
        while (start > 0 && char.IsLetterOrDigit(text[start - 1])) start--;
        return text[..start];
    }

    /// <summary>
    /// Every Enter ends the editing session, modified or not: Ctrl+Enter sends the message in Teams
    /// and Outlook, Alt+Enter opens properties — either way the text under the caret is no longer the
    /// text the mirror describes, and a later pick would delete whatever the app shows now.
    /// </summary>
    public void HandleEnter()
    {
        EndSessionOnSensitivityChange();
        FinishWordE1();          // F16: Enter commits the open word
        EndEditingSession();
        Messenger.Send(new KeyActivatedMessage("\n", ModifiersSnapshot));
        ClearOneShotModifiers();
    }

    public void HandleSpace()
    {
        EndSessionOnSensitivityChange();
        if (!HasSystemModifiers)
        {
            FinishWordE1();   // F16: the Space commits the open word
            if (CurrentInput.Length > 0)
            {
                // Re-committing a re-opened word the user never touched is not new evidence: no
                // frequency bump and no pair. An edited word learns its final form and the pair
                // with the previous word as it is NOW (recomputed on every deletion).
                if (!_reopenedUnmodified)
                {
                    // Learn the word the way the pair keys store it: trailing/leading punctuation is
                    // not part of the word ("Schöneck," is learned as "Schöneck"); the pair stays raw.
                    LearnCommittedWord(CurrentInput);
                    LearnPair(_previousWord, CurrentInput);
                }
                _previousWord = CurrentInput;
                AppendRecentText(CurrentInput);
            }
            else
            {
                // The app still receives the space, so the mirror must hold it too — a double space
                // would otherwise leave the mirror one character short, and a re-opened word's pick
                // would then delete the space instead of the word's last letter.
                AppendRecent(" ");
            }
            CurrentInput = "";
            _reopenedUnmodified = false;
        }
        else
        {
            // Ctrl/Alt/Win+Space is no space (Alt+Space opens the window menu, Win+Space switches the
            // input language, Ctrl+Space toggles an IME): the app is somewhere the mirror cannot see.
            EndEditingSession();
        }
        Messenger.Send(new KeyActivatedMessage(" ", ModifiersSnapshot));
        ClearOneShotModifiers();
    }

    /// <summary>
    /// Learns the pair (previous word -> first committed word) from what the user typed. Skipped
    /// when the previous word is missing or ends a sentence, or when either side is empty after
    /// trimming punctuation. The previous word is recomputed from the surviving text on every
    /// deletion, so it is never a word the user has deleted. The prediction context itself is
    /// deliberately untouched.
    /// </summary>
    private void LearnPair(string? previousWord, string word)
    {
        if (!LearningAllowed()) return;   // never learn from a password field, an unknown poll or an unvouched word
        if (previousWord is null || BigramModel.NormalizeWord(previousWord) is null) return;
        if (BigramModel.NormalizeWord(word) is null) return;
        if (EndsWithSentencePunctuation(previousWord)) return;

        _orchestrator?.LearnPair(previousWord, word);
    }

    /// <summary>
    /// True when the word ends a sentence, even behind closing quotes or brackets ("Ende.\"",
    /// "Ende.)", "Ende.»"). Only the trailing closers are skipped; their presence alone does not
    /// end a sentence ("Hallo" and James' still learn their pairs).
    /// </summary>
    private static bool EndsWithSentencePunctuation(string word)
    {
        var end = word.Length;
        while (end > 0 && word[end - 1] is '"' or '\'' or '“' or '”' or '‘' or '’'
                   or '«' or '»' or '‹' or '›' or ')' or ']' or '}')
            end--;

        return end > 0 && word[end - 1] is '.' or '!' or '?' or '…';
    }

    /// <summary>
    /// Boundary/display trim - NOT the learn trim. Learn paths pass the RAW token to
    /// <see cref="LearnCommittedWord"/> / <see cref="LearnCommittedSequence"/>, because the
    /// abbreviation rules need the period that this trim removes. Strips leading/trailing
    /// punctuation, keeping the typed case and inner apostrophes/hyphens - the same boundary rule
    /// <see cref="BigramModel.NormalizeWord"/> applies to pair keys. Returns null when nothing
    /// word-like remains.
    /// </summary>
    private static string? TrimWordBoundaries(string? word)
    {
        if (string.IsNullOrWhiteSpace(word)) return null;

        var (start, end) = WordSpan(word);
        return end <= start ? null : word[start..end];
    }

    /// <summary>The raw token's word-like span: first/last letter-or-digit indexes.</summary>
    private static (int Start, int End) WordSpan(string word)
    {
        var start = 0;
        while (start < word.Length && !char.IsLetterOrDigit(word[start])) start++;
        var end = word.Length;
        while (end > start && !char.IsLetterOrDigit(word[end - 1])) end--;
        return (start, end);
    }

    /// <summary>
    /// The single learn path for one committed word (Space, a selection, Add Word). Applies the
    /// shared trim and learns the result; returns the learned form, or null when the raw token
    /// does not qualify. Pair learning stays on the RAW word - only the dictionary entry is trimmed.
    /// </summary>
    private string? LearnCommittedWord(string rawWord)
    {
        if (!LearningAllowed()) return null;   // never learn from a password field, an unknown poll or an unvouched word
        if (TrimLearnedWord(rawWord) is not { } word) return null;
        _orchestrator?.LearnWord(word);
        return word;
    }

    /// <summary>
    /// The sequence counterpart of <see cref="LearnCommittedWord"/> (multi-word selections):
    /// applies the shared trim to every token and learns the qualifying ones in one sequence.
    /// </summary>
    private void LearnCommittedSequence(IReadOnlyList<string> rawWords)
    {
        if (!LearningAllowed()) return;   // never learn from a password field, an unknown poll or an unvouched word
        var learnedWords = new List<string>(rawWords.Count);
        foreach (var rawWord in rawWords)
            if (TrimLearnedWord(rawWord) is { } word)
                learnedWords.Add(word);

        if (learnedWords.Count > 0)
            _orchestrator?.LearnSequence(learnedWords.ToArray());
    }

    /// <summary>
    /// The learned form of a word, beyond the boundary trim. The final period is kept only when
    /// the character right after the trimmed span is a period AND one of these holds:
    /// <list type="bullet">
    /// <item>an inner-dot abbreviation: every dot-separated segment is 1-2 letters ("z.B.",
    /// "d.h.", "u.a.") - so a dotted address/version/domain keeps no sentence period;</item>
    /// <item>trimmed + "." is in the language's abbreviation list ("usw.", "bzw."), matched
    /// case-insensitively.</item>
    /// </list>
    /// A token that trims down to one character is not learned at all ("C#" must not become a
    /// junk word "c"), and a period is never invented where the raw token had none.
    /// </summary>
    private string? TrimLearnedWord(string rawWord)
    {
        var (start, end) = WordSpan(rawWord);
        if (end <= start) return null;

        var trimmed = rawWord[start..end];
        if (trimmed.Length == 1) return null;

        var endsWithPeriod = end < rawWord.Length && rawWord[end] == '.';
        if (endsWithPeriod
            && (IsInnerDotAbbreviation(trimmed)
                || IsAbbreviation(trimmed + ".")))
        {
            return trimmed + ".";
        }

        return trimmed;
    }

    /// <summary>
    /// Every dot-separated segment is 1-2 letters ("z.B", "d.h", "u.a", "z.T", "u.U") - the only
    /// inner-dot shape that is an abbreviation rather than an address, version or filename.
    /// </summary>
    private static bool IsInnerDotAbbreviation(string trimmed)
    {
        if (!trimmed.Contains('.')) return false;

        var segmentLength = 0;
        foreach (var ch in trimmed)
        {
            if (ch == '.')
            {
                if (segmentLength is < 1 or > 2) return false;
                segmentLength = 0;
                continue;
            }

            if (!char.IsLetter(ch)) return false;
            segmentLength++;
        }

        return segmentLength is >= 1 and <= 2;
    }

    /// <summary>
    /// Case-insensitive membership in the language's abbreviation set. The set is an
    /// OrdinalIgnoreCase <see cref="HashSet{T}"/> (FileDictionaryProvider), so Contains is the
    /// same comparison the predictor uses for sentence-start capitalisation.
    /// </summary>
    private bool IsAbbreviation(string candidate)
        => _orchestrator?.WordPredictor.Abbreviations.Contains(candidate) ?? false;

    /// <summary>Tab moves the focus (or inserts a tab): the mirror no longer describes the caret.</summary>
    public void HandleTab()
    {
        EndSessionOnSensitivityChange();
        EndEditingSession();
        Messenger.Send(new KeyActivatedMessage("\t", ModifiersSnapshot));
        ClearOneShotModifiers();
    }

    public void SwitchSubLayout(string subLayoutId)
    {
        if (_layout == null || !_layout.SubLayouts.ContainsKey(subLayoutId)) return;
        if (ActiveSubLayoutId == subLayoutId) return;
        var fromSubLayout = ActiveSubLayoutId;

        // D13: arm the suppression BEFORE the swap — and the "before" is load-bearing:
        // _lastKeyScreenPositions IS the window's live _keyScreenPositions dictionary
        // (declared in KeyboardWindow, handed to ProcessKeyGaze by UpdateGaze — an alias,
        // not a snapshot), and the `ActiveSubLayoutId = subLayoutId;` assignment below runs
        // RebuildKeys → ClearKeyState SYNCHRONOUSLY (the ActiveSubLayoutId property-changed
        // case in OnViewModelPropertyChanged), which EMPTIES that dictionary. Computing the
        // anchor/radius after the assignment would read a cleared dict (positions.Count < 2),
        // null the anchor and silently disarm D13 in the real app while every VM test stays
        // green (VM tests pass a static dict nothing clears) — the ordering pinned by the
        // real-window resting-gaze probe in KeyboardGateProbeTests (impl-review I1).
        // Anchor only when the gaze was actually on the key area; a prediction pick
        // happens with the gaze on the bar and its auto-return swap must suppress nothing
        // (plan review H3). Radius = half the distance to the second-nearest old centre
        // (≈ half a key width; a resting-on-centre gaze yields d1≈0, d2≈pitch). Fewer than
        // two positioned old centres means no suppression — otherwise d2 stays
        // double.MaxValue and the radius becomes effectively infinite (plan-r2).
        ArmDwellSuppression();

        ActiveSubLayoutId = subLayoutId;
        if (!_inAutoReturn)
            E1.RecordMode("sublayout", fromSubLayout, subLayoutId);

        // D15 … and M7: RebuildKeys (synchronous, on the assignment above) draws static
        // labels and — since impl-review r2 N1 — repaints modifier state itself at its end,
        // so this raise is REDUNDANT on every rebuild path and kept as backup for any future
        // rebuild path that forgets to (defense in depth, mirroring the notes on the
        // ResetInteractionState/SetLayout raises). It must still run AFTER the swap so any
        // repaint it causes lands on the NEW grid (plan review H1).
        if (_layout.SubLayouts[subLayoutId].AutoReturn)
            ClearSystemModifiers();
        OnPropertyChanged(nameof(ActiveModifiers));
    }

    /// <summary>
    /// Arms the D13 spatial suppression at the gaze's last in-grid position: while the gaze stays
    /// within about half a key of it, nothing dwells. Used by a sub-layout swap (manual or
    /// auto-return), which must re-anchor against the OLD grid; a window move uses the
    /// non-destructive <see cref="ArmDwellSuppressionForMove"/>.
    ///
    /// <para>
    /// The anchor is only set when the last gaze sample was on the key area (a prediction pick
    /// happens on the bar and must suppress nothing — plan review H3). The radius is half the
    /// distance to the second-nearest centre of the OLD grid (≈ half a key width; a
    /// resting-on-centre gaze yields d1≈0, d2≈pitch). Fewer than two positioned centres means
    /// no suppression — otherwise d2 stays double.MaxValue and the radius becomes effectively
    /// infinite (plan-r2).
    /// </para>
    /// </summary>
    public void ArmDwellSuppression() => ArmDwellSuppressionCore(clearWhenUnavailable: true);

    /// <summary>
    /// The arm for a WINDOW move (R2-1). It is deliberately NON-destructive: the move that
    /// follows a sub-layout swap runs during RebuildKeys, after ClearKeyState has emptied the
    /// key-position dictionary but while the swap's anchor is live. Re-arming there would take
    /// the "no centres" path and NULL the swap's anchor, letting a resting gaze type the key
    /// that landed under it (measured: qwertz letters→Fn types space). So: a live anchor is
    /// kept; a fresh one is computed only when none is live and the old centres are known; and
    /// an unavailable computation leaves the anchor alone instead of clearing it.
    /// </summary>
    public void ArmDwellSuppressionForMove() => ArmDwellSuppressionCore(clearWhenUnavailable: false);

    /// <summary>
    /// Arms a ONE-SHOT landing anchor for the first sample that reaches the key area after a
    /// gaze-off un-yield (review 01 F1b), but only within
    /// <see cref="LandingGuardWindowUs"/> of the move (fixup 02 R1). The un-yield legitimately
    /// moves the window while the gaze is away, so <see cref="ArmDwellSuppressionForMove"/> cannot
    /// help: the gate required 300 ms outside the window, and <c>ProcessKeyGaze</c> nulls its
    /// in-key point on every outside sample. When the gaze then RETURNS quickly, it lands on a
    /// grid that may have shifted by a toolbar extent, so that first landing point is the anchor,
    /// with the same half-key radius as a swap, measured against the CURRENT (post-move) centres.
    /// Consumed by that one sample; a gaze that keeps resting is suppressed until it travels about
    /// half a key, exactly like a swap. A first landing later than the window is NOT guarded: the
    /// gaze has seen the moved grid and a dead key would be unexplained.
    /// </summary>
    /// <param name="moveTimestampUs">The gaze sample's timestamp that performed the move.</param>
    public void ArmLandingSuppressionAfterUnYield(long moveTimestampUs)
    {
        _landingSuppressionPending = true;
        _landingSuppressionDeadlineUs = moveTimestampUs + LandingGuardWindowUs;
        _landingSuppressionStartsOnNextSample = false;
        _landingSuppressionFromShow = false;
    }

    /// <summary>
    /// Arms the SAME one-shot landing guard for a SHOW: a gaze already resting where the keyboard
    /// appears must not type the key that materializes under it (two of eight ring-opened shows
    /// typed a letter 432–453 ms after the keyboard appeared).
    ///
    /// <para>
    /// A show has no gaze sample to date its window from — the keyboard appears between samples —
    /// so the window starts at the FIRST sample after the show. It is deliberately short
    /// (<see cref="ShowLandingReactionWindowUs"/>, not the un-yield's one second): only a gaze
    /// that was ALREADY on the key area, or arrives before a visually guided saccade could start,
    /// is the defect. A deliberate look at a key 500–850 ms later must type — the review measured
    /// that those landings were being swallowed and the key then stayed dead until an in-grid
    /// move. A show anchor is additionally released by <see cref="RearmLeaveUs"/> of continuous
    /// off-key-area gaze, so looking away and back types even while it is live. Called only for a
    /// real hidden→visible transition: a repeated show request while the keyboard is up must not
    /// re-arm a dead key under a dwell in progress.
    /// </para>
    /// </summary>
    public void ArmLandingSuppressionAfterShow()
    {
        _landingSuppressionPending = true;
        _landingSuppressionStartsOnNextSample = true;
        _landingSuppressionFromShow = true;
    }

    /// <summary>
    /// "One look, one key": whether <paramref name="keyId"/> is the key that just fired and still
    /// owes a leave, so it may not start a new NORMAL dwell. Null (no key under the gaze) and every
    /// other key are never latched. A repeatable key is handled by the second-dwell path
    /// instead, so in practice this guards the page switches and the close/move buttons. Cleared by
    /// the hide reset, a layout replacement, a grid rebuild (sub-layout swap or emoji change), a
    /// suggestion pick, and by the leave itself.
    /// </summary>
    internal bool RearmNeedsLeave(string? keyId) =>
        keyId is not null && string.Equals(keyId, _rearmLatchedKeyId, StringComparison.Ordinal);

    /// <summary>Latches the key that just fired (normal or second-dwell) and resets its clocks.</summary>
    private void LatchFiredKey(string keyId)
    {
        _rearmLatchedKeyId = keyId;
        _rearmLeaveStartedUs = null;
        _rearmLatchedKeyIsRepeatable = IsRepeatableKey(keyId);
        ResetRepeatDwell();
    }

    private void ClearRearmLatch()
    {
        _rearmLatchedKeyId = null;
        _rearmLeaveStartedUs = null;
        _rearmLatchedKeyIsRepeatable = false;
        ResetRepeatDwell();
    }

    private void ResetRepeatDwell()
    {
        _repeatDwellUs = 0;
        _repeatLastOnKeyUs = 0;
        _repeatOnKey = false;
        _repeatExcursionStartedUs = null;
    }

    /// <summary>
    /// Whether a latched key may second-dwell (F4, widened by F8). Every key can, except the ones
    /// whose action switches the page or closes/moves the keyboard — see
    /// <see cref="KeyboardLongLook.IsRepeatableAction"/> for the rule and why. A non-repeatable key
    /// keeps the plain leave-only re-arm rule.
    ///
    /// <para>
    /// Text mode resolves the key in the active sub-layout and classifies its
    /// <see cref="KeyDefinition.SpecialAction"/>; a plain key needs Output to do anything. In emoji
    /// mode the layout does not describe the grid, so the surface's own id convention is used: the
    /// special buttons mint <c>special_&lt;action&gt;</c> (classified by that action), and
    /// <c>emoji_N</c>/<c>skin_N</c> cells and swatches are ordinary effect keys.
    /// </para>
    /// </summary>
    private bool IsRepeatableKey(string? keyId)
    {
        if (keyId is null) return false;

        if (IsEmojiMode)
        {
            return !keyId.StartsWith("special_", StringComparison.Ordinal)
                || KeyboardLongLook.IsRepeatableAction(keyId["special_".Length..]);
        }

        if (!TryResolveKey(keyId, out var definition, out _, out _) || definition is null) return false;
        if (string.IsNullOrEmpty(definition.SpecialAction))
            return !string.IsNullOrEmpty(definition.Output);
        return KeyboardLongLook.IsRepeatableAction(definition.SpecialAction);
    }

    /// <summary>
    /// Whether the gaze is still on the keyboard for the re-arm latch: inside the union of the key
    /// boxes grown by ONE key pitch on every side. The pitch is the median nearest-centre distance
    /// (218 px on the KB7 geometry). The margin closes the edge-key hole: a 64–86 px wobble past the
    /// top row lands on the prediction bar, outside the key AREA, and would otherwise clear the
    /// latch after 120 ms; one pitch is far enough out that a real look 1.5 pitches away still
    /// re-arms. Uses the boxes/centres the VM already receives; no window rect is added.
    /// </summary>
    private static bool IsGazeInsideKeyboardReach(PhysicalPoint gaze,
        Dictionary<string, PhysicalPoint> centres, IReadOnlyDictionary<string, PhysicalRect>? boxes,
        bool isGazeInsideWindow)
    {
        if (isGazeInsideWindow) return true;
        if (boxes is not { Count: > 0 } || centres.Count < 2) return false;

        var points = centres.Values.ToArray();
        var nearest = new List<double>(points.Length);
        for (var i = 0; i < points.Length; i++)
        {
            var best = double.MaxValue;
            for (var j = 0; j < points.Length; j++)
            {
                if (i == j) continue;
                var distance = points[i].DistanceSquaredTo(points[j]);
                if (distance < best) best = distance;
            }
            if (best < double.MaxValue) nearest.Add(Math.Sqrt(best));
        }
        if (nearest.Count == 0) return false;
        nearest.Sort();
        var pitch = nearest[nearest.Count / 2];
        if (pitch <= 0) return false;

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var box in boxes.Values)
        {
            minX = Math.Min(minX, box.X);
            minY = Math.Min(minY, box.Y);
            maxX = Math.Max(maxX, box.X + box.Width);
            maxY = Math.Max(maxY, box.Y + box.Height);
        }
        return gaze.X >= minX - pitch && gaze.X <= maxX + pitch
            && gaze.Y >= minY - pitch && gaze.Y <= maxY + pitch;
    }

    /// <summary>
    /// One sample of the fired key's leave clock. A sample anywhere ON the keyboard reach — the key
    /// area grown by one key pitch — resets the run; a gaze on another key is still on the keyboard,
    /// and that key re-arms the latch by its own fire replacing it. A stream pause longer than
    /// <see cref="MaxContinuousSampleGapUs"/> resets the run and does not complete a leave (a blink
    /// or a tracker dropout is not evidence that the gaze moved). Once the gaze has been
    /// continuously off the reach for <see cref="RearmLeaveUs"/>, the latch clears and the key
    /// is eligible again.
    /// </summary>
    private void AdvanceRearmLatch(bool isGazeInsideWindow, long timestampUs, long sinceLastSampleUs)
    {
        if (_rearmLatchedKeyId is null) return;

        if (sinceLastSampleUs > MaxContinuousSampleGapUs || isGazeInsideWindow)
        {
            _rearmLeaveStartedUs = null;
            return;
        }

        if (_rearmLeaveStartedUs is not { } startedUs)
        {
            _rearmLeaveStartedUs = timestampUs;
            return;
        }

        if (timestampUs - startedUs >= RearmLeaveUs)
            ClearRearmLatch();
    }

    /// <summary>
    /// One sample of the latched repeatable key's second-dwell clock. Returns true when the repeat fires.
    /// The clock starts after the post-fire cooldown and counts ONLY on-key time: an off-key
    /// excursion of at most <see cref="KeyboardLongLook.RepeatExcursionToleranceUs"/> pauses it, a
    /// longer one resets it, and a sample gap longer than <see cref="MaxContinuousSampleGapUs"/>
    /// resets it. A null <paramref name="pickedKeyId"/> is an off-key sample (the gaze left the key
    /// or the keyboard).
    /// </summary>
    private bool AdvanceRepeatDwell(string? pickedKeyId, long timestampUs, long sinceLastSampleUs)
    {
        if (_rearmLatchedKeyId is null || !_rearmLatchedKeyIsRepeatable) return false;

        if (sinceLastSampleUs > MaxContinuousSampleGapUs)
            ResetRepeatDwell();

        // The cooldown is not dwell time: it neither credits nor starts the second-dwell clock.
        if (timestampUs < _keyCooldownEndTimestamp) return false;

        if (string.Equals(pickedKeyId, _rearmLatchedKeyId, StringComparison.Ordinal))
        {
            if (!_repeatOnKey)
            {
                if (_repeatExcursionStartedUs is { } start
                    && timestampUs - start > KeyboardLongLook.RepeatExcursionToleranceUs)
                    _repeatDwellUs = 0;
                _repeatOnKey = true;
                _repeatExcursionStartedUs = null;
                _repeatLastOnKeyUs = timestampUs;
            }
            else
            {
                _repeatDwellUs += timestampUs - _repeatLastOnKeyUs;
                _repeatLastOnKeyUs = timestampUs;
            }
            return _repeatDwellUs >= KeyboardLongLook.RepeatDwellUs;
        }

        if (_repeatOnKey)
        {
            _repeatOnKey = false;
            _repeatExcursionStartedUs = timestampUs;
        }
        else if (_repeatExcursionStartedUs is { } start
                 && timestampUs - start > KeyboardLongLook.RepeatExcursionToleranceUs)
        {
            _repeatDwellUs = 0;
            _repeatExcursionStartedUs = null;
        }
        return false;
    }

    /// <summary>
    /// Shows the second-dwell progress on the latched key through the SAME
    /// <see cref="NearestKeyId"/>/<see cref="NearestKeyProgress"/> pair every dwell uses, so the
    /// key's outline fills over <see cref="KeyboardLongLook.RepeatDwellUs"/> rather than the normal dwell. E1 sees
    /// a normal candidate transition: the key left behind is suspended (O3t: paused like any other
    /// excursion; an app-escaping one still resets with its abandon); a repeat FIRE is an ordinary
    /// `key` line.
    /// </summary>
    private void ShowRepeatDwell(Dictionary<string, PhysicalPoint> keyScreenPositions,
        IReadOnlyDictionary<string, PhysicalRect>? keyScreenBoxes, PhysicalPoint gazePoint,
        string keyId, long timestampUs)
    {
        if (!string.Equals(NearestKeyId, keyId, StringComparison.Ordinal))
        {
            // O3t (fixup-01, finding 3): the key left behind pauses like any other excursion — an
            // app-escaping one still resets at once. A glance back onto the latched key is the
            // commonest wobble while typing, and restarting the next key's dwell there would spend
            // the pause's gain exactly where the owner types. The latched key's own second-dwell
            // clock is untouched: it runs in AdvanceRepeatDwell with its own 400 ms tolerance and
            // 1000 ms, and a short glance here never fires the latched key again.
            SuspendCandidate(keyScreenPositions, keyScreenBoxes, gazePoint, timestampUs,
                AbandonReason.NearestChanged);
            NearestKeyId = keyId;
            _nearestKeyIsRepeatDwell = true;
            // This candidate is silent in E1/sink while it lives (review 01 F1); the stamp only
            // keeps the ordinary candidate bookkeeping consistent. A repeat dwell counts its own
            // excursion tolerance, so the main dwell's forgiven-pause count does not carry into it.
            _e1PausedExcursions = 0;
            _nearestKeyEnteredTimestamp = timestampUs;
            _lastOnKeyTimestampUs = timestampUs;
            _e1DwellStartPoint = gazePoint;
            StartDwellOffsets(keyScreenPositions, gazePoint, keyId);
        }
        else
        {
            AddDwellOffset(keyScreenPositions, gazePoint, keyId);
            _lastOnKeyTimestampUs = timestampUs;
        }
        NearestKeyProgress = Math.Min(1.0, _repeatDwellUs / (double)KeyboardLongLook.RepeatDwellUs);
    }


    private void ArmDwellSuppressionCore(bool clearWhenUnavailable)
    {
        // A live swap/yield arm wins; the rebuild's move must not disturb it. "Live" means the gaze is
        // still inside the anchor's radius: the anchor is only cleared by an in-grid sample outside it, and
        // the key cooldown and an off-grid gaze skip that check, so an anchor can outlive the gaze that
        // made it. Keeping such a STALE anchor would leave the new resting point without any.
        if (!clearWhenUnavailable
            && _swapSuppressedAnchor is { } live
            && (_lastGazeInsideWindowPoint is not { } gaze
                || gaze.DistanceSquaredTo(live) <= _swapSuppressedClearRadiusSquared))
            return;

        if (_lastGazeInsideWindowPoint is { } anchor
            && _lastKeyScreenPositions is { } positions
            && positions.Count >= 2)
        {
            ArmSuppressionAt(anchor, positions);
            return;
        }

        if (clearWhenUnavailable)
            ClearSuppressionAnchor();
    }

    /// <summary>
    /// Clears the live D13/landing anchor and the show-only state attached to it. Every path that
    /// drops an anchor must come through here, or a stale "armed by a show" flag would let the
    /// off-key release clear a later swap anchor prematurely.
    /// </summary>
    private void ClearSuppressionAnchor()
    {
        _swapSuppressedAnchor = null;
        _landingAnchorFromShow = false;
        _showAnchorOffKeyStartedUs = null;
    }

    /// <summary>
    /// The shared radius rule: the anchor plus half the distance to the SECOND-nearest centre
    /// (≈ half a key width; a gaze resting on a centre yields d1≈0, d2≈pitch). Fewer than two
    /// positioned centres means no suppression — otherwise d2 stays <c>double.MaxValue</c> and the
    /// radius becomes effectively infinite (plan-r2). The anchor is a plain D13 one; the show
    /// caller marks it afterwards.
    /// </summary>
    private void ArmSuppressionAt(PhysicalPoint anchor, IReadOnlyDictionary<string, PhysicalPoint> positions)
    {
        if (positions.Count < 2) return;

        var d1 = double.MaxValue;
        var d2 = double.MaxValue;
        foreach (var center in positions.Values)
        {
            var d = anchor.DistanceSquaredTo(center);
            if (d < d1)
            {
                d2 = d1;
                d1 = d;
            }
            else if (d < d2)
            {
                d2 = d;
            }
        }

        _swapSuppressedAnchor = anchor;
        _swapSuppressedClearRadiusSquared = 0.25 * d2;
        _landingAnchorFromShow = false;
        _showAnchorOffKeyStartedUs = null;
    }

    /// <summary>
    /// Returns to the layout's default sub-layout after TEXT was emitted from an
    /// <c>autoReturn</c> sub-layout (spec D5/D14): a non-special key activation or a prediction
    /// selection. Never fires in emoji mode — emoji keys carry Output and flow through the same
    /// activation path while IsEmojiMode overlays the text sub-layout, and swapping the grid
    /// under the open emoji surface is the RebuildKeys trap (the IsEmojiMode property-changed
    /// case in KeyboardWindow's OnViewModelPropertyChanged).
    /// </summary>
    private void AutoReturnIfNeeded()
    {
        if (IsEmojiMode) return;
        if (_layout is null
            || !_layout.SubLayouts.TryGetValue(ActiveSubLayoutId, out var sub)
            || !sub.AutoReturn)
            return;
        // The keyboard going back by itself is not the user's mode change, so E1 does not log it.
        _inAutoReturn = true;
        try { SwitchSubLayout(_layout.DefaultSubLayout); }
        finally { _inAutoReturn = false; }
    }

    public List<string> GetSuggestions()
    {
        // Implement in terms of GetSuggestionsWithContext to avoid duplication
        return GetSuggestionsWithContext()
            .Select(r => r.Word)
            .ToList();
    }

    /// <summary>
    /// Gets prediction suggestions with full context metadata for UI display.
    /// Returns PredictionResult objects containing type, confidence, and scoring information.
    /// </summary>
    public List<PredictionResult> GetSuggestionsWithContext()
    {
        EndSessionOnSensitivityChange(isHandler: false);   // a render, not a key handler
        if (_orchestrator == null) return new List<PredictionResult>();

        // The bar stays EMPTY in a password field and no dictionary, bigram or LM query is made with
        // what is typed there: completions of a password's prefix would be shown on screen and fed
        // to the language model's prompt. D3: an UNKNOWN poll (timeout, busy, error) fails closed here too.
        if (LearningBlocked())
        {
            _orchestrator.ClearNextWord();
            return new List<PredictionResult>();
        }

        // Pass full text context for smart capitalization if enabled
        var fullText = _settings.Keyboard.SmartCapitalizationEnabled ? _recentText : null;

        // The committed mirror goes along unconditionally: at a word boundary it is what the
        // sentence trie is keyed on and what the next-word LM request is prompted with, and that
        // has nothing to do with the capitalisation setting.
        return _orchestrator.GetSuggestions(CurrentInput, _previousWord,
            maxCount: _settings.Keyboard.MaxSuggestions, fullText: fullText,
            committedText: _recentText,
            nextWordEnabled: _settings.Keyboard.NextWordPredictionEnabled);
    }

    /// <summary>
    /// True when the last render happened at a word boundary and reserved slot 0 for the language
    /// model's next word: the bar lays the conventional words out from slot 1 on and leaves slot 0
    /// as the quiet empty placeholder until the answer lands.
    /// </summary>
    public bool NextWordSlotReserved => _orchestrator?.NextWordSlotReserved == true;

    /// <summary>
    /// The language model's next word for the boundary the last render reserved slot 0 for, or
    /// null while there is nothing to show (not reserved, still running). An empty list means the
    /// answer arrived and produced nothing usable, or the boundary has moved on: either way slot 0
    /// stays empty. Never called with a typed prefix — a boundary that moved on has no next word.
    /// </summary>
    public List<PredictionResult>? TryTakeNextWordSuggestions()
    {
        if (_orchestrator == null) return null;

        if (LearningBlocked())
        {
            // No next word may arrive for a password field (or an unknown poll), and the pending request is dropped.
            _orchestrator.ClearNextWord();
            return null;
        }

        if (CurrentInput.Length > 0) return null;   // the boundary moved on

        return _orchestrator.TryTakeNextWord(_previousWord, _recentText,
            _settings.Keyboard.SmartCapitalizationEnabled)?.ToList();
    }

    public void HandlePredictionSelected(string word)
    {
        EndSessionOnSensitivityChange();
        // F16: a pick finishes the word too — the picked suggestion is the final word and the
        // letters typed before it the prefix (0 for a next-word pick at the boundary). The prefix
        // is CurrentInput.Length, the same length the pick line's prefixlen reports.
        FinishWordE1(pick: true, word, CurrentInput.Length);
        // A pick is a look off the keyboard that proves the gaze left the fired key: re-arm it,
        // exactly as another key's fire does. This also discards a second-dwell run in progress
        // (the latched key may be under the bar's pick gesture).
        ClearRearmLatch();
        // Sentence completions and phrases arrive as multi-word text. LearnWord stores its argument
        // verbatim as one dictionary key, so learning that would put a whole sentence — punctuation
        // included — into the persisted user dictionary and then suggest it back as a single word.
        // LearnSequence learns the individual words plus their bigrams and phrase, which is what the
        // user actually typed; only the last word can serve as bigram context for the next one.
        var words = word.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Picking the very word that Backspace re-opened, untouched, replaces it with itself: no new
        // evidence, so no frequency bump and no pair (as for Space after an unmodified re-open).
        var replacesItself = _reopenedUnmodified && string.Equals(word, CurrentInput, StringComparison.Ordinal);
        if (!replacesItself)
        {
            if (words.Length > 1)
            {
                // Learn the selection's words without their boundary punctuation, like Space does.
                LearnCommittedSequence(words);
                // LearnSequence covers the pairs inside the selection; the joining pair is extra and
                // stays on the RAW words, like every other pair.
                LearnPair(_previousWord, words[0]);
            }
            else
            {
                LearnCommittedWord(word);
                LearnPair(_previousWord, word);
            }
        }

        // One Backspace per grapheme: the app deletes a whole emoji with one press, so counting
        // UTF-16 units would delete a character the keyboard never placed.
        var deleteCount = new StringInfo(CurrentInput).LengthInTextElements;
        CurrentInput = "";
        _reopenedUnmodified = false;
        _previousWord = words.Length > 0 ? words[^1] : word;
        AppendRecentText(word);
        Messenger.Send(new PredictionSelectedMessage(word, deleteCount));
        AutoReturnIfNeeded();
    }

    /// <summary>
    /// Named keys (arrows, Home/End, PageUp/PageDown, Delete, Escape, Insert, F1–F12) move the caret,
    /// change the focus or edit the text behind the mirror, so they end the editing session.
    /// PrintScreen copies the screen and changes no text, so it does not.
    /// </summary>
    public void HandleSpecialKey(string keyName)
    {
        EndSessionOnSensitivityChange();
        if (!keyName.Equals("printscreen", StringComparison.OrdinalIgnoreCase))
            EndEditingSession();
        Messenger.Send(new SpecialKeyMessage(keyName, ModifiersSnapshot));
        ClearOneShotModifiers();
    }

    /// <summary>
    /// A "shortcut:&lt;chord&gt;" layout key (the Fn clipboard row, or any chord a layout author
    /// wants as a single dwell). The chord's modifiers are unioned with the active one-shot
    /// modifiers — a shortcut key composes with them like any other key — then routed over the
    /// same messages a hand-built combo uses: a single-character payload rides
    /// <see cref="KeyActivatedMessage"/> (whose dispatcher path resolves the character to a VK
    /// and merges modifiers the character itself requires, e.g. Shift for '!'), anything else
    /// rides <see cref="SpecialKeyMessage"/> (named keys carry the extended-key flag there).
    /// </summary>
    public void HandleShortcut(string chord)
    {
        EndSessionOnSensitivityChange();
        if (KeyboardShortcut.TryParse(chord, out var chordModifiers, out var key))
        {
            var modifiers = new HashSet<ModifierKey>(_activeModifiers);
            modifiers.UnionWith(chordModifiers);

            // Paste, undo, redo, cut, select-all and anything else a layout author binds change the
            // text or the selection behind the mirror. Copy changes nothing.
            if (!IsCopyChord(modifiers, key))
                EndEditingSession();

            if (key.Length == 1)
                Messenger.Send(new KeyActivatedMessage(key, modifiers));
            else
                Messenger.Send(new SpecialKeyMessage(key, modifiers));
        }

        // Cleared on both paths like every other Handle*: an armed one-shot modifier must not
        // leak into the next dwell just because this chord was unparseable.
        ClearOneShotModifiers();
    }

    /// <summary>
    /// Appends text to recent text buffer for capitalization context, maintaining ~100 char limit.
    /// </summary>
    private void AppendRecentText(string text) => AppendRecent(text + " ");

    /// <summary>
    /// Appends text the app now holds to the committed mirror, keeping the last
    /// <see cref="RecentTextLimit"/> characters. The cut never leaves half a grapheme or half a word at
    /// the front: a half word would be re-opened by Backspace and a pick would then complete a prefix
    /// the app does not show as a word.
    /// </summary>
    private void AppendRecent(string text)
    {
        var full = _recentText + text;
        if (full.Length <= RecentTextLimit)
        {
            _recentText = full;
            return;
        }

        var cut = full.Length - RecentTextLimit;
        var starts = StringInfo.ParseCombiningCharacters(full);
        // The first grapheme boundary at or after the cut.
        var keepFrom = starts.FirstOrDefault(i => i >= cut, full.Length);
        // A cut inside a run of letters/digits leaves a partial word: drop the rest of that run.
        if (keepFrom > 0 && keepFrom < full.Length
            && char.IsLetterOrDigit(full[keepFrom - 1]) && char.IsLetterOrDigit(full[keepFrom]))
        {
            while (keepFrom < full.Length && char.IsLetterOrDigit(full[keepFrom])) keepFrom++;
        }
        _recentText = full[keepFrom..];
    }

    /// <summary>One grapheme off the end: what an app's Backspace deletes.</summary>
    private static string TrimLastGrapheme(string text)
    {
        if (text.Length == 0) return text;
        var starts = StringInfo.ParseCombiningCharacters(text);
        return text[..starts[^1]];
    }

    /// <summary>Where the trailing run of letters/digits begins (text.Length when there is none).</summary>
    private static int TrailingWordStart(string text)
    {
        var start = text.Length;
        while (start > 0 && char.IsLetterOrDigit(text[start - 1])) start--;
        return start;
    }

    /// <summary>
    /// The word before the caret: the last run of letters/digits in the committed text, with the
    /// punctuation attached after it ("Ende." — the sentence-end guard needs it), or null. Deletion
    /// and typing do NOT always agree: typing "well-known" and a Space records the whole token
    /// "well-known", while this reads the run before the open word as "well-" (the run ends at the
    /// hyphen). Both normalise to the same bigram word; only the sentence-end punctuation matters.
    /// </summary>
    private static string? ComputePreviousWord(string recentText)
    {
        var end = recentText.Length;
        while (end > 0 && !char.IsLetterOrDigit(recentText[end - 1])) end--;
        if (end == 0) return null;
        var start = end;
        while (start > 0 && char.IsLetterOrDigit(recentText[start - 1])) start--;
        var tail = end;
        while (tail < recentText.Length && !char.IsWhiteSpace(recentText[tail])) tail++;
        return recentText[start..tail];
    }

    protected override void OnDispose()
    {
        // E1: the keyboard may still be up when the app exits; write the edge tallies that have reached
        // the minimum (idempotent: the app's earlier shutdown hook already did, while logging was alive).
        E1.FlushEdgeTalliesOnShutdown();
        if (_effectiveSettings is not null) _effectiveSettings.Changed -= _onEffectiveSettingsChanged;
        _orchestrator?.Dispose();
    }
}
