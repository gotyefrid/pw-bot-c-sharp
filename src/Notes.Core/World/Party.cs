using System;
using System.Collections.Generic;

namespace Notes.Core.World;

/// <summary>Пати персонажа: лидер и участники (сам персонаж — тоже в списке). Нет пати — <see cref="None"/>.</summary>
public sealed record PartyInfo(uint LeaderWid, IReadOnlyList<PartyMember> Members)
{
    public static readonly PartyInfo None = new(0, []);

    public bool InParty => Members.Count > 0;

    /// <summary>
    /// Раздел лута пати: true — свободный, false — случайный; null — не знаем (поля нет в профиле сервера или не читается).
    /// </summary>
    public bool? FreeLoot { get; init; }

    /// <summary>
    /// Приглашения в пати, которые держит клиент (мигающий значок), — только когда персонаж вне пати: в пати они не нужны.
    /// Приглашения других видов (торговля, дуэль) сюда не попадают.
    /// </summary>
    public IReadOnlyList<PartyInvite> Invites { get; init; } = [];
}

/// <summary>
/// Приглашение в пати из списка уведомлений клиента: кто зовёт, номер приглашения (нужен, чтобы принять) и сколько оно уже висит.
/// Клиент убирает его сам, когда проходит <paramref name="Life"/>.
/// </summary>
public sealed record PartyInvite(uint LeaderWid, uint Id, TimeSpan Age, TimeSpan Life)
{
    /// <summary>Срок вышел — принимать нельзя (сервер молча теряет ответ).</summary>
    public bool Expired => Age >= Life;
}

/// <summary>
/// Участник пати. HP и MP игра знает про всех участников (не только про выделенного, как у игроков вокруг). Координаты — если
/// игра их знает (у самого персонажа в этой записи их нет — <c>null</c>).
/// </summary>
public sealed record PartyMember(uint Wid, string Name, int Level, int Hp, int MaxHp, int Mp, int MaxMp, Position? Position)
{
    /// <summary>Класс, номер как в игре (<see cref="PlayerClasses"/>); null — поле не найдено для сервера.</summary>
    public int? Class { get; init; }
}
