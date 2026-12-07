using System;
using System.IO;
using Newtonsoft.Json;
using Notes.Core.Settings;

namespace Notes.Core.Layout;

/// <summary>С какой стороны экрана панель с маленькими окнами.</summary>
public enum PanelSide { Right, Left }

/// <summary>
/// Настройки «Окна игр»: главный клиент — большой, остальные — живые превью на панели сбоку. Одни на всё окно бота
/// (layout.json в папке бота), от персонажа не зависят.
/// </summary>
public sealed class LayoutSettings
{
    /// <summary>Раскладка включена: панель показана; при запуске бота включается снова.</summary>
    public bool Enabled { get; set; }

    /// <summary>Монитор по порядку слева направо, с 0; -1 или такого нет — главный.</summary>
    public int Monitor { get; set; } = -1;

    public PanelSide Side { get; set; } = PanelSide.Right;

    /// <summary>Сколько превью в ряд.</summary>
    public int Columns { get; set; } = 2;

    /// <summary>Ширина панели — процент ширины экрана.</summary>
    public int PanelPercent { get; set; } = 35;

    /// <summary>Подгонять размер главного клиента под всё место рядом с панелью (игра при этом меняет разрешение).</summary>
    public bool Stretch { get; set; }

    public LayoutSettings Clone() => (LayoutSettings)MemberwiseClone();
}

/// <summary>layout.json в папке бота. Пишет только окно бота (одно на процесс). Нет файла или испорчен — по умолчанию.</summary>
public sealed class LayoutFile(string folder)
{
    public const string FileName = "layout.json";

    public string Path { get; } = System.IO.Path.Combine(folder, FileName);

    public LayoutSettings Load(out string? problem)
        => JsonFile.Load(Path, text => JsonConvert.DeserializeObject<LayoutSettings>(text) ?? new LayoutSettings(), () => new LayoutSettings(),
            out problem);

    /// <summary>Сохранить; не вышло — причина.</summary>
    public string? TrySave(LayoutSettings settings)
    {
        try
        {
            JsonFile.Save(Path, JsonConvert.SerializeObject(settings, Formatting.Indented));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }
}
