using System;
using System.Linq;
using Notes.App.Mvvm;
using Notes.Core.World;

namespace Notes.App.Panels;

/// <summary>Полоса состояния над вкладками: персонаж (HP, MP), цель, пет; коротко о снимке — на вкладке «Бот».</summary>
public sealed class StatusPanel : ObservableObject
{
    private string _hostName = "—";
    public string HostName { get => _hostName; private set => SetProperty(ref _hostName, value); }

    private string _hostDetails = "";
    public string HostDetails { get => _hostDetails; private set => SetProperty(ref _hostDetails, value); }

    private double _hpPercent;
    public double HpPercent { get => _hpPercent; private set => SetProperty(ref _hpPercent, value); }

    private string _hpText = "—";
    public string HpText { get => _hpText; private set => SetProperty(ref _hpText, value); }

    private double _mpPercent;
    public double MpPercent { get => _mpPercent; private set => SetProperty(ref _mpPercent, value); }

    private string _mpText = "—";
    public string MpText { get => _mpText; private set => SetProperty(ref _mpText, value); }

    /// <summary>Имя цели или почему его нет (канал управления).</summary>
    public string TargetName { get; private set; } = "Нет цели";

    private string _targetLine = "Нет цели";
    /// <summary>«Цель: Волк · бежит, бьёт вас · HP 120 · …» или «Нет цели»: важное — раньше, конец в узком окне обрезается.</summary>
    public string TargetLine { get => _targetLine; private set => SetProperty(ref _targetLine, value); }

    private string _petLine = "Пета нет";
    /// <summary>«Пет: Волк · 95 % · сыт», «Пет не призван» или «Пета нет».</summary>
    public string PetLine { get => _petLine; private set => SetProperty(ref _petLine, value); }

    private string _snapshotInfo = "";

    /// <summary>Коротко о снимке («мобов рядом …») или почему мир не читается.</summary>
    public string SnapshotInfo { get => _snapshotInfo; set => SetProperty(ref _snapshotInfo, value); }

    public void Show(WorldState w)
    {
        var h = w.Host;
        HostName = h.Name;
        HostDetails = $"ур. {h.Level}" + (h.IsCasting ? " · кастует" : "") + (h.IsDead ? " · мёртв" : "");
        HpPercent = Percent(h.Hp, h.MaxHp);
        HpText = $"{h.Hp} / {h.MaxHp}";
        MpPercent = h.MaxMp is int maxMp ? Percent(h.Mp, maxMp) : 100;
        MpText = h.MaxMp is null ? $"{h.Mp}" : $"{h.Mp} / {h.MaxMp}";

        var target = w.Target;
        TargetName = target?.Name ?? (h.TargetWid == 0 ? "Нет цели" : "Цель вне списка мобов");
        TargetLine = target is null ? TargetName : $"Цель: {target.Name}{StateText(target, w)} · HP {target.Hp} · {target.Offset}";

        var pet = w.Pet;
        var active = pet?.ActiveCage is int cage ? pet.InCage(cage) : null;
        PetLine = pet is null ? "Пета нет" : active is null ? "Пет не призван"
            : $"Пет: {active.Name ?? $"клетка {active.Cage}"} · {active.HpPercent} % · {(active.IsHungry ? "голоден" : "сыт")}";

        SnapshotInfo = $"мобов рядом {w.Mobs.Count(m => !m.IsDead)} · лута {w.GroundItems.Count}";
    }

    // Мир не читается (другой сервер, загрузка, отключились) — старые HP/MP/пет не показываем, как будто они верные
    public void Clear()
    {
        HostName = "—";
        HostDetails = "";
        HpPercent = 0;
        HpText = "—";
        MpPercent = 0;
        MpText = "—";
        TargetName = TargetLine = "Нет цели";
        PetLine = "Пета нет";
        SnapshotInfo = "";
    }

    private static string StateText(NpcInfo n, WorldState w)
    {
        var state = n.State.Text() ?? "";
        if (n.TargetWid != 0 && n.TargetWid == w.Host.Wid)
            state += ", бьёт вас";
        else if (n.TargetWid != 0 && n.TargetWid == w.Pet?.ActiveWid)
            state += ", бьёт пета";
        state = state.TrimStart(',', ' ');
        return state.Length > 0 ? $" · {state}" : "";
    }

    private static double Percent(int value, int max) => max <= 0 ? 0 : Math.Max(0, Math.Min(100, value * 100.0 / max));
}
