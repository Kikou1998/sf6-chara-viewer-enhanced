using SF6Viewer.App.Rendering;
using SF6Viewer.Formats.Motion;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.DesktopPet;

public enum PetAction { Taunt, Attack, Special, Win }

/// <summary>
/// Desktop pet motion: loops the fighting stance and plays one-shot actions (taunts, normals, specials, win poses)
/// on request, cross-fading into and out of each so the switches don't pop.
/// </summary>
public sealed class PetAnimator
{
    private const float FadeSeconds = 0.18f;

    private readonly Dictionary<PetAction, List<MotionClip>> _clips = [];
    private MotionClip? _idle, _walkF, _walkB;
    private readonly Task _loading;
    private readonly Random _rng = new();
    private PetAction? _pending;

    private MotionClip? _cur;
    private float _frame;
    private bool _curIsAction;
    private MotionClip? _prev;
    private bool _prevLoops;
    private float _prevFrame, _fade = 1;
    private MotionClip? _lastAction;

    public bool AutoActions = true;
    /// <summary>Walking in place: 1 = forward, -1 = backward, 0 = stand. Actions play over it and return to it.</summary>
    public int Walk;
    private float _autoTimer = 6f;

    public bool IsLoading => !_loading.IsCompleted;
    public bool IsBusy => _curIsAction;
    public string CurrentName => _cur?.Name ?? "";
    public int Count(PetAction a) => _clips.TryGetValue(a, out var l) ? l.Count : 0;

    public PetAnimator(GameFileSystem vfs, int character)
    {
        _loading = Task.Run(() => Load(vfs, character));
    }

    private void Load(GameFileSystem vfs, int character)
    {
        var lists = MotionCatalog.Find(vfs, character);
        List<MotionClip> Read(MotlistEntry e)
        {
            try { return MotlistFile.Read(vfs.ReadFile(e.Path) ?? []); }
            catch { return []; }
        }

        // Stance first so the pet starts moving as soon as possible
        if (lists.FirstOrDefault(l => l.Label == "basic/idle") is { } idle)
        {
            var clips = Read(idle);
            _idle = clips.FirstOrDefault(c => c.Name.EndsWith("STD_Loop", StringComparison.OrdinalIgnoreCase))
                    ?? clips.FirstOrDefault(c => c.Name.EndsWith("_Loop", StringComparison.OrdinalIgnoreCase));
        }
        // Walk loops: "esf001_BAS_FORWARD_Loop" / "esf001_BAS_BACKWARD_Loop" (not the "_tired" ones)
        if (lists.FirstOrDefault(l => l.Label == "basic/move") is { } move)
        {
            var clips = Read(move);
            _walkF = clips.FirstOrDefault(c => c.Name.EndsWith("FORWARD_Loop", StringComparison.OrdinalIgnoreCase));
            _walkB = clips.FirstOrDefault(c => c.Name.EndsWith("BACKWARD_Loop", StringComparison.OrdinalIgnoreCase));
        }

        var found = new Dictionary<PetAction, List<MotionClip>>();
        void AddFrom(PetAction a, Func<MotlistEntry, bool> pick, Func<MotionClip, bool> keep)
        {
            var list = new List<MotionClip>();
            foreach (var e in lists.Where(pick))
                list.AddRange(Read(e).Where(c => c.FrameCount > 5 && keep(c)));
            found[a] = list;
        }
        AddFrom(PetAction.Taunt, e => e.Label.StartsWith("etc/provocative"), _ => true);
        // Ground normals and command normals; jumping attacks (8xx / 9xx) would float in place
        AddFrom(PetAction.Attack, e => e.Label.StartsWith("attack/") || e.Label.StartsWith("basic/skill_"),
            c => !c.Name.Contains("ATK_8") && !c.Name.Contains("ATK_9"));
        AddFrom(PetAction.Special, e => e.Label.StartsWith("specialskill/"),
            c => !c.Name.Contains("LAND", StringComparison.OrdinalIgnoreCase));
        AddFrom(PetAction.Win, e => e.Label.StartsWith("etc/win"), _ => true);
        lock (_clips) foreach (var kv in found) _clips[kv.Key] = kv.Value;
    }

    /// <summary>Plays a random clip of the kind (queued if the motions are still loading).</summary>
    public void Play(PetAction action)
    {
        List<MotionClip>? list;
        lock (_clips) _clips.TryGetValue(action, out list);
        if (list is null) { _pending = action; return; }
        if (list.Count == 0) return;
        var pick = list[_rng.Next(list.Count)];
        if (list.Count > 1 && pick == _lastAction) pick = list[_rng.Next(list.Count)];
        _lastAction = pick;
        Start(pick, action: true);
    }

    /// <summary>A random attack, sometimes a special move.</summary>
    public void PlayRandomAttack() => Play(_rng.NextDouble() < 0.3 && Count(PetAction.Special) > 0 ? PetAction.Special : PetAction.Attack);

    private void Start(MotionClip clip, bool action)
    {
        if (_cur is not null) { _prev = _cur; _prevFrame = _frame; _prevLoops = !_curIsAction; _fade = 0; }
        _cur = clip;
        _frame = 0;
        _curIsAction = action;
        _autoTimer = 8f + (float)_rng.NextDouble() * 14f;
    }

    public void Update(float dt, Skeleton skeleton)
    {
        if (skeleton.IsEmpty) return;
        if (_pending is { } p && !IsLoading) { _pending = null; Play(p); }
        var loop = (Walk > 0 ? _walkF : Walk < 0 ? _walkB : null) ?? _idle;
        if (_cur is null)
        {
            if (loop is null) { skeleton.SetBindPose(); return; }
            Start(loop, action: false);
            _fade = 1;
        }
        // Switch between standing and walking (an action finishes first)
        if (!_curIsAction && loop is not null && _cur != loop) Start(loop, action: false);
        if (Walk != 0) _autoTimer = Math.Max(_autoTimer, 4f);   // no random actions while being walked around

        if (!_curIsAction && AutoActions && !IsLoading)
        {
            _autoTimer -= dt;
            if (_autoTimer <= 0)
            {
                double r = _rng.NextDouble();
                Play(r < 0.4 ? PetAction.Taunt : r < 0.8 ? PetAction.Attack : PetAction.Special);
            }
        }

        var clip = _cur!;
        _frame += dt * clip.FrameRate;
        if (_curIsAction && _frame >= clip.FrameCount)
        {
            _frame = clip.FrameCount;
            if (loop is not null) Start(loop, action: false);
            clip = _cur!;
        }
        else if (!_curIsAction) _frame %= Math.Max(clip.FrameCount, 1);

        if (_prev is not null && _fade < 1)
        {
            _fade = Math.Min(1, _fade + dt / FadeSeconds);
            // The clip we fade out of holds its last pose (an action) or keeps looping (stance / walk)
            _prevFrame = _prevLoops ? (_prevFrame + dt * _prev.FrameRate) % Math.Max(_prev.FrameCount, 1) : Math.Min(_prevFrame, _prev.FrameCount);
            float w = _fade * _fade * (3 - 2 * _fade);
            skeleton.Pose(clip, _frame, true, _prev, _prevFrame, w);
        }
        else skeleton.Pose(clip, _frame, true);
    }
}
