using System.IO;
using System.Text.Json;
using LeadStoreAutoBot.Models;
using LeadStoreAutoBot.Resources;

namespace LeadStoreAutoBot.Services;

/// <summary>Загрузка/сохранение bot_config.json (совместим с Python-версией).</summary>
public class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public BotConfig Load()
    {
        try
        {
            if (File.Exists(AppPaths.ConfigPath))
            {
                var json = File.ReadAllText(AppPaths.ConfigPath);
                var cfg = JsonSerializer.Deserialize<BotConfig>(json);
                if (cfg != null)
                {
                    var normalized = EnsureDefaults(cfg);
                    Save(normalized);
                    return normalized;
                }
            }
        }
        catch
        {
            // Поврежденный конфиг — возвращаем дефолтный.
        }
        return EnsureDefaults(new BotConfig());
    }

    public void Save(BotConfig cfg)
    {
        try
        {
            var json = JsonSerializer.Serialize(cfg, JsonOptions);
            File.WriteAllText(AppPaths.ConfigPath, json);
        }
        catch
        {
            // Не критично — продолжаем без сохранения.
        }
    }

    private static BotConfig EnsureDefaults(BotConfig cfg)
    {
        // Одноразовая миграция старого профиля 5 потоков / 120 мс (~8 req/s)
        // на новый лимит сервиса 100 req/s. Пользовательские более осторожные
        // настройки сохраняем, если они уже отличаются от старых дефолтов.
        if (cfg.ApiTuningVersion < 2)
        {
            if (cfg.ApiParallel == 5 && cfg.ApiMinIntervalMs == 120)
            {
                cfg.ApiParallel = 32;
                cfg.ApiMinIntervalMs = 10;
            }
            cfg.ApiTuningVersion = 2;
        }
        // Пиковый профиль 32/10 оказался слишком тяжёлым для части аккаунтов:
        // сервер PHP падает по памяти. Мигрируем только наш прежний дефолт,
        // пользовательские значения не трогаем.
        if (cfg.ApiTuningVersion < 3)
        {
            if (cfg.ApiParallel == 32 && cfg.ApiMinIntervalMs == 10)
            {
                cfg.ApiParallel = 8;
                cfg.ApiMinIntervalMs = 50;
            }
            cfg.ApiTuningVersion = 3;
        }
        if (cfg.Days.Count == 0)
        {
            foreach (var d in Constants.AllDays) cfg.Days[d] = true;
        }
        if (cfg.Regions.Count == 0)
        {
            foreach (var r in Constants.AllRegionsOrdered) cfg.Regions[r] = false;
        }
        if (string.IsNullOrEmpty(cfg.Tag))
        {
            cfg.Tag = DateTime.Now.ToString("dd.MM");
        }
        return cfg;
    }
}
