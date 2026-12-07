using System;

namespace Notes.Core.Layout;

/// <summary>Прямоугольник в пикселях экрана.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;

    public static PixelRect FromEdges(int left, int top, int right, int bottom) => new(left, top, right - left, bottom - top);
}

/// <summary>Расчёт раскладки «Окна игр» — без Windows, чтобы проверять тестами.</summary>
public static class LayoutGeometry
{
    /// <summary>Рабочая область экрана → место главного клиента и панели превью.</summary>
    public static (PixelRect Main, PixelRect Panel) Split(PixelRect work, PanelSide side, int panelPercent)
    {
        var percent = Math.Max(10, Math.Min(70, panelPercent));
        var panelWidth = work.Width * percent / 100;
        var mainWidth = work.Width - panelWidth;
        return side == PanelSide.Left
            ? (new PixelRect(work.X + panelWidth, work.Y, mainWidth, work.Height), new PixelRect(work.X, work.Y, panelWidth, work.Height))
            : (new PixelRect(work.X, work.Y, mainWidth, work.Height), new PixelRect(work.X + mainWidth, work.Y, panelWidth, work.Height));
    }

    /// <summary>
    /// Куда поставить окно клиента, чтобы его видимая часть (<paramref name="visible"/> — без невидимых краёв, что Windows
    /// рисует вокруг окна для захвата мышью) начиналась в углу <paramref name="main"/>. <paramref name="stretch"/> — и размер
    /// под всё место; нет — размер прежний.
    /// </summary>
    public static PixelRect Place(PixelRect window, PixelRect visible, PixelRect main, bool stretch)
    {
        // Невидимые края: сколько окно шире своей видимой части с каждой стороны
        int left = visible.X - window.X, top = visible.Y - window.Y;
        int extraWidth = window.Width - visible.Width, extraHeight = window.Height - visible.Height;
        return stretch
            ? new PixelRect(main.X - left, main.Y - top, main.Width + extraWidth, main.Height + extraHeight)
            : new PixelRect(main.X - left, main.Y - top, window.Width, window.Height);
    }

    /// <summary>Картинка <paramref name="width"/>×<paramref name="height"/> в <paramref name="slot"/> без искажения, по центру.</summary>
    public static PixelRect Fit(int width, int height, PixelRect slot)
    {
        if (width <= 0 || height <= 0 || slot.Width <= 0 || slot.Height <= 0)
            return slot;

        var scale = Math.Min((double)slot.Width / width, (double)slot.Height / height);
        var w = (int)Math.Round(width * scale);
        var h = (int)Math.Round(height * scale);
        return new PixelRect(slot.X + (slot.Width - w) / 2, slot.Y + (slot.Height - h) / 2, w, h);
    }

    /// <summary>
    /// Подпись под превью: ник из заголовка окна. Бот называет окна «Ник PID» (галочка «Переименовывать окна»): PID убираем;
    /// заголовок — один PID (персонаж не в мире) — «PID …»; чужой заголовок — как есть.
    /// </summary>
    public static string Caption(string title, int pid)
    {
        var text = title.Trim();
        var id = pid.ToString();
        if (text == id || text.Length == 0)
            return "PID " + id;
        return text.EndsWith(" " + id, StringComparison.Ordinal) ? text.Substring(0, text.Length - id.Length - 1).TrimEnd() : text;
    }
}
