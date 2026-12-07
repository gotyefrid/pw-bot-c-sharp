using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    /// <summary>Другие окна на панели — не клиенты PW (другая игра, браузер): добавлены вручную в настройках.</summary>
    public List<ExtraWindow> Extra { get; set; } = new();

    /// <summary>Клиенты PW, которые модуль не трогает и не показывает на панели (<see cref="Exclusions"/>).</summary>
    public List<ExcludedWindow> Excluded { get; set; } = new();

    public LayoutSettings Clone()
    {
        var copy = (LayoutSettings)MemberwiseClone();
        copy.Extra = Extra.Where(e => e is not null).Select(e => e.Clone()).ToList();
        copy.Excluded = Excluded.Where(e => e is not null).Select(e => e.Clone()).ToList();
        return copy;
    }
}

/// <summary>
/// Окно, добавленное на панель вручную. Ищется по программе и названию: название сменилось (вкладка браузера) — любое окно
/// этой программы.
/// </summary>
public sealed class ExtraWindow
{
    /// <summary>Программа — имя exe без пути, например chrome.exe.</summary>
    public string Process { get; set; } = "";

    /// <summary>Название окна, когда его добавили.</summary>
    public string Title { get; set; } = "";

    /// <summary>Растягивать на всё место главного (другая игра может от этого сменить разрешение — тогда снять).</summary>
    public bool Stretch { get; set; } = true;

    public ExtraWindow Clone() => (ExtraWindow)MemberwiseClone();
}

/// <summary>Клиент PW, исключённый из «Окна игр»: по нику (<see cref="Pid"/> = 0) или по PID, пока этот клиент открыт.</summary>
public sealed class ExcludedWindow
{
    /// <summary>Программа — имя exe без пути, например client.exe.</summary>
    public string Process { get; set; } = "";

    /// <summary>Ник (заголовок без PID); у исключения по PID — заголовок, когда исключили (только показать).</summary>
    public string Title { get; set; } = "";

    /// <summary>0 — исключение по нику; иначе — этот процесс клиента.</summary>
    public int Pid { get; set; }

    public ExcludedWindow Clone() => (ExcludedWindow)MemberwiseClone();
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
