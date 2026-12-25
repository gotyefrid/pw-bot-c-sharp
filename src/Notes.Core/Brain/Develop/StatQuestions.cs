using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain.Develop;

/// <summary>Вопрос игроку перед тем, как бот разом вложит накопленные очки: вложенное не вернуть.</summary>
public static class StatQuestions
{
    /// <summary>
    /// Что бот вложит сразу после переключения; null — ничего, спрашивать не о чем.
    /// </summary>
    /// <param name="own">По своей раскачке; нет — «Фулл-кон».</param>
    /// <param name="world">Снимок персонажа; null — не подключён: сколько очков накоплено, не знаем.</param>
    /// <param name="now">Свои характеристики (<see cref="StatPlan.Now"/>); null — пока не посчитать.</param>
    /// <param name="sheet">Расчёт «Фулл-кон» (<see cref="StatSheet.Next"/>).</param>
    public static string? Spend(DevelopSettings settings, bool own, WorldState? world, StatNow? now, StatSheet sheet, string server, bool running)
    {
        var (points, where) = (world?.Host.StatPoints, sheet.Next);
        if (own && now is not null)
        {
            // Начала для этих целей ещё нет — прямая пойдёт от нынешнего, сразу ничего не уйдёт
            if (StatPlan.StartOf(settings, settings.StatGoals, now, server) is not { } start)
                return null;
            var add = new StatPlan(settings.StatGoals, start, now).Add;
            (points, where) = (add.Strength + add.Agility + add.Vitality + add.Energy, StatBuild.Text(add));
        }
        else if (own)
        {
            // Своих ещё не знаем: сколько отстал от прямой, не посчитать — спросить без числа
            if (settings.StatStart is null)
                return null;
            (points, where) = (points > 0 ? null : points, "к целям своей раскачки");
        }
        if (points <= 0)
            return null;
        return $"{(running ? "Бот сразу вложит" : "После «Старт» бот сразу вложит")} {(own ? "очки по своей раскачке" : "все свободные очки")}"
            + (points is null ? "" : $": {points}") + Where(where ?? "под вещи своего класса, остальное — в выносливость");
    }

    /// <summary>Перед «Вложить сейчас», пока на вложение не соглашались (галочка «Вкладывать очки сам» выключена).</summary>
    public static string Now(HostStats add, string why)
        => $"Вложить сейчас очки: {add.Strength + add.Agility + add.Vitality + add.Energy}" + Where(StatBuild.Text(add) + why);

    private static string Where(string where) => $".\n\nКуда: {where}.\n\nВернуть их будет нельзя. Продолжить?";
}
