using Notes.Core.Settings;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Настройки режима «Автояшма». В окне их нет: какую яшму докупать, сколько за неё платить и как часто
/// обновлять котобазу, бот решает сам. Здесь остаётся только служебная маска этапов для живых прогонов Probe.
/// Смещения яшмы живут отдельно от профиля сервера (jade.json).
/// </summary>
public sealed class JadeSettings : SettingsPart
{
    // Все этапы разрешены (0xFFFFFFFF). В окне не показывается: для живой проверки отдельных этапов.
    private int _stageMask = unchecked((int)0xFFFFFFFF);
    /// <summary>Битовая маска этапов квеста, которые разрешены. По умолчанию — все.</summary>
    public int StageMask { get => _stageMask; set => Set(ref _stageMask, value); }
}
