using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using MathSurvive.Core;
using MathSurvive.Core.Layout;
using MathSurvive.Core.Questions;
using MathSurvive.Core.Session;

namespace MathSurvive.Game;

public partial class Main : Node3D
{
    /// <summary>Разделы комнаты; по умолчанию включены все.</summary>
    private static readonly string[] SectionIds = { "arithmetic", "algebra", "geometry", "analysis", "physics" };

    /// <summary>Пауза между отладочными выстрелами <c>--fire</c>: монета успевает перевернуться.</summary>
    private const double DebugFireIntervalSec = 0.6;

    /// <summary>Отладочный пакет: подключается, только если <c>--question</c> указывает на его вопрос.</summary>
    private const string DebugSectionId = "test";

    private GameSession _session = null!;
    private QuestionCatalog _catalog = null!;
    private bool _started;
    /// <summary>С <c>--question</c> выбор раздела отладочный и в save.json не попадает.</summary>
    private bool _saveEnabled;
    private Stage _stage = null!;
    private PlayerView _player = null!;
    private RoomView _room = null!;
    private BubbleView _bubble = null!;
    private QuizPanel _quiz = null!;
    private HordeDirector _horde = null!;
    private SummaryToast _toast = null!;
    private StatsPanel _stats = null!;
    private IReadOnlyDictionary<string, string> _sectionTitles = null!;
    private readonly Queue<string> _debugFire = new();
    private double _debugFireDelay;

    private static string SectionDir(string id) => PacksRoot.Path + "/math/" + id;

    public override void _Ready()
    {
        var overlay = GetNode<DesktopOverlay>("DesktopOverlay");
        _stage = GetNode<Stage>("Stage");
        _player = GetNode<PlayerView>("Stage/Player");
        _room = GetNode<RoomView>("Stage/Room");
        var door = GetNode<DoorView>("Stage/Door");
        _bubble = GetNode<BubbleView>("Ui/Bubble");
        _quiz = GetNode<QuizPanel>("Ui/Quiz");
        _horde = GetNode<HordeDirector>("Stage/Horde");
        _toast = GetNode<SummaryToast>("Ui/Toast");
        _stats = GetNode<StatsPanel>("Ui/Stats");

        var config = BuildConfig();
        var rng = new Random();
        try
        {
            var packs = LoadPacks();
            _sectionTitles = packs.ToDictionary(p => p.Section.Id, p => p.Section.Title);
            _catalog = new QuestionCatalog(config, packs, SectionIds, rng);
            _catalog.RestoreProgress(ProgressSaveStore.Load(packs, config));
            _session = new GameSession(config, _catalog, rng);
            _saveEnabled = DebugArgs.Current.QuestionId == null;
            if (DebugArgs.Current.QuestionId is { } questionId
                && packs.FirstOrDefault(p => p.Questions.Any(q => q.Id == questionId)) is { } owner)
                _session.EnableOnlySection(owner.Section.Id);
        }
        catch (Exception e)
        {
            // Окно оверлея уже полноэкранное, поверх всех и прозрачное для кликов: без выхода его не закрыть.
            GD.PushError($"Не удалось загрузить пакеты вопросов: {e}");
            OS.Alert($"Не удалось загрузить пакеты вопросов.\n\n{e.Message}\n\nКаталог пакетов: {PacksRoot.Path}", "Math Survive");
            GetTree().Quit();
            return;
        }
        _session.ModeChanged += OnModeChanged;

        var window = GetWindow().Size;
        var scale = UiScale.Value;
        _room.Setup(_stage);
        foreach (var id in _room.SectionIds)
            _room.SetEnabled(id, _session.IsSectionEnabled(id));
        _player.Place(_stage, _room.PlayerFeetPx);
        door.Place(_stage, ToVector(Placement.DoorFeet(window.X, window.Y, scale)));
        PlaceUi();
        _horde.Setup(_session, _stage, _player);
        _session.HordeStarted += _horde.Begin;
        var tray = new TrayController();
        AddChild(tray);
        tray.Setup(_session);

        _stats.NewRunClicked += () => _session.StartNewRun();
        door.Opened += () => GetTree().Quit();
        _bubble.Clicked += () => _session.OpenQuiz(DebugArgs.Current.QuestionId);
        _quiz.OptionChosen += OnOptionChosen;
        _quiz.CollapseClicked += () => _session.CollapseQuiz();
        _quiz.PauseClicked += () => _session.StartPause(DateTime.UtcNow);
        _room.Clicked += OnRoomClicked;

        overlay.RegisterHitArea(() => door.ScreenRect);
        overlay.RegisterHitArea(() => _player.ScreenRect);
        overlay.RegisterHitArea(() => _bubble.Visible ? _bubble.ScreenRect : null);
        overlay.RegisterHitArea(() => _quiz.Visible ? _quiz.ScreenRect : null);
        overlay.RegisterHitArea(() => _stats.Visible ? _stats.ScreenRect : null);
        overlay.RegisterHitArea(_room.HitArea);

        ApplyMode(_session.Mode);
        if (DebugArgs.Current.OpenQuiz)
            _session.OpenQuiz(DebugArgs.Current.QuestionId);
        if (DebugArgs.Current.HordeNow)
            _session.ForceHordeNow();
        foreach (var target in DebugArgs.Current.Fire)
            _debugFire.Enqueue(target);
        _started = true;
    }

    public override void _Process(double delta)
    {
        if (!_started)
            return;
        _session.Tick(TimeSpan.FromSeconds(Math.Min(delta, _session.Config.MaxFrameDeltaSec)), DateTime.UtcNow);
        FireDebugShot(delta);
    }

    public override void _ExitTree()
    {
        if (_started)
            SaveProgress();
    }

    private void SaveProgress()
    {
        if (_saveEnabled)
            ProgressSaveStore.Save(_catalog.CaptureProgress());
    }

    private void OnModeChanged(GameMode mode)
    {
        GD.Print($"mode: {mode}");
        ApplyMode(mode);
    }

    private void OnOptionChosen(int displayIndex)
    {
        if (_session.Answer(displayIndex) is not { } result)
            return;
        _quiz.ShowFeedback(result);
        SaveProgress();
    }

    /// <summary>
    /// Клик по стене: персонаж стреляет в точку (патроны не тратятся). Попадание в монету переключает раздел,
    /// иначе остаётся след пули на табличке или стене.
    /// </summary>
    private void OnRoomClicked(Vector2 px)
    {
        if (!_session.CanToggleSections || !_player.ShootAt(px))
            return;
        if (_room.CoinAt(px) is not { } id)
        {
            _room.MarkHit(px);
            return;
        }
        if (_room.IsCoinBusy(id))
            return;
        if (!_session.ToggleSection(id))
        {
            _room.RejectCoin(id);
            return;
        }
        _room.FlipCoin(id, _session.IsSectionEnabled(id));
        SaveProgress();
        // Открытый квиз мог получить новый вопрос, если выключили раздел текущего.
        ApplyMode(_session.Mode);
    }

    private void FireDebugShot(double delta)
    {
        if (_debugFire.Count == 0 || (_debugFireDelay -= delta) > 0)
            return;
        _debugFireDelay = DebugFireIntervalSec;
        var target = _debugFire.Dequeue();
        var parts = target.Split(',');
        if (parts.Length == 2
            && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            OnRoomClicked(new Vector2(x, y));
        else if (_room.SectionIds.Contains(target))
            OnRoomClicked(_room.CoinCenterPx(target));
        else
            GD.PushWarning($"--fire: неизвестная цель «{target}»");
    }

    private void PlaceUi()
    {
        _bubble.PlaceAbove(_player.HeadTopPx);
        _quiz.PlaceAbove(_player.HeadTopPx);
        _toast.PlaceAbove(_player.HeadTopPx);
        _stats.PlaceAbove(_player.HeadTopPx);
    }

    private void ApplyMode(GameMode mode)
    {
        _bubble.Visible = mode == GameMode.Idle;
        _room.SetInteractive(_session.CanToggleSections);
        // Квиз виден в QuizOpen и Feedback; любой другой режим его прячет: свернули (Idle), пауза (Paused),
        // конец обратной связи (Feedback → Idle), орда (Horde — ModeChanged приходит раньше HordeStarted).
        if (mode == GameMode.QuizOpen)
            _quiz.ShowQuiz(_session.CurrentQuiz!, SectionDir(_session.Pack.Section.Id), _session.Pause.Available, _session.Config.PauseDuration);
        else if (mode != GameMode.Feedback)
            _quiz.HideQuiz();
        if (mode == GameMode.HordeSummary)
            _toast.ShowFor($"Орда {_session.CurrentHorde!.Number} отбита, убито {_session.LastHordeKills}");
        else
            _toast.HideToast();
        if (mode == GameMode.GameOver)
            _stats.ShowStats(_session.Run, _session.Lifetime, _session.Combat.Ammo, _sectionTitles);
        else
            _stats.HideStats();
        // После поражения зомби стоят у персонажа до новой игры.
        if (mode == GameMode.Idle)
            _horde.Clear();
        Engine.MaxFps = mode is GameMode.Horde or GameMode.HordeSummary
            ? _session.Config.ActiveMaxFps
            : _session.Config.IdleMaxFps;
    }

    private static GameConfig BuildConfig()
    {
        var config = GameConfig.Default;
        if (DebugArgs.Current.Ammo is { } ammo)
            config = config with { StartAmmo = ammo };
        return config;
    }

    private static List<QuestionPack> LoadPacks()
    {
        var packs = SectionIds.Select(LoadPack).ToList();
        var questionId = DebugArgs.Current.QuestionId;
        if (questionId != null && !packs.Any(p => p.Questions.Any(q => q.Id == questionId)))
            packs.Add(LoadPack(DebugSectionId));
        return packs;
    }

    private static QuestionPack LoadPack(string id)
    {
        var dir = SectionDir(id);
        return PackLoader.Parse(
            FileAccess.GetFileAsString(dir + "/section.json"),
            FileAccess.GetFileAsString(dir + "/questions.json"));
    }

    private static Vector2 ToVector((double x, double y) p) => new((float)p.x, (float)p.y);
}
