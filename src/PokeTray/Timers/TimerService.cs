using System;
using System.Diagnostics;
using System.Windows.Threading;

namespace PokeTray.Timers;

public enum TimerMode { Pomodoro, Countdown, Stopwatch }

public enum PomoPhase { Focus, ShortBreak, LongBreak }

/// <summary>
/// Pomodoro, countdown and stopwatch. Lives for the whole app (not per tray window), so a running timer
/// keeps going while the tray is closed; the pet shows what is left next to Gengar.
/// All the arithmetic is in <see cref="Advance"/>, which the tests drive directly.
/// </summary>
public sealed class TimerService : IDisposable
{
    public const int ShortBreakMinutes = 5;
    public const int LongBreakMinutes = 15;
    public const int RoundsPerSet = 4;
    public const int MaxCountdownMinutes = 180;

    private readonly DispatcherTimer? _ticker;
    private readonly Stopwatch _clock = new();
    private double _lastElapsed;

    public TimerMode Mode { get; private set; } = TimerMode.Pomodoro;
    public bool IsRunning { get; private set; }

    // Pomodoro
    public PomoPhase Phase { get; private set; } = PomoPhase.Focus;
    public int Round { get; private set; } = 1;
    public int FocusMinutes { get; private set; } = 25;
    public double PomoRemaining { get; private set; } = 25 * 60;
    public double PomoTotal { get; private set; } = 25 * 60;

    // Countdown
    public int CountdownMinutes { get; private set; } = 10;
    public double CountdownRemaining { get; private set; } = 10 * 60;

    // Stopwatch
    public double StopwatchSeconds { get; private set; }

    /// <summary>Anything changed that a view should redraw (fires on every tick while running).</summary>
    public event Action? Changed;

    /// <summary>A phase or countdown ended: (title, detail), e.g. ("Focus complete", "Short break, 5 min").</summary>
    public event Action<string, string>? Finished;

    /// <param name="live">false in tests: no real-time ticker, the test calls <see cref="Advance"/>.</param>
    public TimerService(bool live = true)
    {
        if (live)
        {
            _ticker = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
            _ticker.Tick += (_, _) => OnTick();
        }
    }

    /// <summary>True while a timer is counting (the pet then shows the time next to the file count).</summary>
    public bool IsActive => IsRunning;

    /// <summary>Seconds to show for the current mode (what is left, or elapsed for the stopwatch).</summary>
    public double DisplaySeconds => Mode switch
    {
        TimerMode.Pomodoro => PomoRemaining,
        TimerMode.Countdown => CountdownRemaining,
        _ => StopwatchSeconds
    };

    /// <summary>0..1 progress of the ring.</summary>
    public double Fraction => Mode switch
    {
        TimerMode.Pomodoro => PomoTotal <= 0 ? 0 : 1 - PomoRemaining / PomoTotal,
        TimerMode.Countdown => CountdownMinutes <= 0 ? 0 : 1 - CountdownRemaining / (CountdownMinutes * 60.0),
        _ => (StopwatchSeconds % 60) / 60.0
    };

    /// <summary>"25:00", or "1:05:00" from one hour up. Rounds up so a timer never shows 00:00 while still running.</summary>
    public static string FormatTime(double seconds)
    {
        int s = (int)Math.Ceiling(Math.Max(0, seconds));
        int h = s / 3600, m = s % 3600 / 60, r = s % 60;
        return h > 0 ? $"{h}:{m:00}:{r:00}" : $"{m:00}:{r:00}";
    }

    // ---- commands ---------------------------------------------------------------------------

    public void Toggle()
    {
        if (IsRunning) Pause(); else Start();
    }

    public void Start()
    {
        if (IsRunning) return;
        if (Mode == TimerMode.Countdown && CountdownRemaining <= 0) CountdownRemaining = CountdownMinutes * 60.0;
        IsRunning = true;
        _lastElapsed = 0;
        _clock.Restart();
        _ticker?.Start();
        Changed?.Invoke();
    }

    public void Pause()
    {
        if (!IsRunning) return;
        IsRunning = false;
        _ticker?.Stop();
        _clock.Stop();
        Changed?.Invoke();
    }

    public void Reset()
    {
        Stop();
        switch (Mode)
        {
            case TimerMode.Pomodoro:
                Phase = PomoPhase.Focus;
                Round = 1;
                SetPhaseLength(FocusMinutes * 60.0);
                break;
            case TimerMode.Countdown:
                CountdownRemaining = CountdownMinutes * 60.0;
                break;
            case TimerMode.Stopwatch:
                StopwatchSeconds = 0;
                break;
        }
        Changed?.Invoke();
    }

    /// <summary>Pomodoro: jump to the next phase without announcing it. Keeps running if it was.</summary>
    public void Skip()
    {
        if (Mode != TimerMode.Pomodoro) return;
        MoveToNextPhase();
        Changed?.Invoke();
    }

    public void SetMode(TimerMode mode)
    {
        if (mode == Mode) return;
        Stop();
        Mode = mode;
        Changed?.Invoke();
    }

    public void SetFocusMinutes(int minutes)
    {
        FocusMinutes = Math.Clamp(minutes, 1, 120);
        if (Phase == PomoPhase.Focus)
        {
            Stop();
            SetPhaseLength(FocusMinutes * 60.0);
        }
        Changed?.Invoke();
    }

    public void SetCountdownMinutes(int minutes)
    {
        CountdownMinutes = Math.Clamp(minutes, 1, MaxCountdownMinutes);
        Stop();
        CountdownRemaining = CountdownMinutes * 60.0;
        Changed?.Invoke();
    }

    // ---- time -------------------------------------------------------------------------------

    private void OnTick()
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastElapsed;
        _lastElapsed = now;
        Advance(dt);
    }

    /// <summary>Moves a running timer forward by <paramref name="seconds"/> (no-op when paused).</summary>
    public void Advance(double seconds)
    {
        if (!IsRunning || seconds <= 0) return;

        switch (Mode)
        {
            case TimerMode.Pomodoro:
                // A big step (sleep/resume, or a test) may cross several phases
                for (int guard = 0; seconds > 0 && guard < 64; guard++)
                {
                    if (PomoRemaining > seconds)
                    {
                        PomoRemaining -= seconds;
                        break;
                    }
                    seconds -= PomoRemaining;
                    PomoPhase ended = Phase;
                    MoveToNextPhase();
                    Finished?.Invoke(ended == PomoPhase.Focus ? "Focus complete" : "Break over", NextPhaseText());
                }
                break;
            case TimerMode.Countdown:
                CountdownRemaining -= seconds;
                if (CountdownRemaining <= 0)
                {
                    CountdownRemaining = 0;
                    Stop();
                    Finished?.Invoke("Timer finished", $"{CountdownMinutes} min elapsed");
                }
                break;
            case TimerMode.Stopwatch:
                StopwatchSeconds += seconds;
                break;
        }
        Changed?.Invoke();
    }

    private void MoveToNextPhase()
    {
        if (Phase == PomoPhase.Focus)
        {
            if (Round >= RoundsPerSet)
            {
                Phase = PomoPhase.LongBreak;
                SetPhaseLength(LongBreakMinutes * 60.0);
            }
            else
            {
                Phase = PomoPhase.ShortBreak;
                SetPhaseLength(ShortBreakMinutes * 60.0);
            }
        }
        else
        {
            Round = Phase == PomoPhase.LongBreak ? 1 : Round + 1;
            Phase = PomoPhase.Focus;
            SetPhaseLength(FocusMinutes * 60.0);
        }
    }

    private string NextPhaseText() => Phase switch
    {
        PomoPhase.Focus => $"Focus round {Round} of {RoundsPerSet}",
        PomoPhase.ShortBreak => $"Short break, {ShortBreakMinutes} min",
        _ => $"Long break, {LongBreakMinutes} min"
    };

    private void SetPhaseLength(double seconds)
    {
        PomoTotal = seconds;
        PomoRemaining = seconds;
    }

    private void Stop()
    {
        IsRunning = false;
        _ticker?.Stop();
        _clock.Stop();
    }

    public void Dispose()
    {
        Stop();
    }
}
