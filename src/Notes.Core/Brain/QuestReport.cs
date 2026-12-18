using System;
using System.Collections.Generic;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Задание, которое бот отложил или не берёт: что и почему; <see cref="Until"/> — когда вернётся (UTC); null — сам не вернётся.</summary>
public sealed record QuestHold(int Id, string Name, string Why, DateTime? Until);

/// <summary>Задания, которые не даёт сама игра, с одной причиной (мал уровень, не сданы предыдущие, не тот класс…).</summary>
public sealed record QuestGameRefusal(string Why, IReadOnlyList<QuestInfo> Quests);

/// <summary>
/// Что бот знает о своих заданиях: план, текущий шаг, что отложил (с причиной и временем возврата), что не берёт (причина) и что не даёт игра.
/// Неизменяемый снимок: бот подменяет его целиком, окно читает.
/// </summary>
public sealed record QuestReport(QuestPlan Plan, QuestPlanStep? Current, IReadOnlyList<QuestHold> Deferred, IReadOnlyList<QuestHold> NotTaken,
    IReadOnlyList<QuestGameRefusal> GameRefused);

/// <summary>Возможность режима заданий для окна: настоящий план работающего бота (окно берёт её через <see cref="IBotRunner.Part{T}"/>).</summary>
public interface IQuestReport
{
    /// <summary>Последний отчёт; null — бот ещё не строил план.</summary>
    QuestReport? Report { get; }
}
