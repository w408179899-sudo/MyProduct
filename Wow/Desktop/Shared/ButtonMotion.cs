using System.Diagnostics;
using System.Runtime.InteropServices;
using AnimationTimer = System.Windows.Forms.Timer;

namespace Wow.Desktop.Shared;

internal readonly record struct ButtonFrame(float Hover, float Press);

internal sealed class ButtonMotion(Action repaint)
{
    [ThreadStatic] private static FrameClock? _clock;
    private ButtonFrame _start;
    private ButtonFrame _target;
    private long _startedAt;
    private int _duration;
    private bool _hovered;
    private bool _pressed;
    private bool _pulse;

    public ButtonFrame Frame { get; private set; }
    public bool IsIdle => Frame == default && _target == default && !_pulse;

    public void SetState(bool hovered, bool pressed)
    {
        if (_hovered == hovered && _pressed == pressed) return;
        _hovered = hovered;
        _pressed = pressed;
        if (pressed) _pulse = false;
        if (!_pulse) AnimateTo(DesiredFrame());
    }

    public void Activate()
    {
        // Short clicks and Enter still show a press, without delaying Click.
        if (_pulse || Frame.Press >= 0.6f || !AnimationEnabled()) return;
        _pulse = true;
        AnimateTo(DesiredFrame() with { Press = 1 });
    }

    public void Reset()
    {
        _clock?.Remove(this);
        Frame = _target = default;
        _hovered = _pressed = _pulse = false;
    }

    private ButtonFrame DesiredFrame() => new(_hovered ? 1 : 0, _pressed ? 1 : 0);

    private void AnimateTo(ButtonFrame target)
    {
        _target = target;
        if (Frame == target || !AnimationEnabled())
        {
            _clock?.Remove(this);
            Frame = target;
            _pulse = false;
            repaint();
            return;
        }

        _start = Frame;
        _startedAt = Stopwatch.GetTimestamp();
        _duration = target.Press > Frame.Press ? 55 : target.Press < Frame.Press ? 145 : 105;
        (_clock ??= new FrameClock()).Add(this);
        repaint();
    }

    private void Advance(long timestamp)
    {
        var elapsed = Stopwatch.GetElapsedTime(_startedAt, timestamp).TotalMilliseconds;
        var progress = (float)Math.Clamp(elapsed / _duration, 0, 1);
        var remaining = 1 - progress;
        var eased = 1 - remaining * remaining * remaining;
        Frame = new(_start.Hover + (_target.Hover - _start.Hover) * eased,
            _start.Press + (_target.Press - _start.Press) * eased);
        if (progress >= 1)
        {
            Frame = _target;
            if (_pulse)
            {
                _pulse = false;
                AnimateTo(DesiredFrame());
                return;
            }
            _clock?.Remove(this);
        }
        repaint();
    }

    private static bool AnimationEnabled() =>
        !SystemParametersInfoW(0x1042, 0, out var enabled, 0) || enabled; // SPI_GETCLIENTAREAANIMATION

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint parameter,
        [MarshalAs(UnmanagedType.Bool)] out bool value, uint flags);

    private sealed class FrameClock
    {
        private readonly AnimationTimer _timer = new() { Interval = 15 };
        private readonly HashSet<ButtonMotion> _moving = [];

        public FrameClock() => _timer.Tick += (_, _) =>
        {
            var timestamp = Stopwatch.GetTimestamp();
            foreach (var motion in _moving.ToArray())
                if (_moving.Contains(motion)) motion.Advance(timestamp);
        };

        public void Add(ButtonMotion motion)
        {
            _moving.Add(motion);
            _timer.Start();
        }

        public void Remove(ButtonMotion motion)
        {
            _moving.Remove(motion);
            if (_moving.Count == 0) _timer.Stop();
        }
    }
}
