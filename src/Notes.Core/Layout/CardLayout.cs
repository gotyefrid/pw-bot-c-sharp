using System;

namespace Notes.Core.Layout;

/// <summary>Карточки окна бота в колонки: сколько колонок помещается и в какую идёт карточка. Чистый расчёт, раскладывает окно.</summary>
public static class CardLayout
{
    /// <summary>Промежуток между колонками.</summary>
    public const double Gap = 10;

    /// <summary>Уже этого — одна колонка: в половине ширины не поместились бы списки рядом с подписями.</summary>
    public const double TwoColumnsFrom = 860;

    public static int Columns(double width) => width >= TwoColumnsFrom && !double.IsInfinity(width) ? 2 : 1;

    public static double ColumnWidth(double width) => Columns(width) is var n && n == 1 ? width : Math.Max(0, (width - Gap) / n);

    /// <summary>
    /// Колонка карточки: одна колонка — все в ней; иначе заданная, а не задана (меньше 0) — по очереди. По очереди, а не «где короче»:
    /// тексты в карточках меняются на ходу, и карточки прыгали бы из колонки в колонку.
    /// </summary>
    public static int ColumnOf(int index, int wanted, int columns) => (wanted >= 0 ? wanted : index) % columns;
}
