namespace LeadStoreAutoBot.Models;

/// <summary>
/// Профиль скорости визуального (Selenium) режима.
///
/// В коде исторически стояли слепые паузы вида «поспи 2 секунды, наверное диалог
/// откроется» — суммарно ~14,7 с на проект чистого сна. Профиль решает две вещи:
///  • <see cref="SmartWaits"/> — ждать НАСТУПЛЕНИЯ УСЛОВИЯ (появилось поле, галка
///    встала, значение проставилось) вместо фиксированного сна;
///  • <see cref="Factor"/> — во сколько раз ужимать те паузы, которые остались
///    (анимации Element UI, которые условием не поймать).
///
/// «Бережно» — Factor = 1.0, SmartWaits = false: каждый шаг просто пережидается
/// с запасом, без опроса условий. Это дефолт и аварийный откат.
///
/// Замеры на стенде 2026-08-21 (CRM «Версия 2»): Бережно 10,3 с/проект,
/// Быстро 2,2 с (4,6x), Максимум 1,9 с (5,5x) — при одинаковом содержимом формы.
/// </summary>
public sealed class SeleniumSpeed
{
    public required string Key      { get; init; }
    public required string Display  { get; init; }
    public required string Hint     { get; init; }

    /// <summary>Множитель для оставшихся пауз.</summary>
    public double Factor { get; init; } = 1.0;

    /// <summary>Ждать по условию вместо сна.</summary>
    public bool SmartWaits { get; init; }

    /// <summary>Не перезагружать страницу перед каждым проектом, если мы уже на ней.</summary>
    public bool ReusePage { get; init; }

    public static readonly SeleniumSpeed Safe = new()
    {
        Key = "safe", Display = "Бережно",
        Hint = "Щадящие паузы: бот ждёт каждый шаг с запасом. Самый медленный и самый предсказуемый режим — сюда откатываться, если на быстрых что-то пойдёт не так.",
        Factor = 1.0, SmartWaits = false, ReusePage = false,
    };

    public static readonly SeleniumSpeed Fast = new()
    {
        Key = "fast", Display = "Быстро",
        Hint = "Бот ждёт появления полей и галок вместо сна вслепую. Если что-то не дождался — досыпает как раньше и едет дальше.",
        Factor = 0.4, SmartWaits = true, ReusePage = false,
    };

    public static readonly SeleniumSpeed Max = new()
    {
        Key = "max", Display = "Максимум",
        Hint = "То же самое плюс страница не перезагружается перед каждым проектом. Самый быстрый режим; если CRM тормозит — вернись на «Быстро».",
        Factor = 0.15, SmartWaits = true, ReusePage = true,
    };

    public static readonly SeleniumSpeed[] All = { Safe, Fast, Max };

    public static SeleniumSpeed FromKey(string? key)
        => All.FirstOrDefault(s => s.Key == key) ?? Safe;

    public override string ToString() => Display;
}
