using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using Notes.App.Mvvm;
using Notes.Core.Brain;
using Notes.Core.GameFiles;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>
/// Карточка «Бафы» и окно их настройки: что держать, кому и по какому значку видно, что баф есть. Правки уходят сразу. Состояние — глазами
/// запущенного бота (<see cref="IBuffKeeper"/>), а стоит — из снимка. Значок, который бот узнал сам, записывается в настройки здесь.
/// </summary>
public sealed class BuffsPanel : ObservableObject
{
    private readonly Func<BotSettings> _settings;
    private readonly Func<WorldState?> _world;
    private readonly Func<bool> _partyReadable;
    private readonly Func<IBuffKeeper?> _keeper;
    private readonly Func<bool> _running;
    private readonly Func<IReadOnlyList<PickOption>> _icons;
    private readonly Func<int, ImageSource?> _skillImage;
    private readonly Func<int, string?> _buffName;
    private readonly Action _edited;
    private bool _visible;
    private string _summary = "", _note = "";
    private BuffLine? _selected;

    /// <param name="partyReadable">Значки участников пати на этом сервере читаются.</param>
    /// <param name="keeper">Бафы запущенного бота; null — бот стоит или режим без бафов.</param>
    /// <param name="icons">Все бафы клиента (имя варианта — номер).</param>
    /// <param name="buffName">Название значка по номеру.</param>
    public BuffsPanel(Func<BotSettings> settings, Func<WorldState?> world, Func<bool> partyReadable, Func<bool> running, Func<IBuffKeeper?> keeper,
        Func<IReadOnlyList<PickOption>> icons, Func<int, ImageSource?> skillImage, Func<int, string?> buffName, Action edited)
    {
        (_settings, _world, _partyReadable, _running, _keeper) = (settings, world, partyReadable, running, keeper);
        (_icons, _skillImage, _buffName, _edited) = (icons, skillImage, buffName, edited);
        AddCommand = new RelayCommand(Add, () => SkillChoices(null).Count > 0);
        RemoveCommand = new RelayCommand(Remove, () => Selected is not null);
    }

    private BuffSettings Buffs => _settings().Buffs;

    public ObservableCollection<BuffLine> Rows { get; } = new();
    public ICommand AddCommand { get; }
    public ICommand RemoveCommand { get; }

    /// <summary>Строка, которую правит окно справа.</summary>
    public BuffLine? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
                OnPropertyChanged(nameof(HasSelected));
        }
    }

    public bool HasSelected => Selected is not null;
    public bool Empty => Rows.Count == 0;

    /// <summary>Карточка нужна: есть выученные бафы или уже есть строки.</summary>
    public bool Visible { get => _visible; private set => SetProperty(ref _visible, value); }

    /// <summary>«Бафов 3, на мне 2. Рядом 2, у одного нет».</summary>
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    /// <summary>Что бот делает с бафами или почему ждёт.</summary>
    public string Note { get => _note; private set => SetProperty(ref _note, value); }

    /// <summary>Строки ← настройки (при запуске и смене персонажа).</summary>
    public void Load()
    {
        var selected = Selected?.Row.SkillId;
        Rows.Clear();
        foreach (var row in Buffs.Rows)
            Rows.Add(new BuffLine(row, this));
        Selected = Rows.FirstOrDefault(r => r.Row.SkillId == selected) ?? Rows.FirstOrDefault();
        OnPropertyChanged(nameof(Empty));
        Observe();
    }

    /// <summary>Новый снимок: забрать узнанные ботом значки, обновить состояние.</summary>
    public void Observe()
    {
        var keeper = _keeper();
        while (keeper?.TryTake(out var skill, out var buff) == true)
            if (Rows.FirstOrDefault(r => r.Row.SkillId == skill && r.Row.Buff == 0) is { } line)
                line.SetIcon(buff);

        var w = _world();
        Visible = Buffs.Rows.Count > 0 || w?.Skills.Any(s => s.Kind == SkillKind.Bless) == true;
        if (!Visible)
            return;
        var view = _running() ? keeper?.View : null;
        var looks = view?.Looks is { Count: > 0 } seen ? seen : w is null ? [] : PartyBuffs.Look(w, Buffs);
        foreach (var line in Rows)
            line.Show(looks.FirstOrDefault(l => l.Row.SkillId == line.Row.SkillId),
                Buffs.Enabled && view?.Rows.TryGetValue(line.Row.SkillId, out var note) == true ? note : null);
        var on = Buffs.Rows.Count(r => r.Enabled);
        Summary = on == 0 ? "Бафов в списке нет — добавьте в «Настройке»"
            : $"Бафов {on}" + (w is null ? "" : $", на мне {looks.Count(l => l.SelfHas == true)}. {PartyBuffs.Summary(w, looks, _partyReadable())}");
        Note = !Buffs.Enabled ? "Выключено"
            : !_running() ? "Бот не запущен — не бафаю"
            : keeper is null ? "В режиме «Кликер» бафы не держу"
            : view!.Note.Length > 0 ? view.Note : "Начинаю";
    }

    /// <summary>Скиллы на выбор: выученные бафы, которых ещё нет в списке (и свой скилл строки); тип не прочитан — все, кто не бьёт врага.</summary>
    internal List<PickOption> SkillChoices(BuffRow? own)
        => (_world()?.Skills ?? []).Where(s => s.Kind is SkillKind.Bless or SkillKind.Unknown && (s.Id == own?.SkillId || Buffs.Rows.All(r => r.SkillId != s.Id)))
            .Select(s => new PickOption(Id(s.Id), s.Name is { Length: > 0 } name ? name : $"скилл {s.Id}", _skillImage(s.Id))).ToList();

    /// <summary>Значки на выбор: «не знаю», сейчас на персонаже, потом все.</summary>
    internal List<PickOption> IconChoices()
    {
        var all = _icons();
        var mine = new HashSet<string>((_world()?.MyBuffs ?? []).Select(Id));
        return [new PickOption("0", UnknownIcon), .. all.Where(o => mine.Contains(o.Name)).Select(o => o with { Text = $"{o.Text} — сейчас на мне" }),
            .. all.Where(o => !mine.Contains(o.Name))];
    }

    internal const string UnknownIcon = "не знаю — запомню после первого каста";

    internal string? BuffName(int buff) => _buffName(buff);
    internal ImageSource? SkillImage(int skill) => _skillImage(skill);

    // Значок с названием скилла — если он в клиенте ровно один; нет — 0: бот узнает сам
    internal int IconOf(string skillName)
    {
        var named = _icons().Where(o => string.Equals(_buffName(int.Parse(o.Name, CultureInfo.InvariantCulture)), skillName, StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count == 1 ? int.Parse(named[0].Name, CultureInfo.InvariantCulture) : 0;
    }

    internal static string Id(int id) => id.ToString(CultureInfo.InvariantCulture);

    internal void Edited()
    {
        _edited();
        Observe();
    }

    private void Add()
    {
        if (SkillChoices(null).FirstOrDefault() is not { } skill)
            return;
        var row = new BuffRow { SkillId = int.Parse(skill.Name, CultureInfo.InvariantCulture), SkillName = skill.Text, Buff = IconOf(skill.Text) };
        row.BuffName = BuffName(row.Buff) ?? "";
        Buffs.Rows.Add(row);
        _edited();
        Load();
        Selected = Rows.Last();
    }

    private void Remove()
    {
        if (Selected is not { } line)
            return;
        Buffs.Rows.Remove(line.Row);
        _edited();
        Load();
    }
}

/// <summary>Строка бафа: в списке окна и в правке справа.</summary>
public sealed class BuffLine : ObservableObject
{
    private readonly BuffsPanel _owner;
    private BuffNote _state = new("", BuffDot.Unknown);
    private string _who = "";

    internal BuffLine(BuffRow row, BuffsPanel owner)
    {
        (Row, _owner) = (row, owner);
        SkillOptions = () => owner.SkillChoices(row);
        IconOptions = owner.IconChoices;
    }

    public BuffRow Row { get; }
    public Func<IReadOnlyList<PickOption>> SkillOptions { get; }
    public Func<IReadOnlyList<PickOption>> IconOptions { get; }

    public string Name => Row.Title.Trim('«', '»');
    public ImageSource? Icon => _owner.SkillImage(Row.SkillId);
    public string SkillText => Name;
    public string IconText => Row.Buff == 0 ? BuffsPanel.UnknownIcon : $"{(Row.BuffName.Length > 0 ? Row.BuffName : "значок")} ({Row.Buff})";

    public bool Enabled
    {
        get => Row.Enabled;
        set
        {
            if (value == Row.Enabled)
                return;
            Row.Enabled = value;
            Changed();
        }
    }

    public string Skill
    {
        get => BuffsPanel.Id(Row.SkillId);
        set
        {
            if (!int.TryParse(value, out var id) || id == Row.SkillId)
                return;
            Row.SkillId = id;
            Row.SkillName = SkillOptions().FirstOrDefault(o => o.Name == value)?.Text ?? "";
            // Значок был от прежнего скилла
            SetIcon(_owner.IconOf(Row.SkillName));
        }
    }

    public string Buff
    {
        get => BuffsPanel.Id(Row.Buff);
        set
        {
            if (int.TryParse(value, out var buff) && buff != Row.Buff)
                SetIcon(buff);
        }
    }

    internal void SetIcon(int buff)
    {
        (Row.Buff, Row.BuffName) = (buff, buff == 0 ? "" : _owner.BuffName(buff) ?? "");
        Changed();
    }

    public bool ToSelf { get => Row.Where == BuffWhere.Self; set => Choose(value, BuffWhere.Self); }
    public bool ToParty { get => Row.Where == BuffWhere.Party; set => Choose(value, BuffWhere.Party); }
    public bool ToEach { get => Row.Where == BuffWhere.Each; set => Choose(value, BuffWhere.Each); }

    private void Choose(bool on, BuffWhere where)
    {
        if (!on || Row.Where == where)
            return;
        Row.Where = where;
        Changed();
    }

    public string WhereText => Row.Where switch { BuffWhere.Party => "на себя и пати", BuffWhere.Each => "на каждого", _ => "на себя" };

    public string WhereHint => Row.Where switch
    {
        BuffWhere.Party => "Для бафа по области: один каст ложится на себя и всех рядом. Нет у кого-то рядом — бафаю ещё раз.",
        BuffWhere.Each => "Для бафа на цель: сначала себе, потом по одному касту каждому рядом, у кого его нет.",
        _ => "Только себе, пати не смотрю.",
    };

    /// <summary>«есть», «нет у: Бета — откат 12 с».</summary>
    public string State => Row.Enabled ? _state.Text : "выключен";

    public BuffDot Dot => Row.Enabled ? _state.Dot : BuffDot.Lacks;

    /// <summary>У кого баф есть.</summary>
    public string Who => _who;

    internal void Show(RowLook? look, BuffNote? running)
    {
        var state = running ?? (look is null ? new BuffNote("персонаж не подключён", BuffDot.Unknown) : PartyBuffs.Idle(look));
        if (state != _state)
        {
            _state = state;
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(Dot));
        }
        SetProperty(ref _who, look is null ? "" : PartyBuffs.Who(look), nameof(Who));
    }

    private void Changed()
    {
        OnPropertyChanged(string.Empty);
        _owner.Edited();
    }
}
