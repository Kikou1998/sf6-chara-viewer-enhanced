using System.Text.RegularExpressions;
using SF6Viewer.App.Rendering;
using SF6Viewer.Formats.Motion;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.DesktopPet;

public enum PetAction { Taunt, Attack, Special, Win }

/// <summary>
/// Desktop pet motion: loops the fighting stance (or walk / crouch) and plays one-shot actions (taunts, normals,
/// specials, win poses) on request, cross-fading between clips so the switches don't pop.
/// Side-scrolling mode adds crouching and jumping: the animations only bend the legs, the jump arc itself
/// (<see cref="JumpArc"/>) is applied by the host by moving the window.
/// </summary>
public sealed partial class PetAnimator
{
    private const float FadeSeconds = 0.18f;
    /// <summary>Time in the air for a jump, seconds (SF6 jumps take about 45 frames)</summary>
    public const float AirTime = 0.75f;

    private readonly Dictionary<PetAction, List<MotionClip>> _clips = [];
    private MotionClip? _idle, _walkF, _walkB;
    private MotionClip? _crouchIn, _crouchLoop, _crouchOut;
    // Index: jump direction + 1 (0 = back, 1 = straight up, 2 = forward)
    private readonly MotionClip?[] _jumpStart = new MotionClip?[3], _jumpAir = new MotionClip?[3], _jumpLand = new MotionClip?[3];
    private List<MotionClip> _atkStand = [], _atkCrouch = [], _atkAir = [];
    private readonly Task _loading;
    private readonly Random _rng = new();
    private PetAction? _pending;

    /// <summary>How the current clip plays: Loop, Once (then back to the stance), Hold (stays on its last frame)</summary>
    private enum Kind { Loop, Once, Hold }
    private MotionClip? _cur;
    private float _frame;
    private Kind _kind;
    private bool _curIsAttack;   // a Once clip the player asked for (attacks, taunts); stance changes don't cut it short
    private MotionClip? _prev;
    private bool _prevLoops;
    private float _prevFrame, _fade = 1;
    private MotionClip? _lastAction;

    private bool _pruned;

    public bool AutoActions = true;
    /// <summary>Walking in place: 1 = forward, -1 = backward, 0 = stand. Actions play over it and return to it.</summary>
    public int Walk;
    /// <summary>Held crouch (side-scrolling mode)</summary>
    public bool Crouch;
    private bool _crouched;
    private float _autoTimer = 6f;

    public bool Airborne { get; private set; }
    private float _airT;
    private int _jumpDir;

    /// <summary>Motions still loading (or not yet checked against the skeleton, see <see cref="Prune"/>)</summary>
    public bool IsLoading => !_pruned;
    /// <summary>An attack, taunt or other requested action is playing</summary>
    public bool IsBusy => _curIsAttack;
    public bool IsCrouching => _crouched;
    public string CurrentName => _cur?.Name ?? "";
    public int Count(PetAction a) => _clips.TryGetValue(a, out var l) ? l.Count : 0;
    /// <summary>0 on the ground, 1 at the top of a jump</summary>
    public float JumpArc
    {
        get
        {
            if (!Airborne) return 0;
            float t = Math.Clamp(_airT / AirTime, 0, 1);
            return 4 * t * (1 - t);
        }
    }

    public PetAnimator(GameFileSystem vfs, int character)
    {
        _loading = Task.Run(() => Load(vfs, character));
    }

    [GeneratedRegex(@"^(.*_ATK_\d[A-Z]{2})_[BC]$", RegexOptions.IgnoreCase)]
    private static partial Regex RapidVariant();

    [GeneratedRegex(@"_ATK_(\d)")]
    private static partial Regex AttackDirection();

    private FacialRig? _face;

    private void Load(GameFileSystem vfs, int character)
    {
        var lists = MotionCatalog.Find(vfs, character);
        List<MotionClip> Read(MotlistEntry e)
        {
            try { return MotlistFile.Read(vfs.ReadFile(e.Path) ?? []); }
            catch { return []; }
        }
        static MotionClip? Named(List<MotionClip> clips, string suffix) =>
            clips.FirstOrDefault(c => c.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

        // Stance first so the pet starts moving as soon as possible
        if (lists.FirstOrDefault(l => l.Label == "basic/idle") is { } idle)
        {
            var clips = Read(idle);
            _idle = Named(clips, "STD_Loop") ?? clips.FirstOrDefault(c => c.Name.EndsWith("_Loop", StringComparison.OrdinalIgnoreCase));
            // Crouch: "esf001_BAS_STD_CRH" (down), "esf001_BAS_CRH_Loop", "esf001_BAS_CRH_STD" (up)
            _crouchIn = Named(clips, "BAS_STD_CRH");
            _crouchLoop = Named(clips, "BAS_CRH_Loop");
            _crouchOut = Named(clips, "BAS_CRH_STD");
        }
        // Walk loops "esf001_BAS_FORWARD_Loop" / "esf001_BAS_BACKWARD_Loop" (not the "_tired" ones);
        // jumps "esf001_BAS_JUMP_{B,N,F}_{START,AIR,LAND}"
        if (lists.FirstOrDefault(l => l.Label == "basic/move") is { } move)
        {
            var clips = Read(move);
            _walkF = Named(clips, "FORWARD_Loop");
            _walkB = Named(clips, "BACKWARD_Loop");
            string[] dirs = ["B", "N", "F"];
            for (int d = 0; d < 3; d++)
            {
                _jumpStart[d] = Named(clips, $"JUMP_{dirs[d]}_START");
                _jumpAir[d] = Named(clips, $"JUMP_{dirs[d]}_AIR");
                _jumpLand[d] = Named(clips, $"JUMP_{dirs[d]}_LAND");
            }
        }

        var found = new Dictionary<PetAction, List<MotionClip>>();
        List<MotionClip> normals = [];
        void AddFrom(PetAction a, Func<MotlistEntry, bool> pick, Func<MotionClip, bool> keep)
        {
            var list = new List<MotionClip>();
            foreach (var e in lists.Where(pick))
                list.AddRange(Read(e).Where(c => c.FrameCount > 5 && keep(c)));
            found[a] = list;
        }
        try { _face = FacialRig.Load(vfs, character); } catch { _face = null; }   // facial expressions
        AddFrom(PetAction.Taunt, e => e.Label.StartsWith("etc/provocative"), _ => true);
        AddFrom(PetAction.Attack, e => e.Label.StartsWith("attack/") || e.Label.StartsWith("basic/skill_"), _ => true);
        AddFrom(PetAction.Special, e => e.Label.StartsWith("specialskill/"),
            c => !c.Name.Contains("LAND", StringComparison.OrdinalIgnoreCase));
        AddFrom(PetAction.Win, e => e.Label.StartsWith("etc/win"), _ => true);

        // Normals by numpad direction: "ATK_5HP" standing, "ATK_2MK" crouching, "ATK_8HK" jumping (7/9 = back/forward jump)
        int Dir(MotionClip c) => AttackDirection().Match(c.Name) is { Success: true } m ? m.Groups[1].Value[0] - '0' : 5;
        normals = found[PetAction.Attack];
        // "ATK_2LP_B" / "_C": the 2nd and 3rd hits of a rapid light attack. They start mid-motion and mostly hold a
        // neutral crouch or stance, so on their own they look like a generic pose (Juri's 2LP_B). The base clip stays.
        var names = normals.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        normals = normals.Where(c => RapidVariant().Match(c.Name) is not { Success: true } m || !names.Contains(m.Groups[1].Value)).ToList();
        _atkCrouch = normals.Where(c => Dir(c) is 1 or 2 or 3).ToList();
        _atkAir = normals.Where(c => Dir(c) is 7 or 8 or 9).ToList();
        _atkStand = normals.Where(c => Dir(c) is 4 or 5 or 6).ToList();
        // Jumping attacks would float in place in the normal pet mode
        found[PetAction.Attack] = normals.Where(c => Dir(c) is not (7 or 8 or 9)).ToList();
        lock (_clips) foreach (var kv in found) _clips[kv.Key] = kv.Value;
    }

    /// <summary>Plays a random clip of the kind (queued if the motions are still loading).</summary>
    public void Play(PetAction action)
    {
        List<MotionClip>? list;
        lock (_clips) _clips.TryGetValue(action, out list);
        if (list is null || !_pruned) { _pending = action; return; }   // played once the clips are checked
        PlayFrom(list);
    }

    private void PlayFrom(List<MotionClip> list)
    {
        if (list.Count == 0) return;
        var pick = list[_rng.Next(list.Count)];
        if (list.Count > 1 && pick == _lastAction) pick = list[_rng.Next(list.Count)];
        _lastAction = pick;
        Start(pick, Kind.Once, attack: true);
    }

    /// <summary>A random attack, sometimes a special move.</summary>
    public void PlayRandomAttack() => Play(_rng.NextDouble() < 0.3 && Count(PetAction.Special) > 0 ? PetAction.Special : PetAction.Attack);

    /// <summary>Side-scrolling mode: a jumping attack in the air, a crouching one while crouched, else a standing one</summary>
    public void StageAttack()
    {
        if (IsLoading) return;
        var list = Airborne ? _atkAir : _crouched ? _atkCrouch : _atkStand;
        if (list.Count > 0) PlayFrom(list);
        else if (!Airborne) PlayRandomAttack();
    }

    /// <summary>Starts a jump: 1 = forward, 0 = straight up, -1 = back</summary>
    public void Jump(int dir)
    {
        if (Airborne || IsLoading) return;
        Airborne = true;
        _airT = 0;
        _jumpDir = Math.Clamp(dir, -1, 1);
        _crouched = false;
        var start = _jumpStart[_jumpDir + 1] ?? _jumpStart[1];
        if (start is not null) Start(start, Kind.Once, attack: false);
        else if (Air() is { } air) Start(air, Kind.Hold, attack: false);
    }

    private MotionClip? Air() => _jumpAir[_jumpDir + 1] ?? _jumpAir[1];

    private void Start(MotionClip clip, Kind kind, bool attack, float frame = 0)
    {
        if (_cur is not null) { _prev = _cur; _prevFrame = _frame; _prevLoops = _kind == Kind.Loop; _fade = 0; }
        _cur = clip;
        _frame = frame;
        _kind = kind;
        _curIsAttack = attack;
        _autoTimer = 8f + (float)_rng.NextDouble() * 14f;
    }

    /// <summary>
    /// Drops clips that only move a prop or a few bones and not the fighter: Viper's mirror, lips and head
    /// ("_atama"), Mai's fan, Terry's items, Cammy's cat, Bison's horse. The game layers them on the main
    /// clip; played alone, the fighter would stand frozen for seconds. A real motion moves most of the
    /// skeleton: at least 60 % of the bones the stance moves.
    /// </summary>
    private void Prune(Skeleton skeleton)
    {
        _pruned = true;
        int reference = _idle is not null ? skeleton.Matches(_idle) : 0;
        if (reference <= 0) return;
        bool Full(MotionClip c) => skeleton.Matches(c) >= reference * 0.6f;
        lock (_clips)
            foreach (var key in _clips.Keys.ToList()) _clips[key] = _clips[key].Where(Full).ToList();
        _atkStand = _atkStand.Where(Full).ToList();
        _atkCrouch = _atkCrouch.Where(Full).ToList();
        _atkAir = _atkAir.Where(Full).ToList();
        if (Environment.GetEnvironmentVariable("SF6_DEBUG_PET") is not null)
            foreach (var (label, list) in new[] { ("stand", _atkStand), ("crouch", _atkCrouch), ("air", _atkAir) })
                Console.WriteLine($"{label}: " + string.Join(" ", list.Select(c => $"{c.Name}({c.FrameCount})")));
    }

    /// <summary>What plays when nothing else does: in the air, crouched, walking or standing</summary>
    private (MotionClip? clip, Kind kind) Stance()
    {
        if (Airborne) return (Air(), Kind.Hold);
        if (_crouched && _crouchLoop is not null) return (_crouchLoop, Kind.Loop);
        return ((Walk > 0 ? _walkF : Walk < 0 ? _walkB : null) ?? _idle, Kind.Loop);
    }

    public void Update(float dt, Skeleton skeleton)
    {
        if (skeleton.IsEmpty) return;
        if (!_pruned && _loading.IsCompleted) Prune(skeleton);
        if (_pending is { } p && !IsLoading) { _pending = null; Play(p); }

        // Jump: land when the air time is over (cuts a jumping attack short, as landing does in game)
        if (Airborne)
        {
            _airT += dt;
            if (_airT >= AirTime)
            {
                Airborne = false;
                if ((_jumpLand[_jumpDir + 1] ?? _jumpLand[1]) is { } land) Start(land, Kind.Once, attack: false);
            }
        }
        // Crouch down / stand up (an attack in progress finishes first)
        if (!Airborne && Crouch != _crouched && _crouchLoop is not null)
        {
            _crouched = Crouch;
            var tr = _crouched ? _crouchIn : _crouchOut;
            if (!_curIsAttack && tr is not null) Start(tr, Kind.Once, attack: false);
        }

        var (stance, stanceKind) = Stance();
        if (_cur is null)
        {
            if (stance is null) { skeleton.SetBindPose(); return; }
            Start(stance, stanceKind, attack: false);
            _fade = 1;
        }
        // Switch between standing, walking and crouching (a one-shot clip finishes first)
        if (_kind != Kind.Once && stance is not null && _cur != stance) Start(stance, stanceKind, attack: false);
        if (Walk != 0 || _crouched || Airborne) _autoTimer = Math.Max(_autoTimer, 4f);   // no random actions while being moved around

        if (_kind != Kind.Once && AutoActions && !IsLoading)
        {
            _autoTimer -= dt;
            if (_autoTimer <= 0)
            {
                double r = _rng.NextDouble();
                Play(r < 0.4 ? PetAction.Taunt : r < 0.8 ? PetAction.Attack : PetAction.Special);
            }
        }

        if (_loading.IsCompleted && skeleton.Face != _face) skeleton.Face = _face;
        var clip = _cur!;
        _frame += dt * clip.FrameRate;
        float end = Math.Max(clip.FrameCount, 1);
        if (_kind == Kind.Once && _frame >= end)
        {
            _frame = end;
            (stance, stanceKind) = Stance();
            // Back in the air after a jumping attack: the mid-air pose rather than the take-off
            if (stance is not null) Start(stance, stanceKind, attack: false, Airborne ? stance.FrameCount * 0.5f : 0);
            clip = _cur!;
        }
        else if (_kind == Kind.Loop) _frame %= end;
        else if (_kind == Kind.Hold) _frame = Math.Min(_frame, end);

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
