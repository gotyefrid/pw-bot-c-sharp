using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.GameFiles;

namespace Notes.Core.World;

/// <summary>
/// Всё, что запись задания знает о нём, — у любого задания, не только принятого: цель и прогресс-независимые данные
/// (<see cref="Quest"/>), текст, требования, правила, награда, подзадания. null у поля — на этом сервере не найдено.
/// </summary>
public sealed record QuestCard(QuestInfo Quest)
{
    /// <summary>Текст задания, как в окне «Задания» (без кодов цвета).</summary>
    public string? Text { get; init; }

    /// <summary>Сдавать NPC (<see cref="QuestInfo.AwardNpc"/>); false — засчитывается само.</summary>
    public bool? ByNpc { get; init; }

    /// <summary>Как часто можно брать: 0 — без ограничения, 1 — раз в день, 2 — в неделю, 3 — в месяц, 4 — в год.</summary>
    public int? Frequency { get; init; }

    /// <summary>Частота словами; null — без ограничения или не знаем.</summary>
    public string? FrequencyText => Frequency switch
    {
        1 => "раз в день", 2 => "раз в неделю", 3 => "раз в месяц", 4 => "раз в год", _ => null,
    };

    /// <summary>Уровень персонажа от и до (0 — без границы), рекомендуемый уровень.</summary>
    public int? MinLevel { get; init; }
    public int? MaxLevel { get; init; }
    public int? SuggestedLevel { get; init; }

    public bool? CanGiveUp { get; init; }
    public bool? CanRedo { get; init; }
    /// <summary>Смерть персонажа — задание провалено.</summary>
    public bool? FailOnDeath { get; init; }

    /// <summary>«Командное»: убийство засчитывается всей пати рядом; нет — тому, кто убил.</summary>
    public bool? Teamwork { get; init; }
    /// <summary>Берётся пати: взять может только лидер, участникам игра выдаёт его сама.</summary>
    public bool? TakenByParty { get; init; }
    /// <summary>Вышел из пати (и вылетел) — задание провалено.</summary>
    public bool? LeaveFails { get; init; }

    /// <summary>Признаки пати словами — для правил задания на странице, у агента и в Probe; не прочитаны — пусто.</summary>
    public IEnumerable<string> PartyRules => new[]
    {
        Teamwork switch { true => "зачёт: пати", false => "зачёт: лично", null => null },
        TakenByParty == true ? "берёт лидер пати" : null, LeaveFails == true ? "выход из пати — провал" : null,
    }.OfType<string>();

    /// <summary>Нужно для взятия: предметы (tid и сколько), деньги, репутация, сданные задания (номера), классы (номера 0–9; пусто — любой).</summary>
    public IReadOnlyList<QuestTarget>? NeedItems { get; init; }
    public int? NeedMoney { get; init; }
    public int? NeedReputation { get; init; }
    public IReadOnlyList<int>? PreviousQuests { get; init; }
    /// <summary>Сколько из <see cref="PreviousQuests"/> сдать минимум (0 — все).</summary>
    public int? LeastPrevious { get; init; }
    /// <summary>Сервер выдаёт одно случайное подзадание: из <see cref="Parts"/> нужно одно.</summary>
    public bool? RandomOne { get; init; }
    /// <summary>После сдачи номер пишется в сданные (<see cref="WorldState.QuestsDone"/>); false — дневные и повторяемые.</summary>
    public bool? RecordsDone { get; init; }
    public IReadOnlyList<int>? Classes { get; init; }
    /// <summary>Ступень культивации для взятия (0 — любая).</summary>
    public int? NeedPeriod { get; init; }

    /// <summary>Что игра кладёт в сумку при взятии (письмо, посылка).</summary>
    public IReadOnlyList<QuestTarget>? GivenItems { get; init; }

    /// <summary>Цель «собрать»: сколько денег принести (0 — не нужно).</summary>
    public int? MoneyWanted { get; init; }

    /// <summary>Цель «дойти до места»: зоны (дойти до любой) и номер карты (1 — основной мир).</summary>
    public IReadOnlyList<QuestZone>? Zones { get; init; }
    public int? ZoneMap { get; init; }

    /// <summary>Цель «подождать»: сколько секунд (0 — засчитывается сразу при взятии).</summary>
    public int? WaitSeconds { get; init; }

    /// <summary>Засчитывается само, без сдачи NPC.</summary>
    public bool NoTurnIn => ByNpc is { } byNpc ? !byNpc : Quest.AwardNpc == 0;

    /// <summary>
    /// Выполняется прямо при взятии («подождать» 0 с или «собрать», где отдаёшь только деньги, без сдачи NPC): в журнал не попадает или
    /// мелькает в нём. Взял — уже сделал. Бывает и у варианта «одно из» (обмен, ставка).
    /// </summary>
    public bool OnTake => NoTurnIn && (Quest.Goal == QuestGoals.Instant && WaitSeconds is not > 0
                                       || Quest.Goal == QuestGoals.Collect && MoneyWanted > 0 && Quest.Items.Count == 0 && Quest.Monsters.Count == 0);

    /// <summary>Отдаёшь монеты или вещи, и засчитывается само: взял второй раз — отдал второй раз. Повторяемое такое бот просит один раз.</summary>
    public bool Gives => OnTake || NoTurnIn && Quest.Goal == QuestGoals.Collect;

    /// <summary>Сколько монет спишут за взятие и выполнение.</summary>
    public int Price => Math.Max(0, NeedMoney ?? 0) + (Quest.Goal == QuestGoals.Collect ? Math.Max(0, MoneyWanted ?? 0) : 0);

    /// <summary>Выдаётся само: игра просит его у сервера, как только можно взять (к NPC идти не нужно).</summary>
    public bool? AutoDeliver { get; init; }

    /// <summary>Взять можно только в этих зонах (с <see cref="AutoDeliver"/> — выдаётся при входе в зону); null — где угодно или не знаем.</summary>
    public IReadOnlyList<QuestZone>? DeliverZones { get; init; }
    public int? DeliverMap { get; init; }

    /// <summary>Игра пишет на экран, что задание взято или выполнено.</summary>
    public bool? ShowPrompt { get; init; }

    /// <summary>Награда за выполнение (кроме предметов — они в <see cref="QuestInfo.RewardChoices"/>).</summary>
    public QuestAward? Award { get; init; }

    /// <summary>Подзадания по порядку дерева (их своих подзаданий здесь нет — у каждого своя карточка).</summary>
    public IReadOnlyList<QuestInfo> Parts { get; init; } = [];

    /// <summary>Раздел окна «Задания» игры (у подзадания — верхнего задания); null — не найдено или неизвестный номер.</summary>
    public QuestCategory? Category { get; init; }

    /// <summary>
    /// Путь подзадания <paramref name="part"/> в дереве задания <paramref name="root"/>: номер в подзаданиях родителя на каждом уровне,
    /// сверху вниз (второй уровень, третий…); само <paramref name="root"/> — пусто. Карточки уровня нет или подзадания в ней нет — на
    /// этом уровне конец (int.MaxValue). Сравнивать — <see cref="PathOrder"/>.
    /// </summary>
    public static IReadOnlyList<int> PartPath(Func<int, QuestCard?> card, int root, QuestInfo part)
    {
        var path = new List<int>();
        for (var (q, depth) = (part, 0); q.Id != root && depth < 8; depth++)
        {
            if (card(q.ParentId) is not { } parent)
            {
                path.Insert(0, int.MaxValue);
                break;
            }
            var at = parent.Parts.Select((p, i) => (p, i)).FirstOrDefault(x => x.p.Id == q.Id);
            path.Insert(0, at.p is null ? int.MaxValue : at.i);
            q = parent.Quest;
        }
        return path;
    }

    /// <summary>Пути подзаданий (<see cref="PartPath"/>) — по уровням: раньше тот, у кого раньше на первом различии; родитель раньше своих подзаданий.</summary>
    public static readonly IComparer<IReadOnlyList<int>> PathOrder = Comparer<IReadOnlyList<int>>.Create((a, b) =>
    {
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++)
            if (a[i] != b[i])
                return a[i].CompareTo(b[i]);
        return a.Count.CompareTo(b.Count);
    });
}

/// <summary>
/// Категория задания — раздел окна «Задания» игры («Основные», «Сюжет»…): номер из записи задания, название и цвет — из строк
/// окон клиента (у каждого сервера свои). Окно ставит разделы по возрастанию номера; цветом раздела красит и его задания.
/// </summary>
/// <param name="Color">Цвет «#RRGGBB»; null — у категории его нет.</param>
public sealed record QuestCategory(int Id, string? Name = null, string? Color = null)
{
    /// <summary>
    /// Название и цвет из строк окон игры: <paramref name="names"/> + номер, <paramref name="colors"/> + номер. Нет названия
    /// (неизвестный номер, строки не прочитались) — null. Номера категорий — 100…199, у PW Classic ещё 0…9: за ними в тех же строках
    /// лежат коды цвета и чужие строки окон (битая запись дала бы мусорное название).
    /// </summary>
    public QuestCategory? Named(UiStrings? strings, uint names, uint colors)
    {
        if (strings is null || names == 0 || Id is not (>= 0 and <= 9 or >= 100 and <= 199) || strings.Get(names + (uint)Id) is not { Length: > 0 } name || name.TrimStart().StartsWith("^"))
            return null;
        var color = colors == 0 ? null : strings.Get(colors + (uint)Id);
        return this with
        {
            Name = name.Trim(),
            Color = color is { Length: 7 } && color[0] == '^' ? "#" + color.Substring(1).ToUpperInvariant() : null,
        };
    }
}

/// <summary>Зона задания: от угла <see cref="From"/> до угла <see cref="To"/> (координаты мира).</summary>
public sealed record QuestZone(Position From, Position To)
{
    public Position Center => new((From.X + To.X) / 2, (From.Height + To.Height) / 2, (From.Y + To.Y) / 2);

    /// <summary>Точка в зоне по плоскости: высоту не проверяем — ходим по земле.</summary>
    public bool Contains(Position p)
        => p.X >= Math.Min(From.X, To.X) && p.X <= Math.Max(From.X, To.X) && p.Y >= Math.Min(From.Y, To.Y) && p.Y <= Math.Max(From.Y, To.Y);

    // Шире этого по обеим сторонам — зона во весь мир (у служебных заданий, как 2670), а не место, куда идти, м
    private const float WorldWide = 2000f;

    /// <summary>Зона во весь мир: идти некуда, засчитывает игра сама.</summary>
    public bool Everywhere => Math.Abs(To.X - From.X) >= WorldWide && Math.Abs(To.Y - From.Y) >= WorldWide;
}

/// <summary>Награда за задание: деньги, опыт, дух, репутация — как в окне задания.</summary>
public sealed record QuestAward(int Money, int Exp, int Spirit, int Reputation)
{
    /// <summary>Задание, которое сервер выдаёт сразу после этого (0 — нет).</summary>
    public int NextQuest { get; init; }
}

/// <summary>Сданное задание из списка игры: номер и «провалено».</summary>
public sealed record QuestDone(int Id, bool Failed);
